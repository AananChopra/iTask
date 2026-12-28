using System.Windows;
using System.Windows.Controls;
using iTask.ShellIntegration;
using iTask.SystemInfo;
using Windows.Devices.Radios;

namespace iTask.TopBar.Flyouts;

public partial class BluetoothFlyout : UserControl, IFlyoutContent
{
    private readonly BluetoothService _bluetooth;
    private CancellationTokenSource? _lifetime;
    private bool _busy;
    private RadioState? _state;

    public BluetoothFlyout(BluetoothService bluetooth)
    {
        _bluetooth = bluetooth;
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            _lifetime = new CancellationTokenSource();
            var cancellation = _lifetime.Token;
            SetBusy(true);
            await RefreshAsync(cancellation);
            if (!cancellation.IsCancellationRequested)
                SetBusy(false);
        };
        Unloaded += (_, _) =>
        {
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
        };
    }

    public event EventHandler? CloseRequested;
    public event EventHandler? ContentChanged;

    private async Task RefreshAsync(CancellationToken cancellation)
    {
        var state = await _bluetooth.GetRadioStateAsync();
        if (cancellation.IsCancellationRequested)
            return;

        _state = state;
        StatusText.Text = state switch
        {
            RadioState.On => "On",
            RadioState.Off => "Off",
            RadioState.Disabled => "Disabled by Windows",
            _ => "Bluetooth radio unavailable",
        };
        RadioSwitch.IsChecked = state == RadioState.On;
        DevicesSection.Visibility = state == RadioState.On ? Visibility.Visible : Visibility.Collapsed;
        SetBusy(_busy);
        if (state == RadioState.On)
        {
            PairedMessage.Text = "Checking paired devices…";
            ContentChanged?.Invoke(this, EventArgs.Empty);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var paired = await _bluetooth.FindDevicesAsync(paired: true, timeout.Token);
                if (cancellation.IsCancellationRequested)
                    return;
                PairedDevices.ItemsSource = paired;
                PairedMessage.Text = paired switch
                {
                    null => "Couldn't list paired devices.",
                    { Count: 0 } => "No paired devices",
                    _ => "",
                };
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { PairedMessage.Text = "Couldn't list paired devices."; }
        }
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        RadioSwitch.IsEnabled = !busy && _state is RadioState.On or RadioState.Off;
        ScanButton.IsEnabled = !busy;
        NearbyDevices.IsEnabled = !busy;
    }

    private async void RadioSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_lifetime is not { } lifetime)
            return;
        var cancellation = lifetime.Token;
        SetBusy(true);
        bool changed = await _bluetooth.SetRadioAsync(RadioSwitch.IsChecked == true);
        if (cancellation.IsCancellationRequested)
            return;
        NearbySection.Visibility = Visibility.Collapsed;
        NearbyDevices.ItemsSource = null;
        ActionMessage.Text = "";
        await RefreshAsync(cancellation);
        if (cancellation.IsCancellationRequested)
            return;
        if (!changed)
            StatusText.Text = "Windows couldn't change Bluetooth.";
        SetBusy(false);
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_lifetime is not { } lifetime)
            return;
        var cancellation = lifetime.Token;
        SetBusy(true);
        NearbySection.Visibility = Visibility.Collapsed;
        ScanLabel.Text = "Searching…";
        ActionMessage.Text = "Put the device in pairing mode.";
        ContentChanged?.Invoke(this, EventArgs.Empty);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var nearby = await _bluetooth.FindDevicesAsync(paired: false, timeout.Token);
            if (cancellation.IsCancellationRequested)
                return;
            NearbyDevices.ItemsSource = nearby;
            NearbySection.Visibility = nearby is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
            ActionMessage.Text = nearby switch
            {
                null => "Couldn't scan for Bluetooth devices.",
                { Count: 0 } => "No devices found. Put your device in pairing mode and try again.",
                _ => "",
            };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
        catch (OperationCanceledException) { ActionMessage.Text = "Device search timed out. Try again."; }

        ScanLabel.Text = "Find devices";
        SetBusy(false);
        ContentChanged?.Invoke(this, EventArgs.Empty);
        if (NearbySection.Visibility == Visibility.Visible)
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                if (IsLoaded)
                    NearbySection.BringIntoView(new Rect(0, 0, 1, 1));
            });
    }

    private async void Pair_Click(object sender, RoutedEventArgs e)
    {
        if (_lifetime is not { } lifetime || sender is not FrameworkElement { DataContext: BluetoothAccessory device })
            return;
        var cancellation = lifetime.Token;
        SetBusy(true);
        ActionMessage.Text = $"Pairing with {device.Name}… Follow any Windows prompts.";
        ContentChanged?.Invoke(this, EventArgs.Empty);
        string? error = await _bluetooth.PairAsync(device);
        if (cancellation.IsCancellationRequested)
            return;
        ActionMessage.Text = error ?? $"Paired with {device.Name}.";
        if (error is null)
        {
            NearbyDevices.ItemsSource = null;
            NearbySection.Visibility = Visibility.Collapsed;
            await RefreshAsync(cancellation);
            if (cancellation.IsCancellationRequested)
                return;
        }
        SetBusy(false);
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        ShellCommands.Launch("ms-settings:bluetooth");
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
