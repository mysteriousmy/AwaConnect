using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace AwaConnect.Server;

internal sealed partial class Broker
{
    // All access is under gate. Each ticket is valid for one observed
    // datagram, from the same public IPv4 address as the control's primary
    // UDP observation. A client never supplies a destination range.
    private const int StandardExtra = 7, WideExtra = 23, MutualExtra = 40;
    private const int CheckIntervalMs = 4000;
    // The global number of outstanding one-use tickets stays the same
    // regardless of the negotiated round sizes.
    private const int TicketBudget = 32 * 2 * StandardExtra;
    private readonly Dictionary<string, (CheckRound Round, bool Source, int Index)> tickets = [];
    internal int AlternatePort { get; set; }

    private sealed class CheckRound(string sid, int number, Flow flow, IPEndPoint a, IPEndPoint b, int count)
    {
        public string Sid { get; } = sid;
        public int Number { get; } = number;
        public Flow Flow { get; } = flow;
        public long Start { get; } = Environment.TickCount64;
        public IPEndPoint Source { get; } = a;
        public IPEndPoint Target { get; } = b;
        public string Nonce { get; } = NewTicket();
        public int Count { get; } = count;
        public List<string> Keys { get; } = new(2 * count);
        public ushort[] SourcePorts { get; } = new ushort[count];
        public ushort[] TargetPorts { get; } = new ushort[count];
        public List<string> FromSource { get; } = new(count);
        public List<string> FromTarget { get; } = new(count);
    }

    private static string NewTicket() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    private static IPEndPoint? Primary(Control client) =>
        client.Traversal && client.Observed[0] is { } observed &&
        Environment.TickCount64 - client.LastProbe[0] < 32_000 &&
        IPEndPoint.TryParse(observed, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
            ? ip : null;

    private static string? Profile(Control peer)
    {
        if (peer.AltObserved is not { } alternate || peer.Observed[0] is not { } observed ||
            Math.Abs(peer.AltAt - peer.LastProbe[0]) > 2500 ||
            Environment.TickCount64 - peer.AltAt > 32_000) return null;
        // A different exit IP isn't evidence of port sensitivity.
        if (!IPEndPoint.TryParse(alternate, out var alt) ||
            !IPEndPoint.TryParse(observed, out var primary) ||
            !primary.Address.Equals(alt.Address)) return null;
        return alt.Port == primary.Port ? "same" : "changed";
    }

    // A single observer cannot classify mapping behavior. Preserve only
    // the two witnessed addresses, never a port asserted by the client.
    // If either observation changes, use the ordinary small-first plan.
    private (string Source, string Target)? SingleObserverHints(Flow flow, string[]? target)
    {
        if (AlternatePort != 0 || !flow.Source.SingleObserverChecks || !flow.Target.SingleObserverChecks ||
            flow.Source.Observed[0] is not { } left || flow.Target.Observed[0] is not { } right ||
            Preserved(flow.InitialCandidates, left) is not bool a ||
            Preserved(target, right) is not bool b || (a && b)) return null;
        return (left, right);

        static bool? Preserved(string[]? candidates, string witnessed)
        {
            if (candidates is null || !candidates.Contains(witnessed) ||
                !IPEndPoint.TryParse(witnessed, out var endpoint)) return null;
            int port = 0;
            Span<byte> bytes = stackalloc byte[4];
            foreach (var text in candidates)
            {
                if (!IPEndPoint.TryParse(text, out var item) ||
                    !item.Address.TryWriteBytes(bytes, out int written) || written != 4) continue;
                if (bytes[0] != 10 && !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
                    !(bytes[0] == 192 && bytes[1] == 168)) continue;
                if (text == witnessed || (port != 0 && port != item.Port)) return null;
                port = item.Port;
            }
            return port == 0 ? null : port == endpoint.Port;
        }
    }

    private void StartRound(string sid, Flow flow, int? number)
    {
        long now = Environment.TickCount64;
        bool wide = flow.Source.WideTraversal && flow.Target.WideTraversal;
        bool reciprocal = flow.Source.ReciprocalV2 && flow.Target.ReciprocalV2;
        var sourceProfile = Profile(flow.Source);
        var targetProfile = Profile(flow.Target);
        if (AlternatePort == 0 && (sourceProfile == null || targetProfile == null))
        {
            // Either the optional QUIC observation was lost or an older
            // peer did not request it. Keep the one-observer schedule.
            sourceProfile = targetProfile = null;
        }
        // Each side must negotiate the new schedule independently. The
        // observer is the only source of both profiles and all endpoints.
        bool compatible = wide && reciprocal && flow.Source.AdaptiveChecks && flow.Target.AdaptiveChecks;
        bool adaptive = compatible && sourceProfile != null && targetProfile != null;
        bool single = compatible && flow.Source.RotatingChecks && flow.Target.RotatingChecks &&
            AlternatePort == 0 && sourceProfile == null && targetProfile == null &&
            flow.SingleObserver is { } hints && flow.Source.Observed[0] == hints.Source &&
            flow.Target.Observed[0] == hints.Target;
        bool rotate = adaptive && flow.Source.RotatingChecks && flow.Target.RotatingChecks;
        bool mutual = rotate && sourceProfile == "changed" && targetProfile == "changed";
        bool mixed = adaptive && sourceProfile != targetProfile;
        // Two independent opt-ins and fresh same-IP port changes on BOTH
        // sides. Keep the old plan under ticket pressure or after six
        // expanded grants. No new target can be supplied over signaling.
        bool expanded = mutual && (AlternatePort != 0 || quicPort != null) && tickets.Count + 2 * MutualExtra <= TicketBudget &&
            flow.Source.CanExpand(now) && flow.Target.CanExpand(now);
        int count = expanded ? MutualExtra :
            (number == 2 && wide) || mixed || mutual || single ? WideExtra : StandardExtra;
        // Plan 6 has no NatProfile. Clients independently check the hint.
        int? plan = expanded ? 7 : single ? 6 : mutual ? 4 : mixed && rotate ? 5 :
            mixed ? 3 : reciprocal && number == 1 ? 2 : null;
        if (!flow.Checks || !flow.Granted || flow.Draining || flow.SourceDone || flow.TargetDone ||
            flow.Relay != null || flow.Check != null || !flow.DirectAllowed ||
            number is not (1 or 2) || number != flow.Round + 1 ||
            now - flow.CreatedAt > 5500 + flow.CheckDelayMs || tickets.Count + 2 * count > TicketBudget ||
            Primary(flow.Source) is not { } a || Primary(flow.Target) is not { } b ||
            !Active(flow)) return;
        if (number == 1)
        {
            long remaining = Math.Max(flow.Source.NextCheck, flow.Target.NextCheck) - now;
            if (remaining > 0)
            {
                // One bounded hint per flow. No ticket or reservation is
                // created here. The next request must pass every check again.
                if (reciprocal && flow.CheckDelayMs == 0)
                {
                    flow.CheckDelayMs = (int)Math.Min(remaining, CheckIntervalMs);
                    var wait = new Signal("checkWait") { Sid = sid, Round = 1, RetryAfterMs = flow.CheckDelayMs };
                    flow.Source.Send(wait);
                    flow.Target.Send(wait);
                }
                return;
            }
            flow.Source.NextCheck = flow.Target.NextCheck = now + CheckIntervalMs;
        }
        else if (now < flow.SecondAfter) return;
        if (expanded)
        {
            flow.Source.RecordExpansion(now);
            flow.Target.RecordExpansion(now);
        }
        flow.Round = number.Value;
        flow.SecondAfter = now + 850;
        var round = flow.Check = new CheckRound(sid, number.Value, flow, a, b, count);
        Issue(flow.Source, true, b, targetProfile);
        Issue(flow.Target, false, a, sourceProfile);
        _ = SendPartialAsync(round);

        void Issue(Control recipient, bool source, IPEndPoint peer, string? profile)
        {
            string[] keys = new string[round.Count];
            for (int i = 0; i < keys.Length; i++)
            {
                string key;
                do key = NewTicket(); while (probes.ContainsKey(key) || !tickets.TryAdd(key,(round,source,i)));
                round.Keys.Add(key);
                keys[i] = key;
            }
            recipient.Send(new("checkRound") { Sid = sid, Round = number, Nonce = round.Nonce,
                Traversal = plan,
                Nonces = keys, Candidates = [peer.ToString()], NatProfile = profile });
        }
    }

    // Full sets are forwarded immediately by ExtraObservation. If even
    // one observation was lost, don't wait for a 500 ms roster tick and
    // consume most of the clients' pairing window. No polling when idle.
    private async Task SendPartialAsync(CheckRound round)
    {
        for (int pass = 0; pass != 2; pass++)
        {
            await Task.Delay(350).ConfigureAwait(false);
            lock (gate)
            {
                if (!ReferenceEquals(round.Flow.Check, round)) return;
                // Give a high-latency side one more opportunity to register.
                if (pass == 0 && (round.FromSource.Count == 0 || round.FromTarget.Count == 0)) continue;
                Exchange(round);
                return;
            }
        }
    }

    private bool ExtraObservation(string key, IPEndPoint addr)
    {
        if (!tickets.TryGetValue(key, out var ticket)) return false;
        var (round, source, index) = ticket;
        var owner = source ? round.Source : round.Target;
        if (Environment.TickCount64 - round.Start > 900 || owner.Equals(addr) ||
            !addr.Address.Equals(owner.Address) || addr.Port < 1024 || round.Flow.Expired) return false;
        tickets.Remove(key);
        (source ? round.SourcePorts : round.TargetPorts)[index] = (ushort)addr.Port;
        string observed = addr.ToString();
        var found = source ? round.FromSource : round.FromTarget;
        if (!found.Contains(observed)) found.Add(observed);
        if (round.FromSource.Count == round.Count && round.FromTarget.Count == round.Count)
            Exchange(round);
        return true;
    }

    private void Exchange(CheckRound round)
    {
        var flow = round.Flow;
        ForgetChecks(flow);
        if (flow.Draining || flow.Relay != null || flow.SourceDone || flow.TargetDone ||
            flow.Expired || !Active(flow) || !round.Source.Equals(Primary(flow.Source)) ||
            !round.Target.Equals(Primary(flow.Target))) return;
        // Port samples go back to their owner in the order of the
        // issued tickets. Only verified socket addresses cross to the peer.
        Send(flow.Source, round.FromTarget, round.SourcePorts);
        Send(flow.Target, round.FromSource, round.TargetPorts);
        void Send(Control recipient, List<string> observed, ushort[] ports) =>
            recipient.Send(new("checkPeers") { Sid = round.Sid, Round = round.Number,
                Nonce = round.Nonce, Candidates = [.. observed], Ports = ports });
    }

    private void ForgetChecks(Flow flow)
    {
        if (flow.Check is not { } round) return;
        foreach (string key in round.Keys) tickets.Remove(key);
        flow.Check = null;
    }
}
