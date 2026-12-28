namespace AwaConnect.Lab;

internal static partial class Lab
{
    // An ordinary STUN Binding observer on TCP. It returns only the
    // source on this connection and never learns a peer or a route.
    private static Task<int> TcpReflector(Socket server)
    {
        server.Listen(4);
        return Task.Run(() => {
            int requests = 0;
            try
            {
                while(true)
                {
                    using var conn = server.Accept();
                    conn.Timeout(2);
                    var request = conn.Exact(20);
                    Check(request.AsSpan(0,8).SequenceEqual(Convert.FromHexString("000100002112A442")));
                    var peer = (IPEndPoint)conn.RemoteEndPoint!;
                    byte[] response = [1,1,0,12,..request[4..20],0,32,0,8,0,1,0,0,.. peer.Address.GetAddressBytes()];
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(26),(ushort)(peer.Port ^ 0x2112));
                    for(int i=0;i<4;i++) response[28+i]^=request[4+i];
                    conn.SendAll(response);
                    requests++;
                }
            }
            catch(Exception error) when(error is ObjectDisposedException or SocketException){return requests;}
        });
    }

    // The two device profiles start empty. No center and no relay run in
    // this namespace. The optional helper only knows two public identities.
    // Exercise the mobile scanner's real pairSend / pairFinish API. No
    // helper or STUN. Block only its original UDP source at the lab gateway.
    private static bool ScanBehindNat(string root,Agent a,Agent b,int router,bool blocked,int deadline,out long ms)
    {
        string test = Combine(root,"scanner.awapair");
        a.Run("pair-export","--out",test,"--days","1");
        var hints = b.Run("pair-inspect","--file",test).At("hints");
        int source = hints.A("udp").Select(n=>IPEndPoint.Parse(n.GetValue<string>())).First(p=>p.AddressFamily==AddressFamily.InterNetwork).Port;
        if(blocked) BlockPrimary(router,source);
        var watch = Stopwatch.StartNew();
        var offer=b.Call("pairExport",new {days=7,autoReply=true});
        var sent=ScanRequest(a,offer);
        while(watch.ElapsedMilliseconds<deadline && a.Status()["pairExchange"]?.Opt("phase") is not ("waiting" or "unreachable" or "lost")) Pause(.035);
        ms=watch.ElapsedMilliseconds;
        Check(new[]{a,b}.All(d=>!d.Status()["personal"].B("pair") && d.Status().A("devices").Length==0));
        if(a.Status()["pairExchange"]?.Opt("phase")!="waiting") return false;
        var incoming=b.Status().At("pairExchange");
        Check(incoming.S("phase")=="incoming" && incoming.S("fingerprint")==sent.S("fingerprint"));
        ConfirmPair(b,offer,sent);
        Until(()=>a.Status().B("direct") && b.Status().B("direct"));
        Check(a.Status().A("udpPorts")[0].GetValue<int>()==source);
        return true;
    }

    private static void BlockPrimary(int router,int port)
    {
        Check(privateNetwork && router>0 && port>=1024 && port<=65535);
        Nft(router, $$"""
            table ip unavailable {
                chain forward {
                    type filter hook forward priority -10; policy accept;
                    iifname "inner" ip daddr != {{CenterIp}} udp sport {{port}} drop
                }
            }
            """);
    }

    // Use only disposable peers in the feedback-suppressed fixture. Keep
    // process sampling and the cleanup grace period out of the timed trials.
    private static Task<JsonObject> SampleChecks(Agent node, CancellationToken end, int expectedNoFile)
    {
        int pid = node.Process.Id;
        // The launcher or a runtime can change the inherited soft limit.
        // Read the running device service itself, not the calling shell.
        (string Soft, string Hard) FileLimits()
        {
            var row = File.ReadLines($"/proc/{pid}/limits")
                .Single(line => line.StartsWith("Max open files ", StringComparison.Ordinal))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return (row[3], row[4]);
        }
        var limits = FileLimits();
        if (expectedNoFile > 0)
            Check(limits.Soft == expectedNoFile.ToString() && limits.Hard == limits.Soft,
                $"Expected soft and hard file limits of {expectedNoFile}, observed {limits.Soft}/{limits.Hard}");
        var before = ProcessInfo(pid);
        return Task.Run(() =>
        {
            int peakFds = before.I("fds");
            while (!end.WaitHandle.WaitOne(100))
                peakFds = Math.Max(peakFds, Directory.GetFileSystemEntries($"/proc/{pid}/fd").Length);
            Pause(5);
            var after = ProcessInfo(pid);
            // A host may still be waiting for the user on the other
            // side to launch an app. Check both early and final cleanup.
            Pause(10);
            var settled = ProcessInfo(pid);
            Check(FileLimits() == limits, "Device file limits changed during resource measurement");
            if (expectedNoFile > 0)
            {
                // Measure the actual service, including the runtime, pending sockets
                // and application listeners. A smaller rolling window can send as
                // many checks as a large one while retaining fewer descriptors.
                int reserve = expectedNoFile switch
                {
                    >= 4096 => 720,
                    >= 2048 => 512,
                    >= 1024 => 256,
                    _ => expectedNoFile / 4
                };
                Check(peakFds <= expectedNoFile - reserve, "Too few descriptors left for applications");
            }
            return Fields(new { softLimit = limits.Soft, hardLimit = limits.Hard, before, peakFds, after, settled });
        });
    }

    private static void PairTraversal(Options options)
    {
        string provider = options.Next(), scenario = options.Next();
        bool reverse = options.Flag("--reverse");
        bool both = options.Flag("--both");
        string transport = options.Get("--transport","quic")!;
        bool oneSided = options.Flag("--one-sided");
        bool swap = options.Flag("--swap");
        bool tcpObserver = options.Flag("--tcp-observer");
        bool updates = options.Flag("--addresses");
        bool existingShare = options.Flag("--existing-share");
        bool single = options.Flag("--one-address");
        bool together = options.Flag("--export-first");
        bool interactive = options.Flag("--interactive");
        bool cli = options.Flag("--cli");
        bool revoke = options.Flag("--revoke");
        bool noTcp = options.Flag("--no-tcp");
        bool qr=options.Flag("--qr");
        bool clean=options.Flag("--clean");
        int qrTimeout=options.Int("--qr-timeout-ms",32000);
        bool onlyPrimary=options.Flag("--primary-only");
        Check(qrTimeout is >=1000 and <=45000);
        Check(!onlyPrimary || scenario=="mobile" && !both && provider=="auto");
        long scanMs=0;
        string? require=options.Get("--require");
        Check(require is null or "failed" or "quic" or "tcp");
        Check(!noTcp || transport=="auto");
        Check(!qr || provider=="plain" && scenario=="source" && !swap);
        Check(!clean || qr);
        int extraDelay = options.Int("--extra-delay-ms",0);
        int loss = options.Int("--check-loss",0);
        Check(extraDelay is >=0 and <=180 && loss is >=0 and <=100);
        Check(!updates || provider=="auto");
        Check(!single || updates && !together);
        Check(!together || updates);
        int openDelay = options.Int("--open-delay-ms",0);
        Check(openDelay is >=0 and <=60000);
        Check(!tcpObserver || provider=="auto");
        int tcpBindings=0;
        // Counts only, in caller/host order. A failed UDP binding exchange
        // is a real failure, even if no direct indication reached a gateway.
        int[] udpBindings = [0, 0];
        Check(transport is "quic" or "auto" or "tcp");
        Check(!oneSided || transport!="quic");
        int sharing = options.Int("--sharing", scenario == "mobile" ? 2048 : 0);
        bool app = options.Flag("--app");
        bool recordShape = options.Flag("--record-shape");
        int streamSeconds = options.Int("--stream-seconds",0);
        Check(streamSeconds == 0 || streamSeconds is >= 2 and <= 60 && app && scenario is ("mobile" or "paired") &&
            transport == "quic" && !recordShape && !revoke);
        JsonObject? media = null;
        bool resources = options.Flag("--resources");
        Check(!resources || recordShape);
        int expectedNoFile = options.Int("--expected-nofile", 0);
        Check(expectedNoFile == 0 || resources && expectedNoFile > 0);
        bool withdraw = options.Flag("--withdraw");
        Check(!withdraw || resources && both && provider == "auto");
        Check(!recordShape || app && scenario == "mobile" && provider is "auto" or "helper" &&
            !qr && !interactive && !updates && !tcpObserver && transport == "quic" &&
            loss == 0 && extraDelay == 0);
        Check(!interactive || !app && provider=="helper");
        Check(!cli || interactive);
        bool fixedPort = options.Flag("--fixed");
        bool oldPeer = options.Flag("--old-peer");
        bool oldServer = options.Flag("--old-helper");
        int transferMs = options.Int("--delay-reply-ms", 0);
        bool handover = options.Flag("--handover");
        bool reuse = options.Flag("--reuse");
        bool concurrent = options.Flag("--concurrent");
        bool reopen = options.Flag("--reopen");
        Check(!concurrent || app);
        Check(!existingShare || updates && !single && app);
        int retries = options.Int("--retries", -1);
        Check(retries is >= -1 and <= 4);
        int misses = options.Int("--misses", 0);
        Check(misses == 0 || provider == "helper" && misses is >= 1 and <= 4);
        options.End();
        Check(transferMs is >= 0 and <= 60_000);
        Check(!handover || scenario == "mobile" && streamSeconds == 0);
        Check(provider is "helper" or "stun" or "auto" or "plain");
        Check(scenario is "mobile" or "restricted" or "paired" or "source" or "return" or "ordinary" or "scrambled" or "blocked");
        Check(scenario == "mobile" ? sharing is 512 or 1024 or 2048 or 4096 or 16384 : sharing == 0);
        Check(!reverse || scenario == "mobile");
        Check(!both || scenario == "mobile" && !reverse);
        Check(!oldServer || provider == "helper");
        Isolated();
        using var scope = new Scope();
        string root = scope.Own(new Temp()).Folder;
        int port = Port();
        var gateways = new Dictionary<int,Gateway>();
        string mode = scenario switch {
            "restricted" => "stacked-random",
            "scrambled" => "stacked-random-tcp",
            "blocked" => "stacked-no-udp",
            _ => "stacked"
        };
        int pa = Network(scope, 1, scenario == "return" ? "public" : mode, port, 12+extraDelay, 0, gateways,
            scenario is "restricted" or "scrambled" || both, sharing: reverse ? 0 : sharing);
        int pb = Network(scope, 2, scenario == "source" ? "public" : mode, port, 4+extraDelay, 0, gateways,
            scenario is "restricted" or "scrambled" || both, sharing: reverse || both ? sharing : 0);
        // No late link-local IPv6 DAD event during an IPv4-only trial.
        // A real handover invalidates a helper watch and gets its own test.
        foreach (int pid in new[] { pa, pb })
        {
            using var net = Inside(pid);
            File.WriteAllText("/proc/sys/net/ipv6/conf/all/disable_ipv6", "1\n");
        }
        if (loss>0) foreach (var (side,router) in gateways) ImpairChecks(router.Pid,side,loss);
        if (recordShape) foreach (var (side,router) in gateways) MeasureChecks(router.Pid,side,true);
        string? old = Environment.GetEnvironmentVariable("AWA_OLD_HELPER");
        Check(!(oldServer || oldPeer) || !string.IsNullOrEmpty(old));
        Agent a, b;
        using (Inside(pa)) a = Fresh(scope, root, "Caller", fixedPort ? ["--udp-port", "37001"] : []);
        using (Inside(pb)) b = Fresh(scope, root, "Host", [], oldPeer ? old : null);
        foreach (var agent in new[] { a,b }) {
            if(noTcp) agent.Call("paths", new {transport,tcp=false,punch=false});
            else if(transport=="quic") agent.Call("paths", new { transport });
            else agent.Call("paths",new {transport,tcp=true,punch=!oneSided || agent==a});
        }
        if (retries >= 0)
            foreach (var agent in new[] { a, b })
                agent.Call("paths", new { traversalRetries = retries });
        Echo tcp,udp;
        using (Inside(pb))
        {
            tcp = scope.Own(new Echo());
            udp = scope.Own(new Echo("udp"));
        }
        string? t = null, u = null;
        void AttachApplications()
        {
            t = tcp.Link(a,b,"direct").Dest;
            u = udp.Link(a,b,"direct").Dest;
        }
        string endpoint = Address(CenterIp,port);
        void Pair() => PairFiles(root,swap?b:a,swap?a:b,transferMs);
        if (provider == "auto")
        {
            // First pair without a public endpoint. Two authenticated
            // updates on the same relationship must be enough to reopen it.
            if (updates) PairFiles(root,a,b);
            // The host shared yesterday. Keep both listeners intact while
            // exchanging new addresses. No fresh share notification may
            // wake the job or replace an existing application endpoint.
            if (existingShare) AttachApplications();
            // A standard binding reflector. It has no session state,
            // pairing keys, routing logic or connection to a center.
            var socket = scope.Own(Datagram(CenterIp,port));
            using var watch = tcpObserver ? new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) : null;
            watch?.Bind(new IPEndPoint(IPAddress.Parse(CenterIp),port));
            var tcpReflector=watch==null?null:TcpReflector(watch);
            var reflector = Task.Run(() =>
            {
                IPAddress caller = IPAddress.Parse("192.0.2.2"), host = IPAddress.Parse("198.51.100.2");
                void Served(IPAddress address)
                {
                    Check(address.Equals(caller) || address.Equals(host));
                    udpBindings[address.Equals(caller) ? 0 : 1]++;
                }
                try { while (true) Reflect(socket, null, true, keepAlive: true, served: Served); }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            });
            foreach (var agent in new[] { a,b })
                agent.Call("paths", new {stun=endpoint,autoIpv4="custom"});
            if (updates)
            {
                var (x,y)=swap?(b,a):(a,b);
                static JsonNode Export(Agent from,Agent to) => from.Call("pairExport",new{peer=to.Id});
                static void Apply(Agent target, JsonNode doc) => target.Call("pairImport",new{document=doc["document"],fingerprint=doc["fingerprint"]});
                var firstUpdate = Export(x,y);
                var secondUpdate = together ? Export(y,x) : null;
                Apply(y,firstUpdate);
                if (!single)
                {
                    secondUpdate ??= Export(y,x);
                    if (transferMs>0) Pause(transferMs/1000d);
                    Apply(x,secondUpdate);
                }
            }
            else Pair();
            socket.Dispose();
            watch?.Dispose();
            if(tcpReflector!=null) tcpBindings=tcpReflector.GetAwaiter().GetResult();
            Check(reflector.Wait(2000));
        }
        else if (provider == "stun")
        {
            var socket = scope.Own(Datagram(CenterIp,port));
            var observed = Task.Run(() => Reflect(socket,null));
            foreach (var agent in new[] { a,b }) agent.Call("paths", new { stun=endpoint });
            Pair();
            Check(observed.Wait(5000), "Both signed files must carry a STUN observation");
            socket.Dispose();
        }
        else if(qr)
        {
            if(!ScanBehindNat(root,a,b,gateways[1].Pid,!clean,qrTimeout,out scanMs)) {
                Console.WriteLine(Fields(new {provider,scenario,qr,clean,qrTimeout,scanMs,path="failed",elapsedMs=scanMs,paired=false,tcpOpens=0,udpDatagrams=0}).ToJsonString());
                Check(require is null or "failed");
                return;
            }
        }
        else Pair();
        if (onlyPrimary)
        {
            // Synthetic firewall on the stable leg. Only the exact main
            // UDP listener can leave this gateway for the other peer.
            int gateway=gateways[reverse?1:2].Pid;
            int primary=(reverse?a:b).Status().A("udpPorts")[0].GetValue<int>();
            Check(primary>=1024 && primary<=65535);
            Nft(gateway, $$"""
                table ip single_listener {
                    chain forward {
                        type filter hook forward priority -10; policy accept;
                        iifname "inner" ip daddr != {{CenterIp}} udp sport != {{primary}} drop
                    }
                }
                """);
        }
        if (!qr && scenario is ("paired" or "source"))
        {
            foreach (var (i, gateway) in gateways)
            {
                int local = (i == 1 ? a : b).Status().A("udpPorts")[0].GetValue<int>();
                BlockPrimary(gateway.Pid,local);
            }
        }
        using var sampling = resources ? new CancellationTokenSource() : null;
        var samples = sampling == null ? null : new[]
        {
            SampleChecks(a, sampling.Token, expectedNoFile),
            SampleChecks(b, sampling.Token, expectedNoFile)
        };
        // Catalog tests must not get an accidental reverse connection
        // from a share-change notification sent just before the dial.
        if (app && !existingShare) AttachApplications();
        if (existingShare)
        {
            var bound = a.Status().A("accesses").Select(route => route.S("bound")).ToArray();
            Check(bound.Length == 2 && bound.Contains(t) && bound.Contains(u), "Address refresh changed an application listener");
        }
        Child? helper = null;
        if (provider == "helper")
        {
            var relayFree = new Agent(Combine(root, "helper"),oldServer ? old! : Rust);
            string card = relayFree.Run("helper-init","--endpoint",endpoint).S("card");
            helper = scope.Own(new Child([relayFree.Exe,"--data",relayFree.Home,"helper","--listen",endpoint,
                "--allow",$"{a.Id},{b.Id}"]));
            foreach (var agent in new[] {a,b}) agent.Call("paths",new {helper=card});
            Until(() => new[]{a,b}.All(agent=>{
                var status = agent.Status().At("personal").At("helper");
                return status.B("connected") && (scenario=="blocked" || status.A("observed").Length==1);
            }),8);
            if (transport!="quic") Pause(.23);
        }
        if (scenario == "mobile" && !recordShape)
            foreach (var (n, router) in gateways) MeasureChecks(router.Pid,n);
        if (misses > 0)
            foreach (var gateway in gateways.Values)
                Nft(gateway.Pid, $$"""
                    table ip temporary_loss {
                        set blocked {
                            type inet_proto
                            flags timeout
                            elements = { udp timeout {{3880 + 4160 * (misses - 1)}}ms }
                        }
                        chain forward {
                            type filter hook forward priority -11; policy accept;
                            iifname "inner" ip daddr != {{CenterIp}} ip protocol @blocked drop
                        }
                    }
                    """);
        var witnessed = new[]{a,b}.Select(agent => agent.Status()["personal"]?["helper"]?["tcpPeers"]?.GetValue<int>() ?? 0).ToArray();
        if (oneSided || oldPeer || oldServer) Check(witnessed.All(n=>n==0));
        string? carrier = null;
        if (openDelay>0) Pause(openDelay / 1000d);
        var clock = Stopwatch.StartNew();
        Task changed = handover ? InPeer(pa, () => {
            Pause(.22);
            foreach (int pid in new[] { pa, pb })
                Ip(pid,"addr","add","10.250.100.9/32","dev","lan");
            return true;
        }) : Task.CompletedTask;
        var response = app ? null : cli ? a.Run("ls", "Host", "--json") : a.Send("discover",new {id=b.Id,retry=interactive});
        bool ok = cli ? response!.A("items").Length==0 : response?.B("ok") ?? true;
        long? first = ok && !app ? clock.ElapsedMilliseconds : null;
        bool afterStop = false, reused = false, reopened = false;
        string? dialFailure = null;
        if (ok)
        {
            t ??= tcp.Link(a,b,"direct").Dest;
            u ??= udp.Link(a,b,"direct").Dest;
            using var inside = Inside(pa);
            using var stream = Connect(t,32);
            byte[] bytes=RandomBytes(907);
            using var packets = Udp(u,32);
            try {
                if(concurrent) {
                    stream.SendAll(bytes);
                    packets.SendAll(bytes);
                    Check(stream.Exact(bytes.Length).SequenceEqual(bytes));
                }
                else stream.RoundTrip(bytes);
            }
            catch (Exception e) when (app && e is SocketException or EndOfStreamException or LabError)
            {
                // A failed local dial can either reset or close the accepted
                // stream. A partial delivery or a failed echo is a test error.
                Check(tcp.Hits == 0 && udp.Hits == 0,
                    $"Echo failed after reaching the service ({e.GetType().Name}, TCP {tcp.Hits}/{tcp.Count}, UDP {udp.Hits}/{udp.Count})");
                dialFailure = e.GetType().Name;
                ok = false;
            }
            if(ok)
            {
                first ??= clock.ElapsedMilliseconds;
                if(concurrent) Check(packets.ReadBytes().SequenceEqual(bytes));
                else packets.RoundTrip(bytes);
                var flows=Applications(a);
                Check(flows.Length==2 && flows.All(s=>s.B("offline") && s.S("path")=="direct"));
                carrier=flows[0].S("carrier");
                Check((carrier is "tcp" or "quic") && (transport=="auto" || carrier==transport));
                Check(flows.All(s=>s.S("carrier")==carrier && (carrier=="tcp" || s.S("family")=="ipv4")));
                Check(tcp.Hits==1 && udp.Hits==1 && tcp.Count==bytes.Length && udp.Count==bytes.Length);
                if (helper!=null)
                {
                    helper.Dispose();
                    Until(()=>!a.Status().At("personal").At("helper").B("connected"));
                    stream.RoundTrip("after helper"u8);
                    packets.RoundTrip("after helper"u8);
                    afterStop=true;
                }
                if (reopen) reopened = a.Send("discover",new {id = b.Id}).B("ok");
                if (reuse)
                {
                    // Reject all new UDP flows. A catalog read in the
                    // other direction now needs the authorized transport.
                    FreezeMappings(gateways);
                    reused = b.Send("discover", new {id = a.Id}).B("ok");
                    stream.RoundTrip("survives reverse request"u8);
                }
                if (streamSeconds > 0)
                {
                    if (!reuse) FreezeMappings(gateways);
                    media = TraversalStream(a, b, pa, pb, streamSeconds);
                }
                if (revoke) {
                    b.Call("untrust",new{id=a.Id});
                    Check(stream.Closed());
                    Check(!a.Send("discover",new{id=b.Id}).B("ok"));
                    Check(tcp.Hits==1 && udp.Hits==(afterStop?2:1) && b.Status().A("devices").Length==0);
                }
            }
        }
        Check(a.Status().At("totals").L("relay")==0 && b.Status().At("totals").L("relay")==0);
        if (!ok) Check(tcp.Hits==0 && udp.Hits==0);
        changed.GetAwaiter().GetResult();
        if (recordShape) Check(!ok, "Observation fixture must exclude feedback from direct paths.");
        var observations=scenario=="mobile" ? CompareMappings(gateways[reverse?2:1].Pid,gateways[reverse?1:2].Pid,recordShape) : null;
        long elapsedMs = first ?? clock.ElapsedMilliseconds;
        if (withdraw)
        {
            var activeShares = b.Status().A("services");
            Check(activeShares.Length == 2);
            foreach (var share in activeShares) b.Call("disable", new { id = share.Id() });
        }
        sampling?.Cancel();
        var usage = samples == null ? null : Task.WhenAll(samples).GetAwaiter().GetResult();
        if (usage != null)
        {
            foreach (var sample in usage)
                Check(sample.At("settled").I("fds") <= sample.At("before").I("fds")+16, "Temporary listeners still open");
            if (withdraw) Check(usage[1].At("after").I("fds") <= usage[1].At("before").I("fds")+16, "Readers survived share withdrawal");
        }
        var result = Fields(new {provider,scenario,sharing,reverse,both,app,fixedPort,oldPeer,oldServer,transferMs,handover,reuse,reused,retries,misses,withdraw,
            updates,existingShare,single,together,interactive,cli,revoke,noTcp,qr,clean,scanMs,qrTimeout,onlyPrimary,extraDelay,loss,
            carrier,transport,oneSided,witnessed,concurrent,reopen,reopened,swap,tcpObserver,tcpBindings,udpBindings,openDelay,path=ok?"direct":"failed", elapsedMs, afterStop, usage, streamSeconds, media,
            error=dialFailure ?? response?.Opt("error"),tcpOpens=tcp.Hits,udpDatagrams=udp.Hits,observations,
            outbound=a.Status()["nat"]?["traversal"],inbound=b.Status()["nat"]?["traversal"]});
        Console.WriteLine(result.ToJsonString());
        Check(require==null || (ok ? carrier==require : require=="failed"));
        if (require is "tcp" or "quic") Check((!reuse || reused) && (!reopen || reopened));
    }
}
