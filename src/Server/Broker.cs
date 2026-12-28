using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace AwaConnect.Server;

internal sealed partial class Broker(Registry registry) : BackgroundService
{
    private sealed class Flow(Control source, Control target, string mode, string protocol)
    {
        public long Created { get; } = Wire.Now;
        public string Protocol { get; } = protocol;
        public Control Source { get; } = source;
        public Control Target { get; } = target;
        public string Mode { get; } = mode;
        public bool Checks { get; set; }
        public long CreatedAt { get; } = Environment.TickCount64;
        public CheckRound? Check { get; set; }
        public int CheckDelayMs { get; set; }
        public int Round { get; set; }
        public long SecondAfter { get; set; }
        public bool Granted { get; set; }
        public bool Draining { get; set; }
        public bool DirectAllowed { get; set; }
        public bool Exchanged { get; set; }
        public string[]? InitialCandidates { get; set; }
        public (string Source, string Target)? SingleObserver { get; set; }
        public string[]? InitialTcp { get; set; }
        public bool SourceDone { get; set; }
        public bool TargetDone { get; set; }
        public bool CanRelay { get; set; }
        public long Deadline { get; set; } = Environment.TickCount64 + 10_000;
        public long Expires { get; set; } = Wire.Now + 10;
        public RelayPair? Relay { get; set; }
        public bool UsesQuic { get; set; }
        public bool Includes(Control client) => Source == client || Target == client;
        private string? RunFor(string id) => Source.Id == id ? Source.Run : Target.Id == id ? Target.Run : null;
        public bool SameProcess(Control client) => client.Run != null && client.Run == RunFor(client.Id);
        public bool SupersededBy(Control client) =>
            client.Run != null && RunFor(client.Id) is { } old && old != client.Run;
        public bool Expired => Deadline <= Environment.TickCount64 || Expires <= Wire.Now;
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Control> clients = [];
    private readonly Dictionary<string, Control> probes = [];
    private readonly Dictionary<string, Flow> flows = [];
    // Counts follow device IDs, not control sockets. Draining grants still
    // consume both endpoints' capacity until End actually retires them.
    private readonly Dictionary<string, int> flowCounts = [];
    private readonly HashSet<string> retired = [];
    private readonly Queue<(string Id, long Expires)> retirements = [];
    private const int SessionHistoryCapacity = 65_536;
    private Device[] snapshot = [];
    private readonly HashSet<string> approved = new(StringComparer.Ordinal);
    private int relayCount;
    private RelayBudget budget = new(registry.Config);
    private long readyUntil;
    private int? quicPort;
    internal int? QuicPort { get { lock (gate) return quicPort; } }
    // Earlier clients signalled optional observations together with the
    // 40-socket plan. Compact clients can now offer just the former.
    // A dedicated alternate listener always takes precedence.
    private int? SecondObserver(Control client) =>
        !client.Traversal || registry.Config.StunPort == 0 ? null :
        AlternatePort != 0 ? AlternatePort :
        client.Extended && (client.SharedObserver || client.ExpandedChecks) ? quicPort : null;

    // Serialize listener publication with reservations, hello and limit
    // changes. Only publish a socket that is bound and durably configured.
    internal bool PublishQuic(int port, bool persist)
    {
        lock (gate)
        {
            if (persist)
            {
                if (quicPort != null && flows.Values.Any(f => f.UsesQuic || f.Relay is { Connected: false }))
                    return false;
                registry.ApplyQuicPort(port);
            }
            int? next = port == 0 ? null : port;
            bool changed = next != quicPort;
            quicPort = next;
            if (persist || changed)
                foreach (var client in clients.Values)
                {
                    if (changed && AlternatePort == 0)
                    {
                        client.AltObserved = null;
                        client.AltAt = 0;
                    }
                    if (client.Extended) client.Send(new("relayConfig")
                    {
                        QuicPort = quicPort, StunAltPort = SecondObserver(client)
                    });
                }
            return true;
        }
    }
    internal bool Ready => Environment.TickCount64 < Volatile.Read(ref readyUntil);

    public void Add(Control client)
    {
        lock (gate)
        {
            if (client.Expired || registry.State(client.Id) != "approved") { client.Abort(); return; }
            if (clients.TryGetValue(client.Id, out var old))
            {
                // A process nonce can only preserve an existing grant until
                // expiry. Never transfer ownership of a flow to the new socket.
                bool sameRun = client.Run != null && client.Run == old.Run;
                RemoveLocked(old, sameRun ? "offline" : "superseded");
                // Peers forget the previous transport path on the offline
                // transition, even when the new socket is already waiting.
                Broadcast();
            }
            // If the old control already closed, its grants may still be
            // draining. A known process change retires them before we publish
            // the new presence, so the peer can reuse a fixed UDP source port.
            // A missing run marker is not evidence of a process change.
            foreach (var (id, flow) in flows)
                if (flow.Draining && flow.SupersededBy(client)) End(id, "superseded");
            clients.Add(client.Id, client);
            probes.Add(client.Probe, client);
            client.Send(new("hello") { StunPort = registry.Config.StunPort, Nonce = client.Probe, Relay = registry.Config.Relay, Proof = client.Extended ? OfflinePublicKey : null,
                Traversal = client.Traversal && registry.Config.StunPort != 0 ? 1 : null,
                StunAltPort = SecondObserver(client),
                Carrier = client.Extended && registry.Config.Relay ? "tcp,wss,h2" : null,
                QuicPort = client.Extended && registry.Config.Relay ? QuicPort : null });
            UpdateRoster(registry.Devices(approvedOnly: true));
            Broadcast();
        }
    }

    public void Remove(Control client)
    {
        lock (gate)
            if (clients.GetValueOrDefault(client.Id) == client)
            {
                RemoveLocked(client, "offline");
                Broadcast();
            }
    }

    private void RemoveLocked(Control client, string reason)
    {
        clients.Remove(client.Id);
        probes.Remove(client.Probe);
        Array.Clear(client.Observed);
        if (reason == "revoked") client.Revoke();
        else client.Abort();
        // Dictionary.Remove does not invalidate enumeration on .NET Core 3+.
        // Under the gate, End only removes entries from this dictionary.
        foreach (var (id, flow) in flows)
        {
            if (!flow.Includes(client)) continue;
            // A paired tunnel can carry its original bytes while its lease
            // remains valid. An unpaired relay cannot be claimed after a loss.
            if (reason == "offline" && flow.Granted && (flow.Relay == null || flow.Relay.Connected))
            {
                ForgetChecks(flow);
                flow.Draining = true;
                var other = flow.Source == client ? flow.Target : flow.Source;
                if (clients.GetValueOrDefault(other.Id) == other) other.Send(new("drain") { Sid = id });
                continue;
            }
            End(id, reason);
        }
    }

    internal void PersonalChanged(string? device = null)
    {
        lock (gate)
        {
            foreach (var client in clients.Values)
                if (client.Extended && (device == null || client.Id == device))
                    client.Send(new("personalChanged"));
        }
    }

    private void UpdateRoster(Device[] devices)
    {
        snapshot = devices;
        approved.Clear();
        foreach (var device in devices)
            if (device.State == "approved") approved.Add(device.Id);
    }

    private void Broadcast()
    {
        if (clients.Count == 0) return;
        var members = new Member[approved.Count];
        int index = 0;
        foreach (var d in snapshot)
            if (d.State == "approved") members[index++] = new(d.Id, d.Name, clients.ContainsKey(d.Id));
        var roster = JsonSerializer.SerializeToUtf8Bytes(new Signal("roster") { Devices = members }, Wire.Context.Signal);
        foreach (var client in clients.Values) client.SendRoster(roster);
    }

    public bool Observe(string nonce, IPEndPoint source, bool alternate = false, int? sharedPort = null)
    {
        lock (gate)
        {
            var family = source.AddressFamily == AddressFamily.InterNetwork ? 0 : 1;
            // The optional QUIC observer never accepts extra-round tickets,
            // never replies to UDP and cannot publish after listener rotation.
            if (sharedPort != null && (!alternate || AlternatePort != 0 || sharedPort != quicPort)) return false;
            if (!probes.TryGetValue(nonce, out var client)) return !alternate && ExtraObservation(nonce, source);
            if (alternate)
            {
                if (!client.Traversal || family != 0 ||
                    (sharedPort == null ? AlternatePort == 0 : SecondObserver(client) != sharedPort) ||
                    client.AltAt != 0 && Environment.TickCount64 - client.AltAt < 1000 ||
                    !ValidCandidate(source.ToString())) return false;
                client.AltAt = Environment.TickCount64;
                client.AltObserved = source.ToString();
                client.Send(new("observedAlt") { Candidates = [client.AltObserved] });
                return true;
            }
            if (client.LastProbe[family] != 0 && Environment.TickCount64 - client.LastProbe[family] < 500) return false;
            client.LastProbe[family] = Environment.TickCount64;
            string address = source.ToString();
            client.Observed[family] = ValidCandidate(address) ? address : null;
            client.Send(new("observed") { Candidates = [address] });
            return true;
        }
    }

    // A binding may arrive while the first offer is in flight, before the
    // agent receives "observed". Fill that narrow gap with the same result
    // on this authenticated connection. Never introduce a new address family,
    // a relay-only endpoint or a ninth candidate.
    private static string[]? CompleteCandidates(Control owner, string[]? candidates)
    {
        if (candidates is not { Length: > 0 and < 8 }) return candidates;
        for (int family = 0; family < 2 && candidates.Length < 8; family++)
        {
            if (owner.Observed[family] is not { } observed ||
                Environment.TickCount64 - owner.LastProbe[family] > 2000 ||
                candidates.Contains(observed)) continue;
            bool ipv6 = family == 1;
            if (candidates.Any(address => address.StartsWith('[') == ipv6))
                candidates = [.. candidates, observed];
        }
        return candidates;
    }

    private static bool ValidCandidates(string[]? endpoints)
    {
        // The .NET parser accepts forms such as 127.1 that SocketAddr rejects.
        // Forwarding one malformed string would tear down the peer's controller.
        return endpoints is null || (endpoints.Length <= 8 && endpoints.All(ValidCandidate));
    }

    private static bool ValidCandidate(string? value)
    {
        if (value is not { Length: <= 74 } || !IPEndPoint.TryParse(value, out var ep) ||
            ep.Port < 1024 || ep.ToString() != value) return false;
        var ip = ep.Address;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> octets = stackalloc byte[4];
            return ip.TryWriteBytes(octets, out _) && octets[0] is > 0 and < 224 &&
                !(octets[0] == 169 && octets[1] == 254) && octets[3] is not (0 or 255);
        }
        return !ip.Equals(IPAddress.IPv6Any) && ip.ScopeId == 0 && !ip.IsIPv4MappedToIPv6 &&
            !ip.IsIPv6Multicast && !ip.IsIPv6LinkLocal;
    }

    public void Receive(Control caller, Signal input)
    {
        lock (gate)
        {
            if (clients.GetValueOrDefault(caller.Id) != caller) return;
            if (caller.Expired) { RemoveLocked(caller, "expired"); Broadcast(); return; }
            if (input.Op == "ping")
            {
                if (input.Nonce is { Length: <= 24 }) caller.Send(new("pong") { Nonce = input.Nonce });
                return;
            }
            if (caller.Extended && input.Op == "requestPermits")
            {
                if (Wire.IsHex(input.Peer, 64) && input.Peer != caller.Id &&
                    Environment.TickCount64 - caller.LastPermitRequest > 2000 &&
                    clients.TryGetValue(input.Peer!, out var publisher) && publisher.Extended)
                {
                    caller.LastPermitRequest = Environment.TickCount64;
                    publisher.Send(new("requestPermits") { Peer = caller.Id });
                }
                return;
            }
            if (caller.Extended && input.Op == "permit")
            {
                IssuePermit(caller, input);
                return;
            }
            if (!Wire.IsHex(input.Sid, 32)) return;
            string id = input.Sid!;
            if (input.Op == "open")
            {
                Open(caller, input, id);
                return;
            }
            if (!flows.TryGetValue(id, out var flow)) return;
            if (!flow.Includes(caller))
            {
                // A fresh authenticated socket of the same running agent can
                // relinquish a stranded lease, never claim or extend it.
                if (input.Op == "close" && flow.Draining && flow.SameProcess(caller)) End(id, "closed");
                return;
            }
            if (flow.Expired) { End(id, "expired"); return; }
            if (flow.Draining && input.Op is not ("close" or "finish")) return;
            switch (input.Op)
            {
                case "deny" when flow.Target == caller && !flow.Granted:
                    End(id, "forbidden");
                    break;
                case "accept" when flow.Target == caller && !flow.Granted:
                    if (!ValidCandidates(input.Candidates) || !ValidCandidates(input.Tcp) || !Active(flow))
                    {
                        End(id, "forbidden"); return;
                    }
                    flow.Granted = true;
                    var tcp = flow.Mode != "relay" && flow.Source.Extended && caller.Extended ? input.Tcp : null;
                    flow.DirectAllowed = flow.Mode != "relay" && (input.Candidates is { Length: > 0 } || tcp is { Length: > 0 });
                    flow.CanRelay = registry.Config.Relay && flow.Mode != "direct" && input.Relay == true;
                    if (flow.Mode == "relay" && !flow.CanRelay) { End(id, "relay_disabled"); return; }
                    flow.Checks &= input.Traversal == 1 && input.Candidates is { Length: > 0 } &&
                        Primary(flow.Source) != null && Primary(flow.Target) != null;
                    if (flow.Checks) flow.SingleObserver = SingleObserverHints(flow, input.Candidates);
                    Grant(id, flow);
                    // Keep the caller's addresses out of the proposal. Only an
                    // approved, direct-capable target receives them, after its
                    // grant and in parallel with the caller's ready frame.
                    if (flow.DirectAllowed && (flow.InitialCandidates is { Length: > 0 } || (tcp != null && flow.InitialTcp is { Length: > 0 })))
                    {
                        flow.Exchanged = true;
                        flow.Target.Send(new("punch") { Sid = id, Candidates = CompleteCandidates(flow.Source, flow.InitialCandidates),
                            Tcp = tcp == null ? null : flow.InitialTcp, Traversal = flow.Checks ? 1 : null });
                    }
                    flow.InitialCandidates = null;
                    flow.InitialTcp = null;
                    flow.Source.Send(new("ready")
                    {
                        Sid = id, Peer = caller.Id, Until = flow.Expires, Relay = flow.CanRelay,
                        Traversal = flow.Checks ? 1 : null,
                        Candidates = flow.Mode == "relay" ? null : CompleteCandidates(flow.Target, input.Candidates), Tcp = tcp
                    });
                    // With no eligible direct path the endpoints have already
                    // agreed on relay. Avoid another control round trip.
                    if (!flow.DirectAllowed && flow.CanRelay) BeginRelay(id, flow);
                    break;
                case "punch" when flow.Source == caller && flow.Granted && flow.DirectAllowed &&
                    !flow.Exchanged && flow.Relay == null && ValidCandidates(input.Candidates):
                    flow.Exchanged = true;
                    flow.Target.Send(new("punch") { Sid = id, Candidates = input.Candidates });
                    break;
                case "traverse" when flow.Source == caller && flow.Granted && flow.Checks:
                    StartRound(id, flow, input.Round);
                    break;
                case "relay" when flow.Source == caller && flow.Granted && flow.Relay == null:
                    BeginRelay(id, flow);
                    break;
                case "renew" when flow.Source == caller && flow.Granted:
                    if (!Active(flow)) End(id, "offline");
                    else if (!flow.SourceDone && !flow.TargetDone) Grant(id, flow);
                    break;
                // Each side acknowledges a clean shutdown independently so that
                // a faster control path never truncates the final data records.
                case "finish" when flow.Granted:
                    if (caller == flow.Source) flow.SourceDone = true;
                    else flow.TargetDone = true;
                    if (flow.TargetDone && flow.SourceDone) End(id, "closed");
                    break;
                case "close":
                    End(id, "closed");
                    break;
            }
        }
    }

    private void BeginRelay(string id, Flow flow)
    {
        if (!flow.CanRelay || !Active(flow)) { End(id, "relay_disabled"); return; }
        if (relayCount >= registry.Config.MaxRelays) { End(id, "capacity"); return; }
        ForgetChecks(flow);
        flow.Relay = new(budget, meter);
        relayCount++;
        flow.Target.Send(new("relay") { Sid = id });
        flow.Source.Send(new("relay") { Sid = id });
    }

    private bool Active(Flow flow) => !flow.Source.Expired && !flow.Target.Expired &&
        clients.GetValueOrDefault(flow.Source.Id) == flow.Source &&
        clients.GetValueOrDefault(flow.Target.Id) == flow.Target &&
        registry.BothApproved(flow.Source.Id, flow.Target.Id);

    private void Open(Control caller, Signal msg, string id)
    {
        void Fail(string code) => caller.Send(new("end") { Sid = id, Code = code });
        if (!Wire.IsHex(msg.Peer, 64) || msg.Peer == caller.Id ||
            !Wire.IsHex(msg.Mapping, 32) || msg.Revision is not (> 0 and <= int.MaxValue) ||
            msg.Protocol is not ("tcp" or "udp" or "ip" or "catalog") || msg.Mode is not ("auto" or "direct" or "relay") ||
            !ValidCandidates(msg.Candidates) || !ValidCandidates(msg.Tcp) || flows.ContainsKey(id) || retired.Contains(id))
        { Fail("invalid"); return; }
        // Reserve space for the replay tombstone before accepting a flow.
        // Count a device across reconnects and both directions.
        if (flows.Count >= 1024 || retired.Count + flows.Count >= SessionHistoryCapacity ||
            flowCounts.GetValueOrDefault(caller.Id) >= 256 || flowCounts.GetValueOrDefault(msg.Peer!) >= 256)
        { Fail("capacity"); return; }
        if (!clients.TryGetValue(msg.Peer!, out var peer) || peer.Expired ||
            !registry.BothApproved(caller.Id, peer.Id)) { Fail("offline"); return; }
        if (msg.Mode == "relay" && !registry.Config.Relay) { Fail("relay_disabled"); return; }
        flows.Add(id, new(caller, peer, msg.Mode, msg.Protocol)
        {
            Checks = msg.Mode != "relay" && msg.Protocol == "catalog" && msg.Revision == 1 &&
                msg.Traversal == 1 && msg.Candidates is { Length: > 0 } && caller.Traversal && peer.Traversal,
            InitialCandidates = msg.Mode == "relay" ? null : msg.Candidates,
            InitialTcp = msg.Mode != "relay" && caller.Extended && peer.Extended ? msg.Tcp : null
        });
        flowCounts[caller.Id] = flowCounts.GetValueOrDefault(caller.Id) + 1;
        flowCounts[peer.Id] = flowCounts.GetValueOrDefault(peer.Id) + 1;
        peer.Send(new("offer")
        {
            Sid = id, Peer = caller.Id, Mapping = msg.Mapping, Revision = msg.Revision, Protocol = msg.Protocol,
            Mode = msg.Mode
        });
    }

    private void Grant(string id, Flow flow)
    {
        long now = Wire.Now;
        flow.Expires = Math.Min(now + registry.Config.LeaseSeconds,
            Math.Min(flow.Source.CertificateExpires, flow.Target.CertificateExpires));
        flow.Deadline = Environment.TickCount64 + (flow.Expires-now) * 1000L;
        var license = new Signal("grant") { Sid = id, Until = flow.Expires };
        flow.Target.Send(license);
        flow.Source.Send(license);
    }

    private void End(string id, string code)
    {
        if (!flows.Remove(id, out var flow)) return;
        ForgetChecks(flow);
        ReleaseSlot(flow.Source.Id);
        ReleaseSlot(flow.Target.Id);
        if (flow.Relay is { } relay) { relay.Stop(); relayCount--; }
        var end = new Signal("end") { Sid = id, Code = code };
        if (clients.GetValueOrDefault(flow.Target.Id) == flow.Target) flow.Target.Send(end);
        if (clients.GetValueOrDefault(flow.Source.Id) == flow.Source) flow.Source.Send(end);
        retired.Add(id);
        retirements.Enqueue((id, Environment.TickCount64 + 300_000));
    }

    private void ReleaseSlot(string id)
    {
        int remaining = flowCounts[id] - 1;
        if (remaining == 0) flowCounts.Remove(id);
        else flowCounts[id] = remaining;
    }

    public (RelayPair, bool)? Reserve(string client, string id, int? viaQuic = null)
    {
        lock (gate)
        {
            if (viaQuic != null && viaQuic != quicPort) return null;
            if (!flows.TryGetValue(id, out var flow) || flow.Relay == null || flow.Draining || flow.Expired ||
                !Active(flow) || (flow.Source.Id != client && flow.Target.Id != client)) return null;
            var isSource = flow.Source.Id == client;
            if (!flow.Relay.Reserve(isSource)) return null;
            if (viaQuic != null) flow.UsesQuic = true;
            return (flow.Relay, isSource);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        do
        {
            var previous = Volatile.Read(ref snapshot);
            var devices = registry.Devices(approvedOnly: true);
            lock (gate)
            {
                // Add may have published a newly approved device while the
                // poll was in flight. A stale read must not revoke its socket.
                if (!ReferenceEquals(previous, snapshot))
                    devices = registry.Devices(approvedOnly: true);
                bool changed = !snapshot.AsSpan().SequenceEqual(devices);
                if (changed) UpdateRoster(devices);
                foreach (var (id, flow) in flows)
                {
                    if (!approved.Contains(flow.Source.Id) || !approved.Contains(flow.Target.Id)) End(id, "revoked");
                    else if (flow.Expired || flow.Relay is { TimedOut: true }) End(id, "expired");
                    else if (flow.Relay is { Stopped: true }) End(id, "closed");
                    else if (flow.Check is { } check && Environment.TickCount64 - check.Start >= 900) ForgetChecks(flow);
                }
                foreach (var client in clients.Values)
                {
                    if (!approved.Contains(client.Id)) RemoveLocked(client, "revoked");
                    else if (client.Expired) RemoveLocked(client, "expired");
                    else if (Environment.TickCount64 - client.LastSeen > 35_000) RemoveLocked(client, "offline");
                    else continue;
                    changed = true;
                }
                if (changed) Broadcast();
                // Every tombstone has the same TTL. Sweep just the expired
                // prefix, without scanning the full replay history under lock.
                var now = Environment.TickCount64;
                meter.Sample(now);
                while (retirements.TryPeek(out var item) && now >= item.Expires)
                    retired.Remove(retirements.Dequeue().Id);
                // The probe reads this deadline without taking the broker lock
                // or issuing database queries on behalf of anonymous callers.
                Volatile.Write(ref readyUntil, now + 5_000);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public override void Dispose()
    {
        Volatile.Write(ref readyUntil, 0);
        base.Dispose();
        lock (gate)
            foreach (var flow in flows.Values)
            {
                ForgetChecks(flow);
                flow.Relay?.Stop();
            }
        budget.Dispose();
        offlineSigner.Dispose();
    }
}
