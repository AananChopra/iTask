using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using iTask.Configuration;
using iTask.Utilities;
using iTask.WindowsIntegration;
using static iTask.WindowsIntegration.NativeMethods;

namespace iTask.UI;

/// <summary>
/// Base for shell surfaces (top bar, dock): borderless, topmost, never activated, hidden from
/// Alt+Tab and the taskbar, positioned in physical pixels by its owner.
/// </summary>
public class OverlayWindow : Window
{
    public OverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        Background = Brushes.Transparent;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
    }

    public IntPtr Handle { get; private set; }

    public HwndSource? Source { get; private set; }

    protected virtual CornerStyle Corners => CornerStyle.Square;

    /// <summary>Which material this surface uses.</summary>
    protected virtual BackdropKind GetBackdrop(ThemeService theme) => BackdropKind.Solid;

    private BackdropKind _backdrop;
    private bool _cloaked;
    private bool _useGlass;

    /// <summary>The frosted-glass window under this surface, when it has one.</summary>
    protected GlassWindow? Glass { get; private set; }

    /// <summary>
    /// Puts frosted glass behind this surface. Call from the constructor: the surface becomes
    /// per-pixel transparent and paints its tint and content over a separate glass window.
    /// </summary>
    protected void UseGlass()
    {
        _useGlass = true;
        AllowsTransparency = true;
    }

    /// <summary>Creates the HWND without showing the window, so it can be positioned first.</summary>
    public void EnsureHandle() => new WindowInteropHelper(this).EnsureHandle();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Handle = new WindowInteropHelper(this).Handle;
        Source = HwndSource.FromHwnd(Handle);
        Source.AddHook(WndProc);

        long ex = GetWindowLongPtr(Handle, GWL_EXSTYLE).ToInt64();
        ex = (ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~WS_EX_APPWINDOW;
        SetWindowLongPtr(Handle, GWL_EXSTYLE, new IntPtr(ex));
        SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

        // Stay cloaked (shown to Windows, invisible to the eye) until the first frame is on screen,
        // so startup never flashes an empty or half-painted bar.
        SetCloaked(true);

        if (_useGlass)
        {
            Glass = new GlassWindow(Title + " Glass");
            Glass.EnsureHandle();
            // Owned windows always stay above their owner: the content can never slip under its glass.
            SetWindowLongPtr(Handle, GWLP_HWNDPARENT, Glass.Handle);
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible)
                {
                    UpdateGlass();
                    Glass.ShowPassive();
                }
                else
                {
                    Glass.Hide();
                }
            };
        }
    }

    /// <summary>The glass window underneath, if any (zero otherwise).</summary>
    public IntPtr GlassHandle => Glass?.Handle ?? IntPtr.Zero;

    /// <summary>
    /// Makes WPF paint the whole window again and hand it to Windows. A per-pixel transparent window
    /// can lose what it showed (seen after waking: the bar went empty and clicks fell through to the
    /// glass) while WPF thinks nothing changed, so it would never repaint on its own. A tiny opacity
    /// change of the root dirties everything. With <paramref name="nudge"/>, also resizes by a pixel
    /// and back, which rebuilds the window's surface (what opening another app used to do).
    /// </summary>
    public void ForceRedraw(bool nudge = false)
    {
        if (Handle == IntPtr.Zero || !IsVisible || Content is not UIElement root)
            return;
        root.Opacity = root.Opacity >= 1 ? 0.999 : 1;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () => root.Opacity = 1);
        if (nudge && _bounds is { } b)
        {
            SetWindowPos(Handle, HWND_TOPMOST, b.Left, b.Top, b.Width, b.Height - 1, SWP_NOACTIVATE);
            SetWindowPos(Handle, HWND_TOPMOST, b.Left, b.Top, b.Width, b.Height, SWP_NOACTIVATE);
        }
    }

    /// <summary>Tint/border/sheen the glass draws over its blur (null = plain blur, tint drawn by WPF).</summary>
    protected virtual GlassStyle? GetGlassStyle(ThemeService theme) => null;

    /// <summary>Records bounds applied externally (e.g. a batched move), for DPI-change restoration.</summary>
    public void NoteBounds(RECT r) => _bounds = r;

    /// <summary>Corner radius of the glass (DIPs) when it covers the whole window.</summary>
    protected virtual double GlassCornerRadius => 0;

    /// <summary>Positions the glass under the surface. By default it covers the whole window.</summary>
    protected virtual void UpdateGlass()
    {
        if (Glass is null || _bounds is not { } b)
            return;
        float dpi = (float)VisualTreeHelper.GetDpi(this).DpiScaleX;
        Glass.SetShape(b, (float)GlassCornerRadius * dpi, dpi);
    }

    private bool _closingOnPurpose;

    /// <summary>iTask is quitting, so its windows may close.</summary>
    public static bool AppClosing { get; set; }

    /// <summary>The only way one of our windows closes; see <see cref="OnClosing"/>.</summary>
    public new void Close()
    {
        _closingOnPurpose = true;
        base.Close();
    }

    /// <summary>
    /// Anything can post a close message to a window (Alt+F4, "close all" tools, taskkill). For the
    /// bars that would be permanent, with the Windows taskbar still hidden, so only we may close them.
    /// (WPF ignores Cancel when the whole app shuts down.)
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closingOnPurpose || AppClosing)
            return;
        e.Cancel = true;
        Log.Info($"{Title}: ignored a close message from outside.");
        IssueLog.AddThrottled("CLOSE IGNORED", $"Something asked '{Title}' to close; kept it. In front: {WindowUtils.DescribeForeground()}", TimeSpan.FromMinutes(1));
    }

    protected override void OnClosed(EventArgs e)
    {
        Glass?.Close();
        base.OnClosed(e);
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        // One more render pass so the backdrop and first frame are both composed before we appear.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () => SetCloaked(false));
    }

    private void SetCloaked(bool cloaked)
    {
        if (Handle == IntPtr.Zero || _cloaked == cloaked)
            return;
        _cloaked = cloaked;
        int value = cloaked ? 1 : 0;
        DwmSetWindowAttribute(Handle, DWMWA_CLOAK, ref value, sizeof(int));
    }

    public virtual void ApplyTheme(ThemeService theme)
    {
        if (Source is null)
            return;
        if (AllowsTransparency)
        {
            // Per-pixel transparent surface: no DWM material of its own; its glass (if any) blurs.
            if (Glass is not null)
            {
                Glass.GlassLook = GetGlassStyle(theme);
                Glass.ApplyTheme(theme);
            }
            return;
        }
        _backdrop = GetBackdrop(theme);
        Backdrop.Apply(Source, _backdrop, theme.IsDark, Corners, theme.Surface);
        if (_backdrop == BackdropKind.Acrylic)
        {
            // DWM draws system backdrops in their flat "inactive" fallback for windows that aren't
            // activated — and ours never are. Mark only the non-client state active.
            SendMessage(Handle, WM_NCACTIVATE, new IntPtr(1), IntPtr.Zero);
        }
    }

    private RECT? _bounds;
    private long _dpiWindowStart;
    private int _dpiFixes;

    /// <summary>Moves/resizes the window (physical pixels) and keeps it in the topmost band.</summary>
    public virtual void SetBounds(RECT r)
    {
        // WPF handles every move/resize with a render-target update (and a synchronous render pass),
        // so moving a window to where it already is only costs. "Already is" means on screen, not
        // what we last asked for: Windows moves and resizes our windows itself (display changes,
        // waking from sleep, DPI changes), and the next layout must be able to put them back.
        if (_bounds is { } current && current.Equals(r) && GetWindowRect(Handle, out var actual) && actual.Equals(r))
            return;
        _bounds = r;
        SetWindowPos(Handle, HWND_TOPMOST, r.Left, r.Top, r.Width, r.Height, SWP_NOACTIVATE);
        UpdateGlass();
    }

    /// <summary>
    /// Re-asserts the top of the always-on-top band (like the Windows taskbar does) after another
    /// always-on-top window was activated over us. The glass is the owner, so raising it raises both.
    /// </summary>
    public void BringToTop()
    {
        if (Handle == IntPtr.Zero || !IsVisible)
            return;
        SetWindowPos(Glass?.Handle ?? Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>Shows without activating (SW_SHOWNOACTIVATE) — never steals focus.</summary>
    public virtual void ShowPassive()
    {
        if (!IsVisible)
            Show(); // ShowActivated=false → SW_SHOWNA
    }

    protected virtual IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE)
        {
            // Clicking the bar must not pull focus away from the user's app.
            handled = true;
            return new IntPtr(MA_NOACTIVATE);
        }
        if (msg is WM_WINDOWPOSCHANGED or WM_SIZE or WM_DPICHANGED)
            MessageStats.Count(Title, msg == WM_WINDOWPOSCHANGED ? "move" : msg == WM_SIZE ? "size" : "dpi");
        if (msg == WM_DPICHANGED && _bounds is { } b)
        {
            // Moving onto a display with a different scale makes Windows (and WPF) resize us by the
            // DPI ratio. Our bounds are already exact physical pixels, so put them back afterwards.
            // Rate-limited: if putting the window back keeps changing its DPI again, stop fighting
            // (each round trip costs graphics objects) and let the next layout settle it.
            var now = Environment.TickCount64;
            if (now - _dpiWindowStart > 1000)
            {
                _dpiWindowStart = now;
                _dpiFixes = 0;
            }
            if (++_dpiFixes <= 4)
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, () =>
                    SetWindowPos(Handle, HWND_TOPMOST, b.Left, b.Top, b.Width, b.Height, SWP_NOACTIVATE));
            }
            else if (_dpiFixes == 5)
            {
                Log.Warn($"{Title}: DPI changed repeatedly within a second; not repositioning again for now.");
            }
        }
        if (msg == WM_NCACTIVATE && wParam == IntPtr.Zero && _backdrop == BackdropKind.Acrylic)
        {
            // Stay visually active so the acrylic doesn't drop to its solid fallback.
            handled = true;
            return DefWindowProc(hwnd, WM_NCACTIVATE, new IntPtr(1), lParam);
        }
        return IntPtr.Zero;
    }
}
