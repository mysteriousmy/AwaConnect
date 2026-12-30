using AwAUI.UI;
using static AwA.Arc.ArcIcons;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private string aliasEditor="", aliasInput="", lookupInput="";
    private bool lookupOpen;

    private void ChangeAlias(NetworkPlan plan, string prefix)
    {
        if(busy || adapter==null || editingTag!=state.ConfigTag)return;
        var id=adapter.Plan.Id;
        _=Execute(new("networkAlias"){Id=plan.Id, Alias=prefix, IfMatch=editingTag}, _=>PreviewAdapter(id));
    }

    private Node? SubnetReview(AdapterRequest launch, NetworkPlan plan)
    {
        if(plan.Publish || plan.Network.Subnet is not { } original)return null;
        bool conflict=launch.Conflicts.Contains(plan.Id);
        bool editable=state.SubnetAliases && !launch.Running.Contains(plan.Id);
        bool show=aliasEditor==plan.Id;
        string? alias=plan.Alias;
        void Toggle()
        {
            aliasEditor=show?"":plan.Id;
            aliasInput="";
            issue=null;
            Invalidate();
        }
        void Save()
        {
            var prefix=aliasInput.Trim();
            if(!prefix.Contains('/') && original.EndsWith("/32",StringComparison.Ordinal))prefix+="/32";
            if(!SubnetAddress.TryPrefix(prefix,out var range) ||
               !SubnetAddress.TryPrefix(original,out var net) || range.PrefixLength!=net.PrefixLength || prefix==original)
            {Error(Labels.Event("invalid_alias"));return;}
            ChangeAlias(plan,prefix);
        }
        return Box("stack tight",
            alias!=null?Info("本机访问网段",alias):null,
            conflict?Warning("所选网段与本机现有路由重叠。换用虚拟网段可同时访问两边的设备。"):
                alias!=null?Note(AliasExample(original,alias)):T("使用对方的内网 IP 和原端口访问。","small muted"),
            conflict&&editable?Button("自动换用虚拟网段",()=>ChangeAlias(plan,"next"),RefreshCw,true,disabled:busy):null,
            editable?LinkButton("alias-edit-"+plan.Id,show?"收起网段设置":alias!=null||conflict?"设置访问网段":"改用虚拟网段",Toggle):null,
            !editable||!show?null:Box("stack form",
                Note("只影响这台设备。自选网段需与原网段大小相同，且不能与已有路由重叠。"),
                Button(alias==null?"自动选择虚拟网段":"换一个虚拟网段",()=>ChangeAlias(plan,"next"),RefreshCw,disabled:busy),
                Field("自选虚拟网段",aliasInput,"例如 "+SuggestedPrefix(original,alias),v=>aliasInput=v,submit:Save),
                Button("使用此网段",Save,Check,disabled:busy),
                alias!=null?LinkButton("alias-off-"+plan.Id,"恢复原内网地址",()=>ChangeAlias(plan,"off")):null));
    }

    private static string SuggestedPrefix(string original,string? current)
    {
        int dot=original.IndexOf('.',original.IndexOf('.')+1);
        foreach(var block in new[]{"10.240","10.241","10.242"})
        {
            var candidate=block+original[dot..];
            if(candidate!=original && candidate!=current)return candidate;
        }
        return original;
    }

    private static string AliasExample(string original,string alias)
    {
        string target=SubnetAddress.Example(original);
        var mapped=SubnetAddress.LocalIp(original,alias,target);
        if(mapped==null)return "请核对本机访问网段。";
        return original.EndsWith("/32",StringComparison.Ordinal)?
            $"用 {mapped} 访问对方的 {target}，端口不变。":
            $"示例　{target} → {mapped}，端口不变。";
    }

    // A live lookup can grow by a digit on each keystroke. Give the result
    // the rest of the row so that the previous width never hides a host digit.
    private Node SubnetValue(string label, string address) =>
        Box("row info-line",T(label,"muted small"),T(address,"small light grow subnet-ip"),
            IconButton("copy-"+label,Copy,"复制"+label,()=>_=CopyAsync(address),"mini-btn"));

    private Node? SubnetLookup(Access? access, NetworkSpec net)
    {
        if(access==null || net.Subnet is not { } original)return null;
        if(access.Alias is not { } alias)
            return Note("用对方的内网 IP 和原端口访问。如与本地网络重叠，可在启动前改用虚拟网段。");
        bool single=original.EndsWith("/32",StringComparison.Ordinal);
        var address=SubnetAddress.Display(alias);
        var value=lookupInput.Trim();
        var mapped=lookupOpen?SubnetAddress.LocalIp(original,alias,value):null;
        return Box("stack connection-stats",
            SubnetValue(single?"本机访问 IP":"本机访问网段",address),
            T(AliasExample(original,alias),"small muted"),
            single?null:LinkButton("alias-lookup",lookupOpen?"收起查询":"查询虚拟 IP",()=>{lookupOpen=!lookupOpen;Invalidate();}),
            !lookupOpen||single?null:Box("stack tight",
                Field("对方内网 IP",lookupInput,SubnetAddress.Example(original),v=>{lookupInput=v;Invalidate();}),
                mapped!=null?SubnetValue("使用此 IP 访问",mapped):
                T(value.Length==0?"只做地址换算，不会探测主机。":"请填写授权网段内的主机 IP。","small muted")));
    }
}
