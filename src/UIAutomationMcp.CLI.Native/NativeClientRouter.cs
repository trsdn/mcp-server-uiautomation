using System.Diagnostics;
using System.Text;

namespace UIAutomationMcp.CLI.Native;

internal static class NativeClientRouter
{
    public static async Task<int?> ExecuteDaemonAsync(
        Stream pipe,
        IReadOnlyList<string> args,
        string? stdin,
        bool stdinRedirected,
        TextWriter output,
        TextWriter error,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
    {
        byte[] request;
        try
        {
            request = DaemonRequest.FromCurrentProcess(args, stdin, stdinRedirected, environment).Serialize();
        }
        catch (ArgumentException)
        {
            return null;
        }

        return await DaemonClient.RunAsync(pipe, request, output, error, cancellationToken);
    }

    public static async Task<int> RunManagedAsync(
        string[] args,
        string? executable,
        string workingDirectory,
        string? stdin,
        IReadOnlyDictionary<string, string?>? environmentOverrides = null,
        CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo(string.IsNullOrWhiteSpace(executable) ? "uiamcp.exe" : executable)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory
        };
        if (environmentOverrides is not null)
        {
            foreach (var (name, value) in environmentOverrides)
            {
                startInfo.Environment[name] = value;
            }
        }

        if (stdin is not null)
        {
            startInfo.RedirectStandardInput = true;
            startInfo.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }

        foreach (var argument in args)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the managed uiamcp CLI.");
        try
        {
            if (stdin is not null)
            {
                await process.StandardInput.WriteAsync(stdin.AsMemory(), cancellationToken);
                await process.StandardInput.FlushAsync(cancellationToken);
                process.StandardInput.Close();
            }

            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode;
        }
        catch
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await process.WaitForExitAsync(cleanupTimeout.Token);
            }
            catch (OperationCanceledException)
            {
            }

            throw;
        }
    }

    public static async Task<int> RunAsync(
        bool daemonEligible,
        bool readsStandardInput,
        TextReader input,
        Func<Task<Stream?>> connect,
        Func<Stream, string?, Task<int?>> runDaemon,
        Func<string?, Task<int>> runManaged,
        TextWriter error,
        bool diagnosticsEnabled)
    {
        var stdin = daemonEligible && readsStandardInput
            ? await input.ReadToEndAsync()
            : null;

        if (!daemonEligible)
        {
            WriteRoute(error, diagnosticsEnabled, "managed", "not-eligible");
            return await runManaged(null);
        }

        var pipe = await connect();
        if (pipe is null)
        {
            WriteRoute(error, diagnosticsEnabled, "managed", "service-unavailable");
            return await runManaged(stdin);
        }

        await using (pipe)
        {
            var exitCode = await runDaemon(pipe, stdin);
            if (exitCode is { } acceptedExitCode)
            {
                WriteRoute(error, diagnosticsEnabled, "daemon", null);
                return acceptedExitCode;
            }
        }

        WriteRoute(error, diagnosticsEnabled, "managed", "service-did-not-accept");
        return await runManaged(stdin);
    }

    private static void WriteRoute(TextWriter error, bool enabled, string route, string? reason)
    {
        if (!enabled)
        {
            return;
        }

        error.WriteLine(reason is null
            ? $"uiamcp-fast: route={route}"
            : $"uiamcp-fast: route={route} reason={reason}");
    }
}
