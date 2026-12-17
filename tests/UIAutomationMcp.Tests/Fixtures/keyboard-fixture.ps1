# A never-activated window for the keyboard tests: a plain text box, one that ignores programmatic
# values the way rich editors do, and one that reports the keys it receives.
Add-Type -ReferencedAssemblies System.Windows.Forms, System.Drawing -TypeDefinition @'
using System;
using System.Drawing;
using System.Windows.Forms;

public class StubbornTextBox : TextBox
{
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x000C) // WM_SETTEXT: report success and keep the old text
        {
            m.Result = (IntPtr)1;
            return;
        }

        base.WndProc(ref m);
    }
}

public class KeyboardForm : Form
{
    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            return p;
        }
    }

    public KeyboardForm()
    {
        Text = "Keyboard (test fixture)";
        StartPosition = FormStartPosition.Manual;
        var area = Screen.PrimaryScreen.WorkingArea;
        Size = new Size(420, 300);
        Location = new Point(area.Right - 430, area.Bottom - 310);

        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        Controls.Add(flow);
        var notes = new TextBox { Name = "notes", AccessibleName = "Notes", Width = 300 };
        var locked = new StubbornTextBox { Name = "locked", AccessibleName = "Locked notes", Width = 300 };
        var shortcut = new TextBox { Name = "shortcut", AccessibleName = "Shortcut field", Width = 300 };
        var chat = new TextBox { Name = "chat", AccessibleName = "Chat box", Width = 300 };
        var status = new Label { Text = "No key yet", Width = 380, AutoSize = false, Height = 20 };
        flow.Controls.AddRange(new Control[] { notes, locked, shortcut, chat, status });

        shortcut.KeyDown += (s, e) =>
        {
            status.Text = "Key " + (int)e.KeyCode + (e.Control ? " with Ctrl" : "");
            e.SuppressKeyPress = true;
        };

        // Like a chat input: Enter sends the text and empties the box.
        chat.KeyDown += (s, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            status.Text = "Sent " + chat.Text;
            chat.Clear();
            e.SuppressKeyPress = true;
        };
    }
}
'@
$form = New-Object KeyboardForm
$form.add_Shown({ [Console]::Out.WriteLine("HWND=" + $form.Handle.ToInt64()); [Console]::Out.Flush() })
$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 250
$timer.add_Tick({ if (Test-Path "$env:TEMP\keyboard-fixture.stop") { $form.Close() } })
$timer.Start()
[System.Windows.Forms.Application]::Run($form)
Remove-Item "$env:TEMP\keyboard-fixture.stop" -ErrorAction SilentlyContinue
