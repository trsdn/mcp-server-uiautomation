using System.Text.Json;
using System.Text.RegularExpressions;

namespace UIAutomationMcp.CLI;

internal interface IDecisionOptions
{
    string? GetOption(string name);
    string RequireOption(string name);
    bool TryGetOption(string name, out string value);
    bool HasFlag(string name);
    IReadOnlyList<string> GetPositionals();
}

internal sealed record DecisionSettings
{
    public bool Enabled { get; init; }

    public string Endpoint { get; init; } = DecisionConfiguration.Ms11Endpoint;

    public string Format { get; init; } = DecisionConfiguration.SystemOneFormat;

    public string Model { get; init; } = "microsoft-decision-1-1";

    public string Auth { get; init; } = "gh";

    public string? Account { get; init; }

    /// <summary>
    /// The slower model asked once when the fast one is unsure: auto (Luna behind System One), none, a preset
    /// name or a model id. Null means auto.
    /// </summary>
    public string? Escalate { get; init; }
}

internal sealed record DecisionState(
    DecisionSettings Settings,
    string ConfigPath,
    bool ConfigExists,
    bool Enabled,
    string EnabledSource);

internal sealed record DecisionEndpoint(Uri Url, string Format, string Model, string Auth, string? Account)
{
    public bool IsLoopback => Url.IsLoopback;

    public bool IsCopilot => DecisionConfiguration.IsCopilotHost(Url);
}

internal static partial class DecisionConfiguration
{
    public const string ConfigPathVariable = "UIAMCP_DECISION_CONFIG";
    public const string SwitchVariable = "UIAMCP_DECISIONS";
    public const string DecisionsFormat = "decisions";
    public const string SystemOneFormat = "systemone";
    public const string Ms11Endpoint = "https://api.githubcopilot.com/v1/systemone";
    public const string DefaultEscalate = "auto";

    public const string Usage = """
        Usage: uiamcp decision [status|enable|disable|set|reset]
          status    show the switch, endpoint, escalation and config path (default)
          enable    turn on choose, pick, verify and run
          disable   turn them off again
          set       change the endpoint, model or escalation; see `uiamcp decision set --help`
          reset     delete the configuration (back to off, ms11 and escalate auto)
        """;

    public const string SetUsage = """
        Usage: uiamcp decision set [--preset ms11|luna] [--endpoint <url>] [--format decisions|systemone]
                                   [--model <id>] [--auth gh|none|env:<VAR>] [--account <gh-user>]
                                   [--escalate auto|luna|ms11|none|<model>]
          --preset ms11|luna        built-in GitHub Copilot preset; keeps the switch and the escalation
          --endpoint <url>          decision endpoint (https; plain http only for loopback)
          --format <format>         decisions ({model,input,questions}) or systemone ({model,state,questions})
          --model <id>              model id sent to the endpoint
          --auth gh|none|env:<VAR>  credentials; gh is only accepted for *.githubcopilot.com endpoints
          --account <gh-user>       GitHub account for --auth gh ("" clears it)
          --escalate <value>        model asked once when the fast one is unsure: auto (Luna behind System One,
                                    the default), luna, ms11, none or a model id; "" resets it to auto.
                                    A per-call --escalate wins over this setting. verify re-asks only when
                                    escalation is set explicitly (luna, ms11 or a model id), never under auto.
        At least one option is required; without one nothing is written.
        """;

    private static readonly string[] SetOptions =
        ["--preset", "--endpoint", "--format", "--model", "--auth", "--account", "--escalate"];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static readonly IReadOnlyDictionary<string, DecisionSettings> Presets =
        new Dictionary<string, DecisionSettings>(StringComparer.OrdinalIgnoreCase)
        {
            ["ms11"] = new DecisionSettings(),
            ["luna"] = new DecisionSettings
            {
                Endpoint = "https://api.githubcopilot.com/v1/decisions",
                Format = DecisionsFormat,
                Model = "gpt-6-luna-decisions",
                Auth = "gh"
            }
        };

    public static string GetConfigPath(Func<string, string?>? environment = null, string? workingDirectory = null)
    {
        var configured = (environment ?? Environment.GetEnvironmentVariable)(ConfigPathVariable);
        if (string.IsNullOrWhiteSpace(configured))
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "uiamcp", "decision.json");
        }

        return workingDirectory is null ? Path.GetFullPath(configured) : Path.GetFullPath(configured, workingDirectory);
    }

    public static DecisionState Load(Func<string, string?>? environment = null, string? workingDirectory = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var path = GetConfigPath(environment, workingDirectory);
        var exists = File.Exists(path);
        var settings = exists ? Read(path) : new DecisionSettings();
        var forced = ParseSwitch(environment(SwitchVariable));

        return forced is { } value
            ? new DecisionState(settings, path, exists, value, "environment")
            : new DecisionState(settings, path, exists, settings.Enabled, exists ? "config" : "default");
    }

    public static DecisionEndpoint Validate(DecisionSettings settings)
    {
        if (!Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out var url)
            || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("The decision endpoint must be an absolute http or https URL.");
        }

        if (url.Scheme == Uri.UriSchemeHttp && !url.IsLoopback)
        {
            throw new ArgumentException("Plain http is only allowed for loopback decision endpoints; use https.");
        }

        if (!string.IsNullOrEmpty(url.UserInfo))
        {
            throw new ArgumentException("The decision endpoint URL must not contain credentials; use --auth env:<VARIABLE>.");
        }

        if (settings.Format is not (DecisionsFormat or SystemOneFormat))
        {
            throw new ArgumentException($"The decision format must be `{DecisionsFormat}` or `{SystemOneFormat}`.");
        }

        if (string.IsNullOrWhiteSpace(settings.Model))
        {
            throw new ArgumentException("The decision model id must not be empty.");
        }

        var auth = settings.Auth;
        if (auth is not ("gh" or "none") && !EnvAuthPattern().IsMatch(auth))
        {
            throw new ArgumentException("--auth must be `gh`, `none`, or `env:<VARIABLE>`.");
        }

        if (auth == "gh" && !IsCopilotHost(url))
        {
            throw new ArgumentException(
                "--auth gh sends your GitHub token and is only allowed for *.githubcopilot.com endpoints. Use --auth env:<VARIABLE> or --auth none for other endpoints.");
        }

        if (!string.IsNullOrWhiteSpace(settings.Account) && auth != "gh")
        {
            throw new ArgumentException("--account only applies to --auth gh.");
        }

        return new DecisionEndpoint(url, settings.Format, settings.Model.Trim(), auth, NonEmpty(settings.Account));
    }

    public static DecisionEndpoint ResolveForCall(DecisionState state, IDecisionOptions input)
        => ResolveForCall(state, input.HasFlag("--allow-cloud"),
            input.TryGetOption("--model", out var model) ? model : null,
            input.TryGetOption("--account", out var account) ? account : null);

    public static DecisionEndpoint ResolveForCall(DecisionState state, bool allowCloud, string? model = null, string? account = null)
    {
        if (!state.Enabled)
        {
            throw new ArgumentException(state.EnabledSource == "environment"
                ? $"Decision commands are disabled by {SwitchVariable}."
                : "Decision commands are disabled. Turn them on with `uiamcp decision enable`; see `uiamcp decision status`.");
        }

        var settings = state.Settings;
        if (model is not null)
        {
            settings = ApplyModel(settings, model);
        }

        if (account is not null)
        {
            settings = settings with { Account = NonEmpty(account) };
        }

        var endpoint = Validate(settings);
        if (!endpoint.IsLoopback && !allowCloud)
        {
            var receiver = endpoint.IsCopilot ? "GitHub Copilot" : endpoint.Url.Host;
            throw new ArgumentException(
                $"This command sends the stated goal and candidate descriptions to {receiver}. Pass --allow-cloud to proceed.");
        }

        return endpoint;
    }

    public static object RunCommand(IDecisionOptions input, Func<string, string?>? environment = null, string? workingDirectory = null)
    {
        var positionals = input.GetPositionals();
        var subcommand = positionals.Count == 0 ? "status" : positionals[0].ToLowerInvariant();
        if (WantsHelp(input))
        {
            // The CLI prints help before it gets here; this keeps a help request from changing anything elsewhere.
            throw new ArgumentException(subcommand == "set" ? SetUsage : Usage);
        }

        var state = Load(environment, workingDirectory);

        switch (subcommand)
        {
            case "status":
                break;
            case "enable":
                Save(state.ConfigPath, state.Settings with { Enabled = true });
                break;
            case "disable":
                Save(state.ConfigPath, state.Settings with { Enabled = false });
                break;
            case "set":
                if (!SetOptions.Any(option => input.TryGetOption(option, out _)))
                {
                    throw new ArgumentException("Nothing to set; the configuration was not changed." + Environment.NewLine + SetUsage);
                }

                Save(state.ConfigPath, ApplySetOptions(state.Settings, input));
                break;
            case "reset":
                if (File.Exists(state.ConfigPath))
                {
                    File.Delete(state.ConfigPath);
                }

                break;
            default:
                throw new ArgumentException($"Unknown decision subcommand '{positionals[0]}'. Use status, enable, disable, set, or reset.");
        }

        return BuildStatus(subcommand == "status" ? state : Load(environment, workingDirectory));
    }

    internal static bool IsCopilotHost(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps
        && (url.Host.Equals("api.githubcopilot.com", StringComparison.OrdinalIgnoreCase)
            || url.Host.EndsWith(".githubcopilot.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>True for --help, -h, -? or /? anywhere in a decision command.</summary>
    internal static bool WantsHelp(IDecisionOptions input) =>
        input.HasFlag("--help") || input.HasFlag("-h") || input.TryGetOption("--help", out _)
        || input.GetPositionals().Any(value => value is "-h" or "-?" or "/?" or "/h" or "--help");

    /// <summary>The escalation setting in effect: per call, else the persisted one, else auto.</summary>
    internal static string EffectiveEscalate(DecisionSettings settings, string? perCall = null) =>
        NonEmpty(perCall) ?? NonEmpty(settings.Escalate) ?? DefaultEscalate;

    /// <summary>
    /// The preset or model to escalate to from <paramref name="primary"/>, or null when escalation is off:
    /// none disables it and auto means Luna behind the System One Copilot endpoint only.
    /// </summary>
    internal static string? EscalationTarget(DecisionEndpoint primary, string escalate)
    {
        if (escalate.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
        if (escalate.Equals(DefaultEscalate, StringComparison.OrdinalIgnoreCase))
            return primary.Format == SystemOneFormat && primary.IsCopilot ? "luna" : null;
        return escalate;
    }

    private static DecisionSettings ApplyModel(DecisionSettings settings, string model) =>
        Presets.TryGetValue(model, out var preset)
            ? preset with { Account = settings.Auth == "gh" ? settings.Account : null }
            : settings with { Model = model };

    private static DecisionSettings ApplySetOptions(DecisionSettings settings, IDecisionOptions input)
    {
        if (input.TryGetOption("--preset", out var presetName))
        {
            if (!Presets.TryGetValue(presetName, out var preset))
            {
                throw new ArgumentException("--preset must be `ms11` or `luna`.");
            }

            settings = preset with
            {
                Enabled = settings.Enabled,
                Account = settings.Auth == "gh" ? settings.Account : null,
                Escalate = settings.Escalate
            };
        }

        if (input.TryGetOption("--endpoint", out var endpoint))
        {
            settings = settings with { Endpoint = endpoint.Trim() };
        }

        if (input.TryGetOption("--format", out var format))
        {
            settings = settings with { Format = format.Trim().ToLowerInvariant() };
        }

        if (input.TryGetOption("--model", out var model))
        {
            settings = settings with { Model = model.Trim() };
        }

        if (input.TryGetOption("--auth", out var auth))
        {
            settings = settings with { Auth = auth.Trim() };
        }

        if (settings.Auth != "gh")
        {
            settings = settings with { Account = null };
        }

        if (input.TryGetOption("--account", out var account))
        {
            settings = settings with { Account = NonEmpty(account) };
        }

        if (input.TryGetOption("--escalate", out var escalate))
        {
            settings = settings with { Escalate = NonEmpty(escalate) };
        }

        Validate(settings);
        return settings;
    }

    private static object BuildStatus(DecisionState state)
    {
        string? error = null;
        DecisionEndpoint? endpoint = null;
        try
        {
            endpoint = Validate(state.Settings);
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
        }

        var escalate = EffectiveEscalate(state.Settings);
        return new
        {
            enabled = state.Enabled,
            enabledSource = state.EnabledSource,
            configPath = state.ConfigPath,
            configExists = state.ConfigExists,
            endpoint = state.Settings.Endpoint,
            format = state.Settings.Format,
            model = state.Settings.Model,
            auth = state.Settings.Auth,
            account = state.Settings.Account,
            escalate,
            escalation = EscalationModel(state.Settings, endpoint, escalate),
            requiresAllowCloud = endpoint is null || !endpoint.IsLoopback,
            valid = error is null,
            error
        };
    }

    /// <summary>The model an unsure step escalates to with these settings, or null when there is none.</summary>
    private static string? EscalationModel(DecisionSettings settings, DecisionEndpoint? primary, string escalate)
    {
        if (primary is null || EscalationTarget(primary, escalate) is not { } target)
        {
            return null;
        }

        try
        {
            return Validate(ApplyModel(settings, target)).Model;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static DecisionSettings Read(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<DecisionSettings>(File.ReadAllText(path), JsonOptions)
                ?? throw new JsonException("The file is empty.");
        }
        catch (JsonException ex)
        {
            throw new ArgumentException(
                $"Invalid decision configuration at {path}: {ex.Message} Fix the file or run `uiamcp decision reset`.");
        }
    }

    private static void Save(string path, DecisionSettings settings)
    {
        Validate(settings);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temporary, path, overwrite: true);
    }

    private static bool? ParseSwitch(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            null or "" => null,
            "on" or "1" or "true" or "enabled" => true,
            "off" or "0" or "false" or "disabled" => false,
            _ => throw new ArgumentException($"{SwitchVariable} must be `on` or `off`.")
        };

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex("^env:[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvAuthPattern();
}
