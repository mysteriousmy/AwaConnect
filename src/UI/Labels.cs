using System.Globalization;

namespace AwaConnect.UI;

public static class Labels
{
    public static string Short(string id) => id.Length <= 16 ? id : string.Concat(id.AsSpan(0,6),"…",id.AsSpan(^6));
    public static string Fingerprint(string id) =>
        string.Join(" ", Enumerable.Range(0, (id.Length + 7) / 8).Select(i => id.Substring(i * 8, Math.Min(8, id.Length - i * 8))));
    public static string LocalTime(long timestamp, string format = "HH:mm:ss") =>
        timestamp is > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(timestamp).ToLocalTime().ToString(format, CultureInfo.InvariantCulture) : "—";
    public static string Elapsed(long seconds) => seconds switch
    {
        < 0 => "—", < 60 => $"{seconds} 秒", < 3600 => $"{seconds / 60} 分 {seconds % 60} 秒",
        < 86400 => $"{seconds/3600} 小时 {seconds%3600/60} 分", _ => $"{seconds/86400} 天 {seconds%86400/3600} 小时"
    };
    public static string Latency(long? us) => us is null ? "—" : us < 100 ? "< 0.1" : (us.Value / 1000d).ToString("0.#", CultureInfo.InvariantCulture);
    public static (string Number, string Unit) Volume(double bytes)
    {
        (double n, string unit) = bytes switch
        {
            >= 1L << 40 => (bytes / (1L << 40), "TiB"),
            >= 1L << 30 => (bytes / (1L << 30), "GiB"),
            >= 1L << 20 => (bytes / (1L << 20), "MiB"),
            >= 1024 => (bytes / 1024, "KiB"),
            _ => (Math.Max(bytes,0), "B")
        };
        return (n.ToString(n >= 100 || unit == "B" ? "0" : "0.#", CultureInfo.InvariantCulture), unit);
    }
    public static string Bytes(double n) { var (a,b)=Volume(n); return $"{a} {b}"; }
    public static string Mode(string name) => name switch
    {
        "direct" => "仅直连", "relay" => "仅中继", _ => "直连优先"
    };
    public static string Path(string path) => path switch { "direct" => "直连", "relay" => "加密中继", "interrupted" => "网络中断", _ => "协商中" };
    public static string Path(Session s) => s.Interrupted?"网络中断 · 等待恢复":(s.Offline?"离线授权 · ":"") + Transport(s.Path,s.Carrier);
    internal static string Transport(string path,string? carrier) => path switch
    {
        "direct" => carrier switch {"tcp"=>"TCP 直连","quic"=>"QUIC 直连",_=>"直连"},
        "relay"=> (carrier switch {"h2"=>"HTTP/2","wss"=>"WSS","quic"=>"QUIC","helper"=>"独立","tcp"=>"TLS",_=>"加密"})+" 中继",
        _=>"协商中"
    };
    public static string Family(string? family) => family switch { "ipv4" => "IPv4", "ipv6" => "IPv6", _ => "—" };
    public static string Phase(string phase) => phase switch
    {
        "paired"=>"独立配对", "pair_expired"=>"配对已失效",
        "online" => "已连接", "starting" => "启动中", "connecting" => "正在连接", "syncing" => "正在同步",
        "pending" => "等待批准", "revoked" => "登记已失效", "unpaired" => "未加入实例",
        "auth_required" => "等待登录", "agent_unavailable" => "服务未运行", "offline" => "已离线",
        "agent_missing" => "缺少服务程序", "agent_blocked" => "启动受限",
        "agent_start_failed" => "启动失败", "agent_start_timeout" => "启动超时", "service_stopped" => "系统服务已停止",
        "keystore_unavailable" => "身份异常",
        "foreground_denied" => "启动受限",
        "center_timeout" or "center_unreachable" => "正在重连", "center_tls" => "证书异常",
        "center_protocol" or "invalid_response" => "协议异常", "rate_limited" => "等待重试", _ => "连接异常"
    };
    public static string Event(string? code) => code switch
    {
        "personal_join"=>"等待在另一台设备或后台确认", "personal_synced"=>"已同步个人设备名单",
        "invalid_credentials"=>"设备账号或密码错误，或此密钥已失效。请使用独立的设备账号",
        "invalid_code"=>"确认码不正确或申请已过期", "personal_disabled"=>"中心未开放个人登录，请在后台设置设备账号",
        "personal_transferred"=>"已迁入个人网络",
        "personal_unavailable"=>"中心暂时不能处理个人登录，请检查地址和中心版本", "pair_expired"=>"配对信息或地址已过期，请重新生成",
        "pair_mismatch"=>"配对信息或指纹与当前邀请不匹配", "invalid_pair"=>"无法校验配对信息，请重新交换",
        "paired"=>"已独立配对", "pair_exported"=>"已生成配对信息", "addresses_updated"=>"对端的地址提示已更新",
        "offline_changed"=>"已更新离线许可", "paths_changed"=>"已更新连接设置","sharing_changed"=>"本机共享开关已更新",
        "sharing_paused"=>"请先开启本机共享", "no_candidates"=>"未发现可用地址，请检查本地网络",
        "offline_denied"=>"没有可用的离线许可", "offline_expired"=>"离线许可已到期或已停用", "unsupported_center"=>"请连接支持离线许可的新版中心",
        "online" => "设备已连接到控制中心", "unpaired" => "请先导入中心生成的邀请",
        "pending" => "等待管理员在中心核对并批准设备",
        "enrolled" => "已提交设备登记", "trusted" => "已固定设备公钥", "untrusted" => "已取消设备信任",
        "certificate_renewed" => "已更新设备证书", "renewal_refused" => "续期被拒绝，请检查设备是否在线、已批准且仍在有效期内",
        "renewal_failed" => "自动续期未完成，稍后将重试。也可在设置中手动续期",
        "published" => "已保存共享服务", "listening" => "本地端口开始监听", "attached" => "已导入共享服务",
        "direct" => "已建立加密直连", "relay" => "已建立加密中继", "disconnected" => "已断开本次连接",
        "removed" => "已删除映射", "enabled" => "已启用映射", "disabled" => "已停用映射",
        "policy_changed" => "已更新授权，使用端需重新导入共享码", "updated" => "已更新映射",
        "web_login" => "本地控制台已登录", "web_disabled" => "此操作仅对开启 Web 的本机服务可用",
        "web_enabled" => "已启用本机 Web 控制台", "web_stopped" => "本机 Web 控制台已关闭",
        "web_already_running" => "Web 控制台已在运行", "web_root_unsafe" => "Web 资源包不可用或与设备数据目录重叠",
        "invalid_name" => "名称限 1 至 48 个字，可使用中文、字母、数字、空格、点、括号、下划线和短横线",
        "identity_changed" or "identity_mismatch" => "设备公钥不匹配，已拒绝连接。请重新核对指纹",
        "keystore_unavailable" => "请先解锁手机并重试。若密钥已丢失，请在中心吊销原设备后重新登记。",
        "foreground_denied" => "Android 暂不允许设备服务启动。请保持应用在前台并重试。",
        "insecure_permissions" or "unsafe_path" => "本机文件权限不安全，请检查数据目录",
        "protected_store" => "无法读取受保护的设备身份，请使用原 Windows 账户",
        "ipc_unavailable" => "本机控制通道不可用，请检查服务账户",
        "invalid_request" => "请检查所填内容、端口与授权期限",
        "wrong_network" => "请先在设置中切换到对应的网络",
        "restart_pending" => "设备服务正在切换，请稍候",
        "profile_unavailable" or "invalid_profile" => "设备配置不可用，请检查数据目录与备份",
        "invalid_invite" => "邀请无效，请选择原始邀请文件或粘贴完整内容",
        "invalid_endpoint" => "中心地址无效，请只填写 HTTPS 主机与端口",
        "endpoint_unchanged" => "新地址和当前地址相同，无需切换",
        "endpoint_changed" => "其他操作已更改地址，请重新核对",
        "relocated" => "已验证并更改中心地址",
        "invite_expired" or "invite_rejected" => "邀请已使用、无效或已过期，请重新生成",
        "instance_mismatch" => "实例指纹不匹配，已停止操作",
        "invalid_share" => "共享码无效，请粘贴以 awa1. 或 awa2. 开头的完整内容",
        "invalid_network" => "请检查虚拟地址、网段、MTU 及授权设备",
        "exit_uid_required" => "出口仅适用于独立的非 root 用户。请填写与设备服务不同的本地用户 UID。",
        "gateway_changed"=>"网关已变化，已暂停自动映射","gateway_mapped"=>"已映射加密直连端口",
        "gateway_first_hop"=>"路由器已映射，上游仍有 NAT",
        "invalid_gateway"=>"无法核对网关或其返回的映射","upstream_nat"=>"路由器上游仍有地址转换，无法确认公网入口",
        "mapping_conflict"=>"端口已有其他映射，未覆盖","gateway_denied"=>"路由器拒绝了自动映射",
        "lan_found"=>"已核验附近设备","lan_unavailable"=>"局域网发现暂不可用",
        "address_collision" => "虚拟地址冲突，请选用独立双机组网或重新注册设备",
        "invalid_subnet" => "请只填写私有 IPv4 地址或 /16 至 /32 的网段。不要粘贴整份配置或默认路由。",
        "too_many_subnets" => "单次共享最多 64 条网段，整张网卡最多 256 条路由。请缩小范围。",
        "invalid_protocols" => "协议号请填 1 至 254 之间的整数，最多 32 个，用逗号分开。",
        "invalid_routing" => "扩展协议和内网主动访问需要保留源 IP。",
        "routing_upgrade_required" => "多网段和高级路由需要两端的设备服务都更新到 0.2.3 或更高版本。",
        "routed_conflict" => "扩展协议需要原始地址。请先解决本机路由重叠，或让网关改用标准协议。",
        "uplink_changed" => "网关出口已经变化。请重新核对网卡和下一跳。",
        "gateway_ambiguous" => "同一网段存在多个出口，暂时不能确定下一跳。",
        "routes_changed" => "内网授权已更新，请在两端重新核对并启动。",
        "invalid_bridge" => "请指定本机私有 IPv4、固定端口和唯一获准来源 IP",
        "invalid_preset" => "此预设需要保留应用的默认端口",
        "discovery_failed" => "未能读取远端服务。请确认双方已相互核验并更新到相同版本",
        "gateway_unavailable" => "此功能需要可用的 Linux 或 OpenWrt 网关，请检查系统支持及转发设置",
        "subnet_overlap" => "地址与现有路由重叠。接收内网时可换用虚拟网段，网卡自身的 IP 冲突时需调整组网地址。",
        "invalid_alias" => "请填写与原网段大小相同的另一个私有网段，仅接收端可设置。",
        "alias_unavailable" => "未找到可用的虚拟网段，请检查现有路由或指定其他私有网段。",
        "alias_changed" => "本机访问网段已更新",
        "forwarding_disabled" => "请先在网关上核对并启用 IPv4 转发",
        "adapter_denied" => "系统未允许创建网卡。请检查权限、驱动和本机路由",
        "vpn_plan_changed" => "无法核对本机后台身份或 VPN 参数，请返回后重新检查连接",
        "vpn_permission" => "未获得 Android VPN 授权。请允许系统连接请求，或检查其他 VPN 是否开启了始终连接",
        "vpn_service_failed" => "未能启动 VPN 前台服务，请回到 AwaConnect 后重试并检查后台限制",
        "vpn_unavailable" => "VPN 未就绪，请检查系统 VPN 状态、地址冲突和本机后台服务",
        "driver_missing" => "缺少匹配的 Wintun 驱动，请使用完整的 Windows 包",
        "windows_update_required" => "系统缺少安全加载 Wintun 所需的更新。请先更新 Windows 并重启，或改用应用映射。",
        "adapter_up" => "虚拟网卡已就绪", "adapter_down" => "虚拟网卡已关闭",
        "adapter_busy" => "已有虚拟网卡运行，请先断开",
        "adapter_unavailable" => "无法启动网卡，请确认系统支持或在本机使用辅助命令",
        "firewall_failed" => "未能设置限定网段的转发规则",
        "reverse_direct" => "由共享端发起的 QUIC 直连已建立",
        "invalid_trust" => "设备指纹无效，请核实后重试",
        "invalid_target" or "invalid_service" => "请输入带端口的本机或私有网络 IP 地址",
        "management_target" => "禁止映射管理接口或本机其他映射的监听端口",
        "invalid_certificate" or "missing_certificate" or "peer_tls" => "对端证书校验失败，已阻止连接",
        "center_tls" => "中心证书校验失败，请检查实例身份与设备时间",
        "center_timeout" => "控制中心未及时响应，请检查网络",
        "connecting" => "正在与控制中心建立加密连接",
        "syncing" => "正在从控制中心同步设备列表",
        "center_unreachable" => "暂时无法连接控制中心，正在重试",
        "peer_protocol" or "center_protocol" or "invalid_response" => "协议不兼容，请检查两端版本",
        "offline" => "控制通道已断开，现有连接仅保留至许可到期",
        "route_changed" => "本机出口地址已变更，旧中继连接已释放",
        "network_available" => "检测到本机网络变化，正在重连控制中心",
        "revoked" => "设备登记被拒绝、吊销或已过期",
        "peer_revoked" => "对端设备已被吊销", "peer_offline" => "对端设备暂时离线",
        "peer_restarted" => "对端服务已重启，旧会话已结束",
        "rate_limited" or "control_busy" or "service_busy" => "请求过于频繁，请稍后再试",
        "invalid_helper"=>"辅助节点名片无效，请检查内容是否完整", "helper_unavailable"=>"辅助节点暂时无法连接",
        "stun_unreachable"=>"探测服务未返回可用的公网地址，请核对地址或停用 STUN 后重试",
        "relay_unavailable"=>"当前没有可用的中继路径，请检查传输偏好或中继设置",
        "peer_unreachable"=>"暂时找不到对端。请交换新地址码。同一 Wi-Fi 下仍看不到时，检查访客网络或 AP 隔离。",
        "transport_disabled"=>"当前路径策略不允许这种连接方式",
        "tcp_unavailable"=>"尚未获取对端的 TCP 监听地址。请确认两端都已允许 TCP 直连。若 UDP 也受限，可先在同一局域网连接或交换新的地址码。",
        "tcp_coordinated"=>"已协调双向 TCP 直连", "share_withdrawn"=>"对方已停止共享，相关本机入口已关闭",
        "relay_unreachable" or "relay_rejected" => "自建中继不可用", "relay_disabled" => "当前配置不允许中继",
        "direct_unreachable" => "直连未成功，请更新地址或在双方开启 TCP 直连",
        "udp_port_busy" => "UDP 端口被占用，请更改端口后重试",
        "connection_lost" => "网络已中断，恢复后可重新连接",
        "connection_timeout" => "暂时无法连接。请检查对端网络、共享状态和可达地址，再重试。",
        "path_timeout" => "路径协商超时", "path_conflict" => "连接策略冲突，请核对连接方式和入口的直连或中继限制",
        "target_refused" => "已到达对端，但无法连接目标。请在对端检查服务地址、端口与运行状态。",
        "moonlight_listener" => "本机 47989 端口未就绪，请检查入口是否启用或被其他应用占用。",
        "moonlight_unreachable" => "没有收到 Sunshine 响应，请打开访问诊断查看失败步骤。",
        "moonlight_response" => "47989 端口返回了异常响应，请在电脑上检查 Sunshine。",
        "forbidden" or "access_denied" => "没有访问权限，请核对授权和映射版本",
        "canceled" => "本次访问已取消",
        "expired" => "授权已到期", "capacity" => "已达到容量上限",
        "unknown_route" => "映射已移除", "unknown_session" => "此连接已结束",
        "not_trusted" => "请先在设备页核验公钥指纹", "already_joined" => "此设备已登记",
        "bundle_pending" => "同组其他端口未就绪，正在等待恢复",
        "port_busy" => "指定端口已被占用，请更换端口", "loopback_only" => "本地端口只允许绑定回环地址",
        "stale_share" => "共享码已过期，请从发布设备导出新版本",
        "config_changed" => "配置已在其他操作中更新。本次未保存，请关闭后重新核对。",
        "save_failed" => "无法保存设置，请检查可用空间和文件权限",
        "interrupted" => "连接已中断", "agent_unavailable" => "无法连接本机服务",
        "auth_required" => "登录码或会话已失效，请从本机获取新登录码",
        "bad_origin" => "管理请求的来源不符合要求", "datagram_too_large" => "UDP 报文超过 16,384 字节，已丢弃",
        _ => "操作未完成，请检查输入和本机服务状态"
    };
}
