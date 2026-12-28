using System.Windows;
using System.Windows.Threading;
using iTask.Configuration;
using iTask.ShellIntegration;
using iTask.SystemInfo;
using iTask.TopBar.Flyouts;
using iTask.UI;
using iTask.Utilities;
using iTask.WindowsIntegration;

namespace iTask;

/// <summary>Application lifecycle: owns services, the taskbar controller and one shell per monitor.</summary>
public sealed class AppHost : IDisposable
{
    private readonly TaskbarController _taskbar = new();
    private readonly List<MonitorShell> _shells = new();
    private readonly DispatcherTimer _displayDebounce;
    private readonly List<IDisposable> _disposables = new();
    private AppSettings _settings = new();
    private ShellServices? _services;
    private AutoUpdater? _autoUpdater;
    private bool? _displayOn;
    private DateTime? _displayOffAt;
    private string _lastMonitors = "";
    private readonly DispatcherTimer _blackCheck = new() { Interval = TimeSpan.FromSeconds(5) };
    private int _blackStrikes;

    /// <summary>iTask should restart; the argument says why.</summary>
    public event EventHandler<string>? Unhealthy;
    private ShellMessageWindow? _messages;
    private IntPtr _explorerTaskbar;
    private bool _disposed;

    public AppHost()
    {
        _displayDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _displayDebounce.Tick += (_, _) =>
        {
            _displayDebounce.Stop();
            _services?.Brightness.RefreshAll();
            SyncMonitors();
        };
    }

    public void Start()
    {
        _settings = SettingsStore.Load();

        _messages = new ShellMessageWindow();
        _messages.TaskbarCreated += OnTaskbarCreated;
        _messages.DisplayChanged += (_, _) => _displayDebounce.Start();
        _messages.WorkAreaChanged += (_, _) => _shells.ForEach(s => s.RequestLayout());
        _messages.DisplayPowerChanged += (_, on) =>
        {
            Log.Info($"Display turned {(on ? "on" : "off")}.");
            bool? was = _displayOn;
            _displayOn = on;
            // Windows reports the current state as soon as we ask: that first "on" is no wake, and
            // neither is a dimmed display brightening.
            if (!on && was != false)
                _displayOffAt = DateTime.Now;
            else if (on && was is null)
                CheckLayoutSoon("starting");
            else if (on && was == false)
                OnWake("display on");
        };
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _explorerTaskbar = WindowUtils.FindExplorerTaskbar();
        if (_settings.Shell.HideNativeTaskbar)
            _taskbar.CaptureOriginalState();

        Track(new ShowDesktopRepair());
        var theme = Track(new ThemeService(_settings.Appearance));
        var foreground = Track(new ForegroundWatcher());
        var settings = Track(new SettingsService(_settings, theme));
        settings.Changed += (_, _) => ApplySettings();
        _services = new ShellServices(
            theme,
            Track(new ClockService()),
            Track(new BatteryService()),
            Track(new AudioService()),
            Track(new BrightnessService()),
            Track(new NetworkService()),
            Track(new WifiService()),
            new BluetoothService(),
            foreground,
            Track(new RunningAppsService()),
            Track(new FlyoutHost(theme, foreground)),
            settings);

        EnsureTrayHost();
        SyncMonitors();
        try { UpdateChecker.Start(() => _settings.Shell.CheckForUpdates); }
        catch (Exception ex) { Log.Error("Update checker did not start", ex); } // never worth failing startup over
        _autoUpdater = new AutoUpdater(_settings.Shell);
        _blackCheck.Tick += (_, _) => CheckForBlackBars();
        _blackCheck.Start();

        // Hide the Windows taskbar only once our bars have drawn their first frame (they appear
        // over it, as topmost windows), so there's never a moment of bare desktop in between.
        if (_settings.Shell.HideNativeTaskbar)
            Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
            {
                if (!_disposed)
                    _taskbar.Hide();
            });
        Log.Info("iTask started.");
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    public static string DescribeMonitors() => string.Join("; ", MonitorService.GetMonitors()
        .Select(m => $"{m.DeviceName} {m.Bounds} @{m.Scale:0.##}x{(m.IsPrimary ? " primary" : "")}"));

    /// <summary>Creates/updates/removes monitor shells to match connected displays.</summary>
    private void SyncMonitors()
    {
        var monitors = MonitorService.GetMonitors();
        string description = DescribeMonitors();
        Log.Info($"Monitors: {description}");
        if (_lastMonitors.Length > 0 && description != _lastMonitors)
            IssueLog.Add("DISPLAYS CHANGED", $"now {description}; before {_lastMonitors}");
        _lastMonitors = description;

        // Every display gets its own top bar and dock.
        var targets = monitors.ToList();

        foreach (var shell in _shells.ToList())
        {
            var match = targets.FirstOrDefault(m => m.DeviceName == shell.Monitor.DeviceName);
            if (match is null)
            {
                shell.Dispose();
                _shells.Remove(shell);
            }
            else
            {
                shell.UpdateMonitor(match);
                targets.Remove(match);
            }
        }

        foreach (var monitor in targets)
        {
            var shell = new MonitorShell(monitor, _settings, _services!);
            shell.ReservationStuck += OnReservationStuck;
            _shells.Add(shell);
            shell.Start();
        }
    }

    /// <summary>
    /// Waking from sleep can rebuild displays and the work area without telling app bars. Check
    /// our reservations again once things have settled (twice: displays can take a while to return).
    /// </summary>
    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume)
            return;
        // Raised on a system events thread; the timers must live on the UI thread.
        Application.Current?.Dispatcher.BeginInvoke(() => OnWake("resume"));
    }

    private DateTime _lastWake = DateTime.MinValue;

    /// <summary>
    /// The machine woke (classic resume, or the display coming back on, which is all a Modern Standby
    /// wake announces). Windows rebuilds the displays and sometimes moves our windows and reservations
    /// while it does; check again once things have settled (twice: displays can take a while).
    /// </summary>
    private void OnWake(string source)
    {
        if (_disposed)
            return;
        // Both notifications can arrive for one wake.
        if (DateTime.UtcNow - _lastWake < TimeSpan.FromSeconds(5))
            return;
        _lastWake = DateTime.UtcNow;
        IssueLog.LastWake = DateTime.Now;
        Log.Info($"Woke up ({source}); will re-check the layout.");
        NoteWake();
        CheckLayoutSoon("waking");
    }

    /// <summary>A minute after a wake, one issue log line on how iTask came through it.</summary>
    private void NoteWake()
    {
        string slept = _displayOffAt is { } off ? $"screen was off for {IssueLog.DescribeSpan(DateTime.Now - off)}" : "woke up";
        _displayOffAt = null;
        HealthMonitor.ResetPeak();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_disposed)
                IssueLog.Add("WAKE", $"{slept}; still running a minute later (most GDI objects: {HealthMonitor.PeakGdi}).");
        };
        timer.Start();
    }

    private void CheckLayoutSoon(string after)
    {
        foreach (var delay in new[] { 2, 8 })
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(delay) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (_disposed)
                    return;
                Log.Info($"Re-checking the layout {delay}s after {after}.");
                // Don't wait to find a bar broken: after waking, have everything drawn afresh.
                foreach (var shell in _shells)
                    shell.Repaint();
                CheckForBlackBars();
                _displayDebounce.Stop();
                _displayDebounce.Start();
            };
            timer.Start();
        }
    }

    /// <summary>
    /// After some wakes a bar came back black, or empty and ignoring clicks, while iTask saw nothing
    /// wrong (opening any app fixed it). Look at the screen every few seconds: draw the bars again,
    /// then rebuild their surfaces, and restart only if that didn't help either.
    /// </summary>
    private void CheckForBlackBars()
    {
        if (_disposed || _displayOn == false || !BlackCheck.DesktopIsOurs())
            return;
        string? black = null;
        foreach (var shell in _shells)
            black ??= shell.FindBrokenBar();
        if (black is null)
        {
            if (_blackStrikes > 0)
                IssueLog.Add("BAR FIXED", $"Back to normal after {(_blackStrikes == 1 ? "drawing it again" : "rebuilding its surface")}.");
            _blackStrikes = 0;
            return;
        }
        _blackStrikes++;
        Log.Warn($"Broken bar on screen: {black} (strike {_blackStrikes}).");
        if (_blackStrikes == 1)
        {
            IssueLog.Add("BROKEN BAR", $"The {black}; drawing the bars again. " +
                $"In front: {WindowUtils.DescribeForeground()}\n    our windows: {HealthMonitor.DescribeOwnWindows()}", withLog: true);
            foreach (var shell in _shells)
                shell.Repaint();
        }
        else if (_blackStrikes == 2)
        {
            foreach (var shell in _shells)
                shell.Repaint(nudge: true);
        }
        else if (_blackStrikes == 3)
        {
            Unhealthy?.Invoke(this, $"the {black}, even after drawing it again and rebuilding it");
        }
    }

    private DateTime _lastTaskbarReset = DateTime.MinValue;
    private DateTime _resetPausedUntil = DateTime.MinValue;
    private readonly Queue<DateTime> _recentResets = new();

    /// <summary>
    /// Explorer ignores our reserved strips even after re-registering (seen after sleep). Restarting
    /// iTask fixed it, and the part that matters is re-applying the taskbar's auto-hide state, which
    /// makes Explorer rebuild its app bar bookkeeping; do just that, then lay out again.
    /// </summary>
    private void OnReservationStuck(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        if (_disposed || now < _resetPausedUntil || now - _lastTaskbarReset < TimeSpan.FromSeconds(30))
            return;

        // If several resets in a row haven't helped, more won't either; each one disturbs Explorer's
        // taskbar (one bad day logged this every 10 seconds for hours). Leave it alone for a while.
        while (_recentResets.Count > 0 && now - _recentResets.Peek() > TimeSpan.FromMinutes(5))
            _recentResets.Dequeue();
        if (_recentResets.Count >= 3)
        {
            _resetPausedUntil = now + TimeSpan.FromMinutes(30);
            _recentResets.Clear();
            Log.Warn("Explorer keeps ignoring our reserved space; not resetting again for 30 minutes.");
            IssueLog.Add("TOP BAR SPACE", "Windows keeps ignoring the space kept for the top bar and 3 resets didn't help. Not trying again for 30 minutes (maximized windows may sit under the bar).");
            return;
        }
        _recentResets.Enqueue(now);
        _lastTaskbarReset = now;
        Log.Info("Resetting the taskbar's state so Explorer honours our reserved space again.");
        IssueLog.AddThrottled("TOP BAR SPACE", "Windows ignored the space kept for the top bar; reset the taskbar state to get it back.", TimeSpan.FromMinutes(10));
        _taskbar.ResetState();
        foreach (var shell in _shells)
            shell.ForceReregister();
    }

    /// <summary>Settings changed: update every display's bars in place.</summary>
    private void ApplySettings()
    {
        if (_disposed)
            return;
        _autoUpdater?.RefreshSettings();
        _services!.Flyouts.Close();
        EnsureTrayHost();
        foreach (var shell in _shells)
        {
            try { shell.ApplySettings(); }
            catch (Exception ex) { Log.Error("Applying settings failed", ex); }
        }
        Log.Info("Settings applied.");
    }

    private void EnsureTrayHost()
    {
        if (!_settings.TopBar.ShowTrayIcons || _services!.Tray is not null)
            return;

        // Once hosted, keep the tray alive for this session. Showing or hiding the menu
        // then doesn't make other apps re-register their icons on every toggle.
        try { _services.Tray = new TrayHost(); }
        catch (Exception ex) { Log.Error("Tray host failed to start", ex); }
    }

    private void OnTaskbarCreated(object? sender, EventArgs e)
    {
        // Our own tray host broadcasts TaskbarCreated too; only a new Explorer taskbar means a restart.
        var current = WindowUtils.FindExplorerTaskbar();
        if (current == _explorerTaskbar)
            return;
        _explorerTaskbar = current;
        Log.Info("Explorer restarted; re-applying.");
        _taskbar.Reapply();
        _shells.ForEach(s => s.OnExplorerRestarted());
    }

    /// <summary>Best-effort restore used from crash handlers; safe to call from any thread, repeatedly.</summary>
    public void EmergencyRestore()
    {
        try { _taskbar.Restore(); }
        catch (Exception ex) { Log.Error("Emergency taskbar restore failed", ex); }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _displayDebounce.Stop();
        _blackCheck.Stop();
        _autoUpdater?.Dispose();
        UpdateChecker.Stop();
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        foreach (var shell in _shells)
        {
            try { shell.Dispose(); }
            catch (Exception ex) { Log.Error("Shell dispose failed", ex); }
        }
        _shells.Clear();

        // Hand tray icons back to Explorer before its taskbar reappears.
        try { _services?.Tray?.Dispose(); }
        catch (Exception ex) { Log.Error("Tray host dispose failed", ex); }
        _taskbar.Restore();

        foreach (var d in Enumerable.Reverse(_disposables))
        {
            try { d.Dispose(); }
            catch (Exception ex) { Log.Error($"{d.GetType().Name} dispose failed", ex); }
        }
        _messages?.Dispose();
        Log.Info("iTask stopped.");
    }
}
