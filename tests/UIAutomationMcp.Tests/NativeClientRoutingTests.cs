using System.IO.Pipes;
using System.Text;
using UIAutomationMcp.CLI;
using UIAutomationMcp.CLI.Native;

namespace UIAutomationMcp.Tests;

public sealed class NativeClientRoutingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task DiagnosticsAreSilentWhenNotEnabled()
    {
        var diagnostics = new StringWriter();
        var result = await NativeClientRouter.RunAsync(
            daemonEligible: false,
            readsStandardInput: false,
            TextReader.Null,
            () => Task.FromResult<Stream?>(null),
            (_, _) => Task.FromResult<int?>(0),
            _ => Task.FromResult(0),
            diagnostics,
            diagnosticsEnabled: false);

        Assert.Equal(0, result);
        Assert.Empty(diagnostics.ToString());
    }

    [Fact]
    public async Task SuccessfulDaemonRouteForwardsBufferedStdinAsBomFreeUtf8()
    {
        const string stdin = """{"command":"desktop"}""" + "\n";
        var pipeName = NewPipeName();
        await using var server = NewServer(pipeName);
        var clientTimeout = new CancellationTokenSource(Timeout);
        var serving = StartFakeServer(server, async cancellationToken =>
        {
            var frame = await DaemonFrame.ReadAsync(server, cancellationToken);
            Assert.NotNull(frame);
            Assert.Equal(DaemonFrame.Run, frame.Value.Type);
            var request = DaemonRequest.Parse(frame.Value.Payload);
            Assert.Equal(["batch", "--input", "-"], request.Args);
            Assert.True(request.StdinRedirected);
            Assert.Equal(stdin, request.Stdin);
            Assert.False(ContainsSequence(frame.Value.Payload, [0xEF, 0xBB, 0xBF]));
            await DaemonFrame.WriteAsync(server, DaemonFrame.Accepted, ReadOnlyMemory<byte>.Empty, cancellationToken);
            await DaemonFrame.WriteAsync(server, DaemonFrame.Exit, BitConverter.GetBytes(0), cancellationToken);
        });

        var diagnostics = new StringWriter();
        var managedCalls = 0;
        var result = await NativeClientRouter.RunAsync(
            daemonEligible: true,
            readsStandardInput: true,
            new StringReader(stdin),
            () => ConnectAsync(pipeName),
            (pipe, bufferedStdin) => RunDaemonAsync(pipe, bufferedStdin, clientTimeout.Token),
            _ =>
            {
                managedCalls++;
                return Task.FromResult(99);
            },
            diagnostics,
            diagnosticsEnabled: true);
        await serving.WaitAsync(Timeout);

        Assert.Equal(0, result);
        Assert.Equal(0, managedCalls);
        Assert.Equal("uiamcp-fast: route=daemon" + Environment.NewLine, diagnostics.ToString());
    }

    [Fact]
    public async Task PipeClosedBeforeAcceptanceFallsBackWithBufferedStdin()
    {
        const string stdin = """{"command":"desktop"}""";
        var pipeName = NewPipeName();
        await using var server = NewServer(pipeName);
        var clientTimeout = new CancellationTokenSource(Timeout);
        var serving = StartFakeServer(server, async cancellationToken =>
        {
            _ = await DaemonFrame.ReadAsync(server, cancellationToken);
        });

        var diagnostics = new StringWriter();
        string? fallbackInput = null;
        var result = await NativeClientRouter.RunAsync(
            daemonEligible: true,
            readsStandardInput: true,
            new StringReader(stdin),
            () => ConnectAsync(pipeName),
            (pipe, bufferedStdin) => RunDaemonAsync(pipe, bufferedStdin, clientTimeout.Token),
            bufferedStdin =>
            {
                fallbackInput = bufferedStdin;
                return Task.FromResult(23);
            },
            diagnostics,
            diagnosticsEnabled: true);
        await serving.WaitAsync(Timeout);

        Assert.Equal(23, result);
        Assert.Equal(stdin, fallbackInput);
        Assert.Equal("uiamcp-fast: route=managed reason=service-did-not-accept" + Environment.NewLine, diagnostics.ToString());
    }

    [Fact]
    public async Task ManagedFallbackRunsValidBatchWithBufferedStdinInChildProcess()
    {
        const string stdin = """{"command":"decision status Café ✓"}""" + "\n";
        string[] batchArgs = ["batch", "--input", "-", "--stop-on-error"];
        var executable = Path.Combine(AppContext.BaseDirectory, "uiamcp.exe");
        Assert.True(File.Exists(executable), $"Managed CLI apphost not found: {executable}");

        var pipeName = NewPipeName();
        await using var server = NewServer(pipeName);
        using var clientTimeout = new CancellationTokenSource(Timeout);
        var serving = StartFakeServer(server, async cancellationToken =>
        {
            _ = await DaemonFrame.ReadAsync(server, cancellationToken);
        });

        var result = await NativeClientRouter.RunAsync(
            daemonEligible: true,
            readsStandardInput: true,
            new StringReader(stdin),
            () => ConnectAsync(pipeName),
            (pipe, bufferedStdin) => NativeClientRouter.ExecuteDaemonAsync(
                pipe,
                batchArgs,
                bufferedStdin,
                stdinRedirected: true,
                TextWriter.Null,
                TextWriter.Null,
                new Dictionary<string, string>(),
                clientTimeout.Token),
            bufferedStdin => NativeClientRouter.RunManagedAsync(
                batchArgs,
                executable,
                AppContext.BaseDirectory,
                bufferedStdin,
                new Dictionary<string, string?>
                {
                    ["UIAMCP_DAEMON"] = "off",
                    ["UIAMCP_DECISIONS"] = "off",
                    ["UIAMCP_DECISION_CONFIG"] = Path.Combine(AppContext.BaseDirectory, $"native-client-test-{Guid.NewGuid():N}.json")
                },
                clientTimeout.Token),
            TextWriter.Null,
            diagnosticsEnabled: false);
        await serving.WaitAsync(Timeout);

        Assert.Equal(0, result);
    }

    [Fact]
    public async Task ManagedFallbackWritesExactBomFreeUtf8ToChildStdin()
    {
        const string stdin = """{"command":"decision status Café ✓"}""" + "\n";
        var executable = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32",
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        Assert.True(File.Exists(executable), $"PowerShell executable not found: {executable}");

        var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes(stdin));
        var script = $$"""
            $expected = '{{expected}}'
            $memory = [System.IO.MemoryStream]::new()
            $buffer = [byte[]]::new(4096)
            $stream = [Console]::OpenStandardInput()
            while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                $memory.Write($buffer, 0, $read)
            }
            if ([Convert]::ToBase64String($memory.ToArray()) -cne $expected) {
                exit 23
            }
            exit 0
            """;

        using var timeout = new CancellationTokenSource(Timeout);
        var result = await NativeClientRouter.RunManagedAsync(
            ["-NoProfile", "-NonInteractive", "-Command", script],
            executable,
            AppContext.BaseDirectory,
            stdin,
            cancellationToken: timeout.Token);

        Assert.Equal(0, result);
    }

    [Fact]
    public async Task ConnectionLostAfterAcceptanceDoesNotReplayToManagedCli()
    {
        var pipeName = NewPipeName();
        await using var server = NewServer(pipeName);
        using var clientTimeout = new CancellationTokenSource(Timeout);
        var serving = StartFakeServer(server, async cancellationToken =>
        {
            _ = await DaemonFrame.ReadAsync(server, cancellationToken);
            await DaemonFrame.WriteAsync(server, DaemonFrame.Accepted, ReadOnlyMemory<byte>.Empty, cancellationToken);
            await DaemonFrame.WriteAsync(server, DaemonFrame.Output, Encoding.UTF8.GetBytes("partial\n"), cancellationToken);
        });

        var diagnostics = new StringWriter();
        var managedCalls = 0;
        var output = new StringWriter();
        var error = new StringWriter();
        var result = await NativeClientRouter.RunAsync(
            daemonEligible: true,
            readsStandardInput: false,
            TextReader.Null,
            () => ConnectAsync(pipeName),
            (pipe, _) => NativeClientRouter.ExecuteDaemonAsync(
                pipe,
                ["focused"],
                null,
                stdinRedirected: false,
                output,
                error,
                new Dictionary<string, string>(),
                clientTimeout.Token),
            _ =>
            {
                managedCalls++;
                return Task.FromResult(23);
            },
            diagnostics,
            diagnosticsEnabled: true);
        await serving.WaitAsync(Timeout);

        Assert.Equal(1, result);
        Assert.Equal(0, managedCalls);
        Assert.Equal("partial\n", output.ToString());
        Assert.Equal(DaemonClient.ConnectionLostMessage + Environment.NewLine, error.ToString());
        Assert.Equal("uiamcp-fast: route=daemon" + Environment.NewLine, diagnostics.ToString());
    }

    private static NamedPipeServerStream NewServer(string pipeName) =>
        new(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static Task StartFakeServer(NamedPipeServerStream server, Func<CancellationToken, Task> handleConnected) =>
        Task.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(Timeout);
            try
            {
                await server.WaitForConnectionAsync(timeout.Token);
                await handleConnected(timeout.Token);
            }
            finally
            {
                await server.DisposeAsync();
            }
        });

    private static async Task<Stream?> ConnectAsync(string pipeName)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync((int)Timeout.TotalMilliseconds);
        return pipe;
    }

    private static bool ContainsSequence(byte[] bytes, byte[] sequence)
    {
        for (var index = 0; index <= bytes.Length - sequence.Length; index++)
        {
            if (bytes.AsSpan(index, sequence.Length).SequenceEqual(sequence))
            {
                return true;
            }
        }

        return false;
    }

    private static Task<int?> RunDaemonAsync(Stream pipe, string? stdin, CancellationToken cancellationToken) =>
        NativeClientRouter.ExecuteDaemonAsync(
            pipe,
            ["batch", "--input", "-"],
            stdin,
            stdinRedirected: stdin is not null,
            TextWriter.Null,
            TextWriter.Null,
            new Dictionary<string, string>(),
            cancellationToken);

    private static string NewPipeName() => $"uiamcp-native-test-{Guid.NewGuid():N}";
}
