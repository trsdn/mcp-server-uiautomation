using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace UIAutomationMcp.ComInterop;

/// <summary>
/// Thrown when a control accepted a programmatic value but still reports its previous one,
/// which is how rich editors and many web text boxes respond to SetValue.
/// </summary>
public sealed class UiAutomationValueNotAppliedException : InvalidOperationException
{
    public UiAutomationValueNotAppliedException()
    {
    }

    public UiAutomationValueNotAppliedException(string message)
        : base(message)
    {
    }

    public UiAutomationValueNotAppliedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when background keyboard input was refused before sending, or was sent but never
/// changed the control. Foreground input is the remaining option.
/// </summary>
public sealed class UiAutomationInputNotDeliveredException : InvalidOperationException
{
    public UiAutomationInputNotDeliveredException()
    {
    }

    public UiAutomationInputNotDeliveredException(string message)
        : base(message)
    {
    }

    public UiAutomationInputNotDeliveredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>True when keystrokes were posted to the window before the failure was detected.</summary>
    public bool Posted { get; init; }
}

/// <summary>One key press with the modifiers held while it goes down.</summary>
internal sealed record KeyChord(ushort Key, IReadOnlyList<ushort> Modifiers, string Display);

/// <summary>One step of typed text: a UTF-16 unit sent as a character, or a key such as Enter.</summary>
internal readonly record struct TextStroke(char Character, ushort Key)
{
    public bool IsKey => Key != 0;
}

/// <summary>Where typed text goes.</summary>
internal enum TypePosition
{
    /// <summary>After the existing text, the way WebDriver types into an element it focuses.</summary>
    End,

    /// <summary>At the caret, replacing any selection - for text placed with select-text or move-caret.</summary>
    Caret,

    /// <summary>Instead of the existing text.</summary>
    Replace
}

/// <summary>
/// Parses key names and text into keystrokes and delivers them either as posted window messages
/// (background, the default) or through SendInput while the target window is foreground.
/// </summary>
internal static partial class KeyboardInput
{
    internal const int MaxChords = 32;
    internal const int MaxTextLength = 4096;
    internal const ushort VkTab = 0x09;
    internal const ushort VkReturn = 0x0D;
    private const ushort VkShift = 0x10;
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12;
    private const ushort VkA = 0x41;
    private const ushort VkEnd = 0x23;
    private const ushort VkLeftWindows = 0x5B;
    private const ushort VkRightWindows = 0x5C;

    private const uint WmGetTextLength = 0x000E;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmChar = 0x0102;
    private const uint EmSetSel = 0x00B1;
    private const uint InputKeyboard = 1;
    private const uint KeyEventExtendedKey = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;
    private const uint SendMessageAbortIfHung = 0x0002;
    private const uint AncestorRoot = 2;

    private static readonly Dictionary<string, ushort> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Enter"] = VkReturn,
        ["Return"] = VkReturn,
        ["Tab"] = VkTab,
        ["Escape"] = 0x1B,
        ["Esc"] = 0x1B,
        ["Backspace"] = 0x08,
        ["Delete"] = 0x2E,
        ["Del"] = 0x2E,
        ["Insert"] = 0x2D,
        ["Ins"] = 0x2D,
        ["Home"] = 0x24,
        ["End"] = 0x23,
        ["PageUp"] = 0x21,
        ["PgUp"] = 0x21,
        ["PageDown"] = 0x22,
        ["PgDn"] = 0x22,
        ["Left"] = 0x25,
        ["Up"] = 0x26,
        ["Right"] = 0x27,
        ["Down"] = 0x28,
        ["Space"] = 0x20,
        ["Apps"] = 0x5D
    };

    private static readonly Dictionary<string, (ushort Key, string Display)> ModifierKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ctrl"] = (VkControl, "Ctrl"),
        ["Control"] = (VkControl, "Ctrl"),
        ["Shift"] = (VkShift, "Shift"),
        ["Alt"] = (VkMenu, "Alt")
    };

    /// <summary>Parses space-separated chords such as <c>"Enter"</c> or <c>"Ctrl+A Delete"</c>.</summary>
    internal static IReadOnlyList<KeyChord> ParseChords(string? keys)
    {
        if (string.IsNullOrWhiteSpace(keys))
        {
            throw new ArgumentException("press needs keys, for example \"Enter\" or \"Ctrl+A Delete\".");
        }

        var parts = keys.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > MaxChords)
        {
            throw new ArgumentException($"press accepts at most {MaxChords} chords per call.");
        }

        var chords = new List<KeyChord>(parts.Length);
        foreach (var part in parts)
        {
            var tokens = part.Split('+');
            if (tokens.Any(string.IsNullOrWhiteSpace))
            {
                throw new ArgumentException($"Invalid key chord '{part}'. Write chords like Ctrl+Shift+Tab.");
            }

            var modifiers = new List<ushort>(tokens.Length - 1);
            var display = new StringBuilder();
            foreach (var token in tokens[..^1])
            {
                RejectWindowsKey(token);
                if (!ModifierKeys.TryGetValue(token, out var modifier))
                {
                    throw new ArgumentException($"'{token}' in '{part}' is not a modifier. Use Ctrl, Shift or Alt before the key.");
                }

                if (modifiers.Contains(modifier.Key))
                {
                    throw new ArgumentException($"'{part}' repeats the modifier {modifier.Display}.");
                }

                modifiers.Add(modifier.Key);
                display.Append(modifier.Display).Append('+');
            }

            var keyName = tokens[^1];
            RejectWindowsKey(keyName);
            if (ModifierKeys.ContainsKey(keyName))
            {
                throw new ArgumentException($"'{part}' must end with a key, not the modifier {keyName}.");
            }

            var (key, keyDisplay) = ParseKey(keyName);
            chords.Add(new KeyChord(key, modifiers, display.Append(keyDisplay).ToString()));
        }

        return chords;
    }

    /// <summary>
    /// Turns text into keystrokes. Line breaks become Enter and tabs become Tab; any other control
    /// character is refused, because keys belong to <c>press</c>.
    /// </summary>
    internal static IReadOnlyList<TextStroke> PlanText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            throw new ArgumentException("type needs text to type.");
        }

        if (text.Length > MaxTextLength)
        {
            throw new ArgumentException($"type accepts at most {MaxTextLength} characters per call.");
        }

        var strokes = new List<TextStroke>(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            switch (character)
            {
                case '\r':
                    if (index + 1 < text.Length && text[index + 1] == '\n')
                    {
                        index++;
                    }

                    strokes.Add(new TextStroke('\0', VkReturn));
                    continue;
                case '\n':
                    strokes.Add(new TextStroke('\0', VkReturn));
                    continue;
                case '\t':
                    strokes.Add(new TextStroke('\0', VkTab));
                    continue;
            }

            if (char.IsControl(character))
            {
                throw new ArgumentException(string.Create(CultureInfo.InvariantCulture,
                    $"Text contains the control character U+{(int)character:X4}. Send keys with press instead."));
            }

            if (char.IsHighSurrogate(character))
            {
                if (index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1]))
                {
                    throw new ArgumentException("Text contains an unpaired surrogate.");
                }

                strokes.Add(new TextStroke(character, 0));
                strokes.Add(new TextStroke(text[++index], 0));
                continue;
            }

            if (char.IsLowSurrogate(character))
            {
                throw new ArgumentException("Text contains an unpaired surrogate.");
            }

            strokes.Add(new TextStroke(character, 0));
        }

        return strokes;
    }

    /// <summary>Counts what the caller sees as characters: a surrogate pair is one, Enter and Tab are one each.</summary>
    internal static int CountCharacters(IReadOnlyList<TextStroke> strokes) =>
        strokes.Count(stroke => stroke.IsKey || !char.IsLowSurrogate(stroke.Character));

    /// <summary>
    /// Splits the strokes before the first Enter or Tab. Only the head can be checked against the
    /// control: Enter may submit, clear the field or close the window, and Tab moves focus away.
    /// </summary>
    internal static (IReadOnlyList<TextStroke> Head, IReadOnlyList<TextStroke> Tail) SplitAtFirstKey(IReadOnlyList<TextStroke> strokes)
    {
        var index = 0;
        while (index < strokes.Count && !strokes[index].IsKey)
        {
            index++;
        }

        return (strokes.Take(index).ToList(), strokes.Skip(index).ToList());
    }

    /// <summary>The text that plain character strokes produce.</summary>
    internal static string TextOf(IReadOnlyList<TextStroke> strokes) =>
        string.Concat(strokes.Where(stroke => !stroke.IsKey).Select(stroke => stroke.Character));

    /// <summary>
    /// Posted input always reaches the same window, so text after a Tab would still land in this
    /// control instead of the one focus moved to. Refuse that rather than type in the wrong place.
    /// </summary>
    internal static void ValidateBackgroundText(IReadOnlyList<TextStroke> strokes)
    {
        var tab = -1;
        for (var index = 0; index < strokes.Count; index++)
        {
            if (strokes[index].Key == VkTab)
            {
                tab = index;
            }
            else if (tab >= 0)
            {
                throw new ArgumentException(
                    "In the background, Tab may only end the text: later input would still go to this control, not to the "
                    + "one focus moved to. Split the text into separate type actions, or use --foreground.");
            }
        }
    }

    internal static void ValidateBackgroundChords(IReadOnlyList<KeyChord> chords)
    {
        var withModifier = chords.FirstOrDefault(chord => chord.Modifiers.Count > 0);
        if (withModifier is not null)
        {
            throw new ArgumentException(
                $"{withModifier.Display} needs --foreground: applications read modifier keys from the real keyboard, so a "
                + "posted chord would arrive as a plain key.");
        }
    }

    /// <summary>Posts the text to a window.</summary>
    internal static void PostText(nint window, IReadOnlyList<TextStroke> strokes)
    {
        foreach (var stroke in strokes)
        {
            if (stroke.IsKey)
            {
                // The application's TranslateMessage creates the character for Enter and Tab;
                // posting WM_CHAR too would insert it twice.
                PostKey(window, stroke.Key);
            }
            else
            {
                Post(window, WmChar, stroke.Character, 1);
            }
        }
    }

    internal static void PostChords(nint window, IReadOnlyList<KeyChord> chords)
    {
        foreach (var chord in chords)
        {
            PostKey(window, chord.Key);
        }
    }

    /// <summary>
    /// Selects all text of a Win32 edit control, or puts the caret after it. Returns false when the
    /// control did not answer.
    /// </summary>
    internal static bool PlaceCaretInEdit(nint window, bool selectAll)
    {
        if (selectAll)
        {
            return SendMessageTimeoutW(window, EmSetSel, 0, -1, SendMessageAbortIfHung, 1000, out _) != 0;
        }

        return SendMessageTimeoutW(window, WmGetTextLength, 0, 0, SendMessageAbortIfHung, 1000, out var length) != 0
            && SendMessageTimeoutW(window, EmSetSel, length, length, SendMessageAbortIfHung, 1000, out _) != 0;
    }

    internal static unsafe string GetClassName(nint window)
    {
        var buffer = stackalloc char[256];
        var length = GetClassNameW(window, buffer, 256);
        return length <= 0 ? string.Empty : new string(buffer, 0, length);
    }

    internal static nint GetRootWindow(nint window) => GetAncestor(window, AncestorRoot);

    internal static nint ForegroundWindow => GetForegroundWindow();

    internal static bool IsMinimized(nint window) => IsIconic(window);

    internal static bool IsLiveWindow(nint window) => IsWindow(window);

    /// <summary>The name of the first modifier the user is physically holding, or null.</summary>
    internal static string? HeldModifier()
    {
        foreach (var (key, name) in new[]
                 {
                     (VkControl, "Ctrl"), (VkShift, "Shift"), (VkMenu, "Alt"),
                     (VkLeftWindows, "Windows"), (VkRightWindows, "Windows")
                 })
        {
            if ((GetAsyncKeyState(key) & 0x8000) != 0)
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>
    /// Brings a top-level window to the foreground. Windows only lets the foreground thread do
    /// that, so this thread briefly shares its input state. Returns whether the window is now
    /// foreground.
    /// </summary>
    internal static bool Activate(nint window)
    {
        var foreground = GetForegroundWindow();
        var foregroundThread = foreground == 0 ? 0u : GetWindowThreadProcessId(foreground, out _);
        var self = GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != self && AttachThreadInput(self, foregroundThread, true);
        try
        {
            _ = BringWindowToTop(window);
            _ = SetForegroundWindow(window);
        }
        finally
        {
            if (attached)
            {
                _ = AttachThreadInput(self, foregroundThread, false);
            }
        }

        return GetForegroundWindow() == window;
    }

    /// <summary>
    /// Builds the events for typed text, one group per character or key. Groups are never split
    /// across SendInput calls, so stopping between calls cannot leave a modifier held down.
    /// </summary>
    internal static List<KeyboardEvent[]> BuildTextEvents(IReadOnlyList<TextStroke> strokes, TypePosition position)
    {
        var groups = new List<KeyboardEvent[]>(strokes.Count + 1);
        if (position == TypePosition.Replace)
        {
            groups.Add(ChordEvents(new KeyChord(VkA, [VkControl], "Ctrl+A")));
        }
        else if (position == TypePosition.End)
        {
            groups.Add(ChordEvents(new KeyChord(VkEnd, [VkControl], "Ctrl+End")));
        }

        for (var index = 0; index < strokes.Count; index++)
        {
            var stroke = strokes[index];
            if (stroke.IsKey)
            {
                groups.Add([KeyEvent(stroke.Key, keyUp: false), KeyEvent(stroke.Key, keyUp: true)]);
            }
            else if (char.IsHighSurrogate(stroke.Character) && index + 1 < strokes.Count)
            {
                var low = strokes[++index].Character;
                groups.Add([Unicode(stroke.Character, keyUp: false), Unicode(stroke.Character, keyUp: true),
                    Unicode(low, keyUp: false), Unicode(low, keyUp: true)]);
            }
            else
            {
                groups.Add([Unicode(stroke.Character, keyUp: false), Unicode(stroke.Character, keyUp: true)]);
            }
        }

        return groups;
    }

    internal static List<KeyboardEvent[]> BuildChordEvents(IReadOnlyList<KeyChord> chords) =>
        chords.Select(ChordEvents).ToList();

    /// <summary>Releases Ctrl, Shift and Alt after an interrupted injection.</summary>
    internal static void ReleaseModifiers() =>
        _ = Send([KeyEvent(VkControl, keyUp: true), KeyEvent(VkShift, keyUp: true), KeyEvent(VkMenu, keyUp: true)]);

    /// <summary>Injects keyboard events. Returns how many the system accepted.</summary>
    internal static unsafe int Send(ReadOnlySpan<KeyboardEvent> events)
    {
        if (events.IsEmpty)
        {
            return 0;
        }

        var inputs = new NativeInput[events.Length];
        for (var index = 0; index < events.Length; index++)
        {
            inputs[index].Type = InputKeyboard;
            inputs[index].Data.Keyboard = new NativeKeyboardInput
            {
                VirtualKey = events[index].VirtualKey,
                ScanCode = events[index].ScanCode,
                Flags = events[index].Flags
            };
        }

        fixed (NativeInput* pointer = inputs)
        {
            return (int)SendInput((uint)inputs.Length, pointer, sizeof(NativeInput));
        }
    }

    private static KeyboardEvent[] ChordEvents(KeyChord chord)
    {
        var events = new List<KeyboardEvent>(chord.Modifiers.Count * 2 + 2);
        events.AddRange(chord.Modifiers.Select(modifier => KeyEvent(modifier, keyUp: false)));
        events.Add(KeyEvent(chord.Key, keyUp: false));
        events.Add(KeyEvent(chord.Key, keyUp: true));
        events.AddRange(chord.Modifiers.Reverse().Select(modifier => KeyEvent(modifier, keyUp: true)));
        return [.. events];
    }

    private static KeyboardEvent KeyEvent(ushort key, bool keyUp) =>
        new(key, (ushort)MapVirtualKeyW(key, 0), (IsExtended(key) ? KeyEventExtendedKey : 0) | (keyUp ? KeyEventKeyUp : 0));

    private static KeyboardEvent Unicode(char character, bool keyUp) =>
        new(0, character, KeyEventUnicode | (keyUp ? KeyEventKeyUp : 0));

    private static void PostKey(nint window, ushort key)
    {
        var scanCode = (nint)(MapVirtualKeyW(key, 0) & 0xFF) << 16;
        var extended = IsExtended(key) ? (nint)1 << 24 : 0;
        Post(window, WmKeyDown, key, 1 | scanCode | extended);
        // Key-up carries the previous-state and transition bits.
        Post(window, WmKeyUp, key, 1 | scanCode | extended | (nint)1 << 30 | unchecked((nint)(1u << 31)));
    }

    private static void Post(nint window, uint message, nint wParam, nint lParam)
    {
        if (!PostMessageW(window, message, wParam, lParam))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new UiAutomationInputNotDeliveredException(
                $"Windows refused to post keyboard input to the window ({new Win32Exception(error).Message}). "
                + "It may run elevated; retry from an elevated shell or with --foreground.");
        }
    }

    private static bool IsExtended(ushort key) => key is >= 0x21 and <= 0x28 or 0x2D or 0x2E or 0x5D;

    private static (ushort Key, string Display) ParseKey(string name)
    {
        if (NamedKeys.TryGetValue(name, out var named))
        {
            return (named, NamedKeys.Keys.First(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)));
        }

        if (name.Length == 1 && char.IsAsciiLetter(name[0]))
        {
            var upper = char.ToUpperInvariant(name[0]);
            return (upper, upper.ToString());
        }

        if (name.Length == 1 && char.IsAsciiDigit(name[0]))
        {
            return (name[0], name);
        }

        if (name.Length is 2 or 3 && name[0] is 'F' or 'f'
            && int.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var function)
            && function is >= 1 and <= 24)
        {
            return ((ushort)(0x70 + function - 1), string.Create(CultureInfo.InvariantCulture, $"F{function}"));
        }

        throw new ArgumentException(
            $"Unknown key '{name}'. Use a letter, a digit, F1-F24, or one of: {string.Join(", ", NamedKeys.Keys)}. "
            + "Type characters with the type action.");
    }

    private static void RejectWindowsKey(string token)
    {
        if (token.Equals("Win", StringComparison.OrdinalIgnoreCase) || token.Equals("Windows", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Windows-key shortcuts act on the shell, not on the window, and are not supported.");
        }
    }

    internal readonly record struct KeyboardEvent(ushort VirtualKey, ushort ScanCode, uint Flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public NativeInputUnion Data;
    }

    // The union is as large as its largest member, the mouse input; SendInput checks the size.
    [StructLayout(LayoutKind.Explicit)]
    private struct NativeInputUnion
    {
        [FieldOffset(0)]
        public NativeMouseInput Mouse;

        [FieldOffset(0)]
        public NativeKeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeKeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint SendMessageTimeoutW(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeoutMs, out nint result);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int GetClassNameW(nint window, char* className, int maxCount);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetAncestor(nint window, uint flags);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BringWindowToTop(nint window);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint window);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(nint window);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachThreadInput(uint attach, uint attachTo, [MarshalAs(UnmanagedType.Bool)] bool doAttach);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial short GetAsyncKeyState(int key);

    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint MapVirtualKeyW(uint code, uint mapType);

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial uint SendInput(uint count, NativeInput* inputs, int size);
}
