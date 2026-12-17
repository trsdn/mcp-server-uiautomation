using System.Text.Json;
using System.Globalization;
using UIAutomationMcp.CLI;
using UIAutomationMcp.ComInterop;
using UIAutomationMcp.Service;

return await CliHost.RunAsync(args, RunInvocationAsync);

static async Task<int> RunInvocationAsync(string[] args, CliContext context)
{
    var service = new UiAutomationService();
    try
    {
        var filteredArgs = CliInput.StripQuietFlags(args);
        if (filteredArgs.Length == 0 || CliInput.ContainsHelpFlag(filteredArgs))
        {
            WriteCommandHelp(filteredArgs, context.Out);
            return 0;
        }

        var command = filteredArgs[0].Trim().ToLowerInvariant();

        if (command is "--version" or "-v" or "version")
        {
            context.Out.WriteLine(System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0");
            return 0;
        }

        var input = new CliInput(filteredArgs.Skip(1).ToArray());
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = !input.HasFlag("--compact")
        };

        if (command is "help" or "--help" or "-h")
        {
            WriteCommandHelp(filteredArgs, context.Out);
            return 0;
        }

        if (command == "batch")
        {
            using var executionSession = service.BeginExecutionSession();
            return await BatchRunner.RunAsync(
                input,
                (entryCommand, entryInput) => ExecuteAsync(entryCommand, entryInput, context, service),
                options,
                context);
        }

        var result = await ExecuteAsync(command, input, context, service);
        context.Out.WriteLine(JsonSerializer.Serialize(result, options));
        return 0;
    }
    catch (Exception ex)
    {
        context.Error.WriteLine(ex.Message);
        return 1;
    }
}

static async Task<object?> ExecuteAsync(string command, CliInput input, CliContext context, UiAutomationService service) => command switch
{
    "choose" => await DecisionRouter.ChooseAsync(
        input, DecisionConfiguration.Load(context.Environment, context.WorkingDirectory), context.Environment),
    "pick" => await DecisionCommands.PickAsync(
        input,
        service,
        DecisionConfiguration.Load(context.Environment, context.WorkingDirectory),
        context.Environment),
    "verify" => await DecisionCommands.VerifyAsync(
        input,
        service,
        DecisionConfiguration.Load(context.Environment, context.WorkingDirectory),
        context.Environment),
    "run" => await RunLoop.RunAsync(
        input,
        service,
        DecisionConfiguration.Load(context.Environment, context.WorkingDirectory),
        context.Environment),
    "decision" => DecisionConfiguration.RunCommand(input, context.Environment, context.WorkingDirectory),
    "desktop" => service.ProbeDesktop(),
    "snapshot" => service.CaptureSnapshot(),
    "focused" => service.GetFocusedElement(),
    "handle" => service.GetElementFromHandle(ParseHandleOption(input)),
    "find-name" => service.FindFirstByName(input.RequireOption("--name")),
    "find-class" => service.FindFirstByClassName(input.RequireOption("--class")),
    "find-automation-id" => service.FindFirstByAutomationId(input.RequireOption("--automation-id")),
    "inspect" => input.HasFlag("--try")
        ? service.TryInspect(BuildLocateRequest(input, requireExplicit: false))
        : service.Inspect(BuildLocateRequest(input, requireExplicit: false)),
    "find" => input.HasFlag("--summary")
        ? service.FindSummaries(BuildSearchRequest(input))
        : service.FindAll(BuildSearchRequest(input)),
    "children" => service.ListChildren(BuildLocateRequest(input, requireExplicit: true), input.GetOption("--view") ?? "control", ParseOptionalInt(input, "--max-results") ?? 50),
    "descendants" => service.ListDescendants(BuildLocateRequest(input, requireExplicit: true), input.GetOption("--view") ?? "control", ParseOptionalInt(input, "--max-results") ?? 50),
    "point" => service.GetElementFromPoint(ParseInt(input, "--x"), ParseInt(input, "--y")),
    "navigate" => service.Navigate(BuildLocateRequest(input, requireExplicit: true), input.RequireOption("--direction"), input.GetOption("--view") ?? "control"),
    "text" => service.ReadText(BuildLocateRequest(input, requireExplicit: true), input.GetOption("--find"), input.HasFlag("--match-case"), input.HasFlag("--find-backward")),
    "selection" => service.ReadSelection(BuildLocateRequest(input, requireExplicit: true)),
    "table" => service.ReadTable(
        BuildLocateRequest(input, requireExplicit: true),
        ParseOptionalInt(input, "--max-rows") ?? 50,
        ParseOptionalInt(input, "--max-columns") ?? 25),
    "action" => service.PerformAction(BuildActionRequest(input)),
    "wait-event" => service.WaitForEvent(BuildEventWaitRequest(input)),
    _ => throw new ArgumentException($"Unknown command '{command}'.")
};

static UiAutomationLocateRequest BuildLocateRequest(CliInput input, bool requireExplicit)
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
        CacheRequest = BuildCacheRequest(input)
    };

    if (input.TryGetOption("--control-type", out var controlTypeText))
    {
        request.ControlType = int.Parse(controlTypeText, CultureInfo.InvariantCulture);
    }

    if (input.TryGetOption("--not-control-type", out var notControlTypeText))
    {
        request.NotControlType = int.Parse(notControlTypeText, CultureInfo.InvariantCulture);
    }

    if (input.TryGetOption("--process-id", out var processIdText))
    {
        request.ProcessId = int.Parse(processIdText, CultureInfo.InvariantCulture);
    }

    if (input.TryGetOption("--handle", out var handleText))
    {
        request.WindowHandle = ParseHandleValue(handleText).ToInt64();
    }

    if (input.TryGetOption("--x", out var xText) && input.TryGetOption("--y", out var yText))
    {
        request.PointX = int.Parse(xText, CultureInfo.InvariantCulture);
        request.PointY = int.Parse(yText, CultureInfo.InvariantCulture);
    }

    var hasLocator = request.DesktopRoot
        || request.FocusedElement
        || request.WindowHandle.HasValue
        || (request.PointX.HasValue && request.PointY.HasValue)
        || !string.IsNullOrWhiteSpace(request.Name)
        || !string.IsNullOrWhiteSpace(request.ClassName)
        || !string.IsNullOrWhiteSpace(request.AutomationId)
        || !string.IsNullOrWhiteSpace(request.FrameworkId)
        || request.ControlType.HasValue
        || request.ProcessId.HasValue
        || !string.IsNullOrWhiteSpace(request.NotName)
        || !string.IsNullOrWhiteSpace(request.NotClassName)
        || !string.IsNullOrWhiteSpace(request.NotAutomationId)
        || request.NotControlType.HasValue;

    if (requireExplicit && !hasLocator)
    {
        throw new ArgumentException("A locator is required. Use flags like --focused, --root, --handle, --x/--y, --name, --class, or --automation-id.");
    }

    return request;
}

static UiAutomationSearchRequest BuildSearchRequest(CliInput input)
{
    var locate = BuildLocateRequest(input, requireExplicit: false);
    var maxResults = input.TryGetOption("--max-results", out var maxText) ? int.Parse(maxText, CultureInfo.InvariantCulture) : 50;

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

static UiAutomationActionRequest BuildActionRequest(CliInput input)
{
    var positionals = input.GetPositionals();
    if (positionals.Count == 0)
    {
        throw new ArgumentException("The action command requires an action name as the first positional argument.");
    }

    var action = positionals[0];
    var firstValue = positionals.Count > 1 ? positionals[1] : null;
    var secondValue = positionals.Count > 2 ? positionals[2] : null;

    return new UiAutomationActionRequest
    {
        Action = action,
        Locator = BuildLocateRequest(input, requireExplicit: true),
        StringValue = firstValue ?? input.GetOption("--value"),
        SecondStringValue = secondValue ?? input.GetOption("--second-value"),
        NumberValue = TryParseDouble(firstValue ?? input.GetOption("--number")),
        SecondNumberValue = TryParseDouble(secondValue ?? input.GetOption("--second-number")),
        IntValue = TryParseInt(input.GetOption("--int")),
        MatchCase = input.HasFlag("--match-case"),
        SearchBackward = input.HasFlag("--find-backward"),
        Foreground = input.HasFlag("--foreground"),
        Replace = input.HasFlag("--replace"),
        AtCaret = input.HasFlag("--at-caret")
    };
}

static UiAutomationEventWaitRequest BuildEventWaitRequest(CliInput input) => new()
{
    EventKind = input.RequireOption("--event-kind"),
    Locator = BuildLocateRequest(input, requireExplicit: false),
    CacheRequest = BuildCacheRequest(input),
    TimeoutMs = input.TryGetOption("--timeout-ms", out var timeoutText) ? int.Parse(timeoutText, CultureInfo.InvariantCulture) : 5000,
    EventId = input.TryGetOption("--event-id", out var eventIdText) ? int.Parse(eventIdText, CultureInfo.InvariantCulture) : null,
    PropertyId = input.TryGetOption("--property-id", out var propertyIdText) ? int.Parse(propertyIdText, CultureInfo.InvariantCulture) : null,
    ChangeId = input.TryGetOption("--change-id", out var changeIdText) ? int.Parse(changeIdText, CultureInfo.InvariantCulture) : null
};

static UiAutomationCacheRequestInfo? BuildCacheRequest(CliInput input)
{
    if (!input.HasFlag("--cache"))
    {
        return null;
    }

    return new UiAutomationCacheRequestInfo
    {
        UseCache = true,
        Scope = input.GetOption("--cache-scope") ?? input.GetOption("--scope") ?? "subtree",
        View = input.GetOption("--cache-view") ?? "control"
    };
}

static nint ParseHandleOption(CliInput input) => ParseHandleValue(input.RequireOption("--handle"));

static nint ParseHandleValue(string text)
{
    if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
    {
        return new nint(Convert.ToInt64(text, 16));
    }

    return new nint(long.Parse(text, CultureInfo.InvariantCulture));
}

static int ParseInt(CliInput input, string option) => int.Parse(input.RequireOption(option), CultureInfo.InvariantCulture);

static int? ParseOptionalInt(CliInput input, string option) => input.TryGetOption(option, out var value)
    ? int.Parse(value, CultureInfo.InvariantCulture)
    : null;

static double? TryParseDouble(string? value)
    => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

static int? TryParseInt(string? value)
    => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

static void WriteCommandHelp(IReadOnlyList<string> args, TextWriter output)
{
    if (CommandHelp.For(args) is { } usage)
    {
        output.WriteLine(usage);
    }
    else
    {
        WriteHelp(output);
    }
}

static void WriteHelp(TextWriter output)
{
    output.WriteLine("UIAutomationMcp CLI");
    output.WriteLine("Commands:");
    output.WriteLine("  desktop");
    output.WriteLine("  snapshot");
    output.WriteLine("  focused");
    output.WriteLine("  handle --handle <hwnd>");
    output.WriteLine("  point --x <x> --y <y>");
    output.WriteLine("  find-name --name <text>");
    output.WriteLine("  find-class --class <class>");
    output.WriteLine("  find-automation-id --automation-id <id>");
    output.WriteLine("  inspect [locator flags] [--try]");
    output.WriteLine("    --try                          return null and exit 0 when nothing matches, instead of failing");
    output.WriteLine("  find [locator flags] [--max-results <n>] [--summary]");
    output.WriteLine("    --summary                      return identity, state, bounds and available patterns, fetched in one");
    output.WriteLine("                                   cached call per element; much faster than full inspection");
    output.WriteLine("    desktop-wide subtree/descendants searches run one search per top-level window in parallel;");
    output.WriteLine("    results and order are unchanged. UIAMCP_PARALLEL_SEARCH=off searches sequentially");
    output.WriteLine("  children [locator flags] [--view raw|control|content] [--max-results <n>]");
    output.WriteLine("  descendants [locator flags] [--view raw|control|content] [--max-results <n>]");
    output.WriteLine("  navigate [locator flags] --direction <parent|first-child|last-child|next-sibling|previous-sibling|normalize> [--view raw|control|content]");
    output.WriteLine("  text [locator flags] [--find <text>] [--match-case] [--find-backward]");
    output.WriteLine("    --find <text>                  locate a run and report its offset, length and screen rectangles");
    output.WriteLine("    --match-case                   search case-sensitively (default is case-insensitive)");
    output.WriteLine("    --find-backward                search from the end, so the last match wins");
    output.WriteLine("  selection [locator flags]");
    output.WriteLine("  table [locator flags] [--max-rows <n>] [--max-columns <n>]");
    output.WriteLine("    reads a Grid/Table control as a cell matrix (defaults: 50 rows, 25 columns)");
    output.WriteLine("  action <focus|invoke|set-value|type|press|expand|collapse|toggle|select|add-to-selection|remove-from-selection|maximize|minimize|restore|close|move|resize|rotate|scroll|scroll-percent|scroll-into-view|select-text|move-caret|scroll-text-into-view|set-range-value|set-view|dock|realize|default-action> [values] [locator flags]");
    output.WriteLine("    set-value <text>               sets the Value pattern and reads it back; fails when the control ignores it");
    output.WriteLine("    type <text> [--replace|--at-caret] [--foreground]   types like a user; a real line break is Enter and a real");
    output.WriteLine("      tab is Tab (PowerShell \"`n\", \"`t\"). The CLI types \\n literally, so Windows paths stay intact. Only the");
    output.WriteLine("      text before the first Enter or Tab is checked; the rest is sent once that text arrived");
    output.WriteLine("    press <keys> [--foreground]    presses keys or chords: \"Enter\", \"Ctrl+A Delete\", \"Shift+Tab\", F1-F24");
    output.WriteLine("    type appends after the existing text; --replace replaces it, --at-caret inserts at the caret or");
    output.WriteLine("      selection (after select-text or move-caret)");
    output.WriteLine("    --foreground                   keys go through SendInput: the window comes forward, the element is focused,");
    output.WriteLine("                                   the keys are sent and the previous window is restored. Without it keys are");
    output.WriteLine("                                   posted to the control's own window without touching the foreground; that");
    output.WriteLine("                                   fails fast for Chromium/Electron and for elements without their own window,");
    output.WriteLine("                                   and modifier chords always need --foreground");
    output.WriteLine("    rotate <degrees>               rotates a Transform control; fails naming the capability when canRotate is false");
    output.WriteLine("    scroll-into-view               asks the container to bring the element into view (ScrollItem); pairs with realize");
    output.WriteLine("    select-text <text> | --int <startOffset> [--number <length>]   selects a run of text");
    output.WriteLine("    move-caret <text> | --int <offset>                             places the caret without selecting");
    output.WriteLine("    scroll-text-into-view <text> | --int <startOffset>             scrolls a text run into view");
    output.WriteLine("    text verbs also accept --match-case and --find-backward when addressed by text");
    output.WriteLine("    set-view <view-id|view-name>   switches a MultipleView control (see multipleViewPattern.supportedViews)");
    output.WriteLine("    dock <top|left|bottom|right|fill|none>");
    output.WriteLine("    realize                        realizes a virtualized item so it can be read or acted on");
    output.WriteLine("    default-action                 runs the MSAA default action (LegacyIAccessible) for controls with no modern actionable pattern");
    output.WriteLine("  choose --goal <intent> [--app <word|ppt|excel|visio> --category <name> [--session <id>]] [--choices <JSON>] [--allow-cloud]");
    output.WriteLine("    Select an Office command and/or named targets in one decision request. Does not execute commands.");
    output.WriteLine("  pick --goal <intent> [locator flags] [--action <verb> [--value <text>]] [--allow-cloud]");
    output.WriteLine("    selects from bounded UI elements; acts only when --action is explicit and the target is enabled, visible, and unique");
    output.WriteLine("  verify --expect <condition> [locator flags] [--allow-cloud]");
    output.WriteLine("    assesses a UI state against observed element metadata");
    output.WriteLine("  run --goal <intent> --handle <hwnd> [--steps <JSON array>] [--values <JSON>] [--max-steps <1..20>] [--foreground] [--allow-cloud]");
    output.WriteLine("    runs a multi-step journey locally: observe numbered controls, decide, act, wait until settled, repeat;");
    output.WriteLine("    --steps [\"type the order number\",\"click Find\"] gives the order (one control action each, recommended);");
    output.WriteLine("    without --steps the model infers the order and abstains when several actions fit equally.");
    output.WriteLine("    stops on done, abstention, a stale/duplicate target, a repeated action or the step limit (default 8).");
    output.WriteLine("    --values {\"query\":\"text\"} names text the run may type; only slot names reach the model, never the text");
    output.WriteLine("    a field that ignores set-value is typed into instead (type --replace); --foreground lets that typing");
    output.WriteLine("      bring the window forward briefly when background keys are refused or do not arrive");
    output.WriteLine("    see `uiamcp run --help` for all run options");
    output.WriteLine("    choose, pick, verify and run are off until `decision enable`; they support --model <ms11|luna|model-id> [--account <gh-user>] [--threshold <0.5..1>] [--max-results <1..50>]");
    output.WriteLine("    --escalate auto|luna|ms11|none|<model>: when the fast model is unsure, re-ask once with a slower model");
    output.WriteLine("      (auto = Luna behind the default System One endpoint; default: `decision set --escalate`, else auto);");
    output.WriteLine("      results show escalated and the deciding model. verify escalates only for an explicit luna|ms11|<model>,");
    output.WriteLine("      never under auto, so an uncertain check is not turned into a wrong not-verified");
    output.WriteLine("    --allow-cloud                   required unless the endpoint is loopback; sends the goal/expectation and limited UI element metadata");
    output.WriteLine("  decision [status|enable|disable|reset]");
    output.WriteLine("  decision set [--preset ms11|luna] [--endpoint <url>] [--format decisions|systemone] [--model <id>] [--auth gh|none|env:<VAR>] [--account <gh-user>] [--escalate auto|luna|ms11|none|<model>]");
    output.WriteLine("    persists the decision switch, endpoint and escalation (default %APPDATA%\\uiamcp\\decision.json; override with UIAMCP_DECISION_CONFIG);");
    output.WriteLine("    needs at least one option (`decision set --help` lists them); status shows escalate and the resolved escalation model");
    output.WriteLine("    UIAMCP_DECISIONS=on|off overrides the switch; --auth gh is only accepted for *.githubcopilot.com endpoints");
    output.WriteLine("  wait-event --event-kind <focus|automation|property|structure|text-edit|notification|changes|active-text-position> [--timeout-ms <ms>] [--event-id <id>] [--property-id <id>] [--change-id <id>] [locator flags]");
    output.WriteLine("    notification                   observes provider announcements (\"File saved\", \"3 results found\") in displayString");
    output.WriteLine("    changes                        observes batched provider changes; --change-id defaults to 90000 (UIA_SummaryChangeId)");
    output.WriteLine("    active-text-position           observes caret/active-position moves in a text provider, with a document offset");
    output.WriteLine("    text-edit                      observes auto-correct, IME composition, and auto-complete changes (TextEdit pattern)");
    output.WriteLine("    drag and drop are automation events: --event-kind automation --event-id 20026 (drag start), 20027 (cancel),");
    output.WriteLine("      20028 (complete), 20029 (drag enter), 20030 (drag leave), 20031 (dropped)");
    output.WriteLine("  batch [--input <file>] [--stop-on-error]");
    output.WriteLine("    runs a JSON array or NDJSON of {\"command\":\"find\",\"args\":[\"--name\",\"OK\"]} entries in one process;");
    output.WriteLine("    args may also be an object ({\"name\":\"OK\",\"summary\":true}); positionals go in command (\"action invoke\").");
    output.WriteLine("    Prints one compact line per entry: index, command, success, result or error, elapsedMs. Exit 1 if any failed.");
    output.WriteLine("  service <status|start|stop|run> [--idle-minutes <n>]");
    output.WriteLine("    commands run in a background process that keeps .NET and UI Automation loaded. The first call starts it");
    output.WriteLine("    and still runs itself; later calls forward arguments, working directory, environment and stdin to it.");
    output.WriteLine("    It stops after 15 idle minutes (UIAMCP_DAEMON_IDLE_MINUTES or --idle-minutes). UIAMCP_DAEMON=off runs");
    output.WriteLine("    every command in its own process; elevated processes never use it. Run `uiamcp service stop` before updating.");
    output.WriteLine();
    output.WriteLine("Locator flags:");
    output.WriteLine("  --root");
    output.WriteLine("  --focused");
    output.WriteLine("  --from-focused");
    output.WriteLine("  --handle <hwnd>");
    output.WriteLine("  --x <x> --y <y>");
    output.WriteLine("  --name <text>");
    output.WriteLine("  --class <class>");
    output.WriteLine("  --automation-id <id>");
    output.WriteLine("  --framework-id <id>");
    output.WriteLine("  --control-type <id>");
    output.WriteLine("  --process-id <pid>");
    output.WriteLine("  --not-name <text>                exclude elements whose name matches");
    output.WriteLine("  --not-class <class>              exclude elements whose class name matches");
    output.WriteLine("  --not-automation-id <id>         exclude elements whose automation id matches");
    output.WriteLine("  --not-control-type <id>          exclude elements of this control type");
    output.WriteLine("  --scope <element|children|descendants|subtree>");
    output.WriteLine("  --no-virtualized                 do not ask ItemContainer providers for items missing from the live tree");
    output.WriteLine("  --cache");
    output.WriteLine("  --cache-scope <element|children|descendants|subtree>");
    output.WriteLine("  --cache-view <raw|control|content>");
    output.WriteLine();
    output.WriteLine("Global flags:");
    output.WriteLine("  --compact                        emit single-line JSON instead of indented JSON");
    output.WriteLine("  -q, --quiet                      accepted for scripting compatibility");
    output.WriteLine("  -h, --help                       show this help");
    output.WriteLine("  -v, --version                    show version");
}

internal sealed class CliInput : IDecisionOptions
{
    private static readonly HashSet<string> KnownBooleanFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--root",
        "--focused",
        "--from-focused",
        "--try",
        "--match-case",
        "--find-backward",
        "--no-virtualized",
        "--allow-cloud",
        "--foreground",
        "--replace",
        "--at-caret",
        "--cache",
        "--compact",
        "--quiet",
        "--stop-on-error",
        "--summary"
    };

    private readonly Dictionary<string, string> options = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> flags = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> positionals = new();

    public CliInput(string[] args)
    {
        var passthrough = false;
        for (var index = 0; index < args.Length; index++)
        {
            var current = args[index];
            if (!passthrough && current == "--")
            {
                passthrough = true;
                continue;
            }

            if (passthrough || !current.StartsWith("--", StringComparison.Ordinal))
            {
                positionals.Add(current);
                continue;
            }

            var equals = current.IndexOf('=', StringComparison.Ordinal);
            if (equals > 2)
            {
                var optionName = current[..equals];
                var optionValue = current[(equals + 1)..];
                if (KnownBooleanFlags.Contains(optionName))
                {
                    if (!bool.TryParse(optionValue, out var explicitFlag))
                    {
                        throw new ArgumentException($"Invalid boolean value '{optionValue}' for {optionName}.");
                    }

                    if (explicitFlag)
                    {
                        flags.Add(optionName);
                    }
                }
                else
                {
                    options[optionName] = optionValue;
                }

                continue;
            }

            if (KnownBooleanFlags.Contains(current))
            {
                if (index + 1 < args.Length && bool.TryParse(args[index + 1], out var explicitBool))
                {
                    if (explicitBool)
                    {
                        flags.Add(current);
                    }

                    index++;
                }
                else
                {
                    flags.Add(current);
                }

                continue;
            }

            if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                options[current] = args[index + 1];
                index++;
                continue;
            }

            flags.Add(current);
        }
    }

    public static string[] StripQuietFlags(IReadOnlyList<string> args)
    {
        var result = new List<string>(args.Count);
        var passthrough = false;
        foreach (var arg in args)
        {
            if (arg == "--")
            {
                passthrough = true;
                result.Add(arg);
                continue;
            }

            if (!passthrough && arg is "-q" or "--quiet")
            {
                continue;
            }

            result.Add(arg);
        }

        return result.ToArray();
    }

    public static bool ContainsHelpFlag(IReadOnlyList<string> args)
    {
        foreach (var arg in args)
        {
            if (arg == "--")
            {
                return false;
            }

            if (arg.Equals("--help", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("-h", StringComparison.OrdinalIgnoreCase)
                || arg is "-?" or "/?" or "/h")
            {
                return true;
            }
        }

        return false;
    }

    public static double? ParseInvariantDouble(string? value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    public bool HasFlag(string name) => flags.Contains(name);

    public string? GetOption(string name) => options.TryGetValue(name, out var value) ? value : null;

    public bool TryGetOption(string name, out string value)
    {
        if (options.TryGetValue(name, out var found))
        {
            value = found;
            return true;
        }

        value = string.Empty;
        return false;
    }

    public string RequireOption(string name) => GetOption(name) ?? throw new ArgumentException($"Missing required option {name}.");

    public IReadOnlyList<string> GetPositionals() => positionals;
}
