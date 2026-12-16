namespace UIAutomationMcp.CLI;

/// <summary>
/// What a command may take from the process that invoked it: output streams, standard input,
/// environment and working directory. Commands read these instead of <see cref="Console"/> and
/// <see cref="System.Environment"/>, so the background service runs a forwarded request exactly
/// as the calling process would have run it itself.
/// </summary>
internal sealed class CliContext
{
    public required TextWriter Out { get; init; }

    public required TextWriter Error { get; init; }

    public required TextReader In { get; init; }

    public required bool IsInputRedirected { get; init; }

    public required Func<string, string?> Environment { get; init; }

    public required string WorkingDirectory { get; init; }

    public string ResolvePath(string path) => Path.GetFullPath(path, WorkingDirectory);

    public static CliContext ForCurrentProcess(TextReader? input = null) => new()
    {
        Out = Console.Out,
        Error = Console.Error,
        In = input ?? Console.In,
        IsInputRedirected = Console.IsInputRedirected,
        Environment = System.Environment.GetEnvironmentVariable,
        WorkingDirectory = System.Environment.CurrentDirectory
    };
}
