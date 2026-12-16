using System.Diagnostics;
using System.Globalization;
using UIAutomationMcp.CLI;
using UIAutomationMcp.ComInterop;
using UIAutomationMcp.Service;

namespace UIAutomationMcp.Tests;

public sealed class KeyboardInputTests
{
    [Fact]
    public void ParseChords_ReadsModifiersKeysAndFunctionKeys()
    {
        var chords = KeyboardInput.ParseChords("ctrl+shift+tab  Enter f5 a 7");

        Assert.Equal(["Ctrl+Shift+Tab", "Enter", "F5", "A", "7"], chords.Select(chord => chord.Display));
        Assert.Equal([(ushort)0x11, (ushort)0x10], chords[0].Modifiers);
        Assert.Equal(0x09, chords[0].Key);
        Assert.Equal(0x74, chords[2].Key);
        Assert.Equal('A', chords[3].Key);
    }

    [Theory]
    [InlineData("Win+R")]
    [InlineData("Ctrl+Windows+D")]
    [InlineData("Ctrl+Ctrl+A")]
    [InlineData("Ctrl+")]
    [InlineData("Shift")]
    [InlineData("Hyper+A")]
    [InlineData("F25")]
    [InlineData("Banana")]
    [InlineData("   ")]
    public void ParseChords_RejectsWhatCannotBePressed(string keys) =>
        Assert.Throws<ArgumentException>(() => KeyboardInput.ParseChords(keys));

    [Fact]
    public void ParseChords_LimitsChordsPerCall()
    {
        Assert.Equal(KeyboardInput.MaxChords, KeyboardInput.ParseChords(string.Join(' ', Enumerable.Repeat("Tab", KeyboardInput.MaxChords))).Count);
        Assert.Throws<ArgumentException>(() => KeyboardInput.ParseChords(string.Join(' ', Enumerable.Repeat("Tab", KeyboardInput.MaxChords + 1))));
    }

    [Fact]
    public void PlanText_TurnsLineBreaksAndTabsIntoKeysAndCountsUserCharacters()
    {
        var strokes = KeyboardInput.PlanText("a\r\nb\rc\nd\t\U0001F600");

        Assert.Equal(
            [
                new TextStroke('a', 0), new TextStroke('\0', KeyboardInput.VkReturn),
                new TextStroke('b', 0), new TextStroke('\0', KeyboardInput.VkReturn),
                new TextStroke('c', 0), new TextStroke('\0', KeyboardInput.VkReturn),
                new TextStroke('d', 0), new TextStroke('\0', KeyboardInput.VkTab),
                new TextStroke('\uD83D', 0), new TextStroke('\uDE00', 0)
            ],
            strokes);
        Assert.Equal(9, KeyboardInput.CountCharacters(strokes));
    }

    [Theory]
    [InlineData("")]
    [InlineData("bell\u0007")]
    public void PlanText_RejectsTextThatIsNotTypeable(string text) =>
        Assert.Throws<ArgumentException>(() => KeyboardInput.PlanText(text));

    [Fact]
    public void PlanText_RejectsUnpairedSurrogates()
    {
        // Built here: xUnit replaces lone surrogates in InlineData with U+FFFD.
        foreach (var text in new[] { "lone " + '\uD83D' + " high", "lone " + '\uDE00' + " low", "ends high " + '\uD83D' })
        {
            Assert.Throws<ArgumentException>(() => KeyboardInput.PlanText(text));
        }
    }

    [Fact]
    public void PlanText_LimitsTextPerCall()
    {
        Assert.Equal(KeyboardInput.MaxTextLength, KeyboardInput.PlanText(new string('x', KeyboardInput.MaxTextLength)).Count);
        Assert.Throws<ArgumentException>(() => KeyboardInput.PlanText(new string('x', KeyboardInput.MaxTextLength + 1)));
    }

    [Fact]
    public void Background_AllowsTabOnlyAtTheEndAndNoModifiers()
    {
        KeyboardInput.ValidateBackgroundText(KeyboardInput.PlanText("name\t\t"));
        KeyboardInput.ValidateBackgroundChords(KeyboardInput.ParseChords("Enter Tab F2"));

        var tab = Assert.Throws<ArgumentException>(() => KeyboardInput.ValidateBackgroundText(KeyboardInput.PlanText("name\tsecond field")));
        Assert.Contains("--foreground", tab.Message, StringComparison.Ordinal);
        var chord = Assert.Throws<ArgumentException>(() => KeyboardInput.ValidateBackgroundChords(KeyboardInput.ParseChords("Enter Ctrl+A")));
        Assert.Contains("Ctrl+A needs --foreground", chord.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ForegroundEvents_KeepEachCharacterAndChordWholeAndReleaseModifiersInReverse()
    {
        var text = KeyboardInput.BuildTextEvents(KeyboardInput.PlanText("\U0001F600\n"), TypePosition.Replace);

        Assert.Equal([4, 4, 2], text.Select(group => group.Length));
        Assert.Equal([0x11, 'A', 'A', 0x11], text[0].Select(item => (int)item.VirtualKey));
        Assert.Equal([0u, 0u, 2u, 2u], text[0].Select(item => item.Flags & 2u));
        Assert.Equal([0xD83D, 0xD83D, 0xDE00, 0xDE00], text[1].Select(item => (int)item.ScanCode));

        Assert.Equal([0x11, 0x23, 0x23, 0x11],
            KeyboardInput.BuildTextEvents(KeyboardInput.PlanText("x"), TypePosition.End)[0].Select(item => (int)item.VirtualKey));
        Assert.Single(KeyboardInput.BuildTextEvents(KeyboardInput.PlanText("x"), TypePosition.Caret));

        var chord = Assert.Single(KeyboardInput.BuildChordEvents(KeyboardInput.ParseChords("Ctrl+Shift+End")));
        Assert.Equal([0x11, 0x10, 0x23, 0x23, 0x10, 0x11], chord.Select(item => (int)item.VirtualKey));
        Assert.Equal(1u, chord[2].Flags & 1u);
    }

    [Fact]
    public void SplitAtFirstKey_ChecksOnlyTheTextBeforeEnterOrTab()
    {
        var (head, tail) = KeyboardInput.SplitAtFirstKey(KeyboardInput.PlanText("hi \U0001F600\nnext\tlast"));

        Assert.Equal("hi \U0001F600", KeyboardInput.TextOf(head));
        Assert.Equal(0x0D, tail[0].Key);
        Assert.Equal("nextlast", KeyboardInput.TextOf(tail));

        var (none, all) = KeyboardInput.SplitAtFirstKey(KeyboardInput.PlanText("\tname"));
        Assert.Empty(none);
        Assert.Equal(5, all.Count);
        Assert.Empty(KeyboardInput.SplitAtFirstKey(KeyboardInput.PlanText("plain")).Tail);
    }

    [Theory]
    [InlineData("Edit", 50004, false, "EditMessage")]
    [InlineData("WindowsForms10.EDIT.app.0.141b42a_r6_ad1", 50004, false, "EditMessage")]
    [InlineData("RICHEDIT50W", 50030, true, "EditMessage")]
    [InlineData("", 50004, false, "Chord")]
    [InlineData("Chrome_RenderWidgetHostHWND", 50030, true, "Chord")]
    [InlineData("", 50033, true, "Chord")]
    [InlineData("WindowsForms10.Window.8.app.0.141b42a_r6_ad1", 50029, false, "Refuse")]
    [InlineData("", 50007, false, "Refuse")]
    public void ForegroundPlacement_UsesEditMessagesForWin32EditsAndRefusesGridsAndLists(
        string windowClass, int controlType, bool hasTextPattern, string expected) =>
        Assert.Equal(expected, UiAutomationBootstrap.ChooseForegroundPlacement(windowClass, controlType, () => hasTextPattern).ToString());

    [Theory]
    [InlineData("a\r\nb\r\n", "a\nb", true)]
    [InlineData("a\rb", "a\nb", true)]
    [InlineData("a b", "a\nb", false)]
    [InlineData("A", "a", false)]
    public void SameText_IgnoresOnlyLineBreakStyle(string left, string right, bool expected) =>
        Assert.Equal(expected, UiAutomationBootstrap.SameText(left, right));

    [Fact]
    public void VerifyValue_FailsWhenTheControlKeepsItsPreviousValue()
    {
        Assert.Equal("ok", UiAutomationBootstrap.VerifyValue("old", "new", () => "new", "ok"));
        Assert.Equal("ok", UiAutomationBootstrap.VerifyValue(null, "new", () => "old", "ok"));
        Assert.Equal("ok", UiAutomationBootstrap.VerifyValue("same", "same", () => "same", "ok"));
        Assert.Equal("ok The control reports \"NEW!\".", UiAutomationBootstrap.VerifyValue("old", "new", () => "NEW!", "ok"));

        var reads = 0;
        Assert.Equal("ok", UiAutomationBootstrap.VerifyValue("old", "new", () => ++reads < 3 ? "old" : "new", "ok"));

        var error = Assert.Throws<UiAutomationValueNotAppliedException>(() =>
            UiAutomationBootstrap.VerifyValue("old", "new", () => "old", "ok"));
        Assert.Contains("action type <text> --replace", error.Message, StringComparison.Ordinal);
    }
}

/// <summary>Starts the keyboard fixture once for all background keyboard tests.</summary>
public sealed class KeyboardFixtureWindow : IDisposable
{
    private readonly Process? process;
    private readonly string temp = Path.Combine(Path.GetTempPath(), $"uiamcp-keyboard-{Guid.NewGuid():N}");

    public KeyboardFixtureWindow()
    {
        if (Environment.GetEnvironmentVariable("UIACHECK_ISOLATED_DESKTOP") != "1" || !DesktopAvailability.IsAvailable)
        {
            return;
        }

        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "UIAutomationMcp.sln")))
        {
            repository = repository.Parent;
        }

        var fixturePath = Path.Combine(
            repository?.FullName ?? throw new InvalidOperationException("Could not locate the UI Automation repository."),
            "tests", "UIAutomationMcp.Tests", "Fixtures", "keyboard-fixture.ps1");
        Directory.CreateDirectory(temp);
        var start = new ProcessStartInfo("powershell.exe")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true
        };
        foreach (var argument in new[] { "-NoProfile", "-STA", "-File", fixturePath })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["TEMP"] = temp;
        start.Environment["TMP"] = temp;
        process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the keyboard fixture.");
        string? line;
        do
        {
            line = process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        }
        while (line is not null && !line.StartsWith("HWND=", StringComparison.Ordinal));

        Handle = long.Parse(line?["HWND=".Length..] ?? throw new InvalidOperationException("The keyboard fixture did not start."),
            CultureInfo.InvariantCulture);
    }

    public long Handle { get; }

    public void Dispose()
    {
        if (process is not null)
        {
            File.WriteAllText(Path.Combine(temp, "keyboard-fixture.stop"), string.Empty);
            if (!process.WaitForExit(10_000))
            {
                process.Kill();
            }

            process.Dispose();
        }

        if (Directory.Exists(temp))
        {
            Directory.Delete(temp, recursive: true);
        }
    }
}

public sealed class BackgroundKeyboardTests(KeyboardFixtureWindow window) : IClassFixture<KeyboardFixtureWindow>
{
    private readonly UiAutomationService service = new();

    [IsolatedDesktopFact]
    public void Type_AppendsReplacesAndInsertsAtTheCaretInTheBackground()
    {
        // set-value leaves the caret at the start, so appending has to move it.
        SetValue("Notes", "first");

        Assert.Equal("Appended 5 characters in the background.", Act("type", "Notes", " line").Message);
        Assert.Equal("first line", ValueOf("Notes"));
        Assert.Equal("Replaced the text with 3 characters in the background.", Act("type", "Notes", "new", replace: true).Message);
        Assert.Equal("new", ValueOf("Notes"));

        // set-value leaves the caret at the start, which is exactly where --at-caret has to type.
        SetValue("Notes", "new");
        Assert.Equal("Typed 3 characters at the caret in the background.", Act("type", "Notes", "re-", atCaret: true).Message);
        Assert.Equal("re-new", ValueOf("Notes"));
        Assert.Throws<ArgumentException>(() => Act("type", "Notes", "x", replace: true, atCaret: true));
    }

    [IsolatedDesktopFact]
    public void SetValue_ReportsAControlThatIgnoresIt_AndTypingStillReachesIt()
    {
        Act("type", "Locked notes", "kept", replace: true);

        Assert.Throws<UiAutomationValueNotAppliedException>(() => Act("set-value", "Locked notes", "lost"));
        Assert.Equal("kept", ValueOf("Locked notes"));
        Assert.Equal("Value updated.", Act("set-value", "Notes", "plain").Message);
    }

    [IsolatedDesktopFact]
    public async Task RunLoopTypesIntoAFieldThatIgnoresSetValue()
    {
        var summary = service.FindSummaries(new UiAutomationSearchRequest
        {
            WindowHandle = window.Handle,
            Scope = "subtree",
            MaxResults = 64
        }).Single(item => item.Name == "Locked notes");

        var result = await new RunLoop.UiaDriver(service, window.Handle)
            .ActAsync(new RunLoop.Control(summary, window.Handle), "set-value", "order 7319", CancellationToken.None);

        Assert.Equal("Replaced the text with 10 characters in the background.", Assert.IsType<UiAutomationActionResult>(result).Message);
        Assert.Equal("order 7319", ValueOf("Locked notes"));
    }

    [IsolatedDesktopFact]
    public void Type_ConfirmsTheTextBeforeEnter_WhenEnterSendsAndClearsTheField()
    {
        var result = Act("type", "Chat box", "hello\n");

        Assert.StartsWith("Appended 6 characters in the background. Then posted the keys from the first Enter", result.Message, StringComparison.Ordinal);
        Assert.True(SpinWait.SpinUntil(() => StatusText() == "Sent hello", TimeSpan.FromSeconds(2)), StatusText());
        Assert.Equal(string.Empty, ValueOf("Chat box"));
    }

    [IsolatedDesktopFact]
    public void ForegroundTyping_WaitsForTheDesktopWideLock_AndSendsNothingWithoutIt()
    {
        SetValue("Notes", "untouched");
        using var held = new Mutex(true, UiAutomationBootstrap.ForegroundLockName, out var created);
        Assert.True(created);
        var wait = UiAutomationBootstrap.ForegroundLockWaitMs;
        UiAutomationBootstrap.ForegroundLockWaitMs = 200;
        try
        {
            var error = Assert.Throws<InvalidOperationException>(() => service.PerformAction(new UiAutomationActionRequest
            {
                Action = "type",
                Locator = Locate("Notes"),
                StringValue = "x",
                Foreground = true
            }));

            Assert.Contains("Another foreground keyboard action", error.Message, StringComparison.Ordinal);
            Assert.Equal("untouched", ValueOf("Notes"));
        }
        finally
        {
            UiAutomationBootstrap.ForegroundLockWaitMs = wait;
            held.ReleaseMutex();
        }
    }

    [IsolatedDesktopFact]
    public void Press_DeliversPlainKeysAndRefusesModifiersInTheBackground()
    {
        Act("press", "Shortcut field", "Enter");
        Assert.True(SpinWait.SpinUntil(() => StatusText() == "Key 13", TimeSpan.FromSeconds(2)), StatusText());

        var refused = Assert.Throws<ArgumentException>(() => Act("press", "Shortcut field", "Ctrl+S"));
        Assert.Contains("--foreground", refused.Message, StringComparison.Ordinal);
        Assert.Equal("Key 13", StatusText());
        Assert.Throws<ArgumentException>(() => Act("type", "Notes", "a\tb"));
    }

    private UiAutomationActionResult Act(string verb, string name, string value, bool replace = false, bool atCaret = false) =>
        service.PerformAction(new UiAutomationActionRequest
        {
            Action = verb,
            Locator = Locate(name),
            StringValue = value,
            Replace = replace,
            AtCaret = atCaret
        });

    private void SetValue(string name, string value) => Act("set-value", name, value);

    private string? ValueOf(string name) => service.Inspect(Locate(name)).ValuePattern?.Value;

    private string StatusText() => service.FindSummaries(new UiAutomationSearchRequest
    {
        WindowHandle = window.Handle,
        Scope = "subtree",
        MaxResults = 64
    }).FirstOrDefault(item => item.ControlType == 50020)?.Name ?? string.Empty;

    private UiAutomationLocateRequest Locate(string name) => new()
    {
        WindowHandle = window.Handle,
        Name = name,
        ControlType = 50004,
        Scope = "descendants"
    };
}
