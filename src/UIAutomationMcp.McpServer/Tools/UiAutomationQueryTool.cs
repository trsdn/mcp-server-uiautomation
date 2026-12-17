using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using UIAutomationMcp.CLI;
using UIAutomationMcp.ComInterop;
using UIAutomationMcp.Service;

namespace UIAutomationMcp.McpServer.Tools;

[McpServerToolType]
public sealed class UiAutomationQueryTool(UiAutomationService service) : UiAutomationToolsBase
{
    [McpServerTool(Name = "uia_choose")]
    [Description("Choose an Office action and target in ONE decision request. Supply app/category (word/paragraph, ppt/slide, excel/sheet, visio/page) plus an existing CLI session, or choices like {\"slide\":{\"id1\":\"Budget\",\"id2\":\"Plan\"}}. Never executes the selection. An unsure answer is re-asked once to the escalation model (escalate: auto|luna|ms11|none|<model>; default from `uiamcp decision set --escalate`, else auto). Only allow cloud with permission to send goal, names and text excerpts.")]
    public async Task<string> Choose(string goal, string? app = null, string? category = null,
        JsonElement? choices = null, string? session = null, double threshold = 0.75, bool allowCloud = false,
        string? escalate = null, CancellationToken cancellationToken = default)
    {
        return await DecideAsync(allowCloud, endpoint => DecisionRouter.ChooseAsync(endpoint, goal,
            choices?.GetRawText(), app, category, threshold, cancellationToken: cancellationToken, session: session,
            escalation: RunLoop.ResolveEscalation(DecisionConfiguration.Load(), endpoint, allowCloud, escalate)));
    }

    [McpServerTool(Name = "uia_pick")]
    [Description("Find and choose one control in a window using a decision model. Omit action to inspect only. An explicit action is performed only after unique re-resolution. An unsure answer is re-asked once to the escalation model (escalate: auto|luna|ms11|none|<model>; default from `uiamcp decision set --escalate`, else auto). Cloud use requires permission to send visible labels and goal.")]
    public Task<string> Pick(string goal, long handle, int? controlType = null, string? action = null,
        string? value = null, int maxResults = 25, double threshold = 0.75, bool allowCloud = false,
        string? escalate = null, CancellationToken cancellationToken = default) =>
        DecideAsync(allowCloud, endpoint => DecisionCommands.PickAsync(service, endpoint, goal,
            WindowSearch(handle, controlType, maxResults), threshold, action, value, null, cancellationToken,
            RunLoop.ResolveEscalation(DecisionConfiguration.Load(), endpoint, allowCloud, escalate)));

    [McpServerTool(Name = "uia_verify")]
    [Description("Check an expectation against a fresh bounded window snapshot. Does not perform an action. An uncertain answer is re-asked once only when escalation is set explicitly (escalate: luna|ms11|<model>, or `uiamcp decision set --escalate`); never under auto. Cloud use requires permission to send visible labels and expectation.")]
    public Task<string> Verify(string expectation, long handle, int? controlType = null,
        int maxResults = 25, double threshold = 0.75, bool allowCloud = false,
        string? escalate = null, CancellationToken cancellationToken = default) =>
        DecideAsync(allowCloud, endpoint => DecisionCommands.VerifyAsync(service, endpoint, expectation,
            WindowSearch(handle, controlType, maxResults), threshold, null, cancellationToken,
            DecisionCommands.ResolveVerifyEscalation(DecisionConfiguration.Load(), endpoint, allowCloud, escalate)));

    [McpServerTool(Name = "uia_run")]
    [Description("Complete a multi-step UI journey in one call: the server repeatedly observes the window's controls, asks the decision model for the next action, acts and waits for the UI to settle. Stable targets are reused only within this run and only after checking their live runtime ID and state; every new observation invalidates the prior target set. Prefer passing steps (ordered sub-steps you planned, one control action each); without steps the model infers the order from the goal and may abstain when several actions fit. Use instead of many uia_pick calls. values maps slot names to text the run may type; only slot names reach the model.     Stops on abstention, stale or duplicate targets, repeated actions or maxSteps. A field that ignores set-value is typed into instead; foreground: true lets that typing bring the window forward briefly (only with the user's consent to touch the desktop). Cloud use requires permission to send the goal, steps, control labels and visible texts.")]
    public Task<string> Run(string goal, long handle, string[]? steps = null, JsonElement? values = null, int maxSteps = 8,
            double threshold = 0.75, bool allowCloud = false, string? escalate = null, bool foreground = false,
            CancellationToken cancellationToken = default) =>
        DecideAsync(allowCloud, endpoint => RunLoop.RunAsync(service, endpoint, handle,
                new RunLoop.Settings(goal, RunLoop.ParseValues(values?.GetRawText()), maxSteps, threshold, Steps: steps,
                    AllowForegroundInput: foreground),
            null, cancellationToken, RunLoop.ResolveEscalation(DecisionConfiguration.Load(), endpoint, allowCloud, escalate)));

    private static UiAutomationSearchRequest WindowSearch(long handle, int? controlType, int maxResults)
    {
        ArgumentOutOfRangeException.ThrowIfZero(handle);
        return new UiAutomationSearchRequest
        {
            WindowHandle = handle,
            ControlType = controlType,
            MaxResults = maxResults,
            Scope = "descendants"
        };
    }

    private async Task<string> DecideAsync(bool allowCloud, Func<DecisionEndpoint, Task<object>> decide)
    {
        try
        {
            var result = await decide(DecisionConfiguration.ResolveForCall(DecisionConfiguration.Load(), allowCloud));
            return Execute(() => result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Error(ex);
        }
    }

    [McpServerTool(Name = "uia_desktop")]
    public string Desktop() => Execute(service.ProbeDesktop);

    [McpServerTool(Name = "uia_snapshot")]
    public string Snapshot() => Execute(service.CaptureSnapshot);

    [McpServerTool(Name = "uia_focused")]
    public string Focused() => Execute(service.GetFocusedElement);

    [McpServerTool(Name = "uia_handle")]
    public string FromHandle(long handle) => Execute(() => service.GetElementFromHandle(new nint(handle)));

    [McpServerTool(Name = "uia_point")]
    public string FromPoint(int x, int y) => Execute(() => service.GetElementFromPoint(x, y));

    [McpServerTool(Name = "uia_find_name")]
    public string FindByName(string name) => Execute(() => service.FindFirstByName(name));

    [McpServerTool(Name = "uia_find_class")]
    public string FindByClass(string className) => Execute(() => service.FindFirstByClassName(className));

    [McpServerTool(Name = "uia_find_automation_id")]
    public string FindByAutomationId(string automationId) => Execute(() => service.FindFirstByAutomationId(automationId));

    [McpServerTool(Name = "uia_inspect")]
    public string Inspect(
        bool root = false,
        bool focused = false,
        bool fromFocused = false,
        long? handle = null,
        int? x = null,
        int? y = null,
        string? name = null,
        string? className = null,
        string? automationId = null,
        string? frameworkId = null,
        int? controlType = null,
        int? processId = null,
        string? notName = null,
        string? notClassName = null,
        string? notAutomationId = null,
        int? notControlType = null,
        bool cache = false,
        string cacheScope = "subtree",
        string cacheView = "control",
        string scope = "subtree",
        bool realizeVirtualized = true,
        bool tryInspect = false)
    {
        var locator = CreateLocateRequest(root, focused, fromFocused, handle, x, y, name, className, automationId, frameworkId, controlType, processId, scope, cache, cacheScope, cacheView, realizeVirtualized, notName, notClassName, notAutomationId, notControlType);
        return tryInspect
            ? Execute(() => service.TryInspect(locator))
            : Execute(() => service.Inspect(locator));
    }

    [McpServerTool(Name = "uia_find")]
    public string Find(
        bool root = false,
        bool focused = false,
        bool fromFocused = false,
        long? handle = null,
        int? x = null,
        int? y = null,
        string? name = null,
        string? className = null,
        string? automationId = null,
        string? frameworkId = null,
        int? controlType = null,
        int? processId = null,
        string? notName = null,
        string? notClassName = null,
        string? notAutomationId = null,
        int? notControlType = null,
        bool cache = false,
        string cacheScope = "subtree",
        string cacheView = "control",
        string scope = "subtree",
        int maxResults = 50) =>
        Execute(() => service.FindAll(new UiAutomationSearchRequest
        {
            DesktopRoot = root,
            FocusedElement = focused,
            SearchFromFocused = fromFocused,
            WindowHandle = handle,
            PointX = x,
            PointY = y,
            Name = name,
            ClassName = className,
            AutomationId = automationId,
            FrameworkId = frameworkId,
            ControlType = controlType,
            ProcessId = processId,
            NotName = notName,
            NotClassName = notClassName,
            NotAutomationId = notAutomationId,
            NotControlType = notControlType,
            Scope = scope,
            MaxResults = maxResults,
            CacheRequest = CreateCacheRequest(cache, cacheScope, cacheView)
        }));

    [McpServerTool(Name = "uia_children")]
    public string Children(
        string view = "control",
        bool root = false,
        bool focused = false,
        bool fromFocused = false,
        long? handle = null,
        int? x = null,
        int? y = null,
        string? name = null,
        string? className = null,
        string? automationId = null,
        string? frameworkId = null,
        int? controlType = null,
        int? processId = null,
        bool cache = false,
        string cacheScope = "subtree",
        string cacheView = "control",
        string scope = "subtree",
        int maxResults = 50) =>
        Execute(() => service.ListChildren(
            CreateLocateRequest(root, focused, fromFocused, handle, x, y, name, className, automationId, frameworkId, controlType, processId, scope, cache, cacheScope, cacheView),
            view,
            maxResults));

    [McpServerTool(Name = "uia_descendants")]
    public string Descendants(
        string view = "control",
        bool root = false,
        bool focused = false,
        bool fromFocused = false,
        long? handle = null,
        int? x = null,
        int? y = null,
        string? name = null,
        string? className = null,
        string? automationId = null,
        string? frameworkId = null,
        int? controlType = null,
        int? processId = null,
        bool cache = false,
        string cacheScope = "subtree",
        string cacheView = "control",
        string scope = "subtree",
        int maxResults = 50) =>
        Execute(() => service.ListDescendants(
            CreateLocateRequest(root, focused, fromFocused, handle, x, y, name, className, automationId, frameworkId, controlType, processId, scope, cache, cacheScope, cacheView),
            view,
            maxResults));

    [McpServerTool(Name = "uia_navigate")]
    public string Navigate(
        string direction,
        string view = "control",
        bool root = false,
        bool focused = false,
        bool fromFocused = false,
        long? handle = null,
        int? x = null,
        int? y = null,
        string? name = null,
        string? className = null,
        string? automationId = null,
        string? frameworkId = null,
        int? controlType = null,
        int? processId = null,
        bool cache = false,
        string cacheScope = "subtree",
        string cacheView = "control",
        string scope = "subtree") =>
        Execute(() => service.Navigate(CreateLocateRequest(root, focused, fromFocused, handle, x, y, name, className, automationId, frameworkId, controlType, processId, scope, cache, cacheScope, cacheView), direction, view));

    [McpServerTool(Name = "uia_text")]
    public string Text(
        bool root = false,
        bool focused = false,
        bool fromFocused = false,
        long? handle = null,
        int? x = null,
        int? y = null,
        string? name = null,
        string? className = null,
        string? automationId = null,
        string? frameworkId = null,
        int? controlType = null,
        int? processId = null,
        bool cache = false,
        string cacheScope = "subtree",
        string cacheView = "control",
        string scope = "subtree",
        string? find = null,
        bool matchCase = false,
        bool findBackward = false) =>
        Execute(() => service.ReadText(CreateLocateRequest(root, focused, fromFocused, handle, x, y, name, className, automationId, frameworkId, controlType, processId, scope, cache, cacheScope, cacheView), find, matchCase, findBackward));

    [McpServerTool(Name = "uia_selection")]
    public string Selection(
        bool root = false,
        bool focused = false,
        bool fromFocused = false,
        long? handle = null,
        int? x = null,
        int? y = null,
        string? name = null,
        string? className = null,
        string? automationId = null,
        string? frameworkId = null,
        int? controlType = null,
        int? processId = null,
        bool cache = false,
        string cacheScope = "subtree",
        string cacheView = "control",
        string scope = "subtree") =>
        Execute(() => service.ReadSelection(CreateLocateRequest(root, focused, fromFocused, handle, x, y, name, className, automationId, frameworkId, controlType, processId, scope, cache, cacheScope, cacheView)));

    [McpServerTool(Name = "uia_table")]
    public string Table(
        bool root = false,
        bool focused = false,
        bool fromFocused = false,
        long? handle = null,
        int? x = null,
        int? y = null,
        string? name = null,
        string? className = null,
        string? automationId = null,
        string? frameworkId = null,
        int? controlType = null,
        int? processId = null,
        bool cache = false,
        string cacheScope = "subtree",
        string cacheView = "control",
        string scope = "subtree",
        int maxRows = 50,
        int maxColumns = 25) =>
        Execute(() => service.ReadTable(
            CreateLocateRequest(root, focused, fromFocused, handle, x, y, name, className, automationId, frameworkId, controlType, processId, scope, cache, cacheScope, cacheView),
            maxRows,
            maxColumns));

    [McpServerTool(Name = "uia_wait_event")]
    public string WaitEvent(
        string eventKind,
        int timeoutMs = 5000,
        int? eventId = null,
        int? propertyId = null,
        int? changeId = null,
        bool root = false,
        bool focused = false,
        bool fromFocused = false,
        long? handle = null,
        int? x = null,
        int? y = null,
        string? name = null,
        string? className = null,
        string? automationId = null,
        string? frameworkId = null,
        int? controlType = null,
        int? processId = null,
        bool cache = false,
        string cacheScope = "subtree",
        string cacheView = "control",
        string scope = "subtree") =>
        Execute(() => service.WaitForEvent(new UiAutomationEventWaitRequest
        {
            EventKind = eventKind,
            TimeoutMs = timeoutMs,
            EventId = eventId,
            PropertyId = propertyId,
            ChangeId = changeId,
            Locator = CreateLocateRequest(root, focused, fromFocused, handle, x, y, name, className, automationId, frameworkId, controlType, processId, scope, cache, cacheScope, cacheView),
            CacheRequest = CreateCacheRequest(cache, cacheScope, cacheView)
        }));

    [McpServerTool(Name = "uia_action")]
    [Description("Perform a UI Automation action on one located element. set-value writes the Value pattern and fails when the control ignores it. type (value = text, \\n is Enter, \\t is Tab) appends after the existing text; replace: true replaces it, atCaret: true inserts at the caret or selection. press (value = keys such as \"Enter\" or \"Ctrl+A Delete\") presses keys. type and press send real keys: by default they are posted to the control's own window without changing the foreground, which fails fast for Chromium/Electron content and elements without their own window. foreground: true brings the window forward briefly, focuses the element, sends the keys with SendInput and restores the previous window; only use it when the user allows the desktop to be touched.")]
    public string Action(
        string action,
        string? value = null,
        string? secondValue = null,
        double? number = null,
        double? secondNumber = null,
        int? intValue = null,
        bool root = false,
        bool focused = false,
        bool fromFocused = false,
        long? handle = null,
        int? x = null,
        int? y = null,
        string? name = null,
        string? className = null,
        string? automationId = null,
        string? frameworkId = null,
        int? controlType = null,
        int? processId = null,
        string scope = "subtree",
        bool realizeVirtualized = true,
        bool matchCase = false,
        bool findBackward = false,
        bool foreground = false,
        bool replace = false,
        bool atCaret = false) =>
        Execute(() => service.PerformAction(new UiAutomationActionRequest
        {
            Action = action,
            Locator = CreateLocateRequest(root, focused, fromFocused, handle, x, y, name, className, automationId, frameworkId, controlType, processId, scope, false, "subtree", "control", realizeVirtualized),
            StringValue = value,
            SecondStringValue = secondValue,
            NumberValue = number,
            SecondNumberValue = secondNumber,
            IntValue = intValue,
            MatchCase = matchCase,
            SearchBackward = findBackward,
            Foreground = foreground,
            Replace = replace,
            AtCaret = atCaret
        }));

    private static UiAutomationLocateRequest CreateLocateRequest(
        bool root,
        bool focused,
        bool fromFocused,
        long? handle,
        int? x,
        int? y,
        string? name,
        string? className,
        string? automationId,
        string? frameworkId,
        int? controlType,
        int? processId,
        string scope,
        bool cache,
        string cacheScope,
        string cacheView,
        bool realizeVirtualized = true,
        string? notName = null,
        string? notClassName = null,
        string? notAutomationId = null,
        int? notControlType = null) =>
        new()
        {
            DesktopRoot = root,
            FocusedElement = focused,
            SearchFromFocused = fromFocused,
            WindowHandle = handle,
            PointX = x,
            PointY = y,
            Name = name,
            ClassName = className,
            AutomationId = automationId,
            FrameworkId = frameworkId,
            ControlType = controlType,
            ProcessId = processId,
            Scope = scope,
            NotName = notName,
            NotClassName = notClassName,
            NotAutomationId = notAutomationId,
            NotControlType = notControlType,
            RealizeVirtualized = realizeVirtualized,
            CacheRequest = CreateCacheRequest(cache, cacheScope, cacheView)
        };

    private static UiAutomationCacheRequestInfo? CreateCacheRequest(bool cache, string cacheScope, string cacheView) =>
        cache
            ? new UiAutomationCacheRequestInfo
            {
                UseCache = true,
                Scope = cacheScope,
                View = cacheView
            }
            : null;
}
