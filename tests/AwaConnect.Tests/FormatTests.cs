using System.Text.Json;
using AwaConnect.Server;
using Xunit;
using Client = AwaConnect.UI;

namespace AwaConnect.Tests;

public sealed class FormatTests
{
    [Fact]
    public void TrafficSeparatesSameNamePeersAndForgetsExpiredSamplesAndTrust()
    {
        var art = new Client.NetworkArt();
        long second = System.Diagnostics.Stopwatch.Frequency;
        Client.Device Peer(string id,long sent,long received) => new(id,"Android",true,true,true,0,
            Contact:new Client.PeerContact(1,"direct","quic",true,Traffic:new(sent,received)));
        Client.Snapshot View(long t,long bytes) => new() {
            Id="mine",Uptime=t,Devices=[Peer("a",bytes,0),Peer("b",0,bytes*2)],
            Totals=new(bytes,bytes*2,0,0,0,0)
        };
        art.Sample(View(0,1000),0);
        art.Sample(View(1,2000),second/3);
        art.Sample(View(2,5000),2*second);
        var a = art.ForPeer("a")!;
        var b = art.ForPeer("b")!;
        Assert.Equal(2000,a.SendRate);
        Assert.Equal(4000,b.ReceiveRate);
        Assert.Equal(0,a.ReceiveRate);
        Assert.Equal(0,b.SendRate);
        Assert.Equal(art.Total.SendRate,a.SendRate);
        Assert.Equal(art.Total.ReceiveRate,b.ReceiveRate);
        art.Sample(View(3,5000),3*second);
        Assert.Equal(0,a.SendRate);
        Assert.Equal(2000,a.At(false,58));
        art.Sample(View(62,5000),62*second);
        Assert.False(a.HasTraffic);
        Assert.False(b.HasTraffic);
        art.Sample(View(63,2),63*second);
        Assert.False(art.Total.HasTraffic);
        art.Sample(View(0,100000),64*second);
        Assert.NotSame(a,art.ForPeer("a"));
        Assert.Equal(0,art.Total.SendRate);
        art.Sample(new() { Id="mine",Devices=[Peer("b",1,1) with { Trusted=false }] },65*second);
        Assert.Null(art.ForPeer("a"));
        Assert.Null(art.ForPeer("b"));
    }

    [Fact]
    public void LegacyTrafficUsesOnlyMatchingApplicationSessions()
    {
        var art=new Client.NetworkArt();
        var device=new Client.Device("desk","Desk",true,true,true,0,Contact:new(1,"direct","quic",true));
        var session=new Client.Session("s","desk","r","direct",true,"udp",0,0,7,12,null,0,null,false);
        art.Sample(new() {Devices=[device]},0);
        art.Sample(new() { Devices=[device], Sessions=[session,session with {Id="t",Protocol="tcp"},
            session with {Id="u",Peer="other"},session with {Id="c",Protocol="catalog"}] },
            System.Diagnostics.Stopwatch.Frequency);
        var history=art.ForPeer(device.Id)!;
        Assert.Equal(14,history.SendRate);
        Assert.Equal(24,history.ReceiveRate);
    }

    [Theory]
    [InlineData("0.2.0", "AwaConnect-0.2.0-android-arm64.apk", "download/v0.2.0/AwaConnect-0.2.0-android-arm64.apk")]
    [InlineData("0.2.0", "AwaConnect-0.2.0-../setup", "tag/v0.2.0")]
    [InlineData("0.2.0", "AwaConnect-0.2.0-?file=setup", "tag/v0.2.0")]
    [InlineData("0.2.0", "AwaConnect-0.1.0-desktop-linux-x64.tar.gz", "tag/v0.2.0")]
    [InlineData("0.2.0", "https://example.org/", "tag/v0.2.0")]
    [InlineData("0.2.0-rc.1", null, "latest")]
    [InlineData("0.2.0/invalid", null, "latest")]
    [InlineData(null, null, "latest")]
    public void DownloadsOnlyUseTheProjectReleaseOrigin(string? version, string? asset, string relative)
        => Assert.Equal("https://github.com/mysteriousmy/AwaConnect/releases/" + relative,
            Client.Dashboard.ReleaseLink(version, asset).AbsoluteUri);

    [Fact]
    public void DiscoveryStatusAndSettingsRoundTripWithoutChangingOtherOptions()
    {
        const string json = """
            {"ok":true,"data":{"nat":{"enabled":false,"state":"disabled","peers":{},
              "ipv4":{"provider":"custom","state":"ready","tcpObservation":true,"peers":{"phone":"verified"}}},
              "personal":{"helper":{"address":"192.0.2.1:7460","fingerprint":"test","connected":true,
                "observed":["phone"],"active":[],"coordinated":true,"observedIpv4":true,"checks":true,"tcpPeers":1}}}}
            """;
        var status=JsonSerializer.Deserialize(json,Client.AgentJson.Default.StatusReply)!.Data!;
        var ipv4=Assert.IsType<Client.Ipv4Discovery>(status.Nat!.Ipv4);
        Assert.True(ipv4.TcpObservation);
        Assert.Equal("已获取公网地址",Client.Dashboard.ProbeStatus(ipv4));
        Assert.Equal("曾验证可达",Client.Dashboard.CandidateStatus(ipv4.Peers["phone"]));
        Assert.True(status.Personal.Helper is {Coordinated:true,ObservedIpv4:true,Relay:false,Checks:true,TcpPeers:1});
        var old=JsonSerializer.Deserialize("""{"nat":{"state":"disabled","peers":{}}}""",Client.AgentJson.Default.Snapshot);
        Assert.Null(old!.Nat!.Ipv4);
        var paths = new Client.Request("paths"){Stun="off",AutoIpv4="cloudflare",IfMatch="tag"};
        var request=JsonSerializer.SerializeToElement(paths,Client.AgentJson.Default.Request);
        Assert.Equal("cloudflare",request.GetProperty("autoIpv4").GetString());
        Assert.False(request.TryGetProperty("helperRelay",out _));
        Assert.False(JsonSerializer.SerializeToElement(new Client.Request("paths"){Lan=true},Client.AgentJson.Default.Request)
            .TryGetProperty("autoIpv4",out _));
    }

    [Fact]
    public void TraversalRetrySettingsAreOptionalAndZeroSurvivesSerialization()
    {
        const string json = """
            {"personal":{"traversalRetries":2},"nat":{"state":"ready","peers":{},
             "traversal":{"retry":true,"retryIndex":1,"retryLimit":2,"preparingApp":true,
             "rounds":[{"round":1,"peersMs":95,"pairSent":7,"paired":1,"strategy":"anchors","listening":17}]}}}
            """;
        var status=JsonSerializer.Deserialize(json,Client.AgentJson.Default.Snapshot)!;
        Assert.Equal(2,status.Personal.TraversalRetries);
        var trace=Assert.IsType<Client.TraversalSummary>(status.Nat!.Traversal);
        Assert.True(trace is {Retry:true,RetryIndex:1,RetryLimit:2,PreparingApp:true});
        var round=Assert.Single(trace.Rounds);
        Assert.True(round is {PeersMs:95,PairSent:7,Paired:1,Strategy:"anchors",Listening:17});
        Assert.Equal("独立配对 · 累计 76 个端口",Client.Dashboard.RoundTitle(round with {Strategy="file",Sockets=76}));
        Assert.Equal("更换本机端口",Client.Dashboard.RoundTitle(round with {Strategy="rebind"}));
        Assert.Equal("主端口",Client.Dashboard.RoundTitle(round with {Strategy=null,Round=0}));
        var off=JsonSerializer.SerializeToElement(new Client.Request("paths"){TraversalRetries=0},Client.AgentJson.Default.Request);
        Assert.Equal(0,off.GetProperty("traversalRetries").GetInt32());
        var older=JsonSerializer.Deserialize("{}",Client.AgentJson.Default.Snapshot)!;
        Assert.Null(older.Personal.TraversalRetries);
        var other=JsonSerializer.SerializeToElement(new Client.Request("paths"){Lan=true},Client.AgentJson.Default.Request);
        Assert.False(other.TryGetProperty("traversalRetries",out _));
    }

    [Fact]
    public void HelperSetupCopiesOnlyCanonicalPublicAddressAndDeviceIds()
    {
        string pc=new('a',64), phone=new('b',64);
        string? command=Client.Dashboard.HelperCommand(" 203.0.113.1 ",pc,[phone,phone]);
        Assert.Equal($"./awaconnect --data ./awa-helper helper --listen 0.0.0.0:7460 --endpoint 203.0.113.1:7460 --allow {pc},{phone} --qr",command);
        foreach(string address in new[]{"","a.b","203.0.113.1:55","x\n","10.1.1.1","100.64.0.1","127.0.0.1","198.18.0.1",
            "0.0.0.0","::1","0177.0.0.1","224.0.0.1","203.0.113.1 --relay","203.0.113.1\necho"})
            Assert.Null(Client.Dashboard.HelperCommand(address,pc,[phone]));
        Assert.Null(Client.Dashboard.HelperCommand("203.0.113.1",pc,[pc]));
        Assert.Null(Client.Dashboard.HelperCommand("203.0.113.1",pc,[phone+" --relay"]));
    }

    [Fact]
    public void TypedStatusKeepsPeerLabelsAndIgnoresFutureFields()
    {
        const string json = """
            {"ok":true,"data":{"api":1,"phase":"online","networkKind":"independent","future":true,
              "devices":[{"id":"peer","name":"办公室","online":true,"trusted":true,"approved":true}],
              "services":[{"id":"route","name":"串流","target":"127.0.0.1:9","protocol":"tcp",
                           "revision":1,"enabled":true,"allow":["peer"],"expires":0}]}}
            """;
        var response = JsonSerializer.Deserialize(json, Client.AgentJson.Default.StatusReply);
        Assert.NotNull(response);
        Assert.True(response.Ok);
        var state = Assert.IsType<Client.Snapshot>(response.Data);
        Assert.True(state.Independent);
        Assert.Equal("办公室", state.NameOf("peer"));
        Assert.Equal("串流", state.RouteOf("route"));
        Assert.Equal("服务发现", state.RouteOf(new string('0', 32)));
        Assert.Equal("123456…234567", state.NameOf("12345678901234567"));
    }

    [Fact]
    public void PeerConnectivityPrefersAnAvailablePathOverInterruptedSessions()
    {
        var peer=new Client.Device("peer","Phone",false,true,false,null,true,
            new Client.PeerContact(120,"direct","quic",false,Interrupted:true));
        var stale=new Client.Session("s","peer","r","direct",true,"tcp",0,0,0,0,1800,0,"v6",false,
            Carrier:"quic",Interrupted:true);
        var state=new Client.Snapshot { Sessions=[stale] };
        Assert.False(state.LinkTo(peer).Connected);
        Assert.True(state.LinkTo(peer).Interrupted);
        Assert.Contains("等待网络恢复",state.Presence(peer));
        Assert.Equal(0,state.ActiveSessions);
        var other=new Client.Snapshot { Sessions=[stale,stale with { Id="s2",Path="relay",Carrier="wss",Interrupted=false }] };
        Assert.True(other.LinkTo(peer).Connected);
        Assert.Equal(1,other.ActiveSessions);
        Assert.Equal("已连接 · WSS 中继",other.Presence(peer));
        Assert.True(Client.Dashboard.RetryDiscovery("direct_unreachable"));
        foreach(var error in new[]{"discovery_failed","forbidden","identity_mismatch","peer_tls","revoked","expired"})
            Assert.False(Client.Dashboard.RetryDiscovery(error));
    }

    [Fact]
    public void CatalogReadsDoNotReplaceTheTransportCarryingApplicationTraffic()
    {
        var contact = new Client.PeerContact(150,"direct","quic",true);
        var peer = new Client.Device("desktop","Windows",true,true,true,150,Contact:contact);
        var read = new Client.Session("list","desktop","directory","direct",true,"catalog",0,0,0,0,null,0,null,false,Carrier:"quic");
        var video = read with { Id="video",Protocol="udp",Path="relay",Carrier="h2" };
        Client.PeerStatus Status(params Client.Session[] flows) =>
            new Client.Snapshot { Phase="online",Now=152,Sessions=flows }.LinkTo(peer);
        var live=Status(read,video,video with { Id="audio" },video with { Id="control" });
        Assert.Equal(3,live.Streams);
        Assert.Equal("HTTP/2 中继",live.BusinessPath);
        Assert.Equal("已连接 · HTTP/2 中继",live.Text);
        var direct=read with { Id="stream",Protocol="udp" };
        Assert.Equal("直连和中继",Status(direct,video).BusinessPath);
        Assert.Equal("QUIC 直连",Status(direct,video with { Interrupted=true }).BusinessPath);
        Assert.Null(Status(read).BusinessPath);
        Assert.Null(Status(video with { Peer="other" }).BusinessPath);
    }

    [Fact]
    public void VerifiedEmptyRelayDirectoryIsDistinctFromBothPresenceAndApplicationTraffic()
    {
        var contact = new Client.PeerContact(150,"relay","quic",false,RelayVerified:true);
        var peer = new Client.Device("desktop","Linux",true,true,true,150,Contact:contact);
        static Client.Snapshot View() => new() { Phase="online", Now=155, Relay=true };
        var idle = View().LinkTo(peer);
        Assert.True(idle.Verified && idle.CanBrowse);
        Assert.False(idle.Connected);
        Assert.Equal("已连通 · QUIC 中继",idle.Text);
        Assert.False(View().LinkTo(peer with {Online=false}).Verified);
        Assert.False(View().LinkTo(peer with {Trusted=false}).Verified);
        Assert.False(View().LinkTo(peer with {Contact=contact with {Failure="relay_unreachable"}}).Verified);
        Assert.False(View().LinkTo(peer with {Contact=contact with {RelayVerified=false}}).Verified);
    }

    [Fact]
    public void RelayDirectoryAndIdleListenersAreNotActiveApplicationStreams()
    {
        const string peerId="desktop";
        var contact=new Client.PeerContact(150,"relay","h2",false);
        var desktop=new Client.Device(peerId,"Linux",true,true,true,150,true,contact);
        var catalog=new Client.Session("catalog",peerId,"directory","relay",true,"catalog",0,0,0,0,null,0,null,false,Carrier:"h2");
        Client.Snapshot View(params Client.Access[] routes) => new() {
            Phase="online",Now=152,Accesses=routes,Sessions=[catalog]
        };
        Assert.False(View().LinkTo(desktop).Connected);
        Assert.False(View().LinkTo(desktop).Ready);
        int[] ports=[47984,47989,48010,47998,47999,48000,48010];
        var entries=ports.Select((port,i)=>{
            var share=new Client.Share(1,"center",peerId,$"share{i}",1,"Moonlight",i<3?"tcp":"udp",
                Bundle:new("app","moonlight",i));
            return new Client.Access($"entry{i}",share,$"127.0.0.1:{port}",$"127.0.0.1:{port}",true,"auto",null);
        }).ToArray();
        var ready=View(entries).LinkTo(desktop);
        Assert.True(ready.Ready);
        Assert.False(ready.Connected);
        Assert.Equal(0,ready.Streams);
        Assert.False(View(entries[..6]).LinkTo(desktop).Ready);
        Assert.False(View(entries).LinkTo(desktop with {Online=false}).Ready);
        Assert.False(View(entries).LinkTo(desktop with {Contact=contact with {Failure="direct_unreachable"}}).Ready);
        foreach(var broken in new[] {
            entries[1] with {Bound=null},entries[1] with {Enabled=false},entries[1] with {Withdrawn=true},
            entries[1] with {Error="port_busy"},entries[1] with {Listen="127.0.0.2:47989"},entries[0]})
        {
            var copy=entries.ToArray();
            copy[1]=broken;
            Assert.False(View(copy).LinkTo(desktop).Ready);
        }
    }

    [Fact]
    public void PeerLinkIsIndependentOfDirectoryPresenceAndLocalListeners()
    {
        var peer=new Client.Device("peer","Android",false,true,false,null,true);
        var state=new Client.Snapshot { Phase="paired",NetworkKind="independent" };
        Assert.Equal("已配对 · 待连接",state.Presence(peer));
        var ready=new Client.PeerContact(120,"direct","quic",true);
        var afterCatalog=new Client.Snapshot { Phase="paired",NetworkKind="independent" };
        var idle=afterCatalog.LinkTo(peer with {Contact=ready});
        Assert.Equal("已连接 · QUIC 直连",idle.Text);
        Assert.True(idle.Connected);
        Assert.Equal(0,idle.Streams);
        var closed=new Client.Snapshot { Phase="paired",NetworkKind="independent" };
        var history=closed.LinkTo(peer with {Contact=ready with {QuicOpen=false}});
        Assert.False(history.Connected);
        Assert.Contains("上次 QUIC 直连",history.Text);
        var pinned=new Client.Snapshot { Personal=new() { Transport="tcp",Tcp=true }};
        var last=pinned.LinkTo(peer with {Contact=ready with {Carrier="tcp"}});
        Assert.False(last.Connected);
        Assert.Contains("上次 TCP 直连",last.Text);
        Assert.False(Client.Dashboard.RetryDiscovery("tcp_unavailable"));
        var opening=new Client.Session("s","peer","r","opening",true,"tcp",0,0,0,0,null,0,null,false);
        var retry=new Client.Snapshot { Sessions=[opening] };
        Assert.True(retry.LinkTo(peer).Connecting);
        Assert.False(retry.LinkTo(peer).Connected);
        // A second request or idle direct channel must not obscure an active relay.
        var active=new Client.Snapshot { Sessions=[opening,opening with {Path="relay",Carrier="wss"}] };
        var result=active.LinkTo(peer with {Contact=ready});
        Assert.Equal("已连接 · WSS 中继",result.Text);
        Assert.Equal(1,result.Streams);
        var expired=new Client.Snapshot { Phase="pair_expired",NetworkKind="independent" };
        Assert.False(expired.LinkTo(peer with {Contact=ready}).Connected);
    }

    [Theory]
    [InlineData("""{"ok":true,"ok":false,"data":{"api":1}}""")]
    [InlineData("""{"ok":true,"data":{"api":1,"api":2}}""")]
    public void TypedStatusRejectsDuplicateProperties(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, Client.AgentJson.Default.StatusReply));

    [Fact]
    public void GeneratedSignalUsesTheV1WireFormat()
    {
        var signal = new Signal("pong") { Nonce = "12" };
        Assert.Equal("""{"op":"pong","nonce":"12"}""", JsonSerializer.Serialize(signal, Wire.Context.Signal));
    }

    [Fact]
    public void AllUtf16CodeUnitsMatchFrozenNameRanges()
    {
        var allowed = new bool[65536];
        var ranges = JsonSerializer.Deserialize<int[][]>(File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "name-v1.json")))!;
        var previous = -2;
        foreach (int[] range in ranges)
        {
            Assert.Equal(2, range.Length);
            Assert.InRange(range[0], previous + 2, char.MaxValue);
            Assert.InRange(range[1], range[0], char.MaxValue);
            Array.Fill(allowed, true, range[0], range[1] - range[0] + 1);
            previous = range[1];
        }
        for (int unit = 0; unit < allowed.Length; ++unit)
            Assert.True(Wire.NameAllowed($"a{(char)unit}b") == allowed[unit], $"U+{unit:X4}");
        Assert.True(Wire.NameAllowed(new string('书', 48)));
        Assert.False(Wire.NameAllowed(new string('书', 49)));
        Assert.False(Wire.NameAllowed(" 前缀"));
        Assert.False(Wire.NameAllowed("后缀 "));
    }

    [Fact]
    public void SamePortHintSurvivesPreviewAndExplainsTheActualListener()
    {
        var offer = new Client.Share(1, new string('a',64), new string('b',64),
            new string('c',32), 1, "Notes", "tcp", PreferredPort:8080);
        static string Encode(Client.Share s) => "awa1." + System.Buffers.Text.Base64Url.EncodeToString(
            JsonSerializer.SerializeToUtf8Bytes(s, Client.AgentJson.Default.Share));
        Assert.Equal(offer, Client.Share.Preview(Encode(offer)));
        foreach (int invalid in new[] { -1, 0, 65536 })
            Assert.Throws<FormatException>(() => Client.Share.Preview(Encode(offer with { PreferredPort=invalid })));
        var original = offer with { PreferredPort=null };
        Assert.Equal(original, Client.Share.Preview(Encode(original)));

        var entry = new Client.Access("a", offer, "127.0.0.1:0", "127.0.0.1:8080", true, "auto", null);
        Assert.Contains("两端均使用端口 8080", Client.Dashboard.PortNote(entry));
        var fallback = entry with { Bound="127.0.0.1:51823" };
        Assert.Contains("8080 不可用，已自动分配 51823", Client.Dashboard.PortNote(fallback));
        Assert.DoesNotContain("自动分配", Client.Dashboard.PortNote(fallback with { Listen=fallback.Bound! }));
        Assert.DoesNotContain("自动分配", Client.Dashboard.PortNote(fallback with { Share=original }));

        var json = Client.AgentJson.Default.Request;
        Assert.True(JsonSerializer.SerializeToElement(new Client.Request("publish") { SamePort=true }, json)
            .GetProperty("samePort").GetBoolean());
        Assert.False(JsonSerializer.SerializeToElement(new Client.Request("permit") { SamePort=false }, json)
            .GetProperty("samePort").GetBoolean());
        Assert.False(JsonSerializer.SerializeToElement(new Client.Request("permit"), json)
            .TryGetProperty("samePort", out _));
    }

    [Fact]
    public void ClientPreviewMatchesSharedCodes()
    {
        using var vectors = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "share-v1.json")));
        foreach (var vector in vectors.RootElement.EnumerateArray())
        {
            string code = vector.GetProperty("code").GetString()!;
            var failure = Record.Exception(() => Client.Share.Preview(code));
            if (vector.GetProperty("valid").GetBoolean())
            {
                Assert.Null(failure);
                var value = Client.Share.Preview(code);
                Assert.Equal(vector.GetProperty("case").GetString(), value.Protocol);
                Assert.Equal(value.Protocol == "tcp" ? "书房 NAS-1" : "Café ٣ (v2)", value.Name);
            }
            else
            {
                Assert.True(failure is FormatException or JsonException,
                    $"Unexpected preview result for {vector.GetProperty("case").GetString()}");
            }
        }
    }

    [Fact]
    public void ClientPreviewsTheActualIssuerAndRejectsModifiedEncodings()
    {
        var home = Directory.CreateTempSubdirectory("awa-invite-");
        try
        {
            var registry = Registry.Initialize(Path.Combine(home.FullName, "center"),
                new Instance("https://127.0.0.1:7443", "127.0.0.1", 7443, true, 120));
            var ticket = registry.Invite();
            static string ToJson(Invitation t) => JsonSerializer.Serialize(t, JsonSerializerOptions.Web);
            var (read, fingerprint) = Client.Invitation.Preview(ToJson(ticket));
            Assert.Equal(registry.Fingerprint, fingerprint);
            Assert.Equal(ticket.Token, read.Token);
            Assert.Equal(ticket.Endpoint, read.Endpoint);
            Assert.Throws<FormatException>(() => Client.Invitation.Preview(ToJson(
                ticket with { Root = ticket.Root.Insert(4, " ") })));
            foreach (var text in new[] { "https://127.0.0.1:0", "https://127.0.0.1:7443/..",
                "https://@127.0.0.1", "https://localhost:", @"https://host\", "https://[fe80::1%25wlan0]" })
            {
                Assert.Throws<FormatException>(() => Client.Invitation.Preview(ToJson(ticket with { Endpoint = text })));
                Assert.Throws<ArgumentException>(() => Registry.EndpointOrigin(text));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            home.Delete(true);
        }
    }
}
