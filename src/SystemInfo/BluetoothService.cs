using iTask.Utilities;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace iTask.SystemInfo;

public sealed record BluetoothAccessory(string Name, bool IsConnected, DeviceInformation Device)
{
    public string Status => IsConnected ? "Connected" : "Paired";
}

public sealed class BluetoothService
{
    private const string IsConnected = "System.Devices.Aep.IsConnected";
    private const string DeviceAddress = "System.Devices.Aep.DeviceAddress";
    private const string ContainerId = "System.Devices.Aep.ContainerId";
    private static readonly string[] AccessoryProperties = [IsConnected, DeviceAddress, ContainerId];
    private bool _pairing;

    public async Task<RadioState?> GetRadioStateAsync()
    {
        try { return (await GetRadioAsync())?.State; }
        catch (Exception ex)
        {
            Log.Warn($"Bluetooth radio lookup failed: {ex.Message}");
            return null;
        }
    }

    public async Task<bool> SetRadioAsync(bool on)
    {
        try
        {
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed)
                return false;
            var radio = await GetRadioAsync();
            return radio is not null && await radio.SetStateAsync(on ? RadioState.On : RadioState.Off) == RadioAccessStatus.Allowed;
        }
        catch (Exception ex)
        {
            Log.Warn($"Bluetooth radio change failed: {ex.Message}");
            return false;
        }
    }

    private static async Task<Radio?> GetRadioAsync() =>
        (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);

    public async Task<IReadOnlyList<BluetoothAccessory>?> FindDevicesAsync(bool paired, CancellationToken cancellation)
    {
        try
        {
            var classic = DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(paired),
                AccessoryProperties, DeviceInformationKind.AssociationEndpoint).AsTask(cancellation);
            var lowEnergy = DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(paired),
                AccessoryProperties, DeviceInformationKind.AssociationEndpoint).AsTask(cancellation);
            var results = await Task.WhenAll(classic, lowEnergy);
            return results.SelectMany(devices => devices)
                .Where(device => paired ? device.Pairing.IsPaired : !device.Pairing.IsPaired && device.Pairing.CanPair)
                .GroupBy(AccessoryKey, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var device = group.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.Name)) ?? group.First();
                    return new BluetoothAccessory(string.IsNullOrWhiteSpace(device.Name) ? "Unnamed device" : device.Name,
                        group.Any(item => item.Properties.TryGetValue(IsConnected, out var value) && value is true), device);
                })
                .OrderByDescending(device => device.IsConnected)
                .ThenBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn($"Bluetooth device lookup failed: {ex.Message}");
            return null;
        }
    }

    private static string AccessoryKey(DeviceInformation device)
    {
        if (device.Properties.TryGetValue(ContainerId, out var container) && container is Guid id && id != Guid.Empty)
            return id.ToString();
        if (device.Properties.TryGetValue(DeviceAddress, out var address) && address is string { Length: > 0 } value)
            return value;
        return device.Id;
    }

    public async Task<string?> PairAsync(BluetoothAccessory accessory)
    {
        if (_pairing)
            return "A Bluetooth pairing is already in progress.";

        _pairing = true;
        try
        {
            var result = await accessory.Device.Pairing.PairAsync();
            return result.Status switch
            {
                DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired => null,
                DevicePairingResultStatus.PairingCanceled => "Pairing was canceled.",
                DevicePairingResultStatus.AuthenticationFailure or DevicePairingResultStatus.AuthenticationTimeout =>
                    "Pairing couldn't be confirmed. Check the device and try again.",
                DevicePairingResultStatus.NotReadyToPair => "Put the device in pairing mode and try again.",
                DevicePairingResultStatus.AccessDenied => "Windows didn't allow pairing with this device.",
                _ => "Windows couldn't pair with this device.",
            };
        }
        catch (Exception ex)
        {
            Log.Warn($"Bluetooth pairing failed: {ex.Message}");
            return "Windows couldn't pair with this device.";
        }
        finally { _pairing = false; }
    }
}
