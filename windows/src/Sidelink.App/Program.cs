using System.ComponentModel;
using System.Diagnostics;
using Sidelink.Core;

namespace Sidelink.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.System);

        // For development: runs everything except the tunnel, so it needs no administrator rights
        // and only programs told to use the proxy on this port are balanced.
        int? proxyPort = args is ["--no-tunnel", var text] && int.TryParse(text, out var port) ? port : null;

        // Adding a network adapter and routes needs administrator rights. Asking once here means
        // turning Sidelink on and off later does not ask again.
        if (proxyPort is null && !Environment.IsPrivilegedProcess)
        {
            try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" })?.Dispose(); }
            catch (Win32Exception)
            {
                MessageBox.Show("Sidelink needs administrator rights to route traffic over two connections.",
                    "Sidelink", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            return;
        }

        // A second start just brings up the window of the first.
        // The development mode counts separately, as it never touches routing.
        var name = proxyPort is null ? @"Local\Sidelink.Show" : @"Local\Sidelink.Show.NoTunnel";
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, name, out var first);
        if (!first)
        {
            show.Set();
            return;
        }

        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sidelink");
        var settingsPath = Path.Combine(folder, "settings.json");
        var settings = Settings.Load(settingsPath);
        var engine = new Engine(new EngineOptions
        {
            MihomoPath = Path.Combine(AppContext.BaseDirectory, "mihomo.exe"),
            WorkDir = Path.Combine(folder, "engine"),
            Customize = c => proxyPort is null ? c : c with { UseTun = false, MixedPort = proxyPort },
        }, settings);

        using var window = new MainWindow(engine, settings, settingsPath);
        var wait = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => window.ShowFromAnyThread(), null, -1, false);
        Application.Run(window);
        wait.Unregister(null);
    }
}
