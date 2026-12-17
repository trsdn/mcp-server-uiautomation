namespace UIAutomationMcp.CLI;

/// <summary>Usage for commands whose --help shows more than the general help.</summary>
internal static class CommandHelp
{
    public const string RunUsage = """
        Usage: uiamcp run --goal <intent> --handle <hwnd> [--steps <JSON array>] [--values <JSON>]
                          [--max-steps <1..20>] [--foreground] [--escalate auto|luna|ms11|none|<model>]
                          [--model ms11|luna|<model-id>] [--account <gh-user>] [--threshold <0.5..1>]
                          [--max-results <1..50>] [--allow-cloud]
        Runs a multi-step journey in one window: observe numbered controls, decide, act, wait until settled, repeat.
          --goal <intent>           what the journey should achieve
          --handle <hwnd>           the window to drive
          --steps <JSON array>      planned sub-steps, one control action each, in screen order (recommended),
                                    e.g. ["type the order number","click Find"]; without it the model infers the
                                    order and abstains when several actions fit equally
          --values <JSON>           text the run may type, e.g. {"order":"4711"}; only slot names reach the model
          --max-steps <n>           step limit (default 8)
          --foreground              lets typing into a field that ignores set-value bring the window forward
          --escalate <value>        model asked once for a step the fast model is unsure about: auto (Luna behind
                                    the default System One endpoint), luna, ms11, none or a model id.
                                    Default: `uiamcp decision set --escalate`, else auto
          --model, --account        per-call preset or model id, and GitHub account for --auth gh
          --threshold <p>           minimum probability to act (default 0.75)
          --allow-cloud             required unless the decision endpoint is loopback
        Stops on done, abstention, a stale or duplicate target, a repeated action or the step limit.
        Decisions are off until `uiamcp decision enable`.
        """;

    /// <summary>
    /// The usage for the command in <paramref name="args"/> (`run --help`, `help run`, `decision set -h`),
    /// or null when the general help applies.
    /// </summary>
    public static string? For(IReadOnlyList<string> args)
    {
        var words = args.Count > 0 && args[0].Equals("help", StringComparison.OrdinalIgnoreCase) ? args.Skip(1).ToList() : [.. args];
        if (words.Count == 0)
        {
            return null;
        }

        return words[0].ToLowerInvariant() switch
        {
            "run" => RunUsage,
            "decision" => words.Skip(1).FirstOrDefault(IsWord)?.Equals("set", StringComparison.OrdinalIgnoreCase) == true
                ? DecisionConfiguration.SetUsage
                : DecisionConfiguration.Usage,
            _ => null
        };
    }

    private static bool IsWord(string value) => !value.StartsWith('-') && !value.StartsWith('/');
}
