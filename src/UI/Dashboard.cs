using AwA.Arc;
using AwAUI;
using AwAUI.Svg;
using AwAUI.Threading;
using AwAUI.UI;
using System.Text.Json;
using System.Diagnostics;
using static AwA.Arc.ArcIcons;
using Arc = AwA.Arc;

namespace AwaConnect.UI;

public sealed partial class Dashboard(ControlClient client, IDesktopTitleBar? titleBar = null) : Component
{
    private enum View { Overview, Devices, Mappings, Connections, Diagnostics, Settings }
    private enum Sheet { None, Join, VerifyInstance, VerifyPeer, Device, Create, Publish, Attach, Import,
        Access, Service, Permit, Confirm, Export, WebCode, Report, Identity, Edit, Login, Connection, Relocate, Inspection, Versions, DatagramStats, Presets, NewNetwork, EditLan, Catalog, Connect, Adapter, AccountLogin, Review, QuickShare, Offline,
        PairStart, PairInput, PairView, PairResult, AddressUpdate, Router, Transport, Assistant, AssistantReview, HelperSetup, Transfer,
        PairSending, CodeImage, Scan, SwitchNetwork, ResetDevice, Connecting, SystemService, LoginItem, Firewall, RemoveRules, ReleaseNotes, PathDetails }
    private readonly CancellationTokenSource lifetime = new();
    private readonly NetworkArt art = new();
    private readonly Ref<Element> backdrop = new();
    private readonly Ref<Element> pulse = new();
    private readonly Ref<Element> firstField = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private IDispatcher? dispatcher;
    private IDisposable? toastTimer, animation, settleTimer;
    private View view;
    private Sheet sheet;
    private Snapshot state = new();
    private string? discoveringPeer;
    private bool mobile, compact, shortWindow, busy, reduced, toastWarning;
    private string? toast, issue;
    private double animateUntil, lastFrame;
    private int operation;
    private readonly SemaphoreSlim channel = new(1,1);
    private static readonly (View Page, string Title, SvgDocument Icon)[] Navigation =
    [
        (View.Overview, "网络概览", LayoutGrid), (View.Devices, "我的设备", ArcIcons.Monitor),
        (View.Mappings, "服务映射", Layers), (View.Connections, "当前连接", Link2),
        (View.Diagnostics, "诊断日志", ArcIcons.Activity), (View.Settings, "偏好设置", Settings)
    ];

    private static readonly (View Page, string Title, SvgDocument Icon)[] PersonalNavigation =
    [
        (View.Overview,"我的设备",ArcIcons.Monitor), (View.Mappings,"共享此设备",Share2),
        (View.Connections,"连接记录",Link2), (View.Settings,"设置",Settings)
    ];
    private bool Simple => state.Personal.Simple ?? (state.Center==null || state.Account!=null);
    private (View Page, string Title, SvgDocument Icon)[] Tabs => Simple ? PersonalNavigation : Navigation;

    private readonly string styles = Styles.All + PersonalStyles + titleBar?.StyleSheet + SignalPalette.Css;
    protected override string? GlobalStyleSheet => styles;

    protected override void OnMount()
    {
        dispatcher = Platform.Backend?.Dispatcher;
        if (HostWindow is { } window) titleBar?.Attach(window, Invalidate);
        if (Root is { } root)
        {
            ArcTheme.Attach(root);
            ArcTheme.SetDark(root, true);
            root.LayoutCompleted += AfterLayout;
            UpdateSize(root);
        }
        if (client.RequiresLogin) { state = new() {Phase="auth_required"}; sheet = Sheet.Login; }
        else _ = RefreshAsync(true);
        _ = PollAsync(lifetime.Token);
        Animate(2.1);
        Invalidate();
    }

    protected override void OnUnmount()
    {
        if (Root is { } root) root.LayoutCompleted -= AfterLayout;
        titleBar?.Detach();
        lifetime.Cancel();
        CancelMoonlight();
        CancelCatalogWork();
        ResetPairFields();
        toastTimer?.Dispose();
        animation?.Dispose();
        waveFrame?.Dispose();
        settleTimer?.Dispose();
    }

    private void AfterLayout(UIRoot root)
    {
        if (UpdateSize(root)) InvalidateFromLayout();
    }
    private bool UpdateSize(UIRoot root)
    {
        var size = root.ViewportSize;
        if (size.Width < 1) return false;
        var old=(mobile,compact,shortWindow);
        mobile = size.Width < 760;
        compact = size.Width < 1040;
        shortWindow = size.Height < 520 && !mobile;
        bool resizeQr=sheet is Sheet.PairResult or Sheet.CodeImage && qrViewport!=(size.Width,size.Height);
        qrViewport=(size.Width,size.Height);
        return resizeQr || old != (mobile,compact,shortWindow);
    }

    private void Ui(Action action)
    {
        if (lifetime.IsCancellationRequested) return;
        dispatcher?.Post(() => { if (IsMounted && !lifetime.IsCancellationRequested) action(); });
    }

    private async Task PollAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(1000, token).ConfigureAwait(false);
                if (client.RequiresLogin)
                {
                    if (sheet != Sheet.Login) Ui(() => {
                        if (client.RequiresLogin && sheet != Sheet.Login) ReturnToLogin(Labels.Event("auth_required"));
                    });
                }
                else if (client.IsVisible) await RefreshAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RefreshAsync(bool start = false)
    {
        var token = lifetime.Token;
        // Periodic polls can be skipped. A click on "启动" must survive a
        // simultaneous poll, and normal polling must never undo a manual stop.
        if (start)
        {
            try { await channel.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
        else if (!await channel.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var result = await client.GetStatusAsync(token).ConfigureAwait(false);
            if (start && CanRestart(result.Error))
            {
                await client.StartAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                result = await client.GetStatusAsync(token).ConfigureAwait(false);
            }
            Ui(()=>Update(result.Ok ? result.Data : null,result.Error));
        }
        catch (OperationCanceledException) { }
        catch (JsonException) { Ui(()=>Update(null,"invalid_response")); }
        finally { channel.Release(); }
    }

    private void Update(Snapshot? snapshot, string? error)
    {
        if (client.RequiresLogin)
        {
            if (sheet != Sheet.Login) ReturnToLogin(Labels.Event("auth_required"));
            return;
        }
        if (HandleIdentityChange(snapshot)) return;
        string phase = snapshot?.Phase ?? error ?? "agent_unavailable";
        if (snapshot == null && phase == state.Phase) return;
        bool changed = phase != state.Phase;
        var previous=state;
        state = snapshot ?? new Snapshot { Phase=phase };
        if (snapshot!=null) ObserveVideo(previous);
        if (snapshot!=null) UpdateExchange(previous);
        if (snapshot!=null) UpdateCatalog(previous);
        if (snapshot!=null) SyncPreferences(snapshot);
        if (snapshot!=null && LocalCodeOnly && state.Account is not {Pending:true,Code:{Length:8}})
            CloseSheet();
        if (sheet is Sheet.PairResult or Sheet.PairView or Sheet.PairSending or Sheet.CodeImage && pairExpires > 0 && state.Now >= pairExpires)
        {
            CloseSheet();
            Notify("二维码或邀请已过期，请重新生成",true);
        }
        if (Simple && (view is View.Devices or View.Diagnostics)) view=View.Overview;
        if (sheet == Sheet.WebCode && (state.Web == null || state.WebCodeId != selected || state.Now >= loginUntil))
        {
            CloseSheet();
            Notify("登录码已失效，需要时可重新获取");
        }
        ObserveHost();
        if (snapshot is not null) art.Sample(snapshot);
        if (changed || state.Sessions.Length > 0 && state.Sessions.Length != previous.Sessions.Length) Animate(1.8);
        if (changed || sheet is Sheet.None or Sheet.Service or Sheet.Access or Sheet.Device or Sheet.WebCode
            or Sheet.Offline or Sheet.Connection or Sheet.Inspection or Sheet.DatagramStats or Sheet.Adapter or Sheet.Catalog or Sheet.Connecting or Sheet.PathDetails or Sheet.Transport or Sheet.Router) Invalidate();
    }

    private async Task Execute(Request command, Action<Reply> success)
    {
        if(busy)return;
        var round=++operation;
        busy=true; issue=null;
        Invalidate();
        await channel.WaitAsync().ConfigureAwait(false);
        Reply response;
        try { response=await client.SendAsync(command,lifetime.Token).ConfigureAwait(false); }
        finally { channel.Release(); }
        Ui(()=>
        {
            if (round!=operation)return;
            busy=false;
            if (client.RequiresLogin && sheet!=Sheet.Login)
            {
                ReturnToLogin(command.Op != "logout" ? Labels.Event("auth_required") :
                    response.Ok ? null : "本页已退出。未确认服务端已注销，可在设备上执行 awaconnect web-lock。");
                return;
            }
            if(response.Ok) success(response);
            else if(sheet==Sheet.None) Notify(Labels.Event(response.Error),true);
            else issue=Labels.Event(response.Error);
            Invalidate();
            if(response.Ok) _=RefreshAsync();
        });
    }

    private void Apply(Request request,string message) => _ = Execute(request,_=>{CloseSheet();Notify(message);});
    private bool DesktopStartup => titleBar != null && state.Id.Length == 0;
    private bool CanRestart(string? code) =>
        code is ("agent_unavailable" or "agent_start_failed" or "agent_start_timeout" or "agent_blocked"
            or "agent_missing" or "service_stopped" or "keystore_unavailable" or "foreground_denied") && client.CanStart;

    private void Refresh()
    {
        if(StartRegistered) Open(Sheet.SystemService);
        else if(CanRestart(state.Phase) || state.Phase == "agent_missing")
        {
            if (DesktopStartup)
            {
                state = new();
                Invalidate();
            }
            _=RefreshAsync(true);
        }
        else if(!state.Online && state.Center!=null) _=Execute(new("reconnect"),_=>Notify("正在重新连接"));
        else { _=RefreshAsync(); Animate(1.5); }
    }

    private void Navigate(View next)
    {
        if(client.RequiresLogin)return;
        view=next;
        pathFilter="";
        shownSessions=20;
        CloseSheet();
        if(view==View.Overview) Animate(1.8);
        if(view==View.Settings) ReadHost();
        Invalidate();
    }

    private void Notify(string text,bool warning=false)
    {
        toastTimer?.Dispose();
        toast=text;
        toastWarning=warning;
        toastTimer=Root?.Clock?.Schedule(TimeSpan.FromSeconds(2.8),()=>{toast=null;Invalidate();});
        Invalidate();
    }

    private async Task CopyAsync(string value)
    {
        if(string.IsNullOrWhiteSpace(value))return;
        try
        {
            bool copied=await Platform.Clipboard.SetTextAsync(value,lifetime.Token);
            Ui(()=>Notify(copied?"已复制到剪贴板":"无法访问系统剪贴板",!copied));
        }
        catch(Exception e) when (e is not OutOfMemoryException) {Ui(()=>Notify("无法访问系统剪贴板",true));}
    }

    private void Animate(double seconds)
    {
        if(reduced || view!=View.Overview || sheet!=Sheet.None)return;
        animateUntil=clock.Elapsed.TotalSeconds+seconds;
        animation ??= Root?.Clock?.ScheduleFrame(NextFrame);
    }

    private void NextFrame()
    {
        animation=null;
        double seconds=clock.Elapsed.TotalSeconds;
        if (!IsMounted || !client.IsVisible || seconds>animateUntil || reduced || view!=View.Overview || sheet!=Sheet.None)return;
        if (seconds-lastFrame>=.015)
        {
            lastFrame=seconds;
            art.Motion=(float)(seconds*.19);
            if (pulse.Current is DrawingSurfaceElement surface) surface.InvalidatePaint();
        }
        animation=Root?.Clock?.ScheduleFrame(NextFrame);
    }

    private static Div Box(string css,params ReadOnlySpan<Node?> content)
    {
        var div=new Div{Class=css};
        foreach(var item in content) if(item!=null)div.Children.Add(item);
        return div;
    }
    private static Text T(string text,string css="")=>new(text){Class=css};
    // Only cache immutable CSS. A rendered node belongs to a single parent.
    private static readonly string?[] IconStyles = new string?[33];
    private static string IconSize(int size)
    {
        static string Style(int pixels)=>$"width: {pixels}px; height: {pixels}px; flex-shrink: 0;";
        return (uint)size < IconStyles.Length ? IconStyles[size] ??= Style(size) : Style(size);
    }
    private static Svg Glyph(SvgDocument glyph,int size=18,string css="")=>new(glyph){Class=css,Width=size,Height=size,
        Style=IconSize(size)};
    private static Div Space()=>Box("spacer");
    private static Div Dot(string color="mint")=>Box("dot "+color);
    private static Div Mark(int size=36)=>Box("mark",new DrawingSurface(NetworkArt.Logo){Width=size,Height=size});
    private static Div Click(string id,string label,string css,Action click,params ReadOnlySpan<Node?> children)
    {
        var view=Box(css,children);
        view.Id=id;
        view.Role=Role.Button;
        view.TabIndex=0;
        view.AriaLabel=label;
        view.OnClick=e=>{e.StopPropagation();click();};
        view.OnKeyDown=e=>{
            if(e.Key is "Enter" or " " or "Space"){e.StopPropagation();e.PreventDefault();click();}
        };
        return view;
    }

    private static Node IconButton(string id, SvgDocument icon,string label,Action action,string style="icon-btn") =>
        Click(id,label,"click "+style,action,Glyph(icon,17));
    private static Node Button(string title,Action click,SvgDocument? icon=null,bool primary=false,bool danger=false,bool disabled=false) =>
        new Arc.Button
        {
            Class="awa-button "+(danger?"danger":primary?"primary":"secondary"),
            Variant=danger?ButtonVariant.Danger:primary?ButtonVariant.Primary:ButtonVariant.Secondary,
            Disabled=disabled, IsPressScaleEnabled=true,OnClick=e=>{e.StopPropagation();click();},
            Children=[Box("row button-inner",icon!=null?Glyph(icon,16):null,T(title,"btn-label"))]
        };
    private static Node LinkButton(string id,string title,Action click)=>
        Click(id,title,"click link",click,T(title),Glyph(ChevronRight,14));
    private static Node LinkButton(string id,string title,Action click,SvgDocument icon)=>
        Click(id,title,"click row link",click,Glyph(icon,15),T(title,"small"));

    protected override Node Build()
    {
        var app=Box("awa"+(mobile?" phone":"")+(compact?" compact":"")+(shortWindow?" short":"")+(reduced?" quiet":""));
        var viewport=Box("safe-viewport "+(preferences.Dark?"night":"day")+" ac-"+hue.Key+(reduced?" no-motion":""),app);
        app.OnKeyDown=e=>{
            if(e.Key=="Escape" && sheet!=Sheet.Login && (!busy || sheet==Sheet.Connecting))
            {
                if(pairZoom)TogglePairZoom();else CloseSheet();
                e.StopPropagation();
            }
        };
        if(client.RequiresLogin || sheet==Sheet.Login)
        {
            app.Children.Add(LoginPage());
            return viewport;
        }
        var body = Box("frame",mobile?null:Sidebar(),Box("main",Header(),Body(),mobile?BottomBar():null));
        app.Children.Add(body);
        if(wavePhase<1)app.Children.Add(new DrawingSurface(DrawWave){Class="theme-wave",Ref=waveRef});
        if(sheet!=Sheet.None)app.Children.Add(Overlay());
        if(toast!=null)app.Children.Add(Box("toast row",toastWarning?Glyph(TriangleAlert,18,"fg-amber"):Glyph(CircleCheck,18,"fg-mint"),T(toast)));
        titleBar?.AddControls(app, sheet != Sheet.None);
        return viewport;
    }

    private Div Sidebar()
    {
        var logo=Mark();
        var brand=Box("brand row",logo,compact?null:T("AwaConnect","wordmark"));
        titleBar?.BindCaption(brand,logo,sidebar:true);
        var nav=Box("sidebar",brand);
        foreach(var item in Tabs)
        {
            if(item.Page==View.Settings&&!shortWindow)nav.Children.Add(Space());
            nav.Children.Add(NavItem(item.Page,item.Title,item.Icon));
        }
        if(shortWindow)return nav;
        nav.Children.Add(Box("side-divider"));
        nav.Children.Add(Click("this-device","本机身份","click row account",()=>Open(Sheet.Identity),
            Box("device-avatar",Glyph(Laptop,19,"fg-mint")),
            compact?null:Box("stack tight grow",T(state.Name.Length==0?"本机":state.Name,"small strong ellipsis"),
                T(Simple ? state.Account?.Account ?? (state.Independent&&state.Phase=="paired"?"独立配对":StatusLabel)
                    : state.Id.Length>0?Labels.Short(state.Id):"尚未连接","micro dim mono ellipsis")),
            compact?null:Glyph(ChevronRight,14,"muted")));
        return nav;
    }

    private Node NavItem(View page,string title,SvgDocument glyph)
    {
        bool selected=view==page;
        int count=page switch{ View.Connections=>state.ActiveSessions, _=>0 };
        return Click("nav-"+page,title,"click nav row"+(selected?" active":""),
            ()=>Navigate(page),Glyph(glyph,mobile?20:18),
            compact&&!mobile?null:T(mobile?page switch{
                View.Overview=>Simple?"设备":"概览",View.Devices=>"设备",View.Mappings=>Simple?"共享":"映射",
                View.Connections=>"连接",View.Diagnostics=>"诊断",_=>"设置"}:title,"nav-title"),
            !compact&&count>0?Space():null,!compact&&count>0?Box("counter",T(count.ToString())):null);
    }
    private Node BottomBar()
    {
        var bar=Box("bottom row");
        foreach(var tab in Tabs)bar.Children.Add(NavItem(tab.Page,tab.Title,tab.Icon));
        return bar;
    }
    private Node Header()
    {
        var button=Simple || state.Independent && (!Joined || view==View.Overview) ? PersonalAction() : state.Phase switch{
            "unpaired"=>Button("加入实例",()=>Open(Sheet.Join),Plus,true),
            "pending"=>Button("核对指纹",()=>Open(Sheet.Identity),Fingerprint),
            "revoked"=>Button("查看身份",()=>Open(Sheet.Identity),Fingerprint),
            "agent_unavailable" or "keystore_unavailable" or "foreground_denied"=>Button("重试",Refresh,RefreshCw),
            _=>Button(mobile?"添加":"添加映射",()=>Open(Sheet.Create),Plus,true)
        };
        var logo=mobile?Mark(27):null;
        var bar=Box("topbar row",logo,T(Tabs.First(p=>p.Page==view).Title,"title"),Space(),
            compact?null:Box("row sync",Dot(state.Online||state.Devices.Any(p=>state.LinkTo(p).Connected)?"mint":"amber"),
                T(state.Online?$"已同步  {Labels.LocalTime(state.LastSync)}":StatusLabel,"small muted")),
            view==View.Overview&&state.Id.Length>0 ? IconButton("scan-any",PairIcon,client.CanScanPair?"扫一扫":"识别二维码",ScanAny):null,
            DesktopStartup || CanRestart(state.Phase) ? null : IconButton("refresh",RefreshCw,"刷新",Refresh),
            DesktopStartup && view == View.Overview ? null : Box("divider-v"),
            DesktopStartup && view == View.Overview ? null : button);
        titleBar?.BindCaption(bar,logo);
        return bar;
    }

    private Node Body()
    {
        var content=view switch
        {
            View.Overview when Simple||state.Independent=>PersonalDevices(),
            View.Mappings when Simple=>PersonalSharing(),
            View.Overview=>Overview(),
            View.Devices=>DevicesPage(),
            View.Mappings=>MappingsPage(),
            View.Connections=>SessionsPage(),
            View.Diagnostics=>DiagnosticsPage(),
            _=>SettingsPage()
        };
        var viewport=Box("viewport",content);
        viewport.Key=(view,Simple);
        return viewport;
    }
}
