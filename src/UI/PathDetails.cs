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

    private Node PathDetails()
    {
        if(Peer is not { } p || !p.Trusted)return Note("该设备已解除授权。");
        var panel=Box("stack form",Info("设备",p.Name));
        var live=state.Sessions.Where(s=>s.Peer==p.Id && !s.Interrupted && s.Path is "direct" or "relay").ToArray();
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
        else panel.Children.Add(Note(p.Contact?.QuicOpen==true?"QUIC 通道已就绪。应用开始传输后可查看实际使用的地址族。":"当前没有活动路径。开始连接后，这里会显示实际传输方式。"));
        if(state.Nat is { } nat)
        {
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
