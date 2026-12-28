using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using iTask.ShellIntegration;
using iTask.SystemInfo;

namespace iTask.TopBar.Flyouts;

/// <summary>Wi-Fi radio, nearby networks, and an inline form for first-time connections.</summary>
public partial class WifiFlyout : UserControl, IFlyoutContent
{
    private readonly WifiService _wifi;
    private readonly NetworkService _network;
    private readonly DispatcherTimer _rescan;
    private WifiNetwork? _selected;
    private bool _joining;
    private bool _changingRadio;
    private bool _radioAvailable;
    private string? _connectedSsid;

    public WifiFlyout(WifiService wifi, NetworkService network)
    {
        _wifi = wifi;
        _network = network;
        InitializeComponent();

        _rescan = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _rescan.Tick += (_, _) =>
        {
            _rescan.Stop();
            ShowNetworks();
            UpdateAvailability();
        };
        Loaded += async (_, _) =>
        {
            _network.PropertyChanged += OnNetworkChanged;
            ShowNetworks();
            StartScan();
            await ShowRadioAsync();
        };
        Unloaded += (_, _) =>
        {
            _network.PropertyChanged -= OnNetworkChanged;
            _rescan.Stop();
            ClearPassword();
        };
    }

    public event EventHandler? CloseRequested;
    public event EventHandler? ContentChanged;

    private void OnNetworkChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        ShowStatus();
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ShowStatus()
    {
        StatusText.Text = _connectedSsid is { } ssid
            ? $"Connected to {ssid}{(_network.Kind == NetworkKind.Wifi && !_network.HasInternet ? " — no internet" : "")}"
            : _network.Kind switch
            {
                NetworkKind.Wifi => $"Connected to {_network.Name ?? "Wi-Fi"}{(_network.HasInternet ? "" : " — no internet")}",
                NetworkKind.Ethernet => $"Using Ethernet{(_network.HasInternet ? "" : " — no internet")}",
                NetworkKind.Cellular => "Using cellular data",
                _ => "Not connected",
            };
    }

    private void ShowNetworks()
    {
        var result = _wifi.GetNetworks();
        _connectedSsid = result.Networks.FirstOrDefault(n => n.IsConnected)?.Ssid;
        ShowStatus();
        Networks.ItemsSource = result.Networks;
        UnavailableText.Text = result.Unavailable ?? (result.Networks.Count == 0 ? "No networks found" : "");
        UnavailableText.Visibility = UnavailableText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        LocationButton.Visibility = result.NeedsLocationAccess ? Visibility.Visible : Visibility.Collapsed;
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void StartScan()
    {
        _wifi.RequestScan();
        _rescan.Stop();
        _rescan.Start();
        UpdateAvailability();
    }

    private async Task ShowRadioAsync()
    {
        var on = await _wifi.GetRadioOnAsync();
        if (!IsLoaded)
            return;
        _radioAvailable = on is not null;
        RadioSwitch.IsChecked = on ?? _wifi.HasWifiAdapter;
        UpdateAvailability();
    }

    private void UpdateAvailability()
    {
        RadioSwitch.IsEnabled = _radioAvailable && !_joining && !_changingRadio && _selected is null;
        Networks.IsEnabled = !_joining && !_changingRadio;
        ScanButton.IsEnabled = !_joining && !_changingRadio && _selected is null && !_rescan.IsEnabled;
        ScanButton.ToolTip = _rescan.IsEnabled ? "Refreshing networks…" : "Refresh networks";
    }

    private async void RadioSwitch_Click(object sender, RoutedEventArgs e)
    {
        _changingRadio = true;
        UpdateAvailability();
        bool changed = await _wifi.SetRadioAsync(RadioSwitch.IsChecked == true);
        if (!IsLoaded)
            return;
        _changingRadio = false;
        await ShowRadioAsync();
        if (!IsLoaded)
            return;
        ShowNetworks();
        if (changed)
            StartScan();
        else
        {
            UnavailableText.Text = "Windows couldn't change the Wi-Fi radio.";
            UnavailableText.Visibility = Visibility.Visible;
            ContentChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async void Network_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WifiNetwork network } || network.IsConnected)
            return;

        _selected = network;
        string? restriction = WifiService.GetJoinRestriction(network);
        JoinTitle.Text = network.Ssid;
        JoinSecurity.Text = network.SecurityLabel;
        JoinMessage.Text = restriction ?? (network.NeedsPassword ? "" : "Join this network?");
        bool needsPassword = restriction is null && network.NeedsPassword;
        PasswordFields.Visibility = needsPassword ? Visibility.Visible : Visibility.Collapsed;
        ConnectButton.Visibility = restriction is null ? Visibility.Visible : Visibility.Collapsed;
        ClearPassword();
        NetworksSection.Visibility = Visibility.Collapsed;
        JoinSection.Visibility = Visibility.Visible;
        UpdateAvailability();
        ContentChanged?.Invoke(this, EventArgs.Empty);

        if (network.HasProfile && restriction is null)
            await ConnectAsync();
        else if (needsPassword && Window.GetWindow(this) is FlyoutWindow window)
            window.FocusInput(NetworkPassword);
    }

    private async Task ConnectAsync()
    {
        if (_joining || _selected is not { } network)
            return;
        _joining = true;
        PasswordFields.IsEnabled = false;
        ConnectButton.IsEnabled = false;
        BackButton.IsEnabled = false;
        JoinMessage.Text = $"Connecting to {network.Ssid}…";
        UpdateAvailability();
        ContentChanged?.Invoke(this, EventArgs.Empty);

        var connection = _wifi.ConnectAsync(network, network.NeedsPassword ? EnteredPassword : null);
        ClearPassword();
        string? error = await connection;
        if (!IsLoaded)
            return;

        _joining = false;
        PasswordFields.IsEnabled = true;
        ConnectButton.IsEnabled = true;
        BackButton.IsEnabled = true;
        UpdateAvailability();
        if (error is null)
        {
            ShowNetworkList();
            ShowNetworks();
            _connectedSsid = network.Ssid;
            ShowStatus();
            ContentChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            JoinMessage.Text = error;
            if (network.NeedsPassword)
                NetworkPassword.Focus();
            ContentChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e) => await ConnectAsync();

    private string EnteredPassword => RevealedPassword.Visibility == Visibility.Visible
        ? RevealedPassword.Text : NetworkPassword.Password;

    private void PasswordVisibility_Click(object sender, RoutedEventArgs e)
    {
        if (RevealedPassword.Visibility == Visibility.Visible)
        {
            NetworkPassword.Password = RevealedPassword.Text;
            RevealedPassword.Clear();
            ShowPassword(reveal: false);
            NetworkPassword.Focus();
            EditingCommands.MoveToDocumentEnd.Execute(null, NetworkPassword);
        }
        else
        {
            RevealedPassword.Text = NetworkPassword.Password;
            ShowPassword(reveal: true);
            RevealedPassword.Focus();
            RevealedPassword.CaretIndex = RevealedPassword.Text.Length;
        }
    }

    private void ShowPassword(bool reveal)
    {
        NetworkPassword.Visibility = reveal ? Visibility.Collapsed : Visibility.Visible;
        RevealedPassword.Visibility = reveal ? Visibility.Visible : Visibility.Collapsed;
        PasswordVisibilityButton.Content = reveal ? "Hide" : "Show";
        AutomationProperties.SetName(PasswordVisibilityButton, reveal ? "Hide password" : "Show password");
    }

    private void ClearPassword()
    {
        NetworkPassword.Clear();
        RevealedPassword.Clear();
        ShowPassword(reveal: false);
    }

    private async void NetworkPassword_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ConnectAsync();
        }
        else if (e.Key == Key.Escape && !_joining)
        {
            e.Handled = true;
            ShowNetworkList();
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e) => ShowNetworkList();

    private void ShowNetworkList()
    {
        _selected = null;
        ClearPassword();
        JoinSection.Visibility = Visibility.Collapsed;
        NetworksSection.Visibility = Visibility.Visible;
        UpdateAvailability();
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => StartScan();

    private void Location_Click(object sender, RoutedEventArgs e)
    {
        ShellCommands.Launch("ms-settings:privacy-location");
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        ShellCommands.Launch("ms-settings:network-wifi");
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
