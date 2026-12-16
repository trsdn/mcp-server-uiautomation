using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace UIAutomationMcp.CLI;

/// <summary>
/// Names the background service pipe and decides whether a process may use it. The name binds
/// the service to the user, logon session, desktop, installed build and every process-wide
/// setting a command can observe, so a client only ever reaches a service that would produce
/// the same results as running the command itself.
/// </summary>
internal static class DaemonPipe
{
    public const string DisableVariable = "UIAMCP_DAEMON";
    public const string IdleMinutesVariable = "UIAMCP_DAEMON_IDLE_MINUTES";
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(15);

    private const string MediumIntegritySid = "S-1-16-8192";

    private static readonly string[] FingerprintFiles =
    [
        "uiamcp.dll",
        "UIAutomationMcp.Service.dll",
        "UIAutomationMcp.ComInterop.dll",
        "Interop.UIAutomationClient.dll"
    ];

    // Read once per process by code that runs inside the service, or inherited by the processes
    // it starts (gh for decision-model tokens). Everything else is passed per request.
    private static readonly HashSet<string> FingerprintVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "UIAMCP_PARALLEL_SEARCH",
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "ALL_PROXY",
        "NO_PROXY",
        "PATH",
        "PATHEXT",
        "APPDATA",
        "LOCALAPPDATA",
        "USERPROFILE",
        "HOME",
        "XDG_CONFIG_HOME"
    };

    private static readonly string[] FingerprintVariablePrefixes = ["GH_", "GITHUB_", "DOTNET_", "COMPLUS_"];

    public static bool IsDisabled(Func<string, string?> environment)
    {
        var value = environment(DisableVariable)?.Trim();
        return value is not null
            && (value.Equals("off", StringComparison.OrdinalIgnoreCase)
                || value.Equals("0", StringComparison.Ordinal)
                || value.Equals("false", StringComparison.OrdinalIgnoreCase)
                || value.Equals("no", StringComparison.OrdinalIgnoreCase));
    }

    public static TimeSpan GetIdleTimeout(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return DefaultIdleTimeout;
        }

        if (!int.TryParse(configured, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes)
            || minutes is < 1 or > 1440)
        {
            throw new ArgumentException($"Idle minutes must be a whole number from 1 to 1440, got '{configured}'.");
        }

        return TimeSpan.FromMinutes(minutes);
    }

    /// <summary>
    /// Only ordinary medium-integrity processes share a service. An elevated, UIAccess or
    /// low-integrity process would hand its commands to a process with different UI Automation
    /// rights, so it always runs commands itself.
    /// </summary>
    public static bool IsEligibleProcess() =>
        ProcessToken.Value is { IntegrityLevelSid: MediumIntegritySid, HasUiAccess: false };

    public static string GetUserPrefix()
    {
        var token = ProcessToken.Value ?? throw new InvalidOperationException("The process token cannot be read.");
        return $"uiamcp-{token.UserSid}-s{token.SessionId}-";
    }

    public static string GetPipeName() => GetPipeName(ReadProcessEnvironment());

    public static string GetPipeName(IEnumerable<KeyValuePair<string, string>> environment) =>
        GetUserPrefix() + ComputeFingerprint(environment, AppContext.BaseDirectory, NativeMethods.GetDesktopName());

    // Every client computes this before it can reach the service, so it avoids framework types
    // whose first use costs milliseconds (LINQ, cryptography). It separates configurations and is
    // not a security boundary; the pipe's access control is.
    internal static string ComputeFingerprint(
        IEnumerable<KeyValuePair<string, string>> environment,
        string baseDirectory,
        string desktop)
    {
        var builder = new StringBuilder();
        builder.Append("protocol=").Append(DaemonFrame.ProtocolVersion).Append('\n');
        builder.Append("base=").Append(Path.GetFullPath(baseDirectory).ToUpperInvariant()).Append('\n');
        foreach (var file in FingerprintFiles)
        {
            var info = new FileInfo(Path.Combine(baseDirectory, file));
            builder.Append(file).Append('=');
            if (info.Exists)
            {
                builder.Append(info.Length).Append(':').Append(info.LastWriteTimeUtc.Ticks);
            }
            else
            {
                builder.Append("missing");
            }

            builder.Append('\n');
        }

        builder.Append("desktop=").Append(desktop).Append('\n');
        var variables = new List<KeyValuePair<string, string>>();
        foreach (var variable in environment)
        {
            if (IsFingerprintVariable(variable.Key))
            {
                variables.Add(new(variable.Key.ToUpperInvariant(), variable.Value));
            }
        }

        variables.Sort(static (left, right) =>
            string.CompareOrdinal(left.Key, right.Key) is var byName and not 0 ? byName : string.CompareOrdinal(left.Value, right.Value));
        foreach (var (name, value) in variables)
        {
            builder.Append("env:").Append(name).Append('=').Append(value).Append('\n');
        }

        return Fnv1a64(builder.ToString()).ToString("x16", CultureInfo.InvariantCulture);
    }

    internal static bool IsFingerprintVariable(string name)
    {
        if (FingerprintVariables.Contains(name))
        {
            return true;
        }

        foreach (var prefix in FingerprintVariablePrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static ulong Fnv1a64(string text)
    {
        const ulong prime = 1099511628211;
        var hash = 14695981039346656037;
        foreach (var character in text)
        {
            hash = (hash ^ (byte)character) * prime;
            hash = (hash ^ (byte)(character >> 8)) * prime;
        }

        return hash;
    }

    /// <summary>Lists the pipes of this user's services in this logon session, whatever build or settings started them.</summary>
    public static IReadOnlyList<string> ListUserPipes()
    {
        var prefix = GetUserPrefix();
        try
        {
            return Directory.EnumerateFiles(@"\\.\pipe\")
                .Select(Path.GetFileName)
                .OfType<string>()
                .Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static bool PipeExists(string pipeName)
    {
        try
        {
            return Directory.EnumerateFiles(@"\\.\pipe\")
                .Any(path => string.Equals(Path.GetFileName(path), pipeName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>This process's environment, with names compared the way Windows compares them.</summary>
    public static Dictionary<string, string> ReadProcessEnvironment()
    {
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value)
            {
                variables[name] = value;
            }
        }

        return variables;
    }
}

/// <summary>What the service checks about the process token, read once per process.</summary>
internal sealed record ProcessToken(string UserSid, string IntegrityLevelSid, bool HasUiAccess, int SessionId)
{
    private static readonly Lazy<ProcessToken?> Current = new(NativeMethods.ReadProcessToken);

    /// <summary>The current process's token, or <see langword="null"/> when it cannot be read.</summary>
    public static ProcessToken? Value => Current.Value;
}

/// <summary>Starts the background service as a detached process without a console window.</summary>
internal static class DaemonLauncher
{
    private static readonly TimeSpan StartThrottle = TimeSpan.FromSeconds(10);

    public static string GetMarkerPath(string pipeName) =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "uiamcp",
            "daemon",
            pipeName + ".start");

    /// <summary>
    /// Starts the service unless another call started one for this pipe in the last ten
    /// seconds, so a burst of first calls launches one process instead of one per call.
    /// </summary>
    public static bool TryStartThrottled(string pipeName, string? idleMinutes = null)
    {
        var marker = GetMarkerPath(pipeName);
        try
        {
            var info = new FileInfo(marker);
            if (info.Exists && DateTime.UtcNow - info.LastWriteTimeUtc < StartThrottle)
            {
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            File.WriteAllText(marker, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without the marker the service can still start; a duplicate exits on its own.
        }

        return Start(idleMinutes) != 0;
    }

    /// <summary>Starts the service and returns its process id, or 0 when it could not be started.</summary>
    public static int Start(string? idleMinutes = null)
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath))
        {
            return 0;
        }

        var commandLine = new StringBuilder();
        commandLine.Append(Quote(processPath));
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            commandLine.Append(' ').Append(Quote(Path.Combine(AppContext.BaseDirectory, "uiamcp.dll")));
        }

        commandLine.Append(" service run");
        if (!string.IsNullOrWhiteSpace(idleMinutes))
        {
            commandLine.Append(" --idle-minutes ").Append(Quote(idleMinutes));
        }

        // The service never runs in the caller's directory, which it would keep locked.
        return NativeMethods.StartDetachedProcess(commandLine.ToString(), AppContext.BaseDirectory);
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}

internal static partial class NativeMethods
{
    private const uint CreateNoWindow = 0x08000000;
    private const uint DetachedProcess = 0x00000008;
    private const uint CreateNewProcessGroup = 0x00000200;
    private const uint CreateBreakawayFromJob = 0x01000000;
    private const int ErrorAccessDenied = 5;
    private const uint TokenQuery = 0x0008;
    private const int TokenUser = 1;
    private const int TokenSessionId = 12;
    private const int TokenIntegrityLevel = 25;
    private const int TokenUiAccess = 26;
    private const int UoiName = 2;

    /// <summary>
    /// Starts a process without a console that outlives the caller's console and, where the
    /// caller's job allows it, the caller's job. Returns the process id, or 0 on failure.
    /// </summary>
    public static int StartDetachedProcess(string commandLine, string? workingDirectory)
    {
        var flags = CreateNoWindow | DetachedProcess | CreateNewProcessGroup;
        if (TryCreateProcess(commandLine, workingDirectory, flags | CreateBreakawayFromJob, out var processId))
        {
            return processId;
        }

        if (Marshal.GetLastPInvokeError() == ErrorAccessDenied
            && TryCreateProcess(commandLine, workingDirectory, flags, out processId))
        {
            return processId;
        }

        return 0;
    }

    /// <summary>Reads the current process token, or returns <see langword="null"/> when any part cannot be read.</summary>
    public static ProcessToken? ReadProcessToken()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
        {
            return null;
        }

        try
        {
            // TOKEN_USER and TOKEN_MANDATORY_LABEL both start with a pointer to their SID.
            var user = ReadTokenSid(token, TokenUser);
            var integrityLevel = ReadTokenSid(token, TokenIntegrityLevel);
            var uiAccess = ReadTokenInt32(token, TokenUiAccess);
            var sessionId = ReadTokenInt32(token, TokenSessionId);
            return user is null || integrityLevel is null || uiAccess is null || sessionId is null
                ? null
                : new ProcessToken(user, integrityLevel, uiAccess != 0, sessionId.Value);
        }
        finally
        {
            _ = CloseHandle(token);
        }
    }

    /// <summary>The window station and desktop this process draws on and automates, e.g. <c>WinSta0\Default</c>.</summary>
    public static string GetDesktopName() =>
        $"{GetObjectName(GetProcessWindowStation())}\\{GetObjectName(GetThreadDesktop(GetCurrentThreadId()))}";

    public static void AllowForeground(System.IO.Pipes.NamedPipeClientStream pipe)
    {
        if (GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var processId))
        {
            _ = AllowSetForegroundWindow(processId);
        }
    }

    private static bool TryCreateProcess(string commandLine, string? workingDirectory, uint flags, out int processId)
    {
        var startupInfo = new StartupInfo { Cb = Marshal.SizeOf<StartupInfo>() };
        var commandBuffer = (commandLine + '\0').ToCharArray();
        if (!CreateProcessW(
            null,
            commandBuffer,
            nint.Zero,
            nint.Zero,
            bInheritHandles: false,
            flags,
            nint.Zero,
            workingDirectory,
            ref startupInfo,
            out var processInfo))
        {
            processId = 0;
            return false;
        }

        _ = CloseHandle(processInfo.HProcess);
        _ = CloseHandle(processInfo.HThread);
        processId = processInfo.ProcessId;
        return true;
    }

    private static string? ReadTokenSid(nint token, int informationClass)
    {
        var buffer = GetTokenInformation(token, informationClass);
        if (buffer == nint.Zero)
        {
            return null;
        }

        try
        {
            if (!ConvertSidToStringSidW(Marshal.ReadIntPtr(buffer), out var text))
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUni(text);
            }
            finally
            {
                _ = LocalFree(text);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int? ReadTokenInt32(nint token, int informationClass)
    {
        var buffer = GetTokenInformation(token, informationClass);
        if (buffer == nint.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.ReadInt32(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Returns a buffer the caller frees with <see cref="Marshal.FreeHGlobal"/>, or zero on failure.</summary>
    private static nint GetTokenInformation(nint token, int informationClass)
    {
        _ = GetTokenInformation(token, informationClass, nint.Zero, 0, out var length);
        if (length <= 0)
        {
            return nint.Zero;
        }

        var buffer = Marshal.AllocHGlobal(length);
        if (!GetTokenInformation(token, informationClass, buffer, length, out _))
        {
            Marshal.FreeHGlobal(buffer);
            return nint.Zero;
        }

        return buffer;
    }

    private static string GetObjectName(nint handle)
    {
        if (handle == nint.Zero)
        {
            return "?";
        }

        _ = GetUserObjectInformationW(handle, UoiName, nint.Zero, 0, out var length);
        if (length <= 0)
        {
            return "?";
        }

        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            return GetUserObjectInformationW(handle, UoiName, buffer, length, out _)
                ? Marshal.PtrToStringUni(buffer) ?? "?"
                : "?";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Cb;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2;
        public nint Reserved3;
        public nint StdInput;
        public nint StdOutput;
        public nint StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint HProcess;
        public nint HThread;
        public int ProcessId;
        public int ThreadId;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessW(
        string? lpApplicationName,
        [In, Out] char[] lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfo lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(nint pipe, out uint serverProcessId);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(nint tokenHandle, int tokenInformationClass, nint tokenInformation, int tokenInformationLength, out int returnLength);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetCurrentProcess();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertSidToStringSidW(nint sid, out nint stringSid);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint LocalFree(nint memory);

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetProcessWindowStation();

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetThreadDesktop(uint threadId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetUserObjectInformationW(nint handle, int index, nint info, int length, out int lengthNeeded);

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint processId);
}
