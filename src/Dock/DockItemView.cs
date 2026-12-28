using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using iTask.Configuration;
using iTask.WindowsIntegration;

namespace iTask.Dock;

/// <summary>
/// One dock icon at a fixed base size. Magnification is a render transform over a cached bitmap
/// (GPU-scaled, no re-layout or re-rasterizing per frame), anchored at the bottom center.
/// The running indicator is separate from the icon, so it doesn't grow with magnification.
/// </summary>
internal sealed class DockItemView : Grid
{
    private readonly ScaleTransform _scale = new();
    private readonly TranslateTransform _bounce = new();
    private readonly Border _runningBar;
    private readonly double _backgroundBarWidth;
    private Image? _image;
    private Border? _fallback;

    private DockItemView(UIElement artwork, double size, double maxScale)
    {
        Width = Height = size;
        Children.Add(artwork);
        artwork.Effect = new DropShadowEffect
        {
            Direction = 270, ShadowDepth = Math.Max(1, size * 0.03), BlurRadius = Math.Max(4, size * 0.12),
            Opacity = 0.3, Color = Colors.Black, RenderingBias = RenderingBias.Performance,
        };

        RenderTransformOrigin = new Point(0.5, 1);
        RenderTransform = new TransformGroup { Children = { _scale, _bounce } };
        // Rasterize once at the largest size it will be shown at; magnifying then just scales pixels.
        CacheMode = new BitmapCache(Math.Max(1, maxScale)) { SnapsToDevicePixels = false };

        Background = Brushes.Transparent; // hit-testable across the whole square

        double height = Math.Max(3, Math.Round(size * 0.06) + 1);
        _backgroundBarWidth = Math.Max(5, Math.Round(size * 0.16));
        _runningBar = new Border { Width = _backgroundBarWidth, CornerRadius = new CornerRadius(height / 2),
            HorizontalAlignment = HorizontalAlignment.Center };
        _runningBar.SetResourceReference(Border.BackgroundProperty, "DockIndicatorBrush");
        // A fixed-width slot keeps both bar sizes centered, even when the dock is otherwise idle.
        Indicator = new Grid { Width = _backgroundBarWidth + Math.Max(3, Math.Round(size * 0.10)), Height = height,
            IsHitTestVisible = false, Visibility = Visibility.Collapsed, Children = { _runningBar } };
    }

    public RunningApp? App { get; private set; }
    public PinnedApp? Pin { get; private init; }
    public bool IsStart { get; private init; }

    /// <summary>Running indicator; the dock places it under the icon.</summary>
    public Grid Indicator { get; }

    public static DockItemView ForApp(RunningApp? app, PinnedApp? pin, double size, double maxScale)
    {
        var image = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var fallback = new TextBlock
        {
            Text = "\uE71D", FontSize = size * 0.5, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        fallback.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        fallback.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var tile = new Border { CornerRadius = new CornerRadius(size * 0.22), Child = fallback };
        tile.SetResourceReference(Border.BackgroundProperty, "SegmentSelectedBrush");
        var view = new DockItemView(new Grid { Children = { tile, image } }, size, maxScale)
        {
            Pin = pin, _image = image, _fallback = tile,
        };
        view.SetApp(app);
        return view;
    }

    public static DockItemView ForStart(double size, double maxScale)
    {
        // Windows logo, sized like artwork inside a macOS icon's safe area.
        var logo = new UniformGrid { Rows = 2, Columns = 2, Margin = new Thickness(Math.Round(size * 0.2)) };
        var blue = new SolidColorBrush(Color.FromRgb(0x00, 0x78, 0xD4));
        blue.Freeze();
        double gap = Math.Max(1, size * 0.02);
        foreach (var margin in new[] { new Thickness(0, 0, gap, gap), new Thickness(gap, 0, 0, gap), new Thickness(0, gap, gap, 0), new Thickness(gap, gap, 0, 0) })
            logo.Children.Add(new Border { Background = blue, CornerRadius = new CornerRadius(1.5), Margin = margin });
        return new DockItemView(logo, size, maxScale) { IsStart = true };
    }

    public void SetApp(RunningApp? app)
    {
        if (App != app)
        {
            Untrack();
            App = app;
            if (App is not null)
                App.PropertyChanged += OnAppChanged;
        }
        Refresh();
    }

    public void Untrack()
    {
        if (App is not null)
            App.PropertyChanged -= OnAppChanged;
    }

    private void OnAppChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (_image is null)
            return;
        _image.Source = App?.LargeIcon ?? (Pin is { } pin ? AppIconProvider.Get(pin.AppUserModelId, pin.Path) : null);
        _fallback!.Visibility = _image.Source is null ? Visibility.Visible : Visibility.Collapsed;
        Indicator.Visibility = App is null ? Visibility.Collapsed : Visibility.Visible;
        _runningBar.Width = App?.IsActive == true ? Indicator.Width : _backgroundBarWidth;
        ToolTip = Pin?.Name ?? App?.Name ?? System.IO.Path.GetFileNameWithoutExtension(Pin?.Path);
    }

    public void SetScale(double scale) => _scale.ScaleX = _scale.ScaleY = scale;

    /// <summary>The design's click bounce: up and back, 0.2 s each way, ease-out.</summary>
    public void Bounce(double height)
    {
        var anim = new DoubleAnimation(0, -height, TimeSpan.FromSeconds(0.2))
        {
            AutoReverse = true,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        _bounce.BeginAnimation(TranslateTransform.YProperty, anim);
    }
}
