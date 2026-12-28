using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using iTask.Utilities;
using Windows.Devices.Radios;

namespace iTask.SystemInfo;

public sealed record WifiNetwork(string Ssid, string SsidHex, Guid InterfaceId, string? ProfileName,
    int SignalQuality, bool IsSecure, bool IsConnected, bool IsConnectable, int BssType, int Authentication, int Cipher)
{
    public bool HasProfile => ProfileName is not null;
    public bool NeedsPassword => !HasProfile && Authentication is 4 or 7 or 9;
    public string SecurityLabel => Authentication switch
    {
        1 when !IsSecure => "Open",
        4 => "WPA Personal",
        7 => "WPA2 Personal",
        9 => "WPA3 Personal",
        10 => "Enhanced Open",
        _ => "Secured",
    };
    /// <summary>0–4, the same scale as the top bar icon.</summary>
    public int Bars => SignalQuality >= 80 ? 4 : SignalQuality >= 55 ? 3 : SignalQuality >= 30 ? 2 : SignalQuality > 5 ? 1 : 0;
}

public sealed record WifiScanResult(IReadOnlyList<WifiNetwork> Networks, string? Unavailable, bool NeedsLocationAccess = false);

/// <summary>
/// Wi-Fi networks (native WLAN API) and the Wi-Fi radio switch (Windows.Devices.Radios).
/// Listing networks can require location permission on newer Windows 11 builds; when it's denied
/// the result says so rather than failing silently.
/// </summary>
public sealed class WifiService : IDisposable
{
    private const uint AcmNotifications = 8;
    private const uint ConnectionComplete = 10;
    private const uint PerUserProfile = 2;
    private const int AccessDenied = 5;
    private const int ProfileAlreadyExists = 183;
    private const int BadProfile = 1206;
    private IntPtr _client;
    private Guid? _interface;
    private bool _connecting;

    public WifiService()
    {
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out _client) != 0)
                _client = IntPtr.Zero;
            _interface = FirstInterface();
        }
        catch (Exception ex)
        {
            Log.Warn($"WLAN API unavailable: {ex.Message}");
        }
    }

    public bool HasWifiAdapter => CurrentInterface() is not null;

    /// <summary>
    /// Looked up on each use rather than cached: adapters come and go (USB dongles, a laptop's Wi-Fi
    /// switched off in Device Manager, docking), and the lookup is cheap.
    /// </summary>
    private Guid? CurrentInterface()
    {
        if (_client == IntPtr.Zero)
            return null;
        try
        {
            return _interface = FirstInterface();
        }
        catch (Exception ex)
        {
            Log.Warn($"WLAN interface lookup failed: {ex.Message}");
            return _interface;
        }
    }

    /// <summary>Asks the adapter to rescan; results show up in <see cref="GetNetworks"/> a moment later.</summary>
    public void RequestScan()
    {
        if (_client == IntPtr.Zero || CurrentInterface() is not { } iface)
            return;
        WlanScan(_client, ref iface, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
    }

    public WifiScanResult GetNetworks()
    {
        if (_client == IntPtr.Zero || CurrentInterface() is not { } iface)
            return new WifiScanResult(Array.Empty<WifiNetwork>(), "No Wi-Fi adapter");

        int error = WlanGetAvailableNetworkList(_client, ref iface, 0, IntPtr.Zero, out var list);
        if (error == AccessDenied)
            return new WifiScanResult(Array.Empty<WifiNetwork>(), "Allow location access in Windows to list nearby networks.", NeedsLocationAccess: true);
        if (error != 0)
            return new WifiScanResult(Array.Empty<WifiNetwork>(), error == 0x10DF /* not ready */ ? "Wi-Fi is off" : $"Couldn't list networks ({error})");

        var networksBySecurity = new Dictionary<(string Ssid, int BssType, int Auth, int Cipher, bool Secure), WifiNetwork>();
        try
        {
            int count = Marshal.ReadInt32(list, 0);
            for (int i = 0; i < count; i++)
            {
                var item = list + 8 + i * 628;
                int ssidLength = Math.Clamp(Marshal.ReadInt32(item, 512), 0, 32);
                if (ssidLength == 0)
                    continue; // hidden network
                var ssidBytes = new byte[ssidLength];
                Marshal.Copy(item + 516, ssidBytes, 0, ssidLength);
                string ssid = Encoding.UTF8.GetString(ssidBytes);
                string hex = Convert.ToHexString(ssidBytes);
                string profile = Marshal.PtrToStringUni(item)!;
                int bssType = Marshal.ReadInt32(item, 548);
                bool connectable = Marshal.ReadInt32(item, 556) != 0;
                int quality = Marshal.ReadInt32(item, 604);
                bool secure = Marshal.ReadInt32(item, 608) != 0;
                int authentication = Marshal.ReadInt32(item, 612);
                int cipher = Marshal.ReadInt32(item, 616);
                uint flags = (uint)Marshal.ReadInt32(item, 620);
                bool connected = (flags & 1) != 0;       // WLAN_AVAILABLE_NETWORK_CONNECTED
                bool hasProfile = (flags & 2) != 0;      // WLAN_AVAILABLE_NETWORK_HAS_PROFILE

                var network = new WifiNetwork(ssid, hex, iface, hasProfile && profile.Length > 0 ? profile : null,
                    quality, secure, connected, connectable, bssType, authentication, cipher);
                // Keep SSIDs with different security separate so a same-name open network can't
                // replace the user's choice of a secured network.
                var key = (hex, bssType, authentication, cipher, secure);
                if (!networksBySecurity.TryGetValue(key, out var previous) ||
                    NetworkPriority(network) > NetworkPriority(previous))
                    networksBySecurity[key] = network;
            }
        }
        finally
        {
            WlanFreeMemory(list);
        }

        var networks = networksBySecurity.Values
            .OrderByDescending(n => n.IsConnected)
            .ThenByDescending(n => n.HasProfile)
            .ThenByDescending(n => n.SignalQuality)
            .ToList();
        return new WifiScanResult(networks, null);
    }

    private static int NetworkPriority(WifiNetwork network) =>
        (network.IsConnected ? 512 : 0) + (network.IsConnectable ? 256 : 0) +
        (network.HasProfile ? 128 : 0) + network.SignalQuality;

    public static string? GetJoinRestriction(WifiNetwork network)
    {
        if (network.HasProfile)
            return null;
        if (!network.IsConnectable)
            return "Windows reports that this network is unavailable.";
        return ProfileSecurity(network) is null
            ? "Set up this network in Windows Wi-Fi settings first."
            : null;
    }

    /// <summary>Joins a network and returns a user-facing error, or null after Windows confirms the connection.</summary>
    public async Task<string?> ConnectAsync(WifiNetwork network, string? password)
    {
        if (_connecting)
            return "A Wi-Fi connection is already in progress.";
        if (GetJoinRestriction(network) is { } restriction)
            return restriction;

        // Give the operation its own handle. Closing the app's scan handle cannot race its callback.
        int error = WlanOpenHandle(2, IntPtr.Zero, out _, out var client);
        if (error != 0)
            return $"Windows couldn't start the Wi-Fi connection ({error}).";

        _connecting = true;
        Guid iface = network.InterfaceId;
        string profile = network.ProfileName ?? ProfileName(network);
        bool created = false;
        bool connected = false;
        var completion = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        WlanNotificationCallback callback = (ref WLAN_NOTIFICATION_DATA data, IntPtr _) =>
        {
            // WLAN_CONNECTION_NOTIFICATION_DATA starts with the mode, the 256-character profile
            // name, DOT11_SSID, BSS type and security flag, followed by the reason code.
            const int ReasonOffset = 560;
            if (data.Source == AcmNotifications && data.Code == ConnectionComplete && data.InterfaceId == iface &&
                data.Data != IntPtr.Zero && data.DataSize >= ReasonOffset + sizeof(uint) &&
                string.Equals(ReadProfileName(data.Data + 4), profile, StringComparison.Ordinal))
                completion.TrySetResult((uint)Marshal.ReadInt32(data.Data, ReasonOffset));
        };
        try
        {
            if (!network.HasProfile)
            {
                string? profileError = AddProfile(client, ref iface, network, ref profile, password);
                if (profileError is not null)
                    return profileError;
                created = true;
            }
            password = null;

            error = WlanRegisterNotification(client, AcmNotifications, false, callback, IntPtr.Zero, IntPtr.Zero, out _);
            if (error != 0)
                return $"Windows couldn't monitor the Wi-Fi connection ({error}).";

            var parameters = new WLAN_CONNECTION_PARAMETERS
            {
                wlanConnectionMode = 0, // wlan_connection_mode_profile
                strProfile = profile,
                dot11BssType = network.BssType,
            };
            error = WlanConnect(client, ref iface, ref parameters, IntPtr.Zero);
            if (error != 0)
                return error == AccessDenied ? "Windows denied access to this Wi-Fi connection."
                    : $"Windows couldn't start the Wi-Fi connection ({error}).";

            uint reason = await completion.Task.WaitAsync(TimeSpan.FromSeconds(25));
            connected = reason == 0;
            return connected ? null : DescribeReason(reason, "Windows couldn't connect to this network.");
        }
        catch (TimeoutException)
        {
            connected = IsCurrentProfile(client, ref iface, profile);
            return connected ? null : "The connection timed out. Check that the network is in range and try again.";
        }
        finally
        {
            if (created && !connected)
            {
                int cleanupError = WlanDeleteProfile(client, ref iface, profile, IntPtr.Zero);
                if (cleanupError != 0)
                    Log.Warn($"Wi-Fi profile cleanup failed ({cleanupError}).");
            }
            WlanCloseHandle(client, IntPtr.Zero);
            GC.KeepAlive(callback);
            _connecting = false;
        }
    }

    private static (string Auth, string Encryption)? ProfileSecurity(WifiNetwork network) =>
        (network.BssType, network.Authentication, network.Cipher, network.IsSecure) switch
        {
            (1, 1, 0, false) => ("open", "none"),
            (1, 4, 2, true) => ("WPAPSK", "TKIP"),
            (1, 4, 4, true) => ("WPAPSK", "AES"),
            (1, 7, 2, true) => ("WPA2PSK", "TKIP"),
            (1, 7, 4, true) => ("WPA2PSK", "AES"),
            (1, 9, 4, true) => ("WPA3SAE", "AES"),
            (1, 10, 4, _) => ("OWE", "AES"),
            _ => null,
        };

    private static string ProfileName(WifiNetwork network)
    {
        // The display name may include bytes that cannot be represented in XML. The SSID in the
        // profile always uses the original hex bytes, regardless of the name shown in Windows.
        try { return XmlConvert.VerifyXmlChars(network.Ssid); }
        catch (XmlException) { return $"Wi-Fi {network.SsidHex}"; }
    }

    private static string? AddProfile(IntPtr client, ref Guid iface, WifiNetwork network, ref string profile, string? password)
    {
        bool rawKey = network.Authentication is 4 or 7 && password?.Length == 64 && password.All(Uri.IsHexDigit);
        if (network.NeedsPassword && !rawKey &&
            (password is null || password.Length is < 8 or > 63 || password.Any(c => c is < ' ' or > '~')))
            return network.Authentication == 9 ? "Enter a password of 8–63 printable ASCII characters."
                : "Enter an 8–63 character ASCII password or a 64-digit hexadecimal key.";

        int error = SetProfile(client, ref iface, network, profile, password, rawKey, out uint reason);
        if (error == ProfileAlreadyExists)
        {
            // A different network can have the same human-readable SSID. Leave its profile intact.
            profile = $"{profile} ({Guid.NewGuid():N})";
            error = SetProfile(client, ref iface, network, profile, password, rawKey, out reason);
        }

        return error switch
        {
            0 => null,
            AccessDenied => "Windows didn't allow iTask to save this Wi-Fi profile.",
            BadProfile => DescribeReason(reason, "Windows rejected the Wi-Fi profile."),
            _ => $"Windows couldn't save the Wi-Fi profile ({error}).",
        };
    }

    private static int SetProfile(IntPtr client, ref Guid iface, WifiNetwork network, string profile, string? password,
        bool rawKey, out uint reason)
    {
        // Windows saves and protects the key. iTask passes the XML in memory and never writes or logs it.
        return WlanSetProfile(client, ref iface, PerUserProfile, CreateProfileXml(network, profile, password, rawKey),
            IntPtr.Zero, false, IntPtr.Zero, out reason);
    }

    private static string CreateProfileXml(WifiNetwork network, string profile, string? password, bool rawKey)
    {
        var (authentication, encryption) = ProfileSecurity(network)!.Value;
        XNamespace ns = "http://www.microsoft.com/networking/WLAN/profile/v1";
        var xml = new XElement(ns + "WLANProfile",
            new XElement(ns + "name", profile),
            new XElement(ns + "SSIDConfig", new XElement(ns + "SSID", new XElement(ns + "hex", network.SsidHex))),
            new XElement(ns + "connectionType", "ESS"),
            new XElement(ns + "connectionMode", "manual"),
            new XElement(ns + "MSM", new XElement(ns + "security",
                new XElement(ns + "authEncryption",
                    new XElement(ns + "authentication", authentication),
                    new XElement(ns + "encryption", encryption),
                    new XElement(ns + "useOneX", false)),
                network.NeedsPassword ? new XElement(ns + "sharedKey",
                    new XElement(ns + "keyType", rawKey ? "networkKey" : "passPhrase"),
                    new XElement(ns + "protected", false),
                    new XElement(ns + "keyMaterial", password)) : null)));

        return xml.ToString(SaveOptions.DisableFormatting);
    }

    private static string ReadProfileName(IntPtr address)
    {
        string value = Marshal.PtrToStringUni(address, 256)!;
        int terminator = value.IndexOf('\0');
        return terminator >= 0 ? value[..terminator] : value;
    }

    private static string DescribeReason(uint reason, string fallback)
    {
        var text = new StringBuilder(512);
        return reason != 0 && WlanReasonCodeToString(reason, (uint)text.Capacity, text, IntPtr.Zero) == 0 && text.Length > 0
            ? text.ToString().Trim()
            : fallback;
    }

    private static bool IsCurrentProfile(IntPtr client, ref Guid iface, string profile)
    {
        const int CurrentConnection = 7;
        if (WlanQueryInterface(client, ref iface, CurrentConnection, IntPtr.Zero, out uint size, out var data, IntPtr.Zero) != 0)
            return false;
        try
        {
            const int Connected = 1;
            // WLAN_CONNECTION_ATTRIBUTES begins with the state and connection mode, then the profile name.
            return size >= 520 && Marshal.ReadInt32(data) == Connected &&
                string.Equals(ReadProfileName(data + 8), profile, StringComparison.Ordinal);
        }
        finally { WlanFreeMemory(data); }
    }

    public void Disconnect()
    {
        if (_client != IntPtr.Zero && CurrentInterface() is { } iface)
            WlanDisconnect(_client, ref iface, IntPtr.Zero);
    }

    /// <summary>Wi-Fi radio state; null when it can't be determined.</summary>
    public async Task<bool?> GetRadioOnAsync()
    {
        var radio = await GetWifiRadioAsync();
        return radio is null ? null : radio.State == RadioState.On;
    }

    public async Task<bool> SetRadioAsync(bool on)
    {
        try
        {
            var radio = await GetWifiRadioAsync();
            if (radio is null)
                return false;
            var result = await radio.SetStateAsync(on ? RadioState.On : RadioState.Off);
            if (result != RadioAccessStatus.Allowed)
                Log.Warn($"Wi-Fi radio change refused: {result}");
            return result == RadioAccessStatus.Allowed;
        }
        catch (Exception ex)
        {
            Log.Warn($"Wi-Fi radio change failed: {ex.Message}");
            return false;
        }
    }

    private static async Task<Radio?> GetWifiRadioAsync()
    {
        try
        {
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed)
                return null;
            var radios = await Radio.GetRadiosAsync();
            return radios.FirstOrDefault(r => r.Kind == RadioKind.WiFi);
        }
        catch (Exception ex)
        {
            Log.Warn($"Radio API unavailable: {ex.Message}");
            return null;
        }
    }

    private Guid? FirstInterface()
    {
        if (_client == IntPtr.Zero || WlanEnumInterfaces(_client, IntPtr.Zero, out var list) != 0)
            return null;
        try
        {
            int count = Marshal.ReadInt32(list, 0);
            if (count == 0)
                return null;
            var guidBytes = new byte[16];
            Marshal.Copy(list + 8, guidBytes, 0, 16); // WLAN_INTERFACE_INFO.InterfaceGuid
            return new Guid(guidBytes);
        }
        finally
        {
            WlanFreeMemory(list);
        }
    }

    public void Dispose()
    {
        if (_client != IntPtr.Zero)
            WlanCloseHandle(_client, IntPtr.Zero);
        _client = IntPtr.Zero;
    }

    // ── WLAN API ─────────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_CONNECTION_PARAMETERS
    {
        public int wlanConnectionMode;
        [MarshalAs(UnmanagedType.LPWStr)] public string strProfile;
        public IntPtr pDot11Ssid;
        public IntPtr pDesiredBssidList;
        public int dot11BssType;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WLAN_NOTIFICATION_DATA
    {
        public uint Source;
        public uint Code;
        public Guid InterfaceId;
        public uint DataSize;
        public IntPtr Data;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void WlanNotificationCallback(ref WLAN_NOTIFICATION_DATA data, IntPtr context);

    [DllImport("wlanapi.dll")]
    private static extern int WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr clientHandle);

    [DllImport("wlanapi.dll")]
    private static extern int WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern int WlanEnumInterfaces(IntPtr clientHandle, IntPtr reserved, out IntPtr interfaceList);

    [DllImport("wlanapi.dll")]
    private static extern int WlanGetAvailableNetworkList(IntPtr clientHandle, ref Guid interfaceGuid, uint flags, IntPtr reserved, out IntPtr networkList);

    [DllImport("wlanapi.dll")]
    private static extern int WlanScan(IntPtr clientHandle, ref Guid interfaceGuid, IntPtr ssid, IntPtr ieData, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern int WlanConnect(IntPtr clientHandle, ref Guid interfaceGuid, ref WLAN_CONNECTION_PARAMETERS parameters, IntPtr reserved);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    private static extern int WlanSetProfile(IntPtr clientHandle, ref Guid interfaceGuid, uint flags, string profileXml,
        IntPtr allUserProfileSecurity, [MarshalAs(UnmanagedType.Bool)] bool overwrite, IntPtr reserved, out uint reason);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    private static extern int WlanDeleteProfile(IntPtr clientHandle, ref Guid interfaceGuid, string profileName, IntPtr reserved);
    [DllImport("wlanapi.dll")]
    private static extern int WlanRegisterNotification(IntPtr clientHandle, uint source, [MarshalAs(UnmanagedType.Bool)] bool ignoreDuplicate,
        WlanNotificationCallback callback, IntPtr context, IntPtr reserved, out uint previousSource);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    private static extern int WlanReasonCodeToString(uint reason, uint bufferSize, StringBuilder buffer, IntPtr reserved);
    [DllImport("wlanapi.dll")]
    private static extern int WlanQueryInterface(IntPtr clientHandle, ref Guid interfaceGuid, int opcode, IntPtr reserved,
        out uint dataSize, out IntPtr data, IntPtr valueType);

    [DllImport("wlanapi.dll")]
    private static extern int WlanDisconnect(IntPtr clientHandle, ref Guid interfaceGuid, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr memory);
}
