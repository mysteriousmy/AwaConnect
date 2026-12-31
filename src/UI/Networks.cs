using System.Net;
using System.Text.Json;
using AwAUI.UI;
using static AwA.Arc.ArcIcons;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private string preset="moonlight", subnet="", localIp="", sourceIp="", localPort="";
    private bool bridge,interconnect,memberDirect;
    private Offering[] offered=[];
    private Offering? chosen;
    private AdapterRequest? adapter;

    private CancellationTokenSource? checkingMoonlight;
    private string? moonlightError;
    private long? moonlightMs;
    private void CancelMoonlight()
    {
        checkingMoonlight?.Cancel();
        checkingMoonlight?.Dispose();
        checkingMoonlight=null;
        moonlightMs=null;
        moonlightError=null;
    }
    private void ResetNetworkFields()
    {
        CancelMoonlight();
        preset="moonlight";subnet=localIp=sourceIp=localPort="";
        offered=[];chosen=null;bridge=false;adapter=null;
        aliasEditor=aliasInput=lookupInput="";lookupOpen=false;
        ResetLan();
        interconnect=memberDirect=showNetworkOptions=false;networkKind="classic";networkMtu=exitUid="";
    }

    private static string AppName(string app)=>app switch
    {
        "moonlight"=>"Moonlight", "rdp"=>"远程桌面", "minecraft"=>"Minecraft",
        _=>app.ToUpperInvariant()
    };
    private static string PortDetails(string app)=>app switch
    {
        "moonlight"=>"TCP 47984、47989、48010\nUDP 47998、47999、48000、48010",
        "rdp"=>"TCP + UDP 3389 → 23389", "ssh"=>"TCP 22 → 24022",
        "http"=>"TCP 80 → 28080", "https"=>"TCP 443 → 28443",
        "vnc"=>"TCP 5900 → 25900", "smb"=>"TCP 445 → 24445",
        "minecraft"=>"TCP 25565", _=>""
    };
    private Node PresetSheet()
    {
        void Choose(string next)
        {
            if (name==AppName(preset)||name.Length==0) name=AppName(next);
            preset=next;
        }
        void Save()
        {
            if(!IPAddress.TryParse(target.Trim(),out var ip)){Error("请输入服务所在设备的 IP 地址");return;}
            if(Expiry(0) is not { } until)return;
            _=Execute(new("preset"){Name=name.Trim(),Host=ip.ToString(),Preset=preset,Allow=permitted.ToArray(),
                Expires=until,IfMatch=editingTag},r=>{
                    Open(Sheet.Service,r.Read("id"));
                    Notify("应用已共享，对端可从「我的设备」连接");
                });
        }
        return Box("stack form network-form",
            Box("stack preset-grid",
                ChoiceRow(preset,Choose,("moonlight","串流"),("rdp","远程桌面"),("vnc","VNC")),
                ChoiceRow(preset,Choose,("ssh","SSH"),("https","HTTPS"),("http","HTTP")),
                ChoiceRow(preset,Choose,("smb","SMB"),("minecraft","Minecraft"))),
            Box("stack connection-stats",T(AppName(preset),"strong fg-mint"),
                T(PortDetails(preset).Replace("\n","  ·  "),"small muted")),
            preset=="smb"?Note("此映射需要支持自定义端口的文件客户端。系统文件管理器建议使用虚拟组网。"):null,
            Field("应用名称",name,"例如 书房电脑",v=>name=v),
            Field("目标设备 IP",target,"127.0.0.1",v=>target=v),
            AllowList(),Field("授权时长（分钟）",expiry,"留空或填 0，不限时",v=>expiry=v),
            Actions("共享应用",Save,disabled:permitted.Count==0));
    }

    private static string MemberScope(string[] names)
    {
        if(names.Length==2)
            return $"「{names[0]}」和「{names[1]}」都能与本机互访。此共享不开放它们之间的访问。";
        return $"这 {names.Length} 台设备都能与本机互访。此共享不开放成员之间的访问。";
    }

    private Node FamilySheet(bool lan)
    {
        bool multiple=!lan&&state.MemberRouting&&permitted.Count>=2;
        bool linked=multiple&&interconnect;
        bool direct=linked&&memberDirect;
        void Save()
        {
            if(permitted.Count==0){Error("请选择允许访问的设备");return;}
            if(!TryLan(lan,out var scope,out var routing))return;
            if(!TryOptions(lan,out var kind,out var mtu))return;
            _=Execute(new("publishMesh"){Interconnect=linked?true:null,MemberDirect=direct?true:null,Name=name.Trim(),Allow=permitted.ToArray(),Subnet=scope,Routing=routing,Kind=kind,Mtu=mtu,
                Days=offlineDays==0?null:offlineDays,IfMatch=editingTag},r=>{
                    Notify(client.SystemVpn?"已保存。请核对并启动系统 VPN":"已保存。请核对并启动本机网卡");
                    PreviewAdapter(r.Read("id"));
                });
        }
        return Box("stack form network-form",
            Note(lan?"只开放填写的地址，不包含本机服务。跨网段需要本机已配置指向该私网的路由。":linked?
                $"本机和选中的 {permitted.Count} 台设备均可互访。加入后使用原虚拟 IP，无需互相配对。":permitted.Count>1?MemberScope(permitted.Select(state.NameOf).ToArray()):"选中的设备可与本机双向访问。设备之间默认隔离。"),
            Info("本机虚拟 IP",state.Personal.Addresses.GetValueOrDefault(state.Id)??"准备中"),
            Field("共享名称",name,"家庭网络",v=>name=v),
            lan?LanEditor():null,
            AllowList(),
            multiple?SwitchOption("members-allow","允许成员互访",linked?
                direct?"优先直连，失败时经本机转发。":"经本机转发，仅限本次选中的设备。":"关闭时，成员只能和本机互访。",
                interconnect,v=>{interconnect=v;if(!v)memberDirect=false;}):null,
            CanIssue?DayOptions():null,AdvancedNetworkOptions(true,lan),
            Warning(lan?"建议填单台 NAS 的 IP。填整个网段会允许对端访问其中多台主机的服务。" :linked?"组网会开放成员虚拟地址上的服务。请只选择相互信任的设备，并保持本机在线。":"双方均可访问对方虚拟 IP 上的服务。只需要串流时，建议使用应用共享。"),
            Actions(client.SystemVpn?"保存并检查 VPN":"保存并检查网卡",Save,disabled:permitted.Count==0));
    }

    private Node FamilyApproval(AdapterRequest launch)
    {
        var list=Box("stack form",Info("本机虚拟 IP",launch.Local+"/32"),
            Note(client.SystemVpn?VpnNotice:"使用一张网卡。以下为本机将启用的全部连接，不会更改系统 DNS。"));
        foreach(var group in launch.Plans().Where(p=>p.Network.Members!=null).GroupBy(p=>p.Network.Members)){
            var first=group.First();
            var names=first.Publish?string.Join("、",group.Select(p=>state.NameOf(p.Peer))):string.Join("、",first.Network.OtherMembers().Select(m=>m.V4));
            list.Children.Add(Note($"成员互访 · {(first.Network.PreferMemberDirect?"优先直连，失败时转发":first.Publish?"经本机转发":"经共享设备转发")}\n{names}"));
        }
        var guests=launch.Plans().Where(p=>p.Publish&&p.Network.Subnet==null&&p.Network.Members==null)
            .Select(p=>p.Peer).Distinct().Select(state.NameOf).ToArray();
        if(guests.Length>1)list.Children.Add(Note(MemberScope(guests)));
        if(launch.Plans().Any(p=>p.Network.Extended))
        {
            list.Children.Add(Info("网卡 MTU",launch.Mtu.ToString()));
            if(launch.Plans().Any(p=>p.Network.Kind=="discovery"))list.Children.Add(Warning(ScopeText("discovery",false)));
        }
        foreach(var p in launch.Plans()){
            var scope=p.Network.Subnet;
            list.Children.Add(Box("stack connection-stats",
                Info(state.NameOf(p.Peer),scope==null?p.Network.Extended?NetworkName(p.Network.Kind):"虚拟 IP 互访":p.Publish?"转发到家庭内网":"添加内网路由"),
                p.Network.SubnetCount>1?Info("授权范围",$"{p.Network.SubnetCount} 个网段"):
                    Info(scope==null?"对端 IP":p.Publish?"仅限":"对方内网",scope??AdapterRequest.Destination(p)+"/32"),
                SubnetReview(launch,p),
                IPv6Details(p),FingerprintBox("设备指纹",p.Peer)));
        }
        if(launch.Plans().Any(p=>p.Publish&&p.Network.Subnet!=null))
            list.Children.Add(Warning("请确认网关已启用 IPv4 转发。每条路由只对获准的设备生效。"));
        if(launch.Running.Length>0)
            list.Children.Add(Warning(client.SystemVpn?"更新 VPN 会短暂中断以上连接。如果取消系统授权，请重新启动 VPN。":"更新现有网卡会短暂中断以上连接。如果取消系统授权，请重新启动网卡。"));
        if(launch.GatewayError is { } reason)list.Children.Add(Warning(Labels.Event(reason)));
        if(launch.Conflicts.Length!=0||launch.GatewayError!=null)return list;
        list.Children.Add(client.Browser?
            Box("stack tight",Note("在本机设备终端运行下列网卡参数。更新路由前请退出原网卡进程。"),
                Button("复制网卡参数",()=>_=CopyAsync(string.Join(" ",launch.Args.Select(Quote))),Copy)):
            Actions(launch.Running.Length>0?"同意并更新":"同意并启动",()=>_=StartAdapter(launch),disabled:editingTag!=state.ConfigTag));
        return list;
    }

    private Node NetworkSheet()
    {
        bool lan=selected is "lan" or "nas";
        if(Simple||selected is "mesh" or "nas")return FamilySheet(lan);
        void Save()
        {
            if(permitted.Count!=1){Error("请选择一台已核验设备");return;}
            if(!TryLan(lan,out var scope,out var routing))return;
            if(Expiry(0) is not { } until)return;
            if(!TryOptions(lan,out var kind,out var mtu))return;
            _=Execute(new("publishNetwork"){Name=name.Trim(),Peer=permitted.Single(),Kind=kind,Mtu=mtu,
                Host=string.IsNullOrWhiteSpace(target)?null:target.Trim(),Subnet=scope,Routing=routing,
                Expires=until,IfMatch=editingTag},r=>{
                    Open(Sheet.Service,r.Read("id"));
                    Notify(client.SystemVpn?"已保存，请在本机启动系统 VPN，对端也需启动组网":"已保存，请在两端分别启动网卡");
                });
        }
        return Box("stack form network-form",
            Note(lan?"本机作为网关。对端可访问指定网段的所有主机及本机虚拟 IP。":
                networkKind=="exit"?"本机将作为一台已授权设备的上网出口。":"每条虚拟网络连接两台设备。启动后，双方可通过虚拟 IP 访问彼此开放的服务。"),
            Field("网络名称",name,"例如 家庭网络",v=>name=v),
            lan?LanEditor():null,
            Field("本机虚拟 IP（选填）",target,"自动分配，例如 10.213.4.1",v=>target=v),
            T(networkKind=="bridge"?"请选择 10.x.x.x 下 /28 的首个主机地址，例如 10.213.4.1。":"可使用 10.x.x.1 或同一 /30 的首个主机地址。另一端使用下一个地址。","small muted"),
            AdvancedNetworkOptions(false,lan),
            AllowList(true),Field("授权时长（分钟）",expiry,"留空或填 0，不限时",v=>expiry=v),
            networkKind=="exit"?Warning("仅向可信设备提供出口。共享后仍需双方分别确认启动。"):
            Warning("此授权允许访问多个端口。请核对设备身份和应用自身的登录保护。"+(client.SystemVpn?"保存后还需同意启动 Android 系统 VPN。":"保存后仍需在本机同意创建网卡。")),
            Actions("创建网络",Save,disabled:permitted.Count!=1));
    }

    private static string OfferCaption(Offering item)=>item.Network is { } n?
        n.SubnetCount>1?$"点对网 · {n.SubnetCount} 个网段":n.Subnet is { } prefix?$"点对网 · {prefix}":n.Extended?$"{NetworkName(n.Kind)} · MTU {n.Mtu}":$"虚拟组网 · {n.Host}":
        item.Preset!=null?$"{AppName(item.Preset)} · {item.Ports.Length} 条映射":
        item.Protocol.ToUpperInvariant()+(item.PreferredPort is int port?$" · 优先使用端口 {port}":" · 自动分配端口");
    private Node CatalogSheet()
    {
        var peer=state.Devices.FirstOrDefault(d=>d.Id==selected);
        var link=peer==null?default:state.LinkTo(peer);
        // A catalog read has its own short-lived grant. Existing streams
        // keep their transport even when this request finds a faster path.
        var business=link.BusinessPath;
        var list=Box("stack form",Box("row",Glyph(Laptop,18,"fg-mint"),
            T(state.NameOf(selected),"grow strong ellipsis"),catalogRead!=null?T("正在同步…","small fg-mint"):LinkButton("refresh-catalog","刷新",()=>Discover(selected))),
            business!=null?Box("row",Glyph(ShieldCheck,18,"fg-mint"),T("业务连接 · "+business,"strong fg-mint"),Space(),T($"{link.Streams} 条","small muted")):null,
            catalogStale ? business==null&&peer!=null?Info("设备状态",link.Text):null :
                business!=null?Info("本次读取共享列表",catalogPath??"已读取"):
                Box("row",Glyph(ShieldCheck,18,"fg-mint"),T(catalogPath==null?"共享列表已读取":"共享列表已读取 · "+catalogPath,"strong fg-mint")),
            !catalogStale&&business!=null&&catalogPath!=null&&business!=catalogPath?
                T("读取列表会单独选路。已建立的业务连接保持原路径，重新连接应用时会再次选路。","small muted"):null,
            !catalogStale&&offered.Length>0?T("仅显示已授权的服务。应用访问本机入口时会自动建立转发连接。","small muted"):null);
        if (catalogStale)
        {
            list.Children.Add(Note(catalogRead!=null?"正在同步对方的共享列表…":"暂时无法读取共享列表，恢复连接后会自动更新。"));
            return list;
        }
        foreach(var item in offered)
        {
            var current=state.Accesses.FirstOrDefault(a=>a.Share.Peer==selected&&a.Share.Mapping==item.Mapping&&a.Source==null);
            bool active=current is {Enabled:true,Error:null} && current.Share.Revision==item.Revision &&
                (item.Network!=null||current.Bound!=null);
            list.Children.Add(Box("stack app-offer",
                Box("row",Box("tile blue",Glyph(item.Network!=null?Link2:Layers,18)),
                    Box("stack grow tight",T(item.Name,"strong ellipsis"),T(OfferCaption(item),"small muted ellipsis"))),
                Box("row end",item.Network==null?LinkButton("options-"+item.Mapping,"连接选项",()=>OpenOffer(item)):null,
                    Button(active?"查看连接":item.Network==null?"一键连接":"查看网络",()=>{
                        if(active){
                            if(Simple&&item.Network!=null&&state.AdapterAvailable&&!state.Adapters.Contains(current!.Id))PreviewAdapter(current.Id);
                            else Open(Sheet.Access,current!.Id);
                            return;
                        }
                        if(item.Network==null)ConnectOffer(item);else OpenOffer(item);
                    },active?ChevronRight:Link2,!active,disabled:busy))));
        }
        if(offered.Length==0)list.Children.Add(Note("对方暂未向本机共享服务。请在对方设备上打开「共享」，添加应用或虚拟组网，并选择本机。"));
        return list;
    }
    private void PreviewOffering(string code,bool shareLan=false)=>_=Execute(new("preview"){Code=code},r=>{
        if(r.Data.Deserialize(AgentJson.Default.Offering) is not { } o){Error(Labels.Event("invalid_share"));return;}
        OpenOffer(o,shareLan);
    });
    private void OpenOffer(Offering item,bool shareLan=false)
    {
        Open(Sheet.Connect,item.Peer);
        chosen=item;
        bridge=shareLan && item.Network==null;
        localPort=item.Ports.FirstOrDefault() is >0 and var p?p.ToString():"";
    }
    private Node ConnectSheet()
    {
        if(chosen is not { } offer)return Warning("请重新选择服务。");
        var net=offer.Network;
        if(net!=null && NetworkRestriction(net,false) is { } text)
            return Box("stack form",Info("来自",state.NameOf(offer.Peer)),Info("组网方式",NetworkName(net.Kind)),Warning(text));
        return Box("stack form network-form",Info("来自",state.NameOf(offer.Peer)),Info("服务",offer.Name),
            Box("stack connection-stats",T(OfferCaption(offer),"strong fg-mint"),
                offer.Preset is { } app?T(PortDetails(app),"small muted"):null,
                net!=null?Info("本机虚拟 IP",net.Client):null,
                net!=null&&net.Kind!="exit"&&(!net.Mesh||net.Subnet==null)?Info("远端虚拟 IP",net.Host):null),
            net?.Routing!=null?LanScope(net,false):null,
            net?.Subnet!=null&&state.SubnetAliases&&net.Routing is not {Standard:false}?Note("用对方的内网地址访问。网段重叠时会自动选择虚拟网段，启动前可以核对。"):null,
            net==null?Choices("本地可用范围",bridge?"lan":"local",v=>bridge=v=="lan",("local","仅本机"),("lan","指定局域网设备")):null,
            bridge?Field("本机局域网 IPv4",localIp,"例如 192.168.8.2",v=>localIp=v):null,
            bridge?Field("唯一允许的来源 IPv4",sourceIp,"例如 192.168.8.3",v=>sourceIp=v):null,
            net==null&&offer.Preset!="moonlight"?Field("本地端口",localPort,bridge?"1024 至 65535":
                offer.PreferredPort is int p?$"留空优先使用 {p}，不可用时自动分配":"留空由系统分配",v=>localPort=v):null,
            bridge?Warning("仅在可信局域网使用。来源 IP 不能证明设备身份，请继续使用应用自身的认证和加密。"):null,
            Choices("连接策略",mode,v=>mode=v,("auto","直连优先"),("direct","仅直连"),("relay","仅中继")),
            net is { Extended:true }?Warning(ScopeText(net.Kind,false)):null,
            net!=null?Note(net.Kind=="exit"?"添加只会保存授权，启动时还要在本机确认。":"保存后请在两端分别启动网卡。不会接管默认路由。"):null,
            Actions(net!=null?"添加网络":"建立映射",()=>ConnectOffer(offer)));
    }
    private void ConnectOffer(Offering item)
    {
        int? number=null;
        if(item.Network==null && item.Preset!="moonlight" && !string.IsNullOrWhiteSpace(localPort))
        {
            if(!int.TryParse(localPort,out int n)||n is <1024 or >65535){Error("请填写 1024 至 65535 之间的端口");return;}
            number=n;
        }
        if(bridge&&(!IPAddress.TryParse(localIp,out _)||!IPAddress.TryParse(sourceIp,out _)||
            (number==null&&item.Preset!="moonlight"))){Error(Labels.Event("invalid_bridge"));return;}
        bool check=Simple && !bridge && item.Preset=="moonlight";
        _=Execute(new("connect"){Code=item.Code,Mode=mode,IfMatch=editingTag,
            Bind=bridge?localIp.Trim():null,Source=bridge?sourceIp.Trim():null,Port=number},r=>{
            if(Simple && item.Network!=null && state.AdapterAvailable){
                PreviewAdapter(r.Read("id"));return;
            }
            Open(Sheet.Access,r.Read("id"));
            if(check)CheckMoonlight(selected);
            else Notify(item.Network!=null?"已添加，请启动网卡":"本机入口已创建");
        });
    }
    private HashSet<string> BundleIds(Access? a,Service? b)
    {
        var ids=new HashSet<string>(StringComparer.Ordinal);
        if(a==null){
            foreach(var service in state.Services)
                if(service.Bundle?.Id==b!.Bundle?.Id)ids.Add(service.Id);
        }
        else if(IPEndPoint.TryParse(a.Listen,out var chosenEndpoint)){
            foreach(var x in state.Accesses)
                if(x.Share.Peer==a.Share.Peer&&x.Share.Bundle?.Id==a.Share.Bundle?.Id&&
                    x.Source==a.Source&&x.Share.Bundle?.App==a.Share.Bundle?.App&&
                    (x.Listen==a.Listen||IPEndPoint.TryParse(x.Listen,out var bound)&&bound.Address.Equals(chosenEndpoint.Address)))
                    ids.Add(x.Id);
        }
        return ids;
    }
    private const string VpnNotice="使用 Android 系统 VPN，只路由所列授权地址，不接管 DNS。允许连接可能会断开其他 VPN。";

    private static string MoonlightAddress(Access access) =>
        IPEndPoint.TryParse(access.Bound??access.Listen,out var endpoint)
            ?new IPEndPoint(endpoint.Address,47989).ToString():"—";

    // Run only on an explicit quick connect, installation or test click.
    // Catalog refreshes, render passes and background polls never probe.
    private void CheckMoonlight(string id)
    {
        if(checkingMoonlight!=null || sheet!=Sheet.Access || selected!=id)return;
        CancelMoonlight();
        checkingMoonlight=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _=RunMoonlightCheck(id,checkingMoonlight);
        Invalidate();
    }
    private async Task RunMoonlightCheck(string id,CancellationTokenSource check)
    {
        var response=await client.SendAsync(new("checkMoonlight"){Id=id},check.Token).ConfigureAwait(false);
        Ui(()=>{
            if(checkingMoonlight!=check)return;
            checkingMoonlight=null;
            check.Dispose();
            if(sheet!=Sheet.Access || selected!=id)return;
            if(response.Ok && response.Data.ValueKind==JsonValueKind.Object &&
                response.Data.TryGetProperty("elapsedMs",out var ms) && ms.ValueKind==JsonValueKind.Number &&
                ms.TryGetInt64(out var elapsed) && elapsed>=0)moonlightMs=elapsed;
            else moonlightError=Labels.Event(response.Ok?"invalid_response":response.Error);
            Invalidate();
            _=RefreshAsync();
        });
    }
    private Node MoonlightCheck(Access access,HashSet<string> ids)
    {
        bool pending=checkingMoonlight!=null;
        var route=state.Accesses.FirstOrDefault(x=>ids.Contains(x.Id)&&x.Share.Bundle?.Slot==1);
        var last=route!=null?Latest(route.Id):null;
        var label=pending?"正在通过本机入口访问 Sunshine…":moonlightMs is long elapsed?
            $"47989 已响应 · {elapsed} ms":"测试 Sunshine 的 47989 端口";
        return Box("stack tight",
            Box("row",Dot(moonlightMs!=null?"mint":pending?"amber":"grey"),
                T(label,"grow small "+(moonlightMs!=null?"fg-mint":"muted")),
                !pending?LinkButton("test-moonlight",moonlightMs!=null||moonlightError!=null?"重测":"测试",()=>CheckMoonlight(access.Id)):null),
            moonlightError!=null?Warning(moonlightError):null,
            !pending && last is {Path:not null,Carrier:not null}?
                Info("最近访问",Labels.Transport(last.Path,last.Carrier)+" · "+Labels.LocalTime(last.At,"HH:mm:ss")):null,
            route!=null && last!=null?InspectionLink(route):null);
    }

    private Node MoonlightSteps(Access? access,HashSet<string> ids)
    {
        if(access==null)return Note("下方端口指向这台电脑上的串流主机。请在获授权的设备点「连接」，再把本机入口中的地址添加到 Moonlight。");
        var routes=state.Accesses.Where(x=>ids.Contains(x.Id));
        if(ids.Count!=7||routes.Any(x=>!x.Enabled||x.Withdrawn||x.Bound==null||x.Error!=null))
            return Warning("串流入口尚未就绪。请检查下方端口是否全部启用，或被其他应用占用。");
        string address=MoonlightAddress(access);
        return Box("stack tight",Info("Moonlight 地址",address,()=>_=CopyAsync(address)),
            access.Source==null?MoonlightCheck(access,ids):null,
            T(access.Source==null?"打开本机 Moonlight，点「＋」手动添加上方地址。在串流主机确认 PIN 即可，无需启动虚拟组网。":
                "请在下方指定来源的设备上打开 Moonlight，点「＋」手动添加此地址。","small muted"),
            BackgroundAdvice?BackgroundPanel():client.OemBatteryControl?OemBackgroundTip():null);
    }

    private Node BundleDetails(Access? a,Service? b)
    {
        var ids=BundleIds(a,b);
        var bundle=a?.Share.Bundle??b!.Bundle!;
        var list=Box("stack connection-stats");
        if(a!=null)
        {
            foreach(var x in state.Accesses.Where(x=>ids.Contains(x.Id)))
            {
                var addr=x.Bound??x.Listen;
                list.Children.Add(Info(x.Share.Protocol.ToUpperInvariant(),x.Error switch{
                    "port_busy"=>addr+" · 已占用","bundle_pending"=>addr+" · 待恢复",
                    null=>addr,_=>Labels.Event(x.Error)},()=>_=CopyAsync(addr)));
            }
        }
        else foreach(var x in state.Services.Where(x=>ids.Contains(x.Id)))
            list.Children.Add(Info(x.Protocol.ToUpperInvariant(),x.Target));
        return Box("stack form",Info("服务名称",a?.Share.Name??b!.Name),Info("应用",AppName(bundle.App)),
            bundle.App=="moonlight"?MoonlightSteps(a,ids):null,
            a!=null?Info("发布设备",state.NameOf(a.Share.Peer)):Info("授权设备",string.Join("、",b!.Allow.Select(state.NameOf))),
            a?.Source!=null?Info("仅允许来源",a.Source):null,
            a!=null?Info("连接策略",Labels.Mode(a.Mode)):Info("有效期",b!.Expires==0?"不限时":Labels.LocalTime(b.Expires,"yyyy-MM-dd HH:mm")),
            list,a is {Enabled:true} && state.Accesses.Any(x=>ids.Contains(x.Id) && (x.Error!=null || x.Bound==null))?
                Button("重试开启端口",()=>Apply(new("enable"){Id=a.Id,IfMatch=editingTag},"本机入口已恢复"),RefreshCw,disabled:busy):null,
            Note("启用、停用和删除会同时应用到上面的所有端口。"),
            OfflineButton(b),
            b!=null?Button("管理访问权限",()=>Open(Sheet.Permit,b.Id),ShieldCheck):null,
            b is { Enabled:true, Allow.Length:>0 }?Button("查看共享码",()=>ShowCode(b.Id),Share2,true):null,
            Management(a?.Id??b!.Id,a?.Enabled??b!.Enabled));
    }
    private Node MemberLinks(string id,NetworkSpec net,bool active)
    {
        var list=Box("stack connection-stats",T("其他成员 · 虚拟 IP","small strong"));
        var paths=state.MemberPaths.GetValueOrDefault(id)??[];
        foreach(var (ip,ipv6) in net.OtherMembers()){
            var path=paths.Contains(ip)?"直连":active?"经共享设备":"未启动";
            list.Children.Add(Info(path,ip,()=>_=CopyAsync(ip)));
            if(ipv6!=null)list.Children.Add(Info("IPv6",ipv6,()=>_=CopyAsync(ipv6)));
        }
        return list;
    }

    private Node NetworkDetails(string id,string label,NetworkSpec net,Access? a,Service? b)
    {
        bool active=state.Adapters.Contains(id);
        bool canStart=(a?.Enabled??b!.Enabled) && (b==null||b.Allow.Length==1&&(b.Expires==0||b.Expires>state.Now));
        var local=b!=null?net.Host:net.Client;
        var remote=b!=null?net.Client:net.Host;
        var opposite=a?.Share.Peer??b?.Allow.FirstOrDefault();
        var link=state.Sessions.FirstOrDefault(s=>s.Route==id&&!s.Interrupted)??state.Sessions.FirstOrDefault(s=>s.Route==id);
        var phase=!active?"待启动":link==null?(a==null?"等待对端":"等待连接"):Labels.Path(link);
        return Box("stack form",Box("row",Box("tile green",Glyph(Link2,19)),T(label,"grow strong ellipsis"),
                T(phase,link?.Interrupted==true?"small fg-amber":active?"small fg-mint":"small muted")),
            Box("stack connection-stats",Info("本机虚拟 IP",local,()=>_=CopyAsync(local)),
                net.Kind=="exit"?Info("出口范围","公网 IPv4"):a!=null&&net.Mesh&&net.Subnet!=null?null:
                    Info("对端虚拟 IP",remote,()=>_=CopyAsync(remote)),
                net.Extended?Info("组网方式",NetworkName(net.Kind)):null,
                net.Members==null?null:Info("成员互访",net.PreferMemberDirect?"优先直连，失败时转发":b!=null?"经本机转发":"经共享设备转发"),
                net.Extended?Info("链路 MTU",net.Mtu.ToString()):null,
                net.DirectedBroadcast is { } dst?Info("网段广播地址",dst,()=>_=CopyAsync(dst)):null,
                net.Dual?Info("本机 IPv6",NetworkSpec.Virtual6(state.Id,local),()=>_=CopyAsync(NetworkSpec.Virtual6(state.Id,local))):null,
                net.Dual&&opposite is { Length:64 }?Info("对端 IPv6",NetworkSpec.Virtual6(opposite,remote),()=>_=CopyAsync(NetworkSpec.Virtual6(opposite,remote))):null,
                net.SubnetCount==1?Info("授权网段",net.Subnet!):null,
                Info("对端设备",a!=null?state.NameOf(a.Share.Peer):b!.Allow.Length==1?state.NameOf(b.Allow[0]):"未授权")),
            a!=null&&net.Members!=null?MemberLinks(id,net,active):null,
            net.Routing!=null?LanScope(net,b!=null,a==null):null,
            SubnetLookup(a,net),
            b!=null&&net.Subnet!=null&&state.RoutedLans?Button("管理内网授权",()=>EditLan(b,net),Settings,disabled:busy):null,
            b!=null?Info("有效期",b.Expires==0?"不限时":Labels.LocalTime(b.Expires,"yyyy-MM-dd HH:mm")):Info("连接策略",Labels.Mode(a!.Mode)),
            active?Button(net.Mesh?"断开此连接":client.SystemVpn?"断开 VPN":"断开网卡",()=>Apply(new("networkDown"){Id=id},net.Mesh?"此连接已断开":client.SystemVpn?"已停止本机 VPN":"已停止本机网卡"),Unlink,danger:true):
                Button("检查并启动",()=>PreviewAdapter(id),Link2,true,disabled:!canStart||busy||!state.AdapterAvailable),
            net.Special?Warning(ScopeText(net.Kind,b!=null)):b!=null?Note("在这里启动后，对端可从「我的设备」找到本机，添加并启动网络。"):
                net.Subnet==null?Note("双方都启动组网后，请使用对端虚拟 IP 访问。"):null,
            OfflineButton(b),
            b!=null&&!net.Mesh?Button("管理访问权限",()=>Open(Sheet.Permit,id),ShieldCheck):null,
            b!=null&&canStart?Button("查看共享码",()=>ShowCode(id),Share2):null,
            Management(id,a?.Enabled??b!.Enabled));
    }
    private void PreviewAdapter(string id)=>_=Execute(new("networkPlan"){Id=id},r=>{
        if(r.Data.Deserialize(AgentJson.Default.AdapterRequest) is not { } next||!next.Valid()||
            next.Plan.Device!=state.Id||next.Plan.Id!=id){Error(Labels.Event("invalid_network"));return;}
        Open(Sheet.Adapter,id);adapter=next;
        if(r.Read("configTag") is {Length:>0} tag)editingTag=tag;
    });
    private Node AdapterPanel()
    {
        if(adapter is not { } launch)return Warning("请重新检查网卡设置。");
        if(launch.RequiresWindowsUpdate)return Warning(Labels.Event("windows_update_required"));
        if(launch.Plan.Network.Mesh)return FamilyApproval(launch);
        var n=launch.Plan.Network;
        bool gateway=launch.Plan.Publish&&n.Subnet!=null;
        if(NetworkRestriction(n,launch.Plan.Publish) is { } text)return Warning(text);
        bool exit=n.Kind=="exit",tap=n.Kind=="bridge";
        bool active=state.Adapters.Contains(selected);
        var peer=state.NameOf(launch.Plan.Peer);
        return Box("stack form",Info("授权对端",peer),FingerprintBox("对端公钥指纹",launch.Plan.Peer),
            n.Extended?Info("组网方式",NetworkName(n.Kind)):null,
            Info("本机地址",launch.Local+(tap?"/28":n.DirectedBroadcast!=null?"":"/32")),
            n.DirectedBroadcast is { } dst?Info("网段广播地址",dst):null,
            exit?Info("出口范围","公网 IPv4"):Info(tap?"对端地址":"对端路由",launch.Remote+(tap?"/28":"/32")),
            IPv6Details(launch.Plan),n.SubnetCount!=1?null:Info(gateway?"转发网段":"对方内网",n.Subnet!),
            SubnetReview(launch,launch.Plan),
            tap?Info("隔离网桥","awb"+launch.Plan.Id[..12]):null,
            Info("MTU",launch.Mtu.ToString()),
            n.Kind!="classic"?Warning(ScopeText(n.Kind,launch.Plan.Publish)):null,
            launch.RequiresExitUid?Field("使用出口的本地用户 UID",exitUid,"必须与设备服务的 UID 不同",v=>exitUid=v.Trim()):null,
            client.SystemVpn||n.Special?null:Note("只添加上方地址和路由，不更改系统 DNS。停用或退出后台服务后会移除网卡。"),
            exit&&client.SystemVpn?Warning("启用后 Android 会切换系统 VPN。未建立安全连接时不会启用此出口。"):
            n.Special?null:
            gateway?Warning("请确认网关已启用 IPv4 转发。只允许指定设备和目标网段。"):
                Warning(client.SystemVpn?VpnNotice:"双方可访问虚拟 IP 上的服务。系统可能请求管理员或 VPN 权限。"),
            launch.GatewayError is { } error?Warning(Labels.Event(error)):launch.Conflicts.Length!=0?null:active?Button(client.SystemVpn?"VPN 已启动":"网卡已启动",CloseSheet,Check,true):
            client.Browser?Box("stack tight",Note("浏览器不能申请系统权限。请在本机原生客户端启动，或在网关终端运行辅助命令。"),
                Button("复制网卡参数",()=>ApproveNetwork(launch,true),Copy)):
                Actions(exit?launch.Plan.Publish?"同意提供出口":"同意使用出口":tap?"同意创建网桥":"同意并启动",
                    ()=>ApproveNetwork(launch,false),disabled:editingTag!=state.ConfigTag));
    }
    private static string Quote(string part)=>"'"+part.Replace("'","'\\''")+"'";
    private async Task StartAdapter(AdapterRequest launch)
    {
        if(busy||editingTag!=state.ConfigTag||!launch.Valid()||launch.GatewayError!=null||launch.RequiresWindowsUpdate||launch.Conflicts.Length!=0)return;
        busy=true;issue=null;
        int round=++operation;
        Invalidate();
        string? failure;
        try {
            if(launch.Running.Length>0) {
                await channel.WaitAsync(lifetime.Token).ConfigureAwait(false);
                try{
                    foreach(var id in launch.Running){
                        var closed=await client.SendAsync(new("networkDown"){Id=id},lifetime.Token).ConfigureAwait(false);
                        if(!closed.Ok && closed.Error!="adapter_unavailable")throw new InvalidOperationException();
                    }
                }finally{channel.Release();}
                await Task.Delay(350,lifetime.Token).ConfigureAwait(false);
            }
            failure=await client.StartAdapterAsync(launch,lifetime.Token).ConfigureAwait(false);
        }
        catch(OperationCanceledException){failure="canceled";}
        catch(Exception){failure="adapter_unavailable";}
        Ui(()=>{
            if(operation!=round)return;
            busy=false;
            if(failure==null){Open(launch.Plan.Publish?Sheet.Service:Sheet.Access,launch.Plan.Id);_=RefreshAsync();}
            else Error(Labels.Event(failure));
        });
    }
}
