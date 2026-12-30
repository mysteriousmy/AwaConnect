namespace AwaConnect.Lab;

internal static partial class Lab
{
    // Simulate loss of a primary path or both primaries. Any working
    // pair must pass both stateful filters and authenticate over QUIC.
    private static void Traversal(Options options)
    {
        string scenario=options.Next();
        bool legacy=options.Flag("--legacy");
        bool singleObserver=options.Flag("--single-observer");
        bool sharedObserver=options.Flag("--shared-observer");
        bool blockSecondary=options.Flag("--block-secondary");
        bool switchObserver=options.Flag("--switch-observer");
        Check(!sharedObserver || !legacy && !singleObserver && scenario=="mobile");
        Check(!blockSecondary || sharedObserver && !switchObserver);
        Check(!switchObserver || sharedObserver);
        bool tcpPunch=options.Flag("--tcp-punch");
        string? carrier=null;
        bool expectV1=options.Flag("--expect-v1");
        bool partial=options.Flag("--partial");
        bool randomHome=options.Flag("--random-home");
        bool both=options.Flag("--both");
        bool reverse=options.Flag("--reverse");
        bool observe=options.Flag("--measure");
        bool recordShape=options.Flag("--record-shape");
        bool resources=options.Flag("--resources");
        int expectedNoFile=options.Int("--expected-nofile",0);
        string? peerAgent=options.Get("--peer-agent");
        bool oldObserver=options.Flag("--peer-without-shared");
        Check(!oldObserver || peerAgent != null && sharedObserver && !switchObserver);
        Check(!resources || recordShape);
        Check(expectedNoFile == 0 || resources && expectedNoFile > 0);
        int extraDelay=options.Int("--extra-delay-ms",0);
        int loss=options.Int("--check-loss",0);
        Check(extraDelay is >=0 and <=180 && loss is >=0 and <=100);
        int sharing=options.Int("--sharing",scenario=="mobile"?2048:0);
        bool hold=options.Flag("--hold");
        bool retry=options.Flag("--retry");
        bool app=options.Flag("--app");
        string? reconnect=options.Get("--reconnect");
        Check(reconnect == null || reconnect is ("stale" or "cooling") && scenario=="paired" && (app || retry));
        Check(peerAgent == null || scenario=="mobile" && app && File.Exists(peerAgent));
        int streamSeconds=options.Int("--stream-seconds",0);
        Check(streamSeconds==0 || streamSeconds is >=2 and <=60 && app && scenario is ("mobile" or "paired") && !recordShape && !tcpPunch);
        bool cancel=options.Flag("--cancel");
        int configured=options.Int("--retries",-1);
        int peerRetries=options.Int("--peer-retries",-1);
        Check(peerRetries is >=-1 and <=4);
        int misses=options.Int("--misses",retry || app ? 1 : 0);
        Check(configured is >=-1 and <=4 && misses is >=0 and <=4);
        Check(!cancel || app && scenario is "restricted" or "cooldown");
        Check(!expectV1 || scenario=="cross" && !legacy && configured==0);
        Check(!partial || scenario=="cross");
        Check(!randomHome || scenario is "restricted" or "mobile");
        Check(!both || scenario=="mobile" && !reverse);
        Check(!tcpPunch || app && scenario is ("mobile" or "restricted") && !cancel);
        Check(!singleObserver || !legacy && scenario=="mobile");
        Check(scenario=="mobile" ? sharing is 512 or 1024 or 2048 or 4096 or 16384 : sharing==0 && !reverse);
        Check(!observe || scenario is "restricted" or "mobile");
        Check(!recordShape || observe && app && scenario=="mobile" && !tcpPunch && !cancel &&
            !legacy && !singleObserver && !hold && loss==0 && extraDelay==0 && randomHome==both);
        int limit=app || retry ? configured<0 ? 2 : configured : 0;
        options.End();
        Check(scenario is "primary" or "paired" or "cross" or "cooldown" or "second" or "restricted" or "ordinary" or "fixed" or "relay" or "mobile");
        Isolated();
        using var scope=new Scope();
        using var center=new Cluster(120,CenterIp,dashboard:switchObserver,
            serveArgs: legacy || singleObserver || switchObserver ? [] :
                sharedObserver ? ["--quic-port","28432"] : ["--stun-alt-port","28431"]);
        Dictionary<int,Gateway> gateways=[];
        string mode=scenario=="restricted"?"stacked-random":"stacked";
        int mobile=Network(scope,1,mode,center.Port,12+extraDelay,0,gateways,randomHome,sharing:reverse?0:sharing);
        int desk=Network(scope,2,mode,center.Port,4+extraDelay,0,gateways,randomHome,sharing:reverse||both?sharing:0);
        if (blockSecondary)
            Nft(gateways[1].Pid,$$"""
                table ip restricted_secondary {
                    chain forward {
                        type filter hook forward priority -11; policy accept;
                        iifname "inner" ip daddr {{CenterIp}} udp dport 28432 drop
                    }
                }
                """);
        Agent a,b;
        using(Inside(mobile)) a=center.Add("mobile",scenario=="fixed"?["--udp-port","41701"]:[]);
        using(Inside(desk)) b=center.Add("home", exe: peerAgent);
        center.Trust(a,b);
        if(tcpPunch)
            foreach(var agent in new[]{a,b}) agent.Call("paths",new {tcp=true,punch=true,transport="auto"});
        Check(a.Status().At("personal").I("traversalRetries")==2);
        Check(a.Error("paths",new{traversalRetries=5})=="invalid_request");
        if(configured>=0)a.Run("paths","--traversal-retries",configured.ToString());
        if(peerRetries>=0)b.Run("paths","--traversal-retries",peerRetries.ToString());
        Echo? streamTarget=null, packetTarget=null;
        string? streamId=null, packetId=null;
        if(app)
        {
            using(Inside(desk))
            {
                streamTarget=scope.Own(new Echo());
                packetTarget=scope.Own(new Echo("udp"));
            }
            streamId=streamTarget.Link(a,b).Route.Id();
            packetId=packetTarget.Link(a,b).Route.Id();
            // Clear any transport opened by the share change notifications.
            a.Stop();
            b.Stop();
            using(Inside(desk))b.Start();
            using(Inside(mobile))a.Start();
            Until(()=>new[]{a,b}.All(agent=>agent.Status().A("devices").Single().B("online")));
        }
        Check(a.Status().At("personal").I("traversalRetries")== (configured<0?2:configured));
        Until(()=>new[]{a,b}.All(x=>x.Status().At("nat").B("observed")),5);
        int? Points(Agent agent) => agent.Status()["nat"]?["profile"]?["points"]?.GetValue<int>();
        if (switchObserver)
        {
            int previous = 0;
            Until(() => Points(a)==1 && Points(b)==1,5);
            foreach (int port in new[] {28432, 0, 28433})
            {
                center.Api("relay/quic", new { previous, port }, 204);
                Until(() => new[]{a,b}.All(agent => agent.Status().I("relayQuicPort")==port &&
                    Points(agent)==(port == 0 ? 1 : 2)),5);
                previous = port;
            }
        }
        if(!legacy) Until(()=> Points(a)==(singleObserver || blockSecondary ? 1 : 2) &&
            Points(b)==(singleObserver || oldObserver ? 1 : 2),5);
        if(tcpPunch) Until(()=>TcpReady(a) && TcpReady(b));
        int x=a.Status().A("udpPorts")[0].GetValue<int>(),y=b.Status().A("udpPorts")[0].GetValue<int>();
        if (reconnect=="stale")
        {
            // The old transport still appears open when both primaries
            // disappear. Only a new coordinated pool can carry the next open.
            a.Discover(b);
            Check(Contact(a).B("quicOpen"));
        }
        if (reconnect=="cooling")
        {
            // A background directory refresh missed both pools. Restore
            // connectivity before its negative cache entry expires.
            foreach (var gw in gateways.Values)
                Nft(gw.Pid,$$"""
                    table ip outage {
                        chain forward {
                            type filter hook forward priority -11; policy accept;
                            iifname "inner" ip daddr != {{CenterIp}} ip protocol udp drop
                        }
                    }
                    """);
            a.Discover(b);
            Check(Contact(a).S("path")=="relay");
            foreach (var gw in gateways.Values) Nft(gw.Pid,"delete table ip outage");
        }
        if(scenario=="cooldown")
        {
            // Force one fast grant, then reconnect just A. B retains the
            // broker's original cooldown, while A has no reusable channel.
            Nft(gateways[2].Pid,$$"""
                table ip warmup {
                    chain forward {
                        type filter hook forward priority -10; policy accept;
                        iifname "inner" ip daddr != {{CenterIp}} udp sport {{y}} drop
                    }
                }
                """);
            a.Discover(b);
            var warmup=a.Status().At("nat").At("traversal");
            Check(warmup.A("rounds").Length==2 && warmup.S("path")=="quic",warmup.ToJsonString());
            a.Stop();
            using(Inside(mobile))a.Start();
            Until(()=>a.Online() && a.Status().At("nat").B("observed") && b.Status().A("devices").Single().B("online"),3);
            x=a.Status().A("udpPorts")[0].GetValue<int>();
        }
        if(scenario is "primary" or "paired" or "cross" or "cooldown" or "second" or "fixed")
        {
            foreach(var (n,gw) in gateways)
            {
                int local=n==1?x:y,remote=n==1?y:x;
                string match=scenario is "paired" or "cross" or "cooldown" or "second"?$"udp sport {local}":$"udp sport {local} udp dport {remote}";
                Nft(gw.Pid,$$"""
                    table ip primary_path {
                        chain forward {
                            type filter hook forward priority -10; policy accept;
                            iifname "inner" ip daddr != {{CenterIp}} {{match}} drop
                        }
                    }
                    """);
                if(scenario=="cross")
                {
                    if(partial)
                    {
                        // Lose one registration on A, two on B. Keep
                        // the primary observer and alternate port intact.
                        Nft(gw.Pid,$$"""
                            table ip missing_samples {
                                chain forward {
                                    type filter hook forward priority -11; policy accept;
                                    iifname "inner" ip daddr {{CenterIp}} udp dport {{center.Port}} udp sport != {{local}} numgen inc mod 64 < {{n}} drop
                                }
                            }
                            """);
                    }
                    // Block the first non-primary pair for each temporary
                    // socket, including every retransmission of that pair.
                    // Waiting longer on the original pairing cannot pass.
                    Nft(gw.Pid,$$"""
                        table ip first_pair {
                            set attempted { type inet_service; flags dynamic; size 128; }
                            set blocked { type inet_service . inet_service; flags dynamic; size 128; }
                            chain learn {
                                udp sport @attempted return
                                add @attempted { udp sport } add @blocked { udp sport . udp dport }
                            }
                            chain forward {
                                type filter hook forward priority -9; policy accept;
                                iifname "inner" ip daddr != {{CenterIp}} udp dport != {{remote}} jump learn
                                iifname "inner" ip daddr != {{CenterIp}} udp sport . udp dport @blocked drop
                            }
                        }
                        """);
                }
                if(scenario=="second")
                {
                    // Both primaries stay blocked. The first pool also
                    // loses every packet to the peer, but not to the center.
                    Nft(gw.Pid,$$"""
                        table ip temporary_loss {
                            set blocked {
                                type inet_proto
                                flags timeout
                                elements = { udp timeout {{(misses==0 ? 1750 : 4100 + 4400*(misses-1))}}ms }
                            }
                            chain forward {
                                type filter hook forward priority -11; policy accept;
                                iifname "inner" ip daddr != {{CenterIp}} ip protocol @blocked drop
                            }
                        }
                        """);
                }
            }
        }
        if(loss>0)
            foreach(var (side,router) in gateways) ImpairChecks(router.Pid,side,loss);
        if(observe)
            foreach(var (side,router) in gateways) MeasureChecks(router.Pid,side,recordShape);
        if(scenario=="relay")a.Call("paths",new{transport="relay",carrier="h2"});
        using var sampling = resources ? new CancellationTokenSource() : null;
        var samples = sampling == null ? null : new[]
        {
            SampleChecks(a, sampling.Token, expectedNoFile),
            SampleChecks(b, sampling.Token, expectedNoFile)
        };
        var time=Stopwatch.StartNew();
        try
        {
            if(app)
            {
                // Start both listeners before either opening finishes. They
                // must share one preparation, each with a distinct data grant.
                var routes=a.Status().A("accesses");
                string Dest(string? id)=>routes.Single(r=>r.Id()==id).S("bound");
                using var ns=Inside(mobile);
                using var stream=Connect(Dest(streamId),32);
                using var packets=Udp(Dest(packetId),32);
                var payload=RandomBytes(971);
                stream.SendAll(payload);
                packets.SendAll(payload);
                if(cancel)
                {
                    Until(()=>scenario=="cooldown"
                        ? a.Status()["nat"]?["traversal"]?["cooldownMs"]?.GetValue<int>()>0
                        : a.Status()["nat"]?["traversal"]?["rounds"]?.AsArray().Count>=2,3);
                    Check(a.Sessions.Count(s=>s.S("protocol")=="catalog" && s.B("outgoing"))==1);
                    a.Call("disable",new{id=streamId});
                    Check(stream.Closed(1), "Disabled listener kept accepting a prepared stream");
                    Check(a.Sessions.Any(s=>s.S("protocol")=="catalog" && s.B("outgoing")),
                        "Disabling TCP canceled the UDP listener's preparation");
                    a.Call("disable",new{id=packetId});
                    Until(()=>a.Sessions.Length==0 && b.Sessions.Length==0,2);
                    Check(streamTarget!.Hits==0 && packetTarget!.Hits==0);
                    Console.WriteLine(Fields(new{scenario,app,cancel,limit,elapsedMs=time.ElapsedMilliseconds,
                        tcpOpens=streamTarget.Hits,udpDatagrams=packetTarget.Hits,remaining=a.Sessions.Length}).ToJsonString());
                    return;
                }
                Check(stream.Exact(payload.Length).SequenceEqual(payload));
                Check(packets.ReadBytes().SequenceEqual(payload));
                Check(streamTarget!.Hits==1 && packetTarget!.Hits==1 &&
                    streamTarget.Count==payload.Length && packetTarget.Count==payload.Length,
                    "Application data was replayed");
                var flows=Applications(a);
                Check(flows.Length==2 && flows.Select(f=>f.S("path")).Distinct().Count()==1);
                carrier=flows.Select(f=>f.S("carrier")).Distinct().Count()==1?flows[0].S("carrier"):"mixed";
            }
            else if(retry) a.Call("discover", new { id = b.Id, retry = true });
            else a.Discover(b);
        }
        catch
        {
            Console.Error.WriteLine(Fields(new{scenario,elapsedMs=time.ElapsedMilliseconds,
                outbound=a.Status()["nat"]?["traversal"],inbound=b.Status()["nat"]?["traversal"]}).ToJsonString());
            throw;
        }
        time.Stop();
        var sa=a.Status(); var sb=b.Status();
        var ra=sa["nat"]?["traversal"]; var rb=sb["nat"]?["traversal"];
        string path=sa.A("devices").Single().At("contact").S("path");
        if (recordShape) Check(path == "relay", "Observation fixture must exclude feedback from direct paths.");
        var observations=observe ? CompareMappings(gateways[reverse?2:1].Pid,gateways[reverse?1:2].Pid,recordShape) : null;
        JsonObject? media=null;
        if(streamSeconds>0 && path=="direct")
        {
            Check(carrier=="quic");
            FreezeMappings(gateways);
            media=TraversalStream(a,b,mobile,desk,streamSeconds);
        }
        sampling?.Cancel();
        var usage = samples == null ? null : Task.WhenAll(samples).GetAwaiter().GetResult();
        if (usage != null)
            foreach (var sample in usage)
                Check(sample.At("settled").I("fds") <= sample.At("before").I("fds")+16, "Temporary listeners still open");
        Console.WriteLine(Fields(new{scenario,reconnect,legacy,expectV1,partial,randomHome,both,app,limit,sharing,reverse,extraDelay,loss,observations,elapsedMs=time.ElapsedMilliseconds,path,singleObserver,tcpPunch,carrier,streamSeconds,media,
            usage,customPeer=peerAgent != null,sharedObserver,blockSecondary,switchObserver,oldObserver,
            tcpOpens=streamTarget?.Hits,udpDatagrams=packetTarget?.Hits,
            profile=sa["nat"]?["profile"],outbound=ra,inbound=rb}).ToJsonString());
        if(tcpPunch)
        {
            Check(path is "direct" or "relay");
            if(path=="direct") Check(carrier is "tcp" or "quic" or "mixed");
            return;
        }
        if(scenario=="relay")
        {
            Check(path=="relay" && ra==null && rb==null);
            return;
        }
        Check(ra!=null && rb!=null);
        if (reconnect!=null)
            Check(path=="direct" && ra!.S("path")=="quic" && ra.I("retryLimit")==limit,
                "Reconnect did not use a fresh QUIC search with the configured retry limit");
        var rounds=ra!.A("rounds");
        if(scenario=="mobile")
        {
            foreach (var report in new[] {ra, rb!})
            {
                foreach (var check in report.A("rounds").Where(r=>r.Opt("strategy")=="expanded-rotation"))
                {
                    Check(!singleObserver && !blockSecondary && !legacy && check.S("peerMapping")=="changed");
                    Check(check.I("sockets") is >= 1 and <= 41 && check.I("candidates") is >= 1 and <= 41);
                    Check(check.I("listening") is >= 0 and <= 80 && check.I("pairSent") is >= 0 and <= 1600);
                    CheckLocalSenders(check);
                    if ((ReferenceEquals(report,ra) ? configured : peerRetries) == 0)
                        Check((check["localSockets"]?.GetValue<int>() ?? 0) == 0);
                    Check(expectedNoFile is 0 or >=1024, "A small file limit cannot negotiate the expanded plan");
                }
            }
            if (blockSecondary || oldObserver)
                foreach (var report in new[] {ra, rb!})
                    Check(report.A("rounds").Skip(1).All(r=>r.I("sockets")<=24 && r.S("peerMapping")=="unknown"));
            if(singleObserver)
            {
                foreach (var status in new[] { sa, sb })
                {
                    var nat = status.At("nat");
                    var profile = nat.At("profile");
                    Check(profile.I("points") == 1 && profile.S("mapping") == "unknown");
                    var checks = nat.At("traversal").A("rounds").Skip(1);
                    Check(checks.All(r => r.S("peerMapping") == "unknown"));
                    foreach (var check in checks.Where(r => r.Opt("strategy") is "rotation" or "paced-anchors" or "paced-fanout"))
                        Check(check.I("sockets") == 24 && check.I("candidates") <= 24);
                }
            }
            // No forced success or failure. Count both outcomes and verify
            // that the selected path really carried authenticated traffic.
            Check(path is "direct" or "relay");
            Check(ra.S("path")== (path=="direct"?"quic":"relay"));
            Check(ra.I("retryIndex")<=limit);
            if(app)Check(ra.B("preparingApp") && ra.I("retryLimit")==limit);
            return;
        }
        int expected=legacy ? 0 : scenario switch {
            "second"=>Math.Min(misses,limit), "restricted"=>limit, _=>0
        };
        Check(ra.B("retry") == (expected>0) && ra.I("retryIndex")==expected, "Unexpected retry decision");
        if(app && scenario!="fixed" && !legacy)
        {
            Check(ra.B("preparingApp") && ra.I("retryLimit")==limit);
            Check(ra.S("path")== (path=="relay"?"relay":"quic"));
        }
        if(app && scenario=="second" && misses>limit)
        {
            Check(path=="relay");
            return;
        }
        if(expectV1)
        {
            Check(path=="relay" && rounds.Length==3 && rounds.Skip(1).All(x=>
                x.I("received")==0 && x.I("pairSent")>0 && (x["crossSent"]?.GetValue<int>()??0)==0));
            return;
        }
        if(scenario=="ordinary")Check(path=="direct" && rounds.Length==1);
        else if(scenario=="fixed"||legacy)
            Check(path=="relay" && rounds.Length==1 && !ra.B("preparingApp") && ra.I("retryLimit")==0);
        else if(scenario is "primary" or "paired" or "cross" or "cooldown" or "second")
        {
            Check(path=="direct" && rounds.Length>1 && rounds[1].I("sockets")==8);
            // The winning socket must outlive the check and carry the next
            // stream. The session count alone cannot prove transport reuse.
            if(scenario=="second" && misses==0)
                Check(rounds.Length==3 && rounds[1].I("received")==0 && rounds[2].I("sockets")==24
                    && rounds[2].I("paired")>0 && ra.S("hit")=="round2");
            if(scenario=="paired")
                Check(rounds.Skip(1).Any(x=>x.I("paired")>0));
            if(scenario=="cross")
                Check(rounds.Length==2 && ra.S("hit")=="round1" && rounds[1].I("crossSent") is >0 and <=14 &&
                    rounds[1].I("crossReceived")>0 && rb!.A("rounds")[1].I("crossReceived")>0);
            if(partial)
                Check(rounds[1].I("candidates")==6 && rb!.A("rounds")[1].I("candidates")==7);
            if(scenario=="cooldown")
                Check(rounds.Length==2 && ra.I("cooldownMs") is >0 and <=4000 &&
                    ra.I("cooldownMs")==rb!.I("cooldownMs") && ra.S("hit")=="round1" &&
                    time.ElapsedMilliseconds>=ra.I("cooldownMs"));
            int before=rounds[1].I("sent");
            a.Discover(b);
            var after=a.Status();
            Check(after.A("devices").Single().At("contact").S("path")=="direct" &&
                after.At("nat").At("traversal").A("rounds")[1].I("sent")==before);

            // Only A initiated discovery. B must also use the nominated
            // connection for authorized traffic in the opposite direction.
            if(hold)
            {
                Until(()=>Applications(a).Length==0 && Applications(b).Length==0);
                Pause(55);
                Check(new[]{a,b}.All(agent=>agent.Status().A("devices").Single().At("contact").B("quicOpen")),
                    "The coordinated path closed during the 55-second idle interval.");
            }
            Echo tcp, udp;
            using(Inside(mobile))
            {
                tcp=scope.Own(new Echo());
                udp=scope.Own(new Echo("udp"));
            }
            string stream=tcp.Link(b,a,"direct").Dest;
            string packets=udp.Link(b,a,"direct").Dest;
            using(Inside(desk))
            {
                using var t=Tcp(stream, "return stream");
                using var u=Udp(packets, 5);
                u.RoundTrip(RandomBytes(992));
                t.RoundTrip(RandomBytes(2048));
                var returning=Applications(b).Where(s=>s.B("outgoing")).ToArray();
                Check(returning.Length==2 && returning.All(s=>
                    s.S("path")=="direct" && s.S("carrier")=="quic" && s.S("family")=="ipv4"));
            }
            Check(b.Status().At("nat").At("traversal").B("outgoing")==false);
            Console.Error.WriteLine("Reused authenticated QUIC in reverse for both TCP and UDP.");
        }
        else if (rounds.Skip(1).Any(r => r.Opt("strategy") is "rotation" or "expanded-rotation" or "paced-anchors" or "paced-fanout"))
        {
            // Both synthetic carrier NATs separate observations from the
            // actual route. No direct path should be possible. Check the
            // per-grant bounds and ensure idle bindings do not send again.
            Check(scenario == "restricted" && path == "relay" && rounds.Length == 3);
            foreach (var report in new[] {ra, rb!})
            {
                var grants = report.A("rounds").Skip(1).ToArray();
                Check(grants.Length == 2);
                foreach (var r in grants)
                {
                    bool expanded = r.Opt("strategy") == "expanded-rotation";
                    Check(expanded || r.Opt("strategy") is "rotation" or "paced-anchors" or "paced-fanout");
                    int width = expanded ? 40 : 23;
                    CheckLocalSenders(r);
                    Check(r.I("sockets") == width + 1 && r.I("candidates") == width + 1 &&
                        r.I("listening") >= 0 && r.I("listening") <= (expanded ? 80 : 48) &&
                        r.I("received") == 0 && r.I("pairSent") > 0 && r.I("pairSent") <= width * width &&
                        r.I("sent") <= width * (width + 2) + (r["localSent"]?.GetValue<int>() ?? 0) && r.I("peersMs") >= 0);
                }
            }
        }
        else Check(path=="relay" && rounds.Length==3 && rounds[1].I("sockets")==8 &&
            rounds[1].I("sent")<=84 && rounds[1].I("pairSent")>0 && rounds[1].I("peersMs")>=0 &&
            rounds[2].I("sockets")==24 && rounds[2].I("sent")<=138 && rounds.Skip(1).All(r=>
                r.I("candidates")==r.I("sockets") && r.I("received")==0));
    }

    // Drop only the synthetic peers' 20-byte connectivity indications.
    // Never mix loss of the application echo into the connection metric.
    private static void ImpairChecks(int pid,int side,int percent)
    {
        Check(privateNetwork && pid>0 && side is 1 or 2 && percent is >0 and <=100);
        string peer=side==1?"198.51.100.2":"192.0.2.2";
        Nft(pid,$$"""
            table ip impaired_checks {
                chain outbound {
                    type filter hook forward priority -10; policy accept;
                    iifname "inner" oifname "outer" ip daddr {{peer}} udp length 28 numgen random mod 100 < {{percent}} drop
                }
            }
            """);
    }

    private static void CheckLocalSenders(JsonNode check)
    {
        int active = check["localSockets"]?.GetValue<int>() ?? 0;
        int sent = check["localSent"]?.GetValue<int>() ?? 0;
        int kept = check["localListening"]?.GetValue<int>() ?? 0;
        Check(active is >= 0 and <= 120 && sent >= 0 && sent <= active * 40);
        Check(kept >= 0 && kept + active <= 400);
        if (active > 0) Check(check.I("candidates") == 41 && check.I("sockets") == 41);
    }

    // Only increases the readout capacity of the isolated observation
    // set. A full run with local-only senders can exceed 16,384 tuples.
    internal const int ObservationLimit = 32_768;

    private static void MeasureChecks(int pid, int side, bool recordShape = false)
    {
        // After translation, record only the synthetic peers' 20-byte
        // indications. The set is local to a disposable lab gateway.
        Check(privateNetwork && pid>0 && side is 1 or 2);
        string peer=side==1?"198.51.100.2":"192.0.2.2";
        if (recordShape)
        {
            // Observe a complete run, including checks normally cancelled on
            // early success. Only suppress delivery from the other lab peer.
            Nft(pid,$$"""
                table ip no_check_feedback {
                    chain incoming {
                        type filter hook prerouting priority -310; policy accept;
                        iifname "outer" ip saddr {{peer}} ip protocol udp drop
                    }
                }
                """);
        }
        Nft(pid,$$"""
            table ip observations {
                set flows { type inet_service . inet_service; flags dynamic; size {{ObservationLimit}}; }
                chain translated {
                    type filter hook postrouting priority 110; policy accept;
                    iifname "inner" oifname "outer" ip daddr {{peer}} udp length 28 counter add @flows { udp sport . udp dport }
                }
            }
            """);
    }

    private static JsonNode CompareMappings(int variable, int fixedSide, bool recordShape = false)
    {
        // Read only after both clients have selected their path. An ideal
        // one-sided wildcard on the fixed side removes one equality from
        // the tuple test. It cannot predict real timing or a new mapping.
        static HashSet<(int Source,int Destination)> Sample(int pid, out long sent)
        {
            Check(privateNetwork && pid>0);
            var json=InNet(pid,["nft","-jn","list","table","ip","observations"]).Json;
            sent=json.A("nftables").Where(e=>e.Has("rule")).SelectMany(e=>e["rule"].A("expr"))
                .Single(e=>e.Has("counter"))["counter"].L("packets");
            var set=json.A("nftables").Single(n=>n["set"]!=null).At("set");
            HashSet<(int,int)> result=[];
            if(set["elem"] is JsonArray items)
                foreach(var item in items)
                {
                    var values=(item!["elem"]?["val"]??item!).A("concat");
                    result.Add((values[0].GetValue<int>(),values[1].GetValue<int>()));
                }
            Check(result.Count < ObservationLimit && sent >= result.Count, "Invalid or clipped observation");
            return result;
        }
        var a=Sample(variable,out long aSent);
        var b=Sample(fixedSide,out long bSent);
        var observed=b.Select(x=>x.Source).ToHashSet();
        var result = Fields(new{aEdges=a.Count,bEdges=b.Count,aSent,bSent,
            aTargets=a.Select(p=>p.Destination).Distinct().Count(),
            bTargets=b.Select(p=>p.Destination).Distinct().Count(),
            reciprocal=a.Count(x=>b.Contains((x.Destination,x.Source))),
            oneSidedUpperBound=a.Any(x=>observed.Contains(x.Destination))});
        if (recordShape)
        {
            // Only counts leave this method. The replay never receives a
            // network address, an identifier or a list of contacted ports.
            static int[][] Counts(IEnumerable<int> first, IEnumerable<int> second)
            {
                var other = second.CountBy(x => x).ToDictionary();
                return first.CountBy(x => x)
                    .Select(kv => (left: kv.Value, right: other.GetValueOrDefault(kv.Key)))
                    .CountBy(x => x).OrderBy(p => p.Key)
                    .Select(p => new[] { p.Key.left, p.Key.right, p.Value }).ToArray();
            }
            result["shape"] = Fields(new
            {
                fixedPeer = Counts(a.Select(p => p.Destination), b.Select(p => p.Source)),
                variablePeer = Counts(a.Select(p => p.Source), b.Select(p => p.Destination)),
                rightClasses = b.CountBy(p => p.Destination).CountBy(c => c.Value)
                    .OrderBy(p => p.Key).Select(p => new[] { p.Key, p.Value })
            });
        }
        return result;
    }
}
