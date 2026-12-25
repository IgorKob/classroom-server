using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Classroom.Agent;

public sealed record LanInterfaceFacts(
    string Name, IPAddress Address, IPAddress Mask, IPAddress Broadcast, string? MacAddress);

public static class NetworkFacts
{
    public static IReadOnlyList<LanInterfaceFacts> GetLanInterfaces()
    {
        var result = new List<LanInterfaceFacts>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;
            IPInterfaceProperties properties;
            try { properties = nic.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }
            var macBytes = nic.GetPhysicalAddress().GetAddressBytes();
            var mac = macBytes.Length == 6 ? string.Join(":", macBytes.Select(b => b.ToString("X2"))) : null;
            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null) continue;
                var address = unicast.Address.GetAddressBytes();
                var mask = unicast.IPv4Mask.GetAddressBytes();
                if (address.Length != 4 || mask.Length != 4 || mask.All(b => b == 0)) continue;
                if (address[0] == 127 || (address[0] == 169 && address[1] == 254)) continue;
                var broadcast = new byte[4];
                for (var i = 0; i < 4; i++) broadcast[i] = (byte)((address[i] & mask[i]) | ~mask[i]);
                result.Add(new LanInterfaceFacts(nic.Name, unicast.Address, unicast.IPv4Mask,
                    new IPAddress(broadcast), mac));
            }
        }
        return result;
    }

    public static string[] GetIpv4Addresses() =>
        GetLanInterfaces().Select(x => x.Address.ToString()).Distinct(StringComparer.Ordinal).ToArray();

    public static string[] GetMacAddresses() =>
        GetLanInterfaces().Select(x => x.MacAddress).Where(x => x is not null).Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}
