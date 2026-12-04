using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TidyWindow.Next.Core;

/// <param name="Kind">"Wi-Fi", "Ethernet", "Mobile broadband" or "Other".</param>
/// <param name="SpeedBitsPerSecond">The link speed the adapter reports. 0 when it does not say.</param>
/// <param name="IsVirtual">A virtual switch, VPN or tunnel adapter rather than the PC's own network hardware.</param>
public sealed record NetworkAdapterInfo(string Name, string Description, string Kind, long SpeedBitsPerSecond, IReadOnlyList<string> IPv4, IReadOnlyList<string> IPv6,
    IReadOnlyList<string> Gateways, IReadOnlyList<string> Dns, string Mac, bool IsVirtual)
{
    public string Speed => HealthFormat.LinkSpeed(SpeedBitsPerSecond);

    public bool HasGateway => Gateways.Count > 0;

    /// <summary>"Wi-Fi · 866 Mbps · 192.168.1.42"</summary>
    public string Line => HealthFormat.Join(Kind, Speed, IPv4.FirstOrDefault());
}

public sealed record NetworkInfo(IReadOnlyList<NetworkAdapterInfo> Adapters)
{
    /// <summary>The connection Windows uses to reach the internet: the one with a gateway, real hardware first.</summary>
    public NetworkAdapterInfo? Primary => Adapters.OrderBy(x => x.IsVirtual).ThenByDescending(x => x.HasGateway).ThenByDescending(x => x.SpeedBitsPerSecond).FirstOrDefault();
}

/// <summary>Reads the network adapters that are connected, with <see cref="NetworkInterface"/>. Nothing is changed and nothing is sent anywhere.</summary>
public static class NetworkInfoReader
{
    public static NetworkInfo Read() => Build(NetworkInterface.GetAllNetworkInterfaces().Select(Describe).OfType<NetworkAdapterInfo>().ToList());

    /// <summary>Keeps the real adapters, and the virtual ones only when there is nothing real (a virtual machine's only adapter is virtual).</summary>
    internal static NetworkInfo Build(IReadOnlyList<NetworkAdapterInfo> connected)
    {
        var real = connected.Where(x => !x.IsVirtual).ToList();
        return new(real.Count > 0 ? real : connected);
    }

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
            return new(adapter.Name, HealthFormat.Clean(adapter.Description), KindOf(adapter.NetworkInterfaceType), adapter.Speed, v4, v6, gateways, dns, HealthFormat.Mac(adapter.GetPhysicalAddress().GetAddressBytes()),
                IsVirtualAdapter(adapter.Name, adapter.Description));
        }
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
