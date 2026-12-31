using System.Globalization;
using System.Net;
using System.Text.Json;
using AwAUI.UI;
using static AwA.Arc.ArcIcons;
using Arc = AwA.Arc;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private string selected="", report="", input="", name="", target="", protocol="tcp", mode="auto", expiry="";
    private string question="", caption="", confirmLabel="";
    private Request? confirmation;
    private Invitation? invitation;
    private string fingerprint="";
    private Share? imported;
    private readonly HashSet<string> permitted = new(StringComparer.Ordinal);
    private bool verified;
    private bool samePort;
    private int inputVersion;
    private string editingTag = "";
    private long loginUntil;
    private Device? Peer => state.Devices.FirstOrDefault(p=>p.Id==selected);
    private Access? Imported => state.Accesses.FirstOrDefault(a=>a.Id==selected);
    private Service? Published => state.Services.FirstOrDefault(b=>b.Id==selected);

    private void ResetFields()
    {
        inputVersion++;
        inlineFirewall=false;
        CancelCatalogWork();
        editingTag = "";
        input=name=target=selected=report=expiry=fingerprint=question=caption=confirmLabel="";
        loginUntil=0;
        protocol="tcp";mode="auto";
        samePort=false;
        invitation=null;imported=null;issue=null;confirmation=null;verified=false;
        permitted.Clear(); ResetNetworkFields();ResetPersonalFields();
    }

    private void CloseSheet()
    {
        operation++;
        busy=false;
        sheet=Sheet.None;
        ResetFields();
        Invalidate();
    }

    private void Open(Sheet next,string id="")
    {
        ResetFields();
        // Background status refreshes must not rebase a draft on an unseen
        // change from another client (especially a revocation).
        editingTag = state.ConfigTag;
        sheet=next;
        selected=id;
        if (next==Sheet.Permit && Published is { } service)
        {
            samePort=service.SamePort;
            foreach(string k in service.Allow)permitted.Add(k);
        }
        if(next==Sheet.Edit && Imported is { } access){mode=access.Mode;target=access.Listen;}
        if(next==Sheet.AccountLogin){name=state.Name;accountName=state.Account?.Account??"";}
        if(next==Sheet.Transport)
        {
            var prefs=state.Personal;
            enableTcp=prefs.Tcp;enablePunch=prefs.Punch;enableLan=prefs.Lan;carrier=prefs.Carrier;
            outbound=prefs.Transport??"auto";
            traversalRetries=Math.Clamp(prefs.TraversalRetries??2,0,4);
        }
        if(next==Sheet.Assistant)
        {
            detectNat=state.Nat?.Enabled==true;
            stunAddress=state.Personal.Stun??"";
            probeChoice=stunAddress.Length>0?"custom":state.Nat?.Ipv4?.Provider=="cloudflare"?"cloudflare":"off";
            autoCustom=state.Nat?.Ipv4 is {Provider:"custom"} || (state.Nat?.Ipv4!=null && stunAddress.Length==0);
            helperRelay=state.Personal.Helper?.Relay==true;
        }
        if(next==Sheet.HelperSetup)
        {
            var peers=state.Devices.Where(d=>d.Trusted && !state.PairExpired(d)).Take(2).ToArray();
            if(peers.Length==1)permitted.Add(peers[0].Id);
        }
        if(next==Sheet.PairStart)offlineDays=7;
        if(next==Sheet.Attach)target="127.0.0.1:0";
        if(next==Sheet.Publish)target="127.0.0.1:";
        if(next==Sheet.Presets){target="127.0.0.1";name=AppName(preset);}
        if(next==Sheet.NewNetwork)name=id is "lan" or "nas"?"家庭内网":"家庭网络";
        Invalidate();
        if ((next==Sheet.Join && !mobile) || next is Sheet.Attach or Sheet.Publish or Sheet.Login or Sheet.Edit or Sheet.Relocate)
            Root?.RequestAfterLayout(()=>firstField.Current?.Focus());
    }

    private void Confirm(string title,string message, Request action,string accept)
    {
        Open(Sheet.Confirm);
        question=title;caption=message;confirmation=action;confirmLabel=accept;
        Invalidate();
    }

    private Node Field(string label,string value,string hint, Action<string> change, bool first=false,
        bool hidden=false,Action? submit=null,bool paste=false)
    {
        // AwAUI 0.3.10 also mirrors the input's accessible value into a DOM
        // text node. Override it at source, before a password can reach the tree.
        AttributeDictionary attributes=new(){{"aria-label",label}};
        if(hidden)attributes.Add("aria-valuetext","内容已隐藏");
        var box=new Arc.Input
        {
            Class="text-input", Id=first?"form-primary":"field-"+label,
            Placeholder=hint, Value=value, ValueChanged=change, Rest=attributes,
            Disabled=busy, InputType=hidden?"password":"text",
            OnSubmit=_=>{if(!busy)submit?.Invoke();}
        };
        if(first)box.Ref=firstField;
        return Box("stack field",Box("row",T(label,"small strong"),Space(),
            first && sheet==Sheet.Join ? Click("open-invitation","选择邀请文件","click row link",()=>_=PickInvitationAsync(),
                Glyph(FolderOpen,14),T("选文件","small")):null,
            paste?Click("paste-"+label,"从剪贴板粘贴","click row link",()=>_=PasteAsync(change),
                Glyph(ClipboardPaste,14),T("粘贴","small")):null),box);
    }

    private async Task PasteAsync(Action<string> change)
    {
        int request=++inputVersion;
        try
        {
            var text=await Platform.Clipboard.GetTextAsync(lifetime.Token);
            Ui(()=>
            {
                if(request!=inputVersion || busy)return;
                if(text is {Length:>0 and <=16384}){change(text.Trim());issue=null;}
                else issue="剪贴板为空或内容过长";
                Invalidate();
            });
        }
        catch(Exception e) when (e is not OutOfMemoryException){Ui(()=>{if(request==inputVersion)Notify("请在输入框中直接粘贴");});}
    }

    private async Task PickInvitationAsync()
    {
        if (busy || sheet!=Sheet.Join) return;
        int request=++inputVersion;
        try
        {
            var contents=await client.PickInvitationAsync(Platform.Files,lifetime.Token).ConfigureAwait(false);
            Ui(()=>
            {
                if (request!=inputVersion || sheet!=Sheet.Join || contents==null || busy) return;
                input=contents;
                PreviewInvite();
            });
        }
        catch(OperationCanceledException) { }
        catch(Exception e) when(e is not OutOfMemoryException)
        {
            Ui(()=>
            {
                if(request==inputVersion && sheet==Sheet.Join)
                    Error("无法读取邀请。请选用不超过 8 KiB 的 UTF-8 文件，或粘贴内容。");
            });
        }
    }

    private void Error(string message){issue=message;Invalidate();}
    private Node Actions(string title,Action submit,bool danger=false,bool disabled=false,string back="取消",Action? goBack=null)=>
        Box("row actions end",Button(back,goBack??CloseSheet,disabled:busy),
            Button(busy?"正在处理…":title,submit,primary:!danger,danger:danger,disabled:disabled||busy));
    private static Node Note(string message)=>Box("note row",Glyph(CircleHelp,16,"fg-mint"),T(message,"grow small muted"));
    private static Node Warning(string message)=>Box("note warn row",Glyph(TriangleAlert,16,"fg-amber"),T(message,"grow small fg-amber"));

    private Node Overlay()
    {
        (string title,Node body)=sheet switch
        {
            Sheet.ReleaseNotes=>("发现新版本",ReleaseDialog()),
            Sheet.SystemService=>("系统服务",ServiceForm()),
            Sheet.LoginItem=>("登录自启",LoginForm()),
            Sheet.Firewall=>("入站防火墙",FirewallForm()),
            Sheet.RemoveRules=>("移除防火墙规则",Box("stack form",
                T("移除本机配置保存的永久规则，其他应用的规则保留。新连接可能会被系统拦截。","paragraph"),
                Actions("确认移除",()=>_=ChangeHost(HostAction.RemoveRules),true))),
            Sheet.Transfer=>("迁入个人网络",TransferForm()),
            Sheet.SwitchNetwork=>("切换网络",NetworkSwitchForm()),
            Sheet.ResetDevice=>("重置本机数据",DeviceResetForm()),
            Sheet.AccountLogin=>("个人登录",AccountForm()),
            Sheet.Review=>("确认设备",ReviewForm()),
            Sheet.QuickShare=>("共享应用",QuickShareForm()),
            Sheet.Offline=>("离线访问",OfflineForm()),
            Sheet.PairStart=>(state.Personal.Pair?"添加设备":"独立配对",PairStartForm()),
            Sheet.AddressUpdate=>("更新连接地址",AddressForm()),
            Sheet.PairInput=>(selected=="reply"?"导入应答":selected.Length>0?"导入新地址":"导入邀请或应答",PairInputForm()),
            Sheet.PairView=>("核对配对信息",PairCheckForm()),
            Sheet.PairResult=>(PairTitle,PairOutputForm()),
            Sheet.PairSending=>("配对请求",PairSendingForm()),
            Sheet.CodeImage=>(imageTitle,CodeImageForm()),
            Sheet.Scan=>("识别二维码",ScanForm()),
            Sheet.Router=>("自动端口映射",RouterForm()),
            Sheet.Transport=>("连接方式",TransportForm()),
            Sheet.Assistant=>("独立寻址",AssistantForm()),
            Sheet.AssistantReview=>("核对辅助节点",AssistantReviewForm()),
            Sheet.HelperSetup=>("部署辅助节点",HelperSetupForm()),
            Sheet.Join=>("加入实例",InviteForm()),
            Sheet.VerifyInstance=>("核对中心身份",VerifyCenter()),
            Sheet.Device=>("设备详情",DeviceDetails()),
            Sheet.PathDetails=>("网络诊断",PathDetails()),
            Sheet.VerifyPeer=>("核验设备",VerifyDevice()),
            Sheet.Create=>("添加映射",CreateMapping()),
            Sheet.Presets=>("应用预设",PresetSheet()),
            Sheet.EditLan=>("管理内网授权",EditLanSheet()),
            Sheet.NewNetwork=>(selected is "lan" or "nas"?"点对网访问":"虚拟组网",NetworkSheet()),
            Sheet.Catalog=>("可用服务",CatalogSheet()),
            Sheet.Connecting=>(busy?"正在连接":"未能连接",ConnectingSheet()),
            Sheet.Connect=>("连接服务",ConnectSheet()),
            Sheet.Adapter=>(client.SystemVpn?"启动系统 VPN":"启动虚拟网卡",AdapterPanel()),
            Sheet.Publish=>("共享本机服务",PublishForm()),
            Sheet.Attach=>("导入共享码",AttachForm()),
            Sheet.Import=>("设置本地访问",LocalForm(false)),
            Sheet.Edit=>("编辑本地访问",LocalForm(true)),
            Sheet.Access=>("本地访问",AccessDetails()),
            Sheet.Inspection=>("访问诊断",InspectionPanel()),
            Sheet.Connection=>("连接详情",ConnectionDetails()),
            Sheet.Service=>("共享服务",ServiceDetails()),
            Sheet.Permit=>("管理访问权限",PermitForm()),
            Sheet.Export=>("共享码",ExportPanel()),
            Sheet.WebCode=>("一次性登录码",CodePanel()),
            Sheet.Report=>("脱敏诊断",ReportPanel()),
            Sheet.DatagramStats=>("本机 UDP 丢弃",DatagramStatsPanel()),
            Sheet.Versions=>("版本信息",VersionsPanel()),
            Sheet.Identity=>("本机身份",IdentityPanel()),
            Sheet.Relocate=>("更改中心地址",RelocationForm()),
            Sheet.Confirm=>(question,Box("stack form",T(caption,"paragraph"),Actions(confirmLabel,
                ()=>{if(confirmation!=null) Apply(confirmation,"操作已完成");},true))),
            _=>("提示",T("请重新打开此页面"))
        };
        // Inserting a warning above an editor must not replace its subtree.
        body.Key="sheet-body";
        var dialog=Box("modal stack"+(pairZoom?" qr-zoom":PairWide?" qr-wide":""),Box("row modal-head",T(title,"dialog-title"),Space(),
            pairZoom?IconButton("qr-shrink",Shrink,"缩小二维码",TogglePairZoom):null,
            IconButton("close-dialog",X,"关闭",()=>{if(!busy || sheet==Sheet.Connecting)CloseSheet();})),
            issue!=null?Warning(issue):null,body);
        dialog.Key=pairZoom?"qr-zoom":sheet;
        dialog.OnClick=e=>e.StopPropagation();
        dialog.Role=Role.Dialog;
        dialog.AriaLabel=title;
        var veil=Box(pairZoom?"modal-veil qr-full":"modal-veil",dialog);
        veil.Role=Role.Presentation;
        veil.OnClick=_=>{if(!busy || sheet==Sheet.Connecting)CloseSheet();};
        return new AwAUI.Controls.Primitives.FocusScope { Key=sheet, Loop=true, Trapped=true, Children=[veil] };
    }

    private Node DatagramStatsPanel()
    {
        if (state.UdpDrops is not { } drops) return T("服务暂未提供 UDP 统计。", "paragraph");
        return Box("stack form",
            Info("本次运行累计", $"{state.Totals.Dropped} 个"),
            Box("stack connection-stats",
                Info("超过报文上限", $"{drops.Oversized} 个"),
                Info("队列或来源已满", $"{drops.Capacity} 个"),
                Info("等待发送超时", $"{drops.Expired} 个"),
                Info("会话已失效", $"{drops.Closed} 个")),
            drops.Oversized > 0 ? Warning("请将应用发出的单条 UDP 载荷控制在 16,384 字节以内。") : null,
            drops.Capacity > 0 || drops.Expired > 0 ?
                Note("可降低发送频率，或暂停同一路径上的大文件传输，再观察计数。") : null,
            T("仅统计本机服务主动丢弃的报文。系统缓冲区、网络途中和对端的丢包不在此列。","paragraph"));
    }

    private Node VersionsPanel()
    {
        var platform = Platform.Backend?.Name ?? "—";
        var renderer = ConnectApplication.RendererName;
        var service = state.Version.Length > 0 ? state.Version : "—";
        var details = $"{ConnectApplication.VersionSummary}\nAgent {service}\n{platform} · {renderer}";
        return Box("stack form",
            Box("row", Mark(30), T("AwaConnect", "strong"), Space(), T(UiVersions.Client, "small mono muted")),
            Info("设备服务", service),
            Info("AwAUI", UiVersions.AwAUI),
            Info("AwA.Arc", UiVersions.Arc),
            Info("窗口平台", platform),
            Info("渲染后端", renderer),
            Box("row end", Button("复制版本信息", () => _ = CopyAsync(details), Copy, true)));
    }

    private Node RelocationForm()
    {
        if (state.Center is not { } center || selected != center.Fingerprint)
            return Warning("当前实例已变化。请关闭后重新核对身份。");
        void Change(string text)
        {
            inputVersion++;
            input=text;
            if (verified || issue!=null) { verified=false; issue=null; Invalidate(); }
        }
        void Save()
        {
            if (!verified || busy) return;
            if (WireFormat.Origin(input.Trim()) == null) { Error(Labels.Event("invalid_endpoint")); return; }
            Apply(new("relocate"){Endpoint=input.Trim(),Fingerprint=selected},"中心地址已更新，正在重新连接");
        }
        return Box("stack form",Info("当前地址",center.Endpoint),
            ScanTools(ScanKind.Center),
            Field("新地址",input,"https://home.example:7443",Change,true,false,Save,true),
            FingerprintBox("原实例指纹",selected),
            Note("请在新主机上执行 info 并逐组核对。仅接受由原实例签发且与地址匹配的证书。"),
            Warning("验证通过后会断开当前连接。若中心刚从备份恢复，还需逐台重新批准。"),
            ConfirmIdentity("新中心主机"),Actions("验证并切换",Save,disabled:!verified));
    }

    private Node LoginPage()
    {
        void Login()
        {
            if(input.Trim().Length!=32){Error("请输入本机生成的 32 位登录码");return;}
            _=Execute(new(){Code=input.Trim()},_=>{CloseSheet();Animate(2);});
        }
        return Box("login",Box("panel login-panel",
            Box("hero-scene login-art",Artwork(),Box("stack login-brand",Mark(48),T("AwaConnect","wordmark"))),
            Box("stack form login-form",T("登录本机控制台","dialog-title"),
                T("在桌面端「设置」或 LuCI 获取登录码。也可在设备上运行下方命令，OpenWrt 请用 awactl web-code。","paragraph"),
                Box("code-box",T("awaconnect web-code","mono light small")),
                Field("一次性登录码",input,"在 90 秒内输入",v=>input=v,true,true,Login,true),
                issue!=null?Warning(issue):null,
                Button(busy?"验证中…":"安全登录",Login,ShieldCheck,true,disabled:busy),
                T("登录会话仅保留在内存中，15 分钟后失效。","small muted"))));
    }

    private Node FingerprintBox(string label,string id)
    {
        int mid=id.Length/2;
        return Box("stack fingerprint-box",Box("row",T(label,"small muted"),Space(),IconButton("copy-identity-"+id,Copy,"复制完整指纹",()=>_=CopyAsync(id),"mini-btn")),
            T(Labels.Fingerprint(id[..mid]),"mono fp-text"),T(Labels.Fingerprint(id[mid..]),"mono fp-text"));
    }

    private Node ConfirmIdentity(string location)=>Box("row verification",
        new Arc.Switch{Checked=verified,Id="verification",Rest=new(){{"aria-label",$"我已在{location}核对完整指纹"}},
            CheckedChanged=v=>{verified=v;Invalidate();}},
        T($"我已在{location}核对完整指纹","grow small"));

    private Node InviteForm()=>Box("stack form",
        T("识别中心生成的邀请二维码，或导入一次性邀请文件。","paragraph"),
        ScanTools(ScanKind.Invitation),
        Field("邀请内容",input,"粘贴邀请 JSON",v=>{inputVersion++;input=v;},true,true,PreviewInvite,true),
        Note("下一步先在本机计算实例指纹。确认一致后才会向该地址发送登记请求。"),
        Actions("检查邀请",PreviewInvite));

    private void PreviewInvite()
    {
        try
        {
            var (data,hash)=Invitation.Preview(input);
            if(data.Expires<=DateTimeOffset.UtcNow.ToUnixTimeSeconds()){Error(Labels.Event("invite_expired"));return;}
            Open(Sheet.VerifyInstance);
            invitation=data;
            fingerprint=hash;
            name=state.Name;
        }
        catch(Exception e) when (e is FormatException or JsonException or ArgumentException)
        {Error(Labels.Event("invalid_invite"));}
    }

    private Node VerifyCenter()=>invitation is not { } ticket?T("邀请无效"):Box("stack form",
        Info("控制中心",ticket.Endpoint),Info("有效期至",Labels.LocalTime(ticket.Expires,"MM-dd HH:mm:ss")),
        Field("设备名称 · 中心和其他设备可见",name,"例如 书房工作站",v=>name=v),
        FingerprintBox("实例指纹",fingerprint),Note("请与中心管理后台或中心主机 info 命令显示的指纹逐组比较。"),
        ConfirmIdentity("中心主机"),Actions("提交登记",()=>{
            if(verified)_=Execute(new("join"){Invite=ticket,Fingerprint=fingerprint,Name=name.Trim()},_=>{CloseSheet();Notify("已提交，等待中心批准");});
        },disabled:!verified));

    private Node ConnectionDetails()
    {
        if(state.Sessions.FirstOrDefault(item=>item.Id==selected) is not { } s)
            return Note("这条连接已结束。新连接会获得独立授权。");
        string path = Labels.Path(s) + (s.Family==null?"":" · "+Labels.Family(s.Family));
        var body=Box("stack form",
            Box("row",Box(s.Path=="relay"?"tile blue":"tile green",Glyph(s.Path=="relay"?Server:Link2,18)),
                Box("stack tight grow",T(state.RouteOf(s.Route),"strong ellipsis"),
                    T(state.NameOf(s.Peer)+" · "+s.Protocol.ToUpperInvariant(),"small muted ellipsis")),
                T(path,s.Interrupted?"small fg-amber":s.Path=="relay"?"small fg-blue":"small fg-mint")),
            Box("stack tight",
                Info("连接时长",Labels.Elapsed(Math.Max(0,state.Now-s.Started))),
                Info("建立用时",s.SetupUs>0 ? Labels.Latency(s.SetupUs)+" ms" : "正在协商"),
                Info("下载 / 上传",Labels.Bytes(s.Received)+" / "+Labels.Bytes(s.Sent)),
                Info("本次授权",s.Until>0?$"剩余 {Math.Max(0,s.Until-state.Now)} 秒":"等待许可")));
        if (s.Draining) body.Children.Add(Warning("控制连接已中断。当前授权到期后，该连接将自动关闭。"));
        if(s.Quic is { } q)
        {
            body.Children.Add(Box("stack connection-stats",T("QUIC 路径统计","strong"),
                Info(s.Interrupted?"上次 / 最低往返":"当前 / 最低往返",Labels.Latency(s.RttUs)+" / "+Labels.Latency(q.MinRttUs)+" ms"),
                Info("本机拥塞控制",ControlName(s.SenderControl)),Info("拥塞窗口",Labels.Bytes(q.Cwnd)),
                Info("外层 UDP 载荷上限",$"{q.Mtu} B"),
                Info("已发送 / 判丢包数",$"{q.PacketsSent} / {q.PacketsLost}"),
                Info("拥塞事件",$"{q.CongestionEvents} 次")));
            body.Children.Add(T("共用此路径的映射共享计数。判丢包数为估计值。","small muted"));
        }
        if(s.Video && s.VideoDrops is long drops)
            body.Children.Add(Info(s.Outgoing?"对端视频发送队列丢弃":"本机视频发送队列丢弃",$"{drops:N0} 个"));
        if(videoIssue==s.Id && s.Video)
            body.Children.Add(Warning("近期视频发送队列出现丢包。建议先在 Moonlight 降低码率或帧率，再观察是否恢复。"));
        if(s.Protocol=="udp") body.Children.Add(Info("UDP 映射报文上限","16,384 B"));
        if(s.Protocol=="udp" && s.Path=="relay")
            body.Children.Add(Warning("中继会按序传输 UDP 报文。网络丢包时，后续报文可能需要等待较早的报文重传。"));
        else if(s.Path=="relay")
            body.Children.Add(Note("两端使用独立的双向 TLS 连接验证身份。中继只转发端到端密文。"));
        return body;
    }

    private Node IdentityPanel()
    {
        var box=Box("stack form",Info("设备名称",state.Name),Info("连接状态",StatusLabel));
        if(state.Id.Length>0)box.Children.Add(FingerprintBox("设备公钥指纹",state.Id));
        if(state.Center is { } center)box.Children.Add(FingerprintBox("实例指纹",center.Fingerprint));
        if(CanShowLogin)box.Children.Add(LinkButton("login-qr","添加设备二维码",ShowLoginCard,PairIcon));
        if(state.Center is { } issuer && state.Online)box.Children.Add(LinkButton("identity-qr","显示身份二维码",()=>
            ShowQr("设备身份",$"awaverify1.{issuer.Fingerprint}.{state.Id}","让同一中心的设备扫码核验完整指纹。信任和访问权限需要单独确认。"),PairIcon));
        if(state.Phase=="pending")box.Children.Add(state.Account!=null?ApprovalCode():Note("在管理后台核对设备公钥指纹后批准。"));
        if(state.Phase=="unpaired")box.Children.Add(state.Independent?Button("独立配对",StartPairing,Link2,true):Button("加入实例",()=>Open(Sheet.Join),Plus,true));
        else box.Children.Add(Button("关闭",CloseSheet));
        return box;
    }
    private Node DeviceDetails()
    {
        if(Peer is not { } p)return T("设备已离开当前实例");
        var services=state.Services.Where(b=>b.Allow.Contains(p.Id) && b.Bundle is null or { Slot: 0 }).ToArray();
        var shared=Box("stack tight",Info("已授权服务",services.Length.ToString(CultureInfo.InvariantCulture)));
        foreach (var item in services)
        {
            var status=!item.Enabled?"已停用":item.Expires>0 && item.Expires<=state.Now?"已过期":"已授权";
            shared.Children.Add(Click("allowed-"+item.Id,"查看共享服务 "+item.Name,"row click shared-link",
                ()=>Open(Sheet.Service,item.Id),Glyph(Layers,15,"fg-mint"),T(item.Name,"small grow ellipsis"),
                T($"{item.Protocol.ToUpperInvariant()} · {status}","micro muted"),Glyph(ChevronRight,14,"muted")));
        }
        bool duplicate = state.Devices.Any(d=>d.Id!=p.Id && d.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase));
        var link=state.LinkTo(p);
        bool paired=state.Independent&&p.Trusted;
        bool expired=state.PairExpired(p);
        return Box("stack form",Info("设备名称",p.Name),Info("连接状态",link.Text),
            p.PairUntil is long deadline?Info("配对有效至",Labels.LocalTime(deadline,"yyyy-MM-dd HH:mm")):null,
            expired?Button("重新配对",StartPairing,PairIcon,true):null,
            link.Connected?Info("业务连接",link.Streams>0?$"{link.Streams} 条":"等待应用访问"):null,
            p.Trusted&&art.ForPeer(p.Id) is { } chart?Traffic(chart):null,
            p.Trusted?LinkButton("path-details","网络诊断",()=>Open(Sheet.PathDetails,p.Id)):null,
            p.Contact is { At:>0 } c?Info("最近连通",Labels.LocalTime(c.At,"MM-dd HH:mm:ss")+" · "+Labels.Transport(c.Path,c.Carrier)):null,
            !link.Connected&&!link.Connecting&&p.Contact?.Failure is string failure?Warning(Labels.Event(failure)):
                link.Verified?Note("已通过中继与对端核对共享列表。空闲时释放通道，访问应用时按需转发。"):
                p.Offline&&link.Streams==0?Note("空闲时通道会自动释放。访问本机入口时会重新连接，也可随时读取对端共享列表。"):null,
            !p.Online && p.LastSeen is long last ? Info("本次运行最后在线",Labels.LocalTime(last,"yyyy-MM-dd HH:mm:ss")):null,
            state.Online && !p.Approved ? Warning("中心名册中已没有此公钥。本机仍保留核验记录，无法建立新连接。"):null,
            duplicate ? Warning("存在同名设备。请按完整公钥指纹分辨，重新安装的设备需要重新核验。"):null,
            p.Trusted && (p.Approved||p.Offline) ? Button(busy?"正在读取…":link.CanBrowse?"查看共享":"连接此设备",()=>Discover(p.Id),Link2,true,disabled:busy||!p.Offline&&(!p.Online||!state.Online)):null,
            paired && link.Connected && state.MultiPair ? Button("断开当前连接",()=>_=Execute(new("disconnectPeer"){Id=p.Id},_=>{
                CloseSheet();
                Notify("已断开，配对和权限已保留。应用访问时会重新连接。");
            }),Unlink,disabled:busy):null,
            p.Trusted && (p.Online||p.Offline) ? Button("更新连接地址",()=>Open(Sheet.AddressUpdate,p.Id),RefreshCw):null,
            FingerprintBox("设备公钥指纹",p.Id),shared,
            paired?Note("断开连接会保留配对。解除配对会撤销这台设备的访问权限，其他设备不受影响。"):
            p.Trusted?Note("已固定对端公钥。取消信任会停止与该设备的连接并移除访问权限。"):
                Note("核验对端指纹后才能向它共享服务或导入它的共享码。"),
            paired?Button("解除配对",()=>Confirm("解除配对",$"本机将断开与「{p.Name}」的连接并撤销它的权限。可随时在设备列表点「添加设备」重新配对。",new("untrust"){Id=p.Id},"解除配对"),Unlink,danger:true):
            p.Trusted?Button("取消信任",()=>Confirm("取消设备信任",$"将断开与 {p.Name} 的连接，并从本机共享服务中移除它。",new("untrust"){Id=p.Id},"取消信任"),Unlink,danger:true):
                Button("核验设备",()=>Open(Sheet.VerifyPeer,p.Id),Fingerprint,true,disabled:!state.Online||!p.Approved));
    }

    private Node VerifyDevice()=>Peer is not { } p?T("设备已离开当前实例"):Box("stack form",
        T($"在「{p.Name}」设备的本机身份页查看公钥指纹，或通过可信渠道取得完整指纹。","paragraph"),
        ScanTools(ScanKind.Verification),
        FingerprintBox("对端公钥指纹",p.Id),ConfirmIdentity("对端设备"),
        Actions("确认信任",()=>{if(verified)Apply(new("trust"){Id=p.Id,IfMatch=editingTag},"已确认对端身份");},disabled:!verified||!state.Online||!p.Approved));

    private Node CreateMapping()=>Box("stack form",
        Option("new-service",Share2,"共享本机服务","指定目标地址和可以访问它的设备。",()=>Open(Sheet.Publish)),
        Option("new-access",ArrowDownUp,"访问其他设备","导入共享码。也可在「我的设备」中直接连接。",()=>Open(Sheet.Attach)),
        Option("new-preset",Layers,"应用预设","一次配置串流、远程桌面或开发服务。",()=>Open(Sheet.Presets)),
        Option("family-network",Link2,"家庭网络","与选中的设备分别互访，设备之间默认隔离。",()=>Open(Sheet.NewNetwork,"mesh")),
        state.GatewayAvailable?Option("family-nas",Server,"家庭内网","仅转发指定 NAS 或网段。",()=>Open(Sheet.NewNetwork,"nas")):null,
        Option("new-network",Link2,"双机组网","用虚拟 IP 连接一台已核验的设备。",()=>Open(Sheet.NewNetwork,"host")),
        state.GatewayAvailable?Option("new-gateway",Laptop,"点对网访问","开放直连或经内网路由器可达的私有网段。",()=>Open(Sheet.NewNetwork,"lan")):null,
        state.Center==null?Note("可以先保存私有服务，加入实例并核验设备后再分配权限。"):null);
    private static Node Option(string id,AwAUI.Svg.SvgDocument glyph,string label,string text,Action onClick)=>
        Click(id,label,"option click row",onClick,Box("tile green",Glyph(glyph,20)),
            Box("stack grow tight",T(label,"strong"),T(text,"small muted")),Glyph(ChevronRight,17,"muted"));

    private Node Choices(string title,string current,Action<string> change,params (string Key,string Name)[] values)=>
        Box("stack field",T(title,"small strong"),ChoiceRow(current,change,values));

    private Node ChoiceRow(string current,Action<string> change,params (string Key,string Name)[] values)
    {
        var options=Box("row segments");
        foreach(var (key,label) in values)
            options.Children.Add(Click("choice-"+key,label,"click tab grow"+(key==current?" chosen":""),
                ()=>{change(key);Invalidate();},T(label,"small strong")));
        return options;
    }

    private Node AllowList(bool single=false,bool helper=false)
    {
        var list=Box("stack allow",T(helper?"加入寻址名单的设备":single?"配对设备 · 单选":"允许访问的设备","small strong"));
        foreach(var d in state.Devices.Where(d=>d.Trusted))
        {
            var device=d;
            if(state.PairExpired(device)&&!permitted.Contains(device.Id)){
                list.Children.Add(Box("row permit-row",Glyph(PhoneLabel(device.Name)?Smartphone:Laptop,17,"muted"),T(device.Name,"grow ellipsis"),T("配对已过期","small fg-amber")));
                continue;
            }
            list.Children.Add(Box("row permit-row",Glyph(PhoneLabel(device.Name)?Smartphone:Laptop,17,"muted"),T(device.Name,"grow ellipsis"),
                T(Labels.Short(device.Id),"mono micro muted"),
                new Arc.Switch{Id="permit-"+device.Id,Rest=new(){{"aria-label",$"允许 {device.Name} {Labels.Short(device.Id)} {(helper?"寻址":"访问")}"}},
                    Checked=permitted.Contains(device.Id),CheckedChanged=v=>{
                    if(v){if(single)permitted.Clear();permitted.Add(device.Id);}else permitted.Remove(device.Id);
                    if(permitted.Count<2)interconnect=memberDirect=false;
                    Invalidate();
                }}));
        }
        if(!state.Devices.Any(p=>p.Trusted))
            list.Children.Add(Note("尚无已核验的设备。请先在「我的设备」里核验对端。"));
        return list;
    }
    private long? Expiry(long existing)
    {
        if(string.IsNullOrWhiteSpace(expiry))return existing;
        if(int.TryParse(expiry.Trim(),out int minutes)&&minutes>=0&&minutes<=525600)
            return minutes==0?0:DateTimeOffset.UtcNow.ToUnixTimeSeconds()+minutes*60L;
        Error("请填写 0 到 525600 之间的分钟数");return null;
    }

    private void Publish()
    {
        if(string.IsNullOrWhiteSpace(name)){Error("请填写服务名称");return;}
        if(!IPEndPoint.TryParse(target.Trim(),out var addr)||addr.Port==0){Error(Labels.Event("invalid_target"));return;}
        if(Expiry(0) is not { } until)return;
        _=Execute(new("publish"){Name=name.Trim(),Target=addr.ToString(),Protocol=protocol,SamePort=samePort?true:null,
            Allow=permitted.ToArray(),Expires=until,IfMatch=editingTag},r=>
        {
            if(r.Read("code") is {Length:>0} code){Open(Sheet.Export);report=code;}
            else{CloseSheet();Notify("已保存为私有服务");}
        });
    }
    private Node SamePortOption()=>SwitchOption("same-port","两端端口一致",
        "对方连接时优先使用相同端口，端口不可用时自动分配。",samePort,v=>samePort=v);

    private Node PublishForm()=>Box("stack form",
        Field("服务名称",name,"例如：开发环境",v=>name=v,true),
        Choices("传输协议",protocol,v=>protocol=v,("tcp","TCP"),("udp","UDP")),
        Field("固定目标地址",target,"127.0.0.1:8080",v=>target=v),
        SamePortOption(),
        protocol=="udp"?Note("每个 UDP 报文最多 16,384 字节。中继模式可能增加排队延迟。"):null,
        AllowList(),Field("授权时长（分钟）",expiry,"留空或填 0，不限时",v=>expiry=v),
        Actions(permitted.Count==0?"保存为私有":"创建共享",Publish));

    private Node PermitForm()=>Published is not { } s?T("服务已移除"):Box("stack form",
        Info("共享服务",s.Name),Info("固定目标",s.Network is {SubnetCount:>1} multi?$"{multi.SubnetCount} 个网段":s.Network?.Subnet??s.Network?.Host??(s.Bundle==null?s.Target:AppName(s.Bundle.App))),
        s.Network==null&&s.Bundle==null?SamePortOption():null,AllowList(s.Network!=null),
        Field("授权时长（分钟）",expiry,"留空保持原期限，填 0 不限时",v=>expiry=v),
        Warning("保存会更新映射版本并断开该服务的现有连接。对方可从共享列表重新连接或导入新共享码。"),
        Actions("保存权限",()=>{
            if(Expiry(s.Expires) is not { } until)return;
            int count=permitted.Count;
            _=Execute(new("permit"){Id=s.Id,SamePort=samePort!=s.SamePort?samePort:null,
                Allow=permitted.ToArray(),Expires=until,IfMatch=editingTag},_=>{
                if(count>0 && s.Enabled)ShowCode(s.Id);
                else{CloseSheet();Notify("已更新访问权限");}
            });
        }));

    private Node AttachForm()=>Box("stack form",T("在发布设备的服务详情里查看共享码。扫码后先核对服务，再选择是否监听。","paragraph"),
        ScanTools(ScanKind.Share),
        Field("共享码",input,"awa1.… 或 awa2.…",v=>input=v,true,false,PreviewShare,true),Actions("检查共享码",PreviewShare));

    private void PreviewShare()
    {
        string code=input.Trim();
        if(code.StartsWith("awa2.",StringComparison.Ordinal) || state.Personal.Pair){
            PreviewOffering(code);
            return;
        }
        try
        {
            if(code.StartsWith("awa1.",StringComparison.Ordinal) && code.Length<=2048) {
                var payload=System.Buffers.Text.Base64Url.DecodeFromChars(code.AsSpan(5));
                var candidate=JsonSerializer.Deserialize(payload,AgentJson.Default.Share);
                if(candidate?.Network!=null){PreviewOffering(code);return;}
            }
            var value=Share.Preview(code);
            if(value.Instance!=state.Center?.Fingerprint){Error(Labels.Event("instance_mismatch"));return;}
            if(!state.Devices.Any(p=>p.Id==value.Peer&&p.Trusted)){Error(Labels.Event("not_trusted"));return;}
            imported=value;sheet=Sheet.Import;issue=null;Invalidate();
        }
        catch(Exception e) when(e is FormatException or JsonException or ArgumentException)
        {Error(Labels.Event("invalid_share"));}
    }

    private Node LocalForm(bool edit)
    {
        var share=edit?Imported?.Share:imported;
        if(share==null)return T("映射不存在");
        void Save()
        {
            if(!IPEndPoint.TryParse(target.Trim(),out var addr)||!IPAddress.IsLoopback(addr.Address))
            {Error("请使用 127.0.0.1:端口 或 [::1]:端口");return;}
            if(!edit&&input.Trim().Length==0){Error(Labels.Event("invalid_share"));return;}
            var command=new Request(edit?"edit":"attach"){Id=edit?selected:null,Listen=addr.ToString(),
                Code=input.Trim().Length==0?null:input.Trim(),Mode=mode,IfMatch=editingTag};
            _=Execute(command,r=>{var current=r.Read("id");Open(Sheet.Access,current);Notify(edit?"已更新映射":"已添加本地访问");});
        }
        return Box("stack form",Info("共享服务",$"{share.Name}  ·  {share.Protocol.ToUpperInvariant()}"),
            Info("发布设备",state.NameOf(share.Peer)),
            edit?ScanTools(ScanKind.Share):null,
            edit?Field("更新共享码（选填）",input,"保留现有版本",v=>input=v,paste:true):null,
            Field("本机监听地址",target,"127.0.0.1:0",v=>target=v,true,false,Save),
            share.PreferredPort is int port?T($"端口填 0 时优先使用 {port}，不可用时自动分配。","small muted"):null,
            Choices("连接策略",mode,v=>mode=v,("auto","直连优先"),("direct","仅直连"),("relay","仅中继")),
            Note(edit?"保存会断开此映射上的现有连接。应用下次访问时使用新设置。":
                (share.PreferredPort==null?"端口为 0 时由系统分配。":"")+"应用访问这个本机地址时才会建立加密连接。"),
            !edit?LinkButton("bridge-source","允许一台局域网设备使用",()=>PreviewOffering(input.Trim(),true)):null,
            Actions(edit?"保存更改":"开始监听",Save));
    }

    private Node Management(string id,bool enabled) => Management(id, enabled, state.ConfigTag);
    private Node Management(string id,bool enabled,string displayedTag)=>Box("row management",
        Button(enabled?"停用":"启用",()=>{if(enabled)Confirm("停用映射","将断开此映射的所有连接，保留配置。",new("disable"){Id=id},"停用");
            else Apply(new("enable"){Id=id,IfMatch=displayedTag},"映射已启用");},enabled?Ban:Check),
        Space(),Button("删除",()=>Confirm("删除映射","删除后将停止此映射的连接并移除配置。",new("remove"){Id=id},"删除"),Trash2,danger:true));

    internal static string PortNote(Access a)
    {
        if(a.Bound==null)return "当前已暂停监听。";
        if(a.Source==null && a.Share.PreferredPort is int port &&
            IPEndPoint.TryParse(a.Listen,out var listen) && listen.Port==0 &&
            IPEndPoint.TryParse(a.Bound,out var bound))
            return bound.Port==port?$"两端均使用端口 {port}。请在应用中使用上面的本机地址。":
                $"端口 {port} 不可用，已自动分配 {bound.Port}。请使用上面的本机地址。";
        return "请在业务应用中使用上面的本机地址。";
    }

    private Node AccessDetails()=>Imported is not { } a?T("正在更新…"):
        a.Withdrawn?Box("stack form",Info("服务名称",a.Share.Name),Info("来源",state.NameOf(a.Share.Peer)),
            Warning("对方已停止共享，本机入口已关闭。原设置已保留，对方重新共享后可从可用服务再次连接。"),
            Button("查看共享",()=>Discover(a.Share.Peer,quick:false),Link2,true),
            Button("删除",()=>Confirm("删除映射","将删除已保存的本机设置。",new("remove"){Id=a.Id},"删除"),Trash2,danger:true)):
        a.Share.Network is { } net ? NetworkDetails(a.Id,a.Share.Name,net,a,null):
        a.Share.Bundle!=null ? BundleDetails(a,null) : Box("stack form",Info("服务名称",a.Share.Name),Info("来源",state.NameOf(a.Share.Peer)),
        Info("本机地址",a.Bound??a.Listen,()=>_=CopyAsync(a.Bound??a.Listen)),Info("路径策略",Labels.Mode(a.Mode)),
        Info("协议与版本",$"{a.Share.Protocol.ToUpperInvariant()}  ·  v{a.Share.Revision}"),
        a.Error!=null?Warning(Labels.Event(a.Error)):Note(PortNote(a)),
        InspectionLink(a), a.Source is { } source?Info("仅允许来源",source):Button("编辑本地访问",()=>Open(Sheet.Edit,a.Id),SquarePen),Management(a.Id,a.Enabled));

    private Node ServiceDetails()=>Published is not { } b?T("正在更新…"):
        b.Network is { } net ? NetworkDetails(b.Id,b.Name,net,null,b):
        b.Bundle!=null ? BundleDetails(null,b):Box("stack form",Info("服务名称",b.Name),Info("目标地址",b.Target),
        Info("接收端口",b.SamePort?"优先使用相同端口":"自动分配"),
        Info("协议与版本",$"{b.Protocol.ToUpperInvariant()}  ·  v{b.Revision}"),
        Info("授权设备",b.Allow.Length>0?string.Join("、",b.Allow.Select(state.NameOf)):"未共享"),
        Info("有效期",b.Expires==0?"不限时":Labels.LocalTime(b.Expires,"yyyy-MM-dd HH:mm")),
        OfflineButton(b),Button("管理访问权限",()=>Open(Sheet.Permit,b.Id),ShieldCheck),
        b.Allow.Length>0&&b.Enabled&&(b.Expires==0||b.Expires>state.Now)?Button("查看共享码",()=>ShowCode(b.Id),Share2,true):null,Management(b.Id,b.Enabled));

    private void ShowCode(string id)=>_=Execute(new("export"){Id=id},r=>{Open(Sheet.Export);report=r.Read("code");});
    private Node ExportPanel()=>Box("stack form",T("对端可在首页扫码，或通过设备列表查看共享。","paragraph"),
        Button("显示共享二维码",()=>ShowQr("共享码",report,"已授权的设备可在首页扫码查看服务。共享码不授予设备访问权限。"),PairIcon,true),
        Box("code-box",T(report,"small mono light ellipsis")),Note("仅私下传递。组网码会标明虚拟地址和授权网段，所有连接仍需通过对端授权。"),
        Button("复制共享码",()=>_=CopyAsync(report),Copy));
    private Node CodePanel()=>Box("stack form",
        Info("本机地址",$"http://{state.Web}",()=>_=CopyAsync($"http://{state.Web}")),
        T($"仅限本机使用，剩余 {Math.Clamp(loginUntil-state.Now,0,90)} 秒。请勿分享登录码。","paragraph"),
        Box("code-box",T(report,"mono small light")),Button("复制登录码",()=>_=CopyAsync(report),Copy,true));
    private Node ReportPanel()=>Box("stack form",T("以下是将复制的全部内容，不含设备名、地址、密钥及业务载荷。","paragraph"),
        new Arc.Textarea{Value=report,Rows=8,ReadOnly=true,Class="report",Rest=new(){{"aria-label","脱敏诊断内容"}}},
        Button("复制诊断",()=>_=CopyAsync(report),Copy,true));
}
