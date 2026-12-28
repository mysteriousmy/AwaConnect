using static System.Buffers.Binary.BinaryPrimitives;

namespace AwaConnect.Lab;

internal static partial class Lab
{
    // Synthetic, no captured video. Use the preset in the real sending direction.
    // Frame completeness is an erasure-budget model, not an AV1 decoder.
    private static void StreamQuality(Options options)
    {
        int delay = options.Int("--delay", 15), kbit = options.Int("--kbit", 30000);
        int seconds = options.Int("--seconds", 6), key = options.Int("--key", 300);
        int packets = options.Int("--packets", 10);
        double loss = options.Number("--loss", 0.6);
        bool feedback = options.Flag("--feedback"), ipv6 = options.Flag("--ipv6");
        int seed = options.Int("--seed", 171), limit = options.Int("--limit", 200);
        int dip = options.Int("--dip", 0);
        int initialDelay = options.Int("--initial-delay", delay);
        int step = options.Int("--delay-step", 0);
        Check(initialDelay is >= 0 and <= 100 && step >= 0 && delay + step <= 100);
        bool reports = options.Flag("--reports"), plain = options.Flag("--raw");
        string? cc = options.Get("--congestion");
        string? relay = options.Get("--relay");
        int nat4Pool = options.Int("--nat4-pool", 0);
        bool symmetric = nat4Pool != 0;
        Check(nat4Pool is 0 or 512 or 1024 or 2048 or 4096 or 16384);
        bool tracing = options.Flag("--trace");
        Check(!symmetric || (!ipv6 && !plain && cc == null && !reports && !tracing));
        bool downlink = options.Flag("--downlink");
        bool shapeSetup = options.Flag("--shape-setup"), videoLast = options.Flag("--video-last");
        Check(!(shapeSetup || videoLast) || relay != null, "Setup controls require a relay");
        Check(!downlink || relay != null, "--downlink requires a relay");
        Check(relay is null or "quic" or "h2" or "wss" or "tcp");
        Check(relay == null || (!ipv6 && cc == null && !plain));
        Check(delay is >= 0 and <= 100 && kbit is >= 2000 and <= 1000000 && loss is >= 0 and <= 10);
        Check(seconds is >= 2 and <= 60 && key is >= 10 and <= 700 && seed > 0 && limit is >= 20 and <= 10000);
        Check(packets is >= 1 and <= 120 && packets <= key);
        Check(cc is null or "auto" or "bbr" or "cubic");
        Check(dip == 0 || (dip >= 500 && dip < kbit && seconds >= 6));
        Check(!plain || (ipv6 && !reports && cc == null));
        Check(step == 0 || (seconds >= 6 && dip == 0));
        int recoveryAt = dip > 0 ? 3 : step > 0 ? 2 : 0;
        int minPercent = options.Int("--min-percent", 0);
        Check(minPercent is >= 0 and <= 100);
        Isolated();
        using var scope = new Scope();
        using var c = new Cluster(120, CenterIp, serveArgs: symmetric
            ? ["--quic-port", "41003", "--stun-alt-port", "28431"]
            : relay == "quic" ? ["--quic-port", "41003"] : []);
        Dictionary<int, Gateway> gates = [];
        string mode = symmetric ? "stacked" : ipv6 ? "stacked-v6" : "dual";
        int left = Network(scope, 1, mode, c.Port, gateways: gates, randomHome: symmetric, sharing: nat4Pool);
        int right = Network(scope, 2, mode, c.Port, gateways: gates, randomHome: symmetric, sharing: nat4Pool);
        Segment(left);
        Segment(right);
        // Place the same impairment on the other side of the relay without
        // changing the end-to-end propagation time.
        string direction = downlink ? "inner" : "outer";
        foreach (var g in gates.Values) NetDelay(g.Pid, direction, initialDelay);
        var queue = new QueueSettings(delay, loss, 0, 0, kbit, limit);
        void ShapeRoutes()
        {
            for (int i = 1; i <= 2; i++) queue.Apply(gates[i].Pid, direction, (uint)(seed + i));
        }
        void ChangePath(bool slow)
        {
            if (step > 0)
            {
                // Keep the same address pair and raise the propagation RTT
                // partway through a video, after the first full burst.
                if (slow)
                    for (int i = 1; i <= 2; i++)
                        (queue with { delay = delay + step }).Apply(gates[i].Pid, direction, (uint)(seed + i));
                return;
            }
            if (dip > 0)
            {
                int bottleneck = downlink ? 1 : 2;
                (queue with { kbit = slow ? dip : kbit }).Apply(gates[bottleneck].Pid, direction, (uint)(seed + bottleneck));
            }
        }
        if (plain)
        {
            // Baseline directly across both routed IPv6 subnets. Neither
            // process handles the packets. Keep the exact same packet clock.
            (Socket From, Socket To) Direct(int port)
            {
                Socket from, to;
                const string source = "2001:db8:2:3::2", receiver = "2001:db8:1:3::2";
                using (Inside(right)) from = scope.Own(Datagram(source, port));
                using (Inside(left)) to = scope.Own(Datagram(receiver, port));
                from.ReceiveBufferSize = to.ReceiveBufferSize = 1024 * 1024;
                from.Connect(new IPEndPoint(IPAddress.Parse(receiver), port));
                to.Connect(new IPEndPoint(IPAddress.Parse(source), port));
                // Open the receiver's isolated stateful gateway, just as a
                // Moonlight client would before incoming host packets.
                to.SendAll("probe"u8);
                Pause(.06);
                from.SendAll("ready"u8);
                Check(to.ReadBytes(8).AsSpan().SequenceEqual("ready"u8));
                return (from, to);
            }
            var videoPair = Direct(47998);
            var inputs = Direct(47999);
            var sound = Direct(48000);
            ShapeRoutes();
            var raw = FrameTrain(videoPair.From, videoPair.To, inputs.From, inputs.To, sound.From, sound.To, seconds, key, feedback, recoveryAt, ChangePath, packets);
            Print(Fields(new { seconds, key, packets, feedback, family = "ipv6", delay, initialDelay, step, kbit, loss, seed, limit, congestion = "raw", dip, metrics = raw }));
            Check(raw.I("complete") * 100 >= minPercent * raw.I("frames"), "Raw delivery below requested threshold");
            return;
        }
        Agent phone, desk;
        string[] Flags(int n, string? controller = null)
        {
            List<string> flags = ["--mode", relay != null ? "relay" : symmetric ? "auto" : "direct"];
            if (ipv6) flags.AddRange(["--advertise", $"2001:db8:{n}:3::2"]);
            if (controller != null) flags.AddRange(["--congestion", controller]);
            return flags.ToArray();
        }
        using (Inside(left)) phone = c.Add("phone", Flags(1), Native);
        using (Inside(right)) desk = c.Add("home", Flags(2, cc), Rust);
        c.Trust(phone, desk);
        if (relay != null)
            foreach (var agent in new[] { phone, desk }) agent.Call("paths", new { carrier = relay });
        if (symmetric) Until(()=>new[]{phone,desk}.All(x=>x.Status()["nat"]?["profile"]?["points"]?.GetValue<int>()==2),5);
        // Select a path from a cold directory request, then check the actual
        // carrier on all three media streams. Keep failures in the run log.
        bool automatic = symmetric && relay == null;
        double beganDirectory = Now;
        using (Inside(left))
        {
            if (automatic) phone.Call("discover",new {id=desk.Id,retry=true});
            else phone.Discover(desk);
        }
        int directoryMs = (int)((Now - beganDirectory) * 1000);
        if (automatic)
        {
            var contact=phone.Status().A("devices").Single().At("contact");
            if (contact.S("path")=="relay") relay=contact.S("carrier");
        }
        string path = relay == null ? "direct" : "relay";
        if (shapeSetup) ShapeRoutes();
        long setupWire = relay == null ? 0 : WireBytes();
        double beganSetup = Now;
        var (tx, rx, ctl, peer, audio, sink) = MoonlightSockets(scope, phone, desk, left, right, automatic ? "auto" : path, videoLast);
        var initial = Applications(desk);
        Check(initial.Length == 3 && initial.All(x => x.S("path") == path && x.S("carrier") == (relay ?? "quic")));
        if (ipv6) Check(initial.All(x => x.S("family") == "ipv6"));
        if (symmetric && relay == null) Check(initial.All(x => x.S("family") == "ipv4"));
        if (!shapeSetup) ShapeRoutes();
        long before = desk.Status()["totals"].L("dropped");
        using var stop = new CancellationTokenSource();
        List<long[]> trace = [];
        var recorder = tracing && relay == null ? Task.Run(() =>
        {
            double began = Now;
            while (!stop.Token.WaitHandle.WaitOne(40))
            {
                var s = desk.Status();
                var p = s.A("sessions").First(x => x.S("protocol") == "udp");
                trace.Add([(long)((Now - began)*1000), p.L("rttUs")/1000, p["quic"].L("cwnd"),
                    p["quic"].L("packetsSent"), p["quic"].L("packetsLost"), s["totals"].L("dropped") - before]);
            }
        }) : Task.CompletedTask;
        // Only the two lab NICs at the center. Count each relayed byte in
        // each direction including framing, ACKs and retransmissions.
        static long WireBytes() => File.ReadLines("/proc/net/dev")
            .Where(line => line.TrimStart().StartsWith("wan", StringComparison.Ordinal))
            .Sum(line =>
            {
                var counters = line.Split(':')[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return long.Parse(counters[0]) + long.Parse(counters[8]);
            });
        long wire = relay == null ? 0 : WireBytes();
        double cpu = relay == null ? 0 : ProcessInfo(c.Server!.Pid).D("cpuSeconds");
        double setupMs = Math.Round((Now - beganSetup) * 1000, 3);
        var metrics = FrameTrain(tx, rx, ctl, peer, audio, sink, seconds, key, feedback, recoveryAt, ChangePath, packets);
        long traffic = relay == null ? 0 : WireBytes() - wire;
        double elapsed = relay == null ? 0 : ProcessInfo(c.Server!.Pid).D("cpuSeconds") - cpu;
        stop.Cancel();
        recorder.GetAwaiter().GetResult();
        var final = Applications(desk);
        Check(final.Length == 3 && initial.Select(x => x.Id()).ToHashSet().SetEquals(final.Select(x => x.Id())));
        if (relay != null) Check(traffic > 0 && final.All(x => x.S("path") == "relay" && x.S("carrier") == relay));
        var video = final.SingleOrDefault(x => x.On("video"));
        var senderDrops = video?["videoDrops"]?.GetValue<long>();
        var target = Applications(phone).SingleOrDefault(x => x.On("video"));
        var reported = target?["videoDrops"]?.GetValue<long>();
        if (reports)
        {
            Check(senderDrops != null && reported != null && reported <= senderDrops);
            Check(relay != null || cc is "cubic" or "bbr" ? video.Opt("senderControl") == null : video.Opt("senderControl") == "stream");
            if (dip > 0) Check(reported > 0);
        }
        Print(Fields(new
        {
            seconds,
            key,
            packets,
            feedback,
            family = initial[0].Opt("family") ?? "ipv4",
            nat4Pool, automatic, directoryMs, path,
            relay, downlink, centerWireBytes = traffic, centerCpuSeconds = Math.Round(elapsed, 3),
            shapeSetup, videoLast, setupMs, setupWireBytes = wire - setupWire, totalWireBytes = wire - setupWire + traffic,
            delay,
            initialDelay,
            step,
            kbit,
            loss,
            seed,
            limit,
            congestion = desk.Status().S("congestion"),
            localDrops = desk.Status()["totals"].L("dropped") - before,
            remoteDrops = phone.Status()["totals"].L("dropped"),
            wireLost = relay == null ? final[0]["quic"].L("packetsLost") - initial[0]["quic"].L("packetsLost") : (long?)null,
            dip,
            senderDrops,
            reported,
            metrics,
            trace
        }));
        Check(metrics.I("complete") * 100 >= minPercent * metrics.I("frames"), "Late or incomplete frames above requested threshold");
    }

    private static (Socket, Socket, Socket, Socket, Socket, Socket) MoonlightSockets(
        Scope scope, Agent phone, Agent desk, int left, int right, string mode = "direct", bool videoLast = false)
    {
        Socket tx, rx, ctl, peer, audio, sink;
        using (Inside(right))
        {
            Socket Service(int port)
            {
                var s = scope.Own(new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp));
                s.Bind(new IPEndPoint(IPAddress.Loopback, port));
                s.Timeout(10);
                return s;
            }
            tx = Service(47998);
            ctl = Service(47999);
            audio = Service(48000);
        }
        using (Inside(left))
        {
            var app = desk.Call("preset", new { name = "Moonlight", host = Host, allow = new[] { phone.Id }, preset = "moonlight" });
            phone.Call("connect", new { code = app["code"], mode });
            Socket Setup(int port, Socket sender)
            {
                var client = scope.Own(Udp(Address(Host, port), 8));
                client.ReceiveBufferSize = 1024 * 1024;
                client.SendAll("hello"u8);
                EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                Span<byte> msg = stackalloc byte[8];
                Check(sender.ReceiveFrom(msg, ref remote) == 5 && msg[..5].SequenceEqual("hello"u8));
                sender.Connect(remote);
                sender.SendAll("ready"u8);
                Check(client.ReadBytes(8).AsSpan().SequenceEqual("ready"u8));
                return client;
            }
            var early = videoLast ? null : Setup(47998, tx);
            peer = Setup(47999, ctl);
            sink = Setup(48000, audio);
            rx = early ?? Setup(47998, tx);
        }
        return (tx, rx, ctl, peer, audio, sink);
    }

    // After the application echoes, block all new UDP flows at both
    // disposable gateways. A long-lived session must keep using the path
    // it just authenticated. Never change the timed traversal result.
    private static void FreezeMappings(Dictionary<int, Gateway> gateways)
    {
        foreach (var gateway in gateways.Values)
            Nft(gateway.Pid, """
                table ip cold_only {
                    chain forward {
                        type filter hook forward priority -24; policy accept;
                        ip protocol udp ct state new drop
                    }
                }
                """);
    }

    private static JsonObject TraversalStream(Agent phone, Agent desk, int left, int right, int seconds)
    {
        using var media = new Scope();
        var (tx, rx, ctl, peer, audio, sink) = MoonlightSockets(media, phone, desk, left, right);
        static void CheckFlows(Agent node)
        {
            var flows = Applications(node).Where(s => s.S("protocol") == "udp").ToArray();
            Check(flows.Length >= 3 && flows.Count(s => s.On("video")) == 1 &&
                flows.All(s => s.S("carrier") == "quic" && s.S("path") == "direct" && s.S("family") == "ipv4"));
        }
        CheckFlows(phone);
        CheckFlows(desk);
        const int key = 130;
        long before = desk.Status().At("totals").L("dropped");
        var metrics = FrameTrain(tx, rx, ctl, peer, audio, sink, seconds, key, true, 0, _ => { });
        CheckFlows(phone);
        CheckFlows(desk);
        return Fields(new
        {
            seconds, key, feedback = true, blockedNewFlows = true,
            localDrops = desk.Status().At("totals").L("dropped") - before, metrics
        });
    }

    private static JsonObject FrameTrain(Socket tx, Socket rx, Socket ctl, Socket peer, Socket audio, Socket sink, int seconds, int key, bool feedback, int recoveryAt, Action<bool> changePath, int normal = 10)
    {
        const int fps = 120, size = 1040;
        int total = seconds * fps, sent = 0, received = 0, requests = 0, keys = 0, complete = 0;
        int longest = 0, stall = 0, next = 0, judged = 0, lastRequest = -fps;
        int[] expected = new int[total], got = new int[total], perSecond = new int[seconds];
        int recovery = -1, streak = 0;
        double[] start = new double[total];
        var seen = new bool[total, key];
        byte[] packet = new byte[size];
        List<double> elapsed = [], control = [], sound = [];
        // Distinguish cold-start delay from the steady state. A short
        // stream can hide a lost first refresh behind otherwise good P95.
        List<double> opening = new((fps - 1) * normal + key);
        double? firstFullKeyMs = null;
        bool[] refresh = new bool[total];
        double[] samples = new double[seconds * 200];
        int audioSent = 0;
        List<Socket> read = [];
        double begin = Now;
        bool needKey = false;
        while (true)
        {
            double now = Now;
            if (audioSent < samples.Length && now >= begin + audioSent * .005)
            {
                samples[audioSent] = now;
                WriteInt32BigEndian(packet, audioSent++);
                audio.SendAll(packet.AsSpan(0, 128));
            }
            if (next < total && now >= begin + (double)next / fps)
            {
                // A temporary shortage must not keep prompting full frames
                // indefinitely once the original link has returned.
                if (next == fps * 2 && recoveryAt != 0) changePath(true);
                if (next == fps * 3 && recoveryAt == 3) changePath(false);
                now = Now;
                // A new full frame every two seconds. A feedback run can also
                // request one over the actual reverse UDP control flow.
                refresh[next] = needKey || next % (fps * 2) == 0;
                int count = expected[next] = refresh[next] ? key : normal;
                if (refresh[next]) keys++;
                needKey = false;
                start[next] = now;
                WriteInt32BigEndian(packet, next);
                if (next % 4 == 0) peer.SendAll(packet.AsSpan(0, 4));
                for (int i = 0; i < count; i++)
                {
                    WriteInt32BigEndian(packet.AsSpan(4), i);
                    tx.SendAll(packet);
                }
                sent += count;
                next++;
            }
            while (judged < next && now - start[judged] >= .120)
            {
                if (got[judged] * 5 >= expected[judged] * 4)
                {
                    complete++;
                    perSecond[judged / fps]++;
                    if (recoveryAt > 0 && judged >= fps * recoveryAt && ++streak == fps / 2 && recovery < 0)
                        recovery = judged - fps * recoveryAt - streak + 1;
                    stall = 0;
                }
                else
                {
                    streak = 0;
                    longest = Math.Max(longest, ++stall);
                    if (feedback && judged - lastRequest >= 4 && next < total)
                    {
                        peer.SendAll("I"u8);
                        requests++;
                        lastRequest = judged;
                    }
                }
                judged++;
            }
            if (judged == total && now - start[^1] > .35) break;
            read.Clear();
            read.Add(rx);
            read.Add(ctl);
            read.Add(peer);
            read.Add(sink);
            Socket.Select(read, null, null, next == total ? 5000 : Math.Clamp((int)((begin + Math.Min((double)next / fps, audioSent * .005) - Now) * 1e6), 0, 5000));
            foreach (var socket in read)
            {
                int n = socket.Receive(packet);
                if (socket == ctl)
                {
                    if (n == 1) needKey = true;
                    else ctl.SendAll(packet.AsSpan(0, n));
                    continue;
                }
                int index = ReadInt32BigEndian(packet);
                if (socket == sink)
                {
                    Check(n == 128 && index >= 0 && index < audioSent);
                    sound.Add((Now - samples[index]) * 1000);
                    continue;
                }
                Check(index >= 0 && index < next);
                double age = (Now - start[index]) * 1000;
                if (socket == peer) { control.Add(age); continue; }
                int part = ReadInt32BigEndian(packet.AsSpan(4));
                Check(n == size && part >= 0 && part < expected[index] && !seen[index, part]);
                seen[index, part] = true;
                received++;
                elapsed.Add(age);
                if (index < fps) opening.Add(age);
                if (age <= 120 && ++got[index] == expected[index] && refresh[index])
                    firstFullKeyMs ??= Math.Round((start[index] - begin) * 1000 + age, 3);
            }
        }
        Check(received > 0 && control.Count > 0 && sound.Count > 0);
        return Fields(new
        {
            sent,
            received,
            timely = got.Sum(),
            frames = total,
            complete,
            intact = got.Where((n, i) => n == expected[i]).Count(),
            longest,
            keys,
            requests,
            perSecond,
            firstFullKeyMs,
            firstKeyTimely = got[0],
            firstSecondP95Ms = opening.Count == 0 ? (double?)null : Percentile(opening, 95),
            firstSecondIntact = Enumerable.Range(0, fps).Count(i => got[i] == expected[i]),
            recoveryMs = recovery < 0 ? (double?)null : Math.Round(recovery * 1000.0 / fps, 1),
            p50Ms = Percentile(elapsed, 50),
            p95Ms = Percentile(elapsed, 95),
            audio = sound.Count,
            audio95Ms = Percentile(sound, 95),
            control = control.Count,
            control95Ms = Percentile(control, 95)
        });
    }
}
