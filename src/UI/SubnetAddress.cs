using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AwaConnect.UI;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LanRouting(string[]? Routes=null, bool PreserveSource=false, string? Protocols=null, bool AllowInbound=false)
{
    [JsonIgnore] public int Flags => (PreserveSource ? 1 : 0) | (AllowInbound ? 2 : 0);
    [JsonIgnore] public bool Standard => Protocols is null or "standard";
    public static bool ValidProtocols(string text)
    {
        if (text is "all" or "standard") return true;
        if (text.Length is 0 or > 127) return false;
        int previous=0, count=0;
        foreach (var number in text.Split(','))
        {
            if (!byte.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out byte value)
                || value <= previous || value == 255 || value.ToString(CultureInfo.InvariantCulture) != number || ++count > 32)
                return false;
            previous=value;
        }
        return true;
    }
}

public sealed record LanUplink(string Range, string Origin, string Dev,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.Never)] string? Via);
public sealed record LanChoices(LanUplink[] Routes);

// Use the same private IPv4 prefixes and host offsets as the adapter. The
// displayed examples are computed locally. No request is sent to a LAN host.
internal static class SubnetAddress
{
    internal static bool TryPrefix(string text, out IPNetwork prefix) =>
        IPNetwork.TryParse(text, out prefix) && prefix.PrefixLength is >= 16 and <= 32 &&
        prefix.ToString() == text && prefix.BaseAddress.GetAddressBytes() is
            ([10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _]);

    private static uint Number(IPAddress ip) => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
    private static bool Overlaps(IPNetwork a, IPNetwork b) => a.Contains(b.BaseAddress) || b.Contains(a.BaseAddress);

    // Accept only a list or individual AllowedIPs lines. Never parse a whole
    // VPN file or send arbitrary pasted text to the agent.
    internal static string? ParseList(string text, out string[] values)
    {
        values = [];
        if (text.Length > 8192) return "too_many_subnets";
        var ordered = new SortedDictionary<uint, IPNetwork>();
        foreach (var line in text.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            string raw = line;
            if (line.IndexOf('=') is int eq && eq >= 0) {
                if (!line[..eq].Trim().Equals("AllowedIPs", StringComparison.OrdinalIgnoreCase)) return "invalid_subnet";
                raw = line[(eq+1)..];
            }
            foreach (string entry in raw.Split([',','，',' ','\t',';','；'],StringSplitOptions.RemoveEmptyEntries))
            {
                string cidr = entry.Contains('/') ? entry : entry + "/32";
                if (!TryPrefix(cidr, out var parsed)) return "invalid_subnet";
                uint start = Number(parsed.BaseAddress);
                if (ordered.TryGetValue(start, out var old) && old.PrefixLength!=parsed.PrefixLength) return "subnet_overlap";
                ordered[start]=parsed;
                if (ordered.Count > 64) return "too_many_subnets";
            }
        }
        if (ordered.Count==0) return "invalid_subnet";
        IPNetwork? previous=null;
        foreach (var range in ordered.Values) {
            if (previous is { } net && Overlaps(net,range)) return "subnet_overlap";
            previous=range;
        }
        values = ordered.Values.Select(n=>n.ToString()).ToArray();
        return null;
    }

    internal static bool Valid(NetworkPlan plan, IPAddress host, IPAddress client)
    {
        var net=plan.Network;
        if(net.Subnet==null)
            return plan.Alias==null && plan.Aliases is null or { Count:0 } && net.Routing==null;
        if(net.SubnetCount>64 || plan.Aliases is {Count:>63}) return false;
        if(net.Routing is { } policy && ((!policy.PreserveSource &&
            (policy.AllowInbound || !policy.Standard || net.SubnetCount==1)) ||
            !LanRouting.ValidProtocols(policy.Protocols??"standard")))return false;
        List<IPNetwork> originals=[];
        List<IPNetwork> aliases=[];
        int count=0;
        foreach(var cidr in net.Subnets()){
            if(!TryPrefix(cidr,out var prefix) || prefix.Contains(host) || prefix.Contains(client))return false;
            if(originals.Count>0 && (Number(originals[^1].BaseAddress)>=Number(prefix.BaseAddress) ||
                Overlaps(originals[^1],prefix)))return false;
            originals.Add(prefix);
            if(plan.AliasFor(cidr) is not { } value)continue;
            if(plan.Publish || net.Routing is {Standard:false} || !TryPrefix(value,out var alias) ||
                prefix.PrefixLength!=alias.PrefixLength || alias.Contains(host) || alias.Contains(client) ||
                aliases.Any(a=>Overlaps(a,alias)))return false;
            aliases.Add(alias);
            if(cidr!=net.Subnet)count++;
        }
        return count==(plan.Aliases?.Count??0) && !aliases.Any(a=>originals.Any(p=>Overlaps(a,p)));
    }

    internal static bool Disjoint(IEnumerable<NetworkPlan> links)
    {
        var items=links.ToArray();
        if(items.Sum(p=>p.Network.SubnetCount)>256)return false;
        foreach (var link in items)
        {
            foreach (var text in link.LocalSubnets()) {
                var local = IPNetwork.Parse(text);
                foreach (var other in items)
                {
                    if (other.Id == link.Id) continue;
                    if (local.Contains(IPAddress.Parse(AdapterRequest.Destination(other))) ||
                        !other.Publish && other.Network.OtherMembers().Any(m => local.Contains(IPAddress.Parse(m.V4))))
                        return false;
                    if(link.Publish && other.Publish) continue;
                    if(other.LocalSubnets().Any(range=>Overlaps(local,IPNetwork.Parse(range))))return false;
                }
            }
        }
        return true;
    }

    internal static bool ValidUplinks(IEnumerable<NetworkPlan> plans,string pin,Dictionary<string,LanUplink[]>? paths)
    {
        if(paths is not {Count:>0 and <=64})return false;
        Dictionary<string,LanUplink[]> sorted = new(StringComparer.Ordinal);
        int total=0;
        foreach(var plan in plans.Where(p=>p.Publish && p.Network.Subnet!=null).OrderBy(p=>p.Id,StringComparer.Ordinal)){
            if(!paths.TryGetValue(plan.Id,out var exits) || exits is not {Length:>0})return false;
            total+=exits.Length;
            if(total>256)return false;
            int index=0;
            foreach(var text in plan.Network.Subnets()){
                var network=IPNetwork.Parse(text);
                long next=Number(network.BaseAddress), end=next+(1L<<(32-network.PrefixLength));
                while(next<end){
                    if(index>=exits.Length || exits[index++] is not { } hop || !TryPrefix(hop.Range,out var range) ||
                        Number(range.BaseAddress)!=next || !IPNetwork.TryParse(hop.Origin,out var origin) ||
                        origin.BaseAddress.GetAddressBytes().Length!=4 || origin.PrefixLength<1 || origin.PrefixLength>range.PrefixLength ||
                        !origin.Contains(range.BaseAddress) || hop.Dev is not { Length:>0 and <16 } ||
                        hop.Dev.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('_' or '-' or '.')) ||
                        hop.Via!=null && (!TryPrefix(hop.Via+"/32",out var via) || network.Contains(via.BaseAddress)))return false;
                    next+=1L<<(32-range.PrefixLength);
                }
                if(next!=end)return false;
            }
            if(index!=exits.Length)return false;
            sorted.Add(plan.Id,exits);
        }
        if(sorted.Count!=paths.Count)return false;
        var encoded=JsonSerializer.SerializeToUtf8Bytes(sorted,AgentJson.Default.UplinkTable);
        return Convert.ToHexStringLower(SHA256.HashData(encoded))==pin;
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
