using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace UIAutomationMcp.CLI;

/// <summary>Talks to a running background service.</summary>
internal static class DaemonClient
{
    public const string ConnectionLostMessage =
        "uiamcp: the service accepted the command but its outcome is unknown. "
        + "It was not retried. Check the application state before repeating the command.";

    /// <summary>
    /// Connects to the service, or returns <see langword="null"/> at once when none is running
    /// or the pipe belongs to another user.
    /// </summary>
    public static NamedPipeClientStream? TryConnect(string pipeName, int busyTimeoutMilliseconds = 2000)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            // Fails immediately when the pipe does not exist.
            pipe.Connect(0);
            return pipe;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            // Every instance may be busy for a moment while the service opens the next one.
        }
        catch (UnauthorizedAccessException)
        {
            pipe.Dispose();
            return null;
        }

        if (!DaemonPipe.PipeExists(pipeName))
        {
            pipe.Dispose();
            return null;
        }

        try
        {
            pipe.Connect(busyTimeoutMilliseconds);
            return pipe;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            pipe.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Runs a request on the service and copies its output. Returns the exit code, or
    /// <see langword="null"/> when the service closed the connection before accepting the
    /// request, in which case nothing ran and the caller runs the command itself.
    /// </summary>
    public static async Task<int?> RunAsync(Stream pipe, byte[] request, TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        try
        {
            await DaemonFrame.WriteAsync(pipe, DaemonFrame.Run, request, cancellationToken);
        }
        catch (IOException)
        {
            return null;
        }

        var accepted = false;
        try
        {
            while (await DaemonFrame.ReadAsync(pipe, cancellationToken) is { } frame)
            {
                if (!accepted)
                {
                    if (frame.Type != DaemonFrame.Accepted)
                    {
                        return null;
                    }

                    accepted = true;
                    continue;
                }

                switch (frame.Type)
                {
                    case DaemonFrame.Output:
                        await output.WriteAsync(Encoding.UTF8.GetString(frame.Payload));
                        await output.FlushAsync(cancellationToken);
                        break;
                    case DaemonFrame.ErrorOutput:
                        await error.WriteAsync(Encoding.UTF8.GetString(frame.Payload));
                        await error.FlushAsync(cancellationToken);
                        break;
                    case DaemonFrame.Exit when frame.Payload.Length == 4:
                        return BinaryPrimitives.ReadInt32LittleEndian(frame.Payload);
                    default:
                        throw new InvalidDataException("Unexpected background service frame.");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
        }

        if (!accepted)
        {
            return null;
        }

        await error.WriteLineAsync(ConnectionLostMessage);
        await error.FlushAsync(cancellationToken);
        return 1;
    }

    /// <summary>Sends a status or stop request and returns the service's JSON answer, or <see langword="null"/>.</summary>
    public static async Task<JsonElement?> RequestAsync(string pipeName, byte type, TimeSpan timeout)
    {
        using var pipe = TryConnect(pipeName);
        if (pipe is null)
        {
            return null;
        }

        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            await DaemonFrame.WriteAsync(pipe, type, ReadOnlyMemory<byte>.Empty, cancellation.Token);
            var frame = await DaemonFrame.ReadAsync(pipe, cancellation.Token);
            if (frame is not { Type: DaemonFrame.Json } answer)
            {
                return null;
            }

            using var document = JsonDocument.Parse(answer.Payload);
            return document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or JsonException)
        {
            return null;
        }
    }
}
