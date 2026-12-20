using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Sidelink.App;

/// <summary>
/// Notices when the window stops answering and writes down what it can, because a frozen copy is
/// usually restarted before anyone can look at it. Each freeze goes in freezes.log, and the first
/// one of a run also gets a memory dump, which shows what every thread was doing.
/// </summary>
internal static class FreezeWatchdog
{
    /// <summary>Windows shows a window as not responding after about this long.</summary>
    private const int FreezeMs = 5000;
    private const long MaxLogBytes = 1 << 20;

    private static readonly Lock LogLock = new();
    private static string? _folder;

    /// <summary>What the window was doing last, written to the log when it freezes.</summary>
    public static volatile string Step = "starting";

    public static void Start(Control window, string folder)
    {
        _folder = folder;
        new Thread(() => Watch(window)) { IsBackground = true, Name = "Freeze watchdog", Priority = ThreadPriority.AboveNormal }.Start();
    }

    private static void Watch(Control window)
    {
        long sent = 0, answered = 0, lastLoop = Environment.TickCount64;
        var reported = false;
        var dumped = false;
        while (true)
        {
            Thread.Sleep(1000);
            var now = Environment.TickCount64;
            // After sleep or hibernation every clock jumps, which would look like a freeze.
            if (now - lastLoop > 3000) sent = answered = 0;
            lastLoop = now;

            var waiting = sent != 0 && Volatile.Read(ref answered) < sent;
            if (waiting && !reported && now - sent >= FreezeMs)
            {
                reported = true;
                Log($"Window frozen for {(now - sent) / 1000} s. Last step: {Step}. {DescribeExplorer()}");
                if (!dumped)
                {
                    dumped = true;
                    WriteDump();
                }
            }
            if (waiting) continue;
            if (reported)
            {
                reported = false;
                Log($"Window answering again after {(Volatile.Read(ref answered) - sent) / 1000.0:F1} s.");
            }

            if (!window.IsHandleCreated || window.IsDisposed) continue;
            var ping = Environment.TickCount64;
            try
            {
                window.BeginInvoke(() => Volatile.Write(ref answered, Environment.TickCount64));
                sent = ping;
            }
            catch (InvalidOperationException) { return; } // The window closed.
        }
    }

    public static void Log(string message)
    {
        if (_folder is null) return;
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(_folder);
                var path = Path.Combine(_folder, "freezes.log");
                if (File.Exists(path) && new FileInfo(path).Length > MaxLogBytes) File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The tray belongs to Explorer, so a slow Explorer can hold up this program's window.</summary>
    private static string DescribeExplorer()
    {
        var tray = FindWindow("Shell_TrayWnd", null);
        if (tray == 0) return "Taskbar not found.";
        var watch = Stopwatch.StartNew();
        var answered = SendMessageTimeout(tray, 0 /* WM_NULL */, 0, 0, 0x2 /* SMTO_ABORTIFHUNG */, 3000, out _) != 0;
        return answered ? $"Taskbar answered in {watch.ElapsedMilliseconds} ms." : $"Taskbar did not answer within {watch.ElapsedMilliseconds} ms.";
    }

    private static void WriteDump()
    {
        if (_folder is null) return;
        try
        {
            // One is enough to find the cause, and each is as big as the program's memory.
            foreach (var old in Directory.EnumerateFiles(_folder, "freeze-*.dmp")) File.Delete(old);
            var path = Path.Combine(_folder, $"freeze-{DateTime.Now:yyyyMMdd-HHmmss}.dmp");
            using var process = Process.GetCurrentProcess();
            using var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            const uint type = 0x2 /* WithFullMemory */ | 0x4 /* WithHandleData */ | 0x800 /* WithFullMemoryInfo */ | 0x1000 /* WithThreadInfo */;
            var ok = MiniDumpWriteDump(process.Handle, (uint)process.Id, file.SafeFileHandle, type, 0, 0, 0);
            Log(ok ? $"Wrote {path}." : $"Could not write a memory dump (error {Marshal.GetLastPInvokeError()}).");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"Could not write a memory dump: {e.Message}");
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string className, string? windowName);

    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeoutMs, out nint result);

    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(nint process, uint processId, Microsoft.Win32.SafeHandles.SafeFileHandle file,
        uint type, nint exceptionParam, nint userStreamParam, nint callbackParam);
}
