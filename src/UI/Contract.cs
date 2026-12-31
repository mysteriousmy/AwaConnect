using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AwaConnect.UI;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Invitation(int Version, string Endpoint, string Root, string Token, long Expires)
{
    internal static (Invitation Ticket, string Fingerprint) Preview(string text)
    {
        if (text.Length > 8192) throw new FormatException();
        var data = JsonSerializer.Deserialize(text.Trim(), AgentJson.Default.Invitation);
        if (data is not { Version: 1, Root.Length: > 0, Expires: > 0 and <= 253402300799 } ||
            !WireFormat.IsHex(data.Token, 64) || WireFormat.Origin(data.Endpoint) is null)
            throw new FormatException();
        var certificate = Convert.FromBase64String(data.Root);
        if (Convert.ToBase64String(certificate) != data.Root) throw new FormatException();
        return (data, Convert.ToHexStringLower(SHA256.HashData(certificate)));
    }
}
public sealed record Ipc(string Address, string Token, int Pid, string? Pipe = null);
public sealed record Instance(string Endpoint, long Expires)
{
    [JsonPropertyName("instance")] public string Fingerprint { get; init; } = "";
}
public sealed record CatalogNotice(string Id,string Change);
public readonly record struct PeerTraffic(long Sent,long Received);
public sealed record PeerContact(long At,string Path,string Carrier,bool QuicOpen,string? Failure=null,
    bool Interrupted=false,CatalogNotice? Catalog=null,bool RelayVerified=false,PeerTraffic? Traffic=null);
public sealed record Device(string Id, string Name, bool Online, bool Trusted, bool Approved, long? LastSeen,
    bool Offline=false,PeerContact? Contact=null,long? PairUntil=null);
internal readonly record struct PeerStatus(string Text,bool Connected=false,bool Connecting=false,int Streams=0,bool Interrupted=false,bool Ready=false,bool Verified=false,string? BusinessPath=null)
{
    public bool CanBrowse => Connected || Ready || Verified;
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Share(int Version, string Instance, string Peer, string Mapping, int Revision, string Name, string Protocol,
    NetworkSpec? Network = null, Bundle? Bundle = null, int? PreferredPort = null)
{
    internal static Share Preview(string code)
    {
        if (code.Length > 2048 || !code.StartsWith("awa1.", StringComparison.Ordinal))
            throw new FormatException();
        // The Rust agent requires canonical unpadded base64url. Reject
        // whitespace, alternate alphabet, padding and non-zero unused bits.
        var payload = code.AsSpan(5);
        var bytes = Base64Url.DecodeFromChars(payload);
        if (!payload.SequenceEqual(Base64Url.EncodeToString(bytes))) throw new FormatException();
        var value = JsonSerializer.Deserialize(bytes, AgentJson.Default.Share);
        if (value is not { Version: 1, Revision: > 0, Protocol: "tcp" or "udp", Network: null, Bundle: null } ||
            value.PreferredPort is <=0 or >65535 ||
            !WireFormat.IsHex(value.Instance, 64) || !WireFormat.IsHex(value.Peer, 64) ||
            !WireFormat.IsHex(value.Mapping, 32) || !WireFormat.NameAllowed(value.Name))
            throw new FormatException();
        return value;
    }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NetworkSpec(string Host, string Client, string? Subnet, bool Mesh=false, string Kind="classic", int Mtu=1420, string? Members=null, LanRouting? Routing=null)
{
    [JsonIgnore] public bool Dual=>Kind is "dual" or "discovery";
    [JsonIgnore] public bool Extended=>Kind!="classic" || Mtu!=1420 || Members!=null || Routing!=null;
    [JsonIgnore] public int SubnetCount=>Subnet==null?0:1+(Routing?.Routes?.Length??0);
    public IEnumerable<string> Subnets()
    {
        if(Subnet==null)yield break;
        yield return Subnet;
        if(Routing?.Routes!=null)foreach(var subnet in Routing.Routes)yield return subnet;
    }
    [JsonIgnore] public bool PreferMemberDirect=>Members is ['d',..];
    internal bool ValidMembers(string guest)
    {
        if(Members==null)return true;
        if(!Mesh || Subnet!=null || Members.Length is <44 or >993 || Members[0] is not ('d' or 'r'))return false;
        var parts=Members.Split('.');
        if(parts.Length is <3 or >65 || parts[0].Length!=33 || !WireFormat.IsHex(parts[0][1..],32))return false;
        int previous=-1;
        bool found=false;
        foreach(var item in parts.AsSpan(1)){
            if(!WireFormat.IsHex(item,Dual?14:4))return false;
            int suffix=Convert.ToInt32(item[..4],16);
            if(suffix<=previous || (suffix&255) is 0 or 255)return false;
            previous=suffix;
            string ip=MemberIp(suffix);
            if(ip==Host)return false;
            if(ip==Client){
                if(Dual&&!guest.StartsWith(item[4..],StringComparison.Ordinal))return false;
                found=true;
            }
        }
        return found;
    }
    private string MemberIp(int suffix)
    {
        var octets=System.Net.IPAddress.Parse(Host).GetAddressBytes();
        return FormattableString.Invariant($"10.{octets[1]}.{suffix>>8}.{suffix&255}");
    }
    public IEnumerable<(string V4,string? V6)> OtherMembers()
    {
        if(Members==null || !System.Net.IPAddress.TryParse(Host,out var host) || host.GetAddressBytes().Length!=4)yield break;
        foreach(var item in Members.Split('.').Skip(1)){
            if(!WireFormat.IsHex(item,Dual?14:4))yield break;
            string ip=MemberIp(Convert.ToInt32(item[..4],16));
            if(ip!=Client)yield return (ip,Dual?Virtual6(item[4..],ip):null);
        }
    }
    [JsonIgnore] public bool Special=>Kind is "bridge" or "exit";
    [JsonIgnore] public string? DirectedBroadcast
    {
        get
        {
            if(Kind!="discovery" || Mesh || !System.Net.IPAddress.TryParse(Host,out var host) ||
                host.GetAddressBytes() is not [10,var second,var third,var last])return null;
            return FormattableString.Invariant($"10.{second}.{third}.{last|3}");
        }
    }
    internal static string Virtual6(string id,string ipv4)
    {
        Span<byte> bytes=stackalloc byte[16];
        bytes.Clear();
        bytes[0]=0xfd;
        Convert.FromHexString(id.AsSpan(0,10),bytes[1..6],out _,out _);
        System.Net.IPAddress.Parse(ipv4).TryWriteBytes(bytes[12..],out _);
        return new System.Net.IPAddress(bytes).ToString();
    }
}
public sealed record Bundle(string Id, string App, int Slot);
public sealed record Offering(string Name, string Mapping, int Revision, string Peer, string Protocol, NetworkSpec? Network,
    string? Preset, int[] Ports, string Code, int? PreferredPort=null);
public sealed record Catalog(Offering[] Items,string? Path=null,string? Carrier=null);
public sealed record NetworkPlan(string Id, string Device, string Peer, int Revision, bool Publish, NetworkSpec Network,
    string? Alias=null, Dictionary<string,string>? Aliases=null)
{
    public string? AliasFor(string prefix)=>prefix==Network.Subnet?Alias:Aliases?.GetValueOrDefault(prefix);
    public IEnumerable<string> LocalSubnets()=>Network.Subnets().Select(net=>AliasFor(net)??net);
    internal string RoutingArgument(LanRouting settings)
    {
        string Path(string prefix)=>AliasFor(prefix) is { } alias?prefix+"@"+alias:prefix;
        var extra=string.Join(",", (settings.Routes??[]).Select(Path));
        return FormattableString.Invariant($"{settings.Flags}~{settings.Protocols??"standard"}~{extra}");
    }
    [JsonIgnore] public bool RoutesPeer=>Publish || Network.Kind!="exit" && (!Network.Mesh||Network.Subnet==null);
}
public sealed record AdapterRequest(NetworkPlan Plan, string[] Args, int Mtu, string Local, string Remote, bool Active)
{
    public NetworkPlan[] Links { get; init; }=[];
    public bool RequiresExitUid { get; init; }
    public string? Egress { get; init; }
    public string? GatewayError { get; init; }
    public Dictionary<string,LanUplink[]>? Uplinks { get; init; }
    public bool RequiresWindowsUpdate { get; init; }
    [JsonIgnore] public uint? ExitUid { get; init; }
    public static string Local6(NetworkPlan p)=>NetworkSpec.Virtual6(p.Device,p.Publish?p.Network.Host:p.Network.Client);
    public static string Destination6(NetworkPlan p)=>NetworkSpec.Virtual6(p.Peer,Destination(p));
    public string[] Running { get; init; }=[];
    public string[] Conflicts { get; init; }=[];
    public string[] Overlaps { get; init; }=[];
    public IEnumerable<NetworkPlan> Plans()=>Links.Prepend(Plan);
    public static string Destination(NetworkPlan p)=>p.Publish?p.Network.Client:p.Network.Host;

    private static bool ValidEdge(NetworkPlan p)
    {
        if(p is not {Network:{ } net} || !WireFormat.IsHex(p.Id,32) || !WireFormat.IsHex(p.Peer,64) ||
            !WireFormat.IsHex(p.Device,64) || p.Peer==p.Device || p.Revision<=0 ||
            !System.Net.IPAddress.TryParse(net.Host,out var host) || host.GetAddressBytes() is not [10,var high,_,var last] ||
            host.ToString()!=net.Host || !System.Net.IPAddress.TryParse(net.Client,out var client) ||
            client.ToString()!=net.Client || client.GetAddressBytes() is not [10,var group,_,var end])return false;
        if(net.Kind is not ("classic" or "dual" or "discovery" or "bridge" or "exit") ||
            net.Mtu is <1280 or >1500 || (net.Kind!="classic" && net.Subnet!=null) ||
            (net.Special && net.Mesh) || (net.Kind=="bridge" && last%16!=1))return false;
        if(!net.ValidMembers(p.Publish?p.Peer:p.Device))return false;
        if(net.Mesh)
        {
            if(high is <64 or >=160 || high!=group || last is 0 or 255 || end is 0 or 255 || net.Host==net.Client)return false;
        }
        else if(last%4!=1 || net.Client!=net.Host[..(net.Host.LastIndexOf('.')+1)]+(last+1)) return false;
        return SubnetAddress.Valid(p, host, client);
    }

    public bool Valid()
    {
        if(!ValidEdge(Plan) || Args is not {Length:>=15} || Links is not {Length:<64} || Running is not {Length:<=64} ||
            Conflicts is not {Length:<=64} ||
            Args[2] is not { Length: >0 and <1024 } socket || socket.Any(char.IsControl) ||
            !int.TryParse(Args[4], out var pid) || pid<=0 ||
            (RequiresExitUid && (Plan.Publish || Plan.Network.Kind!="exit")) ||
            (ExitUid!=null && (!RequiresExitUid || ExitUid is 0 or uint.MaxValue)) ||
            Local!=(Plan.Publish?Plan.Network.Host:Plan.Network.Client) || Remote!=Destination(Plan)) return false;
        var net=Plan.Network;
        List<string> expected=["adapter","--socket",socket,"--pid",pid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--id",Plan.Id,"--device",Plan.Device,"--peer",Plan.Peer,"--revision",
            Plan.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),"--host",net.Host];
        if(Plan.Publish)expected.Add("--publish");
        if(net.Subnet is { } subnet)expected.AddRange(["--subnet",subnet]);
        if(Plan.Alias is { } alias)expected.AddRange(["--alias",alias]);
        if(net.Routing is { } routing)expected.AddRange(["--routing",Plan.RoutingArgument(routing)]);
        if(net.Extended)expected.AddRange(["--kind",net.Kind,"--mtu",net.Mtu.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        if(net.Mesh)expected.AddRange(["--client",net.Client]);
        if(net.Members!=null)expected.AddRange(["--members",net.Members]);
        var ids=new HashSet<string>{Plan.Id};
        foreach(var p in Links)
        {
            if(!net.Mesh || !ValidEdge(p) || !p.Network.Mesh || !ids.Add(p.Id) || p.Device!=Plan.Device ||
                (p.Publish?p.Network.Host:p.Network.Client)!=Local)return false;
            string spec=FormattableString.Invariant($"{p.Id}:{p.Peer}:{p.Revision}:{(p.Publish?"P":"C")}:{p.Network.Host}:{p.Network.Client}:{p.Network.Subnet??"-"}");
            if(p.Alias!=null)spec+="@"+p.Alias;
            if(p.Network.Routing is { } extra)spec+="+"+p.RoutingArgument(extra);
            if(p.Network.Extended)spec+=FormattableString.Invariant($":{p.Network.Kind}:{p.Network.Mtu}");
            if(p.Network.Members!=null)spec+=":"+p.Network.Members;
            expected.AddRange(["--link",spec]);
        }
        if(Egress!=null){
            if(!WireFormat.IsHex(Egress,64)||!SubnetAddress.ValidUplinks(Plans(),Egress,Uplinks))return false;
            expected.AddRange(["--egress",Egress]);
        } else if(Uplinks!=null || GatewayError==null && Plans().Any(p=>p.Publish&&p.Network.Routing!=null))return false;
        return Mtu==Plans().Min(p=>p.Network.Mtu) && Running.All(ids.Contains) && Conflicts.All(ids.Contains)
            && Args.SequenceEqual(expected) && SubnetAddress.Disjoint(Plans());
    }
}
public sealed record Service(string Id, string Name, string Target, string Protocol, int Revision, bool Enabled,
    string[] Allow, long Expires, NetworkSpec? Network=null, Bundle? Bundle=null, bool SamePort=false);
public sealed record Access(string Id, Share Share, string Listen, string? Bound, bool Enabled, string Mode, string? Error,
    string? Source=null, bool Withdrawn=false, string? Alias=null, Dictionary<string,string>? Aliases=null);
public sealed record AccessAttempt(string Route, long At, long? GrantUs, string? Path, long? ChannelUs,
    long? TargetUs, long? ReplyUs, bool Finished, string? Error, string? Carrier=null);
public sealed record QuicPath(long MinRttUs, long Cwnd, int Mtu, long PacketsSent, long PacketsLost, long CongestionEvents);
public sealed record Session(string Id, string Peer, string Route, string Path, bool Outgoing, string Protocol,
    long Started, long Until, long Sent, long Received, long? RttUs, long SetupUs, string? Family, bool Draining,
    QuicPath? Quic = null, string? Carrier = null, bool Offline = false, bool Interrupted = false, bool Video = false, long? VideoDrops = null, string? SenderControl = null);
public sealed record Pressure(int PendingControl, int LiveTasks, int ReadyGlobal, int Workers, int QuicConnections);
public sealed record Totals(long Sent, long Received, long Dropped, long Failed, long Direct, long Relay);
public sealed record NatSample(string Mapping, string Filtering, string Reason, long Age);
public sealed record NatComparison(string State, long Age=0, bool? Preserved=null, bool Active=false);
public sealed record Observation(string Mapping,int Points,bool Preserved,long Age,bool CanRetry=false);
public sealed record TraversalRound(int Round,int Sockets,int Candidates,int Sent,int Received,int Changed,string? Pattern,string? PeerMapping,
    long? PeersMs=null,int PairSent=0,int Paired=0,int CrossSent=0,int CrossReceived=0,string? Strategy=null,int Listening=0,
    int LocalSockets=0,int LocalSent=0,int LocalListening=0);
public sealed record TraversalSummary(long At,long Age,bool Outgoing,long? DurationMs,string? Hit,string? Path,TraversalRound[] Rounds,
    bool Retry=false,int RetryIndex=0,int RetryLimit=0,bool PreparingApp=false,int? CooldownMs=null);
public sealed record Ipv4Discovery(string Provider, string State, Dictionary<string,string> Peers, bool TcpObservation=false);
public sealed record NatStatus(bool Enabled, string State, NatSample? Sample, Dictionary<string,NatSample> Peers, bool Observed, bool Mapped,
    Ipv4Discovery? Ipv4=null, NatComparison? Comparison=null, Observation? Profile=null, TraversalSummary? Traversal=null);
public sealed record UdpDrops(long Oversized, long Capacity, long Expired, long Closed);
public sealed record Incident(long At, string Code, string? Route);

public sealed record SignedPermission(string Peer,string Mapping,long Until,bool Outgoing);
public sealed record Approval(string Id,string Name,long Expires);
public sealed record PairExchange(string Ticket,string Phase,long Expires,string? Name=null,string? Fingerprint=null,int Round=0,int Remaining=0);
public sealed record PersonalAccount(string Account,bool Manager,string[] Members,Approval[] Requests,
    long Synced,bool Pending,long Expires,string? Code=null,string? Failure=null);
public sealed record GatewayInfo(string Ip,string Token,string Local);
public sealed record HelperState(string Address,string Fingerprint,bool Connected,bool Relay,string[] Active,string[] Observed,
    bool Coordinated=false,bool ObservedIpv4=false,bool Checks=false,int TcpPeers=0);
public sealed record MappingConsent(string Token,bool Tcp);
public sealed record MappingStatus(string? Method,long Expires,string? Error,bool FirstHop=false);
public sealed class PersonalSettings
{
    public bool? Simple { get; init; }
    public Dictionary<string,string> Addresses { get; init; } = [];
    public bool Paused { get; init; }
    public int Resumable { get; init; }
    public bool Extended { get; init; }
    public bool Lan { get; init; }
    public bool Punch { get; init; }
    public bool Tcp { get; init; }
    public string? Transport { get; init; }
    public string Carrier { get; init; } = "auto";
    public int? TraversalRetries { get; init; }
    public int[] TcpPorts { get; init; } = [];
    public bool Pair { get; init; }
    public long? PairUntil { get; init; }
    public bool Inviting { get; init; }
    public Dictionary<string,Dictionary<string,int>> Days { get; init; } = [];
    public SignedPermission[] Permits { get; init; } = [];
    public string[] Nearby { get; init; }=[];
    public HelperState? Helper { get; init; }
    public string? Stun { get; init; }
    public MappingConsent? Gateway { get; init; }
    public MappingStatus[] Mapping { get; init; }=[];
    public bool MappedUdp { get; init; }
    public bool MappedTcp { get; init; }
}
public sealed record UiPreferences(string Theme="mint", bool Dark=true, bool Reduced=false,
    bool AutoUpdate=true, long LastAttempt=0, long LastSuccess=0, string? Latest=null, string? Asset=null, string? ReleaseNotes=null);
public sealed class Snapshot
{
    public int[] UdpPorts { get; init; } = [];
    public int DiscoveryPort { get; init; }
    public UiPreferences? Preferences { get; init; }
    public bool AutoPair { get; init; }
    public bool MultiPair { get; init; }
    public bool MemberRouting { get; init; }
    public NatStatus? Nat { get; init; }
    public Dictionary<string,string[]> MemberPaths { get; init; }=[];
    public string? PairedTicket { get; init; }
    public PairExchange? PairExchange { get; init; }
    public PersonalSettings Personal { get; init; } = new();
    public PersonalAccount? Account { get; init; }
    public string ConfigTag { get; init; } = "";
    public string? NetworkKind { get; init; }
    public bool NetworkSeparated { get; init; }
    [JsonIgnore] public bool Independent => NetworkKind=="independent" || Personal.Pair;
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public int Api { get; init; }
    public string Phase { get; init; } = "starting";
    public string Mode { get; init; } = "auto";
    public string? Web { get; init; }
    public string? WebCodeId { get; init; }
    public bool WebAvailable { get; init; }
    public long Now { get; init; }
    public long Uptime { get; init; }
    public long LastSync { get; init; }
    public bool Direct { get; init; }
    public string? Congestion { get; init; }
    public bool DirectIpv4 { get; init; }
    public bool DirectIpv6 { get; init; }
    public bool PortableUdp { get; init; }
    public string? ControlFamily { get; init; }
    public string[] ObservedFamilies { get; init; } = [];
    public Pressure? Pressure { get; init; }
    public bool Relay { get; init; }
    public int? RelayQuicPort { get; init; }
    public bool RelayQuicDeferred { get; init; }
    public long? PingUs { get; init; }
    public Instance? Center { get; init; }
    public bool AdapterAvailable { get; init; }
    public bool GatewayAvailable { get; init; }
    public bool SubnetAliases { get; init; }
    public bool RoutedLans { get; init; }
    public string[] Adapters { get; init; } = [];
    public Device[] Devices { get; init; } = [];
    public Service[] Services { get; init; } = [];
    public Access[] Accesses { get; init; } = [];
    public AccessAttempt[] Attempts { get; init; } = [];
    public Session[] Sessions { get; init; } = [];
    public Incident[] Events { get; init; } = [];
    public Totals Totals { get; init; } = new(0,0,0,0,0,0);
    public UdpDrops? UdpDrops { get; init; }
    [JsonIgnore] public bool Online => Phase == "online";
    [JsonIgnore] public int MappingCount => Services.Count(s=>s.Bundle is null or {Slot:0}) +
        Accesses.Count(a=>a.Share.Bundle is null or {Slot:0});
    [JsonIgnore] public int Running => Services.Count(s => (s.Bundle is null or {Slot:0}) && s.Enabled &&
        (s.Expires == 0 || s.Expires > Now) && (s.Network==null || Adapters.Contains(s.Id))) +
        Accesses.Count(a => (a.Share.Bundle is null or {Slot:0}) && (a.Bound != null || Adapters.Contains(a.Id)));
    public string NameOf(string id)
    {
        foreach (var device in Devices)
            if (device.Id == id) return device.Name ?? Labels.Short(id);
        return Labels.Short(id);
    }
    // One result per peer and snapshot, shared by the device row, header,
    // inspector and details. Center presence and listener readiness are
    // independent of a live authenticated link.
    internal int ActiveSessions => Sessions.Count(s=>!s.Interrupted && s.Protocol!="catalog" && s.Path is "direct" or "relay");
    private Dictionary<string,PeerStatus>? peerStates;
    internal PeerStatus LinkTo(Device peer)
    {
        peerStates ??= new(StringComparer.Ordinal);
        if (!peerStates.TryGetValue(peer.Id,out var status))
            peerStates[peer.Id] = status = DescribePeer(peer);
        return status;
    }
    public string Presence(Device peer) => LinkTo(peer).Text;
    public bool PairExpired(Device peer) => Independent && (peer.PairUntil is long until ? until<=Now : Phase=="pair_expired");
    // Listener readiness is local. An idle relay has no open application
    // stream, and a directory read alone never verifies a service.
    internal bool EntryReady(Access entry)
    {
        static bool Listening(Access a) => a is {Enabled:true,Withdrawn:false,Bound:not null,Error:null,Source:null,Share.Network:null};
        if (!Listening(entry)) return false;
        if (entry.Share.Bundle is not { } bundle) return true;
        if (!System.Net.IPEndPoint.TryParse(entry.Listen,out var endpoint)) return false;
        int slots=0;
        foreach(var route in Accesses)
        {
            if (route.Source!=null || route.Share.Peer!=entry.Share.Peer ||
                route.Share.Bundle is not { } other || other.Id!=bundle.Id || other.App!=bundle.App ||
                !System.Net.IPEndPoint.TryParse(route.Listen,out var address) || !address.Address.Equals(endpoint.Address)) continue;
            if (!Listening(route) || route.Share.Revision!=entry.Share.Revision || other.Slot is <0 or >6) return false;
            slots|=1<<other.Slot;
        }
        return slots== (bundle.App switch { "moonlight"=>127,"rdp"=>3,_=>1 });
    }

    private PeerStatus DescribePeer(Device peer)
    {
        if (PairExpired(peer)) return new("配对已过期");
        if (Online && !peer.Approved) return new("已移出名册");
        if (!peer.Trusted) return new(peer.Online?"在线 · 未核验":"未核验");
        string? direct=null,relay=null;
        bool opening=false, interrupted=false;
        int streams=0;
        foreach (var s in Sessions)
        {
            if (s.Peer!=peer.Id || s.Protocol=="catalog") continue;
            if (s.Interrupted) { interrupted=true; continue; }
            if (s.Path=="opening") { opening=true; continue; }
            if (s.Path=="direct") direct=direct==null||direct==s.Carrier?s.Carrier??"":"mixed";
            else if (s.Path=="relay") relay=relay==null||relay==s.Carrier?s.Carrier??"":"mixed";
            else continue;
            ++streams;
        }
        var contact=peer.Contact;
        if (direct!=null || relay!=null)
        {
            var path=direct!=null&&relay!=null?"直连和中继":
                direct!=null?Labels.Transport("direct",direct):Labels.Transport("relay",relay);
            return new("已连接 · "+path,Connected:true,Streams:streams,BusinessPath:path);
        }
        // A previously used QUIC connection can linger in the pool. Do not
        // present it as the selected path after pinning TCP or relay.
        bool useCached=Personal.Transport is not ("tcp" or "relay");
        if (useCached && contact is { QuicOpen:true, At:>0 }) return new("已连接 · QUIC 直连",Connected:true);
        if (opening) return new(contact is { At:>0 }?"正在重连":"正在连接",Connecting:true);
        if (!interrupted && Online && peer.Online && Relay && Personal.Transport is not ("tcp" or "quic") &&
            contact is { At:>0, Path:"relay", RelayVerified:true, Failure:null } &&
            (Personal.Carrier=="auto" || Personal.Carrier==contact.Carrier))
            return new("已连通 · "+Labels.Transport("relay",contact.Carrier),Verified:true);
        if (interrupted || useCached && contact?.Interrupted==true) return new("未连接 · 等待网络恢复",Interrupted:true);
        if (contact?.Failure=="connection_lost")
        {
            if(useCached)return new("未连接 · 网络已中断",Interrupted:true);
        }
        else if (contact?.Failure!=null) return new("连接失败 · 可重试");
        if (contact is { At:>0 })
        {
            if ((Online && peer.Online || Independent && peer.Offline) &&
                Accesses.Any(a=>a.Share.Peer==peer.Id && a.Share.Bundle is null or {Slot:0} && EntryReady(a)))
                return new("入口就绪 · 按需连接",Ready:true);
            var stamp=Labels.LocalTime(contact.At,Now-contact.At>=86400?"MM-dd HH:mm":"HH:mm");
            return new((peer.Online?"在线":"未连接")+" · 上次 "+Labels.Transport(contact.Path,contact.Carrier)+" "+stamp);
        }
        if (Independent) return new("已配对 · 待连接");
        if (peer.Offline && !peer.Online) return new("有离线许可 · 待连接");
        return new(!Online?"未同步":peer.Online?"在线":"离线");
    }
    public string RouteOf(string id)
    {
        foreach (var access in Accesses)
            if (access.Id == id && access.Share.Name is { } name) return name;
        foreach (var service in Services)
            if (service.Id == id && service.Name is { } name) return name;
        return id=="00000000000000000000000000000000"?"服务发现":Labels.Short(id);
    }
}

public sealed record Request(string? Op = null)
{
    public string? Theme { get; init; }
    public bool? Dark { get; init; }
    public bool? Reduced { get; init; }
    public bool? AutoUpdate { get; init; }
    public bool? Automatic { get; init; }
    public string? IfMatch { get; init; }
    public string? Network { get; init; }
    public string? Center { get; init; }
    public string? Account { get; init; }
    public string? Password { get; init; }
    public bool? Approve { get; init; }
    public bool? Enabled { get; init; }
    public bool? Personal { get; init; }
    public bool? Tcp { get; init; }
    public string? Helper { get; init; }
    public bool? HelperRelay { get; init; }
    public bool? NatCheck { get; init; }
    public bool? Compare { get; init; }
    public bool? Retry { get; init; }
    public int? TraversalRetries { get; init; }
    public string? AutoIpv4 { get; init; }
    public bool? Refresh { get; init; }
    public string? Card { get; init; }
    public string? Stun { get; init; }
    public string? Gateway { get; init; }
    public bool? MapTcp { get; init; }
    public bool? Punch { get; init; }
    public bool? Lan { get; init; }
    public string? Transport { get; init; }
    public string? Carrier { get; init; }
    public int? Days { get; init; }
    public string? Document { get; init; }
    public string? Ticket { get; init; }
    public bool? AutoReply { get; init; }
    public bool? Manual { get; init; }
    public bool? Interconnect { get; init; }
    public bool? MemberDirect { get; init; }
    public bool? Reject { get; init; }
    public string[]? Fixed { get; init; }
    public string? Id { get; init; }
    public string? Name { get; init; }
    public string? Fingerprint { get; init; }
    public string? Endpoint { get; init; }
    public Invitation? Invite { get; init; }
    public string? Protocol { get; init; }
    public string? Target { get; init; }
    public bool? SamePort { get; init; }
    public string? Host { get; init; }
    public string? Subnet { get; init; }
    public LanRouting? Routing { get; init; }
    public string? Alias { get; init; }
    public string? Kind { get; init; }
    public int? Mtu { get; init; }
    public string? Peer { get; init; }
    public string? Preset { get; init; }
    public string? Bind { get; init; }
    public string? Source { get; init; }
    public int? Port { get; init; }
    public string[]? Allow { get; init; }
    public long? Expires { get; init; }
    public string? Listen { get; init; }
    public string? Mode { get; init; }
    public string? Code { get; init; }
}

public abstract record ControlResponse(bool Ok, string? Error);

// The dashboard polls once a second. Read the typed envelope directly instead
// of retaining the entire payload as a JsonElement and parsing it a second time.
public sealed record StatusReply(bool Ok, Snapshot? Data, string? Error) : ControlResponse(Ok, Error)
{
    public static StatusReply Fail(string reason) => new(false, null, reason);
}

public sealed record Reply(bool Ok, JsonElement Data, string? Error) : ControlResponse(Ok, Error)
{
    public string Read(string key) => Ok && Data.ValueKind == JsonValueKind.Object && Data.TryGetProperty(key, out var p) ?
        p.GetString() ?? "" : "";

    public static Reply Fail(string reason) => new(false, default, reason);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, MaxDepth = 16, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(GatewayInfo))]
[JsonSerializable(typeof(Catalog))]
[JsonSerializable(typeof(Offering))]
[JsonSerializable(typeof(AdapterRequest))]
[JsonSerializable(typeof(LanChoices))]
[JsonSerializable(typeof(Dictionary<string,LanUplink[]>),TypeInfoPropertyName="UplinkTable")]
[JsonSerializable(typeof(Snapshot))]
[JsonSerializable(typeof(StatusReply))]
[JsonSerializable(typeof(Reply))]
[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Invitation))]
[JsonSerializable(typeof(Ipc))]
[JsonSerializable(typeof(Share))]
public sealed partial class AgentJson : JsonSerializerContext;
