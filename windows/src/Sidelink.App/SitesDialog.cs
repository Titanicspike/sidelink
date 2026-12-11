using Sidelink.Core;

namespace Sidelink.App;

/// <summary>Edits the two site lists. Each box takes one site per line, or pasted web addresses.</summary>
internal sealed class SitesDialog : Form
{
    private readonly TextBox _downloads = Box(), _accounts = Box();

    public IReadOnlyList<string>? DownloadSites { get; private set; }
    public IReadOnlyList<string>? AccountSites { get; private set; }

    public SitesDialog(Settings settings)
    {
        Text = "Sidelink sites";
        Font = new Font("Segoe UI", 9.75f);
        AutoScaleDimensions = new SizeF(DeviceDpi, DeviceDpi);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = MaximizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(Px(640), Px(520));
        MinimumSize = new Size(Px(480), Px(360));

        _downloads.Text = Join(settings.DownloadSites ?? SiteLists.DefaultDownloads);
        _accounts.Text = Join(settings.AccountSites ?? SiteLists.DefaultAccounts);
        _downloads.AccessibleName = "Download sites";
        _accounts.AccessibleName = "Account sites";

        var reset = new Button { Text = "Restore defaults", AutoSize = true };
        var ok = new Button { Text = "Save", AutoSize = true, DialogResult = DialogResult.None };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        reset.Click += (_, _) =>
        {
            _downloads.Text = Join(SiteLists.DefaultDownloads);
            _accounts.Text = Join(SiteLists.DefaultAccounts);
        };
        ok.Click += (_, _) => Save();
        AcceptButton = null; // Enter adds a line in the boxes.
        CancelButton = cancel;

        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Margin = Padding.Empty };
        buttons.Controls.AddRange([cancel, ok, reset]);

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 4, Padding = new Padding(Px(12)) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(Heading("Download sites"), 0, 0);
        grid.Controls.Add(Heading("Account sites"), 1, 0);
        grid.Controls.Add(Help("Always use both connections, even when balancing by site. Best for servers that only send files."), 0, 1);
        grid.Controls.Add(Help("Stay on the main connection, and use the iPhone only when it is down. For sites you sign in to."), 1, 1);
        grid.Controls.Add(_downloads, 0, 2);
        grid.Controls.Add(_accounts, 1, 2);
        grid.Controls.Add(Help("One site per line. Each covers its subdomains, and the most specific entry wins. Both lists apply only while balancing."), 0, 3);
        grid.Controls.Add(buttons, 1, 3);
        Controls.Add(grid);
        // Windows selects all the text in the first box otherwise, which is easy to type over by mistake.
        Shown += (_, _) => { _downloads.Select(0, 0); _accounts.Select(0, 0); };
    }

    private int Px(int logical) => LogicalToDeviceUnits(logical);
    private static string Join(IEnumerable<string> sites) => string.Join(Environment.NewLine, sites);
    private static Label Heading(string text) => new() { Text = text, AutoSize = true, Font = new Font("Segoe UI", 9.75f, FontStyle.Bold) };
    private Label Help(string text) => new()
    {
        Text = text, AutoSize = true, ForeColor = SystemColors.GrayText, Dock = DockStyle.Fill, Margin = new Padding(3, 2, 3, 8),
        MaximumSize = new Size(Px(290), 0),
    };
    private static TextBox Box() => new()
    {
        Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, WordWrap = false, Dock = DockStyle.Fill,
        Font = new Font("Consolas", 9.75f),
    };

    private void Save()
    {
        var (downloads, badDownloads) = SiteLists.Parse(_downloads.Text);
        var (accounts, badAccounts) = SiteLists.Parse(_accounts.Text);
        if (badDownloads.Concat(badAccounts).ToList() is { Count: > 0 } bad)
        {
            MessageBox.Show(this, $"These are not site names:\n\n{string.Join("\n", bad.Take(10))}\n\nUse names such as example.com.",
                "Sidelink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        // Unchanged lists stay "built-in", so they follow improvements in later versions.
        DownloadSites = downloads.SequenceEqual(SiteLists.DefaultDownloads) ? null : downloads;
        AccountSites = accounts.SequenceEqual(SiteLists.DefaultAccounts) ? null : accounts;
        DialogResult = DialogResult.OK;
    }
}
