using AwAUI.Svg;
using AwAUI.UI;
using static AwA.Arc.ArcIcons;
using Arc = AwA.Arc;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private Node Overview()
    {
        if (DesktopStartup) return StartupPage();
        var top = Hero();
        if (state.Phase == "foreground_denied")
            return Box("page", top, Box("panel padded",
                Section("恢复设备服务"),
                T("请保持应用在前台，然后点右上角重试。若系统仍然阻止启动，请检查应用的后台运行限制。", "paragraph"),
                Box("row end", Button("打开应用设置", client.ManageLocalPermission, Settings))));
        if (state.Phase=="keystore_unavailable")
            return Box("page",top,Box("panel padded",
                Section("恢复设备身份"),
                T("解锁手机后，点右上角重试。如果刚刚更新过应用，请保留应用数据，先别卸载。","paragraph"),
                Warning("原密钥无法使用时，本机不会自动替换身份或恢复连接。"),
                T("如果确认密钥已丢失，先在控制中心吊销原设备。清除应用数据会删除本机配置，之后需要用新邀请重新登记并核对指纹。","paragraph")));
        if (state.Phase=="revoked")
            return Box("page",top,Box("panel padded",Section("恢复设备访问"),
                Warning("当前身份已无法建立新连接。请先在中心核对设备状态与证书有效期。"),
                T(OperatingSystem.IsAndroid()
                    ? "如需重新登记，先确认中心已吊销原设备并记下映射。清除应用数据后，使用新邀请登记，重新核对指纹与共享权限。"
                    : "如需重新登记，请保留现有目录，在新的数据目录生成设备身份，重新核对指纹与共享权限。","paragraph"),
                Box("row",Button("查看本机指纹",()=>Open(Sheet.Identity),Fingerprint),
                    Button("诊断日志",()=>Navigate(View.Diagnostics),Activity))));
        if (state.Online && state.Center is { } center && center.Expires-state.Now <= 7*86400)
            return Box("page",top,Box("row",Warning("设备证书即将到期，请检查续期状态。"),
                LinkButton("check-renewal","偏好设置",()=>Navigate(View.Settings))),Box("split",Traffic(),DeviceSummary()),Routes(true));
        if (state.Center == null || state.Phase == "pending")
            return Box("page",top,Onboarding());
        return Box("page",top,Box("split",Traffic(),DeviceSummary()),Routes(true));
    }

    private Node StartupPage()
    {
        bool starting = state.Phase == "starting";
        bool registered = !starting && StartRegistered;
        string phase = registered ? "service_stopped" : state.Phase;
        var (title, detail) = phase switch
        {
            "starting" => ("正在连接本机服务", "首次打开会自动启动后台并创建本机身份。"),
            "agent_missing" => ("找不到本机服务程序", "请完整解压到同一个文件夹，保留 agent 目录，再打开根目录的 AwaConnect。"),
            "agent_blocked" => ("系统阻止了后台启动", OperatingSystem.IsWindows()
                ? "请检查安全软件或公司策略是否允许运行 agent\\awaconnect.exe。"
                : "请确认 agent/awaconnect 有执行权限，并且所在目录允许运行程序。"),
            "agent_start_timeout" => ("本机服务启动较慢", "正在等后台响应。如果一直没有就绪，可以重新尝试启动。"),
            "agent_start_failed" => ("本机服务未能启动", "请检查解压是否完整、当前用户能否写入数据目录，以及系统是否允许运行后台程序。"),
            "service_stopped" => ("系统服务已停止", "这台电脑已安装系统服务。启动后即可恢复本机连接。"),
            "agent_unavailable" => ("本机服务未运行", "点击下方按钮启动后台，已有配对和共享设置会保留。"),
            _ => ("暂时无法连接本机服务", Labels.Event(phase))
        };
        var intro = Box("stack hero-intro",
            Box("row hero-eyebrow", Box("live-pill row waiting", Dot("amber"), T(Labels.Phase(phase), "small strong")),
                Box("separator"), T("AWACONNECT", "hero-tag")),
            T(title, "hero-title ellipsis"), T(detail, "hero-desc"));
        var hero = Box("panel hero", Box("hero-scene", Artwork(), intro));
        if (starting) return Box("page", hero);
        string action = registered ? "启动系统服务" : phase == "agent_unavailable" ? "启动本机服务"
            : phase == "agent_missing" ? "重新检测" : "重试";
        return Box("page", hero, Box("panel padded",
            Section("本机服务"),
            T("后台负责保持设备连接。关闭控制窗口后，连接仍会继续。", "paragraph"),
            Box("row end", Button(action, Refresh, registered ? Server : RefreshCw, true, disabled: hostWriting))));
    }

    private Div Artwork()
    {
        var layer = new DrawingSurface(art.Backdrop){Class="backdrop",Ref=backdrop,
            OnContentBoxChanged=(_,_)=>SettleArtwork()};
        var trace = new DrawingSurface(art.Pulse){Class="backdrop",Ref=pulse};
        var graphics=Box("artwork",layer,trace);
        graphics.OnPointerEnter=_=>Animate(2.6);
        return graphics;
    }

    private void SettleArtwork()
    {
        settleTimer?.Dispose();
        if(!art.Resizing)return;
        settleTimer=Root?.Clock?.Schedule(TimeSpan.FromMilliseconds(95),()=>
        {
            if(!IsMounted || !art.Resizing)return;
            art.Settle();
            (backdrop.Current as DrawingSurfaceElement)?.InvalidatePaint();
            (pulse.Current as DrawingSurfaceElement)?.InvalidatePaint();
        });
    }

    private Node Hero()
    {
        bool online=state.Online;
        string title=state.Phase switch{
            "online"=>state.Name, "unpaired"=>"连接你的第一台设备", "pending"=>"等待中心批准",
            "starting"=>"正在连接本机服务", "agent_unavailable"=>"本机服务未连接",
            "foreground_denied"=>"设备服务已暂停",
            "keystore_unavailable"=>"设备密钥不可用",
            "revoked"=>"设备登记已失效", _=>state.Name.Length>0?state.Name:"暂时无法连接"
        };
        string detail = state.Phase switch {
            "online"=>state.Center?.Endpoint??"",
            "unpaired"=>mobile?"用一次性邀请加入自建网络。":"导入一次性邀请，加入自己的 AwaConnect 网络。",
            "pending"=>"在控制中心核对下方指纹后批准这台设备。",
            "starting"=>"正在读取本机状态…",
            "foreground_denied"=>"Android 阻止了服务启动，配置已保留。",
            "keystore_unavailable"=>"连接已暂停，原配置已保留。",
            "agent_unavailable"=>client.CanStart?"启动独立服务后即可管理连接。":"请先启动此设备上的 awaconnect 服务。",
            _=>Labels.Event(state.Phase)
        };
        string status=state.Phase switch{
            "online"=>"在线", "unpaired"=>"设备已就绪", "pending"=>"待批准", "agent_unavailable"=>"离线",
            _=>Labels.Phase(state.Phase)
        };
        var intro=Box("stack hero-intro",
            Box("row hero-eyebrow",Box("live-pill row"+(online||state.Phase=="unpaired"?"":" waiting"),
                Dot(online||state.Phase=="unpaired"?"mint":"amber"),T(status,"small strong")),
                Box("separator"),T(state.Center!=null?"本机节点":"AWACONNECT","hero-tag")),
            T(title,"hero-title ellipsis"),Box("row detail",online?Glyph(Server,15,"muted"):null,T(detail,online?"hero-desc ellipsis":"hero-desc")));
        if(online)
            intro.Children.Add(Box("row hero-meta",Glyph(ShieldCheck,16,"fg-mint"),T("TLS 1.3","small"),Box("separator"),
                T(Labels.Mode(state.Mode),"small"),Box("separator"),
                mobile&&CanManageProfiles?null:T($"运行 {Labels.Elapsed(state.Uptime)}","small"),
                CanManageProfiles?LinkButton("home-network","切换网络",SwitchNetwork):null));
        else if(state.Id.Length>0)
            intro.Children.Add(Click("copy-my-key","复制设备指纹","click row key-line",()=>_ = CopyAsync(state.Id),Glyph(Fingerprint,17,"fg-mint"),
                T(Labels.Short(state.Id),"mono light"),Glyph(Copy,14,"muted")));
        var scene=Box("hero-scene",Artwork(),intro);
        var card=Box("panel hero",scene);
        if (state.Center!=null && state.Phase is not ("pending" or "revoked"))
        {
            var metrics=Box("metrics row",
                Metric("peer-count",state.Independent?"已连接设备":"在线设备",Laptop,state.Devices.Count(d=>state.LinkTo(d).Connected||d.Online).ToString(),$"/ {state.Devices.Length}",View.Devices),
                Metric("service-count","已启用映射",Layers,state.Running.ToString(),$"/ {state.MappingCount}",View.Mappings),
                Metric("session-count","当前连接",Link2,state.ActiveSessions.ToString(),"",View.Connections),
                Metric("center-rtt","中心延迟",Activity,Labels.Latency(state.PingUs),"ms",View.Diagnostics));
            card.Children.Add(metrics);
        }
        return card;
    }

    private Node Metric(string id,string label,SvgDocument icon,string value,string unit,View page)=>
        Click(id,label,"click metric",()=>Navigate(page),Box("row metric-label",mobile?null:Glyph(icon,15),T(label)),
            Box("row metric-value",T(value,"number"),T(unit,"unit")));

    private Node Onboarding()
    {
        var pending=state.Phase=="pending";
        bool installed=state.Id.Length>0;
        var steps=Box("panel padded grow",
            Section("入网步骤"),
            Step(1,installed?"本机密钥已生成":"启动设备服务",installed?"私钥仅保存在本机。":"在后台运行，关闭界面也能保持连接。",
                installed?"完成":"重试",installed,()=>Refresh()),
            Step(2,"导入中心邀请","用邀请文件核对实例指纹并提交登记。",
                pending?"已提交":"导入邀请",pending,()=>Open(Sheet.Join),!installed),
            Step(3,"核验设备身份","在控制中心批准本机，再与其他设备互认。",
                pending?"查看指纹":"等待登记",false,()=>Open(Sheet.Identity),!pending));
        var privacy=Box("panel padded info-panel",
            Box("security-icon",Glyph(ShieldCheck,24,"fg-mint")),T("由你掌控连接","section-title"),
            T("控制中心负责登记和授权，设备之间的业务数据全程加密。只有你明确允许的设备才能访问指定服务。","paragraph"),
            Space(),LinkButton("security-settings","查看安全设置",()=>Navigate(View.Settings)));
        return Box("split",steps,privacy);
    }

    private static Node Step(int number,bool finished,string label)=>finished?Box("step-index done",Glyph(Check,16)):Box("step-index",T(number.ToString()));
    private static Node Step(int number,string title,string caption,string action,bool finished,Action next,bool disabled=false)
    {
        var mark=Step(number,finished,title);
        var description=Box("stack grow tight",T(title,"strong"),T(caption,"small muted"));
        var end=finished||disabled?T(action,finished?"small fg-mint":"small dim"):LinkButton("step-"+number,action,next);
        return Box("row step",mark,description,end);
    }
    private static Node Section(string title,Node? aside=null)=>Box("row section",T(title,"section-title"),Space(),aside);

    private Node Traffic(NetworkArt.History? peer=null)
    {
        var graph=peer??art.Total;
        Node Rate(bool download,double bytes)
        {
            var (number,unit)=Labels.Volume(bytes);
            return Box("row rate",Glyph(download?ArrowDown:ArrowUp,16,download?"fg-mint":"fg-blue"),
                T(download?"下载":"上传","small muted"),T(number,"rate-num"),T(unit+"/s","micro muted"));
        }
        return Box(peer==null?"panel traffic grow":"panel traffic peer-history",
            Section(peer==null?"实时流量":"设备流量",peer==null&&videoIssue is { } route?
                LinkButton("stream-stats","串流丢包",()=>Open(Sheet.Connection,route)):
                Box("row realtime",Dot(),T("最近 60 秒","small muted"))),
            Box("row rates",Rate(true,graph.ReceiveRate),Rate(false,graph.SendRate)),
            Box("plot-row",Box("plot-labels",T(Labels.Bytes(graph.Scale),"tiny dim"),Space(),T("0 B","tiny dim")),
                new DrawingSurface(graph.Plot){Class="plot",PaintVersion=graph.Version}),
            Box("row plot-times",T("60 s","tiny dim"),Space(),T("40 s","tiny dim"),Space(),T("20 s","tiny dim"),Space(),T("现在","tiny dim")));
    }

    private Node? PeerRates(Device peer)
    {
        if(art.ForPeer(peer.Id) is not { } chart)return null;
        Node Speed(bool download,double rate) => Box("row peer-speed",
            Glyph(download?ArrowDown:ArrowUp,13,rate<=0?"dim":download?"fg-mint":"fg-blue"),
            T(Labels.Bytes(rate)+"/s",rate<=0?"micro dim":"micro strong"));
        return Box("row peer-rates",Speed(true,chart.ReceiveRate),Speed(false,chart.SendRate));
    }

    private Node DeviceSummary()
    {
        var card=Box("panel device-summary",Section("我的设备",LinkButton("all-devices","全部",()=>Navigate(View.Devices))));
        if(state.Devices.Length==0)
            card.Children.Add(Empty(Arc.ArcIcons.Monitor,"还没有其他设备","在其他设备上加入同一实例"));
        else
            foreach(var d in state.Devices.OrderByDescending(d=>state.LinkTo(d).Connected).ThenByDescending(d=>d.Online).ThenByDescending(d=>d.Trusted).Take(3))
                card.Children.Add(PeerRow(d,true));
        return card;
    }

    private static Div Empty(SvgDocument icon,string title,string hint) =>
        Box("empty stack",Box("empty-icon",Glyph(icon,21)),T(title,"strong"),T(hint,"small muted centered"));

    private Node PeerRow(Device peer,bool simple=false)
    {
        var link=state.LinkTo(peer);
        bool online=link.Connected||peer.Online&&!link.Interrupted&&!link.Connecting;
        return Click("peer-"+peer.Id,peer.Name,"click peer row"+(simple?" simple":""),()=>Open(Sheet.Device,peer.Id),
            Box("device-avatar"+(online?" online":""),Glyph(peer.Trusted?Laptop:Arc.ArcIcons.Monitor,18)),
            Box("stack tight grow",Box("row inline-title",T(peer.Name,"strong ellipsis"),peer.Trusted?Glyph(ShieldCheck,14,"fg-mint"):null),
                T(Labels.Short(peer.Id),"mono micro dim"),!simple?PeerRates(peer):null),
            Box("row online-text",Dot(online?"mint":link.Connecting||link.Interrupted?"amber":"grey"),T(link.Text,online?"small fg-mint":"small muted")),
            !simple&&!compact?T(peer.Trusted?"已核验":"未核验","small muted trust-col"):null,
            simple?null:Glyph(ChevronRight,16,"dim"));
    }
}
