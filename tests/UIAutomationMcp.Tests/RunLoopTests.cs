using System.Text.Json;
using UIAutomationMcp.CLI;
using UIAutomationMcp.ComInterop;

namespace UIAutomationMcp.Tests;

public sealed class RunLoopTests
{
    private static readonly RunLoop.Settings FastSettings = new(
        "Search for the secret word", new Dictionary<string, string> { ["query"] = "hunter2" },
        MaxSteps: 5, SettleTimeoutMs: 20, SettlePollMs: 1);

    [Fact]
    public async Task RunCompletesMultiStepJourneyWithoutSendingValues()
    {
        var driver = new FakeDriver();
        var contexts = new List<string>();
        var result = await RunLoop.RunAsync(driver, FastSettings, (context, questions, _) =>
        {
            contexts.Add(context);
            var pick = driver.Searched ? "done"
                : driver.Typed is null ? Find(questions, "type into")
                : Find(questions, "click button \"Search\"");
            return Answer(questions, pick, 0.95);
        }, CancellationToken.None);

        var json = JsonSerializer.SerializeToElement(result);
        Assert.Equal("completed", json.GetProperty("outcome").GetString());
        Assert.Equal(3, json.GetProperty("decisions").GetInt32());
        Assert.Equal("hunter2", driver.Typed);
        Assert.True(driver.Searched);
        Assert.DoesNotContain(contexts, c => c.Contains("hunter2", StringComparison.Ordinal));
        Assert.Contains("Results for", contexts[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunStopsWhenSameActionRepeatsOnUnchangedScreen()
    {
        var driver = new FakeDriver { IgnoreClicks = true };
        var result = await RunLoop.RunAsync(driver, FastSettings, (_, questions, _) =>
            Answer(questions, Find(questions, "click button \"Search\""), 0.95),
            CancellationToken.None);

        var json = JsonSerializer.SerializeToElement(result);
        Assert.Equal("stuck", json.GetProperty("outcome").GetString());
        Assert.Equal(1, driver.Clicks);
    }

    [Fact]
    public async Task RunRedecidesInsteadOfActingOnChangedScreen()
    {
        var driver = new FakeDriver();
        var decisions = 0;
        var result = await RunLoop.RunAsync(driver, FastSettings, (_, questions, _) =>
        {
            if (decisions++ == 0) driver.ShowBanner = true;
            return Answer(questions, decisions == 1 ? Find(questions, "click button \"Search\"") : "none", 0.95);
        }, CancellationToken.None);

        var json = JsonSerializer.SerializeToElement(result);
        Assert.Equal("abstained", json.GetProperty("outcome").GetString());
        Assert.Equal(0, driver.Clicks);
        Assert.Equal(2, decisions);
    }

    [Fact]
    public async Task RunAbstainsOnDuplicateLabelsAndLowConfidence()
    {
        var driver = new FakeDriver { DuplicateButton = true };
        var duplicate = await RunLoop.RunAsync(driver, FastSettings, (_, questions, _) =>
            Answer(questions, Find(questions, "click button \"Search\""), 0.95),
            CancellationToken.None);
        Assert.Equal("abstained", JsonSerializer.SerializeToElement(duplicate).GetProperty("outcome").GetString());

        var unsure = await RunLoop.RunAsync(new FakeDriver(), FastSettings, (_, questions, _) =>
            Answer(questions, Find(questions, "click button \"Search\""), 0.6),
            CancellationToken.None);
        Assert.Equal("abstained", JsonSerializer.SerializeToElement(unsure).GetProperty("outcome").GetString());
        Assert.Equal(0, driver.Clicks);
    }

    [Fact]
    public async Task RunFollowsPlanAndSkipsSatisfiedSteps()
    {
        var driver = new FakeDriver();
        var contexts = new List<string>();
        var settings = FastSettings with { Steps = ["accept the cookie banner", "type the query", "press search"] };
        var result = await RunLoop.RunAsync(driver, settings, (context, questions, _) =>
        {
            contexts.Add(context);
            var pick = contexts.Count switch
            {
                1 => "done",
                2 => Find(questions, "type into"),
                _ => Find(questions, "click button \"Search\"")
            };
            return Answer(questions, pick, 0.9);
        }, CancellationToken.None);

        var json = JsonSerializer.SerializeToElement(result);
        Assert.Equal("completed", json.GetProperty("outcome").GetString());
        Assert.Equal(3, json.GetProperty("decisions").GetInt32());
        Assert.True(json.GetProperty("steps")[0].GetProperty("skipped").GetBoolean());
        Assert.Contains("1 of 3: accept the cookie banner", contexts[0], StringComparison.Ordinal);
        Assert.Contains("3 of 3: press search", contexts[2], StringComparison.Ordinal);
        Assert.Equal("hunter2", driver.Typed);
        Assert.True(driver.Searched);
    }

    [Fact]
    public async Task RunAbstainsWhenTheValueSlotIsUncertain()
    {
        var driver = new FakeDriver();
        var twoValues = FastSettings with { Values = new Dictionary<string, string> { ["query"] = "hunter2", ["other"] = "x" } };
        var result = await RunLoop.RunAsync(driver, twoValues, (_, questions, _) =>
        {
            Assert.Equal(2, questions.Count);
            Assert.DoesNotContain(questions[1].Choices.Values, v => v.Contains("hunter2", StringComparison.Ordinal));
            return Task.FromResult(new[]
            {
                new DecisionModelAnswer("m", Find(questions, "type into"), 0.95, null, false),
                new DecisionModelAnswer("m", "s0", 0.6, null, false)
            });
        }, CancellationToken.None);

        Assert.Equal("abstained", JsonSerializer.SerializeToElement(result).GetProperty("outcome").GetString());
        Assert.Null(driver.Typed);
    }

    [Fact]
    public async Task RunEscalatesOnlyUncertainStepsToTheSlowerModel()
    {
        var driver = new FakeDriver();
        var slowCalls = 0;
        var settings = FastSettings with { Steps = ["type the query", "press search"] };
        var result = await RunLoop.RunAsync(driver, settings,
            (_, questions, _) => Answer(questions, driver.Typed is null ? Find(questions, "type into") : Find(questions, "click button \"Search\""),
                driver.Typed is null ? 0.95 : 0.6),
            CancellationToken.None,
            (_, questions, _) =>
            {
                slowCalls++;
                return Answer(questions, Find(questions, "click button \"Search\""), 0.97);
            });

        var json = JsonSerializer.SerializeToElement(result);
        Assert.Equal("completed", json.GetProperty("outcome").GetString());
        Assert.Equal(1, slowCalls);
        Assert.Equal(1, json.GetProperty("escalations").GetInt32());
        Assert.True(driver.Searched);
    }

    [Fact]
    public async Task RunWaitsForAStableViewBeforeTheFirstDecision()
    {
        var driver = new FakeDriver { LoadingFrames = 3 };
        string? firstContext = null;
        await RunLoop.RunAsync(driver, FastSettings with { SettleTimeoutMs = 1000 }, (context, questions, _) =>
        {
            firstContext ??= context;
            return Answer(questions, "done", 0.95);
        }, CancellationToken.None);

        Assert.DoesNotContain("Loading", firstContext, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunOwnsAndDisposesItsExecutionSession()
    {
        var driver = new ScopedFakeDriver();
        await RunLoop.RunAsync(driver, FastSettings, (_, questions, _) =>
            Answer(questions, "done", 0.95), CancellationToken.None);

        Assert.Equal(1, driver.SessionsStarted);
        Assert.Equal(1, driver.SessionsDisposed);
        Assert.True(driver.TargetClears > 0);
    }

    [Fact]
    public void ParseValuesRejectsBadSlots()
    {
        Assert.Throws<ArgumentException>(() => RunLoop.ParseValues("{\"bad slot\":\"x\"}"));
        Assert.Throws<ArgumentException>(() => RunLoop.ParseValues("{\"a\":1}"));
        Assert.Equal("x", RunLoop.ParseValues("{\"a\":\"x\"}")["a"]);
    }

    private static string Find(IReadOnlyList<DecisionQuestion> questions, string prefix) =>
        questions[0].Choices.First(c => c.Value.StartsWith(prefix, StringComparison.Ordinal)).Key;

    /// <summary>Answers the action question and, when asked, picks the only value slot.</summary>
    private static Task<DecisionModelAnswer[]> Answer(IReadOnlyList<DecisionQuestion> questions, string action, double confidence)
    {
        var answers = new List<DecisionModelAnswer> { new("m", action, confidence, null, false) };
        if (questions.Count > 1) answers.Add(new DecisionModelAnswer("m", "s0", 0.95, null, false));
        return Task.FromResult(answers.ToArray());
    }

    private sealed class FakeDriver : RunLoop.IDriver
    {
        public string? Typed { get; private set; }
        public bool Searched { get; private set; }
        public int Clicks { get; private set; }
        public bool IgnoreClicks { get; init; }
        public bool DuplicateButton { get; init; }
        public bool ShowBanner { get; set; }
        public int LoadingFrames { get; set; }

        public Task<RunLoop.Observation> ObserveAsync(CancellationToken cancellationToken) => Task.FromResult(Observe());

        private RunLoop.Observation Observe()
        {
            var controls = new List<RunLoop.Control>
            {
                Control(1, "Search box", 50004, "edit", "Value"),
                Control(2, "Search", 50000, "button", "Invoke")
            };
            if (DuplicateButton) controls.Add(Control(3, "Search", 50000, "button", "Invoke"));
            var texts = new List<string>();
            if (Searched) texts.Add("Results for your query");
            if (ShowBanner) texts.Add("Cookie banner");
            if (LoadingFrames > 0) texts.Add("Loading " + LoadingFrames--);
            return new RunLoop.Observation("Fake app", controls, texts);
        }

        public Task<object?> ActAsync(RunLoop.Control control, string verb, string? value, CancellationToken cancellationToken) =>
            Task.FromResult(Act(verb, value));

        private object? Act(string verb, string? value)
        {
            if (verb == "set-value") Typed = value;
            if (verb == "invoke")
            {
                Clicks++;
                if (!IgnoreClicks) Searched = true;
            }

            return new { ok = true };
        }

        private static RunLoop.Control Control(int id, string name, int type, string localized, string pattern) =>
            new(new UiAutomationElementSummary
            {
                Name = name,
                ControlType = type,
                LocalizedControlType = localized,
                IsEnabled = true,
                RuntimeId = [42, id],
                Patterns = [pattern]
            }, 1);
    }

    private sealed class ScopedFakeDriver : RunLoop.IExecutionSessionDriver
    {
        private readonly FakeDriver inner = new();

        public int SessionsStarted { get; private set; }
        public int SessionsDisposed { get; private set; }
        public int TargetClears { get; private set; }

        public IDisposable BeginExecutionSession()
        {
            SessionsStarted++;
            return new Session(this);
        }

        public void ClearExecutionTargets() => TargetClears++;

        public Task<RunLoop.Observation> ObserveAsync(CancellationToken cancellationToken) => inner.ObserveAsync(cancellationToken);

        public Task<object?> ActAsync(RunLoop.Control control, string verb, string? value, CancellationToken cancellationToken) =>
            inner.ActAsync(control, verb, value, cancellationToken);

        private sealed class Session(ScopedFakeDriver owner) : IDisposable
        {
            private bool disposed;

            public void Dispose()
            {
                if (!disposed)
                {
                    disposed = true;
                    owner.SessionsDisposed++;
                }
            }
        }
    }
}
