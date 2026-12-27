using System.Text.Json;
using AwaConnect.Server;
using Xunit;
using Client = AwaConnect.UI;

namespace AwaConnect.Tests;

public sealed class FormatTests
{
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
              "ipv4":{"provider":"custom","state":"ready","peers":{"phone":"verified"}}},
              "personal":{"helper":{"address":"192.0.2.1:7460","fingerprint":"test","connected":true,
                "observed":["phone"],"active":[],"coordinated":true,"observedIpv4":true}}}}
            """;
        var status=JsonSerializer.Deserialize(json,Client.AgentJson.Default.StatusReply)!.Data!;
        var ipv4=Assert.IsType<Client.Ipv4Discovery>(status.Nat!.Ipv4);
        Assert.Equal("已获取公网地址",Client.Dashboard.ProbeStatus(ipv4));
        Assert.Equal("曾验证可达",Client.Dashboard.CandidateStatus(ipv4.Peers["phone"]));
        Assert.True(status.Personal.Helper is {Coordinated:true,ObservedIpv4:true,Relay:false});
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
