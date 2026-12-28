using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using iTask.Configuration;
using iTask.ShellIntegration;
using iTask.TopBar.Flyouts;
using iTask.UI;
using iTask.WindowsIntegration;

namespace iTask.Dock;

/// <summary>
/// macOS-style dock, ported from the "mac-os-dock" React design:
///  • icons magnify with a cosine falloff around the cursor, and the dock widens to fit;
///  • scales/positions ease toward their targets every frame (lerp 0.2 hovering, 0.12 leaving);
///  • click bounce and running indicators.
/// The window is taller and wider than the body so magnified icons have room; that extra area is
/// fully transparent and click-through. Per frame only transforms, Canvas offsets and two widths
/// change — no image re-scaling, no effect updates.
/// </summary>
public partial class DockWindow : OverlayWindow
{
    private const double SideMargin = 20; // room for the body's shadow
    private const double HoverTimeConstant = 0.045; // s — how quickly icons follow the cursor
    private const double LeaveTimeConstant = 0.080; // s — how quickly they settle back

    private readonly DockSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly RunningAppsService _runningApps;
    private readonly List<DockItemView> _items = new();

    private double[] _scales = Array.Empty<double>();
    private double[] _positions = Array.Empty<double>();
    private double? _mouseX;
    private bool _animating;
    private readonly Stopwatch _frameClock = new();
    private RECT _bounds;
    private DockItemView? _pressed;

    private readonly FlyoutHost _flyouts;

    public DockWindow(SettingsService settings, RunningAppsService runningApps, FlyoutHost flyouts, bool glass)
    {
        _settingsService = settings;
        _settings = settings.Current.Dock;
        _runningApps = runningApps;
        _flyouts = flyouts;
        _iconSize = _settings.IconSize;
        InitializeComponent();

        if (glass)
        {
            UseGlass();
            // The glass draws the body (tint, sheen, border) so it can never lag behind the blur.
            // The WPF body stays as an invisible hit target: alpha 1/255 keeps the gaps between
            // icons part of the dock (fully transparent pixels would pass the mouse through,
            // and hovering a gap would count as leaving the dock).
            Panel.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            Panel.BorderThickness = new Thickness(0);
            Sheen.Visibility = Visibility.Collapsed;
        }

        Root.RenderTransform = _slideTransform;

        // Sub-pixel icon motion: rounding positions to whole pixels makes moving icons judder.
        Icons.UseLayoutRounding = false;
        Icons.SnapsToDevicePixels = false;
        Panel.Margin = new Thickness(0, 0, 0, _settings.BottomMargin);
        ApplyMetrics();

        AddItem(DockItemView.ForStart(IconDip, MaxScale));
        runningApps.Apps.CollectionChanged += OnAppsChanged;
        SyncItems();

        MouseMove += OnMouseMove;
        MouseLeave += (_, _) => SetMouseX(null);
        IsVisibleChanged += (_, _) => { if (!IsVisible) SetMouseX(null); };
    }

    /// <summary>The set of items changed, so the dock needs a new size.</summary>
    public event EventHandler? ContentChanged;

    // ── Metrics (the design's proportions, derived from the icon size) ───────────────────────

    /// <summary>Icon size in use: the setting, shrunk (like macOS) when that many icons wouldn't fit.</summary>
    private double IconDip => _iconSize;
    private double _iconSize;
    private double _availableWidth = double.PositiveInfinity; // DIPs across this dock's display
    private const double MinIconSize = 24;
    private const double MaxWidthShare = 0.92; // of the display, at rest (magnifying can go wider)

    /// <summary>Tells the dock how wide its display is (DIPs), so it can shrink icons to fit.</summary>
    public void SetAvailableWidth(double dips)
    {
        if (Math.Abs(dips - _availableWidth) < 0.5)
            return;
        _availableWidth = dips;
        FitIcons();
    }

    private static double RestingWidth(double size, int count) =>
        count * size + (count - 1) * Math.Max(4, size * 0.08) + 2 * Math.Max(8, size * 0.12) + 2 * SideMargin;

    /// <summary>Largest icon size up to the setting whose resting dock fits; rebuilds icons if it changed.</summary>
    private bool FitIcons()
    {
        double size = FittedIconSize();
        if (Math.Abs(size - _iconSize) < 0.5)
            return false;
        _iconSize = size;
        RebuildItems();
        return true;
    }

    private double FittedIconSize()
    {
        double size = _settings.IconSize;
        int count = Math.Max(1, _items.Count);
        while (size > MinIconSize && RestingWidth(size, count) > _availableWidth * MaxWidthShare)
            size -= 2;
        return Math.Max(MinIconSize, Math.Min(size, _settings.IconSize));
    }

    /// <summary>Icon size or magnification changed in settings: redraw the icons for them, in place.</summary>
    public void ApplySettings()
    {
        _iconSize = FittedIconSize();
        RebuildItems(); // icons are rasterized for their size and peak magnification
    }

    private void ApplyMetrics()
    {
        Panel.CornerRadius = new CornerRadius(Radius);
        Sheen.CornerRadius = new CornerRadius(Math.Max(0, Radius - 1));
        Panel.Height = PanelHeight;
        Icons.Height = IconDip;
        Icons.Margin = new Thickness(0, 0, 0, _settings.BottomMargin + Pad);
    }

    /// <summary>Recreates every icon at the current size (icons are rasterized once at their size).</summary>
    private void RebuildItems()
    {
        foreach (var item in _items)
        {
            item.Untrack();
            Icons.Children.Remove(item);
            Icons.Children.Remove(item.Indicator);
        }
        _items.Clear();
        _scales = Array.Empty<double>();
        ApplyMetrics();
        AddItem(DockItemView.ForStart(IconDip, MaxScale));
        SyncItems();
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }
    private double Spacing => Math.Max(4, IconDip * 0.08);
    private double Pad => Math.Max(8, IconDip * 0.12);
    private double Radius => Math.Max(12, IconDip * 0.4);
    private double MaxScale => Math.Max(1, _settings.Magnification);
    private double EffectWidth => _settings.MagnificationRange;

    /// <summary>Height of the dock body in DIPs.</summary>
    public double PanelHeight => IconDip + 2 * Pad;

    /// <summary>Space above the body for magnified icons plus the click bounce.</summary>
    private double Headroom => IconDip * (MaxScale - 1) + IconDip * 0.2 + 4;

    /// <summary>Widest the body gets at full magnification (DIPs).</summary>
    private double _maxPanelWidth;

    /// <summary>Window size (DIPs) that fits the dock at its widest magnification.</summary>
    public Size GetWindowSize()
    {
        double widest = BaseContentWidth();
        if (MaxScale > 1)
        {
            // Sweep the cursor across the dock and keep the widest layout it produces.
            for (double x = -EffectWidth / 2; x <= widest + EffectWidth / 2; x += 4)
                widest = Math.Max(widest, ContentWidth(TargetScales(x), null));
        }
        _maxPanelWidth = Math.Ceiling(widest + 2 * Pad);
        return new Size(_maxPanelWidth + 2 * SideMargin,
                        Math.Ceiling(_settings.BottomMargin + PanelHeight + Headroom));
    }

    protected override GlassStyle GetGlassStyle(ThemeService theme)
    {
        byte alpha = (byte)Math.Round(Math.Clamp(theme.DockOpacity, 0, 1) * 255);
        return theme.IsDark
            ? new GlassStyle(Color.FromArgb(alpha, 45, 45, 45), Color.FromArgb(41, 255, 255, 255), Sheen: true)
            : new GlassStyle(Color.FromArgb(alpha, 246, 246, 246), Color.FromArgb(26, 0, 0, 0), Sheen: true);
    }

    /// <summary>The dock body's current rectangle on screen (physical px).</summary>
    public RECT PanelScreenRect
    {
        get
        {
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            int width = (int)Math.Round(Panel.Width * dpi);
            int bottom = _bounds.Bottom - (int)Math.Round(_settings.BottomMargin * dpi);
            int left = _bounds.Left + (_bounds.Width - width) / 2;
            return new RECT(left, bottom - (int)Math.Round(PanelHeight * dpi), left + width, bottom);
        }
    }

    public override void SetBounds(RECT r)
    {
        // Where the window really is, not just what we last asked for (see OverlayWindow.SetBounds).
        bool unchanged = _bounds.Equals(r) && NativeMethods.GetWindowRect(Handle, out var actual) && actual.Equals(r);
        _bounds = r;
        NoteBounds(r);
        if (Glass is null || !TryGetGlassPlacement(out var glassWindow, out var shape, out float radius, out float dpi))
        {
            if (!unchanged)
                NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, r.Left, r.Top, r.Width, r.Height, NativeMethods.SWP_NOACTIVATE);
            return;
        }
        if (unchanged)
        {
            // The dock window stays where it is (it already is); only the glass might differ.
            Glass.SetShape(glassWindow, shape, radius, dpi);
            return;
        }

        // Move the dock and its glass in one batch so they land in the same frame (no wobble
        // between them while sliding in and out).
        var batch = NativeMethods.BeginDeferWindowPos(2);
        batch = NativeMethods.DeferWindowPos(batch, Glass.Handle, NativeMethods.HWND_TOPMOST,
            glassWindow.Left, glassWindow.Top, glassWindow.Width, glassWindow.Height, NativeMethods.SWP_NOACTIVATE);
        batch = NativeMethods.DeferWindowPos(batch, Handle, NativeMethods.HWND_TOPMOST,
            r.Left, r.Top, r.Width, r.Height, NativeMethods.SWP_NOACTIVATE);
        NativeMethods.EndDeferWindowPos(batch);
        Glass.SetShape(glassWindow, shape, radius, dpi, alreadyPlaced: true);
    }

    private readonly TranslateTransform _slideTransform = new();
    private bool _sliding;

    /// <summary>
    /// Slides the dock's contents (icons and glass) <paramref name="dy"/> px down inside the window,
    /// which stays put and clips them at the screen edge. Used for showing and hiding: moving the
    /// windows themselves cost ~4 ms a frame (WPF flushes its render thread on every move), most of
    /// a 165 Hz frame; a transform and a compositor offset cost almost nothing.
    /// </summary>
    public void SetSlide(int dy, bool sliding)
    {
        bool placementChanged = sliding != _sliding;
        _sliding = sliding;
        _slideTransform.Y = dy / VisualTreeHelper.GetDpi(this).DpiScaleY;
        if (placementChanged)
            UpdateGlass(); // while sliding the glass window reaches the screen edge (see TryGetGlassPlacement)
        Glass?.SetSlide(dy);
    }

    /// <summary>The glass follows the body (not the whole window), including while it widens.</summary>
    protected override void UpdateGlass()
    {
        if (Glass is not null && TryGetGlassPlacement(out var glassWindow, out var shape, out float radius, out float dpi))
            Glass.SetShape(glassWindow, shape, radius, dpi);
    }

    /// <summary>
    /// Where the glass window goes and where the body sits inside it. At rest the window hugs the
    /// body (so nothing beside the dock is covered); while magnifying it spans the widest the body
    /// can get, so each frame only moves the compositor shape instead of resizing a window.
    /// </summary>
    private bool TryGetGlassPlacement(out RECT window, out RECT shape, out float radius, out float dpi)
    {
        window = shape = default;
        radius = dpi = 1;
        if (_bounds.Width <= 0 || double.IsNaN(Panel.Width))
            return false;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        dpi = (float)scale;
        radius = (float)(Radius * scale);
        shape = PanelScreenRect;
        if (_animating || _mouseX is not null)
        {
            int wide = (int)Math.Ceiling(_maxPanelWidth * scale);
            int left = _bounds.Left + (_bounds.Width - wide) / 2;
            window = new RECT(Math.Min(left, shape.Left), shape.Top, Math.Max(left + wide, shape.Right), shape.Bottom);
        }
        else
        {
            window = shape;
        }
        // Sliding: the glass travels down inside its window, so the window reaches the bottom of
        // the dock window (the screen edge), where both the glass and the icons get clipped.
        if (_sliding)
            window.Bottom = Math.Max(window.Bottom, _bounds.Bottom);
        return true;
    }

    // ── Items ────────────────────────────────────────────────────────────────────────────────

    private void OnAppsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncItems();
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void AddItem(DockItemView item)
    {
        item.MouseLeftButtonDown += OnItemMouseDown;
        item.MouseLeftButtonUp += OnItemMouseUp;
        item.MouseRightButtonUp += OnItemRightClick;
        Icons.Children.Add(item);
        Icons.Children.Add(item.Indicator);
        Canvas.SetBottom(item, 0);
        Canvas.SetBottom(item.Indicator, Math.Max(-2, -IconDip * 0.05));
        System.Windows.Controls.Panel.SetZIndex(item.Indicator, 100);
        _items.Add(item);
    }

    private void SyncItems()
    {
        var oldScales = _items.Select((item, i) => (item, scale: i < _scales.Length ? _scales[i] : 1.0))
                              .ToDictionary(p => p.item, p => p.scale);
        var apps = _runningApps.Apps.ToList();
        var ordered = new List<DockItemView> { _items[0] }; // Start always comes first.
        var pins = (_settings.PinnedApps ?? []).OfType<PinnedApp>()
            .Where(pin => !string.IsNullOrWhiteSpace(pin.AppUserModelId) || !string.IsNullOrWhiteSpace(pin.Path))
            .DistinctBy(PinKey, StringComparer.OrdinalIgnoreCase);
        foreach (var pin in pins)
        {
            var app = apps.FirstOrDefault(candidate => candidate.MatchesPin(pin));
            if (app is not null)
                apps.Remove(app);
            var view = _items.FirstOrDefault(item => item.Pin == pin);
            if (view is null)
            {
                view = DockItemView.ForApp(app, pin, IconDip, MaxScale);
                AddItem(view);
            }
            else
                view.SetApp(app);
            ordered.Add(view);
        }

        if (_settings.ShowRunningApps)
        {
            foreach (var app in apps)
            {
                var view = _items.FirstOrDefault(item => item.Pin is null && item.App == app);
                if (view is null)
                {
                    view = DockItemView.ForApp(app, null, IconDip, MaxScale);
                    AddItem(view);
                }
                ordered.Add(view);
            }
        }

        foreach (var gone in _items.Except(ordered))
        {
            gone.Untrack();
            Icons.Children.Remove(gone);
            Icons.Children.Remove(gone.Indicator);
        }
        _items.Clear();
        _items.AddRange(ordered);
        if (FitIcons())
            return; // rebuilt at a new size (which synced again)

        _scales = _items.Select(i => oldScales.TryGetValue(i, out var s) ? s : 1.0).ToArray();
        _positions = CalculatePositions(_scales);
        ApplyFrame();
        StartAnimation();
    }

    private static string PinKey(PinnedApp pin) => !string.IsNullOrWhiteSpace(pin.AppUserModelId)
        ? $"aumid:{pin.AppUserModelId}" : $"exe:{pin.Path}";

    // ── Magnification (the design's algorithm) ───────────────────────────────────────────────

    private double[] TargetScales(double? mouseX)
    {
        var scales = new double[_items.Count];
        for (int i = 0; i < scales.Length; i++)
        {
            scales[i] = 1;
            if (mouseX is not { } x || MaxScale <= 1)
                continue;
            double center = i * (IconDip + Spacing) + IconDip / 2;
            double minX = x - EffectWidth / 2, maxX = x + EffectWidth / 2;
            if (center < minX || center > maxX)
                continue;
            double theta = Math.Clamp((center - minX) / EffectWidth * 2 * Math.PI, 0, 2 * Math.PI);
            scales[i] = 1 + (1 - Math.Cos(theta)) / 2 * (MaxScale - 1);
        }
        return scales;
    }

    private double[] CalculatePositions(double[] scales)
    {
        var centers = new double[scales.Length];
        double x = 0;
        for (int i = 0; i < scales.Length; i++)
        {
            double w = IconDip * scales[i];
            centers[i] = x + w / 2;
            x += w + Spacing;
        }
        return centers;
    }

    private double BaseContentWidth() => _items.Count == 0 ? 0 : _items.Count * (IconDip + Spacing) - Spacing;

    private double ContentWidth(double[] scales, double[]? positions)
    {
        positions ??= CalculatePositions(scales);
        double width = 0;
        for (int i = 0; i < scales.Length; i++)
            width = Math.Max(width, positions[i] + IconDip * scales[i] / 2);
        return width;
    }

    // Like the design: cursor x relative to the body's left edge, minus its padding.
    private void OnMouseMove(object sender, MouseEventArgs e) => SetMouseX(e.GetPosition(Panel).X - Pad);

    private void SetMouseX(double? x)
    {
        _mouseX = x;
        StartAnimation();
    }

    private void StartAnimation()
    {
        if (_animating)
            return;
        _animating = true;
        _frameClock.Restart();
        CompositionTarget.Rendering += OnFrame;
        iTask.Utilities.FrameTiming.Begin();
    }

    private bool _inFrame;

    private void OnFrame(object? sender, EventArgs e)
    {
        // WPF runs a render pass (and so this event) synchronously inside every window move or
        // resize, including the ones ApplyFrame itself causes by moving the glass. Re-entering
        // would move the window again from inside its own move, over and over.
        if (_inFrame)
            return;
        _inFrame = true;
        try
        {
            RunFrame();
        }
        finally
        {
            _inFrame = false;
        }
    }

    private void RunFrame()
    {
        // Exponential approach toward the target, in real time so it feels the same at any refresh
        // rate. (The design's 0.2 / 0.12 per 60 Hz frame is τ ≈ 75 / 130 ms, which felt sluggish.)
        double dt = Math.Min(0.05, _frameClock.Elapsed.TotalSeconds);
        _frameClock.Restart();
        double tau = _mouseX is not null ? HoverTimeConstant : LeaveTimeConstant;
        double k = 1 - Math.Exp(-dt / tau);

        var targetScales = TargetScales(_mouseX);
        var targetPositions = CalculatePositions(targetScales);
        bool settled = true;
        for (int i = 0; i < _scales.Length; i++)
        {
            _scales[i] += (targetScales[i] - _scales[i]) * k;
            _positions[i] += (targetPositions[i] - _positions[i]) * k;
            if (Math.Abs(_scales[i] - targetScales[i]) > 0.002 || Math.Abs(_positions[i] - targetPositions[i]) > 0.1)
                settled = false;
        }
        if (PerfLogging)
            _frameTimes.Add(dt * 1000);
        if (settled)
        {
            Array.Copy(targetScales, _scales, _scales.Length);
            Array.Copy(targetPositions, _positions, _positions.Length);
            CompositionTarget.Rendering -= OnFrame;
            iTask.Utilities.FrameTiming.End();
            _animating = false;
            LogFrameStats();
        }
        ApplyFrame();
    }

    // Set ITASK_PERF=1 to log animation frame timing (for tuning smoothness).
    private static readonly bool PerfLogging = Environment.GetEnvironmentVariable("ITASK_PERF") == "1";
    private readonly List<double> _frameTimes = new();

    private void LogFrameStats()
    {
        if (!PerfLogging || _frameTimes.Count < 10)
        {
            _frameTimes.Clear();
            return;
        }
        var sorted = _frameTimes.Skip(1).OrderBy(t => t).ToList(); // first frame measures idle time
        double avg = sorted.Average(), p95 = sorted[(int)(sorted.Count * 0.95)], max = sorted[^1];
        int slow = sorted.Count(t => t > 25);
        iTask.Utilities.Log.Info($"Dock perf: {sorted.Count} frames, avg {avg:0.0} ms ({1000 / avg:0} fps), p95 {p95:0.0} ms, max {max:0.0} ms, >25ms: {slow}");
        _frameTimes.Clear();
    }

    private void ApplyFrame()
    {
        double content = _items.Count > 0 ? ContentWidth(_scales, _positions) : 0;
        Panel.Width = content + 2 * Pad;
        Icons.Width = content;

        // Sub-pixel positions keep motion smooth, but leave a settled icon's cached bitmap
        // resampled across a pixel boundary, softening it. Snap only once it stops moving.
        double dpi = _animating ? 0 : VisualTreeHelper.GetDpi(this).DpiScaleX;

        for (int i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            item.SetScale(_scales[i]);
            double left = _positions[i] - IconDip / 2;
            double indicatorLeft = _positions[i] - item.Indicator.Width / 2;
            if (dpi > 0)
            {
                left = Math.Round(left * dpi) / dpi;
                indicatorLeft = Math.Round(indicatorLeft * dpi) / dpi;
            }
            Canvas.SetLeft(item, left);
            Canvas.SetLeft(item.Indicator, indicatorLeft);
            System.Windows.Controls.Panel.SetZIndex(item, (int)Math.Round(_scales[i] * 10));
        }
        UpdateGlass();
    }

    // ── Clicks ───────────────────────────────────────────────────────────────────────────────

    private void OnItemMouseDown(object sender, MouseButtonEventArgs e)
    {
        _pressed = sender as DockItemView;
        e.Handled = true;
    }

    private void OnItemMouseUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is not DockItemView item || item != _pressed)
            return;
        _pressed = null;

        int index = _items.IndexOf(item);
        double scale = index >= 0 ? _scales[index] : 1;
        item.Bounce(scale > 1.3 ? IconDip * 0.2 : IconDip * 0.15);

        if (item.IsStart)
            ShellCommands.OpenStartMenu();
        else if (item.App is { Windows.Count: > 1 } app)
            ShowAppMenu(item, app, contextMenu: false); // several windows: ask which one
        else if (item.App is { } running)
            running.Toggle();
        else if (item.Pin is { } pin)
            LaunchPin(pin);
    }

    private void OnItemRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DockItemView { IsStart: false } item)
            ShowAppMenu(item, item.App, contextMenu: true);
        e.Handled = true;
    }

    private void ShowAppMenu(DockItemView item, RunningApp? app, bool contextMenu)
    {
        string? pinLabel = null;
        Action? changePin = null;
        Action? open = null;
        if (contextMenu && item.Pin is { } pinned)
        {
            pinLabel = "Remove from Dock";
            changePin = () => ChangePin(pinned, keep: false);
            if (app is null)
                open = () => LaunchPin(pinned);
        }
        else if (contextMenu && app?.CreatePin() is { } newPin)
        {
            pinLabel = "Keep in Dock";
            changePin = () => ChangePin(newPin, keep: true);
        }
        // Menus sit just above the dock (or the magnified icon, if it rises higher), centered on it.
        int iconTop = (int)item.PointToScreen(new Point(0, 0)).Y;
        _flyouts.Toggle((this, item, contextMenu), item, Math.Min(PanelScreenRect.Top, iconTop),
            () => new AppWindowsFlyout(app, pinLabel, changePin, open),
            AppWindowsFlyout.MenuWidth, FlyoutPlacement.Above);
    }

    private void ChangePin(PinnedApp pin, bool keep)
    {
        var pins = _settings.PinnedApps ??= new();
        var key = PinKey(pin);
        if (keep)
        {
            if (pins.OfType<PinnedApp>().Any(existing => string.Equals(PinKey(existing), key, StringComparison.OrdinalIgnoreCase)))
                return;
            pins.Add(pin);
        }
        else
            pins.RemoveAll(existing => existing is not null && string.Equals(PinKey(existing), key, StringComparison.OrdinalIgnoreCase));
        _settingsService.Commit();
    }

    private static void LaunchPin(PinnedApp pin)
    {
        if (!string.IsNullOrWhiteSpace(pin.AppUserModelId))
            ShellCommands.LaunchPackagedApp(pin.AppUserModelId, pin.Arguments);
        else
            ShellCommands.Launch(pin.Path, pin.Arguments);
    }

    protected override void OnPreviewMouseUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseUp(e);
        // After this release's own handling (which may have opened this icon's menu instead).
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, _flyouts.OnBarMouseReleased);
    }

    protected override void OnClosed(EventArgs e)
    {
        CompositionTarget.Rendering -= OnFrame;
        if (_animating)
        {
            _animating = false;
            iTask.Utilities.FrameTiming.End();
        }
        _runningApps.Apps.CollectionChanged -= OnAppsChanged;
        foreach (var item in _items)
            item.Untrack();
        base.OnClosed(e);
    }
}
