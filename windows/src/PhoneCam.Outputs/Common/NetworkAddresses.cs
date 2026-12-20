using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PhoneCam.Outputs.Common;

/// <summary>Adresy IPv4 tego komputera (do pokazania adresów URL wyjść w UI).</summary>
public static class NetworkAddresses
{
    /// <summary>
    /// Adresy IPv4 aktywnych interfejsów (bez loopbacka i adresów APIPA 169.254.x.x),
    /// najpierw interfejsy z bramą domyślną. Na końcu 127.0.0.1, gdy <paramref name="includeLoopback"/>.
    /// </summary>
    public static IReadOnlyList<IPAddress> GetIPv4Addresses(bool includeLoopback = true)
    {
        var withGateway = new List<IPAddress>();
        var others = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = ni.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                                   && !g.Address.Equals(IPAddress.Any));
                foreach (var ua in props.UnicastAddresses)
                {
                    var a = ua.Address;
                    if (a.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = a.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue;
                    var target = hasGateway ? withGateway : others;
                    if (!target.Contains(a)) target.Add(a);
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Brak informacji o interfejsach – zostaje sam loopback.
        }
        var result = withGateway.Concat(others).ToList();
        if (includeLoopback) result.Add(IPAddress.Loopback);
        return result;
    }
}
