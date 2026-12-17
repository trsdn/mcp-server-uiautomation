using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;

namespace UIAutomationMcp.ComInterop;

/// <summary>Keyboard verbs and value verification for <see cref="PerformAction"/>.</summary>
public static partial class UiAutomationBootstrap
{
    private const int BackgroundVerifyMs = 500;
    private const int ForegroundVerifyMs = 1000;
    private const int SetValueVerifyMs = 300;
    private const int ActivationTimeoutMs = 250;
    private const int FocusTimeoutMs = 500;
    private const int SettleReadMs = 30;
    private const int SettleLimitMs = 300;
    private const int VerifyPollMs = 15;
    private const int MaxEventsPerSend = 64;
    private const int EditControlType = 50004;
    private const int DocumentControlType = 50030;

    // Foreground input shares the desktop's focus and input stream, so the MCP server, the CLI
    // and its daemon take turns through one session-wide mutex.
    internal const string ForegroundLockName = @"Local\uiamcp-foreground-input";

    internal static int ForegroundLockWaitMs { get; set; } = 10_000;

    private const string ChromiumMessage =
        "Chromium and Electron content (browsers, Teams, VS Code, Scout) only takes keyboard input while its window is "
        + "in the foreground, so nothing was sent. Retry with --foreground: it brings the window forward briefly, "
        + "focuses the element, types and restores the previous window.";

    private const string NoOwnWindowMessage =
        "This element has no window of its own, so background keys would reach whichever control has focus in its "
        + "window. Nothing was sent. Retry with --foreground.";

    private enum ChangeOutcome
    {
        Changed,
        Unchanged,
        Unreadable,
        Gone
    }

    private static TypePosition TypePositionOf(UiAutomationActionRequest request) => (request.Replace, request.AtCaret) switch
    {
        (true, true) => throw new ArgumentException("Choose --replace or --at-caret, not both."),
        (true, false) => TypePosition.Replace,
        (false, true) => TypePosition.Caret,
        _ => TypePosition.End
    };

    private static string PerformType(IUIAutomation automation, IUIAutomationElement element, string? text, TypePosition position, bool foreground)
    {
        var strokes = KeyboardInput.PlanText(text);
        var characters = KeyboardInput.CountCharacters(strokes);
        // Enter and Tab may submit, clear the field, close the window or move focus, so the check
        // covers the text before the first of them and the rest is only sent once that text arrived.
        var (head, tail) = KeyboardInput.SplitAtFirstKey(strokes);
        var headText = KeyboardInput.TextOf(head);
        var before = ReadContent(element);
        // Replacing text with itself changes nothing, so an unchanged control proves nothing either way.
        var alreadyHeld = position == TypePosition.Replace && head.Count > 0 && before is not null && SameText(before, headText);
        var typed = position switch
        {
            TypePosition.Replace => $"Replaced the text with {characters} characters",
            TypePosition.Caret => $"Typed {characters} characters at the caret",
            _ => $"Appended {characters} characters"
        };

        if (foreground)
        {
            return RunInForeground(automation, element, send =>
            {
                var chord = PlaceCaretInForeground(automation, position);
                send(KeyboardInput.BuildTextEvents(head, chord));
                var message = head.Count == 0
                    ? $"{typed} in the foreground (not verified: the text starts with Enter or Tab)."
                    : AwaitChange(element, before, ForegroundVerifyMs, settle: true) switch
                    {
                        ChangeOutcome.Changed when position == TypePosition.Replace => ConfirmReplaced(element, headText, characters, typed),
                        ChangeOutcome.Changed => $"{typed} in the foreground.",
                        ChangeOutcome.Unreadable => $"{typed} in the foreground (not verified: the control exposes no readable value).",
                        ChangeOutcome.Gone => $"{typed} in the foreground (not verified: the control is no longer available).",
                        _ when alreadyHeld => $"{typed} in the foreground; the control already held this text.",
                        _ => throw new InvalidOperationException(
                            $"Sent {KeyboardInput.CountCharacters(head)} characters in the foreground, but the control did not change "
                            + $"within {ForegroundVerifyMs} ms{(tail.Count > 0 ? ", so the Enter or Tab after them was not sent" : string.Empty)}. "
                            + "Read the control before retrying.")
                    };
                if (tail.Count == 0)
                {
                    return message;
                }

                var middle = ReadContent(element);
                send(KeyboardInput.BuildTextEvents(tail, TypePosition.Caret));
                var after = WaitUntilStable(element, middle);
                return message + (head.Count > 0 && after is not null && middle is not null && !string.Equals(after, middle, StringComparison.Ordinal)
                    ? " Then sent the keys from the first Enter or Tab on; the control changed again."
                    : head.Count > 0
                        ? " Then sent the keys from the first Enter or Tab on (not verified: they may submit, clear the field or move focus)."
                        : string.Empty);
            });
        }

        var window = RequireOwnWindow(element);
        KeyboardInput.ValidateBackgroundText(strokes);
        // An empty control has its caret at the end already.
        if (position == TypePosition.Replace || (position == TypePosition.End && before is not { Length: 0 }))
        {
            PlaceCaretInBackground(element, window, selectAll: position == TypePosition.Replace);
        }

        KeyboardInput.PostText(window, head);
        var posted = head.Count == 0
            ? $"{typed} in the background (not verified: the text starts with Enter or Tab)."
            : AwaitChange(element, before, BackgroundVerifyMs, settle: false) switch
            {
                ChangeOutcome.Changed => $"{typed} in the background.",
                ChangeOutcome.Unreadable => $"{typed} in the background (not verified: the control exposes no readable value).",
                ChangeOutcome.Gone => $"{typed} in the background (not verified: the control is no longer available).",
                _ when alreadyHeld => $"{typed} in the background; the control already held this text.",
                _ => throw new UiAutomationInputNotDeliveredException(
                    $"Posted {KeyboardInput.CountCharacters(head)} characters, but the control did not change within {BackgroundVerifyMs} ms"
                    + $"{(tail.Count > 0 ? ", so the Enter or Tab after them was not posted" : string.Empty)}; this application "
                    + "probably reads only real keyboard input. Retry with --foreground --replace, so text that still arrives late is "
                    + "not typed twice.")
                {
                    Posted = true
                }
            };
        if (tail.Count == 0)
        {
            return posted;
        }

        KeyboardInput.PostText(window, tail);
        return head.Count == 0
            ? posted
            : posted + " Then posted the keys from the first Enter or Tab on (not verified: they may submit, clear the field or move focus).";
    }

    /// <summary>
    /// A select-all the control ignored leaves the old text next to the new one. Wait until the
    /// control holds exactly the typed text and fail loudly when it does not.
    /// </summary>
    private static string ConfirmReplaced(IUIAutomationElement element, string headText, int characters, string typed)
    {
        var watch = Stopwatch.StartNew();
        var current = ReadContent(element);
        while (current is not null && !SameText(current, headText) && watch.ElapsedMilliseconds < ForegroundVerifyMs)
        {
            Thread.Sleep(VerifyPollMs);
            current = ReadContent(element);
        }

        return current is null || SameText(current, headText)
            ? $"{typed} in the foreground."
            : throw new InvalidOperationException(
                $"Typed {characters} characters in the foreground, but the control now reads \"{Clip(current)}\" instead of only the "
                + "typed text, so the old text was probably not replaced and nothing after it was sent. Read the control before retrying.");
    }

    /// <summary>
    /// Puts the caret where the text goes, the way the focused control understands it: classic
    /// Win32 edit controls ignore Ctrl+A, so they get EM_SETSEL; other text fields get Ctrl+A or
    /// Ctrl+End. Grids and lists read those chords as moves to other cells or items, so they are
    /// refused before a key is sent. Returns the position whose chord still has to be sent.
    /// </summary>
    private static TypePosition PlaceCaretInForeground(IUIAutomation automation, TypePosition position)
    {
        if (position == TypePosition.Caret)
        {
            return position;
        }

        var focused = TryGetFocusedElement(automation)
            ?? throw new InvalidOperationException("No element has keyboard focus, so no keys were sent.");
        try
        {
            var handle = TryRead(() => focused.CurrentNativeWindowHandle, (nint)0);
            var placement = ChooseForegroundPlacement(
                handle != 0 ? KeyboardInput.GetClassName(handle) : string.Empty,
                TryRead(() => focused.CurrentControlType, 0),
                () => HasTextPattern(focused));
            if (placement == ForegroundPlacement.EditMessage)
            {
                return KeyboardInput.PlaceCaretInEdit(handle, selectAll: position == TypePosition.Replace)
                    ? TypePosition.Caret
                    : throw new InvalidOperationException("The edit control did not answer, so no keys were sent.");
            }

            if (placement == ForegroundPlacement.Chord)
            {
                return position;
            }

            var kind = TryRead(() => focused.CurrentLocalizedControlType, string.Empty) is { Length: > 0 } name ? name : "control";
            throw new InvalidOperationException(position == TypePosition.Replace
                ? $"--replace needs a text field, but keyboard focus is on a {kind}, where Ctrl+A selects items or cells instead of "
                  + "text. No keys were sent. Use --at-caret, or target the edit field itself."
                : $"Typing at the end needs a text field, but keyboard focus is on a {kind}, where Ctrl+End moves to another item or "
                  + "cell. No keys were sent. Use --at-caret to type where the caret is, or target the edit field itself.");
        }
        finally
        {
            FinalRelease(focused);
        }
    }

    internal enum ForegroundPlacement
    {
        EditMessage,
        Chord,
        Refuse
    }

    /// <summary>Win32 edit classes (Edit, WindowsForms10.EDIT.*, RichEdit*) take EM_SETSEL; other text fields take the chord.</summary>
    internal static ForegroundPlacement ChooseForegroundPlacement(string windowClass, int controlType, Func<bool> hasTextPattern) =>
        windowClass.Contains("EDIT", StringComparison.OrdinalIgnoreCase) ? ForegroundPlacement.EditMessage
        : controlType is EditControlType or DocumentControlType || hasTextPattern() ? ForegroundPlacement.Chord
        : ForegroundPlacement.Refuse;

    private static bool HasTextPattern(IUIAutomationElement element)
    {
        var text = GetPattern<IUIAutomationTextPattern>(element, UIA_PatternIds.UIA_TextPatternId);
        FinalRelease(text);
        return text is not null;
    }

    private static string PerformPress(IUIAutomation automation, IUIAutomationElement element, string? keys, bool foreground)
    {
        var chords = KeyboardInput.ParseChords(keys);
        var names = string.Join(", ", chords.Select(chord => chord.Display));
        if (foreground)
        {
            return RunInForeground(automation, element, send =>
            {
                send(KeyboardInput.BuildChordEvents(chords));
                Settle(element);
                return $"Pressed {names} in the foreground.";
            });
        }

        var window = RequireOwnWindow(element);
        KeyboardInput.ValidateBackgroundChords(chords);
        KeyboardInput.PostChords(window, chords);
        return $"Posted {names} to the control's window. Keys have no readable result; check the control.";
    }

    /// <summary>
    /// Background input goes to one window, so the element must own it; Chromium refuses posted
    /// keys altogether. Both are reported before anything is sent.
    /// </summary>
    private static nint RequireOwnWindow(IUIAutomationElement element)
    {
        var window = TryRead(() => element.CurrentNativeWindowHandle, (nint)0);
        if (IsChromium(element, window))
        {
            throw new UiAutomationInputNotDeliveredException(ChromiumMessage);
        }

        return window != 0 ? window : throw new UiAutomationInputNotDeliveredException(NoOwnWindowMessage);
    }

    private static bool IsChromium(IUIAutomationElement element, nint window) =>
        string.Equals(TryRead(() => element.CurrentFrameworkId, string.Empty), "Chrome", StringComparison.Ordinal)
        || (window != 0 && KeyboardInput.GetClassName(window).StartsWith("Chrome_", StringComparison.Ordinal));

    private static void PlaceCaretInBackground(IUIAutomationElement element, nint window, bool selectAll)
    {
        if (KeyboardInput.GetClassName(window).Contains("EDIT", StringComparison.OrdinalIgnoreCase))
        {
            if (!KeyboardInput.PlaceCaretInEdit(window, selectAll))
            {
                throw new UiAutomationInputNotDeliveredException("The edit control did not answer, so nothing was typed.");
            }

            return;
        }

        var pattern = GetPattern<IUIAutomationTextPattern>(element, UIA_PatternIds.UIA_TextPatternId)
            ?? throw new UiAutomationInputNotDeliveredException(selectAll
                ? "--replace in the background needs a Win32 edit control or the Text pattern; nothing was typed. Retry with --foreground."
                : "Appending in the background needs a Win32 edit control or the Text pattern to put the caret at the end; nothing "
                  + "was typed. Use --at-caret to type where the caret is, --replace, or --foreground.");
        IUIAutomationTextRange? range = null;
        try
        {
            range = pattern.DocumentRange;
            if (!selectAll)
            {
                range.MoveEndpointByRange(
                    TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start,
                    range,
                    TextPatternRangeEndpoint.TextPatternRangeEndpoint_End);
            }

            range.Select();
        }
        catch (COMException ex)
        {
            throw new UiAutomationInputNotDeliveredException(
                "The control refused to place its caret, so nothing was typed. Retry with --foreground.", ex);
        }
        finally
        {
            FinalRelease(range);
            FinalRelease(pattern);
        }
    }

    /// <summary>
    /// Brings the element's top-level window forward, focuses the element and runs
    /// <paramref name="work"/>, which sends events through the action it receives, while the window
    /// is still foreground. Then gives the foreground back to the window that had it - unless the
    /// user has switched elsewhere since. Only one caller on the desktop does this at a time.
    /// </summary>
    private static string RunInForeground(
        IUIAutomation automation, IUIAutomationElement element, Func<Action<List<KeyboardInput.KeyboardEvent[]>>, string> work)
    {
        using var turn = new Mutex(false, ForegroundLockName);
        bool acquired;
        try
        {
            acquired = turn.WaitOne(ForegroundLockWaitMs);
        }
        catch (AbandonedMutexException)
        {
            // A previous holder ended without releasing it; the mutex now belongs to this thread.
            acquired = true;
        }

        if (!acquired)
        {
            throw new InvalidOperationException(
                $"Another foreground keyboard action was still running after {ForegroundLockWaitMs} ms, so no keys were sent.");
        }

        try
        {
            return RunInForegroundCore(automation, element, work);
        }
        finally
        {
            turn.ReleaseMutex();
        }
    }

    private static string RunInForegroundCore(
        IUIAutomation automation, IUIAutomationElement element, Func<Action<List<KeyboardInput.KeyboardEvent[]>>, string> work)
    {
        var window = FindNearestWindow(automation, element);
        var root = KeyboardInput.GetRootWindow(window);
        if (root == 0)
        {
            root = window;
        }

        if (KeyboardInput.IsMinimized(root))
        {
            throw new InvalidOperationException("The window is minimized. Restore it first (action restore), then retry.");
        }

        if (KeyboardInput.HeldModifier() is { } held)
        {
            throw new InvalidOperationException($"The {held} key is held down on the keyboard, so injected keys would combine with it. Nothing was sent.");
        }

        var previous = KeyboardInput.ForegroundWindow;
        var switched = previous != root;
        if (switched && !ActivateWithin(root))
        {
            throw new InvalidOperationException("Windows did not let the window come to the foreground, so no keys were sent.");
        }

        string message;
        try
        {
            FocusAndConfirm(automation, element);
            message = work(groups => SendGroups(root, groups));
        }
        finally
        {
            if (switched)
            {
                RestoreForeground(previous, root);
            }
        }

        if (!switched)
        {
            return message;
        }

        return KeyboardInput.ForegroundWindow == previous
            ? message + " The previous window is in front again."
            : message + " The previous window could not be brought back.";
    }

    private static bool ActivateWithin(nint root)
    {
        var watch = Stopwatch.StartNew();
        if (KeyboardInput.Activate(root))
        {
            return true;
        }

        while (watch.ElapsedMilliseconds < ActivationTimeoutMs)
        {
            Thread.Sleep(10);
            if (KeyboardInput.ForegroundWindow == root)
            {
                return true;
            }
        }

        return false;
    }

    private static void RestoreForeground(nint previous, nint root)
    {
        // The user may have moved on while keys were sent; do not take the foreground back from them.
        if (previous != 0 && KeyboardInput.IsLiveWindow(previous) && KeyboardInput.ForegroundWindow == root)
        {
            _ = KeyboardInput.Activate(previous);
        }
    }

    private static void FocusAndConfirm(IUIAutomation automation, IUIAutomationElement element)
    {
        try
        {
            element.SetFocus();
        }
        catch (COMException ex)
        {
            throw new InvalidOperationException("The element cannot take keyboard focus, so no keys were sent.", ex);
        }

        var watch = Stopwatch.StartNew();
        while (!HasFocusWithin(automation, element))
        {
            if (watch.ElapsedMilliseconds >= FocusTimeoutMs)
            {
                throw new InvalidOperationException("Keyboard focus did not reach the element, so no keys were sent.");
            }

            Thread.Sleep(10);
        }
    }

    /// <summary>True when the focused element is the element or lies inside it.</summary>
    private static bool HasFocusWithin(IUIAutomation automation, IUIAutomationElement element)
    {
        var current = TryGetFocusedElement(automation);
        IUIAutomationTreeWalker? walker = null;
        try
        {
            for (var depth = 0; current is not null && depth < 32; depth++)
            {
                var candidate = current;
                if (TryRead(() => automation.CompareElements(candidate, element) != 0, false))
                {
                    return true;
                }

                var parentWalker = walker ??= automation.RawViewWalker;
                var parent = TryRead(() => parentWalker.GetParentElement(candidate), null);
                FinalRelease(current);
                current = parent;
            }

            return false;
        }
        finally
        {
            FinalRelease(current);
            FinalRelease(walker);
        }
    }

    private static void SendGroups(nint root, List<KeyboardInput.KeyboardEvent[]> groups)
    {
        var total = groups.Sum(group => group.Length);
        var sent = 0;
        var batch = new List<KeyboardInput.KeyboardEvent>(MaxEventsPerSend);
        var index = 0;
        while (index < groups.Count)
        {
            batch.Clear();
            while (index < groups.Count && (batch.Count == 0 || batch.Count + groups[index].Length <= MaxEventsPerSend))
            {
                batch.AddRange(groups[index++]);
            }

            if (KeyboardInput.ForegroundWindow != root)
            {
                throw new InvalidOperationException(sent == 0
                    ? "Another window took the foreground, so no keys were sent."
                    : $"Another window took the foreground after {sent} of {total} key events; stopped. Read the control before retrying.");
            }

            var accepted = KeyboardInput.Send(CollectionsMarshal.AsSpan(batch));
            if (accepted != batch.Count)
            {
                KeyboardInput.ReleaseModifiers();
                throw new InvalidOperationException(
                    $"Windows accepted only {sent + accepted} of {total} key events; a higher-privileged window may be blocking input.");
            }

            sent += accepted;
        }
    }

    private static nint FindNearestWindow(IUIAutomation automation, IUIAutomationElement element)
    {
        var handle = TryRead(() => element.CurrentNativeWindowHandle, (nint)0);
        if (handle != 0)
        {
            return handle;
        }

        var walker = automation.RawViewWalker;
        IUIAutomationElement? current = null;
        try
        {
            current = TryRead(() => walker.GetParentElement(element), null);
            for (var depth = 0; current is not null && depth < 64; depth++)
            {
                var candidate = current;
                handle = TryRead(() => candidate.CurrentNativeWindowHandle, (nint)0);
                if (handle != 0)
                {
                    return handle;
                }

                var parent = TryRead(() => walker.GetParentElement(candidate), null);
                FinalRelease(current);
                current = parent;
            }
        }
        finally
        {
            FinalRelease(current);
            FinalRelease(walker);
        }

        throw new InvalidOperationException("No window was found for this element, so no keys were sent.");
    }

    /// <summary>Reads what typing changes: the Value, else the document text. Null when neither is readable.</summary>
    private static string? ReadContent(IUIAutomationElement element)
    {
        if (TryRead(() => element.CurrentIsPassword != 0, false))
        {
            return null;
        }

        var value = GetPattern<IUIAutomationValuePattern>(element, UIA_PatternIds.UIA_ValuePatternId);
        if (value is not null)
        {
            try
            {
                if (TryRead<string?>(() => value.CurrentValue, null) is { } current)
                {
                    return current;
                }
            }
            finally
            {
                FinalRelease(value);
            }
        }

        var text = GetPattern<IUIAutomationTextPattern>(element, UIA_PatternIds.UIA_TextPatternId);
        if (text is null)
        {
            return null;
        }

        IUIAutomationTextRange? range = null;
        try
        {
            range = TryRead<IUIAutomationTextRange?>(() => text.DocumentRange, null);
            var document = range;
            return document is null ? null : TryRead<string?>(() => document.GetText(-1), null);
        }
        finally
        {
            FinalRelease(range);
            FinalRelease(text);
        }
    }

    private static ChangeOutcome AwaitChange(IUIAutomationElement element, string? before, int timeoutMs, bool settle)
    {
        if (before is null)
        {
            if (settle)
            {
                Settle(element);
            }

            return ChangeOutcome.Unreadable;
        }

        var watch = Stopwatch.StartNew();
        string? current;
        var unreadable = 0;
        while (true)
        {
            current = ReadContent(element);
            if (current is not null && !string.Equals(current, before, StringComparison.Ordinal))
            {
                break;
            }

            // The control was readable before, so reads that keep failing mean it went away,
            // typically because the keys closed its window; that is not "unchanged".
            unreadable = current is null ? unreadable + 1 : 0;
            if (unreadable >= 2)
            {
                return ChangeOutcome.Gone;
            }

            if (watch.ElapsedMilliseconds >= timeoutMs)
            {
                return ChangeOutcome.Unchanged;
            }

            Thread.Sleep(VerifyPollMs);
        }

        if (settle)
        {
            _ = WaitUntilStable(element, current);
        }

        return ChangeOutcome.Changed;
    }

    /// <summary>
    /// Injected keys are routed in order, so once the content stops changing the window has
    /// received them all and the foreground can move on without keys landing elsewhere.
    /// </summary>
    private static void Settle(IUIAutomationElement element) => _ = WaitUntilStable(element, ReadContent(element));

    /// <summary>Reads until two reads agree or the limit passes, and returns the last read.</summary>
    private static string? WaitUntilStable(IUIAutomationElement element, string? current)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < SettleLimitMs)
        {
            Thread.Sleep(SettleReadMs);
            var next = ReadContent(element);
            if (string.Equals(next, current, StringComparison.Ordinal))
            {
                return next;
            }

            current = next;
        }

        return current;
    }

    /// <summary>
    /// SetValue succeeds on controls that then ignore the value. Read it back and fail loudly in
    /// that case, so callers can type instead of trusting a value that never arrived.
    /// </summary>
    internal static string VerifyValue(string? before, string target, Func<string?> read, string success)
    {
        if (before is null)
        {
            return success;
        }

        var after = read();
        var watch = Stopwatch.StartNew();
        // Web content applies values asynchronously; give it a moment before concluding.
        while (after is not null && !SameText(after, target) && SameText(after, before) && watch.ElapsedMilliseconds < SetValueVerifyMs)
        {
            Thread.Sleep(VerifyPollMs);
            after = read();
        }

        if (after is null || SameText(after, target))
        {
            return success;
        }

        if (SameText(after, before))
        {
            throw new UiAutomationValueNotAppliedException(
                "The control accepted the value but still shows its previous content; it ignores programmatic values, as rich "
                + "editors and many web apps do. Type it instead: action type <text> --replace.");
        }

        return $"{success} The control reports \"{Clip(after)}\".";
    }

    /// <summary>Compares text the way a user reads it: line-break style and trailing line breaks do not count.</summary>
    internal static bool SameText(string left, string right) =>
        string.Equals(NormalizeText(left), NormalizeText(right), StringComparison.Ordinal);

    private static string NormalizeText(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n');

    private static string Clip(string text) => text.Length <= 60 ? text : string.Concat(text.AsSpan(0, 60), "…");
}
