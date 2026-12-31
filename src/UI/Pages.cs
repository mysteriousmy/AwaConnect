using AwAUI.Svg;
using AwAUI.UI;
using static AwA.Arc.ArcIcons;
using Arc = AwA.Arc;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private int filter;
    private int shownSessions=20;
    private string pathFilter="";

    private Node DevicesPage()
    {
        var me=Box("panel padded",
            Section("此设备",LinkButton("device-identity","查看身份",()=>Open(Sheet.Identity))),
            Box("row local-peer",Box("device-avatar online",Glyph(Laptop,20)),
                Box("stack tight grow",T(state.Name.Length==0?"本机服务未连接":state.Name,"strong ellipsis"),
                    T(Labels.Short(state.Id),"mono small muted")),T(StatusLabel,state.Online?"fg-mint":"muted")));
        var roster=Box("panel padded",Section("同一实例的设备",T($"{state.Devices.Count(x=>x.Trusted)} 台已核验","small muted")),
            T("首次连接前，请通过其他可信渠道核对两端的完整设备指纹。","small muted"));
        if(state.Devices.Length==0)roster.Children.Add(Empty(Arc.ArcIcons.Monitor,"没有可配对的设备","将另一台设备登记到同一个中心并批准"));
        foreach(var device in state.Devices.OrderByDescending(d=>state.LinkTo(d).Connected).ThenByDescending(d=>d.Online).ThenBy(d=>d.Name,StringComparer.Ordinal))
            roster.Children.Add(PeerRow(device));
        return Box("page",me,roster);
    }

    private Node MappingsPage()=>Box("page",Box("row route-actions",
        Box("segments row",Tab(0,"全部"),Tab(1,"我的访问"),Tab(2,"对外共享")),Space(),
        mobile?null:Button("导入共享码",()=>Open(Sheet.Attach),ArrowDown)),Routes(false));

    private Node Tab(int index,string name)=>Click("filter-"+index,name,"click tab"+(filter==index?" chosen":""),
        ()=>{filter=index;Invalidate();},T(name,"small strong"));

    private Node Routes(bool summary)
    {
        // The overview only needs four rows, even on a full router profile.
        var entries=new List<Node>();
        if(summary||filter!=2)
            entries.AddRange(state.Accesses.Where(a=>a.Share.Bundle is null or {Slot:0}).Take(summary?4:state.Accesses.Length).Select(a=>Route(a,null,summary)));
        if(summary||filter!=1)
            entries.AddRange(state.Services.Where(b=>b.Bundle is null or {Slot:0}).Take(summary?4-entries.Count:state.Services.Length).Select(b=>Route(null,b,summary)));
        var card=Box("panel routes",Section(summary?"服务映射":filter switch{1=>"我的访问",2=>"对外共享",_=>"全部映射"},
            summary?LinkButton("all-routes","查看全部",()=>Navigate(View.Mappings)):T($"{entries.Count} 项","small muted")));
        if(entries.Count==0)
        {
            card.Children.Add(Empty(Layers,"没有映射","发布本机服务，或从已核验的设备导入共享码"));
            card.Children.Add(Box("row center",Button("添加映射",()=>Open(Sheet.Create),Plus)));
            return card;
        }
        if(!compact)card.Children.Add(Box("row table-head",T("服务","grow"),T("协议","proto-col"),T("本机地址","address-col"),
            T("类型","role-col"),T("状态","state-col"),T("","chevron-col")));
        foreach(var row in entries)card.Children.Add(row);
        return card;
    }

    private Node Route(Access? a,Service? b,bool summary)
    {
        string id=a?.Id??b!.Id;
        var name=a?.Share.Name??b!.Name;
        var network=a?.Share.Network??b?.Network;
        var bundle=a?.Share.Bundle??b?.Bundle;
        var addr=network is { SubnetCount:>1 }?$"{network.SubnetCount} 个内网网段":network!=null?a?.Alias??network.Subnet??network.Host:bundle!=null?AppName(bundle.App):a?.Bound??a?.Listen??b!.Target;
        string protocol=a?.Share.Protocol??b!.Protocol;
        if(bundle!=null)protocol="APP";
        if(network!=null)protocol=network.Kind switch{
            "bridge"=>"TAP","exit"=>"出口","dual"=>"双栈","discovery"=>"发现",_=>network.Subnet==null?"TUN":"LAN"};
        bool enabled=a?.Enabled??b!.Enabled;
        string role=a!=null?"本地访问":"对外共享";
        var routes=bundle!=null && state.Sessions.Length>0 ? BundleIds(a,b) : null;
        int active=0;
        foreach(var session in state.Sessions)
            if(!session.Interrupted && (routes?.Contains(session.Route) ?? session.Route==id))active++;
        bool waiting=network!=null&&!state.Adapters.Contains(id);
        bool expired=b!=null&&b.Expires>0&&b.Expires<=state.Now;
        var ready=!waiting&&enabled&&a?.Error==null&&!expired&&(b==null||b.Allow.Length>0);
        var status=!enabled?"已停用":expired?"已过期":a?.Error!=null?"端口异常":
            b?.Allow.Length==0?"未共享":waiting?"待启动":active>0?$"{active} 个连接":network!=null?"等待对端":a!=null?"监听中":"已启用";
        return Click("route-"+id,name,"click row table-row",()=>Open(a!=null?Sheet.Access:Sheet.Service,id),
            Box("row grow route-name",Box("tile "+(a!=null?"blue":"green"),Glyph(a!=null?ArrowDownUp:Share2,17)),
                Box("stack tight grow",T(name,"strong ellipsis"),compact?T($"{protocol.ToUpperInvariant()}  ·  {addr}","micro mono muted ellipsis"):null)),
            compact?null:Box("row proto-col",T(protocol.ToUpperInvariant(),"protocol")),
            compact?null:T(addr,"address-col mono small muted ellipsis"),
            compact?null:T(role,"role-col small muted"),
            summary||!ready?Box("row state-col",Dot(ready?"mint":"grey"),T(status,ready?"small fg-mint":"small dim")):
              Box("row state-col",T(status,"small fg-mint"),Glyph(Check,14,"fg-mint")),
            Glyph(ChevronRight,16,"dim chevron-col"));
    }

    private Node PathSummary()
    {
        int direct=0, relay=0, interrupted=0, setup=0;
        foreach(var session in state.Sessions)
        {
            if(session.Protocol=="catalog")continue;
            if(session.Interrupted)interrupted++;
            else if(session.Path=="direct")direct++;
            else if(session.Path=="relay")relay++;
            else setup++;
        }
        void Select(string path)
        {
            pathFilter=path==pathFilter?"":path;
            shownSessions=20;
            Invalidate();
        }
        var bar=Box("path-bar");
        Node Count(string path,string title,int count,string color)
        {
            if(count>0)bar.Children.Add(new Div{Class="path-color "+color,Style=$"flex-grow:{count};"});
            bool selected=path==pathFilter;
            return Click("path-"+path,"筛选"+title,"click row path-category"+(selected?" chosen":""),
                ()=>Select(path),Dot(color),T(title,"small grow"),T(count.ToString(),"strong"),Glyph(selected?Check:ChevronRight,14,"muted"));
        }
        return Box("panel device-summary path-summary",Section("连接路径",pathFilter.Length==0?
            T($"{direct+relay+interrupted+setup} 条","small muted"):LinkButton("all-paths","清除筛选",()=>Select(""))),
            bar,Count("direct","加密直连",direct,"mint"),Count("relay","加密中继",relay,"periwinkle"),
            Count("setup","协商中",setup,"grey"),interrupted>0?Count("interrupted","网络中断",interrupted,"amber"):null);
    }

    private Node SessionsPage()
    {
        bool Matches(Session s)=>pathFilter switch
        {
            ""=>true, "interrupted"=>s.Interrupted, _ when s.Interrupted=>false,
            "setup"=>s.Path is not ("direct" or "relay"), _=>s.Path==pathFilter
        };
        var filtered=state.Sessions.Where(s=>s.Protocol!="catalog"&&Matches(s));
        int count=filtered.Count();
        var panel=Box("panel padded",Section(pathFilter.Length>0?Labels.Path(pathFilter)+" · 业务连接":"业务连接",
            pathFilter.Length==0?T($"{count} 条","small muted"):LinkButton("reset-paths","显示全部",()=>{pathFilter="";Invalidate();})));
        if (count==0)
            panel.Children.Add(pathFilter.Length==0&&state.Devices.Any(p=>state.LinkTo(p).Verified)
                ?Empty(Link2,"中继已连通，等待应用访问","共享列表已核对。传输数据时，这里会显示业务连接")
                :pathFilter.Length==0&&state.Devices.Any(p=>state.LinkTo(p).Connected)
                ?Empty(Link2,"设备已连接，等待应用访问","使用共享应用后，这里会显示具体的业务连接")
                :Empty(Link2,"暂无活动连接","访问已映射的本地端口后，连接将在这里显示"));
        foreach(var session in filtered.OrderByDescending(s=>s.Started).ThenBy(s=>s.Id,StringComparer.Ordinal).Take(shownSessions))
        {
            var s=session;
            var metric=s.Interrupted?"等待响应":s.RttUs!=null?$"往返 {Labels.Latency(s.RttUs)} ms":s.SetupUs>0?$"建立 {Labels.Latency(s.SetupUs)} ms":"正在协商";
            string path=s.Family==null?Labels.Path(s):$"{Labels.Path(s)} · {Labels.Family(s.Family)}";
            long seconds = Math.Max(0,s.Until-state.Now);
            string expiry=s.Draining?$"{seconds} 秒后关闭":s.Until>0?$"授权剩余 {seconds} 秒":"等待许可";
            var routeName=state.RouteOf(s.Route);
            var line=Box("session stack",
                Box("row", Click("connection-"+s.Id,"查看连接详情 · "+routeName,"click row grow session-open",
                    ()=>Open(Sheet.Connection,s.Id),
                    Box(s.Path=="relay"?"tile blue":"tile green",Glyph(s.Path=="relay"?Server:Link2,18)),Box("grow stack tight",
                    T(routeName,"strong ellipsis"),
                    T($"{state.NameOf(s.Peer)}  ·  {s.Protocol.ToUpperInvariant()}  ·  {(s.Outgoing?"访问":"共享")}","small muted ellipsis")),
                    T(path,(mobile?"micro ":"small ")+(s.Interrupted?"fg-amber":s.Path switch{"relay"=>"fg-blue","direct"=>"fg-mint",_=>"muted"})),
                    Glyph(ChevronRight,15,"dim")),
                    IconButton("stop-"+s.Id,Unlink,"断开此连接",()=>Confirm("断开连接","本次连接会结束，监听配置与授权保留。",new("disconnect"){Id=s.Id},"断开"))),
                Box("row session-data",T(metric,"small"),T(expiry,s.Draining?"small fg-amber":"small muted"),Space(),
                    Glyph(ArrowDown,14,"fg-mint"),T(Labels.Bytes(s.Received),"small"),
                    Glyph(ArrowUp,14,"fg-blue"),T(Labels.Bytes(s.Sent),"small")));
            line.Key=s.Id;
            panel.Children.Add(line);
        }
        if(count>shownSessions)
            panel.Children.Add(Button($"再显示 {Math.Min(20,count-shownSessions)} 条",()=>{shownSessions+=20;Invalidate();}));
        return compact?Box("page",panel,PathSummary(),Traffic()):Box("page",Box("split",Traffic(),PathSummary()),panel);
    }

    private string CongestionName => ControlName(null);
    private string ControlName(string? active) => (active??state.Congestion) switch
    {
        "auto" => "自动 · 按应用调整",
        "stream" => "实时串流",
        "cubic" => "CUBIC",
        "bbr" => "BBR · 实验性",
        _ => "—"
    };

    private Node DiagnosticsPage()
    {
        var all=Box("panel padded",Section("最近事件",Button("预览诊断",()=>_ = Execute(new("diagnose"),r=>
            {Open(Sheet.Report);report=r.Data.GetRawText();}),ShieldCheck)));
        if(state.Events.Length==0)all.Children.Add(Empty(Activity,"还没有记录","本次运行的最近 64 条事件将在这里显示"));
        foreach(var e in state.Events)
        {
            var positive=e.Code is "online" or "direct" or "relay" or "listening" or "enabled" or "trusted";
            all.Children.Add(Box("row event-row",T(Labels.LocalTime(e.At),"mono micro dim"),Dot(positive?"mint":"grey"),
                T(Labels.Event(e.Code),"small grow"),!compact&&e.Route!=null?T(state.RouteOf(e.Route),"micro muted"):null));
        }
        var endpoints = (state.DirectIpv4, state.DirectIpv6) switch
        {
            (true, true) => "IPv4 + IPv6",
            (true, false) => "IPv4",
            (false, true) => "IPv6",
            _ => "未监听"
        };
        var details = state.UdpDrops is null ? null :
            LinkButton("udp-stats", "UDP 详情", () => Open(Sheet.DatagramStats));
        return Box("page",Box("panel padded",Section("运行统计",details),
            Info(state.Independent?"独立配对":"中心连接",state.Online?Labels.Family(state.ControlFamily):StatusLabel),
            Info("直连监听", endpoints + (state.PortableUdp ? " · 兼容模式" : "")),
            state.Direct ? Info("本机 QUIC 拥塞控制",CongestionName) : null,
            state.Independent?null:Info("中心探测到的地址",state.ObservedFamilies.Length==0?"尚无结果":string.Join(" + ",state.ObservedFamilies.Select(Labels.Family))),
            Info("直连 / 中继",$"{state.Totals.Direct} / {state.Totals.Relay}"),
            state.Pressure is { } pressure ? Info("QUIC 传输连接",pressure.QuicConnections.ToString()) : null,
            Info("累计下载 / 上传",$"{Labels.Bytes(state.Totals.Received)} / {Labels.Bytes(state.Totals.Sent)}"),
            Info("失败请求 / 本机丢弃 UDP",$"{state.Totals.Failed} / {state.Totals.Dropped}"),
            state.Pressure is { } load?Info("活动任务 / 待发控制消息",$"{load.LiveTasks} / {load.PendingControl}"):null,
            Info("本机服务已运行",Labels.Elapsed(state.Uptime))),all);
    }

    private static Node Info(string label,string value,Action? copy=null)=>
        Box("row info-line",T(label,"muted small"),Space(),T(value,"small light ellipsis"),
            copy!=null?IconButton("copy-"+label,Copy,"复制"+label,copy,"mini-btn"):null);

    private bool BackgroundAdvice => client.Background is BackgroundAccess.Optimized or BackgroundAccess.Restricted;
    private Node OemBackgroundTip() => Box("stack tight",
        T("切到 Moonlight 就断开时，请在「耗电管理」选择「完全允许后台行为」。系统电池优化和此项设置相互独立。","small muted"),
        LinkButton("moonlight-battery","打开应用详情",client.ManageLocalPermission));

    private Node BackgroundPanel(bool settings=false)
    {
        var policy=client.Background;
        bool prompt=client.CanRequestBackground;
        string status=policy switch
        {
            BackgroundAccess.Allowed=>"已忽略电池优化",
            BackgroundAccess.Restricted=>"后台运行受限",
            BackgroundAccess.Optimized=>"电池优化中",
            _=>"请核对系统设置"
        };
        string detail=policy switch
        {
            BackgroundAccess.Allowed when client.OemBatteryControl=>"系统仍可能冻结后台服务。若切换应用后断开，请在「应用详情 → 耗电管理」选择「完全允许后台行为」。",
            BackgroundAccess.Allowed=>"若切换应用后仍断开，请在「应用详情 → 耗电管理」选择「完全允许后台行为」或「不受限制」。",
            BackgroundAccess.Restricted=>"请在应用详情的耗电管理中选择「完全允许后台行为」或「不受限制」。这可能增加耗电。",
            _=>"切到其他应用后，系统可能暂停连接。允许后台运行可能增加耗电。若未弹出授权框，请到「应用详情」检查耗电管理。"
        };
        return Box("stack "+(settings?"setting-row":"panel padded"),
            Box("row",Glyph(ShieldCheck,16,"fg-mint"),T("后台运行","strong"),Space(),
                T(status,policy==BackgroundAccess.Allowed?"small fg-mint":"small muted")),
            T(detail,"small muted"),
            Box("row end",LinkButton("app-battery-details","应用详情",client.ManageLocalPermission),
                prompt?Button("允许后台运行",client.RequestBackground,primary:true):null));
    }

    private Node SettingsPage()
    {
        var connection=Box("panel padded",Section(state.Independent?"独立配对":"控制中心",LinkButton("my-instance","本机身份",()=>Open(Sheet.Identity))),
            state.Personal.PairUntil is long deadline?Info("配对有效至",Labels.LocalTime(deadline,"yyyy-MM-dd HH:mm")):
                state.Personal.Pair?Info("已配对设备",$"{state.Devices.Length} 台 · 分别到期"):state.Independent?
                Info("配对状态",PairStatus):Info("实例地址",state.Center?.Endpoint??"未加入"),
            state.Center!=null?Info("实例指纹",Labels.Short(state.Center.Fingerprint),()=>_=CopyAsync(state.Center.Fingerprint)):null,
            state.Center!=null?Info("设备证书有效期",Labels.LocalTime(state.Center.Expires,"yyyy-MM-dd")):null,
            Info("连接策略",Labels.Mode(state.Mode)));
        if(state.Center==null&&(!state.NetworkSeparated||state.Independent))
            connection.Children.Add(Button(state.Independent?"添加设备":"独立配对",StartPairing,Plus));
        if (state.Online)
        {
            connection.Children.Add(Box("row setting-row",Box("stack grow tight",T("设备证书续期","strong"),
                T("到期前 30 天内自动续期，保留当前设备指纹。","small muted")),
                Button("立即续期",()=>Apply(new("renew"),"设备证书已更新"),RefreshCw,disabled:busy)));
        }
        if (!client.Browser && state.Center is { } current)
            connection.Children.Add(Box("row setting-row",Box("stack grow tight",T("中心迁移","strong"),
                T("原实例搬到新地址时，保留本机身份、信任和映射。","small muted")),
                Button("更改地址",()=>Open(Sheet.Relocate,current.Fingerprint),Server)));
        var security=Box("panel padded",Section("本机控制",LinkButton("versions","版本信息",()=>Open(Sheet.Versions))),
            CanManageProfiles?ProfileSetting():null,
            client.Background!=BackgroundAccess.Unsupported?BackgroundPanel(true):null,
            Box("row setting-row",Box("stack grow tight",T("个人模式","strong"),T("切换到精简操作，不影响现有连接和授权。","small muted")),
                new Arc.Switch{Id="personal-mode",Rest=new(){{"aria-label","个人模式"}},Checked=Simple,CheckedChanged=SetSimple}),
            Info("服务版本",state.Version.Length>0?state.Version:"—"),
            Info("Web 控制台",state.Web!=null?$"http://{state.Web}":"未启用",
                state.Web!=null?()=>_=CopyAsync($"http://{state.Web}"):null));
        if (client.SoftwareDisplay)
            security.Children.Add(Info("兼容显示","软件渲染"));
        if (client.NeedsLocalPermission)
        {
            security.Children.Add(Note("未允许局域网访问。连接内网设备前，请在系统设置中允许「附近的设备」。"));
            security.Children.Add(Box("row end",Button("管理系统权限",client.ManageLocalPermission,ShieldCheck)));
        }
        if(client.Browser)security.Children.Add(Box("row end",Button("退出登录",Logout,LogOut)));
        else if(state.Web!=null)
        {
            security.Children.Add(Box("row end",Button("锁定 Web",()=>Apply(new("webLock"),"Web 会话已注销"),Arc.ArcIcons.Lock),
                Button("获取登录码",()=>_ = Execute(new("webCode"),r=>{
                    Open(Sheet.WebCode,r.Read("displayId"));
                    report=r.Read("code");
                    loginUntil=r.Data.GetProperty("expires").GetInt64();
                }),Arc.ArcIcons.Key,true)));
            security.Children.Add(Box("row end",LinkButton("web-off","关闭 Web 控制台",()=>
                Apply(new("webDisable"),"控制台已关闭，设备连接保持运行"))));
        }
        else if(state.WebAvailable)
        {
            security.Children.Add(Note("仅允许本机浏览器访问，需使用一次性登录码。重启设备服务后自动关闭。"));
            security.Children.Add(Box("row end",Button("开启 Web 控制台",()=>
                Apply(new("webEnable"),"已启动本机控制台，可获取登录码"),Arc.ArcIcons.Monitor)));
        }
        else if(state.Id.Length>0) security.Children.Add(Note("未安装 Web 资源。请在设备服务所在目录旁安装 web/wwwroot 资源包。"));
        if(state.Online&&state.Account==null&&state.Center!=null&&state.Personal.Extended)
            security.Children.Add(Box("row setting-row",Box("stack grow tight",T("迁入个人网络","strong"),
                T("保留当前身份和共享，使用中心为本机生成的迁入码。","small muted")),
                Button("迁入",()=>Open(Sheet.Transfer),ShieldCheck)));
        var paths=Box("panel padded",Section("连接与发现"),
            Box("row setting-row",Box("stack grow tight",T("连接方式","strong"),T(TransportSummary(),"small muted")),
                Button("设置",()=>Open(Sheet.Transport),Settings)),
            Box("row setting-row",Box("stack grow tight",T("路由器自动映射","strong"),T(RouterSummary(),"small muted")),
                Button("管理",InspectRouter,Server,disabled:busy)),
            Box("row setting-row",Box("stack grow tight",T("独立寻址","strong"),T(AssistantSummary(),"small muted")),
                Button("管理",()=>Open(Sheet.Assistant),Link2,disabled:busy)));
        var page=Box("page",security,client.CanManageHost?HostPanel():null,Appearance(),ReleaseSettings(),paths,connection);
        if(!client.Browser && state.Id.Length>0 && host?.Service?.Running!=true)
            page.Children.Add(Box("panel padded",Section("设备服务"),
                T("关闭窗口后，设备服务仍会运行。停止服务将关闭本地监听、Web 控制台和所有活动连接。","paragraph"),
                Box("row end",Button("停止服务",()=>Confirm("停止设备服务",
                    "此设备的连接将全部断开，已保存的信任与映射会保留。",new("stop"),"停止服务"),danger:true))));
        if(CanManageProfiles)
            page.Children.Add(Box("panel padded",Section("重置本机数据"),
                T("清除中心网络和独立配对的本机数据，回到首次使用状态。只想尝试独立配对时，请使用上方的「切换网络」。","paragraph"),
                Box("row end",Button("重置本机数据",()=>Open(Sheet.ResetDevice,state.Id),danger:true,disabled:busy))));
        return page;
    }

    private void Logout() => _ = Execute(new("logout"), _ => ReturnToLogin(null));

    private void ReturnToLogin(string? message)
    {
        operation++;
        busy = false;
        ResetFields();
        filter = 0;
        pathFilter = "";
        shownSessions = 20;
        toastTimer?.Dispose();
        toast = null;
        displayedIdentity="";
        awaitingNetwork=null;
        art.ClearTraffic();
        state = new Snapshot { Phase = "auth_required" };
        view = View.Overview;
        sheet = Sheet.Login;
        issue = message;
        Invalidate();
    }
}
