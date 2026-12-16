using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using UIAutomationMcp.CLI;

namespace UIAutomationMcp.Tests;

public sealed class DaemonTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ServiceStreamsOutputAndPassesTheRequestContextToTheCommand()
    {
        var pipeName = NewPipeName();
        using var server = new DaemonServer(pipeName, async (args, context) =>
        {
            context.Out.Write("start x\uD83D");
            context.Out.Flush();
            context.Out.Write("\uDE00 ü\n");
            context.Out.WriteLine(string.Join('|', args));
            context.Error.WriteLine($"{context.Environment("FOO")}|{context.Environment("foo")}|{context.Environment("MISSING") ?? "null"}");
            context.Out.WriteLine(context.WorkingDirectory);
            context.Out.WriteLine(context.ResolvePath("input.json"));
            context.Out.WriteLine($"{context.IsInputRedirected}:{await context.In.ReadToEndAsync()}");
            return 7;
        }, Timeout);
        var serving = server.RunAsync();
        var workingDirectory = Path.GetTempPath();

        var (exitCode, output, error) = await RunAsync(pipeName, new DaemonRequest
        {
            Args = ["batch", "--input", "-", "two words"],
            WorkingDirectory = workingDirectory,
            Environment = new Dictionary<string, string> { ["Foo"] = "bar" },
            StdinRedirected = true,
            Stdin = "[{\"command\":\"desktop\"}]"
        });

        Assert.Equal(7, exitCode);
        Assert.Equal(
            "start x\U0001F600 ü\n"
            + "batch|--input|-|two words" + Environment.NewLine
            + workingDirectory + Environment.NewLine
            + Path.Combine(workingDirectory, "input.json") + Environment.NewLine
            + "True:[{\"command\":\"desktop\"}]" + Environment.NewLine,
            output);
        Assert.Equal("bar|bar|null" + Environment.NewLine, error);

        server.RequestStop();
        Assert.True(await serving.WaitAsync(Timeout));
    }

    [Fact]
    public void ConnectingWithoutServiceReturnsAtOnce()
    {
        var timer = Stopwatch.StartNew();

        using var pipe = DaemonClient.TryConnect(NewPipeName());

        Assert.Null(pipe);
        Assert.True(timer.ElapsedMilliseconds < 1000, $"Connect took {timer.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task RequestTheServiceRejectsBeforeAcceptingIsLeftToTheClient()
    {
        var pipeName = NewPipeName();
        var runs = 0;
        using var server = new DaemonServer(pipeName, (_, _) => Task.FromResult(Interlocked.Increment(ref runs)), Timeout);
        var serving = server.RunAsync();

        using var pipe = DaemonClient.TryConnect(pipeName)!;
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await DaemonClient.RunAsync(pipe, Encoding.UTF8.GetBytes("{\"protocol\":1,\"args\":[]}"), output, error);

        Assert.Null(exitCode);
        Assert.Equal(0, runs);
        Assert.Empty(output.ToString());
        Assert.Empty(error.ToString());

        server.RequestStop();
        Assert.True(await serving.WaitAsync(Timeout));
    }

    [Fact]
    public async Task ConnectionLostAfterAcceptanceFailsInsteadOfRunningTheCommandAgain()
    {
        var pipeName = NewPipeName();
        await using var fake = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var serving = Task.Run(async () =>
        {
            await fake.WaitForConnectionAsync();
            _ = await DaemonFrame.ReadAsync(fake, CancellationToken.None);
            await DaemonFrame.WriteAsync(fake, DaemonFrame.Accepted, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
            await DaemonFrame.WriteAsync(fake, DaemonFrame.Output, Encoding.UTF8.GetBytes("partial\n"), CancellationToken.None);
            // Like a crashed service: the handle closes without a disconnect.
            fake.Dispose();
        });

        using var pipe = DaemonClient.TryConnect(pipeName)!;
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await DaemonClient.RunAsync(pipe, Request(["focused"]).Serialize(), output, error);
        await serving.WaitAsync(Timeout);

        Assert.Equal(1, exitCode);
        Assert.Equal("partial\n", output.ToString());
        Assert.Equal(DaemonClient.ConnectionLostMessage + Environment.NewLine, error.ToString());
    }

    [Fact]
    public async Task ServiceRunsRequestsConcurrently()
    {
        var pipeName = NewPipeName();
        var bothRunning = new CountdownEvent(2);
        using var server = new DaemonServer(pipeName, (args, context) =>
        {
            bothRunning.Signal();
            var overlapped = bothRunning.Wait(Timeout);
            context.Out.WriteLine($"{args[0]}:{overlapped}");
            return Task.FromResult(0);
        }, Timeout);
        var serving = server.RunAsync();

        var results = await Task.WhenAll(
            RunAsync(pipeName, Request(["first"])),
            RunAsync(pipeName, Request(["second"]))).WaitAsync(Timeout);

        Assert.Equal("first:True" + Environment.NewLine, results[0].Output);
        Assert.Equal("second:True" + Environment.NewLine, results[1].Output);

        server.RequestStop();
        Assert.True(await serving.WaitAsync(Timeout));
    }

    [Fact]
    public async Task IdleServiceStopsAndStatusDoesNotKeepItAlive()
    {
        var pipeName = NewPipeName();
        using var server = new DaemonServer(pipeName, (_, _) => Task.FromResult(0), TimeSpan.FromMilliseconds(300));
        var serving = server.RunAsync();

        var status = await DaemonClient.RequestAsync(pipeName, DaemonFrame.Status, Timeout);

        Assert.Equal(Environment.ProcessId, status!.Value.GetProperty("pid").GetInt32());
        Assert.Equal(pipeName, status.Value.GetProperty("pipe").GetString());
        Assert.True(await serving.WaitAsync(Timeout));
        Assert.Null(DaemonClient.TryConnect(pipeName));
    }

    [Fact]
    public async Task StopRequestEndsTheServiceAfterRunningCommandsFinish()
    {
        var pipeName = NewPipeName();
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        using var server = new DaemonServer(pipeName, async (_, context) =>
        {
            started.SetResult();
            await release.Task;
            context.Out.WriteLine("finished");
            return 0;
        }, Timeout);
        var serving = server.RunAsync();

        var running = RunAsync(pipeName, Request(["focused"]));
        await started.Task.WaitAsync(Timeout);
        var answer = await DaemonClient.RequestAsync(pipeName, DaemonFrame.Stop, Timeout);
        Assert.True(answer!.Value.GetProperty("stopping").GetBoolean());
        Assert.NotSame(serving, await Task.WhenAny(serving, Task.Delay(500)));

        release.SetResult();

        Assert.Equal("finished" + Environment.NewLine, (await running.WaitAsync(Timeout)).Output);
        Assert.True(await serving.WaitAsync(Timeout));
    }

    [Fact]
    public async Task SecondServiceOnTheSamePipeReportsThatOneIsRunning()
    {
        var pipeName = NewPipeName();
        using var first = new DaemonServer(pipeName, (_, _) => Task.FromResult(0), Timeout);
        var serving = first.RunAsync();
        using var second = new DaemonServer(pipeName, (_, _) => Task.FromResult(0), Timeout);

        Assert.False(await second.RunAsync().WaitAsync(Timeout));

        first.RequestStop();
        Assert.True(await serving.WaitAsync(Timeout));
    }

    [Fact]
    public void FingerprintFollowsProcessWideSettingsButNotPerRequestOnes()
    {
        var baseDirectory = Path.GetTempPath();
        Dictionary<string, string> baseline = new() { ["PATH"] = @"C:\Windows", ["FOO"] = "1", ["UIAMCP_DECISIONS"] = "off" };
        string Fingerprint(Dictionary<string, string> environment, string desktop = @"WinSta0\Default") =>
            DaemonPipe.ComputeFingerprint(environment, baseDirectory, desktop);
        Dictionary<string, string> With(string name, string value) => new(baseline) { [name] = value };

        var expected = Fingerprint(baseline);

        Assert.Equal(expected, Fingerprint(With("FOO", "2")));
        Assert.Equal(expected, Fingerprint(With("UIAMCP_DECISIONS", "on")));
        Assert.Equal(expected, Fingerprint(With("UIAMCP_DECISION_CONFIG", @"C:\other.json")));
        Assert.Equal(expected, Fingerprint(new() { ["path"] = @"C:\Windows", ["FOO"] = "1" }));
        Assert.NotEqual(expected, Fingerprint(With("PATH", @"C:\Other")));
        Assert.NotEqual(expected, Fingerprint(With("HTTPS_PROXY", "http://proxy:8080")));
        Assert.NotEqual(expected, Fingerprint(With("gh_token", "secret")));
        Assert.NotEqual(expected, Fingerprint(With("UIAMCP_PARALLEL_SEARCH", "off")));
        Assert.NotEqual(expected, Fingerprint(baseline, @"WinSta0\Winlogon"));
    }

    [Theory]
    [InlineData(new[] { "batch" }, true, true)]
    [InlineData(new[] { "batch" }, false, false)]
    [InlineData(new[] { "batch", "--input", "-" }, false, true)]
    [InlineData(new[] { "batch", "--input", "commands.json" }, true, false)]
    [InlineData(new[] { "batch", "--compact=maybe" }, true, false)]
    [InlineData(new[] { "focused" }, true, false)]
    public void ClientReadsStandardInputExactlyWhenTheCommandWould(string[] args, bool redirected, bool expected) =>
        Assert.Equal(expected, CliHost.ReadsStandardInput(args[0], args, redirected));

    [Theory]
    [InlineData("help")]
    [InlineData("--version")]
    [InlineData("-v")]
    [InlineData("")]
    public void InformationalCommandsNeverUseTheService(string command) =>
        Assert.False(CliHost.UsesService(command, command.Length == 0 ? [] : [command]));

    [Fact]
    public void HelpFlagKeepsCommandsInProcess() =>
        Assert.False(CliHost.UsesService("find", ["find", "--help"]));

    [Fact]
    public void RequestsWithInvalidUtf16AreNotSent()
    {
        var request = Request(["find", "--name", "\uD800"]);

        Assert.ThrowsAny<ArgumentException>(() => request.Serialize());
    }

    [Fact]
    public void RequestsWithARelativeWorkingDirectoryAreRejected()
    {
        var payload = new DaemonRequest
        {
            Args = ["focused"],
            WorkingDirectory = "relative",
            Environment = new Dictionary<string, string>()
        }.Serialize();

        Assert.Throws<InvalidDataException>(() => DaemonRequest.Parse(payload));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[{\"command\":\"desktop\"}]\n\U0001F600")]
    public void RequestsRoundTripExactly(string? stdin)
    {
        var request = new DaemonRequest
        {
            Args = ["find", "", "--name", "Größe ✓ \U0001D11E"],
            WorkingDirectory = @"C:\Users\test",
            Environment = new Dictionary<string, string> { ["Path"] = @"C:\Windows", ["EMPTY"] = "" },
            StdinRedirected = true,
            Stdin = stdin
        };

        var parsed = DaemonRequest.Parse(request.Serialize());

        Assert.Equal(request.Args, parsed.Args);
        Assert.Equal(request.WorkingDirectory, parsed.WorkingDirectory);
        Assert.Equal(@"C:\Windows", parsed.Environment["PATH"]);
        Assert.Equal("", parsed.Environment["empty"]);
        Assert.Equal(2, parsed.Environment.Count);
        Assert.True(parsed.StdinRedirected);
        Assert.Equal(stdin, parsed.Stdin);
    }

    [Fact]
    public void MalformedRequestsAreRejected()
    {
        var payload = Request(["focused"]).Serialize();
        byte[] trailing = [.. payload, 0];
        var oversizedCount = payload.ToArray();
        BitConverter.GetBytes(int.MaxValue).CopyTo(oversizedCount, 4);

        Assert.Throws<InvalidDataException>(() => DaemonRequest.Parse(payload.AsMemory(0, payload.Length - 1)));
        Assert.Throws<InvalidDataException>(() => DaemonRequest.Parse(trailing));
        Assert.Throws<InvalidDataException>(() => DaemonRequest.Parse(oversizedCount));
    }

    [Fact]
    public void ProcessTokenMatchesTheFrameworkView()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();

        var token = ProcessToken.Value;

        Assert.NotNull(token);
        Assert.Equal(identity.User!.Value, token.UserSid);
        Assert.Equal(process.SessionId, token.SessionId);
        Assert.StartsWith("S-1-16-", token.IntegrityLevelSid, StringComparison.Ordinal);
        Assert.Equal($"uiamcp-{identity.User.Value}-s{process.SessionId}-", DaemonPipe.GetUserPrefix());
    }

    [Fact]
    public async Task TokenCacheRefreshesAfterItsLifetimeAndWhenTheGitHubCliAccountChanges()
    {
        var fetches = 0;
        var time = new ManualTime();
        var stamp = "login-1";
        var cache = new GitHubTokenCache(
            (_, _) => Task.FromResult($"token-{++fetches}"),
            TimeSpan.FromMinutes(10),
            time,
            () => stamp);

        var first = await cache.GetAsync(null, CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(9));
        var reused = await cache.GetAsync(null, CancellationToken.None);
        stamp = "login-2";
        var afterSwitch = await cache.GetAsync(null, CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(10));
        var afterLifetime = await cache.GetAsync(null, CancellationToken.None);

        Assert.Equal("token-1", first);
        Assert.Equal("token-1", reused);
        Assert.Equal("token-2", afterSwitch);
        Assert.Equal("token-3", afterLifetime);
    }

    private static string NewPipeName() => $"uiamcp-test-{Guid.NewGuid():N}";

    private static DaemonRequest Request(string[] args) => new()
    {
        Args = args,
        WorkingDirectory = Path.GetTempPath(),
        Environment = new Dictionary<string, string>()
    };

    private static async Task<(int? ExitCode, string Output, string Error)> RunAsync(string pipeName, DaemonRequest request)
    {
        using var pipe = DaemonClient.TryConnect(pipeName) ?? throw new InvalidOperationException("No service.");
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await DaemonClient.RunAsync(pipe, request.Serialize(), output, error);
        return (exitCode, output.ToString(), error.ToString());
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
