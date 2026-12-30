using System.Net;

namespace AwaConnect.UI;

// Use the same private IPv4 prefixes and host offsets as the adapter. The
// displayed examples are computed locally. No request is sent to a LAN host.
internal static class SubnetAddress
{
    internal static bool TryPrefix(string text, out IPNetwork prefix) =>
        IPNetwork.TryParse(text, out prefix) && prefix.PrefixLength is >= 16 and <= 32 &&
        prefix.ToString() == text && prefix.BaseAddress.GetAddressBytes() is
            ([10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _]);

    internal static bool Disjoint(IEnumerable<NetworkPlan> links)
    {
        foreach (var link in links)
        {
            if (link.Alias == null) continue;
            var local = IPNetwork.Parse(link.Alias);
            foreach (var other in links)
            {
                if (other.Id == link.Id) continue;
                if (local.Contains(IPAddress.Parse(AdapterRequest.Destination(other))) ||
                    !other.Publish && other.Network.OtherMembers().Any(m => local.Contains(IPAddress.Parse(m.V4))))
                    return false;
                if (other.LocalSubnet is { } range)
                {
                    var prefix = IPNetwork.Parse(range);
                    if (prefix.Contains(local.BaseAddress) || local.Contains(prefix.BaseAddress)) return false;
                }
            }
        }
        return true;
    }

    private static int Suffix(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return bytes[2] * 256 + bytes[3];
    }

    private static string Address(IPNetwork network, int offset)
    {
        var bytes = network.BaseAddress.GetAddressBytes();
        bytes[2] |= (byte)(offset >> 8);
        bytes[3] |= (byte)(offset & 255);
        return new IPAddress(bytes).ToString();
    }

    internal static string? LocalIp(string subnet, string alias, string remote)
    {
        if (!TryPrefix(subnet, out var real) || !TryPrefix(alias, out var local) ||
            real.PrefixLength != local.PrefixLength ||
            !IPAddress.TryParse(remote, out var ip) || ip.ToString() != remote ||
            ip.GetAddressBytes().Length != 4 || !real.Contains(ip)) return null;
        int offset = Suffix(ip) - Suffix(real.BaseAddress);
        int last = (1 << (32 - real.PrefixLength)) - 1;
        if (real.PrefixLength < 31 && (offset == 0 || offset == last)) return null;
        return Address(local, offset);
    }

    internal static string Example(string subnet)
    {
        if (!TryPrefix(subnet, out var net)) return "";
        return Address(net, net.PrefixLength switch { <= 27 => 20, <= 30 => 2, _ => 0 });
    }

    internal static string Display(string subnet) =>
        subnet.EndsWith("/32", StringComparison.Ordinal) ? subnet[..^3] : subnet;
}
