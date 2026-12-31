using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using static AwA.Arc.ArcIcons;
using Arc = AwA.Arc;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private const string PersonalStyles = """
    .personal-hero .hero-scene { height:186px; }
    .personal-hero .hero-title { font-size:27px; }
    .personal-hero .hero-intro { width:65%; }
    .personal-hero .hero-meta { margin-top:6px; }
    .pairing-code { font-family:monospace; font-size:29px; font-weight:700; letter-spacing:2px; color:var(--ac-accent); }
    .personal-device { padding:15px 0; border-top:1px solid var(--ac-edge); gap:12px; }
    .personal-invite { border-color:var(--ac-accent-edge); background-color:var(--ac-accent-subtle); }
    .personal-actions { gap:10px; flex-wrap:wrap; }
    .personal-name { font-size:15px; font-weight:600; }
    .personal-list { gap:0; }
    .personal-list .section { margin-bottom:12px; }
    .personal-overview .personal-list { width:47%; }
    .compact .personal-home .traffic { min-height:206px; }
    .phone .personal-hero .hero-scene { height:168px; }
    .phone .personal-hero .hero-intro { width:91%; }
    .phone .personal-hero .hero-title { font-size:22px; }
    .phone .personal-device { padding:13px 0; gap:9px; }
    .phone .personal-name { font-size:14px; }
    .phone .personal-device .tile { width:30px; height:30px; }
    .phone .pairing-code { font-size:24px; }
    """;

    private string accountName="",secret="",carrier="auto",outbound="auto";
    private int traversalRetries=2;
    private GatewayInfo? router;
    private bool mapTcp,helperRelay;
    private string stunAddress="";
    private string probeChoice="off";
    private bool detectNat,autoCustom;
    private int offlineDays;
    private bool enableLan,enableTcp,enablePunch;

    private void ResetPersonalFields()
    {
        accountName=secret="";
        ResetPairFields();
        offlineDays=0;router=null;mapTcp=helperRelay=detectNat=false;stunAddress="";
        probeChoice="off";autoCustom=false;
        outbound=carrier="auto";
        enableLan=enableTcp=enablePunch=false;
    }

    private void SetSimple(bool enabled)
    {
        if(busy||state.Id.Length==0)return;
        _=Execute(new("paths"){Personal=enabled,IfMatch=state.ConfigTag},_=>{
            Navigate(View.Overview);
            Notify(enabled?"已切换到个人模式":"已切换到高级模式");
        });
    }

    private bool Joined => state.Center!=null||state.Personal.Pair;
    private bool CanShare => state.Personal.Pair?state.Phase=="paired":
        state.Center!=null&&state.Phase is not ("pending" or "revoked")&&state.Account is not {Pending:true};
    private bool CanIssue => state.Personal.Extended&&state.Online&&state.Mode!="relay";
    private static bool CanReach(Device p)=>p.Trusted&&(p.Offline||p.Online&&p.Approved);

    private Node PersonalAction()
    {
        if(StartRegistered)return Button("启动系统服务",Refresh,Server,true,disabled:hostWriting);
        if(CanRestart(state.Phase))return Button("重试",Refresh,RefreshCw);
        if(!Joined&&state.Independent)return Button(state.MultiPair?"添加设备":"独立配对",StartPairing,Plus,true);
        if(!Joined)return Button(mobile?"登录":"个人登录",()=>Open(Sheet.AccountLogin),Laptop,true,disabled:state.Id.Length==0);
        if(state.Account is {Pending:true,Code:null})return Button("重新登录",()=>Open(Sheet.AccountLogin),RefreshCw);
        if(!CanShare)return Button("查看身份",()=>Open(Sheet.Identity),Fingerprint);
        if(view==View.Settings)return Button(mobile?"高级":"高级模式",()=>SetSimple(false),Layers,disabled:busy);
        if(view==View.Mappings)return Button("添加共享",()=>Open(Sheet.QuickShare),Plus,true,disabled:state.Personal.Paused);
        return Button(mobile?"共享":"共享此设备",()=>Navigate(View.Mappings),Share2,true);
    }

    private Node PersonalHero()
    {
        int live=state.ActiveSessions;
        int connected=state.Devices.Count(p=>state.LinkTo(p).Connected);
        bool standalone=state.Independent;
        var dot=state.Online||connected>0?"mint":"amber";
        string context=standalone?"独立配对":!Joined?"个人网络":state.Online?"中心在线":state.Account is {Pending:true}?"等待确认":"中心离线";
        string title=!Joined?standalone?"独立配对":"连接你的设备":state.Name;
        string detail;
        if(!Joined)detail=standalone?"扫码或交换配对文件，无需登录中心。":"登录同一个设备账号，确认后即可共享应用。";
        else if(state.Account is {Pending:true})detail="请用管理手机扫码，或在中心确认。";
        else if(connected>0)detail=$"{connected} 台设备已连接  ·  "+(live>0?$"{live} 条业务连接":"等待应用访问");
        else if(standalone && state.Phase=="pair_expired")detail="配对已过期，可在设备列表重新配对。";
        else if((discoveringPeer!=null&&busy)||state.Devices.Any(p=>state.LinkTo(p).Connecting))detail="正在与对端建立加密连接…";
        else if(state.Devices.Any(p=>state.LinkTo(p).Verified))detail="中继已连通，打开共享应用时按需转发。";
        else if(state.Devices.Any(p=>state.LinkTo(p).Ready))detail="本机入口已就绪，打开应用即可按需连接。";
        else if(standalone&&state.Devices.Any(p=>p.Contact?.Failure!=null))detail="上次连接未成功，请检查对端网络后重试。";
        else if(standalone&&state.Devices.Any(p=>p.Contact is {At:>0}))detail="空闲通道会自动释放，访问时重新连接。";
        else if(standalone)detail="已配对，访问共享服务时按需连接。";
        else if(state.Online)detail=$"{state.Devices.Count(p=>p.Trusted&&p.Online)} 台设备在线  ·  暂无连接";
        else
        {
            int available=state.Devices.Count(CanReach);
            detail=available>0?$"{available} 台设备有离线许可，可尝试直连":"正在等待中心恢复，暂时无法核对设备状态。";
        }
        var intro=Box("stack hero-intro",
            Box("row hero-eyebrow",Box("live-pill row"+(dot=="amber"?" waiting":""),Dot(dot),T(context,"small strong")),
                Box("separator"),T(state.Account is {Manager:true}?"管理设备":"AWACONNECT","hero-tag")),
            T(title,"hero-title ellipsis"),T(detail,"hero-desc"),
            Box("row hero-meta",Glyph(ShieldCheck,15,"fg-mint"),
                T(state.Personal.Pair?state.Personal.PairUntil is long deadline?"配对至 "+Labels.LocalTime(deadline,mobile?"MM-dd HH:mm":"yyyy-MM-dd HH:mm"):$"已配对 {state.Devices.Length} 台":
                    standalone?"使用独立身份":state.Account is { } account?"设备账号  "+account.Account:Joined?"已核验设备密钥":"每台设备独立确认","small ellipsis"),
                CanManageProfiles&&(Joined||standalone)?LinkButton("home-network",standalone?"切回中心":"切换网络",SwitchNetwork):null));
        return Box("panel hero personal-hero",Box("hero-scene",Artwork(),intro));
    }

    private Node ApprovalCode()
    {
        if(state.Account is not {Code:{Length:8} code} account)
            return Box("stack form",Warning("确认码已失效，请重新登录。如果设备已被撤销，需使用新的设备身份。"),
                Button("重新登录",()=>Open(Sheet.AccountLogin),RefreshCw,true));
        return Box("stack form",T("设备确认码","small muted"),T(code[..4]+" "+code[4..],"pairing-code"),
            state.Center is { } center?LinkButton("approval-qr","显示确认二维码",()=>ShowQr("设备确认码",
                $"awaapprove1.{center.Fingerprint}.{state.Id}.{code}","让同一中心的管理设备扫码。管理设备仍需确认加入。",account.Expires),PairIcon):null,
            T($"让管理设备扫描确认二维码，或在管理后台输入这 8 位数字。有效至 {Labels.LocalTime(account.Expires)}。","paragraph"),
            LinkButton("verify-identity","核对完整指纹",()=>Open(Sheet.Identity)));
    }

    // Device names only select the icon. Always use the public key for identity.
    private static bool PhoneLabel(string name) => name.Contains("手机",StringComparison.Ordinal)
        || name.Contains("Android",StringComparison.OrdinalIgnoreCase)
        || name.Contains("OnePlus",StringComparison.OrdinalIgnoreCase)
        || name.Contains("Phone",StringComparison.OrdinalIgnoreCase);

    private Node PersonalDevices()
    {
        if(state.Id.Length==0||state.Phase=="revoked"&&state.Account is not {Pending:true})return Overview();
        var page=Box("page personal-home",PersonalHero());
        if(!Joined)
        {
            if(state.Independent)
            {
                page.Children.Add(Box("panel padded",Section("独立配对"),
                    Option("pair-create",PairIcon,"生成邀请二维码","让对方扫码，也可保存邀请图片或文件。",StartPairing),
                    PairImportOption("pair-read"),
                    LinkButton("pair-discovery","配置独立寻址",()=>Open(Sheet.Assistant))));
                return page;
            }
            page.Children.Add(Box("panel padded",Section("开始使用"),
                Option("account-login",Laptop,"个人登录","使用中心网址和设备账号登录。",()=>Open(Sheet.AccountLogin)),
                Option("standalone",Link2,"独立配对","扫码或交换文件，无需登录中心。",StartPairing),
                LinkButton("advanced-join","用一次性邀请加入",()=>Open(Sheet.Join))));
            return page;
        }
        if(state.Account is {Pending:true}){
            page.Children.Add(Box("panel padded personal-invite",ApprovalCode()));
            return page;
        }
        if(state.Phase=="pending")return Overview();
        if(state.Account is {Manager:true,Requests.Length:>0} info && state.Online)
        {
            var pending=Box("panel padded personal-invite",Section("新设备申请"));
            foreach(var device in info.Requests)
                pending.Children.Add(Option("review-"+device.Id,ShieldCheck,device.Name,
                    (client.CanScanPair?"扫码确认":"识别二维码或填码")+" · "+Labels.LocalTime(device.Expires)+" 前有效",()=>Open(Sheet.Review,device.Id)));
            page.Children.Add(pending);
        }
        if(state.Account?.Failure is string problem)page.Children.Add(Warning("设备名单同步未完成。"+Labels.Event(problem)));
        if(state.Phase=="pair_expired"&&!state.MultiPair)page.Children.Add(Warning("请更新两端的设备服务以重新配对。"));
        if(state.Center is { } c&&c.Expires-state.Now<7*86400)page.Children.Add(Warning("设备证书即将到期，请在设置中检查续期。"));
        var peers=state.Devices.Where(p=>p.Trusted||state.Account==null||state.Account.Members.Contains(p.Id))
            .OrderByDescending(p=>state.LinkTo(p).Connected).ThenByDescending(p=>p.Online).ThenBy(p=>p.Name,StringComparer.Ordinal).ToArray();
        var list=Box("panel padded personal-list",Section("设备列表",state.Independent?
            LinkButton("new-independent-device","添加设备",StartPairing,Plus):
            LinkButton("whoami","本机身份",()=>Open(Sheet.Identity))));
        if(CanShowLogin)list.Children.Add(LinkButton("add-account-device","添加设备二维码",ShowLoginCard,PairIcon));
        if(peers.Length==0&&state.Independent)
            list.Children.Add(Option("pair-again",PairIcon,"配对新设备","生成邀请二维码，或导入对方的邀请。",StartPairing));
        else if(peers.Length==0)list.Children.Add(Empty(Laptop,"还没有其他设备",
            state.Account!=null?"请在另一台设备登录相同账号，再确认新设备申请。":"在其他设备加入同一个中心后，在此核验公钥。"));
        foreach(var peer in peers)
        {
            var link=state.LinkTo(peer);
            bool reading=busy&&discoveringPeer==peer.Id;
            var status=reading&&!link.Connected?ConnectionStage:link.Text;
            if(!reading&&!link.Connected&&!link.Connecting&&peer.Contact==null&&peer.Offline&&!peer.Online) {
                long until=0;
                foreach(var grant in state.Personal.Permits)
                    if(grant.Peer==peer.Id&&grant.Outgoing)until=Math.Max(until,grant.Until);
                if(until>state.Now)status+=" · 许可至 "+Labels.LocalTime(until,"MM-dd HH:mm");
                if(state.Personal.Nearby.Contains(peer.Id))status="局域网已发现 · 待连接";
                else if(state.Personal.Helper?.Observed.Contains(peer.Id)==true)status="辅助节点已发现 · 待连接";
            }
            bool duplicate=false;
            foreach(var other in peers)
                if(other.Id!=peer.Id&&string.Equals(other.Name,peer.Name,StringComparison.OrdinalIgnoreCase)){duplicate=true;break;}
            bool expired=state.PairExpired(peer);
            bool canReach=!expired&&CanReach(peer);
            var details=Box("stack grow tight",duplicate?Box("row",T(peer.Name,"grow personal-name ellipsis"),
                T(peer.Id[..Math.Min(6,peer.Id.Length)],"mono micro muted")):T(peer.Name,"personal-name ellipsis"),
                Box("row",Dot(link.Connected?"mint":reading||link.Connecting||link.Interrupted||peer.Contact?.Failure!=null?"amber":link.CanBrowse?"mint":"grey"),
                    T(status,"grow small ellipsis "+(link.Connected||link.CanBrowse&&!reading?"fg-mint":link.Interrupted?"fg-amber":"muted"))),
                PeerRates(peer));
            var curve=art.ForPeer(peer.Id);
            bool roomy=!mobile&&(compact||peers.Length>3);
            list.Children.Add(Box("row personal-device",
                Click("peer-"+peer.Id,duplicate?peer.Name+" "+Labels.Short(peer.Id):peer.Name,"click row grow",()=>Open(Sheet.Device,peer.Id),
                    Box("tile blue",Glyph(PhoneLabel(peer.Name)?Smartphone:Laptop,18)),details,
                    roomy&&curve is {HasTraffic:true}?new DrawingSurface(curve.Spark){Class="peer-spark",PaintVersion=curve.Version}:null),
                Button(expired?"重新配对":reading?"读取中":!canReach?"详情":link.CanBrowse?"查看共享":peer.Contact?.Failure!=null?"重试":"连接",
                    ()=>{if(expired)StartPairing();else if(!canReach)Open(Sheet.Device,peer.Id);else Discover(peer.Id,quick:!link.Connected);},
                    !compact&&canReach&&!link.CanBrowse?Link2:null,expired||canReach&&!link.CanBrowse,disabled:busy),
                compact?null:IconButton("identity-"+peer.Id,ChevronRight,"设备详情",()=>Open(Sheet.Device,peer.Id))));
        }
        // Keep the graph in view without stretching it to the height of a long device list.
        if(!compact&&peers.Length<=3)
            page.Children.Add(Box("split personal-overview",Traffic(),list));
        else if(mobile)
        {
            page.Children.Add(list);
            page.Children.Add(Traffic());
        }
        else
        {
            page.Children.Add(Traffic());
            page.Children.Add(list);
        }
        Div? access=null;
        foreach(var route in state.Accesses){
            if(route.Withdrawn || route.Share.Bundle is {Slot:not 0})continue;
            access??=Box("panel padded personal-list",Section("本机入口",T("应用访问时按需转发","small muted")));
            access.Children.Add(PersonalAccess(route));
        }
        if(access!=null)page.Children.Add(access);
        if(BackgroundAdvice && (state.Accesses.Any(a=>a.Enabled)||state.Services.Any(s=>s.Enabled)))
            page.Children.Add(BackgroundPanel());
        return page;
    }

    private Node PersonalAccess(Access access)
    {
        var share=access.Share;
        var routes=share.Bundle!=null ? BundleIds(access,null) : null;
        bool broken=routes!=null && ((share.Bundle?.App=="moonlight" && routes.Count!=7) ||
            state.Accesses.Any(x=>routes.Contains(x.Id) && (!x.Enabled || x.Bound==null || x.Error!=null)));
        Session? active=null;
        foreach(var session in state.Sessions)
            if(routes?.Contains(session.Route) ?? session.Route==access.Id)
            {
                active=session;
                if(!session.Interrupted)break;
            }
        var addr=share.Network is { SubnetCount:>1 } multi?$"{multi.SubnetCount} 个内网网段":
            share.Network is { Special:true } special?NetworkName(special.Kind):
            access.Alias??share.Network?.Subnet??share.Network?.Host??(share.Bundle?.App=="moonlight"?MoonlightAddress(access):access.Bound??access.Listen);
        var status=!access.Enabled?"已停用":broken||access.Error!=null?"入口异常":active!=null?Labels.Path(active):
            share.Network!=null&&!state.Adapters.Contains(access.Id)?client.SystemVpn?"待启动 VPN":"待启动网卡":access.Bound==null&&share.Network==null?"未监听":"入口就绪";
        return Click("access-"+access.Id,share.Name,"click row personal-device",()=>Open(Sheet.Access,access.Id),
            Box("tile green",Glyph(Link2,17)),
            Box("stack grow tight",T(share.Name+" · "+state.NameOf(share.Peer),"strong ellipsis"),T(addr,"small mono muted ellipsis")),
            T(status,broken&&access.Enabled || active?.Interrupted==true?"small fg-amber":active!=null?"small fg-mint":"small muted"),Glyph(ChevronRight,15,"muted"));
    }

    private void QuickConnect(string peer,Offering only)
    {
        var current=state.Accesses.FirstOrDefault(a=>a.Share.Peer==peer&&a.Share.Mapping==only.Mapping&&a.Source==null);
        if(current is {Enabled:false,Withdrawn:false}){
            Open(Sheet.Access,current.Id);
            Notify("此前已手动停用，可在此启用");
            return;
        }
        if(current!=null && (current.Share.Revision!=only.Revision || current.Share.Name!=only.Name)){
            OpenOffer(only);
            return;
        }
        if(current is {Enabled:true} && only.Network==null){
            bool ready=state.EntryReady(current);
            Open(Sheet.Access,current.Id);
            if(!ready)Notify("部分端口未就绪，请检查占用后重试",true);
            else if(only.Preset=="moonlight")CheckMoonlight(current.Id);
            return;
        }
        if(current is {Enabled:true,Error:null} && only.Network!=null)
        {
            if(only.Network!=null && state.AdapterAvailable && !state.Adapters.Contains(current.Id)) PreviewAdapter(current.Id);
            else Open(Sheet.Access,current.Id);
            return;
        }
        if(only.Network!=null)OpenOffer(only);
        else ConnectOffer(only);
    }

    private Node PersonalSharing()
    {
        var page=Box("page");
        if(!CanShare) return Box("page",Box("panel padded",Section("共享此设备"),
            Note("请先登录并确认设备，或完成独立配对。"),Button("我的设备",()=>Navigate(View.Overview),Laptop,true)));
        var shares=state.Services.Where(s=>s.Bundle is null or {Slot:0}).ToArray();
        bool paused=state.Personal.Paused;
        page.Children.Add(Box("panel padded",Box("row setting-row",
            Box("stack grow tight",T("允许远程访问","section-title"),
                T(paused?"本机已暂停共享，访问其他设备不受影响。":shares.Length==0?"尚未开放任何服务。请先选择内容和可访问设备。":"仅向下方选中的设备开放指定服务。","small muted")),
            Toggle("sharing","允许远程访问",!paused,v=>{
                if(busy)return;
                var cmd=new Request("sharing"){Enabled=v,IfMatch=state.ConfigTag};
                if(v&&state.Personal.Resumable>0)Confirm("恢复共享","恢复上次一起暂停且仍在有效期内的共享。已单独停用的项目保持关闭。",cmd,"恢复");
                else Apply(cmd,v?"已允许共享":"已暂停所有共享");
            }))));
        if(!paused){
            var choices=Box("panel padded",Section("选择共享内容"),
                Option("quick-preset",Layers,"应用共享","Moonlight 串流、远程桌面及其他应用。",()=>Open(Sheet.QuickShare)),
                Option("quick-port",ArrowDownUp,"端口映射","只共享某个 TCP 或 UDP 服务。",()=>Open(Sheet.Publish)),
                Option("quick-network",Link2,"虚拟组网","通过虚拟 IP 在设备间通信。",()=>Open(Sheet.NewNetwork,"host")),
                state.GatewayAvailable?Option("quick-lan",Server,"家庭内网","优先指定单台 NAS，也可共享选定网段。",()=>Open(Sheet.NewNetwork,"lan")):null);
            page.Children.Add(choices);
        }
        var list=Box("panel padded personal-list",Section("正在管理的共享",T($"{shares.Length} 项","small muted")));
        foreach(var service in shares){
            var s=service;
            var summary=!s.Enabled?"已暂停":s.Expires>0&&s.Expires<=state.Now?"已过期":
                s.Allow.Length==0?"未授权":string.Join("、",s.Allow.Select(state.NameOf));
            list.Children.Add(Box("row personal-device",
                Click("share-"+s.Id,s.Name,"click row grow",()=>Open(Sheet.Service,s.Id),
                    Box("tile green",Glyph(Share2,17)),Box("stack grow tight",T(s.Name,"strong ellipsis"),T(summary,"small muted ellipsis"))),
                state.Center!=null&&s.Enabled&&s.Allow.Length>0?LinkButton("offline-"+s.Id,"离线访问",()=>Open(Sheet.Offline,s.Id)):null,
                IconButton("options-"+s.Id,ChevronRight,"共享详情",()=>Open(Sheet.Service,s.Id))));
        }
        if(shares.Length==0)list.Children.Add(T("还没有共享，其他设备无法访问本机服务。","paragraph"));
        page.Children.Add(list);
        return page;
    }

    private Node TransferForm()
    {
        void Accept(){
            var code=input.Replace(" ","").Trim();
            if(code.Length!=8||!code.All(char.IsAsciiDigit)){Error("请输入中心为此设备生成的 8 位迁入码");return;}
            Apply(new("transfer"){Code=code,IfMatch=editingTag},"已迁入个人网络");
        }
        return Box("stack form",Info("本机名称",state.Name),
            FingerprintBox("本机设备指纹",state.Id),
            Note("在中心的个人模式选择「迁入已登记的设备」，核对本机指纹后生成迁入码。"),
            ScanTools(ScanKind.Transfer),
            Field("迁入码",input,"8 位数字",v=>input=v,true,true,Accept),
            Warning("保留本机身份、连接和授权。今后自动信任本账号确认的设备，向中心报告共享摘要并接受停止请求。不会自动开放新服务。"),
            Actions("确认迁入",Accept));
    }

    private Node AccountForm()
    {
        void SignIn(){
            if(string.IsNullOrWhiteSpace(input)||string.IsNullOrWhiteSpace(accountName)||secret.Length==0){Error("请输入中心地址、设备账号和密码");return;}
            var request=new Request("login"){Center=input.Trim(),Account=accountName.Trim(),Password=secret,Name=name.Trim()};
            secret="";
            Apply(request,"已提交申请，请核对新设备确认码");
        }
        return Box("stack form",
            T("使用中心设置的设备账号。管理员密码只用于管理后台。","paragraph"),
            ScanTools(ScanKind.Center),
            scannedCenter.Length==0?Field("中心网址或名片",input,"例如 https://connect.example.com",v=>input=v,true,paste:true):
                Box("stack tight",Info("中心地址",scannedCenter),FingerprintBox("中心指纹",scannedInstance)),
            scannedCenter.Length==0?LinkButton("center-file","从文件导入名片",()=>_=PickDocumentAsync()):
                LinkButton("center-clear","重新输入中心地址",()=>{input=secret=scannedCenter=scannedInstance="";Invalidate();}),
            Field("设备账号",accountName,"共用的个人账号",v=>accountName=v),
            Field("设备密码",secret,"输入设备账号密码",v=>secret=v,hidden:true,submit:SignIn),
            Field("本机名称",name,"例如 家中电脑",v=>name=v),
            Note("仅使用你信任的中心网址或名片。确认后使用本机密钥登录，不会保存密码。"),
            Actions("登录",SignIn));
    }

    private Node ReviewForm()
    {
        var r=state.Account?.Requests.FirstOrDefault(a=>a.Id==selected);
        if(r==null)return Warning("申请已处理或过期");
        void Send(bool approve){
            var digits=input.Replace(" ","").Trim();
            if(approve&&(digits.Length!=8||!digits.All(char.IsAsciiDigit))){Error("请输入新设备上显示的 8 位数字");return;}
            var command=new Request("review"){Id=r.Id,Code=digits,Approve=approve};
            if(approve)Apply(command,"已确认设备，尚未授予任何共享");
            else Confirm("拒绝申请","拒绝后，该设备需要新身份才能再次申请。",command,"拒绝");
        }
        return Box("stack form",Info("申请设备",r.Name),Info("有效至",Labels.LocalTime(r.Expires)),
            ScanTools(ScanKind.Approval),
            Field("新设备上的确认码",input,"8 位数字",v=>input=v,true,submit:()=>Send(true)),
            FingerprintBox("设备公钥指纹",r.Id),
            Note("请在新设备上核对。批准只会加入设备名单，共享权限须另外设置。"),
            Actions("确认加入",()=>Send(true),back:"拒绝",goBack:()=>Send(false)));
    }

    private Node QuickShareForm()
    {
        void Save(){
            if(permitted.Count==0){Error("请先选择可访问的设备");return;}
            Apply(new("preset"){Name=AppName(preset),Host="127.0.0.1",Preset=preset,
                Allow=permitted.ToArray(),Days=offlineDays==0?null:offlineDays,IfMatch=editingTag},"已共享应用，对端可在「我的设备」连接");
        }
        return Box("stack form network-form",
            Choices("本机应用",preset,next=>preset=next,("moonlight","串流"),("rdp","远程桌面"),("vnc","VNC")),
            T(AppName(preset)+" · "+PortDetails(preset),"small muted"),
            AllowList(),CanIssue?DayOptions():null,
            LinkButton("more-presets","其他应用与高级选项",()=>Open(Sheet.Presets)),
            Actions("开始共享",Save,disabled:permitted.Count==0));
    }
    private Node DayOptions()=>Box("stack field",
        Choices("中心离线时仍允许连接",offlineDays.ToString(CultureInfo.InvariantCulture),
            s=>offlineDays=int.Parse(s,CultureInfo.InvariantCulture),("0","关闭"),("1","24 小时"),("7","7 天"),("30","30 天")),
        offlineDays==0?T("只使用在线短许可。","small muted"):
            Warning($"按现在签发，最晚至 {ExpectedUntil(offlineDays)}。联网时自动续期，中心撤销可能延迟生效。本机可随时停止共享。"));

    private string ExpectedUntil(int days) => Labels.LocalTime(Math.Min(state.Center?.Expires??long.MaxValue,state.Now+86400L*days),"yyyy-MM-dd HH:mm");
    private Node? OfflineButton(Service? service)=>service is {Enabled:true,Allow.Length:>0} b&&state.Center!=null?
        Button("离线访问",()=>Open(Sheet.Offline,b.Id),ShieldCheck):null;

    private Node OfflineForm()
    {
        if(Published is not { } b)return Warning("共享已移除");
        var list=Box("stack form",T(b.Name,"strong"),T("允许指定设备在中心不可用时新建直连。授权按原截止时间到期，恢复中心后重新同步。","paragraph"));
        foreach(string peer in b.Allow)
        {
            int days=state.Personal.Days.GetValueOrDefault(b.Id)?.GetValueOrDefault(peer)??0;
            long until=state.Personal.Permits.Where(s=>s.Mapping==b.Id&&s.Peer==peer&&!s.Outgoing).Select(s=>s.Until).DefaultIfEmpty().Min();
            string status=days==0?"已关闭":until>state.Now?"可离线至 "+Labels.LocalTime(until,"yyyy-MM-dd HH:mm"):"等待双方在线同步";
            void Grant(string n){
                int next=int.Parse(n,CultureInfo.InvariantCulture);
                if(next==days||busy)return;
                if(!CanIssue&&next>0){Error("请让本机连上已升级的中心后再授权");return;}
                var command=new Request("offline"){Id=b.Id,Peer=peer,Days=next,IfMatch=state.ConfigTag};
                if(next==0)Apply(command,"本机已撤销离线许可");
                else Confirm("确认离线访问",$"允许「{state.NameOf(peer)}」在中心不可用时仍访问「{b.Name}」。按现在签发，最晚至 {ExpectedUntil(next)}。联网时自动续期，离线最多 {next} 天。中心撤销可能延迟生效。",command,"允许");
            }
            list.Children.Add(Box("stack app-offer",T(state.NameOf(peer),"strong ellipsis"),T(status,"small muted"),
                ChoiceRow(days.ToString(CultureInfo.InvariantCulture),Grant,("0","关闭"),("1","24 小时"),("7","7 天"),("30","30 天"))));
        }
        return list;
    }
    private static Arc.Switch Toggle(string id,string label,bool value,Action<bool> update)=>new(){
        Id=id,Rest=new(){{"aria-label",label}},Checked=value,CheckedChanged=v=>update(v)
    };
    private Node SwitchOption(string key,string title,string subtitle,bool current,Action<bool> update)=>
        Box("row setting-row",Box("stack grow tight",T(title,"strong"),T(subtitle,"small muted")),
            Toggle(key,title,current,v=>{update(v);Invalidate();}));

    private void InspectRouter()=>_=Execute(new("gateway"),r=>{
        Open(Sheet.Router);
        router=r.Data.ValueKind==JsonValueKind.Object?r.Data.Deserialize(AgentJson.Default.GatewayInfo):null;
        mapTcp=state.Personal.Gateway is {Tcp:true} saved&&saved.Token==router?.Token;
    });
    private string RouterSummary()
    {
        if(state.Personal.Gateway==null)return "未开启 · PCP、NAT-PMP、UPnP";
        return state.Personal.Mapping.FirstOrDefault() switch {
            {FirstHop:true,Method:{ } first}=>first+" · 首层已映射，上游仍有 NAT",
            {Method:{ } kind}=>kind+" · 加密传输入口已映射",
            {Error:{ } error}=>Labels.Event(error),
            _=>"已授权 · 等待可用的路由器或设备"
        };
    }
    private Node RouterForm(){
        var prefs=state.Personal;
        bool saved=router!=null&&prefs.Gateway?.Token==router.Token;
        void Save(){if(router!=null)Apply(new("paths"){Gateway=router.Token,MapTcp=mapTcp,IfMatch=editingTag},"已授权此网关");}
        var form=Box("stack form",Note("仅在你管理的家庭网络中启用。只为加密直连端口申请临时映射。如果上游还有 NAT，仍要尝试打洞。"),
            Info("状态",RouterSummary()),router==null?Warning("无法确认当前默认网关。请连接可信家庭网络后重试。"):
            Box("stack connection-stats",Info("路由器",router.Ip),Info("本机",router.Local),Info("网关标识",Labels.Short(router.Token))));
        if(saved){
            int count=Math.Min(prefs.Mapping.Length,prefs.Gateway!.Tcp?2:1);
            for(int i=0;i<count;i++){
                var active=prefs.Mapping[i];
                form.Children.Add(Info(i==0?"QUIC / UDP":"TLS / TCP",active.Error!=null?Labels.Event(active.Error):
                    active.Method!=null?active.Method+" · 至 "+Labels.LocalTime(active.Expires):"等待尝试"));
            }
        }
        if(router!=null&&state.Mode!="relay"){
            if(prefs.Tcp)form.Children.Add(SwitchOption("map-tcp","同时映射 TCP 直连端口","为无法使用 QUIC 的网络提供备用入口。",mapTcp,v=>mapTcp=v));
            form.Children.Add(Note("只对当前网关自动续租。关闭后尝试立即删除，异常断电时等待路由器租约到期。"));
            form.Children.Add(Actions(saved?"保存":"允许此网关",Save));
        }
        if(prefs.Gateway!=null)form.Children.Add(Button("关闭自动映射",()=>Apply(new("paths"){Gateway="off",IfMatch=editingTag},"已撤销自动映射许可"),Unlink,danger:true));
        return form;
    }
    private string TransportSummary()=>state.Personal.Transport switch {
        "tcp"=>"仅 TCP 直连 · 双向 TLS",
        "quic"=>"仅 QUIC 直连",
        "relay" when state.Independent=>"仅独立中继",
        _ when state.Mode=="relay" || state.Personal.Transport=="relay"=>
            state.Personal.Carrier=="auto"?"仅中继 · 自动选择协议":"仅 "+Labels.Transport("relay",state.Personal.Carrier),
        _=>state.Personal.Tcp?"自动 · QUIC 优先，TCP 备用":"自动 · QUIC 优先"
    };

    private Node TransportForm()
    {
        bool supported=state.Personal.Transport!=null;
        bool relay=outbound=="relay"||state.Mode=="relay";
        bool fixedDirect=outbound is "tcp" or "quic";
        bool assisted=state.Independent && state.Personal.Helper is {Checks:true};
        bool canSetRetries=(!state.Independent || assisted) && state.Mode=="auto" && outbound=="auto" && state.Personal.TraversalRetries!=null;
        bool tcp=outbound=="tcp"||enableTcp;
        bool helperMissing=relay&&state.Independent&&state.Personal.Helper?.Relay!=true;
        bool conflict=state.Mode=="relay"&&fixedDirect||state.Mode=="direct"&&outbound=="relay";
        bool incompatible=state.Accesses.Any(a=>a.Enabled&&(fixedDirect&&a.Mode=="relay"||relay&&a.Mode=="direct"));
        void Select(string key)=>outbound=key;
        void SelectRelay(string key)=>carrier=key["via-".Length..];
        var form=Box("stack form network-form");
        if(supported)
        {
            var group=Box("stack field",T("本机发起的新连接","small strong"),
                state.Mode=="direct"?ChoiceRow(outbound,Select,("auto","自动选择")):
                    ChoiceRow(outbound,Select,("auto","自动选择"),("relay","仅中继")),
                state.Mode!="relay"?ChoiceRow(outbound,Select,("quic","仅 QUIC 直连"),("tcp","仅 TCP 直连")):null);
            form.Children.Add(group);
            form.Children.Add(Note(outbound switch {
                "quic"=>"只走 QUIC 直连。UDP 不通时会提示失败，不会改用 TCP 或中继。",
                "tcp"=>"只走双向认证的 TCP 直连，同时启用本机 TCP 监听。对端也需允许 TCP 直连。",
                "relay" when state.Independent=>"只走双方都允许的独立辅助中继，不尝试直连。",
                "relay"=>"只走中心中继。可在下方指定本机到中心的协议。",
                _ when state.Mode=="relay"=>"启动参数限定为仅中继。可在下方选择中继协议。",
                _ when state.Mode=="direct"=>"启动参数限定为仅直连，优先尝试 QUIC。",
                _=>"首次连接和重连都优先尝试 QUIC 直连。允许 TCP 时也会尝试 TCP 直连，直连失败后按授权尝试中继。"
            }));
            if(conflict)form.Children.Add(Warning("所选方式与启动参数冲突，请重新选择。"));
            else if(helperMissing)form.Children.Add(Warning("请先在「独立寻址」中配置辅助节点并允许独立中继。"));
            else if(incompatible)form.Children.Add(Warning("部分入口的连接策略与此选择冲突。这些入口的新连接将失败，已有连接不受影响。"));
        }
        else form.Children.Add(Note("更新本机设备服务后，可固定直连协议或选择仅中继。"));
        if(canSetRetries)
            form.Children.Add(Box("stack field",T("IPv4 打洞失败后重试次数","small strong"),
                ChoiceRow(traversalRetries.ToString(CultureInfo.InvariantCulture),key=>traversalRetries=int.Parse(key,CultureInfo.InvariantCulture),
                    ("0","关"),("1","1"),("2","2"),("3","3"),("4","4")),
                T(traversalRetries==0?"只尝试一次，有中继权限时可自动回退。":
                    $"首次尝试另计。{(assisted?"辅助节点":"中心")}协调时最多重试 {traversalRetries} 次，每次约 4 秒。连接成功即停止。","small muted")));
        bool showCarrier=!state.Independent&&!fixedDirect&&state.Mode!="direct";
        bool unavailable=showCarrier&&state.Online&&carrier=="quic"&&(!state.Relay||state.RelayQuicPort==0);
        if(showCarrier)
        {
            form.Children.Add(Box("stack field",T(relay?"中继协议":"备用中继协议","small strong"),
                ChoiceRow("via-"+carrier,SelectRelay,("via-auto","自动"),("via-tcp","TLS"),("via-wss","WSS")),
                ChoiceRow("via-"+carrier,SelectRelay,("via-h2","HTTP/2"),("via-quic","QUIC"))));
            if(unavailable)form.Children.Add(Warning("中心未开启 QUIC 中继。请在中心管理后台启用，或改选自动。"));
            else if(state.Online&&state.Relay&&carrier is "auto" or "quic"&&state.RelayQuicPort is int port)
                form.Children.Add(T(port==0?"中心未开启 QUIC 中继，自动模式优先使用 HTTP/2。":
                    carrier=="auto"&&state.RelayQuicDeferred?$"刚才未能连通 UDP {port}，暂用备用协议。稍后新连接会再次尝试 QUIC。":
                    carrier=="auto"?$"中继优先使用 QUIC（UDP {port}），不可达时自动尝试 HTTP/2。":
                    $"仅通过 UDP {port} 连接中心中继。端口不可达时不会切换协议。","small muted"));
        }
        if(state.Mode!="relay")
        {
            if(outbound!="tcp")form.Children.Add(SwitchOption("direct-tcp",fixedDirect||relay?"接收 TCP 直连":"允许 TCP 直连",
                fixedDirect||relay?"允许对端通过 TCP 访问已授权的服务，不改变本机发起的连接。":"可接收 TCP 直连，QUIC 不通时也可主动尝试 TCP。",
                enableTcp,v=>enableTcp=v));
            if(tcp)form.Children.Add(SwitchOption("punch-tcp","双向尝试 TCP",
                state.Independent?"两端开启后，可通过辅助节点或兼容的自建 STUN 获取 TCP 地址，尝试同时连接。":"双方都主动连接，效果取决于网络环境。",enablePunch,v=>enablePunch=v));
            form.Children.Add(SwitchOption("lan","局域网自动重连","仅在可信局域网使用，发现结果仍要核对设备身份和授权。",enableLan,v=>enableLan=v));
        }
        if(!relay && outbound!="tcp" && state.Nat?.Traversal is { } trace)form.Children.Add(TraversalResult(trace));
        if(!state.Independent && !relay && outbound!="tcp" && state.DirectIpv4 && state.Nat is {Observed:true,Comparison:{ } comparison})
            form.Children.Add(CompareNetwork(comparison));
        form.Children.Add(T("已建立的会话保持原协议。重新连接应用后使用新设置。","small muted"));
        form.Children.Add(Actions("保存",()=>Apply(new("paths"){Transport=supported?outbound:null,Tcp=tcp,Punch=tcp&&enablePunch,
            Lan=enableLan,Carrier=carrier,TraversalRetries=canSetRetries?traversalRetries:null,IfMatch=editingTag},"已保存，新连接将使用所选方式"),disabled:helperMissing||conflict||unavailable));
        return form;
    }

    private string HelperSummary()=>state.Personal.Helper switch {
        null=>"两端都换网或没有旧地址时，协助双方同时打洞。",
        {Connected:false}=>state.Personal.Pair?"正在连接辅助节点":"配对后自动连接",
        {Relay:true}=>"辅助节点已连接 · 允许中继",
        {Checks:true,TcpPeers:>0}=>"已连接 · 可协调 QUIC 和 TCP 直连",
        {Coordinated:true}=>"已连接 · 按需协调打洞",
        _=>"已连接 · 定期交换地址"
    };
    private string AssistantSummary()=>state.Personal.Helper!=null?HelperSummary():
        state.Nat?.Ipv4 is {Provider:not "off"} v?"自动探测 IPv4 · "+ProbeStatus(v):
        state.Personal.Stun!=null?"已设置自建 STUN · 手动交换地址":"未开启 · 独立配对可选";
    private Node RelaySwitch()=>SwitchOption("helper-relay","允许独立中继","仅双方和节点都同意时可用。节点能看到连接时间和流量大小。",helperRelay,v=>helperRelay=v);
    private void CheckHelperCard()
    {
        string raw=input.Trim();
        if(raw.Length==0){Error("请扫描或粘贴辅助节点名片");return;}
        _=Execute(new("helperPreview"){Card=raw},r=>{
            var tag=editingTag;
            Open(Sheet.AssistantReview);
            editingTag=tag;
            name=r.Read("address");fingerprint=r.Read("fingerprint");report=raw;
        });
    }

    private Node AssistantForm()
    {
        var current=state.Personal.Helper;
        var form=Box("stack form network-form",
            state.Personal.Pair?null:state.Center!=null||state.NetworkSeparated&&!state.Independent?
                CanManageProfiles?LinkButton("assistant-switch","切换到独立配对",SwitchNetwork):
                T("请在本机客户端的设置中切换到独立配对。","small muted"):
                LinkButton("assistant-pair","打开独立配对",StartPairing),
            DiscoveryOptions(),
            T("自建辅助节点","strong"),T(HelperSummary(),"small muted"));
        if(current==null){
            if(state.Personal.Pair && state.Nat?.Ipv4!=null)
                form.Children.Add(LinkButton("helper-setup","生成辅助节点部署命令",()=>Open(Sheet.HelperSetup),Server));
            form.Children.Add(ScanTools(ScanKind.Helper));
            form.Children.Add(Field("辅助节点名片",input,"awahelp1.…",v=>input=v,true,true,CheckHelperCard,true));
            form.Children.Add(Button("检查名片",CheckHelperCard,ShieldCheck,disabled:busy));
        }else{
            form.Children.Add(Info("节点地址",current.Address));
            if(current.Connected && current.Coordinated)
                form.Children.Add(Info("公网 IPv4",current.ObservedIpv4?"节点已探测":"等待 UDP 响应"));
            if(state.AutoPair)form.Children.Add(LinkButton("helper-qr","显示名片二维码",()=>_=Execute(new("helperCard"),
                r=>ShowQr("辅助节点名片",r.Read("card"),"仅包含节点地址和公开证书。请在另一台设备上核对指纹。")),PairIcon));
            form.Children.Add(Info("节点指纹",Labels.Short(current.Fingerprint),()=>_=CopyAsync(current.Fingerprint)));
            form.Children.Add(Info("已发现设备",current.Observed.Length.ToString(CultureInfo.InvariantCulture)+" 台"));
            form.Children.Add(RelaySwitch());
            form.Children.Add(Button("保存中继设置",()=>Apply(new("paths"){HelperRelay=helperRelay,IfMatch=editingTag},"已保存独立中继设置"),Link2,disabled:busy));
            form.Children.Add(Button("移除辅助节点",()=>Confirm("移除辅助节点","依赖此节点的中继连接会断开。已有直连不受影响。",new("paths"){Helper="off",IfMatch=editingTag},"移除"),Unlink,danger:true));
        }
        if(current==null)
            form.Children.Add(T("仅使用可信节点。节点看到设备标识和公网地址，默认不转发应用数据。","small muted"));
        return form;
    }
    private Node AssistantReviewForm()=>Box("stack form",Info("辅助节点",name),
        FingerprintBox("节点证书指纹",fingerprint),
        Warning("此节点会看到设备标识、在线状态和公网地址。仅使用可信的自建节点。"),
        ConfirmIdentity("辅助节点主机"),RelaySwitch(),
        Actions("连接辅助节点",()=>Apply(new("paths"){Helper=report,HelperRelay=helperRelay,IfMatch=editingTag},"已添加辅助节点"),disabled:!verified));
}
