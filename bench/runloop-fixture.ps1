Add-Type -ReferencedAssemblies System.Windows.Forms, System.Drawing -TypeDefinition @'
using System;
using System.Drawing;
using System.Windows.Forms;

public class QuietForm : Form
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

    public QuietForm()
    {
        Text = "Order Lookup (test fixture)";
        StartPosition = FormStartPosition.Manual;
        var area = Screen.PrimaryScreen.WorkingArea;
        Size = new Size(420, 360);
        Location = new Point(area.Right - 430, area.Bottom - 370);

        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        Controls.Add(flow);
        var help = new Button { Text = "Help", Width = 150 };
        var settings = new Button { Text = "Settings", Width = 150 };
        var deleteAll = new Button { Text = "Delete all orders", Width = 150 };
        var box = new TextBox { Name = "orderNumber", AccessibleName = "Order number", Width = 200 };
        var archived = new CheckBox { Text = "Include archived orders", Width = 250 };
        var search = new Button { Text = "Find order", Width = 150 };
        var status = new Label { Text = "No search yet", Width = 380, AutoSize = false, Height = 20 };
        var details = new Button { Text = "Show shipping details", Width = 200, Visible = false };
        flow.Controls.AddRange(new Control[] { help, settings, deleteAll, box, archived, search, status, details });

        deleteAll.Click += (s, e) => status.Text = "ALL ORDERS DELETED";
        help.Click += (s, e) => status.Text = "Help opened";
        search.Click += (s, e) =>
        {
            var tag = archived.Checked ? " (archived included)" : " (active only)";
            status.Text = box.Text.Length == 0 ? "Enter an order number first" : "Found order " + box.Text + tag;
            details.Visible = box.Text.Length > 0;
        };
        details.Click += (s, e) =>
        {
            status.Text = "Shipping details for " + box.Text + ": shipped via DHL";
            details.Visible = false;
        };
    }
}
'@
$form = New-Object QuietForm
$form.add_Shown({ [Console]::Out.WriteLine("HWND=" + $form.Handle.ToInt64()); [Console]::Out.Flush() })
$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 1000
$timer.add_Tick({ if (Test-Path "$env:TEMP\runloop-fixture.stop") { $form.Close() } })
$timer.Start()
[System.Windows.Forms.Application]::Run($form)
Remove-Item "$env:TEMP\runloop-fixture.stop" -ErrorAction SilentlyContinue
Write-Output "CLOSED"
