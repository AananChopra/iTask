using System.Windows;
using System.Windows.Controls;
using iTask.WindowsIntegration;
using ManagedShell.WindowsTasks;

namespace iTask.TopBar.Flyouts;

/// <summary>
/// An app's windows and actions. The dock can also show pin actions or open a closed app.
/// </summary>
public sealed class AppWindowsFlyout : DockPanel, IFlyoutContent
{
    public const double MenuWidth = 280;

    public AppWindowsFlyout(RunningApp? app, string? pinLabel = null, Action? changePin = null, Action? open = null)
    {
        if (app is null)
        {
            var actions = new StackPanel();
            if (open is not null)
                actions.Children.Add(Item("Open", bold: false, open));
            if (pinLabel is not null && changePin is not null)
                actions.Children.Add(Item(pinLabel, bold: false, changePin));
            Children.Add(actions);
            return;
        }

        var list = new StackPanel();
        foreach (var window in app.Windows)
        {
            bool active = window.State == ApplicationWindow.WindowState.Active;
            var item = Item(TitleOf(window), active, () => app.Switch(window));
            if (active)
                item.Loaded += (_, _) => item.BringIntoView();
            list.Children.Add(item);
        }

        // "Close" stays put at the bottom; the windows above it scroll when they don't all fit.
        var footer = new StackPanel();
        SetDock(footer, System.Windows.Controls.Dock.Bottom);
        Children.Add(footer);
        var scroller = new ScrollViewer { Content = list };
        scroller.SetResourceReference(StyleProperty, "FlyoutScrollViewer");
        Children.Add(scroller);

        var separator = new Border();
        separator.SetResourceReference(StyleProperty, "FlyoutSeparator");
        footer.Children.Add(separator);

        if (pinLabel is not null && changePin is not null)
            footer.Children.Add(Item(pinLabel, bold: false, changePin));

        footer.Children.Add(Item(app.Windows.Count > 1 ? "Close all windows" : "Close window", bold: false, () =>
        {
            foreach (var w in app.Windows.ToList())
                w.Close();
        }));
    }

    public event EventHandler? CloseRequested;
    public event EventHandler? ContentChanged { add { } remove { } }

    /// <summary>The window's title on one line, however odd it is.</summary>
    private static string TitleOf(ApplicationWindow window)
    {
        var title = string.Join(' ', (window.Title ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (title.Length == 0)
            return "Untitled window";
        return title.Length <= 200 ? title : title[..200];
    }

    private Button Item(string text, bool bold, Action action)
    {
        var button = new Button
        {
            Content = new TextBlock
            {
                Text = text,
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            },
            HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        button.SetResourceReference(StyleProperty, "FlyoutItemStyle");
        button.Click += (_, _) =>
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            action();
        };
        return button;
    }
}
