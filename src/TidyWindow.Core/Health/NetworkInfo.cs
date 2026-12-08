using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>The Wi-Fi network an adapter is joined to, as Windows' WLAN service reports it.</summary>
/// <param name="SignalPercent">0 to 100. 0 when not reported.</param>
/// <param name="Standard">"Wi-Fi 6", "Wi-Fi 5" and so on. "" when not reported.</param>
/// <param name="Band">"2.4 GHz", "5 GHz" or "6 GHz". "" when not reported.</param>
/// <param name="Channel">0 when not reported.</param>
/// <param name="Security">"WPA2-Personal", "WPA3-Personal" and so on. "" when not reported.</param>
public sealed record WifiInfo(string Ssid, int SignalPercent, string Standard, string Band, int Channel, string Security)
{
    /// <summary>"88% (Excellent)". "" when the signal is not reported.</summary>
    public string SignalText => SignalPercent <= 0 ? "" : $"{SignalPercent}% ({(SignalPercent >= 80 ? "Excellent" : SignalPercent >= 60 ? "Good" : SignalPercent >= 40 ? "Fair" : "Weak")})";

    /// <summary>"5 GHz (Channel 149)", or whichever part is known.</summary>
    public string BandText => Band.Length == 0 ? "" : Channel > 0 ? $"{Band} (Channel {Channel})" : Band;
}

/// <param name="Kind">"Wi-Fi", "Ethernet", "Mobile broadband" or "Other".</param>
/// <param name="SpeedBitsPerSecond">The link speed the adapter reports. 0 when it does not say.</param>
/// <param name="IsVirtual">A virtual switch, VPN or tunnel adapter rather than the PC's own network hardware.</param>
public sealed record NetworkAdapterInfo(string Name, string Description, string Kind, long SpeedBitsPerSecond, IReadOnlyList<string> IPv4, IReadOnlyList<string> IPv6,
    IReadOnlyList<string> Gateways, IReadOnlyList<string> Dns, string Mac, bool IsVirtual)
{
    /// <summary>The Wi-Fi network, for a Wi-Fi adapter that is joined to one. Null otherwise.</summary>
    public WifiInfo? Wifi { get; init; }

    /// <summary>The adapter's interface GUID, which the live sampler uses to find it again without listing every adapter. "" when not known.</summary>
    public string Id { get; init; } = "";

    /// <summary>How fast data is arriving over this adapter now, from the live sampler. Null until it has been measured, and when its details are not open.</summary>
    public double? DownloadBitsPerSecond { get; init; }

    /// <summary>How fast data is leaving over this adapter now. See <see cref="DownloadBitsPerSecond"/>.</summary>
    public double? UploadBitsPerSecond { get; init; }

    /// <summary>True when the address comes from the router (DHCP), false when it was typed in. Null when Windows does not say.</summary>
    public bool? DhcpEnabled { get; init; }

    /// <summary>"Automatic (DHCP)" or "Static". "" when not reported.</summary>
    public string IpAssignment => DhcpEnabled switch { true => "Automatic (DHCP)", false => "Static", null => "" };

    public string Speed => HealthFormat.LinkSpeed(SpeedBitsPerSecond);

    public bool HasGateway => Gateways.Count > 0;

    /// <summary>"Wi-Fi · 866 Mbps · 192.168.1.42"</summary>
    public string Line => HealthFormat.Join(Kind, Speed, IPv4.FirstOrDefault());
}

public sealed record NetworkInfo(IReadOnlyList<NetworkAdapterInfo> Adapters)
{
    /// <summary>The VPNs that are connected now, by adapter name. They are not in <see cref="Adapters"/> when real hardware is.</summary>
    public IReadOnlyList<string> ActiveVpns { get; init; } = [];

    /// <summary>The connection Windows uses to reach the internet: the one with a gateway, real hardware first.</summary>
    public NetworkAdapterInfo? Primary => Adapters.OrderBy(x => x.IsVirtual).ThenByDescending(x => x.HasGateway).ThenByDescending(x => x.SpeedBitsPerSecond).FirstOrDefault();
}

/// <summary>Reads the network adapters that are connected, with <see cref="NetworkInterface"/>. Nothing is changed and nothing is sent anywhere.</summary>
public static class NetworkInfoReader
{
    public static NetworkInfo Read()
    {
        var interfaces = NetworkInterface.GetAllNetworkInterfaces();
        return Build(interfaces.Select(Describe).OfType<NetworkAdapterInfo>().ToList(), ActiveVpnNames(interfaces));
    }

    /// <summary>Keeps the real adapters, and the virtual ones only when there is nothing real (a virtual machine's only adapter is virtual).</summary>
    internal static NetworkInfo Build(IReadOnlyList<NetworkAdapterInfo> connected, IReadOnlyList<string>? vpns = null)
    {
        var real = connected.Where(x => !x.IsVirtual).ToList();
        return new(real.Count > 0 ? real : connected) { ActiveVpns = vpns ?? [] };
    }

    private static List<string> ActiveVpnNames(IEnumerable<NetworkInterface> interfaces)
    {
        var found = new List<(string Name, string Description)>();
        foreach (var adapter in interfaces)
        {
            try
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                // A tunnel that is up but has no address of its own is not carrying anything.
                if (!adapter.GetIPProperties().UnicastAddresses.Any(x => !IPAddress.IsLoopback(x.Address) && !x.Address.IsIPv6LinkLocal && !IsLinkLocalV4(x.Address))) continue;
                found.Add((adapter.Name, HealthFormat.Clean(adapter.Description)));
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException) { }
        }
        return VpnNames(found);
    }

    private static readonly string[] VpnMarks =
    [
        "vpn", "wireguard", "tailscale", "zerotier", "openvpn", "wintun", "tap-", "tap windows", "nordlynx", "proton", "mullvad", "anyconnect", "globalprotect"
    ];

    /// <summary>The adapters among these that are VPNs, by name. Virtual switches (Hyper-V, WSL, Docker, VMware, VirtualBox) and Bluetooth are not VPNs.</summary>
    internal static List<string> VpnNames(IEnumerable<(string Name, string Description)> connected) =>
        connected.Where(x => VpnMarks.Any(m => (x.Name + " " + x.Description).Contains(m, StringComparison.OrdinalIgnoreCase)))
            .Select(x => x.Name).Where(x => x.Length > 0).Distinct().ToList();

    private static NetworkAdapterInfo? Describe(NetworkInterface adapter)
    {
        try
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) return null;
            var properties = adapter.GetIPProperties();
            var addresses = properties.UnicastAddresses.Select(x => x.Address).ToList();
            var v4 = addresses.Where(x => x.AddressFamily == AddressFamily.InterNetwork && !IsLinkLocalV4(x)).Select(x => x.ToString()).ToList();
            var v6 = addresses.Where(x => x.AddressFamily == AddressFamily.InterNetworkV6).OrderBy(x => x.IsIPv6LinkLocal).Select(Ipv6Text).ToList();
            // An adapter that is up but has no address is not connected to anything.
            if (v4.Count == 0 && v6.Count == 0) return null;
            var gateways = properties.GatewayAddresses.Select(x => x.Address).Where(x => !IPAddress.IsLoopback(x) && !x.Equals(IPAddress.Any) && !x.Equals(IPAddress.IPv6Any)).Select(PlainText).ToList();
            var dns = properties.DnsAddresses.Select(PlainText).Distinct().ToList();
            var kind = KindOf(adapter.NetworkInterfaceType);
            return new(adapter.Name, HealthFormat.Clean(adapter.Description), kind, adapter.Speed, v4, v6, gateways, dns, HealthFormat.Mac(adapter.GetPhysicalAddress().GetAddressBytes()),
                IsVirtualAdapter(adapter.Name, adapter.Description))
            {
                Id = adapter.Id,
                DhcpEnabled = Dhcp(properties),
                Wifi = kind == "Wi-Fi" && OperatingSystem.IsWindows() && Guid.TryParse(adapter.Id, out var id) ? WifiReader.Read(id) : null
            };
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException) { return null; }
    }

    /// <summary>An adapter with no IPv4 at all (IPv6 only) has no IPv4 settings to ask, which Windows says by throwing.</summary>
    private static bool? Dhcp(IPInterfaceProperties properties)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return properties.GetIPv4Properties()?.IsDhcpEnabled; }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException) { return null; }
    }

    /// <summary>An address without the "%14" zone number Windows adds to the ones that only work on one link.</summary>
    private static string PlainText(IPAddress address) => address.ToString().Split('%')[0];

    private static bool IsLinkLocalV4(IPAddress address) { var b = address.GetAddressBytes(); return b.Length == 4 && b[0] == 169 && b[1] == 254; }

    private static string Ipv6Text(IPAddress address) => address.IsIPv6LinkLocal ? PlainText(address) + " (this network only)" : PlainText(address);

    internal static string KindOf(NetworkInterfaceType type) => type switch
    {
        NetworkInterfaceType.Wireless80211 => "Wi-Fi",
        NetworkInterfaceType.Ethernet or NetworkInterfaceType.Ethernet3Megabit or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.GigabitEthernet => "Ethernet",
        NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 or NetworkInterfaceType.Wman => "Mobile broadband",
        _ => "Other"
    };

    private static readonly string[] VirtualMarks =
    [
        "virtual", "vethernet", "hyper-v", "vmware", "virtualbox", "wsl", "tap-", "tap windows", "wintun", "wireguard", "openvpn", "vpn", "tailscale", "zerotier", "bluetooth", "loopback", "pseudo", "npcap", "docker"
    ];

    /// <summary>A virtual switch, a VPN or a Bluetooth link. The names are what the adapters call themselves, so a new product is a new word here.</summary>
    internal static bool IsVirtualAdapter(string name, string description)
    {
        var text = name + " " + description;
        return VirtualMarks.Any(x => text.Contains(x, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Asks the WLAN service (the one the Wi-Fi icon in the taskbar asks) which network an adapter is on, how strong it is and which standard and band it uses.
/// It only reads, needs no administrator permission, and gives nothing at all on a PC without Wi-Fi.
/// </summary>
internal static class WifiReader
{
    private const uint ErrorSuccess = 0;
    private const int OpcodeCurrentConnection = 7;

    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr client);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr client, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanQueryInterface(IntPtr client, ref Guid interfaceGuid, int opcode, IntPtr reserved, out uint dataSize, out IntPtr data, IntPtr opcodeValueType);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanGetNetworkBssList(IntPtr client, ref Guid interfaceGuid, IntPtr ssid, int bssType, [MarshalAs(UnmanagedType.Bool)] bool securityEnabled, IntPtr reserved, out IntPtr list);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr memory);

    /// <summary>The network the Wi-Fi adapter with this interface GUID is joined to. Null when it is not joined, or Windows would not say.</summary>
    public static WifiInfo? Read(Guid adapter)
    {
        var client = IntPtr.Zero;
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out client) != ErrorSuccess || client == IntPtr.Zero) return null;
            var connection = Copy(WlanQueryInterface(client, ref adapter, OpcodeCurrentConnection, IntPtr.Zero, out var size, out var data, IntPtr.Zero), data, size, 1024);
            if (connection is null) return null;

            // The connection says which access point (BSSID) the PC is on; the access points' own list says what frequency each one uses.
            byte[]? bssList = null;
            if (connection.Length >= ConnectionSize)
            {
                var result = WlanGetNetworkBssList(client, ref adapter, IntPtr.Zero, 3, false, IntPtr.Zero, out var list);
                bssList = Copy(result, list, uint.MaxValue, 8 * 1024 * 1024);
            }
            return ParseConnection(connection, bssList);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentException or OverflowException) { return null; }
        finally { if (client != IntPtr.Zero) WlanCloseHandle(client, IntPtr.Zero); }
    }

    /// <summary>
    /// Only the signal strength of the network the adapter is joined to: one question to the WLAN service, with no scan for networks and no list of access points.
    /// Null when the adapter is not joined, or Windows would not say.
    /// </summary>
    public static int? ReadSignal(Guid adapter)
    {
        var client = IntPtr.Zero;
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out client) != ErrorSuccess || client == IntPtr.Zero) return null;
            var connection = Copy(WlanQueryInterface(client, ref adapter, OpcodeCurrentConnection, IntPtr.Zero, out var size, out var data, IntPtr.Zero), data, size, 1024);
            return connection is null ? null : SignalOf(connection);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentException or OverflowException) { return null; }
        finally { if (client != IntPtr.Zero) WlanCloseHandle(client, IntPtr.Zero); }
    }

    /// <summary>The signal quality (0 to 100) in a WLAN_CONNECTION_ATTRIBUTES. Null when the adapter is not connected or the block is too short.</summary>
    internal static int? SignalOf(ReadOnlySpan<byte> connection) =>
        connection.Length >= ConnectionSize && BinaryPrimitives.ReadInt32LittleEndian(connection) == 1 ? (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(connection[576..]), 100) : null;

    /// <summary>Copies a block the WLAN service allocated into managed memory and frees it. For a BSS list the first DWORD is its total size.</summary>
    private static byte[]? Copy(uint result, IntPtr data, uint size, int limit)
    {
        if (data == IntPtr.Zero) return null;
        try
        {
            if (result != ErrorSuccess) return null;
            var length = size == uint.MaxValue ? (uint)Marshal.ReadInt32(data) : size;
            if (length < 8 || length > limit) return null;
            var bytes = new byte[length];
            Marshal.Copy(data, bytes, 0, (int)length);
            return bytes;
        }
        finally { WlanFreeMemory(data); }
    }

    // WLAN_CONNECTION_ATTRIBUTES: the state and mode (4 bytes each), the profile name (256 characters), then the association (the network's name at 520, its access
    // point's address at 560, the PHY type at 568, the signal quality at 576) and the security (the authentication algorithm at 596).
    private const int ConnectionSize = 604;
    private const int BssEntryStart = 8, BssEntrySize = 360;

    /// <summary>Reads WLAN_CONNECTION_ATTRIBUTES, and WLAN_BSS_LIST when there is one. Null when the adapter is not connected.</summary>
    internal static WifiInfo? ParseConnection(ReadOnlySpan<byte> connection, ReadOnlySpan<byte> bssList)
    {
        if (connection.Length < ConnectionSize) return null;
        // 1 is wlan_interface_state_connected.
        if (BinaryPrimitives.ReadInt32LittleEndian(connection) != 1) return null;

        var ssidLength = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(connection[520..]), 32);
        // A network's name is shown as it is: even "0000" can be what someone called theirs.
        var ssid = Encoding.UTF8.GetString(connection.Slice(524, ssidLength)).Trim('\0', ' ');
        var phy = BinaryPrimitives.ReadUInt32LittleEndian(connection[568..]);
        var signal = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(connection[576..]), 100);
        var auth = BinaryPrimitives.ReadUInt32LittleEndian(connection[596..]);

        var kilohertz = FrequencyOf(bssList, connection.Slice(560, 6));
        var band = BandName(kilohertz);
        return new(ssid, signal, StandardName(phy, band), band, ChannelOf(kilohertz), AuthName(auth));
    }

    /// <summary>The centre frequency in kilohertz of the access point with this address, from a WLAN_BSS_LIST. 0 when it is not in the list.</summary>
    internal static uint FrequencyOf(ReadOnlySpan<byte> list, ReadOnlySpan<byte> bssid)
    {
        if (list.Length < BssEntryStart) return 0;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(list[4..]);
        for (var i = 0; i < count; i++)
        {
            var start = BssEntryStart + i * BssEntrySize;
            if (start + BssEntrySize > list.Length) break;
            var entry = list.Slice(start, BssEntrySize);
            // The access point's address is at 40 and its centre frequency at 92.
            if (entry.Slice(40, 6).SequenceEqual(bssid)) return BinaryPrimitives.ReadUInt32LittleEndian(entry[92..]);
        }
        return 0;
    }

    internal static string BandName(uint kilohertz) => kilohertz switch
    {
        >= 2_300_000 and < 2_600_000 => "2.4 GHz",
        >= 4_900_000 and < 5_925_000 => "5 GHz",
        >= 5_925_000 and <= 7_125_000 => "6 GHz",
        _ => ""
    };

    internal static int ChannelOf(uint kilohertz)
    {
        var mhz = (int)(kilohertz / 1000);
        return BandName(kilohertz) switch
        {
            "2.4 GHz" => mhz == 2484 ? 14 : (mhz - 2407) / 5,
            "5 GHz" => (mhz - 5000) / 5,
            "6 GHz" => mhz == 5935 ? 2 : (mhz - 5950) / 5,
            _ => 0
        };
    }

    /// <summary>DOT11_PHY_TYPE in the names people know. Wi-Fi 6 on the 6 GHz band is called Wi-Fi 6E.</summary>
    internal static string StandardName(uint phyType, string band) => phyType switch
    {
        4 => "802.11a",
        5 => "802.11b",
        6 => "802.11g",
        7 => "Wi-Fi 4",
        8 => "Wi-Fi 5",
        9 => "802.11ad",
        10 => band == "6 GHz" ? "Wi-Fi 6E" : "Wi-Fi 6",
        11 => "Wi-Fi 7",
        _ => ""
    };

    /// <summary>DOT11_AUTH_ALGORITHM. WPA3-Enterprise 192-bit is 8 and plain WPA3-Enterprise is 11, as in the Windows SDK's wlantypes.h.</summary>
    internal static string AuthName(uint algorithm) => algorithm switch
    {
        1 => "Open",
        2 => "Shared",
        3 => "WPA-Enterprise",
        4 => "WPA-Personal",
        6 => "WPA2-Enterprise",
        7 => "WPA2-Personal",
        8 => "WPA3-Enterprise 192-bit",
        9 => "WPA3-Personal",
        10 => "OWE",
        11 => "WPA3-Enterprise",
        _ => ""
    };
}
