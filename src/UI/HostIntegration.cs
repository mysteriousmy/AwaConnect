using AwAUI.UI;
using static AwA.Arc.ArcIcons;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private HostSettings? host;
    private HostFirewall? plan;
    private bool hostReading, hostWriting, hostQueued, pendingFirewall, inlineFirewall;
    private int? hostStamp;
    private int hostRequest;
    private string? hostError, reviewedPlan;
    private bool StartRegistered => client.CanManageHost && host?.Service is { Installed: true, Running: false }
        && state.Id.Length == 0;

    // Compare only the fields that can affect a local listener. A one-second
    // traffic refresh must never launch an OS utility, even on busy links.
    internal static int ListenerStamp(Snapshot s)
    {
        var check = new HashCode();
        check.Add(s.Id);
        check.Add(s.Personal.Transport);
        check.Add(s.PairExchange?.Phase is "listening" or "incoming");
        check.Add(s.DiscoveryPort);
        foreach (int port in s.UdpPorts) check.Add(port);
        foreach (int port in s.Personal.TcpPorts) check.Add(port);
        foreach (var a in s.Accesses)
        {
            if (a.Source == null || !a.Enabled || a.Withdrawn || a.Bound == null) continue;
            check.Add(a.Share.Protocol);
            check.Add(a.Bound);
            check.Add(a.Source);
        }
        return check.ToHashCode();
    }

    private void ObserveHost()
    {
        if (!client.CanManageHost) return;
        int stamp = ListenerStamp(state);
        if (stamp != hostStamp)
        {
            hostStamp = stamp;
            pendingFirewall = false;
            inlineFirewall = false;
            if (view == View.Settings || host != null || state.Id.Length == 0 || state.DiscoveryPort > 0 ||
                state.UdpPorts.Any(p => p > 0) || state.Personal.TcpPorts.Any(p => p > 0) ||
                state.Accesses.Any(a => a.Bound != null && a.Source != null))
                ReadHost();
        }
        TryOfferFirewall();
    }

    private void ReadHost()
    {
        if (!client.CanManageHost) return;
        if (hostReading || hostWriting) { hostQueued = true; return; }
        hostReading = true;
        hostQueued = false;
        int ticket = ++hostRequest;
        _ = InspectAsync(ticket);
    }
    private async Task InspectAsync(int ticket)
    {
        var result = await client.HostAsync(HostAction.Inspect, null, lifetime.Token).ConfigureAwait(false);
        Ui(() =>
        {
            if (ticket != hostRequest) return;
            hostReading = false;
            if (hostQueued) { ReadHost(); return; }
            hostError = result.Ok ? null : HostMessage(result.Error);
            host = result.Data;
            pendingFirewall = host?.Firewall is { Applicable: true, Covers: false } fw && fw.AllowId != reviewedPlan;
            TryOfferFirewall();
            Invalidate();
        });
    }
    private void TryOfferFirewall()
    {
        if (!pendingFirewall || hostReading || hostWriting || busy || !client.IsVisible ||
            host?.Firewall is not { Applicable: true, Covers: false } current) return;
        // Never replace an invitation, confirmation code, or partially filled form.
        if (sheet == Sheet.PairResult) { Invalidate(); return; }
        if (sheet != Sheet.None) return;
        ShowFirewall(current);
    }
    private void ShowFirewall(HostFirewall fw)
    {
        reviewedPlan = fw.AllowId;
        pendingFirewall = false;
        plan = fw;
        if (sheet == Sheet.PairResult) inlineFirewall = true;
        else Open(Sheet.Firewall);
        Invalidate();
    }
    private void DismissFirewall()
    {
        if (inlineFirewall) { inlineFirewall = false; issue = null; Invalidate(); }
        else CloseSheet();
    }
    private static string HostMessage(string? code) => code switch
    {
        "permission_denied" or "cancelled" => "未获得系统授权。可在本机终端使用 awaconnect 操作。",
        "service_credentials" or "service_logon_failed" => "请检查 Windows 账号密码和「作为服务登录」权限。PIN 无法用于注册服务。",
        "service_stopped" or "service_start_failed" => "无法启动系统服务，请检查程序路径和系统服务日志。",
        "service_install_failed" or "service_unavailable" => "系统服务不可用。请检查系统服务管理器和本机账号权限。",
        "service_conflict" => "此名称已有其他系统服务，请在系统中核对。未覆盖原服务。",
        "login_conflict" => "已有启动项冲突，请先核对或关闭原来的登录自启。",
        "service_installed" => "已安装开机服务，登录时只需选择是否打开界面。",
        "login_unavailable" or "desktop_missing" => "无法注册登录启动项，请检查安装位置与当前用户的配置目录。",
        "firewall_changed" => "端口或网络范围已变化，请重新查看并确认。",
        "firewall_inactive" => "防火墙当前未运行，无需放行。",
        "firewall_conflict" or "firewall_unsupported" or "firewall_failed" => "请在系统防火墙中检查已有规则。程序无法自动应用此次修改。",
        "no_listeners" => "没有正在等待入站连接的端口。",
        "unsafe_path" => "请检查安装路径、数据目录的所有者和访问权限。",
        "host_timeout" => "读取系统设置超时，请稍后重试。",
        _ => "无法完成系统操作，请检查本机服务版本和系统权限。"
    };

    private async Task ChangeHost(HostAction action)
    {
        if (!client.CanManageHost || busy || hostWriting) return;
        bool preview = action is HostAction.ShowPrivate or HostAction.ShowPublic;
        string? approval = action switch
        {
            HostAction.AllowPrivate or HostAction.AllowPublic => plan?.AllowId,
            HostAction.RemoveRules => plan?.RemoveId,
            _ => null
        };
        int ticket = ++hostRequest;
        hostReading = false;
        hostWriting = true;
        issue = null;
        busy = true;
        Invalidate();
        var result = await client.HostAsync(action, approval, lifetime.Token).ConfigureAwait(false);
        Ui(() =>
        {
            if (ticket != hostRequest) return;
            hostWriting = false;
            busy = false;
            if (preview && result.Data?.Firewall is { } fw)
            {
                plan = fw;
                Invalidate();
                if (hostQueued) ReadHost();
                return;
            }
            if (result.Ok)
            {
                if (approval != null) reviewedPlan = host?.Firewall?.AllowId;
                if (inlineFirewall) DismissFirewall();
                else if (sheet is Sheet.SystemService or Sheet.LoginItem or Sheet.Firewall or Sheet.RemoveRules)
                    CloseSheet();
                Notify(action switch
                {
                    HostAction.Install when result.Data?.Service is { Running: false } => "已安装，下次开机自动运行。当前后台保持连接。",
                    HostAction.Install or HostAction.InstallNow => "已安装系统服务",
                    HostAction.Start => "已启动系统服务",
                    HostAction.Stop => "已停止系统服务",
                    HostAction.Uninstall => "已卸载系统服务，设备数据已保留",
                    HostAction.AllowPrivate or HostAction.AllowPublic => "已保存永久防火墙规则",
                    HostAction.RemoveRules => "已移除本机配置对应的防火墙规则",
                    _ => "已更新登录自启设置"
                });
            }
            else
            {
                if (sheet == Sheet.None) Notify(HostMessage(result.Error), true);
                else Error(HostMessage(result.Error));
                if (result.Error == "firewall_changed") plan = null;
            }
            ReadHost();
            _ = RefreshAsync();
            Invalidate();
        });
    }

    private static string FirewallName(HostFirewall fw) => fw.Manager switch
    {
        "windows" => "Windows 防火墙",
        "mac" => "macOS 应用防火墙",
        "ufw" => "UFW",
        "firewalld" => "firewalld · " + fw.Zone,
        "nftables" => "nftables",
        "off" => "防火墙未运行",
        "unsupported" => "请在系统防火墙中核对",
        "unknown" => "未能读取防火墙状态",
        _ => "未知防火墙"
    };
    private static string FirewallSummary(HostFirewall fw)
    {
        string name = FirewallName(fw);
        if (!fw.Supported) return name;
        if (!fw.Active) return name + " · 已关闭";
        if (fw.Owned && fw.Covers)
            return name + (fw.Manager == "mac" ? " · 已授权后台应用" : fw.Matches ? " · 已永久放行私网" : " · 已永久放行公网");
        if (fw.Owned) return name + " · 已保存，端口有变化";
        return name + (fw.Ports.Length > 0 ? " · 有入站端口待核对" : " · 当前无需放行");
    }
    private static string ServiceSummary(HostService svc) => svc switch
    {
        { Conflict: true } => "存在同名服务，未接管",
        { Supported: false } => "当前环境没有可用的服务管理器",
        { Outdated: true } => "安装位置或版本已变化，可重新注册",
        { Running: true } => "运行中 · 开机自动连接",
        { Installed: true } => "已安装 · 系统服务未运行",
        _ => "开机运行设备服务，无需先登录桌面"
    };
    private Node HostPanel()
    {
        var panel = Box("panel padded", Section("启动与防火墙",
            LinkButton("host-refresh", hostReading ? "检查中…" : "重新检查", ReadHost)));
        if (hostError != null) panel.Children.Add(Warning(hostError));
        if (host is not { Service: { } svc, Firewall: { } fw } info)
        {
            if (hostError == null) panel.Children.Add(T("正在读取本机设置…", "small muted"));
            return panel;
        }
        Node Row(string name, string text, string action, Action click, bool disabled = false) =>
            Box("row setting-row", Box("stack grow tight", T(name, "strong"), T(text, "small muted")),
                Button(action, click, disabled: disabled || hostWriting || hostReading));
        panel.Children.Add(Row("系统服务", ServiceSummary(svc), svc.Installed ? "管理" : "安装",
            () => Open(Sheet.SystemService), !svc.Supported || svc.Conflict));
        panel.Children.Add(Row("登录自启", info.Login switch
        {
            "agent" => "登录后仅启动设备服务",
            "desktop" => "登录后打开 AwaConnect",
            "off" => "关闭",
            "conflict" => "已有其他启动项，请手动核对",
            _ => "无法读取登录启动项"
        }, "设置", () => Open(Sheet.LoginItem), info.Login is "conflict" or "unavailable"));
        panel.Children.Add(Row("入站防火墙", FirewallSummary(fw), "管理", () => ShowFirewall(fw)));
        return panel;
    }

    private Node ServiceForm()
    {
        if (host?.Service is not { Supported: true, Conflict: false } svc)
            return Warning("请在系统服务管理器中核对 AwaConnect。");
        var body = Box("stack form", Info("服务名称", svc.Name), T(ServiceSummary(svc), "strong"));
        if (host.Login == "agent" && !svc.Installed)
        {
            body.Children.Add(Note("当前已设置登录后启动后台。请先关闭此启动项，避免设备服务重复运行。"));
            body.Children.Add(Button("设置登录自启", () => Open(Sheet.LoginItem)));
            return body;
        }
        void Add(string label, HostAction action, bool primary = false, bool danger = false) =>
            body.Children.Add(Button(label, () => _ = ChangeHost(action), primary: primary, danger: danger, disabled: busy));
        if (!svc.Installed || svc.Outdated || OperatingSystem.IsWindows())
        {
            body.Children.Add(Note("以当前系统账号运行，保留设备身份、配对和共享。服务安装后，关掉界面仍可连接。"));
            if (OperatingSystem.IsWindows())
                body.Children.Add(Warning("安装时请在 Windows 凭据窗口输入账号密码。系统服务管理器会保存登录信息，并为此账号授予「作为服务登录」权限。卸载时保留此账号权限。"));
            else body.Children.Add(T("请将程序留在开机时可访问的固定位置。", "small muted"));
        }
        if (svc.Installed)
        {
            body.Children.Add(Warning("停止、重新安装或卸载服务会中断由它维持的连接。卸载保留本机数据与永久防火墙规则。"));
            if (!svc.Running) Add("启动系统服务", HostAction.Start, true);
            if (svc.Outdated || OperatingSystem.IsWindows()) Add("重新安装服务", HostAction.Install);
            if (svc.Running) Add("停止系统服务", HostAction.Stop);
            Add("卸载系统服务", HostAction.Uninstall, danger: true);
        }
        else if (state.Id.Length > 0)
        {
            body.Children.Add(T("当前后台已在运行。立即切换会短暂断开连接。", "paragraph"));
            Add("安装，下次开机接管", HostAction.Install, true);
            Add("安装并立即切换", HostAction.InstallNow);
        }
        else Add("安装并启动", HostAction.Install, true);
        if (busy) body.Children.Add(T("等待系统确认…", "small muted"));
        return body;
    }

    private Node LoginForm()
    {
        var body = Box("stack form", T("选择当前用户登录桌面后的操作。更改将在下次登录时生效。", "paragraph"));
        void Add(string key, string label, HostAction action)
        {
            bool current = host?.Login == key;
            body.Children.Add(Button(current ? label + " · 当前" : label, () => _ = ChangeHost(action),
                primary: current, disabled: busy || current));
        }
        if (host?.Service?.Installed == true)
            body.Children.Add(Note("已安装系统服务，开机时会启动后台。可以另选登录后打开桌面界面。"));
        if (host?.DesktopAvailable == true) Add("desktop", "打开桌面界面", HostAction.LoginDesktop);
        if (host?.Service?.Installed != true) Add("agent", "只运行后台", HostAction.LoginAgent);
        Add("off", "关闭登录自启", HostAction.LoginOff);
        return body;
    }

    private Node FirewallForm(bool invitation = false)
    {
        var fw = plan;
        Action back = invitation ? DismissFirewall : CloseSheet;
        if (fw == null) return Box("stack form", Button("返回", back));
        var body = Box("stack form", Info("本机防火墙", FirewallName(fw)));
        if (fw.Applicable)
        {
            if (fw.Manager == "mac")
                body.Children.Add(Warning("macOS 按应用放行。确认后，系统将永久允许设备服务接收入站连接，涵盖该应用的所有监听端口。"));
            else
            {
                bool direct = fw.Ports.Any(p => !p.Discovery && p.Source == null);
                if (direct)
                    body.Children.Add(Choices("直连范围", fw.Public ? "public" : "private", v =>
                    {
                        if (!busy && fw.Public != (v == "public"))
                            _ = ChangeHost(v == "public" ? HostAction.ShowPublic : HostAction.ShowPrivate);
                    }, ("private", "仅私网"), ("public", "包含公网")));
                if (fw.Public && direct) body.Children.Add(Warning("允许互联网设备向下方直连端口发起连接。局域网发现和指定来源的入口仍受限制。"));
                else body.Children.Add(Note(fw.Manager == "windows" ?
                    "仅放行专用和域网络的私有地址。公用网络配置文件仍会拦截。" :
                    "仅允许来自私有地址的连接。局域网入口仍限制指定来源。"));
                foreach (var group in fw.Ports.GroupBy(p => (p.Protocol, p.Family, p.Discovery, p.Source, p.Destination)))
                {
                    var p = group.Key;
                    var label = p.Discovery ? "局域网发现" : p.Source != null ? "局域网入口" : p.Protocol == "udp" ? "QUIC 直连" : "TCP 直连";
                    body.Children.Add(Info(label + " · IPv" + p.Family, p.Protocol.ToUpperInvariant() + " " +
                        string.Join("、", group.Select(x => x.Port))));
                    if (p.Source != null) body.Children.Add(T(p.Source + " → " + p.Destination, "mono small muted"));
                }
            }
            body.Children.Add(T(fw.Owned ? "确认后会替换本机配置原有的规则。规则在重启后仍有效。" :
                "仅添加本机入站规则，重启后仍保留。可随时在设置中移除。", "small muted"));
            body.Children.Add(Actions(fw.Matches ? "已永久放行" : "永久放行",
                () => _ = ChangeHost(fw.Public ? HostAction.AllowPublic : HostAction.AllowPrivate),
                disabled: fw.Matches, back: fw.Matches ? "返回" : "暂不放行", goBack: back));
        }
        else
        {
            body.Children.Add(Note(fw.Active && fw.Supported ? "当前没有需要放行的入站端口。" :
                fw.Manager == "off" ? "当前未启用防火墙，AwaConnect 不会修改系统开关。" :
                "请在系统防火墙中核对现有策略。当前不会自动写入规则。"));
            body.Children.Add(Button("返回", back));
        }
        if (!invitation && fw.Owned && fw.Supported)
            body.Children.Add(Button("移除本机规则", () => Open(Sheet.RemoveRules), danger: true, disabled: busy));
        return body;
    }
}
