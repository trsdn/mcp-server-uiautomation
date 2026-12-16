using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace UIAutomationMcp.CLI;

/// <summary>
/// Frames exchanged with the background service: one type byte, a little-endian 32-bit payload
/// length and the payload. The client sends one request frame; for a run the service answers
/// with <see cref="Accepted"/>, any number of output frames and a final <see cref="Exit"/>.
/// </summary>
internal static class DaemonFrame
{
    public const int ProtocolVersion = 2;
    public const int MaxPayloadBytes = 256 * 1024 * 1024;

    public const byte Run = (byte)'R';
    public const byte Status = (byte)'S';
    public const byte Stop = (byte)'Q';

    public const byte Accepted = (byte)'A';
    public const byte Output = (byte)'O';
    public const byte ErrorOutput = (byte)'E';
    public const byte Exit = (byte)'X';
    public const byte Json = (byte)'J';

    public static byte[] Encode(byte type, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[5 + payload.Length];
        frame[0] = type;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), payload.Length);
        payload.CopyTo(frame.AsSpan(5));
        return frame;
    }

    public static byte[] EncodeExit(int exitCode)
    {
        Span<byte> payload = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, exitCode);
        return Encode(Exit, payload);
    }

    public static async Task WriteAsync(Stream stream, byte type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(Encode(type, payload.Span), cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    /// <summary>Reads one frame, or returns <see langword="null"/> when the stream ends between frames.</summary>
    public static async Task<(byte Type, byte[] Payload)?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[5];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken);
        if (read == 0)
        {
            return null;
        }

        if (read < header.Length)
        {
            throw new EndOfStreamException("The background service connection ended inside a frame.");
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (length is < 0 or > MaxPayloadBytes)
        {
            throw new InvalidDataException($"Invalid background service frame length {length}.");
        }

        var payload = new byte[length];
        if (length > 0)
        {
            await stream.ReadExactlyAsync(payload, cancellationToken);
        }

        return (header[0], payload);
    }
}

/// <summary>
/// One command forwarded to the background service, with everything the command can observe
/// from its own process: arguments, working directory, environment and standard input.
/// </summary>
internal sealed class DaemonRequest
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public required IReadOnlyList<string> Args { get; init; }

    public required string WorkingDirectory { get; init; }

    public required IReadOnlyDictionary<string, string> Environment { get; init; }

    public bool StdinRedirected { get; init; }

    /// <summary>Standard input the client already read, or <see langword="null"/> when the command does not read it.</summary>
    public string? Stdin { get; init; }

    public static DaemonRequest FromCurrentProcess(
        IReadOnlyList<string> args,
        string? stdin,
        bool stdinRedirected,
        IReadOnlyDictionary<string, string>? environment = null) => new()
        {
            Args = args,
            WorkingDirectory = System.Environment.CurrentDirectory,
            Environment = environment ?? DaemonPipe.ReadProcessEnvironment(),
            StdinRedirected = stdinRedirected,
            Stdin = stdin
        };

    /// <summary>
    /// Encodes the request as length-prefixed strict UTF-8 rather than JSON: every client pays
    /// for this before the service can answer, and a JSON writer costs milliseconds on first use.
    /// </summary>
    /// <exception cref="ArgumentException">An argument, variable or stdin is not valid UTF-16.</exception>
    public byte[] Serialize()
    {
        var writer = new PayloadWriter();
        writer.WriteInt32(DaemonFrame.ProtocolVersion);
        writer.WriteInt32(Args.Count);
        foreach (var argument in Args)
        {
            writer.WriteString(argument);
        }

        writer.WriteString(WorkingDirectory);
        writer.WriteInt32(Environment.Count);
        foreach (var (name, value) in Environment)
        {
            writer.WriteString(name);
            writer.WriteString(value);
        }

        writer.WriteBoolean(StdinRedirected);
        writer.WriteBoolean(Stdin is not null);
        if (Stdin is not null)
        {
            writer.WriteString(Stdin);
        }

        return writer.ToArray();
    }

    /// <exception cref="InvalidDataException">The payload is not a valid request.</exception>
    public static DaemonRequest Parse(ReadOnlyMemory<byte> payload)
    {
        var reader = new PayloadReader(payload.Span);
        if (reader.ReadInt32() != DaemonFrame.ProtocolVersion)
        {
            throw new InvalidDataException("Unsupported background service protocol version.");
        }

        var args = new string[reader.ReadCount()];
        for (var index = 0; index < args.Length; index++)
        {
            args[index] = reader.ReadString();
        }

        var workingDirectory = reader.ReadString();
        if (workingDirectory.Length == 0 || !Path.IsPathFullyQualified(workingDirectory))
        {
            throw new InvalidDataException("The request working directory must be a fully qualified path.");
        }

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var count = reader.ReadCount(); count > 0; count--)
        {
            var name = reader.ReadString();
            environment[name] = reader.ReadString();
        }

        var stdinRedirected = reader.ReadBoolean();
        var stdin = reader.ReadBoolean() ? reader.ReadString() : null;
        reader.EnsureEnd();
        return new DaemonRequest
        {
            Args = args,
            WorkingDirectory = workingDirectory,
            Environment = environment,
            StdinRedirected = stdinRedirected,
            Stdin = stdin
        };
    }

    private sealed class PayloadWriter
    {
        private readonly ArrayBufferWriter<byte> buffer = new();

        public void WriteInt32(int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.GetSpan(4), value);
            buffer.Advance(4);
        }

        public void WriteBoolean(bool value)
        {
            buffer.GetSpan(1)[0] = value ? (byte)1 : (byte)0;
            buffer.Advance(1);
        }

        // Strict encoding throws on unpaired surrogates instead of silently replacing them, so
        // the service never sees different text than the client was given.
        public void WriteString(string value)
        {
            var length = StrictUtf8.GetByteCount(value);
            WriteInt32(length);
            buffer.Advance(StrictUtf8.GetBytes(value, buffer.GetSpan(length)));
        }

        public byte[] ToArray() => buffer.WrittenSpan.ToArray();
    }

    private ref struct PayloadReader(ReadOnlySpan<byte> payload)
    {
        private readonly ReadOnlySpan<byte> payload = payload;
        private int position;

        public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

        /// <summary>A collection length; each element takes at least four more bytes.</summary>
        public int ReadCount()
        {
            var count = ReadInt32();
            return count >= 0 && count <= (payload.Length - position) / 4
                ? count
                : throw new InvalidDataException("Malformed background service request.");
        }

        public bool ReadBoolean() => Take(1)[0] switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("Malformed background service request.")
        };

        public string ReadString()
        {
            var length = ReadInt32();
            if (length < 0)
            {
                throw new InvalidDataException("Malformed background service request.");
            }

            try
            {
                return StrictUtf8.GetString(Take(length));
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("Malformed background service request.", ex);
            }
        }

        public readonly void EnsureEnd()
        {
            if (position != payload.Length)
            {
                throw new InvalidDataException("Malformed background service request.");
            }
        }

        private ReadOnlySpan<byte> Take(int length)
        {
            if (length > payload.Length - position)
            {
                throw new InvalidDataException("Malformed background service request.");
            }

            var slice = payload.Slice(position, length);
            position += length;
            return slice;
        }
    }
}

/// <summary>
/// Serialises frames written from any thread onto one connection. When the client disconnects
/// the channel stops writing, so a running command still finishes instead of failing midway.
/// </summary>
internal sealed class FrameChannel(Stream stream)
{
    private readonly Lock gate = new();
    private bool broken;

    public bool IsBroken
    {
        get
        {
            lock (gate)
            {
                return broken;
            }
        }
    }

    public void Send(byte type, ReadOnlySpan<byte> payload) => Send(DaemonFrame.Encode(type, payload));

    public void Send(byte[] frame)
    {
        lock (gate)
        {
            if (broken)
            {
                return;
            }

            try
            {
                stream.Write(frame);
                stream.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                broken = true;
            }
        }
    }
}

/// <summary>
/// Text writer that forwards text as output frames, line by line and on flush. A trailing high
/// surrogate is held back so every frame is valid UTF-8.
/// </summary>
internal sealed class FrameWriter(FrameChannel channel, byte frameType) : TextWriter
{
    private readonly StringBuilder pending = new();
    private readonly Lock gate = new();

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        lock (gate)
        {
            pending.Append(value);
            if (value == '\n')
            {
                SendPending(force: false);
            }
        }
    }

    public override void Write(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        lock (gate)
        {
            pending.Append(value);
            if (value.Contains('\n', StringComparison.Ordinal))
            {
                SendPending(force: false);
            }
        }
    }

    public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));

    public override void Write(ReadOnlySpan<char> buffer)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        lock (gate)
        {
            pending.Append(buffer);
            if (buffer.Contains('\n'))
            {
                SendPending(force: false);
            }
        }
    }

    public override void WriteLine(string? value)
    {
        lock (gate)
        {
            pending.Append(value).Append(CoreNewLine);
            SendPending(force: false);
        }
    }

    public override void Flush()
    {
        lock (gate)
        {
            SendPending(force: false);
        }
    }

    /// <summary>Sends everything written so far, including a high surrogate whose pair never arrived.</summary>
    public void Complete()
    {
        lock (gate)
        {
            SendPending(force: true);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Complete();
        }

        base.Dispose(disposing);
    }

    private void SendPending(bool force)
    {
        var length = pending.Length;
        if (length > 0 && char.IsHighSurrogate(pending[length - 1]) && !force)
        {
            length--;
        }

        if (length == 0)
        {
            return;
        }

        var text = pending.ToString(0, length);
        pending.Remove(0, length);
        channel.Send(frameType, Encoding.UTF8.GetBytes(text));
    }
}
