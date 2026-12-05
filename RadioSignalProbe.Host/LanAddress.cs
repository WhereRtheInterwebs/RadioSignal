using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RadioSignalProbe.Host;

internal static class LanAddress
{
    /// <summary>
    /// This machine's LAN listener as a desktop should dial it ("ip:port"): the IPv4 address of the first wired or
    /// Wi-Fi interface that is up and has a default gateway (skips VPN, Docker and Hyper-V adapters, which have none
    /// or aren't Ethernet/Wi-Fi), or null when there is none.
    /// </summary>
    public static string? For(int port)
    {
        IPAddress? fallback = null;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet))
                continue;
            var properties = nic.GetIPProperties();
            bool hasGateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var ua in properties.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address) || IsLinkLocal(ua.Address))
                    continue;
                if (hasGateway)
                    return $"{ua.Address}:{port}";
                fallback ??= ua.Address;
            }
        }
        return fallback != null ? $"{fallback}:{port}" : null;
    }

    private static bool IsLinkLocal(IPAddress address)
    {
        byte[] b = address.GetAddressBytes();
        return b[0] == 169 && b[1] == 254;
    }
}
