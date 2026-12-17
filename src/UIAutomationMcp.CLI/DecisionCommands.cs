using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using UIAutomationMcp.ComInterop;
using UIAutomationMcp.Service;

namespace UIAutomationMcp.CLI;

internal static class DecisionCommands
{
    private const int DefaultMaxCandidates = 25;
    private const int MaxCandidates = 50;
    private const double DefaultThreshold = 0.75;

    private static readonly Dictionary<string, string> NoCandidateChoice =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["none"] = "No candidate matches the goal; do not act."
        };

    private static readonly HashSet<string> AllowedActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "collapse",
        "default-action",
        "expand",
        "focus",
        "invoke",
        "select",
        "set-value",
        "toggle"
    };

    public static async Task<object> PickAsync(
        IDecisionOptions input,
        UiAutomationService service,
        DecisionState? state = null,
        Func<string, string?>? environment = null,
        CancellationToken cancellationToken = default)
    {
        state ??= DecisionConfiguration.Load(environment);
        var endpoint = DecisionConfiguration.ResolveForCall(state, input);
        var escalation = RunLoop.ResolveEscalation(state, endpoint, input.HasFlag("--allow-cloud"), input.GetOption("--escalate"));
        var goal = input.RequireOption("--goal");
        var threshold = ParseThreshold(input);
        var maxResults = ParseMaxCandidates(input);
        return await PickAsync(service, endpoint, goal, BuildSearchRequest(input, maxResults), threshold,
            input.GetOption("--action"), input.GetOption("--value"), environment, cancellationToken, escalation);
    }

    /// <summary>
    /// Picks one element; when the decision model is unsure (it would abstain), <paramref name="escalation"/>
    /// is asked once with the same candidates and its answer decides.
    /// </summary>
    internal static async Task<object> PickAsync(
        UiAutomationService service, DecisionEndpoint endpoint, string goal, UiAutomationSearchRequest searchRequest,
        double threshold, string? requestedAction, string? value, Func<string, string?>? environment,
        CancellationToken cancellationToken, DecisionEndpoint? escalation = null, HttpClient? httpClient = null,
        Func<UiAutomationSearchRequest, IReadOnlyList<UiAutomationElementSummary>>? find = null)
    {
        var timer = new PhaseTimer();
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ValidateLimits(threshold, searchRequest.MaxResults);
        if (requestedAction is not null && !AllowedActions.Contains(requestedAction))
        {
            throw new ArgumentException($"Unsupported pick action '{requestedAction}'. Allowed actions: {string.Join(", ", AllowedActions.Order())}.");
        }

        if (requestedAction?.Equals("set-value", StringComparison.OrdinalIgnoreCase) == true
            && value is null)
        {
            throw new ArgumentException("`pick --action set-value` also requires --value.");
        }

        var client = new DecisionModelClient(endpoint, httpClient, environment);
        client.PrefetchCredentials(cancellationToken);
        find ??= service.FindSummaries;
        var candidates = timer.Measure("search", () => find(searchRequest))
            .Select((element, index) => new PickCandidate($"e{index + 1}", element))
            .ToArray();

        if (candidates.Length == 0)
        {
            return new
            {
                outcome = "no-candidates",
                goal,
                message = "No UI Automation elements matched the locator.",
                timingsMs = timer.Snapshot()
            };
        }

        var choices = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            choices[candidate.Id] = Describe(candidate.Element);
        }

        choices["none"] = NoCandidateChoice["none"];
        var context = DecisionModelClient.BuildChoiceContext(
            goal,
            candidates,
            candidate => $"{candidate.Id}: {choices[candidate.Id]}");
        const string instructions =
            "Choose the single UI element that best serves the goal. Choose none if no listed candidate is suitable. Do not infer that an action succeeded.";
        var answer = await timer.MeasureAsync("decision", () => client.ChooseAsync(context, instructions, choices, cancellationToken));
        var escalated = false;
        if (escalation is not null && Abstains(answer, threshold))
        {
            var escalationClient = new DecisionModelClient(escalation, httpClient, environment);
            answer = await timer.MeasureAsync("escalation", () => escalationClient.ChooseAsync(context, instructions, choices, cancellationToken));
            escalated = true;
        }

        if (Abstains(answer, threshold))
        {
            return new
            {
                outcome = "abstained",
                goal,
                model = answer.Model,
                escalated,
                choice = answer.Value,
                confidence = answer.Confidence,
                threshold,
                probabilities = answer.Probabilities,
                timingsMs = timer.Snapshot()
            };
        }

        var selected = candidates.First(candidate => candidate.Id == answer.Value);
        object? actionResult = null;
        if (requestedAction is not null)
        {
            if (!selected.Element.IsEnabled || selected.Element.IsOffscreen)
            {
                return new
                {
                    outcome = "selected-not-acted",
                    goal,
                    model = answer.Model,
                    escalated,
                    choice = answer.Value,
                    confidence = answer.Confidence,
                    threshold,
                    element = selected.Element,
                    message = "The selected element is disabled or off-screen; no action was performed.",
                    timingsMs = timer.Snapshot()
                };
            }

            var selectedLocator = timer.Measure("resolve", () => ResolveSelected(service, searchRequest, selected.Element));
            if (selectedLocator is null)
            {
                return new
                {
                    outcome = "selected-not-acted",
                    goal,
                    model = answer.Model,
                    escalated,
                    choice = answer.Value,
                    confidence = answer.Confidence,
                    threshold,
                    element = selected.Element,
                    message = "The selected element could not be uniquely re-resolved; no action was performed.",
                    timingsMs = timer.Snapshot()
                };
            }

            cancellationToken.ThrowIfCancellationRequested();
            actionResult = timer.Measure("action", () => service.PerformAction(new UiAutomationActionRequest
            {
                Action = requestedAction,
                Locator = selectedLocator,
                StringValue = value
            }));
        }

        return new
        {
            outcome = requestedAction is null ? "selected" : "acted",
            goal,
            model = answer.Model,
            escalated,
            choice = answer.Value,
            confidence = answer.Confidence,
            threshold,
            probabilities = answer.Probabilities,
            element = selected.Element,
            action = actionResult,
            timingsMs = timer.Snapshot()
        };
    }

    private static bool Abstains(DecisionModelAnswer answer, double threshold) =>
        answer.Refused || answer.Value is null or "none" || answer.Confidence < threshold;

    public static async Task<object> VerifyAsync(
        IDecisionOptions input,
        UiAutomationService service,
        DecisionState? state = null,
        Func<string, string?>? environment = null,
        CancellationToken cancellationToken = default)
    {
        state ??= DecisionConfiguration.Load(environment);
        var endpoint = DecisionConfiguration.ResolveForCall(state, input);
        var escalation = ResolveVerifyEscalation(state, endpoint, input.HasFlag("--allow-cloud"), input.GetOption("--escalate"));
        var expectation = input.RequireOption("--expect");
        var threshold = ParseThreshold(input);
        var maxResults = ParseMaxCandidates(input);
        return await VerifyAsync(service, endpoint, expectation, BuildSearchRequest(input, maxResults), threshold,
            environment, cancellationToken, escalation);
    }

    /// <summary>
    /// The escalation for verify: like <see cref="RunLoop.ResolveEscalation"/>, but only when it is set explicitly
    /// (luna, ms11 or a model id). Under auto verify does not escalate: in the decision benchmark Luna turned
    /// uncertain checks into wrong ones, and a wrong not-verified makes the agent repeat an action that worked.
    /// </summary>
    internal static DecisionEndpoint? ResolveVerifyEscalation(DecisionState state, DecisionEndpoint primary, bool allowCloud, string? escalate) =>
        DecisionConfiguration.EffectiveEscalate(state.Settings, escalate)
            .Equals(DecisionConfiguration.DefaultEscalate, StringComparison.OrdinalIgnoreCase)
            ? null
            : RunLoop.ResolveEscalation(state, primary, allowCloud, escalate);

    /// <summary>
    /// Verifies an expectation; an uncertain answer (or none) is re-asked once to <paramref name="escalation"/>,
    /// whose answer then decides.
    /// </summary>
    internal static async Task<object> VerifyAsync(
        UiAutomationService service, DecisionEndpoint endpoint, string expectation,
        UiAutomationSearchRequest searchRequest, double threshold, Func<string, string?>? environment,
        CancellationToken cancellationToken, DecisionEndpoint? escalation = null, HttpClient? httpClient = null,
        Func<UiAutomationSearchRequest, IReadOnlyList<UiAutomationElementSummary>>? find = null)
    {
        var timer = new PhaseTimer();
        ArgumentException.ThrowIfNullOrWhiteSpace(expectation);
        ValidateLimits(threshold, searchRequest.MaxResults);
        var client = new DecisionModelClient(endpoint, httpClient, environment);
        client.PrefetchCredentials(cancellationToken);
        find ??= service.FindSummaries;
        var observed = timer.Measure("search", () => find(searchRequest))
            .Select((element, index) => new
            {
                id = $"e{index + 1}",
                element.Name,
                element.ClassName,
                element.LocalizedControlType,
                element.ControlType,
                element.AutomationId,
                element.IsEnabled,
                element.IsOffscreen,
                element.IsDialog,
                element.LabeledBy
            })
            .ToArray();

        if (observed.Length == 0)
        {
            return new
            {
                outcome = "insufficient-evidence",
                expectation,
                message = "The locator returned no UI Automation elements; no cloud decision was requested.",
                timingsMs = timer.Snapshot()
            };
        }

        var context = JsonSerializer.Serialize(new
        {
            expectation,
            observedUiAutomationElements = observed
        });
        var instructions = $"Based only on the observed UI Automation elements, is this expectation currently true: {expectation}";
        var answer = await timer.MeasureAsync("decision", () => client.VerifyAsync(context, instructions, cancellationToken));
        var escalated = false;
        if (escalation is not null && Classify(answer, threshold) == "uncertain")
        {
            var escalationClient = new DecisionModelClient(escalation, httpClient, environment);
            answer = await timer.MeasureAsync("escalation", () => escalationClient.VerifyAsync(context, instructions, cancellationToken));
            escalated = true;
        }

        if (answer.Refused || answer.Confidence is null)
        {
            return new
            {
                outcome = "uncertain",
                expectation,
                model = answer.Model,
                escalated,
                message = "The decision model did not return a valid probability.",
                timingsMs = timer.Snapshot()
            };
        }

        var probability = answer.Confidence.Value;
        return new
        {
            outcome = Classify(answer, threshold),
            expectation,
            model = answer.Model,
            escalated,
            probability,
            confidence = Math.Max(probability, 1 - probability),
            threshold,
            observedCount = observed.Length,
            timingsMs = timer.Snapshot()
        };
    }

    private static string Classify(DecisionModelAnswer answer, double threshold) =>
        answer.Refused || answer.Confidence is not { } probability ? "uncertain"
        : probability >= threshold ? "verified"
        : probability <= 1 - threshold ? "not-verified"
        : "uncertain";

    private static void ValidateLimits(double threshold, int count)
    {
        if (!double.IsFinite(threshold) || threshold is < 0.5 or > 1 || count is < 1 or > MaxCandidates)
            throw new ArgumentException("Threshold must be 0.5-1 and maxResults must be 1-50.");
    }

    internal static double ParseThreshold(IDecisionOptions input)
    {
        if (!input.TryGetOption("--threshold", out var text))
        {
            return DefaultThreshold;
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold)
            || !double.IsFinite(threshold)
            || threshold is < 0.5 or > 1)
        {
            throw new ArgumentException("--threshold must be an invariant-culture number from 0.5 to 1.");
        }

        return threshold;
    }

    private static int ParseMaxCandidates(IDecisionOptions input)
    {
        if (!input.TryGetOption("--max-results", out var text))
        {
            return DefaultMaxCandidates;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            || count is < 1 or > MaxCandidates)
        {
            throw new ArgumentException($"--max-results must be between 1 and {MaxCandidates} for decision commands.");
        }

        return count;
    }

    private static UiAutomationSearchRequest BuildSearchRequest(IDecisionOptions input, int maxResults)
    {
        var locate = BuildLocateRequest(input);
        return new UiAutomationSearchRequest
        {
            DesktopRoot = locate.DesktopRoot,
            FocusedElement = locate.FocusedElement,
            WindowHandle = locate.WindowHandle,
            PointX = locate.PointX,
            PointY = locate.PointY,
            Name = locate.Name,
            ClassName = locate.ClassName,
            AutomationId = locate.AutomationId,
            FrameworkId = locate.FrameworkId,
            ControlType = locate.ControlType,
            ProcessId = locate.ProcessId,
            SearchFromFocused = locate.SearchFromFocused,
            NotName = locate.NotName,
            NotClassName = locate.NotClassName,
            NotAutomationId = locate.NotAutomationId,
            NotControlType = locate.NotControlType,
            Scope = locate.Scope,
            MaxResults = maxResults,
            CacheRequest = locate.CacheRequest
        };
    }

    private static UiAutomationLocateRequest BuildLocateRequest(IDecisionOptions input)
    {
        var request = new UiAutomationLocateRequest
        {
            DesktopRoot = input.HasFlag("--root"),
            FocusedElement = input.HasFlag("--focused"),
            SearchFromFocused = input.HasFlag("--from-focused"),
            Name = input.GetOption("--name"),
            ClassName = input.GetOption("--class"),
            AutomationId = input.GetOption("--automation-id"),
            FrameworkId = input.GetOption("--framework-id"),
            Scope = input.GetOption("--scope") ?? "subtree",
            NotName = input.GetOption("--not-name"),
            NotClassName = input.GetOption("--not-class"),
            NotAutomationId = input.GetOption("--not-automation-id"),
            RealizeVirtualized = !input.HasFlag("--no-virtualized"),
            CacheRequest = input.HasFlag("--cache")
                ? new UiAutomationCacheRequestInfo
                {
                    UseCache = true,
                    Scope = input.GetOption("--cache-scope") ?? input.GetOption("--scope") ?? "subtree",
                    View = input.GetOption("--cache-view") ?? "control"
                }
                : null
        };

        if (input.TryGetOption("--control-type", out var controlType))
        {
            request.ControlType = int.Parse(controlType, CultureInfo.InvariantCulture);
        }

        if (input.TryGetOption("--not-control-type", out var notControlType))
        {
            request.NotControlType = int.Parse(notControlType, CultureInfo.InvariantCulture);
        }

        if (input.TryGetOption("--process-id", out var processId))
        {
            request.ProcessId = int.Parse(processId, CultureInfo.InvariantCulture);
        }

        if (input.TryGetOption("--handle", out var handle))
        {
            request.WindowHandle = ParseHandle(handle);
        }

        if (input.TryGetOption("--x", out var x) && input.TryGetOption("--y", out var y))
        {
            request.PointX = int.Parse(x, CultureInfo.InvariantCulture);
            request.PointY = int.Parse(y, CultureInfo.InvariantCulture);
        }
        else if (input.TryGetOption("--x", out _) || input.TryGetOption("--y", out _))
        {
            throw new ArgumentException("Both --x and --y are required when locating from a point.");
        }

        return request;
    }

    /// <summary>
    /// Returns a locator that finds exactly the selected element, or null when that cannot be
    /// shown. A desktop-wide search is first narrowed to the selected element's top-level
    /// window, located by hit-testing; the action then resolves through the same narrowed
    /// locator, so uniqueness inside that window is what guarantees the right target.
    /// </summary>
    internal static UiAutomationLocateRequest? ResolveSelected(
        UiAutomationService service,
        UiAutomationSearchRequest origin,
        UiAutomationElementSummary element)
    {
        if (element.RuntimeId.Length == 0)
        {
            return null;
        }

        if (TryFindTopLevelWindow(service, origin, element) is { } windowHandle)
        {
            var narrowed = BuildSelectedLocator(origin, element, windowHandle);
            var inWindow = FindSelectedMatches(service, narrowed);
            if (inWindow.Count > 0)
            {
                return IsOnlyMatch(inWindow, element) ? narrowed : null;
            }
        }

        var locator = BuildSelectedLocator(origin, element);
        return IsOnlyMatch(FindSelectedMatches(service, locator), element) ? locator : null;
    }

    private static long? TryFindTopLevelWindow(
        UiAutomationService service,
        UiAutomationSearchRequest origin,
        UiAutomationElementSummary element)
    {
        var startsAtDesktop = !origin.FocusedElement
            && !origin.SearchFromFocused
            && !origin.WindowHandle.HasValue
            && !origin.PointX.HasValue;
        var bounds = element.BoundingRectangle;
        if (!startsAtDesktop || bounds.Width == 0 || bounds.Height == 0)
        {
            return null;
        }

        return service.TryFindTopLevelWindowHandle(
            element.RuntimeId,
            bounds.Left + (bounds.Width / 2),
            bounds.Top + (bounds.Height / 2));
    }

    private static IReadOnlyList<UiAutomationElementSummary> FindSelectedMatches(
        UiAutomationService service,
        UiAutomationLocateRequest locator) =>
        service.FindSummaries(new UiAutomationSearchRequest
        {
            DesktopRoot = locator.DesktopRoot,
            FocusedElement = locator.FocusedElement,
            WindowHandle = locator.WindowHandle,
            PointX = locator.PointX,
            PointY = locator.PointY,
            SearchFromFocused = locator.SearchFromFocused,
            Name = locator.Name,
            ClassName = locator.ClassName,
            AutomationId = locator.AutomationId,
            FrameworkId = locator.FrameworkId,
            ControlType = locator.ControlType,
            ProcessId = locator.ProcessId,
            Scope = "subtree",
            MaxResults = 2
        });

    private static bool IsOnlyMatch(IReadOnlyList<UiAutomationElementSummary> matches, UiAutomationElementSummary element) =>
        matches.Count == 1 && matches[0].RuntimeId.AsSpan().SequenceEqual(element.RuntimeId);

    internal static UiAutomationLocateRequest BuildSelectedLocator(
        UiAutomationSearchRequest origin,
        UiAutomationElementSummary element,
        long? topLevelWindow = null) =>
        new()
        {
            DesktopRoot = topLevelWindow is null && origin.DesktopRoot,
            FocusedElement = origin.FocusedElement,
            WindowHandle = topLevelWindow ?? origin.WindowHandle,
            PointX = origin.PointX,
            PointY = origin.PointY,
            SearchFromFocused = origin.SearchFromFocused,
            // A name recovered from MSAA or a label is not the UIA Name property, so matching
            // on it would never find the element again.
            Name = element.NameSource == "uia" ? NonEmpty(element.Name) : null,
            ClassName = NonEmpty(element.ClassName),
            AutomationId = NonEmpty(element.AutomationId),
            FrameworkId = NonEmpty(element.FrameworkId),
            ControlType = element.ControlType,
            ProcessId = element.ProcessId,
            Scope = "subtree",
            RealizeVirtualized = false
        };

    private static string Describe(UiAutomationElementSummary element) =>
        JsonSerializer.Serialize(new
        {
            name = element.Name,
            type = element.LocalizedControlType,
            element.ControlType,
            element.AutomationId,
            element.ClassName,
            element.FrameworkId,
            element.ProcessId,
            element.IsEnabled,
            element.IsOffscreen,
            element.IsPassword,
            labeledBy = element.LabeledBy?.Name
        });

    private static string? NonEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static long ParseHandle(string text) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt64(text, 16)
            : long.Parse(text, CultureInfo.InvariantCulture);

    private sealed record PickCandidate(string Id, UiAutomationElementSummary Element);

    private sealed class PhaseTimer
    {
        private readonly Stopwatch total = Stopwatch.StartNew();
        private readonly Dictionary<string, long> phases = new(StringComparer.Ordinal);

        public T Measure<T>(string phase, Func<T> work)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                return work();
            }
            finally
            {
                phases[phase] = watch.ElapsedMilliseconds;
            }
        }

        public async Task<T> MeasureAsync<T>(string phase, Func<Task<T>> work)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                return await work();
            }
            finally
            {
                phases[phase] = watch.ElapsedMilliseconds;
            }
        }

        public Dictionary<string, long> Snapshot() =>
            new Dictionary<string, long>(phases, StringComparer.Ordinal) { ["total"] = total.ElapsedMilliseconds };
    }
}
