using System.Globalization;
using System.Text.Json;
using AwAUI.UI;
using static AwA.Arc.ArcIcons;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private bool keepSource, allowLanInbound;
    private string protocolPolicy="standard", protocolNumbers="";
    private LanUplink[]? lanChoices;
    private int choicePage;

    private void ResetLan()
    {
        keepSource=allowLanInbound=false;
        protocolPolicy="standard";
        protocolNumbers="";
        lanChoices=null;
        choicePage=0;
    }

    private void EditLan(Service service,NetworkSpec net)
    {
        Open(Sheet.EditLan,service.Id);
        subnet=string.Join(", ",net.Subnets());
        keepSource=net.Routing?.PreserveSource==true;
        allowLanInbound=net.Routing?.AllowInbound==true;
        protocolPolicy=net.Routing?.Protocols switch { null or "standard"=>"standard", "all"=>"all", _=>"custom" };
        protocolNumbers=protocolPolicy=="custom"?net.Routing!.Protocols!:"";
    }

    private Node EditLanSheet()
    {
        if(Published is not {Network:{Subnet:not null} network} existing)return Warning("此授权已移除。");
        void Save()
        {
            if(!TryLan(true,out var first,out var routing))return;
            _=Execute(new("updateLan"){Id=existing.Id,Subnet=first,Routing=routing,IfMatch=editingTag},_=>{
                Notify("内网授权已保存，请两端重新核对网段");
                if(existing.Enabled)PreviewAdapter(existing.Id);
                else Open(Sheet.Service,existing.Id);
            });
        }
        return Box("stack form network-form",
            Info("共享名称",existing.Name),
            Info("授权设备",existing.Allow.Length==1?state.NameOf(existing.Allow[0]):"未授权"),
            LanEditor(),
            !Simple?LanOptions():network.Routing is {PreserveSource:true}?
                Note("将保留现有高级策略。切换到高级模式可修改源地址和协议。"):null,
            Warning("修改后这条连接会断开。接收端需要刷新共享，再次添加并核对路由。"),
            Actions("保存授权",Save,disabled:busy||editingTag!=state.ConfigTag));
    }

    private Node LanEditor()
    {
        void Input(string text)
        {
            if(text.Contains("PrivateKey",StringComparison.OrdinalIgnoreCase) ||
                text.Contains("PresharedKey",StringComparison.OrdinalIgnoreCase)){
                subnet="";
                Error("请只粘贴地址列表，不要粘贴密钥或整份配置。");
                return;
            }
            subnet=text;
            Invalidate();
        }
        var list=Box("stack tight",
            Field(!Simple&&sheet==Sheet.NewNetwork&&selected=="lan"?"本机可路由的私有网段":"NAS 地址或私有网段",subnet,"例如 192.168.50.20 或 172.20.4.0/24",Input,paste:true));
        if(!state.RoutedLans)return list;
        bool valid=SubnetAddress.ParseList(subnet,out var nets)==null;
        void Set(string prefix,bool enable)
        {
            var next=enable?nets.Append(prefix):nets.Where(value=>value!=prefix);
            Input(string.Join(", ",next));
        }
        void Suggestions()
        {
            if(lanChoices!=null){lanChoices=null;Invalidate();return;}
            _=Execute(new("lanRoutes"),r=>{
                lanChoices=r.Data.Deserialize(AgentJson.Default.LanChoices)?.Routes??[];
                choicePage=0;
            });
        }
        list.Children.Add(Box("row",T(valid?$"已选择 {nets.Length} 条":"多条可用逗号或换行分隔","small muted grow"),
            LinkButton("choose-routes",lanChoices==null?"从本机路由选择":"收起可选路由",Suggestions)));
        if(valid && nets.Length>1)
        {
            foreach(string value in nets)
                list.Children.Add(Box("row permit-row",T(value,"small grow subnet-ip"),
                    IconButton("drop-"+value,X,"移除 "+value,()=>Set(value,false),"mini-btn")));
        }
        if(lanChoices is { } choices)
        {
            if(choices.Length==0)list.Children.Add(Note("未找到可选的私有路由，可直接填写目标地址。"));
            else if(!valid&&!string.IsNullOrWhiteSpace(subnet))list.Children.Add(Warning("请先修正输入的地址或清空输入框。"));
            else {
                foreach(var option in choices.Skip(choicePage*6).Take(6))
                    list.Children.Add(SwitchOption("pick-"+option.Range,option.Range,
                        option.Dev+(option.Via==null?" · 直连":" · 经 "+option.Via),nets.Contains(option.Range),on=>Set(option.Range,on)));
                if(choices.Length>6)
                    list.Children.Add(Box("row",
                        LinkButton("routes-prev","上一页",()=>{choicePage=Math.Max(0,choicePage-1);Invalidate();}),
                        Space(),T($"{choicePage+1} / {(choices.Length+5)/6}","small muted"),Space(),
                        LinkButton("routes-next","下一页",()=>{choicePage=Math.Min((choices.Length-1)/6,choicePage+1);Invalidate();})));
            }
        }
        return list;
    }

    private Node LanOptions() => Box("stack field",
        Choices("内网看到的来源",keepSource?"native":"snat",v=>{
            keepSource=v=="native";
            if(!keepSource){allowLanInbound=false;protocolPolicy="standard";}
        },("snat","网关地址"),("native","保留源 IP")),
        !keepSource?Note("自动转换为网关地址，内网通常无需添加回程路由。"):Box("stack field",
            Note("内网看到客户端的虚拟 IP。请确保目标能经本网关回到该地址，保存后可查看 /32 路由。"),
            Choices("IPv4 单播协议",protocolPolicy,v=>protocolPolicy=v,("standard","标准"),("custom","按协议号"),("all","全部")),
            protocolPolicy=="standard"?T("TCP、UDP 和 Ping，支持冲突网段别名。","small muted"):
                Warning("扩展协议需要两端更新，且不能使用虚拟网段别名。仅开放确实需要的协议。"),
            protocolPolicy=="custom"?Field("允许的协议号",protocolNumbers,"例如 1,6,17,47",v=>protocolNumbers=v):null,
            SwitchOption("lan-inbound","允许内网主动访问","允许所选网段内的主机主动连接客户端虚拟 IP。默认只允许回包。",
                allowLanInbound,v=>allowLanInbound=v)));

    private bool TryLan(bool enabled,out string? scope,out LanRouting? routing)
    {
        scope=null; routing=null;
        if(!enabled)return true;
        if(SubnetAddress.ParseList(subnet,out var nets) is { } error) {
            Error(error=="subnet_overlap"?"所填网段互相包含，请只保留需要的范围。":Labels.Event(error));
            return false;
        }
        scope=nets[0];
        if(!keepSource&&nets.Length==1)return true;
        if(!state.RoutedLans){Error(Labels.Event("routing_upgrade_required"));return false;}
        string? protocols=null;
        if(keepSource && protocolPolicy=="all")protocols="all";
        if(keepSource && protocolPolicy=="custom"){
            var numbers=new SortedSet<byte>();
            foreach(var item in protocolNumbers.Replace('，',',').Split(',',StringSplitOptions.TrimEntries)){
                if(!byte.TryParse(item,NumberStyles.None,CultureInfo.InvariantCulture,out var n) || n is 0 or 255) {
                    Error(Labels.Event("invalid_protocols"));return false;
                }
                numbers.Add(n);
            }
            if(numbers.Count>32){Error(Labels.Event("invalid_protocols"));return false;}
            protocols=string.Join(",",numbers.Select(n=>n.ToString(CultureInfo.InvariantCulture)));
        }
        routing=new(nets[1..],keepSource,protocols,keepSource&&allowLanInbound);
        return true;
    }

    private static Node LanScope(NetworkSpec net,bool gateway,bool ranges=true)
    {
        var list=Box("stack tight");
        if(ranges && net.SubnetCount>1)foreach(var prefix in net.Subnets())list.Children.Add(Info("授权网段",prefix));
        bool native=net.Routing?.PreserveSource==true;
        list.Children.Add(Info("内网看到的来源",native?net.Client:"网关地址"));
        if(native){
            list.Children.Add(Info("IPv4 单播协议",net.Routing?.Protocols switch {
                null or "standard"=>"TCP、UDP、Ping","all"=>"全部",var numbers=>numbers}));
            list.Children.Add(net.Routing?.AllowInbound==true?
                Warning("允许这些内网主机主动连接客户端的虚拟 IP。"):Note("只允许客户端发起连接。"));
            if(gateway)list.Children.Add(Note($"回程待验证。若目标的默认网关不是本机，请在上游为 {net.Client}/32 添加经本机返回的路由。"));
        }
        return list;
    }
}
