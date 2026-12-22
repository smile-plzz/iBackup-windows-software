namespace iBackup.Core.Services;

using System.Net.NetworkInformation;
using System.Net.Sockets;

/// <summary>
/// Finds the address that other devices on the home network can reach.
/// </summary>
public static class LocalNetwork
{
    /// <summary>
    /// Returns the best local IPv4 address, or null when the PC is offline.
    /// </summary>
    public static string? FindAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up
                    && adapter.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .SelectMany(adapter =>
                {
                    var properties = adapter.GetIPProperties();
                    return properties.UnicastAddresses
                        .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(address => (Address: address.Address.ToString(), Score: Score(adapter, properties)));
                })
                .Where(candidate => !candidate.Address.StartsWith("169.254.", StringComparison.Ordinal))
                .OrderByDescending(candidate => candidate.Score)
                .Select(candidate => candidate.Address)
                .FirstOrDefault();
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    private static int Score(NetworkInterface adapter, IPInterfaceProperties properties)
    {
        int score = 0;

        // Virtual switches and most VPN adapters have no default gateway.
        if (properties.GatewayAddresses.Any(gateway =>
            gateway.Address.AddressFamily == AddressFamily.InterNetwork && gateway.Address.ToString() != "0.0.0.0"))
        {
            score += 10;
        }

        if (adapter.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)
        {
            score += 2;
        }

        string description = adapter.Description + " " + adapter.Name;
        string[] virtualHints = ["virtual", "vethernet", "hyper-v", "wsl", "vpn", "tap-", "wireguard"];
        if (virtualHints.Any(hint => description.Contains(hint, StringComparison.OrdinalIgnoreCase)))
        {
            score -= 8;
        }

        return score;
    }
}
