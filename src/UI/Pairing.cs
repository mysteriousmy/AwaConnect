using System.Globalization;
using System.Text;
using System.Text.Json;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using ZXing.Common;
using static AwA.Arc.ArcIcons;
using Arc = AwA.Arc;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private enum ReadFrom { Camera, Picture, Clipboard }
    private static readonly SvgDocument PairIcon = SvgDocument.Parse("""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linejoin="round">
          <path d="M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 13v4h4v4h4 M18 14h3v2 M14 20v2"/>
          <path d="M5.5 6.5h2 M16.5 6.5h2 M5.5 17.5h2"/>
        </svg>
        """);
    private string pairType="", pairId="", pairAddress="";
    private long pairExpires;
    private bool? includesPublicIpv4,includesPublicIpv6;
    private BitMatrix? pairCode;
    private Bitmap? pairPreview;
    private bool pairFile, pairZoom, pairReading, showFixed;
    private (double Width,double Height) qrViewport;
    private bool PairWide=>sheet==Sheet.PairResult && IncomingPair==null && !pairFile && !pairZoom && pairPreview!=null && qrViewport.Width>=875;
    private CancellationTokenSource? pairRead;
    private string PairKind => sheet==Sheet.CodeImage ? imageTitle :
        pairType switch { "offer"=>"邀请", "reply"=>"应答", _=>"地址" };
    private string PairTitle => IncomingPair!=null?"确认配对":PairKind+(pairFile?"文件":"二维码");
    private bool ImageClipboard => (Platform.Clipboard.SupportedFormats & (ClipboardFormats.Image | ClipboardFormats.Custom)) != 0;
    private bool NativeImageClipboard => (Platform.Clipboard.SupportedFormats & ClipboardFormats.Image) != 0;

    private void ResetPairFields()
    {
        ClearExchange();
        imageTitle=imageNote=scannedCenter=scannedInstance="";
        pairRead?.Cancel();
        pairRead?.Dispose();
        pairRead=null;
        pairType=pairId=pairAddress="";
        pairExpires=0;
        includesPublicIpv4=includesPublicIpv6=null;
        pairCode=null;
        // A retained display list can still be using the last preview bitmap.
        pairPreview=null;
        pairZoom=pairReading=pairFile=showFixed=false;
    }

    private Node PairImportOption(string id)=>Option(id,PairIcon,"导入邀请或应答",
        client.CanScanPair?"扫一扫、从相册选择二维码，或导入文件。":
        ImageClipboard?"粘贴二维码截图、选择图片或打开配对文件。":"选择二维码图片或打开配对文件。",
        ()=>Open(Sheet.PairInput));

    private Node PairStartForm()=>Box("stack form pair-form",
        T(state.Personal.Pair?"每次邀请一台设备。新设备扫码后，在这里核对并确认。已有连接不受影响。":
            state.AutoPair?"在电脑上生成邀请，手机扫码发送请求。两端核对配对码后，在电脑上确认即可。":"一端生成邀请，另一端扫码生成应答，邀请端再导入应答。","paragraph"),
        state.Personal.Pair?Note("新设备默认没有共享权限。配对后，可在「共享」里选择允许访问的设备。"):null,
        client.CanScanPair?Button("扫一扫",()=>StartCamera(""),Camera):null,
        PairImportOption("import-pair"),
        Choices("新邀请 · 配对有效期",offlineDays.ToString(CultureInfo.InvariantCulture),v=>offlineDays=int.Parse(v,CultureInfo.InvariantCulture),
            ("1","24 小时"),("7","7 天"),("30","30 天")),
        Note(state.Nat?.Ipv4 is {Provider:"custom" or "cloudflare"} && state.Personal.Helper==null?
            "邀请 10 分钟内有效。跨网配对请尽快导回应答，方便两端同时尝试直连。":
            "邀请 10 分钟内有效。建议连接同一 Wi-Fi。无法直达时仍可手动交换应答。"),
        OptionalAddress(true),
        state.Personal.Pair&&state.MultiPair&&showFixed?
            LinkButton("pair-legacy","生成兼容旧版的邀请（手动交换应答）",()=>ExportPair(null,false)):null,
        state.Personal.Inviting?Warning("重新生成邀请后，旧应答将失效。"):null,
        Actions("生成邀请二维码",()=>ExportPair(null)));

    private Node FixedEntry()=>Field("公网入口（可选）",pairAddress,"本机固定 UDP 入口，例如 203.0.113.5:51820",v=>pairAddress=v);
    private Node OptionalAddress(bool assistant=false) => showFixed || pairAddress.Length>0 ?
        Box("stack",FixedEntry(),assistant?LinkButton("pair-assistant","配置公网地址探测和辅助节点",()=>Open(Sheet.Assistant)):null) :
        LinkButton("fixed-toggle","跨网络配对选项",()=>{showFixed=true;Invalidate();});
    private string[]? FixedEntries()=>string.IsNullOrWhiteSpace(pairAddress)?null:[pairAddress.Trim()];
    private Node AddressForm()=>Box("stack form",
        Note("只更新对端地址，保留原有的身份、权限和期限。请私下传递二维码或文件。"),
        Option("read-address",PairIcon,"导入新地址","识别二维码或导入签名文件。",()=>Open(Sheet.PairInput,selected)),
        ShowDiscovery(selected) && state.Nat?.Ipv4?.State!="ready" && !state.Personal.MappedUdp && state.Personal.Helper?.ObservedIpv4!=true
            ?Box("stack tight",T("需要异地 IPv4 地址时，先开启公网探测或填写固定入口。","small muted"),
                LinkButton("address-discovery","独立寻址设置",()=>Open(Sheet.Assistant))):null,
        FixedEntry(),Actions("生成地址二维码",()=>ExportPair(selected)));
    private void ExportPair(string? peer,bool automatic=true)=>_=Execute(new("pairExport")
        {Peer=peer,Days=peer==null?offlineDays:null,Fixed=FixedEntries(),AutoReply=automatic&&peer==null&&state.AutoPair?true:null},ShowDocument);

    private void ShowDocument(Reply reply)
    {
        exchangeTicket="";
        var document=reply.Read("document");
        if(document.Length==0)
        {
            CloseSheet();
            Notify(reply.Read("kind")=="paired"?"配对完成，可选择共享内容":"已更新地址");
            return;
        }
        Open(Sheet.PairResult);
        report=document;
        fingerprint=reply.Read("fingerprint");
        pairType=reply.Read("kind");
        exchangeTicket=reply.Read("ticket");
        pairExpires=reply.Data.GetProperty("expires").GetInt64();
        if(reply.Data.TryGetProperty("hasPublicIpv4",out var publicIp) && publicIp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            includesPublicIpv4=publicIp.GetBoolean();
        if(reply.Data.TryGetProperty("hasPublicIpv6",out var publicV6) && publicV6.ValueKind is JsonValueKind.True or JsonValueKind.False)
            includesPublicIpv6=publicV6.GetBoolean();
        _=PrepareCodeAsync(document,inputVersion);
    }

    private async Task PrepareCodeAsync(string document,int request,bool imageOnly=false)
    {
        try
        {
            var code=await Task.Run(()=>imageOnly?PairQr.EncodeText(
                document.StartsWith("awa1.",StringComparison.Ordinal)||document.StartsWith("awa2.",StringComparison.Ordinal)
                ?PairQr.PackShare(document):document):PairQr.Encode(document),lifetime.Token).ConfigureAwait(false);
            Ui(()=>
            {
                if(request!=inputVersion || sheet!=(imageOnly?Sheet.CodeImage:Sheet.PairResult))return;
                pairCode=code;
                pairPreview=PairQr.Render(code,1);
                Invalidate();
            });
        }
        catch(OperationCanceledException) {}
        catch(Exception e) when(e is not OutOfMemoryException)
        {
            Ui(()=>
            {
                if(request!=inputVersion || sheet!=(imageOnly?Sheet.CodeImage:Sheet.PairResult))return;
                if(imageOnly){Error("内容过长，无法生成单张二维码。请使用原有的复制方式。");return;}
                pairFile=true;
                Error("无法将这份配对信息放入单张二维码，请使用文件或复制内容。");
            });
        }
    }

    private void StartCamera(string expected)
    {
        if(busy || pairReading)return;
        Open(Sheet.PairInput,expected);
        _=ReadCodeAsync(ReadFrom.Camera);
    }

    private Node PairInputForm()
    {
        if(pairReading)return Box("stack form",Note("正在读取二维码…"),
            Button("取消",CloseSheet));
        return Box("stack form pair-form",
            client.CanScanPair?Button("扫一扫",()=>_=ReadCodeAsync(ReadFrom.Camera),Camera,true,disabled:busy):null,
            Option("pair-image",PairIcon,client.CanScanPair?"从相册识别":"从图片识别二维码",
                "选择 PNG 或 JPG 图片，最大 8 MiB。",()=>_=ReadCodeAsync(ReadFrom.Picture)),
            ImageClipboard?Option("pair-clipboard",ClipboardPaste,"粘贴二维码截图","从剪贴板读取图片，只在本机识别。",()=>_=ReadCodeAsync(ReadFrom.Clipboard)):null,
            Option("pair-file",FolderOpen,"选择配对文件","打开对端发来的 .awapair 文件。",()=>_=PickDocumentAsync()),
            Field("或粘贴配对内容",input,"awapair1.… 或 awaqr1.…",v=>{inputVersion++;input=v;},true,true,InspectPair,true),
            Actions("检查内容",InspectPair));
    }

    private async Task ReadCodeAsync(ReadFrom source,ScanKind kind=ScanKind.Pair)
    {
        if(busy || pairReading)return;
        var from=sheet;
        var cancel=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pairRead=cancel;
        int request=++inputVersion;
        issue=null;
        pairReading=true;
        Invalidate();
        string? text=null, failure=null;
        try
        {
            text=source switch
            {
                ReadFrom.Camera=>await client.ScanPairAsync(cancel.Token).ConfigureAwait(false),
                ReadFrom.Clipboard=>await ReadClipboardImageAsync(cancel.Token).ConfigureAwait(false),
                _=>await client.PickPairImageAsync(Platform.Files,cancel.Token).ConfigureAwait(false)
            };
            if(source==ReadFrom.Clipboard && text==null)failure="剪贴板里没有可读的图片，请先复制二维码截图。";
        }
        catch(OperationCanceledException) {}
        catch(UnauthorizedAccessException) { failure="未获得相机权限，可从相册选择二维码。"; }
        catch(InvalidDataException) { failure="请选择不超过 8 MiB、1280 万像素以内的 PNG 或 JPG 图片。"; }
        catch(FormatException) { failure="没有识别到二维码，请选择清晰的原图，或裁剪至完整码面并保留白边。"; }
        catch(Exception e) when(e is not OutOfMemoryException)
        {
            failure=source==ReadFrom.Camera?"无法打开相机，请从相册选择二维码。":"图片无法读取，请选择二维码原图。";
        }
        finally
        {
            Ui(()=>
            {
                if(pairRead!=cancel)return;
                cancel.Dispose();
                pairRead=null;
                pairReading=false;
                if(request!=inputVersion || sheet!=from){Invalidate();return;}
                if(failure!=null)Error(failure);
                else if(text!=null)RouteScan(text,kind);
                else Invalidate();
            });
        }
    }

    private async Task<string?> ReadClipboardImageAsync(CancellationToken cancel)
    {
        if(client.Browser)return await client.PastePairImageAsync(cancel);
        if(NativeImageClipboard)
        {
            using var image=await Platform.Clipboard.GetImageAsync().WaitAsync(cancel).ConfigureAwait(false);
            return image==null?null:await Task.Run(()=>PairQr.ReadImage(image),cancel).ConfigureAwait(false);
        }
        // Wayland exposes an image as a MIME payload.
        var png=await Platform.Clipboard.GetDataAsync("image/png").WaitAsync(cancel).ConfigureAwait(false);
        return png==null?null:await Task.Run(()=>PairQr.ReadImage(png),cancel).ConfigureAwait(false);
    }

    private void InspectPair()=>InspectPairText(input);
    private void InspectPairText(string value)
    {
        if(busy || pairReading || sheet!=Sheet.PairInput)return;
        string doc;
        try { doc=PairQr.Unpack(value.Trim()); }
        catch(FormatException) { Error("无法识别配对内容，请使用 AwaConnect 生成的二维码或配对文件。");return; }
        var expected=selected;
        _=Execute(new("pairInspect"){Document=doc},r=>
        {
            var kind=r.Read("kind");
            if(kind!="addresses" && (state.Center!=null || state.NetworkSeparated&&!state.Independent))
            {Error("当前使用中心网络。请在设置中切换到独立配对后再扫码。");return;}
            if(kind!="addresses" && state.Personal.Pair && !state.MultiPair)
            {Error("请先更新并重启本机设备服务，再添加其他设备。");return;}
            if(expected=="reply" && kind!="reply"){Error("这里需要对方生成的应答二维码或应答文件。");return;}
            if(expected.Length>0 && expected!="reply" && (kind!="addresses" || expected!=r.Read("id")))
            {Error("地址信息与所选设备不匹配");return;}
            if(r.Read("id")==state.Id){Error("这是本机生成的内容，请在另一台设备上导入。");return;}
            if(kind is "reply" or "addresses" && r.Read("target")!=state.Id)
            {Error("这份信息不是发给本机的，请核对对端设备。");return;}
            Open(Sheet.PairView);
            report=doc;name=r.Read("name");pairType=kind;fingerprint=r.Read("fingerprint");pairId=r.Read("id");
            preferReply=manualReply=kind=="offer"&&r.Data.TryGetProperty("preferReply",out var reply)&&reply.ValueKind==JsonValueKind.True;
            loginUntil=r.Data.GetProperty("until").GetInt64();
            pairExpires=r.Data.GetProperty("expires").GetInt64();
        });
    }

    private Node PairCheckForm()=>pairType=="offer" && state.AutoPair && !manualReply?RequestPairForm():Box("stack form",
        Info("对端设备",name),Info("设备身份",Labels.Short(pairId)),
        preferReply?Note("未检测到双方都有公网 IPv6。请核对指纹，生成应答二维码或文件发回邀请设备。对方导入后，双方再尝试直连。"):null,
        Info(pairType=="addresses"?"地址有效至":"配对有效至",Labels.LocalTime(loginUntil,"yyyy-MM-dd HH:mm")),
        FingerprintBox("本次"+PairKind+"指纹",fingerprint),
        preferReply?T("配对后不会自动开放服务。","small muted"):Note("请通过另一条可信渠道与对方核对。配对后不会自动开放服务。"),
        ConfirmIdentity("对端设备上"),
        pairType=="offer"?OptionalAddress():null,
        preferReply&&state.AutoPair?LinkButton("try-pair-request","同一 Wi-Fi 或有公网入口？尝试直接发送",()=>{manualReply=false;verified=false;Invalidate();}):null,
        Actions(pairType=="offer"?"生成应答二维码":pairType=="reply"?"完成配对":"更新地址",
            ()=>{if(verified)_=Execute(new("pairImport"){Document=report,Fingerprint=fingerprint,Fixed=FixedEntries()},ShowDocument);},
            disabled:!verified));

    private void TogglePairZoom()
    {
        if(pairPreview==null)return;
        pairZoom=!pairZoom;
        Invalidate();
    }

    private Node PairGraphic(Bitmap preview)
    {
        var size=Root!.ViewportSize;
        int maxWidth=(int)size.Width-(pairZoom?50:mobile?60:108);
        int side=pairZoom?Math.Min(816,Math.Min(maxWidth,(int)size.Height-150)):
            PairWide?Math.Clamp((int)size.Height-290,300,370):
            Math.Min(maxWidth,Math.Clamp((int)size.Height-486,288,360));
        side=Math.Max(120,side);
        var canvas=new DrawingSurface(ctx=>
        {
            var b=ctx.ContentBox;
            float scale=Math.Max(1,ctx.Scale);
            float available=Math.Min(b.Width,b.Height)*scale;
            int module=(int)(available/preview.Width);
            float pixels=module>=2?module*preview.Width:MathF.Floor(available);
            if(pixels<=0)return;
            float left=MathF.Round(b.X*scale+(b.Width*scale-pixels)/2)/scale;
            float top=MathF.Round(b.Y*scale+(b.Height*scale-pixels)/2)/scale;
            ctx.DrawingContext.DrawImage(preview,new Rect(left,top,pixels/scale,pixels/scale),ImageSampling.Nearest);
        }){Width=side,Height=side,Style=$"width: {side}px; height: {side}px; flex-shrink: 0;"};
        return Click("pair-qr",pairZoom?"缩小二维码":"放大二维码","click qr-paper",TogglePairZoom,canvas);
    }

    private Node PairOutputForm()
    {
        if(IncomingPair is { } incoming)return ApprovePairForm(incoming);
        if(pairZoom && pairPreview!=null)
            return Box("stack form pair-form",PairGraphic(pairPreview));
        string instruction=pairType switch
        {
            "offer" when includesPublicIpv6==false=>"请对方扫码并发回应答二维码或文件，收到后点「导入应答」。",
            "offer" when exchangeTicket.Length>0=>"对方扫码后，在这里确认请求，或导入对方发回的应答。",
            "offer"=>"请对方扫码或导入图片，再将应答发回本机。",
            "reply"=>"请发起邀请的设备扫码或导入这张应答图片。",
            "addresses" when includesPublicIpv4==true && state.Nat?.Ipv4 is {Provider:"custom" or "cloudflare"} && state.Personal.Helper==null=>
                "请对方扫码更新地址。双方都换网时，建议 90 秒内互扫一次新地址码，无需重新配对。",
            _=>"请指定的对端扫码或导入图片以更新地址。"
        };
        var form=Box(PairWide?"stack grow qr-controls":"stack form pair-form",
            pairCode!=null?ChoiceRow(pairFile?"file":"qr",v=>{pairFile=v=="file";issue=null;},("qr","二维码"),("file","配对文件")):null,
            Box("row qr-meta",T(PairKind+"有效至","small muted"),T(Labels.LocalTime(pairExpires,"MM-dd HH:mm:ss"),"qr-time")));
        if(includesPublicIpv4.HasValue && (pairType=="addresses" || state.Nat?.Ipv4 is {Provider:not "off",State:not "transport"}))
            form.Children.Add(includesPublicIpv4.Value
                ?T("含公网 IPv4 地址，连接时会验证能否直达。","small fg-mint")
                :Warning("未包含公网 IPv4。仍可尝试局域网或 IPv6 直连。"));
        if(pairFile)
        {
            form.Children.Add(T(pairType=="offer"?(exchangeTicket.Length>0&&includesPublicIpv6!=false?"将邀请文件发给另一台设备并保持此窗口打开。收到请求后在这里确认。":"将邀请文件发给另一台设备，再导入对方的应答。"):
                pairType=="reply"?"将应答文件发回邀请设备。":"将地址文件发给指定对端。","paragraph"));
            form.Children.Add(Button("复制文件内容",()=>_=CopyAsync(report),Copy));
            if(Platform.Files.IsSupported)form.Children.Add(Button("保存配对文件",()=>_=SaveDocumentAsync(report),FolderOpen,true));
        }
        else if(pairCode is { } code && pairPreview!=null)
        {
            if(!PairWide)form.Children.Add(PairPanel(code,pairPreview));
            form.Children.Add(T(instruction,PairWide?"paragraph":"small muted"));
        }
        else form.Children.Add(T("正在生成二维码…","small muted"));
        if (inlineFirewall) form.Children.Add(FirewallForm(true));
        else if (pendingFirewall && host?.Firewall is {Applicable:true} fw)
            form.Children.Add(Button("防火墙可能拦截扫码 · 查看端口",()=>ShowFirewall(fw),ShieldCheck,disabled:busy));
        form.Children.Add(FingerprintBox("本次"+PairKind+"指纹",fingerprint));
        form.Children.Add(T("含本机网络地址，请私下传递并通过其他可信渠道核对指纹。","small muted"));
        if(pairType=="offer")
            form.Children.Add(Button("导入应答",()=>Open(Sheet.PairInput,"reply"),PairIcon,primary:exchangeTicket.Length==0||includesPublicIpv6==false));
        return PairWide?Box("row qr-columns",PairPanel(pairCode!,pairPreview!),form):form;
    }

    private Node PairPanel(BitMatrix code,Bitmap preview)=>Box("stack pair-form",PairGraphic(preview),
        Box("row qr-tools",
            Click("qr-enlarge","放大二维码","click row link",TogglePairZoom,Glyph(ZoomIn,15),T("放大","small")),
            ImageClipboard&&!LocalCodeOnly?Click("qr-copy","复制二维码图片","click row link",()=>_=CopyImageAsync(code),Glyph(Copy,15),T("复制图片","small")):null,
            Platform.Files.IsSupported&&!LocalCodeOnly?Click("qr-save","保存二维码图片","click row link",()=>_=SaveImageAsync(code,PairKind),
                Glyph(Download,15),T("保存图片","small")):null));

    private async Task CopyImageAsync(BitMatrix code)
    {
        try
        {
            using var image=PairQr.Render(code,5);
            bool ok=client.Browser?await client.CopyPairImageAsync(PngCodec.Encode(image)):
                NativeImageClipboard?await Platform.Clipboard.SetImageAsync(image).ConfigureAwait(false):
                await Platform.Clipboard.SetDataAsync("image/png",PngCodec.Encode(image)).ConfigureAwait(false);
            Ui(()=>Notify(ok?"二维码图片已复制":"无法复制图片，请保存二维码",!ok));
        }
        catch(Exception e) when(e is not OutOfMemoryException){Ui(()=>Notify("无法复制图片，请保存二维码",true));}
    }

    private async Task SaveImageAsync(BitMatrix code,string kind)
    {
        try
        {
            string name="AwaConnect-"+kind+".png";
            if(client.Browser)
            {
                using var png=PairQr.Render(code,5);
                if(client.TryDownloadPair(PngCodec.Encode(png),name,true))return;
            }
            var file=await Platform.Files.SaveFileAsync(new FilePickerOptions
            {
                Title="保存二维码", SuggestedFileName=name,DefaultExtension="png",
                FileTypes={new FilePickerFileType("PNG"){Patterns={"*.png"},MimeTypes={"image/png"},AppleUniformTypeIdentifiers={"public.png"}}}
            });
            if(file==null)return;
            using var image=PairQr.Render(code,5);
            await SavePairDataAsync(file,PngCodec.Encode(image)).ConfigureAwait(false);
            Ui(()=>Notify("二维码图片已保存"));
        }
        catch(Exception e) when(e is not OutOfMemoryException){Ui(()=>Notify("未能保存二维码，请改用配对文件",true));}
    }

    private async Task PickDocumentAsync()
    {
        if(busy || pairReading)return;
        int request=++inputVersion;
        try
        {
            var contents=await client.PickInvitationAsync(Platform.Files,lifetime.Token,pairing:true).ConfigureAwait(false);
            Ui(()=>
            {
                if(request!=inputVersion || contents==null || busy)return;
                if(sheet==Sheet.PairInput)InspectPairText(contents);
                else {input=contents.Trim();Invalidate();}
            });
        }
        catch(OperationCanceledException){}
        catch(Exception e) when(e is not OutOfMemoryException){Ui(()=>{if(request==inputVersion)Error("文件无法读取，请粘贴文件内容");});}
    }

    private async Task SaveDocumentAsync(string contents)
    {
        try
        {
            const string name="AwaConnect.awapair";
            byte[] bytes=Encoding.UTF8.GetBytes(contents);
            if(client.TryDownloadPair(bytes,name,false))return;
            var file=await Platform.Files.SaveFileAsync(new FilePickerOptions{Title="保存配对文件",SuggestedFileName=name});
            if(file==null)return;
            await SavePairDataAsync(file,bytes).ConfigureAwait(false);
            Ui(()=>Notify("文件已保存"));
        }
        catch(Exception e) when(e is not OutOfMemoryException){Ui(()=>Notify("未能保存，请复制文件内容",true));}
    }

    private async Task SavePairDataAsync(StorageFile file,byte[] bytes)
    {
        await using var stream=await file.OpenWriteAsync().ConfigureAwait(false);
        if(stream.CanSeek)stream.SetLength(0);
        await stream.WriteAsync(bytes,lifetime.Token).ConfigureAwait(false);
    }
}
