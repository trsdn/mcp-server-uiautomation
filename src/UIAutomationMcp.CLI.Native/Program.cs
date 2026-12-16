using System.IO.Pipes;
using System.Text;

namespace UIAutomationMcp.CLI.Native;

internal sealed record ClientConfiguration(string? ManagedCliPath, string? ManagedBaseDirectory);

internal static class Program
{
    private static readonly string ConfigurationPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "uiamcp",
        "native-client.txt");

    public static async Task<int> Main(string[] args)
    {
        try
        {
            var configuration = ReadConfiguration();
            var filtered = StripQuietFlags(args);
            var command = filtered.Length == 0 ? string.Empty : filtered[0].Trim().ToLowerInvariant();
            var daemonEligible = UsesDaemon(command, filtered);
            var inputRedirected = Console.IsInputRedirected;
            IReadOnlyDictionary<string, string>? environment = null;
            return await NativeClientRouter.RunAsync(
                daemonEligible,
                ReadsStandardInput(command, filtered, inputRedirected),
                Console.In,
                () =>
                {
                    var managedBaseDirectory = configuration.ManagedBaseDirectory;
                    if (string.IsNullOrWhiteSpace(managedBaseDirectory) || !Directory.Exists(managedBaseDirectory))
                    {
                        return Task.FromResult<Stream?>(null);
                    }

                    environment = DaemonPipe.ReadProcessEnvironment();
                    try
                    {
                        if (!Path.EndsInDirectorySeparator(managedBaseDirectory))
                        {
                            managedBaseDirectory += Path.DirectorySeparatorChar;
                        }

                        var pipeName = DaemonPipe.GetUserPrefix()
                            + DaemonPipe.ComputeFingerprint(environment, managedBaseDirectory, NativeMethods.GetDesktopName());
                        return Task.FromResult<Stream?>(DaemonClient.TryConnect(pipeName));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                    {
                        return Task.FromResult<Stream?>(null);
                    }
                },
                async (pipe, stdin) =>
                {
                    if (pipe is NamedPipeClientStream namedPipe)
                    {
                        NativeMethods.AllowForeground(namedPipe);
                    }

                    return await NativeClientRouter.ExecuteDaemonAsync(
                        pipe,
                        args,
                        stdin,
                        inputRedirected,
                        Console.Out,
                        Console.Error,
                        environment);
                },
                stdin => NativeClientRouter.RunManagedAsync(
                    args,
                    configuration.ManagedCliPath,
                    Environment.CurrentDirectory,
                    stdin),
                Console.Error,
                IsDiagnosticsEnabled());
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            return 1;
        }
    }

    private static bool UsesDaemon(string command, string[] args) =>
        command.Length > 0
        && command is not ("help" or "--help" or "-h" or "version" or "--version" or "-v" or "service")
        && !ContainsHelpFlag(args)
        && !DaemonPipe.IsDisabled(Environment.GetEnvironmentVariable)
        && DaemonPipe.IsEligibleProcess();

    private static bool ReadsStandardInput(string command, string[] args, bool inputRedirected)
    {
        if (command != "batch")
        {
            return false;
        }

        string? inputFile = null;
        var passthrough = false;
        for (var index = 1; index < args.Length; index++)
        {
            var current = args[index];
            if (current == "--")
            {
                passthrough = true;
                continue;
            }

            if (passthrough)
            {
                continue;
            }

            if (current.StartsWith("--input=", StringComparison.OrdinalIgnoreCase))
            {
                inputFile = current["--input=".Length..];
            }
            else if (current.Equals("--input", StringComparison.OrdinalIgnoreCase)
                && index + 1 < args.Length
                && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                inputFile = args[++index];
            }
        }

        return (string.IsNullOrWhiteSpace(inputFile) || inputFile == "-")
            && (inputFile is not null || inputRedirected);
    }

    private static ClientConfiguration ReadConfiguration()
    {
        try
        {
            var lines = File.ReadAllLines(ConfigurationPath, Encoding.UTF8);
            return new ClientConfiguration(
                lines.Length > 0 && !string.IsNullOrWhiteSpace(lines[0]) ? lines[0] : null,
                lines.Length > 1 && !string.IsNullOrWhiteSpace(lines[1]) ? lines[1] : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ClientConfiguration(null, null);
        }
    }

    private static bool IsDiagnosticsEnabled() =>
        Environment.GetEnvironmentVariable("UIAMCP_FAST_DIAGNOSTICS") is { } value
        && (value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("on", StringComparison.OrdinalIgnoreCase));

    private static string[] StripQuietFlags(string[] args)
    {
        var result = new List<string>(args.Length);
        var passthrough = false;
        foreach (var argument in args)
        {
            if (argument == "--")
            {
                passthrough = true;
                result.Add(argument);
            }
            else if (passthrough || argument is not ("-q" or "--quiet"))
            {
                result.Add(argument);
            }
        }

        return [.. result];
    }

    private static bool ContainsHelpFlag(string[] args)
    {
        foreach (var argument in args)
        {
            if (argument == "--")
            {
                return false;
            }

            if (argument.Equals("--help", StringComparison.OrdinalIgnoreCase)
                || argument.Equals("-h", StringComparison.OrdinalIgnoreCase)
                || argument is "-?" or "/?" or "/h")
            {
                return true;
            }
        }

        return false;
    }
}
