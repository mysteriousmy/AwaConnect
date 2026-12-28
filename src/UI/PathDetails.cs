using AwAUI.UI;
using static AwA.Arc.ArcIcons;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private string? videoIssue;
    private long videoIssueUntil;

    private void ObserveVideo(Snapshot previous)
    {
        // Counters are scoped to one video route. Never sum the same shared
        // physical QUIC counter once per audio, video and control association.
        foreach(var current in state.Sessions)
        {
            if(!current.Video || current.VideoDrops is not long total || total<12) continue;
            foreach(var before in previous.Sessions)
            {
                if(before.Id!=current.Id || before.VideoDrops is not long prior || total-prior<12) continue;
                videoIssue=current.Id;
                videoIssueUntil=clock.ElapsedMilliseconds+4500;
                return;
            }
        }
        if(videoIssue!=null && (clock.ElapsedMilliseconds>=videoIssueUntil || !state.Sessions.Any(x=>x.Id==videoIssue)))
            videoIssue=null;
    }

    private static string NatBehavior(string type)=>type switch
    {
        "independent"=>"与目标无关",
        "address"=>"按 IP 区分",
        "addressPort"=>"按 IP 和端口区分",
        "untranslated"=>"未观察到地址转换",
        _=>"未确定"
    };

    private static Node NatResult(string title,NatSample sample)=>Box("stack tight",
        T(title,"strong"),Info("地址映射",NatBehavior(sample.Mapping)),
        Info("入站过滤", NatBehavior(sample.Filtering)+(sample.Reason=="inferred"?"（推测）":"")),
        T($"约 {Labels.Elapsed(Math.Max(0,sample.Age))} 前采样","small muted"));

    private static string MappingSummary(Observation sample) => sample.Mapping switch {
        "addressPort"=>"同一目标换端口后，公网端口也变化",
        "sameHost"=>"同一中心的两个端口看到相同映射",
        "address"=>"更换目标 IP 后，公网端口变化",
        "same"=>"两个观察点看到相同的公网地址和端口",
        "changed"=>"公网 IP 相同，端口随目标变化",
        "independent"=>"本次观测的映射与目标无关",
        "exitChanged"=>"观察点看到不同的出口 IP",
        _=>"目前只有一个观察点，无法判定映射类型"
    };

    internal static string RoundTitle(TraversalRound round) => round.Strategy switch {
        "file"=>$"独立配对 · 累计 {round.Sockets} 个端口",
        "rebind"=>"更换本机端口",
        _ when round.Round==0=>"主端口",
        _=>$"第 {round.Round} 轮 · {round.Sockets + round.LocalSockets} 个端口"
    };

    private static Node TraversalResult(TraversalSummary trace)
    {
        int received=trace.Rounds.Sum(r=>r.Received);
        string path=trace.Path switch {
            "quic" when trace.Hit=="file"=>"独立配对 · QUIC 直连",
            "quic" when trace.Hit=="rebind"=>"更换本机端口后直连",
            "quic" when trace.Hit is "round1" or "round2"=>"多端口 QUIC 直连",
            "quic"=>"QUIC 直连",
            "tcp"=>"TCP 直连",
            "relay"=>"已使用中继",
            _ when trace.DurationMs==null=>"正在打洞…",
            _=>"尚未确认直连"
        };
        string label=trace.PreparingApp?"应用打洞":"最近一次打洞";
        if(trace.Retry)label+=trace.RetryLimit>0?$" · 重试 {trace.RetryIndex}/{trace.RetryLimit}":" · 自动重试";
        var panel=Box("stack tight",Info(label,path));
        if(trace.CooldownMs is >0)
            panel.Children.Add(T($"中心要求间隔 {trace.CooldownMs} ms，本次等待不计入重试。","small muted"));
        foreach(var round in trace.Rounds)
        {
            panel.Children.Add(Info(RoundTitle(round),$"发 {round.Sent} · 收 {round.Received}"));
            string? strategy=round.Strategy switch {
                "anchors"=>"优先用本端已登记的地址接收对端连接。",
                "fanout"=>"优先尝试对端已登记的接收地址。",
                "matrix" or "reciprocal"=>"按两端实际测得的地址配对。",
                "mutual"=>"双方同时尝试，收到回包后验证对端身份。",
                "rotation"=>"两端分批轮换本机端口，只尝试本轮已登记的地址。",
                "expanded-rotation"=>"两端换目标端口时公网端口都发生了变化，本轮分批验证了更多已登记的地址组合。",
                "helper-rotation"=>"双方上一轮未收到回包，辅助节点已确认新一轮可尝试的地址。",
                "paced-anchors"=>"本机分批准备接收，等待对方确认连接。",
                "paced-fanout"=>"本机分批尝试对方已登记的地址。",
                "rank"=>"按候选顺序尝试。",
                _=>null
            };
            if(strategy!=null)panel.Children.Add(T(strategy,"small muted"));
            if(round.LocalSockets>0)
                panel.Children.Add(T($"本轮额外使用 {round.LocalSockets} 个本机端口，对端候选仍为 {round.Candidates} 个。","small muted"));
            if(round.Listening+round.LocalListening>0)
                panel.Children.Add(T($"另有 {round.Listening+round.LocalListening} 个早先使用的端口等待回包。","small muted"));
            if(round is {Round:>0,PeersMs:{ } ms})
                panel.Children.Add(T($"候选到达 {ms} ms · 配对探测发 {round.PairSent+round.LocalSent}，收 {round.Paired}","small muted"));
            if(round.CrossSent>0 || round.CrossReceived>0)
                panel.Children.Add(T($"其中交叉配对发 {round.CrossSent}，收 {round.CrossReceived}","small muted"));
        }
        if(trace.DurationMs is { } elapsed)
        {
            string note=trace.Path is "quic" or "tcp"?"已验证对端身份。":
                received==0?"未收到匹配的探测包。":"收到了探测包，未建立 QUIC 直连。";
            panel.Children.Add(T($"{Labels.Elapsed(trace.Age)} 前 · 探测 {elapsed} ms。{note}","small muted"));
        }
        return panel;
    }

    private Node CompareNetwork(NatComparison sample)
    {
        string result=sample.State switch {
            "same"=>"两个观察点看到相同的公网地址和端口",
            "portChanged"=>"公网 IP 相同，端口随目标变化",
            "ipChanged"=>"两个观察点看到不同的公网 IP",
            "dns"=>"无法解析 STUN 地址",
            "unreachable"=>"未收到第二个观察点的响应",
            "checking"=>"正在对照两个观察点…",
            _=>state.Nat?.Profile is {Points:>1} profile?MappingSummary(profile):"查看公网 IP 和端口是否随目标变化"
        };
        return Box("stack tight",T("IPv4 直连诊断","strong"),T(result,"small muted"),
            T("本次检测使用 Cloudflare STUN，会向它提供公网 IP 和端口。候选地址 55 秒后失效。","small muted"),
            Button("单次对照检测",()=>_=Execute(new("nat"){Compare=true},_=>{}),RefreshCw,
                disabled:busy || sample.State!="idle" && sample.Age<6));
    }

    private Node PathDetails()
    {
        if(Peer is not { } p || !p.Trusted)return Note("该设备已解除授权。");
        var panel=Box("stack form",Info("设备",p.Name));
        var live=state.Sessions.Where(s=>s.Peer==p.Id && s.Protocol!="catalog" && !s.Interrupted && s.Path is "direct" or "relay").ToArray();
        if(live.Length>0)
        {
            foreach(var path in live.DistinctBy(x=>(x.Path,x.Carrier,x.Family)))
                panel.Children.Add(Info("当前路径",Labels.Path(path)+(path.Family==null?"":" · "+Labels.Family(path.Family))));
            var session=live.FirstOrDefault(x=>x.Video)??live[0];
            if(session.RttUs is long delay)panel.Children.Add(Info("当前往返",Labels.Latency(delay)+" ms"));
            if(session.Video && session.VideoDrops is long drops)
            {
                panel.Children.Add(Info(session.Outgoing?"对端视频队列丢弃":"本机视频队列丢弃",$"{drops:N0} 个"));
                if(videoIssue==session.Id)panel.Children.Add(Warning("串流发送队列正在丢包。可暂时降低 Moonlight 码率或帧率，再观察是否恢复。"));
            }
            panel.Children.Add(LinkButton("path-stats",session.Video?"查看视频通道":"查看连接统计",()=>Open(Sheet.Connection,session.Id)));
        }
        else if(state.LinkTo(p).Verified)
            panel.Children.Add(Note(state.LinkTo(p).Text+"。共享列表已核对，应用启动后可查看实际传输路径。"));
        else panel.Children.Add(Note(state.LinkTo(p).Connected?"QUIC 通道已就绪。应用开始传输后可查看实际使用的地址族。":"当前没有活动路径。开始连接后，这里会显示实际传输方式。"));
        if(state.Nat is { } nat)
        {
            if(state.Devices.Length==1 && nat.Traversal is { } trace)
                panel.Children.Add(TraversalResult(trace));
            if(nat.Profile is {Points:>1} observed)panel.Children.Add(T(MappingSummary(observed),"small muted"));
            if(state.Personal.Mapping.Any(m=>m.FirstHop))panel.Children.Add(T("首层 UDP 映射已生效，还需穿透上游 NAT。","small muted"));
            if(ShowDiscovery(p.Id))panel.Children.Add(DiscoveryDetails(p.Id,false));
            else if(nat.Mapped)panel.Children.Add(Info("路由器 UDP 映射","已生效"));
            if(nat.Sample is { } sample && (sample.Mapping!="unknown" || sample.Filtering!="unknown"))
                panel.Children.Add(NatResult("本机 IPv4 NAT",sample));
            if(nat.Peers.TryGetValue(p.Id,out var other))panel.Children.Add(NatResult("对端 IPv4 NAT",other));
            string? status=nat.State switch {
                "checking" or "pending"=>"正在检测本机 IPv4 NAT…",
                "disabled" or "unset" when nat.Ipv4==null=>"未开启 NAT 检测。使用自建 STUN 时可在独立寻址中开启。",
                "transport"=>"当前策略不使用 QUIC 直连，已暂停检测。",
                "ipv6"=>"NAT 检测需要 IPv4 探测地址。",
                "unreachable"=>"探测服务未响应，暂时无法判断 NAT 类型。",
                "single" or "unsupported"=>"探测服务未提供兼容的双地址检测。单个公网地址无法判断 NAT 类型。",
                "alternate" or "partial"=>"备用地址没有提供完整结果，部分类型未确定。",
                _=>null
            };
            if(status!=null)panel.Children.Add(T(status,"small muted"));
            if(nat.Enabled || other!=null)panel.Children.Add(T("仅反映探测时的 IPv4 网络行为，不能预测每次打洞结果。IPv6 直连不依赖这项检测。","small muted"));
            if(nat.Enabled && nat.State is not ("transport" or "ipv6") || nat.Ipv4 is {Provider:not "off", State:not ("transport" or "unpaired" or "unavailable")})
                panel.Children.Add(Button("重新检测",()=>_=Execute(new("nat"){Refresh=true},_=>{}),RefreshCw,
                    disabled:busy || nat.State is "checking" or "pending" || nat.Ipv4?.State is "checking" or "pending" || nat.Sample?.Age<10));
            panel.Children.Add(LinkButton("path-options","独立寻址设置",()=>Open(Sheet.Assistant)));
        }
        panel.Children.Add(Button("返回设备详情",()=>Open(Sheet.Device,p.Id)));
        return panel;
    }
}
