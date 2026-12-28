using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AwaConnect.Server;
using Xunit;

namespace AwaConnect.Tests;

// Observe the actual serialized frames. A pong from the same outgoing channel
// fences all earlier events, so negative assertions need no arbitrary sleeps.
public sealed class BrokerTests : IAsyncLifetime
{
    private readonly string root = Directory.CreateTempSubdirectory("awa-control-").FullName;
    private readonly Registry registry;
    private readonly Certificates authority;
    private readonly Broker broker;
    private readonly List<ChannelSocket> sockets = [];
    private const string Sid = "1032547698badcfe1032547698badcfe";
    private const string Mapping = "0123456789abcdef0123456789abcdef";

    public BrokerTests()
    {
        registry = Registry.Initialize(Path.Combine(root, "center"),
            new("https://127.0.0.1:7443", "127.0.0.1", 7443, true, 120));
        authority = new Certificates(registry.Home);
        broker = new(registry);
    }

    private sealed class ChannelSocket : WebSocket
    {
        private readonly Channel<Signal> frames = Channel.CreateUnbounded<Signal>();
        private readonly Queue<(byte[] Data, WebSocketMessageType Type, bool Last)> incoming = [];
        private readonly TaskCompletionSource<WebSocketReceiveResult> stopped =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => stopped.Task.IsCompleted ? WebSocketState.Aborted : WebSocketState.Open;
        public override string SubProtocol => Wire.Version;
        public required Control Controller { get; set; }
        public required Task Completion { get; set; }
        public WebSocketCloseStatus? SentCode { get; private set; }
        public string? SentReason { get; private set; }
        public bool StallClosing { get; set; }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type,
            bool endOfMessage, CancellationToken token)
        {
            Assert.Equal(WebSocketMessageType.Text, type);
            Assert.True(endOfMessage);
            var frame = JsonSerializer.Deserialize<Signal>(buffer.AsSpan(), Wire.Json);
            Assert.NotNull(frame);
            frames.Writer.TryWrite(frame);
            return Task.CompletedTask;
        }

        public async Task<Signal[]> DrainAsync(Broker broker, bool includeRoster = false)
        {
            var fence = Guid.NewGuid().ToString("N")[..16];
            broker.Receive(Controller, new("ping") { Nonce = fence });
            List<Signal> batch = [];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var frame = await frames.Reader.ReadAsync(timeout.Token);
                if (frame.Op == "pong" && frame.Nonce == fence) return [.. batch];
                if (frame.Op != "hello" && (includeRoster || frame.Op != "roster")) batch.Add(frame);
            }
        }

        public void Enqueue(string data, bool end = true, WebSocketMessageType type = WebSocketMessageType.Text) =>
            incoming.Enqueue((Encoding.UTF8.GetBytes(data), type, end));

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
        {
            if (!incoming.TryDequeue(out var packet)) return stopped.Task.WaitAsync(token);
            packet.Data.CopyTo(buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(packet.Data.Length, packet.Type, packet.Last));
        }
        public override void Abort() => stopped.TrySetResult(new(0, WebSocketMessageType.Close, true));
        public override void Dispose() => Abort();
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            throw new NotSupportedException();
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token)
        {
            SentCode = status;
            SentReason = description;
            return StallClosing ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask;
        }
    }

    private ChannelSocket Connect(string? existing = null, long? expires = null, string? run = null, bool traversal = false, bool wide = false,
        bool reciprocal = false, bool adaptive = false, bool rotating = false, bool single = false, bool expanded = false,
        bool sharedObserver = false)
    {
        if (existing == null)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=Test", key, HashAlgorithmName.SHA256);
            var device = registry.Enroll(new(registry.Invite().Token, $"station-{sockets.Count}",
                Convert.ToBase64String(request.CreateSigningRequest())), authority);
            Assert.NotNull(device);
            Assert.True(registry.Transition(device.Id, "approved"));
            existing = device.Id;
        }
        var socket = new ChannelSocket { Controller = null!, Completion = Task.CompletedTask };
        var controller = new Control(existing, socket, expires ?? Wire.Now + 3600, run)
        {
            Traversal = traversal, WideTraversal = wide, ReciprocalV2 = reciprocal, AdaptiveChecks = adaptive,
            RotatingChecks = rotating, SingleObserverChecks = single, ExpandedChecks = expanded,
            SharedObserver = sharedObserver, Extended = expanded || sharedObserver
        };
        socket.Controller = controller;
        sockets.Add(socket);
        broker.Add(controller);
        socket.Completion = controller.RunAsync(broker.Receive, CancellationToken.None);
        return socket;
    }

    private static Signal Open(ChannelSocket target, string mode = "auto") => new("open")
    {
        Sid = Sid, Peer = target.Controller.Id, Mapping = Mapping, Revision = 7, Protocol = "tcp", Mode = mode
    };
    private static Signal Accept() => new("accept")
    {
        Sid = Sid, Candidates = ["192.0.2.3:55001", "[2001:db8::3]:59000"], Relay = true
    };

    [Fact]
    public async Task TraversalUsesOnlyObservedPortsOfTheGrantedPair()
    {
        var source = Connect(traversal: true);
        var target = Connect(traversal: true);
        var other = Connect(traversal: true);
        broker.AlternatePort = 7445;
        var a = IPAddress.Parse("192.0.2.7");
        var b = IPAddress.Parse("198.51.100.16");
        Assert.True(broker.Observe(source.Controller.Probe, new(a, 49001)));
        Assert.True(broker.Observe(source.Controller.Probe, new(a, 49023), true));
        Assert.True(broker.Observe(target.Controller.Probe, new(b, 49003)));
        Assert.True(broker.Observe(target.Controller.Probe, new(b, 49003), true));
        var request = new Signal("traverse") { Sid = Sid, Round = 1 };
        broker.Receive(source.Controller, Open(target) with
        {
            Protocol = "catalog", Revision = 1, Traversal = 1, Candidates = ["10.0.0.3:45000"]
        });
        broker.Receive(source.Controller, request);
        Assert.Equal(["observed", "observedAlt", "offer"], (await target.DrainAsync(broker)).Select(m => m.Op));
        broker.Receive(target.Controller, Accept() with { Traversal = 1 });
        broker.Receive(other.Controller, request);
        broker.Receive(target.Controller, request);
        broker.Receive(source.Controller, request with { Round = 2 });
        var ready = await source.DrainAsync(broker);
        Assert.Equal(["observed", "observedAlt", "grant", "ready"], ready.Select(m => m.Op));
        Assert.Equal(1, ready[^1].Traversal);
        Assert.Equal(["grant", "punch"], (await target.DrainAsync(broker)).Select(m => m.Op));
        broker.Receive(source.Controller, request);
        broker.Receive(source.Controller, request);
        var s = Assert.Single(await source.DrainAsync(broker));
        var t = Assert.Single(await target.DrainAsync(broker));
        Assert.Equal("checkRound", s.Op);
        Assert.Equal("checkRound", t.Op);
        Assert.Equal(s.Nonce, t.Nonce);
        Assert.Equal("same", s.NatProfile);
        Assert.Equal("changed", t.NatProfile);
        Assert.Equal(["198.51.100.16:49003"], Assert.IsType<string[]>(s.Candidates));
        Assert.Equal(["192.0.2.7:49001"], Assert.IsType<string[]>(t.Candidates));
        Assert.Equal(7, s.Nonces!.Length);
        Assert.Equal(7, t.Nonces!.Length);
        Assert.Equal(14, s.Nonces.Concat(t.Nonces).Distinct().Count());
        Assert.False(broker.Observe(s.Nonces[0], new(b, 55000)));
        Assert.False(broker.Observe(s.Nonces[0], new(a, 55000), true));
        Assert.False(broker.Observe(s.Nonces[0], new(a, 52)));
        Assert.False(broker.Observe(s.Nonces[0], new(a, 49001)));
        for (int i = 6; i >= 0; i--)
        {
            Assert.True(broker.Observe(s.Nonces[i], new(a, 55000+i)));
            Assert.False(broker.Observe(s.Nonces[i], new(a, 56000+i)));
            Assert.True(broker.Observe(t.Nonces[i], new(b, 57000+i)));
        }
        var first = Assert.Single(await source.DrainAsync(broker));
        Assert.Equal("checkPeers", first.Op);
        Assert.Equal(s.Nonce, first.Nonce);
        Assert.Equal(Enumerable.Range(55000, 7).Select(n => (ushort)n), first.Ports);
        Assert.Equal(7, first.Candidates!.Length);
        Assert.All(first.Candidates, addr => Assert.StartsWith("198.51.100.16:",addr));
        Assert.Empty(await other.DrainAsync(broker));
    }

    [Theory]
    [InlineData("both-rewritten", true)]
    [InlineData("one-rewritten", true)]
    [InlineData("both-preserved", false)]
    [InlineData("ambiguous", false)]
    [InlineData("missing", false)]
    [InlineData("different-witness", false)]
    [InlineData("old", false)]
    [InlineData("small", false)]
    [InlineData("alternate-unreachable", false)]
    [InlineData("updated", false)]
    public async Task SingleObserverNeverInventsMappingEvidence(string scenario, bool paced)
    {
        if (scenario == "alternate-unreachable") broker.AlternatePort = 7445;
        var a = Connect(traversal: true, wide: true, reciprocal: true, adaptive: true, rotating: true, single: true);
        var b = Connect(traversal: true, wide: scenario != "small", reciprocal: true, adaptive: true,
            rotating: true, single: scenario != "old");
        Assert.True(broker.Observe(a.Controller.Probe, new(IPAddress.Parse("192.0.2.5"), 41001)));
        Assert.True(broker.Observe(b.Controller.Probe, new(IPAddress.Parse("198.51.100.7"), 41003)));
        string left = scenario == "both-preserved" ? "10.0.0.5:41001" : "10.0.0.5:51001";
        string[] right = scenario switch
        {
            "missing" => ["198.51.100.7:41003"],
            "ambiguous" => ["198.51.100.7:41003", "192.168.1.5:51003", "192.168.1.6:52003"],
            "different-witness" => ["198.51.100.8:41003", "10.0.0.7:51003"],
            "one-rewritten" or "both-preserved" => ["198.51.100.7:41003", "172.16.0.3:41003"],
            _ => ["198.51.100.7:41003", "192.168.1.5:51003"]
        };
        broker.Receive(a.Controller, Open(b) with
        {
            Protocol = "catalog", Revision = 1, Traversal = 1, Candidates = ["192.0.2.5:41001", left]
        });
        broker.Receive(b.Controller, Accept() with { Traversal = 1, Candidates = right });
        if (scenario == "updated") a.Controller.Observed[0] = "192.0.2.5:44001";
        broker.Receive(a.Controller, new Signal("traverse") { Sid = Sid, Round = 1 });
        var caller = Assert.Single(await a.DrainAsync(broker), x => x.Op == "checkRound");
        var peer = Assert.Single(await b.DrainAsync(broker), x => x.Op == "checkRound");
        Assert.Equal(paced ? 6 : 2, caller.Traversal);
        Assert.Equal(caller.Traversal, peer.Traversal);
        Assert.Equal(paced ? 23 : 7, caller.Nonces!.Length);
        Assert.Equal(caller.Nonces.Length, peer.Nonces!.Length);
        Assert.Null(caller.NatProfile);
        Assert.Null(peer.NatProfile);
        Assert.Equal(b.Controller.Observed[0], Assert.Single(caller.Candidates!));
        Assert.Equal(a.Controller.Observed[0], Assert.Single(peer.Candidates!));
    }

    [Theory]
    [InlineData(true, true, 0, 7, 40)]
    [InlineData(false, true, 0, 4, 23)]
    [InlineData(true, false, 0, 4, 23)]
    [InlineData(true, true, 6, 4, 23)]
    public async Task ExpandedChecksRequireBothOptInsAndBothBudgets(
        bool callerEnabled, bool peerEnabled, int prior, int plan, int count)
    {
        broker.AlternatePort = 7445;
        var a = Connect(traversal: true, wide: true, reciprocal: true, adaptive: true, rotating: true, expanded: callerEnabled);
        var b = Connect(traversal: true, wide: true, reciprocal: true, adaptive: true, rotating: true, expanded: peerEnabled);
        long now = Environment.TickCount64;
        for (int i = 0; i < prior; i++) b.Controller.RecordExpansion(now);
        var left = IPAddress.Parse("192.0.2.5");
        var right = IPAddress.Parse("198.51.100.7");
        Assert.True(broker.Observe(a.Controller.Probe, new(left, 41001)));
        Assert.True(broker.Observe(b.Controller.Probe, new(right, 41003)));
        Assert.True(broker.Observe(a.Controller.Probe, new(left, 42001), true));
        Assert.True(broker.Observe(b.Controller.Probe, new(right, 42003), true));
        broker.Receive(a.Controller, Open(b) with
        {
            Protocol = "catalog", Revision = 1, Traversal = 1, Candidates = ["192.0.2.5:41001"]
        });
        broker.Receive(b.Controller, Accept() with { Traversal = 1 });
        broker.Receive(a.Controller, new("traverse") { Sid = Sid, Round = 1 });
        var caller = Assert.Single(await a.DrainAsync(broker), x => x.Op == "checkRound");
        var peer = Assert.Single(await b.DrainAsync(broker), x => x.Op == "checkRound");
        Assert.Equal(plan, caller.Traversal);
        Assert.Equal(plan, peer.Traversal);
        Assert.Equal(count, caller.Nonces!.Length);
        Assert.Equal(count, peer.Nonces!.Length);
        Assert.Equal(2 * count, caller.Nonces.Concat(peer.Nonces).Distinct().Count());
        for (int i = 0; i < count; i++)
        {
            Assert.False(broker.Observe(caller.Nonces[i], new(right, 45000 + i)));
            Assert.True(broker.Observe(caller.Nonces[i], new(left, 45000 + i)));
            Assert.False(broker.Observe(caller.Nonces[i], new(left, 46000 + i)));
            Assert.True(broker.Observe(peer.Nonces[i], new(right, 47000 + i)));
        }
        var received = Assert.Single(await a.DrainAsync(broker), m => m.Op == "checkPeers");
        Assert.Equal(Enumerable.Range(47000, count).Select(p => $"{right}:{p}"), received.Candidates);
        Assert.Equal(Enumerable.Range(45000, count).Select(p => (ushort)p), received.Ports);
        if (prior == 6)
        {
            Assert.False(b.Controller.CanExpand(now + 29_999));
            Assert.True(b.Controller.CanExpand(now + 30_000));
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SharedObserverAcceptsOnlyThePublishedListenerAndClearsOldEvidence(
        bool expanded, bool sharedObserver)
    {
        var current = Connect(traversal: true, expanded: expanded, sharedObserver: sharedObserver);
        var old = Connect(traversal: true);
        var c = current.Controller;
        Assert.Equal(expanded, c.CanExpand(Environment.TickCount64));
        var endpoint = new IPEndPoint(IPAddress.Parse("192.0.2.9"), 42314);
        Assert.False(broker.Observe(c.Probe, endpoint, true, 7444));
        Assert.True(broker.PublishQuic(7444, persist: false));
        var config = Assert.Single(await current.DrainAsync(broker), s => s.Op == "relayConfig");
        Assert.Equal(7444, config.StunAltPort);
        Assert.False(broker.Observe(c.Probe, endpoint, false, 7444));
        Assert.False(broker.Observe(c.Probe, endpoint, true, 7445));
        Assert.False(broker.Observe(old.Controller.Probe, endpoint, true, 7444));
        Assert.False(broker.Observe("ffffffffffffffffffffffff", endpoint, true, 7444));
        Assert.True(broker.Observe(c.Probe, endpoint, true, 7444));
        Assert.False(broker.Observe(c.Probe, endpoint, true, 7444));
        Assert.Equal(endpoint.ToString(), c.AltObserved);
        Assert.True(broker.PublishQuic(7446, persist: false));
        Assert.Null(c.AltObserved);
        Assert.False(broker.Observe(c.Probe, endpoint, true, 7444));
        Assert.True(broker.Observe(c.Probe, endpoint, true, 7446));
        Assert.True(broker.PublishQuic(0, persist: false));
        Assert.Null(c.AltObserved);
        Assert.False(broker.Observe(c.Probe, endpoint, true, 7446));
        broker.AlternatePort = 7445;
        Assert.True(broker.PublishQuic(7444, persist: false));
        Assert.False(broker.Observe(c.Probe, endpoint, true, 7444));
        Assert.True(broker.Observe(c.Probe, endpoint, true));
        Assert.True(broker.PublishQuic(0, persist: false));
        Assert.Equal(endpoint.ToString(), c.AltObserved);
    }

    [Theory]
    [InlineData("asymmetric", true)]
    [InlineData("both-stable", false)]
    [InlineData("both-changing", false)]
    [InlineData("new-both", true)]
    [InlineData("new-one", true)]
    [InlineData("old-initiator", false)]
    [InlineData("missing", false)]
    [InlineData("old", false)]
    [InlineData("small", false)]
    [InlineData("stale", false)]
    [InlineData("other-exit", false)]
    public async Task LargerFirstCheckRequiresACompatiblePairAndFreshEvidence(string scenario, bool wide)
    {
        broker.AlternatePort = 7445;
        var a = Connect(traversal: true, wide: true, reciprocal: true, adaptive: true, rotating: scenario != "old-initiator");
        var b = Connect(traversal: true, wide: scenario != "small", reciprocal: true, adaptive: scenario != "old",
            rotating: scenario is not ("both-changing" or "asymmetric"));
        var left = IPAddress.Parse("192.0.2.5");
        var right = IPAddress.Parse("198.51.100.7");
        Assert.True(broker.Observe(a.Controller.Probe, new(left, 41001)));
        Assert.True(broker.Observe(b.Controller.Probe, new(right, 41003)));
        Assert.True(broker.Observe(a.Controller.Probe, new(left, scenario == "both-stable" ? 41001 : 42001), true));
        if (scenario != "missing")
            Assert.True(broker.Observe(b.Controller.Probe, new(right, scenario is "both-changing" or "new-both" or "old-initiator" ? 42003 : 41003), true));
        if (scenario == "stale") b.Controller.AltAt -= 40000;
        if (scenario == "other-exit") a.Controller.AltObserved = "192.0.2.9:42001";
        broker.Receive(a.Controller, Open(b) with
        {
            Protocol = "catalog", Revision = 1, Traversal = 1, Candidates = ["192.0.2.5:41001"]
        });
        broker.Receive(b.Controller, Accept() with { Traversal = 1 });
        broker.Receive(a.Controller, new Signal("traverse") { Sid = Sid, Round = 1 });
        var caller = Assert.Single(await a.DrainAsync(broker), x => x.Op == "checkRound");
        var peer = Assert.Single(await b.DrainAsync(broker), x => x.Op == "checkRound");
        Assert.Equal(caller.Nonce, peer.Nonce);
        Assert.Equal(scenario switch { "new-both" => 4, "new-one" => 5, _ => wide ? 3 : 2 }, caller.Traversal);
        Assert.Equal(caller.Traversal, peer.Traversal);
        Assert.Equal(wide ? 23 : 7, caller.Nonces!.Length);
        Assert.Equal(caller.Nonces.Length, peer.Nonces!.Length);
        Assert.Empty(caller.Nonces.Intersect(peer.Nonces));
        if (wide)
        {
            Assert.Equal(scenario == "new-both" ? "changed" : "same", caller.NatProfile);
            Assert.Equal("changed", peer.NatProfile);
        }
        if (scenario == "other-exit") Assert.Null(peer.NatProfile);
        if (scenario is "new-both" or "new-one" or "asymmetric")
        {
            for (int i = 0; i < caller.Nonces.Length; ++i)
            {
                Assert.True(broker.Observe(caller.Nonces[i], new(left, 49000 + i)));
                Assert.True(broker.Observe(peer.Nonces[i], new(right, 50000 + i)));
            }
            await Task.Delay(900);
            broker.Receive(a.Controller, new("traverse") { Sid = Sid, Round = 2 });
            var again = Assert.Single(await a.DrainAsync(broker), f => f.Op == "checkRound");
            var partner = Assert.Single(await b.DrainAsync(broker), f => f.Op == "checkRound");
            Assert.Equal(scenario switch { "new-both" => 4, "new-one" => 5, _ => 3 }, again.Traversal);
            Assert.Equal(again.Traversal, partner.Traversal);
            Assert.NotEqual(again.Nonce, caller.Nonce);
            Assert.Equal(23, again.Nonces!.Length);
            Assert.Empty(again.Nonces.Intersect(caller.Nonces));
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CheckCooldownIsBoundedAndOnlySentToCompatibleDevices(bool callerV2, bool peerV2)
    {
        var a = Connect(traversal: true, reciprocal: callerV2);
        var b = Connect(traversal: true, reciprocal: peerV2);
        Assert.True(broker.Observe(a.Controller.Probe, new(IPAddress.Parse("192.0.2.5"), 41001)));
        Assert.True(broker.Observe(b.Controller.Probe, new(IPAddress.Parse("198.51.100.7"), 41003)));
        broker.Receive(a.Controller, Open(b) with
        {
            Protocol = "catalog", Revision = 1, Traversal = 1, Candidates = ["192.0.2.5:41001"]
        });
        broker.Receive(b.Controller, Accept() with { Traversal = 1 });
        await a.DrainAsync(broker);
        await b.DrainAsync(broker);
        long start = Environment.TickCount64;
        a.Controller.NextCheck = start + 500;
        b.Controller.NextCheck = start + 3100;
        var request = new Signal("traverse") { Sid = Sid, Round = 1 };
        broker.Receive(a.Controller, request);
        broker.Receive(a.Controller, request);
        bool enabled = callerV2 && peerV2;
        foreach (var client in new[] { a, b })
        {
            var frames = await client.DrainAsync(broker);
            if (!enabled) { Assert.Empty(frames); continue; }
            var wait = Assert.Single(frames);
            Assert.Equal("checkWait", wait.Op);
            Assert.Equal(Sid, wait.Sid);
            Assert.Equal(1, wait.Round);
            Assert.InRange(wait.RetryAfterMs!.Value, 1, 3100);
            Assert.True(wait.RetryAfterMs >= b.Controller.NextCheck - Environment.TickCount64);
            Assert.Null(wait.Nonces);
            Assert.Null(wait.Candidates);
        }
        Assert.Equal(start + 500, a.Controller.NextCheck);
        Assert.Equal(start + 3100, b.Controller.NextCheck);
        // Let the larger of the two cooldowns expire without sleeping.
        a.Controller.NextCheck = b.Controller.NextCheck = Environment.TickCount64 - 1;
        broker.Receive(a.Controller, request);
        foreach (var client in new[] { a, b })
        {
            var grant = Assert.Single(await client.DrainAsync(broker));
            Assert.Equal("checkRound", grant.Op);
            Assert.Equal(enabled ? 2 : (int?)null, grant.Traversal);
            Assert.Null(grant.RetryAfterMs);
            Assert.Equal(7, grant.Nonces!.Length);
        }
    }

    [Fact]
    public async Task PartialObservationsAreExchangedWithoutARegistryPoll()
    {
        // This fixture does not start the roster worker.
        var a = Connect(traversal: true);
        var b = Connect(traversal: true);
        var first = IPAddress.Parse("192.0.2.5");
        var other = IPAddress.Parse("198.51.100.7");
        Assert.True(broker.Observe(a.Controller.Probe, new(first, 41001)));
        Assert.True(broker.Observe(b.Controller.Probe, new(other, 41003)));
        broker.Receive(a.Controller, Open(b) with
        {
            Protocol = "catalog", Revision = 1, Traversal = 1, Candidates = ["192.0.2.5:41001"]
        });
        broker.Receive(b.Controller, Accept() with { Traversal = 1 });
        broker.Receive(a.Controller, new("traverse") { Sid = Sid, Round = 1 });
        var source = Assert.Single(await a.DrainAsync(broker), m => m.Op == "checkRound");
        var target = Assert.Single(await b.DrainAsync(broker), m => m.Op == "checkRound");
        Assert.True(broker.Observe(source.Nonces![2], new(first, 49000)));
        Assert.True(broker.Observe(target.Nonces![4], new(other, 49010)));
        await Task.Delay(540);
        var received = Assert.Single(await a.DrainAsync(broker));
        Assert.Equal("checkPeers", received.Op);
        Assert.Equal(new ushort[] {0, 0, 49000, 0, 0, 0, 0}, received.Ports);
        Assert.Equal("198.51.100.7:49010", Assert.Single(received.Candidates!));
        Assert.Equal("192.0.2.5:49000", Assert.Single(Assert.Single(await b.DrainAsync(broker)).Candidates!));
        Assert.False(broker.Observe(source.Nonces![0], new(first, 49001)));
    }

    [Theory]
    [InlineData(false, true, 7)]
    [InlineData(true, false, 7)]
    [InlineData(true, true, 23)]
    public async Task SecondRoundRespectsBothSocketLimits(bool callerWide, bool peerWide, int extra)
    {
        var a = Connect(traversal: true, wide: callerWide);
        var b = Connect(traversal: true, wide: peerWide);
        var first = IPAddress.Parse("192.0.2.5");
        var other = IPAddress.Parse("198.51.100.7");
        Assert.True(broker.Observe(a.Controller.Probe, new(first, 41001)));
        Assert.True(broker.Observe(b.Controller.Probe, new(other, 41003)));
        broker.Receive(a.Controller, Open(b) with
        {
            Protocol = "catalog", Revision = 1, Traversal = 1, Candidates = ["192.0.2.5:41001"]
        });
        broker.Receive(b.Controller, Accept() with { Traversal = 1 });
        broker.Receive(a.Controller, new("traverse") { Sid = Sid, Round = 1 });
        var s = Assert.Single(await a.DrainAsync(broker), x => x.Op == "checkRound");
        var t = Assert.Single(await b.DrainAsync(broker), x => x.Op == "checkRound");
        Assert.Equal(7, s.Nonces!.Length);
        Assert.Equal(7, t.Nonces!.Length);
        for (int i = 0; i < 7; i++)
        {
            Assert.True(broker.Observe(s.Nonces[i], new(first, 49000 + i)));
            Assert.True(broker.Observe(t.Nonces[i], new(other, 49010 + i)));
        }
        await Task.Delay(900);
        broker.Receive(a.Controller, new("traverse") { Sid = Sid, Round = 2 });
        var next = Assert.Single(await a.DrainAsync(broker), x => x.Op == "checkRound");
        var peer = Assert.Single(await b.DrainAsync(broker), x => x.Op == "checkRound");
        Assert.Equal(extra, next.Nonces!.Length);
        Assert.Equal(extra, peer.Nonces!.Length);
        Assert.NotEqual(s.Nonce, next.Nonce);
        Assert.Equal(next.Nonce, peer.Nonce);
        Assert.Empty(s.Nonces.Concat(t.Nonces).Intersect(next.Nonces.Concat(peer.Nonces)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyOrFinishedSessionsCannotSupplyMorePorts(bool capable)
    {
        var a = Connect(traversal: true);
        var b = Connect(traversal: capable);
        var first = IPAddress.Parse("192.0.2.3");
        Assert.True(broker.Observe(a.Controller.Probe, new(first, 58001)));
        Assert.True(broker.Observe(b.Controller.Probe, new(IPAddress.Parse("192.0.2.4"), 48002)));
        broker.Receive(a.Controller, Open(b) with
        {
            Protocol = "catalog", Revision = 1, Traversal = 1, Candidates = ["192.0.2.3:58001"]
        });
        broker.Receive(b.Controller, Accept() with { Traversal = capable ? 1 : null });
        broker.Receive(a.Controller, new("traverse") { Sid = Sid, Round = 1 });
        var frames = await a.DrainAsync(broker);
        if (!capable)
        {
            Assert.Null(Assert.Single(frames, m => m.Op == "ready").Traversal);
            Assert.DoesNotContain(frames, m => m.Op == "checkRound");
            return;
        }
        var key = Assert.Single(frames, m => m.Op == "checkRound").Nonces![0];
        broker.Receive(a.Controller, new("close") { Sid = Sid });
        Assert.False(broker.Observe(key, new(first, 58022)));
    }

    [Fact]
    public async Task SharedRostersPreserveEachPresenceChangeInOrder()
    {
        var first = Connect();
        var second = Connect();
        broker.Remove(second.Controller);
        var frames = await first.DrainAsync(broker, includeRoster: true);
        Assert.Equal(3, frames.Length);
        Assert.All(frames, frame => Assert.Equal("roster", frame.Op));
        Assert.True(Assert.Single(frames[0].Devices!).Online);
        var together = frames[1].Devices!;
        Assert.Equal(2, together.Length);
        Assert.All(together, member => Assert.True(member.Online));
        var after = frames[2].Devices!;
        Assert.True(Assert.Single(after, d => d.Id == first.Controller.Id).Online);
        Assert.False(Assert.Single(after, d => d.Id == second.Controller.Id).Online);
    }

    [Fact]
    public async Task RelayRequiresTheIntendedTargetAndEachRoleCanBeClaimedOnlyOnce()
    {
        var caller = Connect();
        long expiry = Wire.Now + 35;
        var target = Connect(expires: expiry);
        var observer = Connect();
        broker.Receive(caller.Controller, Open(target, "relay"));
        var proposal = Assert.Single(await target.DrainAsync(broker));
        Assert.Equal(new("offer")
        {
            Sid = Sid, Peer = caller.Controller.Id, Mapping = Mapping, Revision = 7, Protocol = "tcp", Mode = "relay"
        }, proposal);
        broker.Receive(observer.Controller, Accept());
        broker.Receive(caller.Controller, Accept());
        broker.Receive(target.Controller, new("relay") { Sid = Sid });
        Assert.Empty(await caller.DrainAsync(broker));
        Assert.Empty(await observer.DrainAsync(broker));
        Assert.Null(broker.Reserve(caller.Controller.Id, Sid));
        broker.Receive(target.Controller, Accept());
        broker.Receive(target.Controller, Accept());
        broker.Receive(caller.Controller, new("relay") { Sid = Sid });
        broker.Receive(observer.Controller, new("close") { Sid = Sid });
        var frames = await caller.DrainAsync(broker);
        Assert.Equal(["grant", "ready", "relay"], frames.Select(s => s.Op));
        Assert.All(frames, s => Assert.Equal(Sid, s.Sid));
        Assert.Equal(expiry, frames[0].Until);
        Assert.Equal(target.Controller.Id, frames[1].Peer);
        Assert.Null(frames[1].Candidates);
        Assert.True(frames[1].Relay);
        Assert.Equal(["grant", "relay"], (await target.DrainAsync(broker)).Select(s => s.Op));
        Assert.Null(broker.Reserve(observer.Controller.Id, Sid));
        var left = broker.Reserve(caller.Controller.Id, Sid);
        var right = broker.Reserve(target.Controller.Id, Sid);
        Assert.NotNull(left);
        Assert.NotNull(right);
        Assert.True(left.Value.Item2);
        Assert.False(right.Value.Item2);
        Assert.Same(left.Value.Item1, right.Value.Item1);
        Assert.Null(broker.Reserve(caller.Controller.Id, Sid));
        Assert.Null(broker.Reserve(target.Controller.Id, Sid));
        broker.Receive(caller.Controller, new("finish") { Sid = Sid });
        broker.Receive(caller.Controller, new("finish") { Sid = Sid });
        Assert.False(left.Value.Item1.Stopped);
        broker.Receive(target.Controller, new("finish") { Sid = Sid });
        Assert.True(left.Value.Item1.Stopped);
        Assert.Equal(new("end") { Sid = Sid, Code = "closed" }, Assert.Single(await caller.DrainAsync(broker)));
    }

    [Fact]
    public async Task DeniedOrClosedSessionRejectsLateAcceptRenewAndReplay()
    {
        var source = Connect();
        var target = Connect();
        var proposal = Open(target);
        broker.Receive(source.Controller, proposal);
        Assert.Equal("offer", Assert.Single(await target.DrainAsync(broker)).Op);
        broker.Receive(target.Controller, new("deny") { Sid = Sid });
        broker.Receive(target.Controller, Accept());
        broker.Receive(source.Controller, new("renew") { Sid = Sid });
        broker.Receive(source.Controller, new("relay") { Sid = Sid });
        broker.Receive(source.Controller, proposal);
        var errors = await source.DrainAsync(broker);
        Assert.Equal(["forbidden", "invalid"], errors.Select(s => s.Code));
        Assert.All(errors, error => Assert.Equal("end", error.Op));
        Assert.Equal(new("end") { Sid = Sid, Code = "forbidden" }, Assert.Single(await target.DrainAsync(broker)));
        Assert.Null(broker.Reserve(source.Controller.Id, Sid));
    }

    [Fact]
    public async Task DisplacedOrRevokedControlCannotResumeOrAuthorizeAFlow()
    {
        var source = Connect();
        var old = Connect();
        broker.Receive(source.Controller, Open(old));
        var replacement = Connect(old.Controller.Id);
        broker.Receive(old.Controller, Accept());
        broker.Receive(replacement.Controller, Accept());
        Assert.Equal(WebSocketState.Aborted, old.State);
        Assert.Equal("superseded", Assert.Single(await source.DrainAsync(broker)).Code);
        Assert.Empty(await replacement.DrainAsync(broker));
        string next = Guid.NewGuid().ToString("N");
        broker.Receive(source.Controller, Open(replacement) with { Sid = next });
        Assert.Equal(next, Assert.Single(await replacement.DrainAsync(broker)).Sid);
        Assert.True(registry.Transition(replacement.Controller.Id, "revoked"));
        broker.Receive(replacement.Controller, Accept() with { Sid = next });
        Assert.Equal(new("end") { Sid = next, Code = "forbidden" }, Assert.Single(await source.DrainAsync(broker)));
        Assert.Null(broker.Reserve(source.Controller.Id, next));
    }

    [Fact]
    public async Task RevokingADeviceSendsExplicitCloseWithoutWaitingForItsNetwork()
    {
        var lagging = Connect();
        var remaining = Connect();
        var removed = Connect();
        lagging.StallClosing = true;
        Assert.Empty(await lagging.DrainAsync(broker));
        Assert.Empty(await removed.DrainAsync(broker));
        Assert.True(registry.Transition(lagging.Controller.Id, "revoked"));
        Assert.True(registry.Transition(removed.Controller.Id, "revoked"));
        await broker.StartAsync(CancellationToken.None);
        try
        {
            await Task.WhenAll(lagging.Completion, removed.Completion).WaitAsync(TimeSpan.FromSeconds(4));
            foreach (var socket in new[] { lagging, removed })
            {
                Assert.Equal((WebSocketCloseStatus)4001, socket.SentCode);
                Assert.Equal("revoked", socket.SentReason);
                Assert.Equal(WebSocketState.Aborted, socket.State);
                Assert.False(broker.Observe(socket.Controller.Probe, new(IPAddress.Loopback, 55017)));
            }
            Assert.Empty(await remaining.DrainAsync(broker));
            Assert.Null(remaining.SentCode);
            Assert.Equal(WebSocketState.Open, remaining.State);
        }
        finally { await broker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ReconnectNeverTransfersFlowOwnershipOrRenewsAnOldGrant()
    {
        string run = Guid.NewGuid().ToString("N");
        var source = Connect(run: run);
        var target = Connect();
        broker.Receive(source.Controller, Open(target));
        broker.Receive(target.Controller, Accept());
        Assert.Equal(["grant", "ready"], (await source.DrainAsync(broker)).Select(p => p.Op));
        Assert.Equal(["offer", "grant"], (await target.DrainAsync(broker)).Select(p => p.Op));
        var replacement = Connect(source.Controller.Id, run: run);
        var changes = await target.DrainAsync(broker, includeRoster: true);
        Assert.Equal(["drain", "roster", "roster"], changes.Select(p => p.Op));
        Assert.Equal(new("drain") { Sid = Sid }, changes[0]);
        Assert.False(Assert.Single(changes[1].Devices!, d => d.Id == source.Controller.Id).Online);
        Assert.True(Assert.Single(changes[2].Devices!, d => d.Id == source.Controller.Id).Online);
        foreach (var node in new[] { source, replacement, target })
        {
            broker.Receive(node.Controller, new("renew") { Sid = Sid });
            broker.Receive(node.Controller, new("relay") { Sid = Sid });
            Assert.Null(broker.Reserve(node.Controller.Id, Sid));
        }
        Assert.Empty(await replacement.DrainAsync(broker));
        Assert.Empty(await target.DrainAsync(broker));
        var stranger = Connect(run: run);
        broker.Receive(stranger.Controller, new("close") { Sid = Sid });
        Assert.Empty(await target.DrainAsync(broker));
        broker.Receive(replacement.Controller, new("close") { Sid = Sid });
        Assert.Equal(new("end") { Sid = Sid, Code = "closed" }, Assert.Single(await target.DrainAsync(broker)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DifferentProcessAfterDisconnectRetiresTheOldGrantBeforeReappearing(bool restartSource)
    {
        var source = Connect(run: Guid.NewGuid().ToString("N"));
        var target = Connect(run: Guid.NewGuid().ToString("N"));
        var departed = restartSource ? source : target;
        var survivor = restartSource ? target : source;
        broker.Receive(source.Controller, Open(target) with { Protocol = "udp" });
        broker.Receive(target.Controller, Accept());
        Assert.Equal(["grant", "ready"], (await source.DrainAsync(broker)).Select(s => s.Op));
        Assert.Equal(["offer", "grant"], (await target.DrainAsync(broker)).Select(s => s.Op));
        broker.Remove(departed.Controller);
        Assert.Equal(new("drain") { Sid = Sid }, Assert.Single(await survivor.DrainAsync(broker)));

        // Neither another device nor a reconnect of the same process can
        // invalidate the surviving stream before the original deadline.
        var other = Connect(run: Guid.NewGuid().ToString("N"));
        var returning = Connect(departed.Controller.Id, run: departed.Controller.Run);
        Assert.Empty(await survivor.DrainAsync(broker));
        broker.Remove(returning.Controller);
        var replacement = Connect(departed.Controller.Id, run: Guid.NewGuid().ToString("N"));
        Assert.Equal(new("end") { Sid = Sid, Code = "superseded" }, Assert.Single(await survivor.DrainAsync(broker)));
        Assert.Empty(await other.DrainAsync(broker));
        Assert.Empty(await replacement.DrainAsync(broker));

        broker.Receive(replacement.Controller, new("renew") { Sid = Sid });
        broker.Receive(survivor.Controller, Open(replacement));
        Assert.Equal(new("end") { Sid = Sid, Code = "invalid" }, Assert.Single(await survivor.DrainAsync(broker)));
        Assert.Empty(await replacement.DrainAsync(broker));
    }

    [Fact]
    public async Task LosingControlBeforeBothUpgradesCancelsTheRelayReservation()
    {
        var source = Connect();
        var target = Connect();
        broker.Receive(source.Controller, Open(target, "relay"));
        broker.Receive(target.Controller, Accept());
        var reserved = broker.Reserve(source.Controller.Id, Sid);
        Assert.NotNull(reserved);
        Assert.False(reserved.Value.Item1.Connected);
        _ = await target.DrainAsync(broker);
        broker.Remove(source.Controller);
        Assert.True(reserved.Value.Item1.Stopped);
        Assert.Null(broker.Reserve(target.Controller.Id, Sid));
        Assert.Equal(new("end") { Sid = Sid, Code = "offline" }, Assert.Single(await target.DrainAsync(broker)));
    }

    [Fact]
    public async Task DiscoveryCompletesTheSameFamilyOnlyForTheAcceptedConnection()
    {
        var source = Connect();
        var target = Connect();
        var stranger = Connect();
        broker.Receive(source.Controller, Open(target) with { Candidates = ["10.0.0.10:4321"] });
        Assert.True(broker.Observe(source.Controller.Probe, System.Net.IPEndPoint.Parse("192.0.2.10:59001")));
        Assert.True(broker.Observe(source.Controller.Probe, System.Net.IPEndPoint.Parse("[2001:db8::7]:58000")));
        Assert.True(broker.Observe(stranger.Controller.Probe, System.Net.IPEndPoint.Parse("192.0.2.14:59003")));
        Assert.True(broker.Observe(target.Controller.Probe, System.Net.IPEndPoint.Parse("198.51.100.9:59002")));
        var frames = await target.DrainAsync(broker);
        Assert.Equal(["offer", "observed"], frames.Select(s => s.Op));
        Assert.Null(frames[0].Candidates);
        broker.Receive(target.Controller, Accept() with { Candidates = ["10.0.0.20:7821"] });
        var granted = await target.DrainAsync(broker);
        Assert.Equal(["grant", "punch"], granted.Select(s => s.Op));
        Assert.Equal(["10.0.0.10:4321", "192.0.2.10:59001"], Assert.IsType<string[]>(granted[1].Candidates));
        var ready = Assert.Single(await source.DrainAsync(broker), s => s.Op == "ready");
        Assert.Equal(["10.0.0.20:7821", "198.51.100.9:59002"], Assert.IsType<string[]>(ready.Candidates));
        Assert.Equal("observed", Assert.Single(await stranger.DrainAsync(broker)).Op);
    }

    [Fact]
    public async Task DiscoveryCannotWidenRelayOnlyOrUnqualifiedCandidates()
    {
        var source = Connect();
        var target = Connect();
        Assert.True(broker.Observe(source.Controller.Probe, System.Net.IPEndPoint.Parse("192.0.2.10:12345")));
        Assert.True(broker.Observe(target.Controller.Probe, System.Net.IPEndPoint.Parse("192.0.2.12:443")));
        broker.Receive(source.Controller, Open(target) with { Candidates = ["192.0.2.10:12345"] });
        broker.Receive(target.Controller, Accept() with { Candidates = ["10.0.0.20:7821"] });
        var punch = Assert.Single(await target.DrainAsync(broker), s => s.Op == "punch");
        Assert.Equal(["192.0.2.10:12345"], Assert.IsType<string[]>(punch.Candidates));
        var firstReady = Assert.Single(await source.DrainAsync(broker), s => s.Op == "ready");
        Assert.Equal(["10.0.0.20:7821"], Assert.IsType<string[]>(firstReady.Candidates));
        const string next = "aabbccddeeff00112233445566778899";
        broker.Receive(source.Controller, Open(target) with { Sid = next, Candidates = ["10.0.0.10:4321"] });
        broker.Receive(target.Controller, Accept() with { Sid = next, Candidates = [] });
        Assert.All(await target.DrainAsync(broker), s => Assert.Null(s.Candidates));
        var ready = Assert.Single(await source.DrainAsync(broker), s => s.Op == "ready");
        Assert.Empty(ready.Candidates!);
    }

    [Fact]
    public async Task InitialCandidatesAreReleasedAfterApprovalOnceAndOnlyToTheSelectedPeer()
    {
        var source = Connect();
        var target = Connect();
        var other = Connect();
        var request = Open(target) with { Candidates = ["192.0.2.10:45321", "[2001:db8::7]:62842"] };
        broker.Receive(source.Controller, request);
        var proposal = Assert.Single(await target.DrainAsync(broker));
        Assert.Equal("offer", proposal.Op);
        Assert.Null(proposal.Candidates);
        broker.Receive(other.Controller, Accept());
        Assert.Empty(await target.DrainAsync(broker));
        broker.Receive(target.Controller, Accept());
        var granted = await target.DrainAsync(broker);
        Assert.Equal(["grant", "punch"], granted.Select(m => m.Op));
        Assert.Equal(Sid, granted[1].Sid);
        Assert.Equal(request.Candidates, granted[1].Candidates);
        Assert.Empty(await other.DrainAsync(broker));
        broker.Receive(source.Controller, new("punch") { Sid = Sid, Candidates = ["192.0.2.98:45322"] });
        broker.Receive(source.Controller, new("renew") { Sid = Sid });
        var renewal = Assert.Single(await target.DrainAsync(broker));
        Assert.Equal("grant", renewal.Op);
        Assert.Null(renewal.Candidates);
    }

    [Theory]
    [InlineData("auto", "deny")]
    [InlineData("auto", "relay")]
    [InlineData("relay", "accept")]
    public async Task RefusalAndRelayOnlyNeverDiscloseSourceAddresses(string mode, string outcome)
    {
        var source = Connect();
        var target = Connect();
        broker.Receive(source.Controller, Open(target, mode) with { Candidates = ["192.0.2.10:45321"] });
        broker.Receive(target.Controller, outcome switch
        {
            "relay" => Accept() with { Candidates = [] },
            "deny" => new("deny") { Sid = Sid },
            _ => Accept()
        });
        var messages = await target.DrainAsync(broker);
        string[] expected = outcome == "deny" ? ["offer", "end"] : ["offer", "grant", "relay"];
        Assert.Equal(expected, messages.Select(p => p.Op));
        Assert.All(messages, s => Assert.Null(s.Candidates));
    }

    [Fact]
    public async Task DirectFlowExchangesCandidatesOnceAndNeverDowngrades()
    {
        var source = Connect();
        var target = Connect();
        broker.Receive(source.Controller, Open(target, "direct"));
        broker.Receive(target.Controller, Accept());
        var accepted = await source.DrainAsync(broker);
        Assert.Equal(["grant", "ready"], accepted.Select(p => p.Op));
        Assert.Equal(Accept().Candidates, accepted[1].Candidates);
        Assert.False(accepted[1].Relay);
        var punch = new Signal("punch") { Sid = Sid, Candidates = ["192.0.2.7:2222"] };
        broker.Receive(source.Controller, punch);
        broker.Receive(source.Controller, punch);
        broker.Receive(target.Controller, new("renew") { Sid = Sid });
        Assert.Empty(await source.DrainAsync(broker));
        var frames = await target.DrainAsync(broker);
        Assert.Equal(["offer", "grant", "punch"], frames.Select(p => p.Op));
        Assert.Equal(punch.Candidates, frames[2].Candidates);
        broker.Receive(source.Controller, new("relay") { Sid = Sid });
        Assert.Equal("relay_disabled", Assert.Single(await source.DrainAsync(broker)).Code);
        Assert.Null(broker.Reserve(target.Controller.Id, Sid));
    }

    [Theory]
    [InlineData("127.1:6000")]
    [InlineData("0xc0000201:6000")]
    [InlineData("192.0.2.3:53")]
    [InlineData("[::ffff:192.0.2.3]:5000")]
    [InlineData("[fe80::1%5]:59000")]
    [InlineData("[ff05::2]:59000")]
    [InlineData("0.0.0.0:1234")]
    public async Task IneligibleCandidatesDoNotReachTheOtherAgent(string candidate)
    {
        var source = Connect();
        var target = Connect();
        broker.Receive(source.Controller, Open(target));
        broker.Receive(target.Controller, Accept() with { Candidates = [candidate] });
        Assert.Equal(new("end") { Sid = Sid, Code = "forbidden" }, Assert.Single(await source.DrainAsync(broker)));
        Assert.Null(broker.Reserve(source.Controller.Id, Sid));
    }

    [Theory]
    [InlineData("""{"op":"accept","op":"deny"}""")]
    [InlineData("""{"op":"open","revision":"2"}""")]
    [InlineData("""{"op":"open","target":"127.0.0.1:9000"}""")]
    [InlineData("""{"op":null}""")]
    [InlineData("""{"Op":"accept"}""")]
    public void AmbiguousOrIncompleteMessagesAreRejected(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Signal>(json, Wire.Json));

    [Fact]
    public void SlowConsumerIsClosedAtTheQueueBoundary()
    {
        using var socket = new ChannelSocket { Controller = null!, Completion = Task.CompletedTask };
        var control = new Control(new string('a', 64), socket, Wire.Now + 60);
        for (int i = 0; i < 512; i++) control.Send(new("ping"));
        Assert.Equal(WebSocketState.Open, socket.State);
        control.Send(new("ping"));
        Assert.Equal(WebSocketState.Aborted, socket.State);
    }

    [Fact]
    public async Task FragmentationAndSizeLimitsApplyBeforeDispatch()
    {
        foreach (var input in new[] { "fragments", "size", "binary", "duplicate" })
        {
            using var socket = new ChannelSocket { Controller = null!, Completion = Task.CompletedTask };
            var control = new Control(new string('b', 64), socket, Wire.Now + 60);
            var received = new List<Signal>();
            const string valid = """{"op":"ping","nonce":"previous"}""";
            socket.Enqueue(valid[..9], end: false);
            socket.Enqueue(valid[9..]);
            switch (input)
            {
                case "fragments":
                    for (int i = 0; i < 32; i++) socket.Enqueue(" ", end: false);
                    socket.Enqueue(valid);
                    break;
                case "size":
                    socket.Enqueue(new string(' ', 8192), end: false);
                    socket.Enqueue(valid);
                    break;
                case "binary": socket.Enqueue(valid, type: WebSocketMessageType.Binary); break;
                case "duplicate": socket.Enqueue("""{"op":"ping","op":"open"}"""); break;
            }
            socket.Enqueue("""{"op":"accept"}""");
            socket.Enqueue("", type: WebSocketMessageType.Close);
            await control.RunAsync((_, frame) => received.Add(frame), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new("ping") { Nonce = "previous" }, Assert.Single(received));
            Assert.Equal(WebSocketState.Aborted, socket.State);
        }
    }

    [Fact]
    public async Task SessionLimitCountsBothDirectionsAndReturnsCapacityOnlyAfterClosure()
    {
        var a = Connect();
        var b = Connect();
        var third = Connect();
        for (int i = 0; i < 256; i++)
        {
            var (from, to) = i % 2 == 0 ? (a, b) : (b, a);
            broker.Receive(from.Controller, Open(to) with { Sid = i.ToString("x32") });
        }
        Assert.Equal(128, (await a.DrainAsync(broker)).Count(frame => frame.Op == "offer"));
        Assert.Equal(128, (await b.DrainAsync(broker)).Count(frame => frame.Op == "offer"));
        broker.Receive(third.Controller, Open(b));
        Assert.Equal(new("end") { Sid = Sid, Code = "capacity" }, Assert.Single(await third.DrainAsync(broker)));
        Assert.Empty(await b.DrainAsync(broker));
        string retired = new('0', 32);
        broker.Receive(a.Controller, new("close") { Sid = retired });
        broker.Receive(third.Controller, Open(b));
        var events = await b.DrainAsync(broker);
        Assert.Equal(["end", "offer"], events.Select(frame => frame.Op));
        Assert.Equal(retired, events[0].Sid);
        Assert.Equal(Sid, events[1].Sid);
        Assert.Equal(third.Controller.Id, events[1].Peer);
    }

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync()
    {
        foreach (var socket in sockets) socket.Abort();
        await Task.WhenAll(sockets.Select(s => s.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        broker.Dispose();
        authority.Dispose();
        Directory.Delete(root, recursive: true);
    }
}
