using AwAUI.UI;
using static AwA.Arc.ArcIcons;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private string imageTitle="",imageNote="",scannedCenter="",scannedInstance="";
    private bool LocalCodeOnly => sheet==Sheet.CodeImage && pairExpires>0;
    private bool CanShowLogin => state.AutoPair && state.Online && state.Account is {Pending:false} && state.Center!=null;

    private void ShowLoginCard()
    {
        if(!CanShowLogin)return;
        _=Execute(new("loginCard"),r=>ShowQr("添加设备二维码",r.Read("card"),
            "让新设备用首页扫一扫。内含中心名片和设备账号，不含密码。登录后仍需确认加入。"));
    }

    private void ShowQr(string title,string text,string note,long until=0)
    {
        if(busy)return;
        Open(Sheet.CodeImage);
        imageTitle=title;
        imageNote=note;
        pairExpires=until;
        _=PrepareCodeAsync(text,inputVersion,imageOnly:true);
    }

    private Node CodeImageForm()
    {
        if(pairZoom && pairPreview!=null)return Box("stack form pair-form",PairGraphic(pairPreview));
        return Box("stack form pair-form",
            pairPreview!=null && pairCode!=null ? PairPanel(pairCode,pairPreview) :
                issue==null?T("正在生成二维码…","small muted"):null,
            LocalCodeOnly?Info("有效至",Labels.LocalTime(pairExpires,"HH:mm:ss")):null,
            Note(imageNote));
    }

    private void ScanAny()
    {
        if(busy || pairReading)return;
        Open(Sheet.Scan);
        if(client.CanScanPair)_=ReadCodeAsync(ReadFrom.Camera,ScanKind.Any);
    }

    private Node ScanForm()=>pairReading?Box("stack form",Note("正在识别二维码…"),Button("取消",CloseSheet)):
        Box("stack form pair-form",
            T("识别设备配对、中心登录、邀请、共享服务、辅助节点和设备核验码。","paragraph"),
            client.CanScanPair?Button("扫一扫",()=>_=ReadCodeAsync(ReadFrom.Camera,ScanKind.Any),Camera,true):null,
            Option("scan-image",PairIcon,client.CanScanPair?"从相册识别":"从图片识别二维码",
                "选择 PNG 或 JPG 图片，最大 8 MiB。",()=>_=ReadCodeAsync(ReadFrom.Picture,ScanKind.Any)),
            ImageClipboard?Option("scan-clipboard",ClipboardPaste,"粘贴二维码截图","仅在本机读取图片。",
                ()=>_=ReadCodeAsync(ReadFrom.Clipboard,ScanKind.Any)):null,
            Note("扫码后先核对内容。不会自动登录、授权或开启共享。"));

    private Node ScanTools(ScanKind kind)
    {
        if(pairReading)return T("正在识别二维码…","small muted");
        return Box("row qr-actions",
            client.CanScanPair?LinkButton("scan-camera","扫一扫",()=>_=ReadCodeAsync(ReadFrom.Camera,kind),Camera):null,
            Platform.Files.IsSupported?LinkButton("scan-picture",client.CanScanPair?"从相册识别":"识别二维码图片",
                ()=>_=ReadCodeAsync(ReadFrom.Picture,kind),PairIcon):null,
            ImageClipboard?LinkButton("scan-paste","粘贴截图",()=>_=ReadCodeAsync(ReadFrom.Clipboard,kind),ClipboardPaste):null);
    }

    private void RouteScan(string text,ScanKind expected)
    {
        ScanPayload code;
        try { code=ScanPayload.Read(text); }
        catch(Exception e) when(e is FormatException or ArgumentException or InvalidDataException)
        {Error("没有识别到有效的 AwaConnect 内容，请检查二维码。");return;}
        if(expected!=ScanKind.Any && expected!=code.Kind)
        {Error("二维码类型与当前操作不符。请使用首页右上角的扫码入口。");return;}
        if(code.Center.Length>0 && code.Center!=state.Center?.Fingerprint)
        {Error("二维码来自其他中心，无法在当前网络使用。");return;}
        switch(code.Kind)
        {
            case ScanKind.Pair:
                if(sheet!=Sheet.PairInput)Open(Sheet.PairInput);
                InspectPairText(code.Value);
                break;
            case ScanKind.Center:
                if(sheet==Sheet.Relocate)
                {
                    ReadRelocation(code);
                    break;
                }
                goto case ScanKind.Invitation;
            case ScanKind.Invitation:
                if(state.Independent || state.Center!=null && state.Account is not {Pending:true})
                {Error("请在尚未加入中心的设备上使用此二维码。");return;}
                if(code.Kind==ScanKind.Invitation) {
                    Open(Sheet.Join);input=code.Value;PreviewInvite();
                } else ReadCenter(code);
                break;
            case ScanKind.Share:
                if(!Joined){Error("请先与发布设备配对或加入同一中心。");return;}
                if(sheet==Sheet.Edit) {
                    var share=Imported?.Share;
                    if(share==null || !code.Value.StartsWith("awa1.",StringComparison.Ordinal))
                    {Error("请选择此映射的单项共享码。");return;}
                    try {
                        var updated=Share.Preview(code.Value);
                        if(updated.Instance!=share.Instance || updated.Peer!=share.Peer || updated.Mapping!=share.Mapping)
                        {Error("共享码不属于当前映射。");return;}
                        input=code.Value;Invalidate();
                    } catch(Exception e) when(e is FormatException or System.Text.Json.JsonException or ArgumentException)
                    {Error(Labels.Event("invalid_share"));}
                } else {
                    Open(Sheet.Attach);input=code.Value;PreviewShare();
                }
                break;
            case ScanKind.Helper:
                if(state.Personal.Helper!=null)
                {Error("已配置辅助节点。如需更换，请先在独立寻址中移除。");return;}
                if(sheet!=Sheet.Assistant)Open(Sheet.Assistant);
                input=code.Value;CheckHelperCard();
                break;
            case ScanKind.Transfer:
                if(code.Device!=state.Id || !state.Online || state.Account!=null || !state.Personal.Extended)
                {Error("迁入码不适用于本机，或本机尚未连接中心。");return;}
                Open(Sheet.Transfer);input=code.Value;Invalidate();
                break;
            case ScanKind.Approval:
                if(state.Account is not {Manager:true} manager ||
                   !manager.Requests.Any(p=>p.Id==code.Device && p.Expires>state.Now) ||
                   sheet==Sheet.Review && selected!=code.Device)
                {Error("没有匹配的设备申请，请核对申请设备和有效期。");return;}
                Open(Sheet.Review,code.Device);input=code.Value;Invalidate();
                break;
            case ScanKind.Verification:
                var peer=state.Devices.FirstOrDefault(p=>p.Id==code.Device && p.Approved);
                if(!state.Online || peer==null || sheet==Sheet.VerifyPeer && selected!=code.Device)
                {Error("此二维码与待核验设备的完整指纹不一致。");return;}
                Open(peer.Trusted?Sheet.Device:Sheet.VerifyPeer,peer.Id);
                verified=true;
                Notify("设备与中心的完整指纹均匹配");
                break;
        }
    }

    private void ReadRelocation(ScanPayload code)
    {
        verified=false;
        input="";
        if(!code.Value.StartsWith("awacenter1.",StringComparison.Ordinal))
        {Error("请扫描包含实例指纹的中心名片。");return;}
        _=Execute(new("center"){Center=code.Value},r=>{
            if(r.Read("instance")!=selected || selected!=state.Center?.Fingerprint)
            {Error("该名片的实例指纹与当前中心不符。");return;}
            input=r.Read("endpoint");
            Notify("实例指纹匹配，请核对新地址");
        });
    }

    private void ReadCenter(ScanPayload code)
    {
        // Forget previously entered secrets. A QR cannot redirect a password
        // that was typed for a different server or silently initiate a login.
        Open(Sheet.AccountLogin);
        if(!code.Value.StartsWith("awacenter1.",StringComparison.Ordinal))
        {
            input=code.Value;
            Notify("请核对中心网址后再输入密码");
            return;
        }
        // The agent verifies an embedded card locally without resolving DNS.
        _=Execute(new("center"){Center=code.Value},r=>{
            input=r.Read("center");scannedCenter=r.Read("endpoint");scannedInstance=r.Read("instance");
            if(code.Account.Length>0)accountName=code.Account;
        });
    }
}
