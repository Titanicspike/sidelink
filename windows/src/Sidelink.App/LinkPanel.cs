using Sidelink.Core;

namespace Sidelink.App;

/// <summary>One connection's name, state and speed, with a button that tests its speed alone.</summary>
internal sealed class LinkPanel : TableLayoutPanel
{
    private readonly string _name;
    private readonly Color _color;
    private readonly Label _dot = new() { Text = "●", AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Label _title = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Label _speed = new() { AutoSize = true, Anchor = AnchorStyles.Right };
    private readonly Label _detail = new() { AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = SystemColors.GrayText };
    private readonly Label _connections = new() { AutoSize = true, Anchor = AnchorStyles.Right, ForeColor = SystemColors.GrayText };
    private readonly Button _test = new() { Text = "Test speed", AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(10, 3, 0, 3) };
    private readonly ToolTip _tip = new();
    private string? _result;
    private bool _testing, _canTest;

    /// <summary>Raised when the speed test button is clicked.</summary>
    public event Action? TestRequested;

    public LinkPanel(string name, Color color)
    {
        (_name, _color) = (name, color);
        AutoSize = true;
        Dock = DockStyle.Fill;
        Margin = new Padding(0, 0, 0, 10);
        ColumnCount = 4;
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _title.Font = new Font(Font, FontStyle.Bold);
        _title.Text = name;
        Controls.Add(_dot, 0, 0);
        Controls.Add(_title, 1, 0);
        Controls.Add(_speed, 2, 0);
        Controls.Add(_detail, 1, 1);
        Controls.Add(_connections, 2, 1);
        Controls.Add(_test, 3, 0);
        SetRowSpan(_test, 2);
        _test.AccessibleName = $"Test the speed of {name}";
        _tip.SetToolTip(_test, $"Downloads for about 10 seconds over {name} alone. On a phone plan this uses data.");
        _test.Click += (_, _) => TestRequested?.Invoke();
    }

    /// <summary>Shows that a test is running, or its result, which is either a speed or an error.</summary>
    public void ShowTest(bool testing, double? bps = null, string? error = null)
    {
        _testing = testing;
        if (!testing) _result = bps is { } b ? $"tested ↓ {Speed(b)}" : error is null ? null : "test failed";
        if (!testing) _tip.SetToolTip(_detail, error ?? "");
        _test.Text = testing ? "Testing…" : "Test speed";
        _test.Enabled = _canTest && !testing;
    }

    public void Show(LinkStatus link, bool running)
    {
        _dot.ForeColor = link.Ready ? _color : SystemColors.GrayText;
        _detail.Text = link.Detail + (running && link.LatencyMs is { } ms ? $", {ms} ms" : "") + (running && _result is { } r ? $", {r}" : "");
        if (!running) _result = null;
        _canTest = running && link.Ready;
        _test.Enabled = _canTest && !_testing;
        _speed.Text = running ? $"↓ {Speed(link.DownBps)}   ↑ {Speed(link.UpBps)}" : "";
        _connections.Text = running ? $"{link.Connections} connection{(link.Connections == 1 ? "" : "s")}" : "";
        AccessibleName = $"{_name}: {_detail.Text} {_speed.Text}";
    }

    private static string Speed(double bps) => bps switch
    {
        >= 99.5e6 => $"{bps / 1e6:F0} Mbps",
        >= 0.1e6 => $"{bps / 1e6:F1} Mbps",
        _ => $"{bps / 1e3:F0} kbps",
    };
}
