using AwAUI.UI;
using static AwA.Arc.ArcIcons;
using Arc = AwA.Arc;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private string displayedIdentity="";
    private string? awaitingNetwork;
    private double changeDeadline;
    private bool CanManageProfiles => !client.Browser && state.NetworkKind is "center" or "independent"
        && WireFormat.IsHex(state.Id,64) && WireFormat.IsHex(state.ConfigTag,32);

    private string PairStatus => state.PairExchange?.Phase switch
    {
        "listening"=>"等待扫码",
        "incoming"=>"待确认配对",
        "sending"=>"正在尝试直连",
        "delivering"=>"正在发送请求",
        "invalid"=>"对方身份校验失败",
        "lost"=>"配对确认中断",
        "waiting"=>"等待对方确认",
        "declined"=>"配对请求已拒绝",
        "unreachable"=>"请求未送达",
        "accepted"=>"正在保存配对",
        "saveFailed"=>"配对尚未保存",
        _=>state.Personal.Inviting?"等待导入应答":"等待独立配对"
    };
    private string StatusLabel => state.Independent && state.Phase=="unpaired"
        ? PairStatus
        : state.Independent && state.Phase=="paired" && state.Devices.Any(p=>state.LinkTo(p).Connected)
            ? "独立配对 · 已连接" : Labels.Phase(state.Phase);

    private void SwitchNetwork()
    {
        if(busy || !CanManageProfiles)return;
        Open(Sheet.SwitchNetwork,state.Id);
        target=state.Independent?"center":"independent";
    }

    private void StartPairing()
    {
        if(busy)return;
        if(!state.Independent && (state.Center!=null || state.NetworkSeparated))
        {
            if(CanManageProfiles)SwitchNetwork();
            else Notify(client.Browser?"请在本机客户端切换网络":"请先更新并重启设备服务",true);
            return;
        }
        if(state.Personal.Pair&&!state.MultiPair)
        {
            Notify("请更新并重启本机设备服务后添加设备，原配对会保留。",true);
            return;
        }
        Open(Sheet.PairStart);
    }

    private Node ProfileSetting()=>Box("row setting-row",
        Box("stack grow tight",T("当前网络","strong"),
            T(state.Independent?"独立配对 · 不依赖中心":"中心网络 · 可切换到独立配对","small muted")),
        Button("切换网络",SwitchNetwork,Link2,disabled:busy));

    private Node NetworkSwitchForm()
    {
        bool pairing=target=="independent";
        return Box("stack form",
            Info("当前网络",pairing?"中心网络":"独立配对"),
            Info("切换到",pairing?"独立配对":"中心网络"),
            T(pairing?"扫码或使用 .awapair 文件配对，无需登录中心。切回时可继续使用原来的中心身份和共享。":
                "保留独立身份和共享设置。再次切到独立配对时，可以继续使用有效的配对。","paragraph"),
            Note("两套网络分别保存密钥、信任和共享规则。一次只运行一套网络。"),
            Warning($"切换将断开当前网络的连接并关闭 Web 控制台。当前有 {state.Sessions.Length} 条连接。"),
            Actions(pairing?"切换到独立配对":"切换到中心网络",()=>ChangeProfile(false)));
    }

    private Node DeviceResetForm()
    {
        return Box("stack form",
            Info("本机设备",state.Name),
            Warning("重置后无法撤销。两套网络的本机身份、设备密钥、信任、离线授权、共享、映射和连接记录都会清除。"),
            T("所有连接和 Web 控制台将关闭。本机会生成全新身份，回到首次使用页面。","paragraph"),
            T("中心登记、其他设备和单独保存的备份、导出文件会保留。如需撤销旧身份，请在中心管理页操作。","small muted"),
            Field("输入 RESET 确认重置",input,"RESET",v=>{input=v;Invalidate();},true),
            Actions("清除并重置",()=>ChangeProfile(true),danger:true,disabled:input!="RESET"));
    }

    private void ChangeProfile(bool reset)
    {
        if(busy || !CanManageProfiles || reset && input!="RESET")return;
        if(state.Id!=selected || state.ConfigTag!=editingTag){Error(Labels.Event("config_changed"));return;}
        var network=reset?null:target;
        _=Execute(new(reset?"reset":"switchNetwork"){Network=network,Fingerprint=selected,IfMatch=editingTag},_=>{
            // Receiving the acknowledgement only means the service accepted
            // the operation. Wait for the fresh IPC identity before reporting it.
            busy=true;
            awaitingNetwork=network??"reset";
            changeDeadline=clock.Elapsed.TotalSeconds+15;
        });
    }

    // Also handles another local window changing the active profile. Never
    // keep a draft, traffic history or a pending action across identities.
    private bool HandleIdentityChange(Snapshot? snapshot)
    {
        if(awaitingNetwork!=null && (snapshot==null || snapshot.Id==displayedIdentity))
        {
            if(clock.Elapsed.TotalSeconds<changeDeadline)return true;
            awaitingNetwork=null;
            CloseSheet();
            Notify("暂时无法确认操作结果，请检查本机服务和设备身份",true);
        }
        if(snapshot==null || snapshot.Id.Length==0)return false;
        string previous=displayedIdentity;
        displayedIdentity=snapshot.Id;
        if(previous.Length==0 || previous==snapshot.Id)return false;
        var expected=awaitingNetwork;
        awaitingNetwork=null;
        CloseSheet();
        filter=0;
        pathFilter="";
        shownSessions=20;
        art.ClearTraffic();
        view=View.Overview;
        if(expected=="reset" && !snapshot.NetworkSeparated && snapshot.Phase=="unpaired")
        {
            reduced=false;
            Arc.ArcTheme.Apply(theme=>theme.Motion(Arc.ArcMotionLevel.Full));
            Notify("本机数据已重置，已生成新的设备身份");
        }
        else Notify(snapshot.Independent?"已切换到独立配对":snapshot.NetworkSeparated||snapshot.Center!=null?"已切换到中心网络":"本机身份已更新");
        return false;
    }
}
