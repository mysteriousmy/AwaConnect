using System.Globalization;
using AwAUI.UI;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private string networkKind="classic", networkMtu="", exitUid="";
    private bool showNetworkOptions;

    private static string NetworkName(string kind)=>kind switch
    {
        "dual"=>"IPv4 + IPv6", "discovery"=>"双栈与发现", "bridge"=>"隔离网桥",
        "exit"=>"公网 IPv4 出口", "classic"=>"IPv4 组网", _=>"未知组网方式"
    };

    private static string ScopeText(string kind,bool publish)=>kind switch
    {
        "dual"=>"仅为获准设备各添加一条虚拟 IPv6 主机路由，保留 IPv4。不会共享物理局域网。",
        "discovery"=>"允许获准设备接收虚拟网内的 UDP 广播和限定组播，包括 mDNS 和 SSDP。应用需使用虚拟网卡。",
        "bridge"=>"两端需使用 Linux 或 OpenWrt。单独创建 TAP 和 /28 网桥，允许绑定地址的虚拟机互访。不接入物理网卡，不转发 DHCP。",
        "exit" when publish=>"允许该设备通过本机的公网 IPv4 出口上网，对外显示本机出口地址。需开启 IPv4 转发，启动时会添加受限的转发和地址转换规则。",
        "exit"=>"启动后，公网 IPv4 流量通过对端上网，对端能看到目的地址和未加密内容。内网、IPv6 和设备服务走原网络，不更改 DNS 设置。断开后恢复原出口。",
        _=>"使用虚拟 IPv4 互访，只为已授权地址添加路由。"
    };

    private Node? AdvancedNetworkOptions(bool family,bool lan)
    {
        bool link=state.MemberRouting&&family&&!lan&&permitted.Count>=2&&interconnect;
        if(Simple&&!link)return null;
        var list=Box("stack field",LinkButton("network-advanced",
            showNetworkOptions?"收起高级选项":networkKind=="classic"&&networkMtu==""?"高级选项":
                $"{NetworkName(networkKind)} · MTU {(networkMtu==""?"1420":networkMtu)}",
            ()=>{showNetworkOptions=!showNetworkOptions;Invalidate();}));
        if(!showNetworkOptions)return list;
        if(link)list.Children.Add(SwitchOption("members-direct","优先直连",
            "经本机协调打洞。成员会获知彼此的连接地址，虚拟 IP 不变。打洞失败仍经本机转发。",
            memberDirect,v=>memberDirect=v));
        if(Simple)return list;
        if(lan && state.RoutedLans)list.Children.Add(LanOptions());
        if(!lan)
        {
            void Select(string next)=>networkKind=next;
            list.Children.Add(Choices("组网方式",networkKind,Select,("classic","IPv4"),("dual","双栈"),("discovery","双栈与发现")));
            if(!family && state.GatewayAvailable)
                list.Children.Add(ChoiceRow(networkKind,Select,("bridge","隔离网桥"),("exit","公网出口")));
            var scope=ScopeText(networkKind,true);
            list.Children.Add(networkKind is "exit" or "bridge"?Warning(scope):Note(scope));
        }
        list.Children.Add(Field("MTU（选填）",networkMtu,"默认 1420，可填 1280 至 1500",v=>networkMtu=v.Trim()));
        list.Children.Add(T("自定义设置需两端均支持。旧版设备仍可使用普通共享。","small muted"));
        return list;
    }

    private bool TryOptions(bool lan,out string? kind,out int? mtu)
    {
        kind=null;mtu=null;
        if(Simple)return true;
        if(!lan && networkKind!="classic")kind=networkKind;
        if(networkMtu.Length==0)return true;
        if(!int.TryParse(networkMtu,NumberStyles.None,CultureInfo.InvariantCulture,out var value) || value is <1280 or >1500)
        {
            showNetworkOptions=true;
            Error("MTU 请输入 1280 至 1500 之间的整数，留空使用默认值");
            return false;
        }
        if(value!=1420)mtu=value;
        return true;
    }

    private string? NetworkRestriction(NetworkSpec n,bool publish)
    {
        if(n.Kind is not ("classic" or "dual" or "discovery" or "bridge" or "exit"))return "当前版本不支持这种组网方式，请先更新设备服务和界面。";
        if(n.Routing!=null&&!state.RoutedLans)return Labels.Event("routing_upgrade_required");
        if(!n.Special)return null;
        if(Simple)return "这是高级组网功能。请先在设置中切换至高级模式，再检查对端和授权范围。";
        if(!state.GatewayAvailable && !(n.Kind=="exit" && client.SystemVpn && !publish))
            return n.Kind=="exit"?"公网出口需要 Linux 或 OpenWrt 网关，客户端支持 Android 和 Linux。":
                "隔离网桥仅支持 Linux 和 OpenWrt。";
        return null;
    }

    private static Node? IPv6Details(NetworkPlan p)=>!p.Network.Dual?null:
        Box("stack tight",Info("本机 IPv6",AdapterRequest.Local6(p)),Info("对端 IPv6",AdapterRequest.Destination6(p)));

    private void ApproveNetwork(AdapterRequest request,bool copy)
    {
        if(request.GatewayError is { } reason){Error(Labels.Event(reason));return;}
        if(NetworkRestriction(request.Plan.Network,request.Plan.Publish) is { } restriction)
        {
            Error(restriction);
            return;
        }
        var args=request.Args;
        if(request.RequiresExitUid)
        {
            if(!uint.TryParse(exitUid,NumberStyles.None,CultureInfo.InvariantCulture,out var uid) || uid is 0 or uint.MaxValue)
            {
                Error("请填写使用出口的本地用户 UID，不能是 root 或设备服务所在用户");
                return;
            }
            request=request with {ExitUid=uid};
            args=[..args,"--exit-uid",uid.ToString(CultureInfo.InvariantCulture)];
        }
        if(copy)_=CopyAsync(string.Join(" ",args.Select(Quote)));
        else _=StartAdapter(request);
    }
}
