using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace Sidelink.App;

/// <summary>
/// Starts Sidelink when you sign in, as a Task Scheduler task with the highest privileges. A Run key would
/// show the administrator prompt at every sign-in; a task does not, because creating it needed the prompt once.
/// </summary>
internal static class StartupTask
{
    private const string Name = "Sidelink";
    public const string Argument = "--startup";

    public static bool IsEnabled() => Run("/Query", "/TN", Name) == 0;

    /// <summary>Creates or updates the task, so it follows the program if it has moved.</summary>
    public static void Enable()
    {
        var user = WindowsIdentity.GetCurrent().Name;
        var exe = Environment.ProcessPath!;
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Starts Sidelink and turns it on when you sign in.</Description></RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <Delay>PT5S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <AllowHardTerminate>true</AllowHardTerminate>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(exe)}</Command>
                  <Arguments>{Argument}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
        var file = Path.Combine(Path.GetTempPath(), $"sidelink-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(file, xml, Encoding.Unicode);
            if (Run("/Create", "/TN", Name, "/XML", file, "/F") != 0)
                throw new InvalidOperationException("Task Scheduler refused to add the startup task.");
        }
        finally { File.Delete(file); }
    }

    public static void Disable()
    {
        if (IsEnabled() && Run("/Delete", "/TN", Name, "/F") != 0)
            throw new InvalidOperationException("Task Scheduler refused to remove the startup task.");
    }

    private static int Run(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(info)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }
}
