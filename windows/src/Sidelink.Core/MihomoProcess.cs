using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Sidelink.Core;

/// <summary>A running mihomo. Windows ends it with this process, even after a crash, and its tunnel and routes go too.</summary>
internal sealed partial class MihomoProcess : IDisposable
{
    // Keep in step with get-mihomo.ps1.
    private const string ExpectedSha256 = "5A0231811A80B27477EBDEE15684B41946D01AFBD2114534E9A4B256125CA147";

    private readonly Process _process;
    private readonly nint _job;
    private readonly Queue<string> _log = new();

    public Task Exited { get; }

    public MihomoProcess(string exe, string workDir, string configPath)
    {
        // It runs as administrator, so refuse a file that has been swapped. The handle stays open
        // until launch to stop it being replaced in between.
        using var file = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexString(SHA256.HashData(file)) != ExpectedSha256)
            throw new InvalidOperationException("mihomo.exe is not the expected version. Download Sidelink again.");

        _job = CreateKillOnCloseJob();
        _process = new Process
        {
            StartInfo = new ProcessStartInfo(exe, ["-d", workDir, "-f", configPath])
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workDir,
                RedirectStandardOutput = true, RedirectStandardError = true,
            },
        };
        _process.OutputDataReceived += (_, e) => Log(e.Data);
        _process.ErrorDataReceived += (_, e) => Log(e.Data);
        try
        {
            _process.Start();
            if (!AssignProcessToJobObject(_job, _process.Handle)) throw new Win32Exception();
        }
        catch
        {
            Dispose();
            throw;
        }
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        Exited = _process.WaitForExitAsync();
    }

    public string RecentLog { get { lock (_log) return string.Join(Environment.NewLine, _log); } }

    private void Log(string? line)
    {
        if (line is null) return;
        lock (_log)
        {
            _log.Enqueue(line);
            if (_log.Count > 200) _log.Dequeue();
        }
    }

    public void Dispose()
    {
        CloseHandle(_job); // Ends the process.
        try { _process.WaitForExit(3000); }
        catch (InvalidOperationException) { } // It never started.
        _process.Dispose();
    }

    private static nint CreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(0, 0);
        if (job == 0) throw new Win32Exception();
        var info = new JobLimits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!SetInformationJobObject(job, 9, in info, Marshal.SizeOf<JobLimits>())) throw new Win32Exception();
        return job;
    }

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial nint CreateJobObjectW(nint attributes, nint name);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int infoClass, in JobLimits info, int length);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
