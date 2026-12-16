namespace UIAutomationMcp.ComInterop;

/// <summary>
/// Identity, state and actionable patterns of an element, read in one cached round trip.
/// </summary>
/// <remarks>
/// <see cref="UiAutomationElementInfo"/> reads every property and pattern one cross-process
/// call at a time, which costs tens of milliseconds per element. A summary carries what is
/// needed to choose and re-locate an element, so it can be read for many elements at once.
/// </remarks>
public sealed class UiAutomationElementSummary
{
    public string Name { get; init; } = string.Empty;

    public string NameSource { get; init; } = "uia";

    public string ClassName { get; init; } = string.Empty;

    public int ControlType { get; init; }

    public string LocalizedControlType { get; init; } = string.Empty;

    public string AutomationId { get; init; } = string.Empty;

    public string FrameworkId { get; init; } = string.Empty;

    public int ProcessId { get; init; }

    public bool IsEnabled { get; init; }

    public bool IsOffscreen { get; init; }

    public bool IsPassword { get; init; }

    public bool IsKeyboardFocusable { get; init; }

    public bool HasKeyboardFocus { get; init; }

    public bool? IsDialog { get; init; }

    public long NativeWindowHandle { get; init; }

    public UiAutomationRect BoundingRectangle { get; init; } = new();

    public int[] RuntimeId { get; init; } = [];

    public string[] Patterns { get; init; } = [];

    public UiAutomationElementReference? LabeledBy { get; init; }
}
