using System.IO.Pipes;
using System.Reflection;
using System.Text.Json;

namespace UIAutomationMcp.CLI;

internal delegate Task<int> CliRunner(string[] args, CliContext context);

/// <summary>
/// Runs CLI commands for clients over a named pipe that only the current user can open. Each
/// connection carries one request; requests run concurrently, each with its own output,
/// environment, working directory and standard input.
/// </summary>
internal sealed class DaemonServer(string pipeName, CliRunner run, TimeSpan idleTimeout, TimeSpan? drainTimeout = null) : IDisposable
{
    private static readonly TimeSpan RequestReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly CancellationTokenSource stopping = new();
    private readonly List<Task> connections = [];
    private readonly DateTimeOffset startedAt = DateTimeOffset.Now;
    private readonly TimeSpan drainTimeout = drainTimeout ?? TimeSpan.FromSeconds(30);
    private long lastActivity = Environment.TickCount64;
    private int activeRequests;
    private long requestsServed;

    public string PipeName => pipeName;

    public void RequestStop() => stopping.Cancel();

    public void Dispose() => stopping.Dispose();

    /// <summary>
    /// Serves requests until stopped, idle or cancelled. Returns <see langword="false"/> at once
    /// when another process already owns the pipe.
    /// </summary>
    public async Task<bool> RunAsync(Action? listening = null, CancellationToken cancellationToken = default)
    {
        NamedPipeServerStream listener;
        try
        {
            listener = CreateInstance(first: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }

        listening?.Invoke();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping.Token);
        var idleMonitor = MonitorIdleAsync(shutdown.Token);
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                try
                {
                    await listener.WaitForConnectionAsync(shutdown.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                    await listener.DisposeAsync();
                    listener = CreateInstance(first: false);
                    continue;
                }

                var connection = listener;
                // Open the next instance before serving, so the pipe never disappears while running.
                listener = CreateInstance(first: false);
                Track(HandleConnectionAsync(connection, shutdown.Token));
            }
        }
        finally
        {
            await listener.DisposeAsync();
            await shutdown.CancelAsync();
            await idleMonitor;
        }

        Task[] pending;
        lock (connections)
        {
            pending = [.. connections];
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(this.drainTimeout, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            // Commands still running after the drain timeout end with the process.
        }

        return true;
    }

    public object GetStatus() => new
    {
        pid = Environment.ProcessId,
        version = typeof(DaemonServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        pipe = pipeName,
        baseDirectory = AppContext.BaseDirectory,
        startedAt,
        uptimeSeconds = Math.Round((DateTimeOffset.Now - startedAt).TotalSeconds, 1),
        idleTimeoutMinutes = idleTimeout.TotalMinutes,
        idleSeconds = Math.Round((Environment.TickCount64 - Interlocked.Read(ref lastActivity)) / 1000.0, 1),
        activeRequests = Volatile.Read(ref activeRequests),
        requestsServed = Interlocked.Read(ref requestsServed)
    };

    private NamedPipeServerStream CreateInstance(bool first)
    {
        var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        if (first)
        {
            options |= PipeOptions.FirstPipeInstance;
        }

        return new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            options);
    }

    private void Track(Task task)
    {
        lock (connections)
        {
            connections.RemoveAll(existing => existing.IsCompleted);
            connections.Add(task);
        }
    }

    private async Task MonitorIdleAsync(CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromTicks(Math.Clamp(idleTimeout.Ticks / 10, TimeSpan.FromMilliseconds(20).Ticks, TimeSpan.FromSeconds(1).Ticks));
        try
        {
            while (true)
            {
                await Task.Delay(interval, cancellationToken);
                if (Volatile.Read(ref activeRequests) == 0
                    && Environment.TickCount64 - Interlocked.Read(ref lastActivity) >= (long)idleTimeout.TotalMilliseconds)
                {
                    await stopping.CancelAsync();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream connection, CancellationToken shutdown)
    {
        await using (connection)
        {
            try
            {
                (byte Type, byte[] Payload)? frame;
                using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown))
                {
                    readTimeout.CancelAfter(RequestReadTimeout);
                    frame = await DaemonFrame.ReadAsync(connection, readTimeout.Token);
                }

                switch (frame?.Type)
                {
                    case DaemonFrame.Run:
                        await HandleRunAsync(connection, frame.Value.Payload);
                        break;
                    case DaemonFrame.Status:
                        await SendJsonAsync(connection, GetStatus());
                        break;
                    case DaemonFrame.Stop:
                        await SendJsonAsync(connection, new { stopping = true, pid = Environment.ProcessId, pipe = pipeName });
                        await stopping.CancelAsync();
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or ObjectDisposedException)
            {
                // A client that disconnects or sends garbage only loses its own connection.
            }
        }
    }

    private async Task HandleRunAsync(NamedPipeServerStream connection, byte[] payload)
    {
        // A request that cannot be parsed is closed before it is accepted, so the client runs it itself.
        var request = DaemonRequest.Parse(payload);
        Interlocked.Increment(ref activeRequests);
        Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
        try
        {
            var channel = new FrameChannel(connection);
            channel.Send(DaemonFrame.Accepted, []);
            if (channel.IsBroken)
            {
                return;
            }

            using var output = new FrameWriter(channel, DaemonFrame.Output);
            using var error = new FrameWriter(channel, DaemonFrame.ErrorOutput);
            var environment = request.Environment;
            var context = new CliContext
            {
                Out = output,
                Error = error,
                In = request.Stdin is null ? TextReader.Null : new StringReader(request.Stdin),
                IsInputRedirected = request.StdinRedirected,
                Environment = name => environment.TryGetValue(name, out var value) ? value : null,
                WorkingDirectory = request.WorkingDirectory
            };

            int exitCode;
            try
            {
                exitCode = await Task.Run(() => run([.. request.Args], context));
            }
            catch (Exception ex)
            {
                await error.WriteLineAsync(ex.Message);
                exitCode = 1;
            }

            output.Complete();
            error.Complete();
            channel.Send(DaemonFrame.EncodeExit(exitCode));
            Interlocked.Increment(ref requestsServed);
        }
        finally
        {
            Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
            Interlocked.Decrement(ref activeRequests);
        }
    }

    private static async Task SendJsonAsync(Stream connection, object value)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        await DaemonFrame.WriteAsync(connection, DaemonFrame.Json, payload, CancellationToken.None);
    }
}
