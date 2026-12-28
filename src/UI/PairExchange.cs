using AwAUI.UI;
using static AwA.Arc.ArcIcons;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private string exchangeTicket="", originalOfferHash="";
    private bool manualReply,preferReply;
    private PairExchange? LiveExchange => exchangeTicket.Length>0 && state.PairExchange is { } current &&
        current.Ticket==exchangeTicket ? current : null;
    private PairExchange? IncomingPair => pairType=="offer" && LiveExchange is {Phase:"incoming", Fingerprint:{Length:64}} request
        ? request : null;

    private void ClearExchange()
    {
        if(exchangeTicket.Length>0 && !lifetime.IsCancellationRequested)
            _=client.SendAsync(new("pairCancel"){Ticket=exchangeTicket},lifetime.Token);
        exchangeTicket=originalOfferHash="";
        manualReply=preferReply=false;
    }

    private void UpdateExchange(Snapshot previous)
    {
        if(exchangeTicket.Length==0 || busy)return;
        if(state.MultiPair ? state.PairedTicket==exchangeTicket : state.Personal.Pair && state.Phase=="paired")
        {
            exchangeTicket="";
            CloseSheet();
            Notify("配对成功，可以选择共享内容");
            return;
        }
        if(state.PairExchange==previous.PairExchange)return;
        if(IncomingPair!=null)pairZoom=false;
        if(LiveExchange==null && state.Now<pairExpires && previous.PairExchange?.Ticket==exchangeTicket)
        {
            exchangeTicket="";
            CloseSheet();
            Notify("配对请求已结束，请重新发起",true);
            return;
        }
        Invalidate();
    }

    private Node RequestPairForm()=>Box("stack form pair-form",
        Info("邀请设备",name),Info("配对有效至",Labels.LocalTime(loginUntil,"yyyy-MM-dd HH:mm")),
        FingerprintBox("邀请指纹",fingerprint),
        T("确认邀请来自这台设备后再发送。对方会收到本机名称、公钥和连接地址。配对不会自动共享应用。","paragraph"),
        OptionalAddress(),
        Button("发送配对请求",()=>SendPairRequest(report,fingerprint),Link2,true,disabled:busy),
        LinkButton("manual-reply","手动生成应答二维码或文件",()=>{manualReply=true;verified=false;Invalidate();}));

    private void SendPairRequest(string offer,string hash)
    {
        var address=pairAddress;
        _=Execute(new("pairSend"){Document=offer,Fingerprint=hash,Fixed=FixedEntries()},reply=>{
            exchangeTicket="";
            Open(Sheet.PairSending);
            report=offer;originalOfferHash=hash;pairAddress=address;
            exchangeTicket=reply.Read("ticket");fingerprint=reply.Read("fingerprint");
            name=reply.Read("name");pairExpires=reply.Data.GetProperty("expires").GetInt64();
        });
    }

    private Node MatchCode(string hash)
    {
        var code=hash.Length==64 ? hash[..4].ToUpperInvariant()+"  "+hash[4..8].ToUpperInvariant() : "—";
        return Box("match-code stack",T("配对码","small muted"),T(code,"pairing-code"),T("两台设备应显示同一组字符","small muted"));
    }

    private Node ApprovePairForm(PairExchange incoming)
    {
        string hash=incoming.Fingerprint!;
        return Box("stack form pair-form",Info("请求设备",incoming.Name??""),
            MatchCode(hash),
            FingerprintBox("应答指纹",hash),
            Note("请核对另一台设备上的配对码。只确认你发起的请求。配对后仍需单独选择共享内容。"),
            Actions("核对一致，确认配对",()=>_=Execute(new("pairFinish"){Ticket=incoming.Ticket,Fingerprint=hash},ShowDocument),
                back:"拒绝",goBack:()=>_=Execute(new("pairCancel"){Ticket=incoming.Ticket,Reject=true},_=>{
                    exchangeTicket="";
                    CloseSheet();
                    Notify("已拒绝，邀请已失效");
                })));
    }

    private Node PairSendingForm()
    {
        var phase=LiveExchange?.Phase??"sending";
        var form=Box("stack form pair-form",Info("邀请设备",name));
        switch(phase)
        {
            case "sending":
                var pending=LiveExchange;
                form.Children.Add(ConnectionProgress("正在打洞，尝试直连",pending?.Round??1,
                    pending is { Round:>0 } ? pending.Remaining : ConnectSeconds));
                form.Children.Add(T("请让对方保持邀请页面打开。网络切换时会自动重试，无需重复扫码。","paragraph"));
                form.Children.Add(Button("取消请求",CloseSheet,disabled:busy));
                break;
            case "delivering":
                form.Children.Add(Note("已建立加密连接，正在发送配对请求。"));
                form.Children.Add(Button("取消请求",CloseSheet,disabled:busy));
                break;
            case "invalid":
                form.Children.Add(Warning("对方身份或配对信息校验失败，已停止连接。请核实设备并重新生成邀请。"));
                form.Children.Add(Button("知道了",CloseSheet));
                break;
            case "lost":
                form.Children.Add(Warning("对方已收到请求，但连接在确认结果返回前中断。请先检查对方的配对状态，双方均未配对时可重新生成邀请。"));
                form.Children.Add(Button("知道了",CloseSheet));
                break;
            case "declined":
                form.Children.Add(Warning("对方已拒绝或取消请求，未建立配对。请使用新的邀请。"));
                form.Children.Add(Button("知道了",CloseSheet));
                break;
            case "unreachable":
                form.Children.Add(Warning("未收到回复。请确认邀请页仍打开，双方能互访。访客 Wi-Fi 或 AP 隔离可能阻止发现。换网后请用新邀请。"));
                form.Children.Add(Button("重新发送请求",()=>SendPairRequest(report,originalOfferHash),RefreshCw,true,disabled:busy));
                form.Children.Add(T("旧版设备或网络不通时，可先在本机接受邀请，再将应答交给对方。","small muted"));
                form.Children.Add(Button("改用二维码或文件",()=>_=Execute(new("pairFinish"){
                    Ticket=exchangeTicket,Fingerprint=fingerprint,Manual=true},ShowDocument),PairIcon,disabled:busy));
                break;
            case "saveFailed":
                form.Children.Add(Warning("对方已确认，本机还未保存。请在邀请到期前重试。"));
                form.Children.Add(Button("重试保存",()=>_=Execute(new("pairFinish"){
                    Ticket=exchangeTicket,Fingerprint=fingerprint},ShowDocument),RefreshCw,true,disabled:busy));
                break;
            default:
                form.Children.Add(MatchCode(fingerprint));
                form.Children.Add(FingerprintBox("应答指纹",fingerprint));
                form.Children.Add(Note(phase switch{
                    "waiting"=>"对方已收到请求。请核对两台设备上的配对码，在邀请设备上确认。",
                    "accepted"=>"对方已确认，正在保存配对。",
                    _=>"正在加密发送请求，无需传送应答文件。"
                }));
                if(phase!="accepted")form.Children.Add(Button("取消请求",CloseSheet,disabled:busy));
                break;
        }
        return form;
    }
}
