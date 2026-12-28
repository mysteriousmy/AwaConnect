using System.Net;
using System.Net.Sockets;
using AwAUI.UI;
using static AwA.Arc.ArcIcons;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    internal static string ProbeStatus(Ipv4Discovery ipv4)=>ipv4.State switch {
        "off"=>"未开启",
        "unpaired"=>"配对后自动探测",
        "transport"=>"当前连接方式已暂停探测",
        "ready"=>"已获取公网地址",
        "unreachable"=>"探测服务未响应",
        "private"=>"仅探测到内网地址",
        "dns"=>"无法解析公网探测地址",
        "unavailable"=>"未监听 IPv4",
        _=>"正在探测…"
    };

    internal static string CandidateStatus(string? source)=>source switch {
        "helper"=>"来自辅助节点",
        "verified"=>"曾验证可达",
        "candidate"=>"待验证",
        "checking"=>"正在验证…",
        _=>"暂无公网 IPv4"
    };

    private void SaveDiscovery()
    {
        // Older services understand manual STUN only. A blank custom endpoint
        // must never redirect probes to a third party.
        bool supported=state.Nat?.Ipv4!=null;
        bool custom=!supported || probeChoice=="custom";
        string address=custom?stunAddress.Trim():"";
        bool automatic=supported && (custom?autoCustom:probeChoice=="cloudflare");
        if(supported && custom && address.Length==0)
        {
            Error("请填写自建 STUN 地址，或选择关闭。");
            return;
        }
        if(address.Length>0)
        {
            if(!IPEndPoint.TryParse(address,out var addr) || addr.Port<1024){
                Error("请输入探测服务器的 IP 和端口，例如 203.0.113.5:3478");return;
            }
            if((detectNat || automatic) && addr.AddressFamily!=AddressFamily.InterNetwork){
                Error("自动探测和 NAT 检测需要 IPv4 地址。仅手动使用 IPv6 时请关闭这两项。");return;
            }
            address=addr.ToString();
        }
        var update=new Request("paths"){
            Stun=address.Length==0?"off":address,
            AutoIpv4=supported?(automatic?probeChoice:"off"):null,
            NatCheck=state.Nat==null?null:address.Length!=0 && detectNat,
            IfMatch=editingTag
        };
        Apply(update,automatic?"已开启自动探测，另一台设备也需要开启":address.Length>0?"已保存自建探测服务":"已关闭 STUN 探测");
    }

    private Node DiscoveryOptions()
    {
        var ipv4=state.Nat?.Ipv4;
        bool custom=ipv4==null || probeChoice=="custom";
        bool automatic=ipv4!=null && (custom?autoCustom:probeChoice=="cloudflare");
        bool relay=state.Mode=="relay";
        var options=Box("stack app-offer",T("公网 IPv4 探测","strong"),
            ipv4!=null?ChoiceRow(probeChoice,v=>probeChoice=v,("off","停用"),("cloudflare","自动"),("custom","自建")):null);
        if(custom)
        {
            options.Children.Add(Field("自建 STUN",stunAddress,ipv4!=null?"IP:端口":"IP:端口，留空停用",v=>stunAddress=v,submit:SaveDiscovery));
            if(ipv4!=null)options.Children.Add(SwitchOption("custom-auto","自动探测 IPv4","关闭后仅在生成配对码、地址码或文件时使用。",autoCustom,v=>autoCustom=v));
            if(state.Nat!=null)options.Children.Add(SwitchOption("nat-check","检测 NAT 类型","每 30 分钟访问自建服务及其备用地址，需支持 RFC 5780。",detectNat,v=>detectNat=v));
        }
        else if(automatic)
            options.Children.Add(T("使用 Cloudflare STUN。该服务能看到公网 IP 和 UDP 端口，不接收应用数据。","small muted"));
        else options.Children.Add(T("两端选择「自动」，可在 IPv6 或局域网直连时提前验证备用 IPv4 地址。","small muted"));

        if(automatic)
        {
            if(relay || state.Personal.Transport=="relay")
                options.Children.Add(Warning("当前仅使用中继，自动探测已暂停。"));
            else if(state.Personal.Transport=="tcp")
                options.Children.Add(T("仅 TCP 直连时暂停周期性 UDP 探测。","small muted"));
            else options.Children.Add(T("两端开启后，交换配对码时会尝试多个实测地址。已配对设备可通过现有 QUIC 连接更新地址。","small muted"));
            if(custom && !relay && ipv4?.TcpObservation==true && state.Personal is {Transport:"tcp" or "auto",Tcp:true,Punch:true,Helper:null})
                options.Children.Add(T("配对时也会向同一自建服务尝试一次 TCP 探测。服务需支持同端口的 TCP STUN。","small muted"));
        }
        if(ipv4!=null && ipv4.Provider!="off")
            options.Children.Add(Info(ipv4.Provider=="custom"?"自建服务":"Cloudflare",ProbeStatus(ipv4)));
        if(state.Personal.Stun!=null && !custom)
            options.Children.Add(Warning("保存后会移除原有自建 STUN 地址并关闭 NAT 类型检测。"));
        if(ipv4==null || probeChoice!="off" || state.Personal.Stun!=null || ipv4.Provider!="off")
            options.Children.Add(Button("保存探测设置",SaveDiscovery,ShieldCheck,primary:true,disabled:busy || automatic && relay));
        return options;
    }

    // Shell input is rebuilt from a canonical numeric address and full public
    // IDs. Never interpolate a peer name, unparsed text or a private key.
    internal static string? HelperCommand(string address,string local,IEnumerable<string> peers)
    {
        string text=address.Trim();
        if(!IPAddress.TryParse(text,out var ip) || ip.AddressFamily!=AddressFamily.InterNetwork ||
            ip.ToString()!=text || IPAddress.IsLoopback(ip) || ip.GetAddressBytes() is
                [0 or 10 or >=224,_,_,_] or [100,>=64 and <=127,_,_] or [169,254,_,_] or [172,>=16 and <=31,_,_]
                or [192,168,_,_] or [198,18 or 19,_,_] or [_,_,_,0 or 255])return null;
        var ids=peers.Prepend(local).Distinct(StringComparer.Ordinal).ToArray();
        if(ids.Length is <2 or >64 || ids.Any(id=>!WireFormat.IsHex(id,64)))return null;
        return $"./awaconnect --data ./awa-helper helper --listen 0.0.0.0:7460 --endpoint {ip}:7460 --allow {string.Join(',',ids)} --qr";
    }

    private Node HelperSetupForm()
    {
        void CopyCommand()
        {
            if(!state.Personal.Pair || state.ConfigTag!=editingTag ||
                permitted.Any(id=>!state.Devices.Any(d=>d.Id==id && d.Trusted && !state.PairExpired(d))))
            {
                Error("配对信息已变化，请重新选择设备。");
                return;
            }
            if(permitted.Count is <1 or >63){Error("请勾选 1 到 63 台已配对设备。");return;}
            var command=HelperCommand(target,state.Id,permitted);
            if(command==null){Error("请填写有效的公网 IPv4 地址，无需端口。");return;}
            _=CopyAsync(command);
        }
        return Box("stack form",
            Note("用一台有公网 IPv4 的 Linux 主机，帮助已配对设备在换网后找到彼此。无需中心账号，默认不转发应用数据。"),
            Field("服务器公网 IPv4",target,"例如 203.0.113.5",v=>target=v,true,submit:CopyCommand),
            AllowList(helper:true),
            T("本机自动加入。命令包含服务器地址和所选设备的公开 ID，请在可信主机上使用。","small muted"),
            Button("复制部署命令",CopyCommand,Copy,primary:true),
            T("1. 在服务器放入 awaconnect 程序，放行 TCP 和 UDP 的 7460 端口。","small muted"),
            T("2. 在程序目录运行命令并保持进程运行。再次启动时沿用原目录。","small muted"),
            T("3. 两端扫描同一张名片或粘贴名片，核对节点指纹后连接。","small muted"),
            LinkButton("back-assistant","返回独立寻址",()=>Open(Sheet.Assistant)));
    }

    private bool ShowDiscovery(string id)=>state.Independent && state.Nat?.Ipv4?.Peers.ContainsKey(id)==true
        && state.Mode!="relay" && state.Personal.Transport is not ("tcp" or "relay");

    private Node DiscoveryDetails(string id,bool failed)
    {
        var ipv4=state.Nat!.Ipv4!;
        string? source=ipv4.Peers.GetValueOrDefault(id);
        var helper=state.Personal.Helper;
        string own=state.Personal.MappedUdp?"路由器已映射":helper?.ObservedIpv4==true?"节点已探测":ProbeStatus(ipv4);
        var box=Box("stack app-offer",T("IPv4 直连","strong"),
            Info("本机探测",own),Info("对端地址",CandidateStatus(source)));
        if(state.Personal.Mapping.Any(m=>m.Error=="upstream_nat") && !state.Personal.MappedUdp)
            box.Children.Add(T("路由器外面还有一层地址转换，仅在家用路由器上开端口可能不够。","small muted"));
        if(failed || source=="missing")
        {
            string advice=helper switch {
                {Connected:false}=>"辅助节点未连接，请检查节点是否在线。",
                {Connected:true} when source=="missing"=>"请检查两端是否使用同一辅助节点、均在允许列表内，以及节点 UDP 端口是否可达。",
                _ when source=="missing" && ipv4.State is "unreachable" or "dns" or "private"=>"本机未获取公网地址。可更换探测服务，或在两端添加同一辅助节点。",
                _ when source=="missing"=>"还能直连时，在两端开启自动探测。已失联时可交换地址码，或添加同一辅助节点。无需重新配对。",
                _=>"公网地址可能已变化，或当前网络限制了 UDP 直连。可先更新地址，或通过辅助节点协调打洞。"
            };
            box.Children.Add(T(advice,"small muted"));
            box.Children.Add(LinkButton("update-peer-ip","更新连接地址",()=>Open(Sheet.AddressUpdate,id)));
        }
        if(failed)box.Children.Add(LinkButton("fix-discovery","独立寻址设置",()=>Open(Sheet.Assistant)));
        return box;
    }
}
