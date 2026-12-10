using System.Diagnostics;
using System.IO;
using iTask.ShellIntegration;

namespace iTask.Utilities;

/// <summary>
/// A second, tiny iTask process that waits for the real one to end. iTask stops its guard on every
/// normal way out, so if the guard sees it end, it crashed or was killed, with the Windows taskbar
/// still hidden. The guard starts iTask again, or, if that keeps happening, puts the taskbar back.
/// </summary>
public static class CrashGuard
{
    public const string Arg = "--guard";
    private const int MaxRelaunches = 3;
    private static readonly TimeSpan RelaunchWindow = TimeSpan.FromMinutes(10);
    private static Process? _guard;

    private static string HistoryPath => Path.Combine(AppPaths.LocalDirectory, "crash-times.txt");

    /// <summary>Starts a guard for this process.</summary>
    public static void Start()
    {
        try
        {
            _guard = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{Arg} {Environment.ProcessId}") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Log.Error("Crash guard did not start", ex);
        }
    }

    /// <summary>Call when leaving on purpose. Waits for it to go, so an installer can replace the exe.</summary>
    public static void Stop()
    {
        var guard = _guard;
        _guard = null;
        if (guard is null)
            return;
        try
        {
            guard.Kill();
            guard.WaitForExit(2000);
            guard.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn($"Crash guard did not stop: {ex.Message}");
        }
    }

    /// <summary>The guard process itself.</summary>
    public static void Run(string pidText)
    {
        string ending;
        try
        {
            if (!int.TryParse(pidText, out int pid))
                return;
            using var process = Process.GetProcessById(pid);
            var handle = process.SafeHandle; // opened now, so the exit code is still readable afterwards
            process.WaitForExit();
            ending = GetExitCodeProcess(handle, out uint code) ? $"exit code 0x{code:X8}" : "exit code unknown";
        }
        catch (Exception ex)
        {
            ending = ex.Message;
        }

        // Someone may have started it again already.
        Thread.Sleep(300);
        if (Mutex.TryOpenExisting(App.InstanceMutexName, out var running))
        {
            running.Dispose();
            return;
        }

        int recent = CountCrash();
        if (recent <= MaxRelaunches)
        {
            IssueLog.Add("CRASH RECOVERY", $"iTask ended unexpectedly ({ending}); starting it again.");
            try
            {
                using var _ = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, App.RecoveredArg) { UseShellExecute = false });
                return;
            }
            catch (Exception ex)
            {
                IssueLog.Add("CRASH RECOVERY", $"Could not start iTask again: {ex.Message}");
            }
        }
        else
        {
            IssueLog.Add("CRASH RECOVERY", $"iTask ended unexpectedly {recent} times in 10 minutes ({ending}); not starting it again. The Windows taskbar is back.");
        }
        TaskbarController.RecoverFromPreviousSession();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out uint code);

    /// <summary>Records this crash and returns how many there were lately, this one included.</summary>
    private static int CountCrash()
    {
        try
        {
            var now = DateTime.UtcNow;
            var times = (File.Exists(HistoryPath) ? File.ReadAllLines(HistoryPath) : Array.Empty<string>())
                .Select(l => long.TryParse(l, out long t) ? new DateTime(t, DateTimeKind.Utc) : default)
                .Where(t => t <= now && now - t < RelaunchWindow)
                .Append(now)
                .ToList();
            File.WriteAllLines(HistoryPath, times.Select(t => t.Ticks.ToString()));
            return times.Count;
        }
        catch
        {
            return MaxRelaunches + 1; // can't count, so don't risk a relaunch loop
        }
    }
}
