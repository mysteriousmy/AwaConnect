using AwAUI.UI;
using static AwA.Arc.ArcIcons;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private AccessAttempt? Latest(string route) => state.Attempts.FirstOrDefault(x => x.Route == route);

    private static string AttemptTitle(AccessAttempt? value) => value switch
    {
        null => "等待首次访问",
        { Error: "target_refused" } => "目标连接失败",
        { Error: "canceled" } => "访问已取消",
        { Error: "forbidden" } => "未获得授权",
        { Error: not null } => "访问异常",
        { ReplyUs: not null } => "已收到返回",
        { TargetUs: not null } => "尚无返回",
        { Finished: true } => "访问已结束",
        _ => "正在连接"
    };

    private Node InspectionLink(Access access)
    {
        var last = Latest(access.Id);
        string status = access.Error != null ? "监听异常" : !access.Enabled ? "已停用" : AttemptTitle(last);
        return Click("inspect-route", "访问诊断", "row click inspection-link",
            () => Open(Sheet.Inspection, access.Id),
            Glyph(Activity, 17, "fg-mint"), T("访问诊断", "strong"), Space(),
            T(status, last?.Error != null || access.Error != null ? "small fg-amber" : "small muted"),
            Glyph(ChevronRight, 15, "muted"));
    }

    private Node InspectionPanel()
    {
        if (Imported is not { } access) return Warning("映射已移除。");
        var last = Latest(access.Id);
        var peer = state.Devices.FirstOrDefault(d => d.Id == access.Share.Peer);
        var target = state.NameOf(access.Share.Peer);
        string protocol = access.Share.Protocol.ToUpperInvariant();
        var header = Box("row",
            Box("tile blue", Glyph(ArrowDownUp, 18)),
            Box("stack grow tight", T(access.Share.Name, "strong ellipsis"),
                T($"{target}  ·  {protocol}", "small muted ellipsis")),
            T(AttemptTitle(last), last?.Error != null ? "small fg-amber" : "small fg-mint"));

        string? action = null;
        if (access.Error != null) action = Labels.Event(access.Error);
        else if (!access.Enabled) action = "映射已停用。请先启用本地访问。";
        else if (peer!=null && state.PairExpired(peer)) action = "配对已过期，请重新配对。";
        else if (!state.Online && peer?.Offline!=true) action = state.Independent?"请检查当前配对是否有效。":"控制中心暂未连接，无法申请新的访问许可。";
        else if (peer?.Trusted != true) action = "请先在「我的设备」中核验对端指纹。";
        else if (!peer.Offline && !peer.Approved) action = "中心名册已不包含该设备。请核对其审批状态和设备指纹。";
        else if (!peer.Offline && !peer.Online) action = "对端暂时离线，请检查对端的设备服务。";

        var checks = Box("stack connection-stats", T("当前状态", "small strong"),
            Info("本机端口", access.Bound != null ? "监听中" : "未监听"),
            Info(state.Independent?"当前网络":"控制中心", Labels.Phase(state.Phase)),
            Info("对端设备", peer != null ? state.Presence(peer) : "未同步"),
            Info("本机核验", peer?.Trusted == true ? "已核验" : "未核验"));
        return Box("stack form", header, checks, action != null ? Warning(action) : null,
            last != null ? Timeline(last, protocol == "UDP") :
                Note("从业务应用访问本机端口后，这里会显示最近一次连接的进度。打开此页不会向目标发起请求。"),
            Button("返回本地访问", () => Open(Sheet.Access, access.Id)));
    }

    private static Node Timeline(AccessAttempt last, bool udp)
    {
        var panel = Box("stack connection-stats inspection",
            Box("row inspection-head", T("最近一次访问", "small strong"), Space(),
                T(Labels.LocalTime(last.At), "micro mono muted")));
        bool reached = true;
        void Step(string label, long? elapsed, bool final = false)
        {
            bool done = elapsed.HasValue;
            bool failed = !done && reached && last.Error != null;
            bool waiting = !done && reached && !last.Finished;
            string tone = done ? "step-done" : failed ? "step-fail" : waiting ? "step-wait" : "";
            string status = done ? $"{Labels.Latency(elapsed)} ms" :
                failed ? "未完成" : waiting ? "等待中" : final && reached ? "尚未验证" : "—";
            panel.Children.Add(Box("row inspection-step",
                Box("step-badge " + tone, done ? Glyph(Check, 14) :
                    failed ? Glyph(X, 14) : Dot(waiting ? "periwinkle" : "grey")),
                T(label, done || failed || waiting ? "small light" : "small muted"), Space(),
                T(status, failed ? "small fg-amber" : done ? "small mono fg-mint" : "small muted")));
            if (!final) panel.Children.Add(Box("step-line" + (done ? " complete" : "")));
            reached &= done;
        }
        Step("获得访问许可", last.GrantUs);
        Step(last.Path != null ? Labels.Transport(last.Path,last.Carrier) : "建立加密通道", last.ChannelUs);
        Step(udp ? "准备目标套接字" : "连接目标端口", last.TargetUs);
        Step(udp ? "收到首个数据报" : "收到首个字节", last.ReplyUs, true);
        panel.Children.Add(T("时间从访问本机端口开始累计。", "micro muted inspection-hint"));
        if (last.Error != null) panel.Children.Add(Warning(Labels.Event(last.Error)));
        else if (last is { ReplyUs: null, TargetUs: not null })
            panel.Children.Add(T(udp ? "尚未验证目标是否响应。UDP 需要对端返回数据报。" :
                "已连接目标端口，尚未收到应用数据。", "small muted inspection-hint"));
        return panel;
    }
}
