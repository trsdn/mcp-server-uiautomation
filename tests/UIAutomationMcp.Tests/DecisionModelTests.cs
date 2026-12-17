using System.Text.Json;
using UIAutomationMcp.CLI;
using UIAutomationMcp.ComInterop;
using UIAutomationMcp.Service;

namespace UIAutomationMcp.Tests;

public sealed class DecisionModelTests
{
    private static readonly IReadOnlyDictionary<string, string> Choices =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["e1"] = "Save button",
            ["none"] = "No suitable candidate"
        };

    [Fact]
    public async Task ChoosesActionAndTargetInOneRequestWithoutDisclosingLocalIds()
    {
        var handler = new RecordingHandler(
            """{"answers":{"q1":{"choice":"c0","confidence":0.98},"q0":{"choice":"c1","confidence":0.9}}}""");
        using var http = new HttpClient(handler);
        var endpoint = new DecisionEndpoint(new Uri("http://localhost:8080"), "systemone", "test", "none", null);
        var result = JsonSerializer.SerializeToElement(await DecisionRouter.ChooseAsync(endpoint, "Duplicate the budget slide",
            """{"slide":{"local-47":"Intro","local-81":"Budget"},"action":{"duplicate":"Duplicate","hide":"Hide"}}""",
            null, null, 0.75, httpClient: http));
        Assert.Equal(1, handler.Calls);
        Assert.DoesNotContain("local-", handler.Body!, StringComparison.Ordinal);
        Assert.Equal("local-81", result.GetProperty("selections").GetProperty("slide").GetString());
        Assert.Equal("duplicate", result.GetProperty("selections").GetProperty("action").GetString());
    }

    [Theory]
    [InlineData("""{"answers":[{"name":"q0","choice":"c0","confidence":1}]}""")]
    [InlineData("""{"answers":[{"name":"q0","choice":"c0","confidence":1},{"name":"q1","choice":"c0","confidence":0.7}]}""")]
    [InlineData("""{"answers":[{"name":"q0","choice":"c0","confidence":1},{"name":"q1","choice":"none","confidence":1}]}""")]
    [InlineData("""{"answers":[{"name":"q0","choice":"c0","confidence":1},{"name":"q1","choice":"c0","confidence":1},{"name":"q1","choice":"c1","confidence":1}]}""")]
    public async Task MissingUncertainOrAmbiguousAnswersDoNotExposeAPartialSelection(string reply)
    {
        var handler = new RecordingHandler(reply);
        using var http = new HttpClient(handler);
        var endpoint = new DecisionEndpoint(new Uri("http://localhost:8080"), "decisions", "test", "none", null);
        var result = JsonSerializer.SerializeToElement(await DecisionRouter.ChooseAsync(endpoint, "Read budget",
            """{"slide":{"a":"Budget"},"action":{"read":"Read","hide":"Hide"}}""", null, null, 0.75, httpClient: http));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(2, JsonSerializer.Deserialize<JsonElement>(handler.Body!).GetProperty("questions").GetArrayLength());
        Assert.Equal("abstained", result.GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("selections").ValueKind);
    }

    [Theory]
    [InlineData("paragraph", """{"totalCount":1,"paragraphs":[{"index":3,"text":"Budget"}]}""", "3")]
    [InlineData("slide", """{"slides":[{"slideIndex":5,"name":"Budget","notes":"not sent"}]}""", "5")]
    [InlineData("page", """{"pages":[{"pageIndex":7,"name":"Budget"}]}""", "7")]
    [InlineData("sheet", """{"worksheets":[{"index":1,"name":"Budget"}]}""", "Budget")]
    public void MapsOnlyRelevantOfficeMetadata(string category, string json, string key)
    {
        var targets = DecisionRouter.Targets(category, JsonSerializer.Deserialize<JsonElement>(json));
        Assert.EndsWith(": Budget", targets[key], StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsIncompleteWordListings()
    {
        var listing = JsonSerializer.Deserialize<JsonElement>("""{"totalCount":5,"paragraphs":[{"index":1,"text":"Intro"}]}""");
        Assert.Throws<ArgumentException>(() => DecisionRouter.Targets("paragraph", listing));
    }

    [Fact]
    public void ParsesChoiceAnswerFromDecisionApiArray()
    {
        using var document = JsonDocument.Parse(
            """{"answers":[{"name":"decision","choice":"e1","confidence":0.92,"probabilities":[{"value":"e1","probability":0.92},{"value":"none","probability":0.08}]}]}""");

        var result = DecisionModelClient.ParseChoiceResponse(document.RootElement, "gpt-6-luna-decisions", Choices);

        Assert.False(result.Refused);
        Assert.Equal("e1", result.Value);
        Assert.Equal(0.92, result.Confidence);
        Assert.Equal(0.08, result.Probabilities!["none"]);
    }

    [Fact]
    public void ParsesChoiceAnswerFromSystemOneObject()
    {
        using var document = JsonDocument.Parse(
            """{"answers":{"decision":{"choice":"none","confidence":0.8,"probabilities":{"e1":0.2,"none":0.8}}}}""");

        var result = DecisionModelClient.ParseChoiceResponse(document.RootElement, "microsoft-decision-1-1", Choices);

        Assert.False(result.Refused);
        Assert.Equal("none", result.Value);
        Assert.Equal(0.8, result.Probabilities!["none"]);
    }

    [Fact]
    public void RefusesUnknownChoiceInsteadOfReturningAnActionableAnswer()
    {
        using var document = JsonDocument.Parse(
            """{"answers":{"decision":{"choice":"close-everything","confidence":1}}}""");

        var result = DecisionModelClient.ParseChoiceResponse(document.RootElement, "microsoft-decision-1-1", Choices);

        Assert.True(result.Refused);
        Assert.Null(result.Value);
    }

    [Theory]
    [InlineData("""{"answers":[{"name":"verified","probability":0.91}]}""", 0.91)]
    [InlineData("""{"answers":{"verified":{"noul":0.12}}}""", 0.12)]
    public void ParsesPredicateProbabilityFromBothDecisionEndpoints(string json, double expected)
    {
        using var document = JsonDocument.Parse(json);

        var result = DecisionModelClient.ParsePredicateResponse(document.RootElement, "decision-model");

        Assert.False(result.Refused);
        Assert.Equal(expected, result.Confidence);
    }

    [Theory]
    [InlineData("0.5", 0.5)]
    [InlineData("0.75", 0.75)]
    [InlineData("1", 1)]
    public void ParsesDecisionThresholdInvariantly(string text, double expected)
    {
        var input = new CliInput(["--threshold", text]);

        Assert.Equal(expected, DecisionCommands.ParseThreshold(input));
    }

    [Theory]
    [InlineData("0.49")]
    [InlineData("1.01")]
    [InlineData("NaN")]
    [InlineData("0,75")]
    public void RejectsInvalidDecisionThreshold(string text)
    {
        var input = new CliInput(["--threshold", text]);

        Assert.Throws<ArgumentException>(() => DecisionCommands.ParseThreshold(input));
    }

    [Fact]
    public async Task PickRequiresExplicitCloudConsentBeforeReadingTheDesktop()
    {
        var input = new CliInput(["--goal", "click save", "--handle", "0x1"]);
        var state = EnabledState(UnreachableEndpoint("https://decide.invalid/v1/decisions"));

        var error = await Assert.ThrowsAsync<ArgumentException>(
            () => DecisionCommands.PickAsync(input, new UiAutomationService(), state));

        Assert.Contains("--allow-cloud", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecisionCommandsAreOffUntilEnabled()
    {
        using var config = new TemporaryConfig();
        var defaults = DecisionConfiguration.Load(config.Environment());
        var state = defaults with { Settings = UnreachableEndpoint("http://127.0.0.1:9/v1/decisions") };
        var input = new CliInput(["--goal", "click save", "--handle", "0x1", "--allow-cloud"]);

        var error = await Assert.ThrowsAsync<ArgumentException>(
            () => DecisionCommands.PickAsync(input, new UiAutomationService(), state));

        Assert.False(defaults.Enabled);
        Assert.Equal("default", defaults.EnabledSource);
        Assert.Contains("uiamcp decision enable", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnvironmentSwitchOverridesThePersistedSwitch()
    {
        using var config = new TemporaryConfig();
        DecisionConfiguration.RunCommand(new CliInput(["enable"]), config.Environment());

        var forcedOff = DecisionConfiguration.Load(config.Environment(("UIAMCP_DECISIONS", "off")));

        Assert.True(DecisionConfiguration.Load(config.Environment()).Enabled);
        Assert.False(forcedOff.Enabled);
        Assert.Equal("environment", forcedOff.EnabledSource);
    }

    [Fact]
    public void SetPersistsACustomEndpointAndSwitchingAuthDropsTheGitHubAccount()
    {
        using var config = new TemporaryConfig();
        DecisionConfiguration.RunCommand(new CliInput(["set", "--account", "octocat"]), config.Environment());

        DecisionConfiguration.RunCommand(
            new CliInput(["set", "--endpoint", "https://decide.contoso.example/v1/decisions", "--format", "decisions", "--model", "contoso-decide", "--auth", "env:CONTOSO_TOKEN"]),
            config.Environment());
        var settings = DecisionConfiguration.Load(config.Environment()).Settings;

        Assert.Equal("https://decide.contoso.example/v1/decisions", settings.Endpoint);
        Assert.Equal("decisions", settings.Format);
        Assert.Equal("contoso-decide", settings.Model);
        Assert.Equal("env:CONTOSO_TOKEN", settings.Auth);
        Assert.Null(settings.Account);
        Assert.False(settings.Enabled);
    }

    [Theory]
    [InlineData("http://localhost:8080/v1/decisions", false)]
    [InlineData("http://127.0.0.1:8080/v1/decisions", false)]
    [InlineData("https://decide.contoso.example/v1/decisions", true)]
    public void OnlyNonLoopbackEndpointsRequireCloudConsent(string endpoint, bool requiresConsent)
    {
        var state = EnabledState(new DecisionSettings { Endpoint = endpoint, Format = "decisions", Model = "m", Auth = "none" });

        var resolve = () => DecisionConfiguration.ResolveForCall(state, new CliInput([]));

        if (requiresConsent)
        {
            Assert.Contains("--allow-cloud", Assert.Throws<ArgumentException>(resolve).Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.True(resolve().IsLoopback);
        }
    }

    [Theory]
    [InlineData("https://decide.contoso.example/v1/decisions", "gh")]
    [InlineData("http://decide.contoso.example/v1/decisions", "none")]
    [InlineData("https://user:secret@decide.contoso.example/v1/decisions", "none")]
    [InlineData("https://api.githubcopilot.com.contoso.example/v1/decisions", "gh")]
    public void RejectsEndpointsThatWouldLeakCredentials(string endpoint, string auth)
    {
        var settings = new DecisionSettings { Endpoint = endpoint, Format = "decisions", Model = "m", Auth = auth };

        Assert.Throws<ArgumentException>(() => DecisionConfiguration.Validate(settings));
    }

    [Fact]
    public async Task CustomEndpointReceivesItsFormatAndTokenWithoutCopilotHeaders()
    {
        var handler = new RecordingHandler(
            """{"answers":[{"name":"decision","choice":"e1","confidence":0.9,"probabilities":[{"value":"e1","probability":0.9},{"value":"none","probability":0.1}]}]}""");
        var endpoint = DecisionConfiguration.Validate(new DecisionSettings
        {
            Endpoint = "http://127.0.0.1:5199/v1/decisions",
            Format = "decisions",
            Model = "local-decider",
            Auth = "env:LOCAL_DECIDER_TOKEN"
        });
        var client = new DecisionModelClient(
            endpoint,
            new HttpClient(handler),
            name => name == "LOCAL_DECIDER_TOKEN" ? "local-token" : null);

        var answer = await client.ChooseAsync("Goal: save", "Choose one", Choices);

        Assert.Equal("e1", answer.Value);
        Assert.Equal(new Uri("http://127.0.0.1:5199/v1/decisions"), handler.Request!.RequestUri);
        Assert.Equal("Bearer local-token", handler.Request.Headers.Authorization!.ToString());
        Assert.False(handler.Request.Headers.Contains("Copilot-Integration-Id"));
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("local-decider", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("Goal: save", body.RootElement.GetProperty("input").GetString());
        Assert.Equal("choice", body.RootElement.GetProperty("questions")[0].GetProperty("type").GetString());
    }

    [Fact]
    public void ChoiceConfidenceIsTheChosenOptionsProbabilityNotTheMargin()
    {
        using var document = JsonDocument.Parse(
            """{"model":"microsoft-decision-1.1","answers":{"decision":{"type":"choice","choice":"e1","confidence":0.7737946093987877,"probabilities":{"e1":0.8868973046993939,"none":0.11310269530060627}}}}""");

        var result = DecisionModelClient.ParseChoiceResponse(document.RootElement, "microsoft-decision-1-1", Choices);

        Assert.Equal(0.8868973046993939, result.Confidence);
    }

    [Fact]
    public void SelectedLocatorNarrowsToTheTopLevelWindowAndMatchesOnlyRealUiaNames()
    {
        var origin = new UiAutomationSearchRequest { DesktopRoot = true };
        var recovered = new UiAutomationElementSummary { Name = "Save", NameSource = "legacy", ClassName = "Button", ControlType = 50000, ProcessId = 42 };
        var named = new UiAutomationElementSummary { Name = "Save", NameSource = "uia", ClassName = "Button", ControlType = 50000, ProcessId = 42 };

        var narrowed = DecisionCommands.BuildSelectedLocator(origin, recovered, 0x1234);
        var desktopWide = DecisionCommands.BuildSelectedLocator(origin, named);

        Assert.False(narrowed.DesktopRoot);
        Assert.Equal(0x1234, narrowed.WindowHandle);
        Assert.Null(narrowed.Name);
        Assert.Equal("Button", narrowed.ClassName);
        Assert.True(desktopWide.DesktopRoot);
        Assert.Null(desktopWide.WindowHandle);
        Assert.Equal("Save", desktopWide.Name);
    }

    [Fact]
    public async Task GitHubTokenCacheSharesOneLookupAndRetriesAfterFailureOrRejection()
    {
        var fetches = 0;
        var cache = new GitHubTokenCache((_, _) => ++fetches == 1
            ? Task.FromException<string>(new InvalidOperationException("gh not signed in"))
            : Task.FromResult($"token-{fetches}"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(null, CancellationToken.None));
        var first = await cache.GetAsync(null, CancellationToken.None);
        var reused = await cache.GetAsync(null, CancellationToken.None);
        cache.Invalidate(null, "some-other-token");
        var stillReused = await cache.GetAsync(null, CancellationToken.None);
        cache.Invalidate(null, first);
        var refreshed = await cache.GetAsync(null, CancellationToken.None);

        Assert.Equal("token-2", first);
        Assert.Equal(first, reused);
        Assert.Equal(first, stillReused);
        Assert.Equal("token-3", refreshed);
        Assert.Equal(3, fetches);
    }

    [Fact]
    public async Task PrefetchedGitHubTokenIsUsedOnceAndDroppedWhenTheEndpointRejectsIt()
    {
        var fetches = 0;
        var cache = new GitHubTokenCache((_, _) => Task.FromResult($"token-{++fetches}"));
        var handler = new RecordingHandler("{}", System.Net.HttpStatusCode.Unauthorized);
        var endpoint = DecisionConfiguration.Validate(new DecisionSettings
        {
            Endpoint = "https://api.githubcopilot.com/v1/decisions",
            Format = "decisions",
            Model = "test-only",
            Auth = "gh"
        });
        var client = new DecisionModelClient(endpoint, new HttpClient(handler), _ => null, cache);

        client.PrefetchCredentials();
        await Assert.ThrowsAsync<HttpRequestException>(() => client.ChooseAsync("Goal: save", "Choose one", Choices));

        Assert.Equal("Bearer token-1", handler.Request!.Headers.Authorization!.ToString());
        Assert.Equal(1, fetches);
        Assert.Equal("token-2", await cache.GetAsync(null, CancellationToken.None));
    }

    [Theory]
    [InlineData("set")]
    [InlineData("set --help")]
    [InlineData("set -h")]
    [InlineData("set --model")]
    public void DecisionSetWithoutOptionsOrWithHelpShowsUsageAndWritesNothing(string command)
    {
        using var config = new TemporaryConfig();

        var error = Assert.Throws<ArgumentException>(
            () => DecisionConfiguration.RunCommand(new CliInput(command.Split(' ')), config.Environment()));

        Assert.Contains("uiamcp decision set", error.Message, StringComparison.Ordinal);
        Assert.Contains("--escalate", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(DecisionConfiguration.GetConfigPath(config.Environment())));
    }

    [Fact]
    public void DecisionHelpDoesNotChangeAnExistingConfiguration()
    {
        using var config = new TemporaryConfig();
        DecisionConfiguration.RunCommand(new CliInput(["enable"]), config.Environment());
        var path = DecisionConfiguration.GetConfigPath(config.Environment());
        var before = File.ReadAllText(path);

        Assert.Throws<ArgumentException>(() => DecisionConfiguration.RunCommand(new CliInput(["enable", "-h"]), config.Environment()));
        Assert.Throws<ArgumentException>(() => DecisionConfiguration.RunCommand(new CliInput(["set", "--escalate", "none", "-h"]), config.Environment()));

        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public void DecisionSetPersistsEscalationAndStatusShowsTheResolvedModel()
    {
        using var config = new TemporaryConfig();
        JsonElement Run(params string[] args) =>
            JsonSerializer.SerializeToElement(DecisionConfiguration.RunCommand(new CliInput(args), config.Environment()));

        var defaults = Run("status");
        Assert.Equal("auto", defaults.GetProperty("escalate").GetString());
        Assert.Equal("gpt-6-luna-decisions", defaults.GetProperty("escalation").GetString());

        var none = Run("set", "--escalate", "none");
        Assert.Equal("none", none.GetProperty("escalate").GetString());
        Assert.Equal(JsonValueKind.Null, none.GetProperty("escalation").ValueKind);
        Assert.Equal("none", DecisionConfiguration.Load(config.Environment()).Settings.Escalate);

        var custom = Run("set", "--escalate", "slow-decider");
        Assert.Equal("slow-decider", custom.GetProperty("escalation").GetString());

        var preset = Run("set", "--preset", "luna");
        Assert.Equal("slow-decider", preset.GetProperty("escalate").GetString());
        Assert.Equal("gpt-6-luna-decisions", preset.GetProperty("model").GetString());

        var reset = Run("set", "--escalate", "");
        Assert.Equal("auto", reset.GetProperty("escalate").GetString());
        Assert.Equal(JsonValueKind.Null, reset.GetProperty("escalation").ValueKind);
        Assert.Null(DecisionConfiguration.Load(config.Environment()).Settings.Escalate);
    }

    [Theory]
    [InlineData(null, null, "gpt-6-luna-decisions")]
    [InlineData("none", null, null)]
    [InlineData("slow-decider", null, "slow-decider")]
    [InlineData("none", "luna", "gpt-6-luna-decisions")]
    [InlineData("luna", "none", null)]
    public void EscalationUsesThePerCallValueThenThePersistedOneThenAuto(string? persisted, string? perCall, string? expected)
    {
        var state = EnabledState(new DecisionSettings { Escalate = persisted });
        var primary = DecisionConfiguration.Validate(state.Settings);

        var escalation = RunLoop.ResolveEscalation(state, primary, allowCloud: true, perCall);

        Assert.Equal(expected, escalation?.Model);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, "auto", null)]
    [InlineData("luna", "auto", null)]
    [InlineData(null, "luna", "gpt-6-luna-decisions")]
    [InlineData("luna", null, "gpt-6-luna-decisions")]
    [InlineData("luna", "none", null)]
    public void VerifyEscalatesOnlyWhenEscalationIsSetExplicitly(string? persisted, string? perCall, string? expected)
    {
        var state = EnabledState(new DecisionSettings { Escalate = persisted });
        var primary = DecisionConfiguration.Validate(state.Settings);

        var escalation = DecisionCommands.ResolveVerifyEscalation(state, primary, allowCloud: true, perCall);

        Assert.Equal(expected, escalation?.Model);
    }

    [Theory]
    [InlineData(0.55, true)]
    [InlineData(0.95, false)]
    public async Task PickAsksTheEscalationModelOnceWhenThePrimaryIsUnsure(double primaryConfidence, bool escalates)
    {
        var handler = new PortHandler(new Dictionary<int, string>
        {
            [5101] = $$"""{"answers":[{"name":"decision","choice":"e1","confidence":{{primaryConfidence.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}]}""",
            [5102] = """{"answers":[{"name":"decision","choice":"e1","confidence":0.97}]}"""
        });
        using var http = new HttpClient(handler);

        var result = JsonSerializer.SerializeToElement(await DecisionCommands.PickAsync(
            new UiAutomationService(), LocalEndpoint(5101, "fast"), "Save the file", new UiAutomationSearchRequest { MaxResults = 5 },
            0.75, null, null, null, CancellationToken.None, LocalEndpoint(5102, "slow"), http, SaveButton));

        Assert.Equal("selected", result.GetProperty("outcome").GetString());
        Assert.Equal(escalates, result.GetProperty("escalated").GetBoolean());
        Assert.Equal(escalates ? "slow" : "fast", result.GetProperty("model").GetString());
        Assert.Equal(1, handler.CallsTo(5101));
        Assert.Equal(escalates ? 1 : 0, handler.CallsTo(5102));
    }

    [Fact]
    public async Task ChooseAsksTheEscalationModelOnceWhenAGroupWouldAbstain()
    {
        var handler = new PortHandler(new Dictionary<int, string>
        {
            [5101] = """{"answers":{"q1":{"choice":"c0","confidence":0.98},"q0":{"choice":"c1","confidence":0.4}}}""",
            [5102] = """{"answers":{"q1":{"choice":"c0","confidence":0.98},"q0":{"choice":"c1","confidence":0.9}}}"""
        });
        using var http = new HttpClient(handler);

        var result = JsonSerializer.SerializeToElement(await DecisionRouter.ChooseAsync(
            LocalEndpoint(5101, "fast", "systemone"), "Duplicate the budget slide",
            """{"slide":{"local-47":"Intro","local-81":"Budget"},"action":{"duplicate":"Duplicate","hide":"Hide"}}""",
            null, null, 0.75, httpClient: http, escalation: LocalEndpoint(5102, "slow", "systemone")));

        Assert.Equal("selected", result.GetProperty("outcome").GetString());
        Assert.True(result.GetProperty("escalated").GetBoolean());
        Assert.Equal("slow", result.GetProperty("model").GetString());
        Assert.Equal("local-81", result.GetProperty("selections").GetProperty("slide").GetString());
        Assert.Equal(1, handler.CallsTo(5101));
        Assert.Equal(1, handler.CallsTo(5102));
    }

    [Theory]
    [InlineData(0.6, true, "verified", 1)]
    [InlineData(0.6, false, "uncertain", 0)]
    [InlineData(0.1, true, "not-verified", 0)]
    public async Task VerifyReasksOnlyAnUncertainAnswerAndOnlyWithAnEscalationModel(
        double primaryProbability, bool withEscalation, string expected, int escalationCalls)
    {
        var handler = new PortHandler(new Dictionary<int, string>
        {
            [5101] = $$"""{"answers":[{"name":"verified","probability":{{primaryProbability.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}]}""",
            [5102] = """{"answers":[{"name":"verified","probability":0.95}]}"""
        });
        using var http = new HttpClient(handler);

        var result = JsonSerializer.SerializeToElement(await DecisionCommands.VerifyAsync(
            new UiAutomationService(), LocalEndpoint(5101, "fast"), "The file is saved", new UiAutomationSearchRequest { MaxResults = 5 },
            0.75, null, CancellationToken.None, withEscalation ? LocalEndpoint(5102, "slow") : null, http, SaveButton));

        Assert.Equal(expected, result.GetProperty("outcome").GetString());
        Assert.Equal(escalationCalls == 1, result.GetProperty("escalated").GetBoolean());
        Assert.Equal(1, handler.CallsTo(5101));
        Assert.Equal(escalationCalls, handler.CallsTo(5102));
    }

    [Theory]
    [InlineData("run --help", CommandHelp.RunUsage)]
    [InlineData("help run", CommandHelp.RunUsage)]
    [InlineData("decision set -h", DecisionConfiguration.SetUsage)]
    [InlineData("decision --help", DecisionConfiguration.Usage)]
    [InlineData("find --help", null)]
    public void CliCommandHelpIsSpecificToRunAndDecision(string command, string? expected)
    {
        Assert.Equal(expected, CommandHelp.For(command.Split(' ')));
    }

    private static readonly Func<UiAutomationSearchRequest, IReadOnlyList<UiAutomationElementSummary>> SaveButton =
        _ => [new UiAutomationElementSummary { Name = "Save", LocalizedControlType = "button", IsEnabled = true }];

    private static DecisionEndpoint LocalEndpoint(int port, string model, string format = "decisions") =>
        new(new Uri($"http://127.0.0.1:{port}/v1/decisions"), format, model, "none", null);

    private static DecisionState EnabledState(DecisionSettings settings) =>
        new(settings, "unused", true, true, "config");

    // Gate tests must stay hermetic even when the gate regresses: an unresolvable or
    // closed endpoint without credentials, and a locator handle that cannot resolve.
    private static DecisionSettings UnreachableEndpoint(string endpoint) =>
        new() { Endpoint = endpoint, Format = "decisions", Model = "test-only", Auth = "none" };

    private sealed class TemporaryConfig : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "uiamcp-tests-" + Guid.NewGuid().ToString("N"));

        public Func<string, string?> Environment(params (string Name, string Value)[] variables) =>
            name => name == DecisionConfiguration.ConfigPathVariable
                ? Path.Combine(directory, "decision.json")
                : variables.FirstOrDefault(variable => variable.Name == name).Value;

        public void Dispose()
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    /// <summary>Answers by port, so a test tells the primary endpoint and the escalation endpoint apart.</summary>
    private sealed class PortHandler(IReadOnlyDictionary<int, string> responses) : HttpMessageHandler
    {
        private readonly Dictionary<int, int> calls = [];

        public int CallsTo(int port) => calls.GetValueOrDefault(port);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var port = request.RequestUri!.Port;
            calls[port] = CallsTo(port) + 1;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(responses[port], System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class RecordingHandler(string response, System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public HttpRequestMessage? Request { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Request = request;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(response, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }
}
