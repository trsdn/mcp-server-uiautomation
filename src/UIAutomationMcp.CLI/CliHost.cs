namespace UIAutomationMcp.CLI;

/// <summary>
/// Entry point that hands a command to the background service when one can run it with the
/// same result, and otherwise runs it in this process.
/// </summary>
internal static class CliHost
{
    public static async Task<int> RunAsync(string[] args, CliRunner run)
    {
        var filtered = CliInput.StripQuietFlags(args);
        var command = filtered.Length == 0 ? string.Empty : filtered[0].Trim().ToLowerInvariant();
        if (command == "service" && !CliInput.ContainsHelpFlag(filtered))
        {
            return await ServiceCommands.RunAsync(filtered[1..], run);
        }

        if (!UsesService(command, filtered))
        {
            return await run(args, CliContext.ForCurrentProcess());
        }

        Dictionary<string, string> environment;
        string pipeName;
        try
        {
            environment = DaemonPipe.ReadProcessEnvironment();
            pipeName = DaemonPipe.GetPipeName(environment);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return await run(args, CliContext.ForCurrentProcess());
        }

        var pipe = DaemonClient.TryConnect(pipeName);
        if (pipe is null)
        {
            // This call runs itself; the service it starts serves the next ones.
            DaemonLauncher.TryStartThrottled(pipeName, Environment.GetEnvironmentVariable(DaemonPipe.IdleMinutesVariable));
            return await run(args, CliContext.ForCurrentProcess());
        }

        await using (pipe)
        {
            NativeMethods.AllowForeground(pipe);
            var inputRedirected = Console.IsInputRedirected;
            var stdin = ReadsStandardInput(command, filtered, inputRedirected) ? await Console.In.ReadToEndAsync() : null;
            byte[] request;
            try
            {
                request = DaemonRequest.FromCurrentProcess(args, stdin, inputRedirected, environment).Serialize();
            }
            catch (ArgumentException)
            {
                // Text that is not valid UTF-16 cannot cross the pipe unchanged.
                request = [];
            }

            if (request.Length > 0 && await DaemonClient.RunAsync(pipe, request, Console.Out, Console.Error) is { } exitCode)
            {
                return exitCode;
            }

            return await run(args, CliContext.ForCurrentProcess(stdin is null ? null : new StringReader(stdin)));
        }
    }

    internal static bool UsesService(string command, IReadOnlyList<string> filteredArgs) =>
        command.Length > 0
        && command is not ("help" or "--help" or "-h" or "version" or "--version" or "-v")
        && !CliInput.ContainsHelpFlag(filteredArgs)
        && !DaemonPipe.IsDisabled(Environment.GetEnvironmentVariable)
        && DaemonPipe.IsEligibleProcess();

    /// <summary>The client reads standard input exactly when the command would read it itself.</summary>
    internal static bool ReadsStandardInput(string command, IReadOnlyList<string> filteredArgs, bool inputRedirected)
    {
        if (command != "batch")
        {
            return false;
        }

        try
        {
            return BatchRunner.ReadsStandardInput(new CliInput([.. filteredArgs.Skip(1)]).GetOption("--input"), inputRedirected);
        }
        catch (ArgumentException)
        {
            // The command fails on its arguments before reading anything.
            return false;
        }
    }
}
