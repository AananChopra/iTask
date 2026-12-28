using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using iTask.ShellIntegration;
using iTask.Utilities;

namespace iTask;

/// <summary>
/// Command line:
///   iTask.exe                     run
///   iTask.exe --quit              ask the running instance to exit cleanly
///   iTask.exe --restore-taskbar   stop iTask (if running) and force the native taskbar back
///   iTask.exe --guard <pid>       (internal) see CrashGuard
///   iTask.exe --recovered         (internal) started by the guard after a crash
///   iTask.exe --restarted         (internal) started by a self-restart; waits for the old instance
/// </summary>
public partial class App : Application
{
    internal const string InstanceMutexName = @"Local\iTask.SingleInstance";
    private const string QuitEventName = @"Local\iTask.Quit";
    private const string RestartedArg = "--restarted";
    internal const string RecoveredArg = "--recovered";

    private readonly DateTime _startedAt = DateTime.UtcNow;
    private readonly Queue<DateTime> _recentErrors = new();
    private Mutex? _instanceMutex;
    private EventWaitHandle? _quitEvent;
    private RegisteredWaitHandle? _quitWait;
    private AppHost? _host;
    private HealthMonitor? _health;
    private bool _isRestart;
    private bool _restarting;
    private bool _restartDeclined;
    private DateTime _restartAt;

    static App()
    {
        // WPF paces animation at 60 fps unless told otherwise, which looks choppy on a high refresh
        // rate display (165 Hz laptops are common). Ask for up to 240; WPF still won't render
        // faster than the display.
        System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.OverrideMetadata(
            typeof(System.Windows.Media.Animation.Timeline), new FrameworkPropertyMetadata { DefaultValue = 240 });

        // Draw everything in software. WPF's graphics-chip path broke after waking from sleep: the
        // dock leaked hundreds of its own bitmaps (gone since only the dock went software, in 0.1.7),
        // the top bar sometimes came back solid black, and memory climbed by hundreds of MB an hour
        // while a game had the chip. Our windows are small and mostly still; the frosted glass is
        // drawn by Windows either way. ITASK_HWRENDER=1 switches the chip back on, to compare.
        if (Environment.GetEnvironmentVariable("ITASK_HWRENDER") != "1")
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args.Select(a => a.ToLowerInvariant()).ToHashSet();

        if (args.Contains("--quit") || args.Contains("--restore-taskbar"))
        {
            bool wasRunning = SignalRunningInstanceToQuit();
            if (args.Contains("--restore-taskbar"))
                TaskbarController.RecoverFromPreviousSession();
            Log.Info($"Command line {string.Join(' ', e.Args)} handled (instance was running: {wasRunning}).");
            Shutdown();
            return;
        }

        _isRestart = args.Contains(RestartedArg);
        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out bool createdNew);
        // After a self-restart the old instance may still be on its way out; wait for it.
        if (!createdNew && _isRestart)
            createdNew = WaitForMutex(_instanceMutex);
        if (!createdNew)
        {
            Log.Info("Another instance is already running; exiting.");
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown();
            return;
        }

        RegisterCrashHandlers();
        ListenForQuitSignal();
        IssueLog.Context = HealthMonitor.Snapshot;
        if (_isRestart)
            IssueLog.LastWake = TimeArg(args, "--wake=");
        MarkRunning();

        WaitForExplorer();
        _host = new AppHost();
        try
        {
            _host.Start();
        }
        catch (Exception ex)
        {
            Log.Error("Startup failed", ex);
            IssueLog.Add("STARTUP FAILED", $"{ex.GetType().Name}: {ex.Message}");
            _host.Dispose();
            _host = null;
            Shutdown(1);
            return;
        }

        CrashGuard.Start();
        NoteStart(args);
        Task.Run(Configuration.StartupRegistration.Migrate);
        _health = new HealthMonitor();
        _health.Unhealthy += (_, reason) => Restart(reason);
        _host.Unhealthy += (_, reason) => Restart(reason);
        if (args.Contains("--update-start"))
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, AutoUpdater.ConfirmStartup);
    }

    /// <summary>
    /// Started by the sign-in task, we can be up before Explorer has its taskbar, which the tray
    /// host and the taskbar's saved state both need. Nothing of ours is on screen yet, so just wait.
    /// </summary>
    private static void WaitForExplorer()
    {
        var waited = Stopwatch.StartNew();
        bool Ready() => WindowsIntegration.NativeMethods.GetShellWindow() != IntPtr.Zero &&
                        WindowsIntegration.WindowUtils.FindExplorerTaskbar() != IntPtr.Zero;
        if (Ready())
            return;
        while (!Ready() && waited.Elapsed < TimeSpan.FromSeconds(30))
            Thread.Sleep(50);
        Thread.Sleep(300); // the taskbar exists; let it finish setting itself up
        Log.Info($"Waited {waited.ElapsedMilliseconds} ms for Explorer's taskbar.");
    }

    private static string DesktopAge()
    {
        try
        {
            WindowsIntegration.NativeMethods.GetWindowThreadProcessId(WindowsIntegration.NativeMethods.GetShellWindow(), out uint pid);
            using var explorer = Process.GetProcessById((int)pid);
            return $"{(DateTime.Now - explorer.StartTime).TotalSeconds:0.0}s";
        }
        catch
        {
            return "?s";
        }
    }

    /// <summary>One issue log line per start, so the diary shows every restart and what it was.</summary>
    private void NoteStart(HashSet<string> args)
    {
        string why = args.Contains(RecoveredArg) ? "after a crash"
            : args.Contains(Configuration.StartupRegistration.SignInArg) ? $"at sign-in, {DesktopAge()} after the desktop started"
            : !_isRestart ? "normal start"
            : TimeArg(args, "--since=") is { } since ? $"after restarting itself; the bars were gone for {(DateTime.Now - since).TotalSeconds:0.0}s"
            : "after restarting itself";
        IssueLog.Add("START", $"iTask {GetType().Assembly.GetName().Version?.ToString(3)}, {why}. " +
            $"Windows {Environment.OSVersion.Version}, PC on for {IssueLog.DescribeSpan(TimeSpan.FromMilliseconds(Environment.TickCount64))}. " +
            $"Displays: {AppHost.DescribeMonitors()}");
    }

    private static DateTime? TimeArg(HashSet<string> args, string name) =>
        args.FirstOrDefault(a => a.StartsWith(name, StringComparison.Ordinal)) is { } arg && long.TryParse(arg[name.Length..], out long ticks)
            ? new DateTime(ticks, DateTimeKind.Local) : null;

    protected override void OnExit(ExitEventArgs e)
    {
        _health?.Dispose();
        _quitWait?.Unregister(null);
        _host?.Dispose();
        _host = null;
        _quitEvent?.Dispose();
        if (_instanceMutex is not null)
        {
            CrashGuard.Stop(); // leaving on purpose
            ClearRunningMark(); // only the instance that owns the mutex made the mark
            _instanceMutex.ReleaseMutex();
            _instanceMutex.Dispose();
        }
        if (_restarting)
        {
            try { Process.Start(Environment.ProcessPath!, $"{RestartedArg} --since={_restartAt.Ticks}" +
                (IssueLog.LastWake is { } wake ? $" --wake={wake.Ticks}" : "")); }
            catch (Exception ex) { Log.Error("Relaunch after restart failed", ex); }
        }
        base.OnExit(e);
    }

    /// <summary>
    /// Shuts down cleanly (the taskbar comes back for a moment) and starts a fresh instance. Used
    /// when WPF can no longer render, which it never recovers from on its own.
    /// </summary>
    private void Restart(string reason)
    {
        if (_restarting)
            return;
        // A fresh instance that breaks again straight away would only flicker in a loop; stay put
        // (for half a minute: after waking from sleep the displays can take a while to settle).
        if (_isRestart && DateTime.UtcNow - _startedAt < TimeSpan.FromSeconds(30))
        {
            if (!_restartDeclined)
            {
                Log.Error($"Restart wanted ({reason}) but iTask only just restarted; not restarting again yet.");
                IssueLog.Add("RESTART HELD BACK", $"{reason}. iTask had only just restarted.");
            }
            _restartDeclined = true;
            return;
        }
        _restarting = true;
        _restartAt = DateTime.Now;
        Log.Error($"Restarting iTask: {reason}.");
        IssueLog.Add("RESTART", $"{reason}. In front: {WindowsIntegration.WindowUtils.DescribeForeground()}\n    our windows: {HealthMonitor.DescribeOwnWindows()}\n    displays: {AppHost.DescribeMonitors()}", withLog: true);
        Dispatcher.BeginInvoke(Quit);
    }

    /// <summary>Ends iTask on purpose.</summary>
    public static void Quit()
    {
        UI.OverlayWindow.AppClosing = true;
        Current.Shutdown();
    }

    private static string RunningMarkPath => System.IO.Path.Combine(AppPaths.LocalDirectory, "running.mark");

    /// <summary>
    /// A file that exists while iTask runs and is removed on the way out. Finding it at startup means
    /// the last run never got to say goodbye: a crash, a forced kill or a power cut.
    /// </summary>
    private static void MarkRunning()
    {
        try
        {
            if (System.IO.File.Exists(RunningMarkPath))
                IssueLog.Add("UNCLEAN EXIT", $"The previous run (started {System.IO.File.ReadAllText(RunningMarkPath)}) ended without shutting down: crash, forced close or power loss.");
            System.IO.Directory.CreateDirectory(AppPaths.LocalDirectory);
            System.IO.File.WriteAllText(RunningMarkPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not write the running mark: {ex.Message}");
        }
    }

    private static void ClearRunningMark()
    {
        try { System.IO.File.Delete(RunningMarkPath); }
        catch (Exception ex) { Log.Warn($"Could not remove the running mark: {ex.Message}"); }
    }

    private static bool WaitForMutex(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(TimeSpan.FromSeconds(15));
        }
        catch (AbandonedMutexException)
        {
            return true; // previous owner died; the mutex is ours now
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Logging off / shutting down: put the taskbar setting back before we are torn down.
        UI.OverlayWindow.AppClosing = true;
        _host?.Dispose();
        _host = null;
        CrashGuard.Stop();
        ClearRunningMark(); // Windows may not let us reach OnExit
        base.OnSessionEnding(e);
    }

    private void ListenForQuitSignal()
    {
        _quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
        _quitWait = ThreadPool.RegisterWaitForSingleObject(_quitEvent,
            (_, _) => Dispatcher.BeginInvoke(Quit), null, Timeout.Infinite, executeOnlyOnce: true);
    }

    private static bool SignalRunningInstanceToQuit()
    {
        if (!EventWaitHandle.TryOpenExisting(QuitEventName, out var quit))
            return false;
        using (quit)
            quit.Set();

        // Wait (bounded) for the instance to release its mutex so the restore below doesn't race it.
        try
        {
            using var mutex = new Mutex(false, InstanceMutexName);
            if (mutex.WaitOne(TimeSpan.FromSeconds(5)))
                mutex.ReleaseMutex();
        }
        catch (AbandonedMutexException)
        {
            // Previous owner died; nothing to wait for.
        }
        return true;
    }

    private void RegisterCrashHandlers()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            // Keep the shell alive for recoverable UI errors instead of leaving the user with no taskbar.
            Log.Error("Unhandled UI exception", e.Exception);
            if (e.Exception is not OutOfMemoryException) // those end in a restart, which is recorded
                IssueLog.AddThrottled("ERROR", $"{Describe(e.Exception)}", TimeSpan.FromMinutes(10));
            e.Handled = true;

            // WPF reports a dead render target (usually GDI exhaustion) as OutOfMemoryException, and
            // after that nothing draws or animates again. A flood of errors means the same thing.
            if (e.Exception is OutOfMemoryException)
                Restart("rendering failed (OutOfMemoryException)");
            else if (RecordErrorBurst())
                Restart("too many UI errors in a row");
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Error("Fatal unhandled exception", e.ExceptionObject as Exception);
            IssueLog.Add("CRASH", e.ExceptionObject is Exception ex ? Describe(ex) : "unknown error", withLog: true);
            _host?.EmergencyRestore();
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) => _host?.EmergencyRestore();

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("Unobserved task exception", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>An exception with the first few places it came through.</summary>
    private static string Describe(Exception ex) =>
        $"{ex.GetType().Name}: {ex.Message}" +
        string.Concat((ex.StackTrace ?? "").Split('\n').Take(5).Select(l => $"{Environment.NewLine}      {l.Trim()}"));

    /// <summary>Notes one UI error; true once 20 have landed within 10 seconds.</summary>
    private bool RecordErrorBurst()
    {
        var now = DateTime.UtcNow;
        _recentErrors.Enqueue(now);
        while (_recentErrors.Count > 0 && now - _recentErrors.Peek() > TimeSpan.FromSeconds(10))
            _recentErrors.Dequeue();
        return _recentErrors.Count >= 20;
    }
}
