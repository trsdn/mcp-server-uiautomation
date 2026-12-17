namespace UIAutomationMcp.ComInterop;

/// <summary>
/// Describes a UI Automation action request against a located element.
/// </summary>
public sealed class UiAutomationActionRequest
{
    public string Action { get; init; } = string.Empty;

    public UiAutomationLocateRequest Locator { get; init; } = new();

    public string? StringValue { get; init; }

    public string? SecondStringValue { get; init; }

    public double? NumberValue { get; init; }

    public double? SecondNumberValue { get; init; }

    public int? IntValue { get; init; }

    /// <summary>Search case-sensitively when a text verb is addressed by search string.</summary>
    public bool MatchCase { get; init; }

    /// <summary>Search backwards from the end of the document, so the last match wins.</summary>
    public bool SearchBackward { get; init; }

    /// <summary>
    /// Deliver <c>type</c>/<c>press</c> keys with SendInput: the window comes to the foreground briefly
    /// and the previous one is restored afterwards. Without it keys are posted to the control's window.
    /// </summary>
    public bool Foreground { get; init; }

    /// <summary>Select the control's existing text first, so <c>type</c> replaces it.</summary>
    public bool Replace { get; init; }

    /// <summary>
    /// Let <c>type</c> insert at the caret, replacing any selection, instead of after the existing text.
    /// </summary>
    public bool AtCaret { get; init; }
}
