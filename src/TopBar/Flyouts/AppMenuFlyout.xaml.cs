using System.IO;
using System.Windows;
using System.Windows.Controls;
using iTask.ShellIntegration;
using iTask.Utilities;

namespace iTask.TopBar.Flyouts;

/// <summary>The top-left iTask menu (settings, shortcuts, quit).</summary>
public partial class AppMenuFlyout : UserControl, IFlyoutContent
{
    private readonly Action _openSettings;

    public AppMenuFlyout(Action openSettings)
    {
        _openSettings = openSettings;
        InitializeComponent();
        if (UpdateChecker.Available is { } update)
        {
            UpdateItem.Content = new TextBlock { Text = $"Update available: {update.Version}", FontWeight = FontWeights.SemiBold };
            UpdateItem.Visibility = UpdateSeparator.Visibility = Visibility.Visible;
        }
    }

    private void Update_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (UpdateChecker.Available is { } update)
            ShellCommands.Launch(update.Url);
    });

    public event EventHandler? CloseRequested;
    public event EventHandler? ContentChanged { add { } remove { } }

    private void Run(Action action)
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
        action();
    }

    private void ITaskSettings_Click(object sender, RoutedEventArgs e) => Run(_openSettings);

    private void WindowsSettings_Click(object sender, RoutedEventArgs e) => Run(ShellCommands.OpenSettings);

    private void TaskManager_Click(object sender, RoutedEventArgs e) => Run(ShellCommands.OpenTaskManager);

    // The foreground window is still the app the user was in: our bars never take focus.
    private void NoteProblem_Click(object sender, RoutedEventArgs e) => Run(IssueLog.UserReport);

    private void OpenIssueLog_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (!File.Exists(IssueLog.FilePath))
            IssueLog.Add("NOTE", "Nothing has gone wrong yet.");
        ShellCommands.Launch("notepad.exe", $"\"{IssueLog.FilePath}\"");
    });

    private void Quit_Click(object sender, RoutedEventArgs e) => Run(() => App.Quit());
}
