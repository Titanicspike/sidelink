using Sidelink.Core;

namespace Sidelink.App;

/// <summary>One connection's name, state and speed.</summary>
internal sealed class LinkPanel : TableLayoutPanel
{
    private readonly string _name;
    private readonly Color _color;
    private readonly Label _dot = new() { Text = "●", AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Label _title = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Label _speed = new() { AutoSize = true, Anchor = AnchorStyles.Right };
    private readonly Label _detail = new() { AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = SystemColors.GrayText };
    private readonly Label _connections = new() { AutoSize = true, Anchor = AnchorStyles.Right, ForeColor = SystemColors.GrayText };

    public LinkPanel(string name, Color color)
    {
        (_name, _color) = (name, color);
        AutoSize = true;
        Dock = DockStyle.Fill;
        Margin = new Padding(0, 0, 0, 10);
        ColumnCount = 3;
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _title.Font = new Font(Font, FontStyle.Bold);
        _title.Text = name;
        Controls.Add(_dot, 0, 0);
        Controls.Add(_title, 1, 0);
        Controls.Add(_speed, 2, 0);
        Controls.Add(_detail, 1, 1);
        Controls.Add(_connections, 2, 1);
    }

    public void Show(LinkStatus link, bool running)
    {
        _dot.ForeColor = link.Ready ? _color : SystemColors.GrayText;
        _detail.Text = link.Detail + (running && link.LatencyMs is { } ms ? $", {ms} ms" : "");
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
