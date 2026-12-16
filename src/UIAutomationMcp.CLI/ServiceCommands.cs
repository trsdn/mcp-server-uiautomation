using System.Diagnostics;
using System.Text.Json;

namespace UIAutomationMcp.CLI;

/// <summary>Implements <c>uiamcp service status|start|stop|run</c>.</summary>
internal static class ServiceCommands
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    // Read-only commands that load UI Automation and JIT the common paths before the first real request.
    private static readonly string[][] WarmUpCommands =
    [
        ["desktop", "--compact"],
        ["focused", "--compact"],
        ["find", "--root", "--scope", "children", "--max-results", "1", "--summary", "--compact"]
    ];

    public static async Task<int> RunAsync(string[] args, CliRunner run)
    {
        try
        {
            var input = new CliInput(args);
            var positionals = input.GetPositionals();
            var subcommand = positionals.Count == 0 ? "status" : positionals[0].Trim().ToLowerInvariant();
            if (positionals.Count > 1)
            {
                throw new ArgumentException($"Unexpected argument '{positionals[1]}'.");
            }

            if (subcommand == "run")
            {
                return await RunServiceAsync(input, run);
            }

            object result = subcommand switch
            {
                "status" => await GetStatusAsync(),
                "start" => await StartAsync(input),
                "stop" => await StopAsync(),
                _ => throw new ArgumentException($"Unknown service command '{subcommand}'. Use status, start, stop or run.")
            };

            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = !input.HasFlag("--compact") };
            Console.WriteLine(JsonSerializer.Serialize(result, options));
            return 0;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            return 1;
        }
    }

    private static async Task<int> RunServiceAsync(CliInput input, CliRunner run)
    {
        EnsureEligible();
        var idleTimeout = DaemonPipe.GetIdleTimeout(input.GetOption("--idle-minutes") ?? Environment.GetEnvironmentVariable(DaemonPipe.IdleMinutesVariable));
        var pipeName = DaemonPipe.GetPipeName();
        using var server = new DaemonServer(pipeName, run, idleTimeout);
        var served = await server.RunAsync(() => _ = Task.Run(() => WarmUpAsync(run)));
        if (!served)
        {
            await Console.Error.WriteLineAsync("The background service is already running.");
            return 0;
        }

        try
        {
            File.Delete(DaemonLauncher.GetMarkerPath(pipeName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        // UI Automation calls run on their own threads; a hung one must not keep the process alive.
        Environment.Exit(0);
        return 0;
    }

    private static async Task WarmUpAsync(CliRunner run)
    {
        var context = new CliContext
        {
            Out = TextWriter.Null,
            Error = TextWriter.Null,
            In = TextReader.Null,
            IsInputRedirected = false,
            Environment = Environment.GetEnvironmentVariable,
            WorkingDirectory = AppContext.BaseDirectory
        };

        foreach (var command in WarmUpCommands)
        {
            _ = await run(command, context);
        }
    }

    private static async Task<object> GetStatusAsync()
    {
        var pipeName = DaemonPipe.GetPipeName();
        var services = new List<JsonElement>();
        var running = false;
        foreach (var pipe in DaemonPipe.ListUserPipes())
        {
            if (await DaemonClient.RequestAsync(pipe, DaemonFrame.Status, RequestTimeout) is { } status)
            {
                services.Add(status);
                running |= string.Equals(pipe, pipeName, StringComparison.OrdinalIgnoreCase);
            }
        }

        return new
        {
            enabled = !DaemonPipe.IsDisabled(Environment.GetEnvironmentVariable),
            eligible = DaemonPipe.IsEligibleProcess(),
            pipe = pipeName,
            running,
            services
        };
    }

    private static async Task<object> StartAsync(CliInput input)
    {
        EnsureEligible();
        var idleMinutes = input.GetOption("--idle-minutes") ?? Environment.GetEnvironmentVariable(DaemonPipe.IdleMinutesVariable);
        _ = DaemonPipe.GetIdleTimeout(idleMinutes);
        var pipeName = DaemonPipe.GetPipeName();
        if (await DaemonClient.RequestAsync(pipeName, DaemonFrame.Status, RequestTimeout) is { } existing)
        {
            return new { started = false, running = true, service = existing };
        }

        if (DaemonLauncher.Start(idleMinutes) == 0)
        {
            throw new InvalidOperationException("Could not start the background service.");
        }

        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < StartTimeout)
        {
            await Task.Delay(50);
            if (await DaemonClient.RequestAsync(pipeName, DaemonFrame.Status, RequestTimeout) is { } status)
            {
                return new { started = true, running = true, service = status };
            }
        }

        throw new TimeoutException($"The background service did not answer within {StartTimeout.TotalSeconds:0} seconds.");
    }

    /// <summary>Stops every service of this user and waits until their processes have exited, so the installed files are unlocked.</summary>
    private static async Task<object> StopAsync()
    {
        var answers = new List<JsonElement>();
        foreach (var pipe in DaemonPipe.ListUserPipes())
        {
            if (await DaemonClient.RequestAsync(pipe, DaemonFrame.Stop, RequestTimeout) is { } answer)
            {
                answers.Add(answer);
            }
        }

        using var timeout = new CancellationTokenSource(StopTimeout);
        var services = new List<object>();
        foreach (var answer in answers)
        {
            var processId = answer.TryGetProperty("pid", out var pid) && pid.TryGetInt32(out var value) ? value : 0;
            services.Add(new
            {
                pid = processId,
                pipe = answer.TryGetProperty("pipe", out var pipe) ? pipe.GetString() : null,
                exited = await WaitForExitAsync(processId, timeout.Token)
            });
        }

        return new { stopped = services.Count, services };
    }

    private static async Task<bool> WaitForExitAsync(int processId, CancellationToken cancellationToken)
    {
        if (processId <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            await process.WaitForExitAsync(cancellationToken);
            return true;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void EnsureEligible()
    {
        if (!DaemonPipe.IsEligibleProcess())
        {
            throw new InvalidOperationException(
                "The background service only runs for non-elevated processes; elevated, UIAccess and low-integrity processes run commands directly.");
        }
    }
}
