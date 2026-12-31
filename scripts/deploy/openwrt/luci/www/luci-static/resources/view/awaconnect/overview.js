'use strict';
'require view';
'require rpc';
'require ui';
'require poll';

const methods = {
    status: [], start: [], stop: [], enable: [], disable: [],
    invite: ['days'], accept: ['code'], cancel: [],
    share: ['app', 'name', 'host', 'port', 'peer', 'minutes', 'samePort'], unshare: ['id'],
    web_enable: [], web_code: [], web_disable: [],
    lan_routes: [], lan_share: ['peer','routes','preserve','protocols','inbound','name','days'],
    lan_edit: ['id','routes','preserve','protocols','inbound','revision'],
    lan_plan: ['id'], lan_start: ['id','hash','boot'], lan_stop: ['id'],
    firewall_allow: ['zone','ports'], firewall_remove: ['zone']
};
const api = {};
for (const method in methods)
    api[method] = rpc.declare({ object: 'awaconnect', method, params: methods[method], reject: true });

const zh = /^zh/i.test(document.documentElement.lang || navigator.language);
function t(en, cn) { return zh ? cn : en; }

// A peer controls its display name. Never pass peer text through innerHTML.
function el(tag, cls, ...children) {
    const node = document.createElement(tag);
    if (cls) node.className = cls;
    for (const child of children)
        if (child != null) node.append(child);
    return node;
}
const row = (...items) => el('div', 'awa-row', ...items);
const note = text => el('small', 'awa-note', text);
const stack = (...items) => el('div', 'awa-stack', ...items);
const actions = (...items) => el('div', 'awa-actions', ...items);
const card = (title, ...items) => el('section', 'awa-card', el('h3', '', title), ...items);
const style = [
    '.awa{--awa-accent:#11998c;--awa-border:rgba(128,145,166,.32);display:grid;gap:14px;min-width:0;color:inherit}',
    '.awa .awa-card,.awa .awa-hero{padding:16px 20px;border:1px solid var(--awa-border);border-radius:12px;min-width:0}',
    '.awa .awa-hero{background:linear-gradient(114deg,#142b44,#104f59);color:#ecfffb;border:none;padding:22px}',
    '.awa .awa-hero small{color:#bcdfde;opacity:1}.awa .awa-hero strong{font-size:1.4em;color:#fff}',
    '.awa h3{margin:0 0 10px;padding:0;border:none;background:none;font-size:1.12em;font-weight:600;color:inherit}',
    '.awa .awa-row,.awa .awa-actions{display:flex;flex-wrap:wrap;align-items:center;gap:10px}',
    '.awa .awa-row{padding:9px 0;justify-content:space-between}.awa .awa-row+.awa-row{border-top:1px solid var(--awa-border)}',
    '.awa .awa-stack{display:grid;gap:4px;overflow-wrap:anywhere;min-width:0}.awa .awa-actions{gap:7px}',
    '.awa .awa-note{display:block;line-height:1.55;font-size:.93em;opacity:.82;overflow-wrap:anywhere}',
    '.awa .awa-primary{background:#087f75!important;border:1px solid #087f75!important;color:white!important;text-shadow:none}',
    '.awa .btn{margin:0;border-radius:7px;white-space:normal;min-height:32px}',
    '.awa .awa-hero .awa-primary{background:#7cf1d9!important;border-color:#7cf1d9!important;color:#0f343e!important}',
    '.awa .awa-led{display:inline-block;border-radius:100%;width:10px;height:10px;background:#ffbf65;margin-right:8px}',
    '.awa .awa-on{background:#59e4c2;box-shadow:0 0 0 4px #64e5cc1c}',
    '.awa label{display:grid;gap:5px;margin:0;float:none;width:100%}.awa label input,.awa label select{width:100%!important;max-width:100%}',
    '.awa label.awa-boot{display:flex;align-items:center;gap:10px;width:auto;color:inherit;cursor:pointer;padding:7px 0}',
    '.awa .awa-boot input[type=checkbox]{appearance:auto;width:19px!important;height:19px;margin:0;accent-color:#7cf1d9;cursor:pointer}',
    '.awa .awa-hero .btn{background:#dfeeed;color:#13313d;border-color:#dfeeed;text-shadow:none}',
    '.awa img{width:320px;max-width:100%;height:auto;image-rendering:pixelated;justify-self:center}',
    '.awa code,.awa pre{white-space:pre-wrap;overflow-wrap:anywhere;word-break:break-all;font-size:1em;padding:.6em}',
    '.awa textarea{box-sizing:border-box;width:100%;resize:vertical;min-height:5em;font:inherit;line-height:1.5;padding:.45em}',
    '.awa .awa-hops{max-height:34vh;overflow:auto}.awa summary{cursor:pointer;color:var(--awa-accent);font-weight:600}',
    '.awa .awa-modal-actions{display:flex;justify-content:flex-end;flex-wrap:wrap;gap:.6em}',
    '.awa .awa-value{font-variant-numeric:tabular-nums;font-weight:600;font-size:1.08em}',
    '@media(max-width:600px){.awa .awa-card,.awa .awa-hero{padding:12px}.awa .awa-actions{flex-wrap:wrap}.awa .btn{padding:5px 9px}}'
].join('\n');

const errors = {
    ports_changed: t('Listeners changed. Review the current list before approving.', '监听端口已变化，请重新核对后再放行。'),
    invalid_subnet: t('Enter private IPv4 addresses or /16 to /32 networks.', '请填写私有 IPv4 地址或 /16 至 /32 网段。'),
    too_many_subnets: t('Limit each grant to 64 networks and each adapter to 256 routes.', '每条授权最多 64 个网段，每张网卡最多 256 条出口规则。'),
    subnet_overlap: t('Check for overlapping routes.', '请检查是否存在重叠的网段。'),
    invalid_routing: t('Extra protocols and inbound access require a return route.', '扩展协议和内网主动访问需要保留源 IP 及回程路由。'),
    invalid_protocols: t('Use up to 32 IP protocol numbers, 1–254.', '请填写 1 至 254 的 IP 协议号，最多 32 项。'),
    gateway_unavailable: t('Check explicit LAN routes and next hops. Review mixed adapter types with awa-network show over SSH.', '检查明确的内网路由和下一跳。混合组网请通过 SSH 用 awa-network show 核对。'),
    config_changed: t('The routes changed. Review them again.', '配置已变化，请重新核对。'),
    boot_disabled: t('Enable Start on boot for the device service first.', '请先启用设备服务的开机启动。'),
    boot_conflict: t('Check other saved startup approvals over SSH first.', '请先通过 SSH 核对其他保存的启动授权。'),
    pin_failed: t('Running now. Could not save the startup approval.', '本次已启动，但开机启动授权保存失败。'),
    adapter_denied: t('Check TUN, nftables, IPv4 forwarding and running adapters.', '请检查 TUN、nftables、IPv4 转发和已启动的网卡。'),
    firewall_inactive: t('The requested fw4 zone is unavailable.', '此 fw4 防火墙区域未运行。'),
    firewall_busy: t('Apply or discard pending firewall edits first.', '请先保存或撤销防火墙中尚未应用的更改。'),
    firewall_conflict: t('An unrelated firewall entry uses this name.', '防火墙中已有同名配置，未修改。'),
    firewall_failed: t('Rule update failed. Check your fw4 configuration.', '未能修改规则，请检查 fw4 配置。'),
    agent_unavailable: t('Start the service and try again.', '请先启动设备服务，再重试。'),
    service_failed: t('Check the system log for service errors.', '服务操作失败，请检查系统日志。'),
    pair_mismatch: t('The code does not match. Compare both devices.', '配对码不一致，请核对两台设备。'),
    active_invite: t('Cancel the current invitation before generating a new one.', '请先取消当前邀请再生成新码。'),
    not_ready: t('The request has ended. Refresh and try again.', '请求已结束，请刷新后重试。'),
    port_busy: t('The local port is in use.', '路由器上的端口已被占用。'),
    invalid_name: t('Use a short, unique service name.', '请填写简短且唯一的服务名称。'),
    invalid_target: t('Enter one private IP and a valid port.', '请填写一个内网 IP 和有效端口。'),
    management_target: t('Management endpoints cannot be shared.', '禁止共享 AwaConnect 管理端口。'),
    web_root_unsafe: t('Install awaconnect-web, then restart the service.', '请安装 awaconnect-web，再重启设备服务。')
};
function alertError(error) {
    const code = error && error.message;
    ui.addNotification(null, el('p', '', errors[code] || t('Action failed. Check permissions and service status.', '操作失败，请检查权限和服务状态。')), 'error');
}
function button(text, click, cls) {
    const btn = el('button', 'btn ' + (cls || ''), text);
    btn.type = 'button';
    btn.addEventListener('click', async () => {
        if (btn.disabled) return;
        btn.disabled = true;
        try { await click(); }
        catch (e) { alertError(e); }
        finally { btn.disabled = false; }
    });
    return btn;
}
function select(items, initial) {
    const node = el('select', 'cbi-input-select');
    for (const [value, label] of items) {
        const option = el('option', '', label);
        option.value = value;
        node.append(option);
    }
    if (initial != null) node.value = initial;
    return node;
}
function input(value, limit) {
    const node = el('input', 'cbi-input-text');
    node.value = value;
    node.maxLength = limit;
    node.autocomplete = 'off';
    return node;
}
function modal(title, body, buttons) {
    ui.showModal(title, [el('div','awa',...body,el('div','awa-modal-actions',
        button(t('Close','关闭'), () => ui.hideModal()), ...buttons))]);
}
function confirmAction(title, message, run, destructive) {
    modal(title, [el('div','', message)], [button(t('Confirm','确认'), async () => {
        await run();
        ui.hideModal();
    }, destructive ? 'cbi-button-negative' : 'awa-primary')]);
}
function bytes(n) {
    let unit = 0;
    while (n >= 1024 && unit < 4) { n /= 1024; unit++; }
    return Number(n || 0).toFixed(unit ? 1 : 0) + ' ' + ['B','KiB','MiB','GiB','TiB'][unit];
}

return view.extend({
    handleSave: null,
    handleSaveApply: null,
    handleReset: null,
    load() { return api.status(); },
    async sync() {
        if (this.loading || !this.area.isConnected) return;
        this.loading = true;
        try {
            const status = await api.status();
            this.draw(status);
        }
        finally { this.loading = false; }
    },
    async act(name, ...params) {
        const result = await api[name](...params);
        if (!result || !result.ok) throw new Error(result && result.error);
        await this.sync();
        return result.data || {};
    },
    confirmPair(pair) {
        const code = input('', 9);
        code.placeholder = 'ABCD 1234';
        modal(t('Confirm pairing','确认配对'), [
            el('strong', '', pair.name),
            note(t('Read the eight characters on your other device. Enter them only if you initiated the request.',
                '请在另一台设备上查看 8 位配对码。仅接受你刚刚发起的请求。')),
            el('label','', t('Pairing code','配对码'), code)
        ], [button(t('Reject','拒绝'), async () => { await this.act('cancel'); ui.hideModal(); }, 'cbi-button-negative'),
            button(t('Pair device','确认配对'), async () => {
                if (!/^[0-9a-f]{4} ?[0-9a-f]{4}$/i.test(code.value.trim())) throw new Error('pair_mismatch');
                await this.act('accept', code.value.trim());
                ui.hideModal();
            }, 'awa-primary')]);
        code.focus();
    },
    invitation() {
        const days = select([[1,t('24 hours','24 小时')],[7,t('7 days','7 天')],[30,t('30 days','30 天')]],7);
        modal(t('Pair a device','独立配对'), [
            el('label','',t('Pairing lifetime','配对有效期'),days),
            note(t('The invitation expires in 10 minutes. Pairing does not grant access to any service.',
                '邀请 10 分钟内有效。配对后仍需单独授权共享服务。'))
        ], [button(t('Generate QR','生成二维码'), async () => {
            const result = await this.act('invite', Number(days.value));
            const image = el('img','');
            image.src = 'data:image/png;base64,' + result.image;
            image.alt = t('Private pairing invitation','私密配对邀请');
            modal(t('Scan in AwaConnect','打开 AwaConnect 扫码'), [
                image,note(t('Scan from the Devices page on the same LAN and send the request. Keep this screen private.',
                    '用同一局域网内的手机，在「设备」页扫码并发送请求。请勿转发此码。'))
            ], [button(t('Cancel invitation','取消邀请'),async () => { await this.act('cancel'); ui.hideModal(); })]);
            this.qr = image;
        }, 'awa-primary')]);
    },
    share(devices) {
        const app = select([['moonlight','Moonlight'],['rdp',t('Remote Desktop','远程桌面')],['ssh','SSH'],['smb','SMB'],['vnc','VNC'],['http','HTTP'],['https','HTTPS'],['minecraft','Minecraft'],['tcp',t('Custom TCP','自定义 TCP')],['udp',t('Custom UDP','自定义 UDP')]]);
        const name = input('Moonlight',48);
        const host = input('', 64);
        host.placeholder = '192.168.1.20';
        const port = input('', 5);
        port.type = 'number'; port.min = '1'; port.max = '65535';
        const portBox = el('label','',t('Port','端口'),port);
        const samePort = el('input','');
        samePort.type = 'checkbox';
        const sameBox = el('label','awa-boot',samePort,t('Prefer the same port, otherwise assign one automatically','两端端口一致，不可用时自动分配'));
        const peer = select(devices.map(d => [d.id,d.name + ' · ' + d.id.slice(0,8)]));
        const minutes = select([[30,t('30 minutes','30 分钟')],[120,t('2 hours','2 小时')],[1440,t('24 hours','24 小时')],[10080,t('7 days','7 天')]],120);
        const custom = () => app.value === 'tcp' || app.value === 'udp';
        const change = () => {
            portBox.style.display = custom() ? 'grid' : 'none';
            sameBox.style.display = custom() ? 'flex' : 'none';
            name.value = custom() ? app.value.toUpperCase() : app.options[app.selectedIndex].text;
        };
        app.addEventListener('change', change);
        change();
        modal(t('Share a LAN service','共享内网服务'), [
            el('label','',t('Application','应用'),app),el('label','',t('Name','服务名称'),name),
            el('label','',t('LAN address of the host','服务所在设备的内网 IP'),host),portBox,sameBox,
            el('label','',t('Allow device','授权设备'),peer),el('label','',t('Grant duration','有效期'),minutes),
            note(t('Enter the computer or NAS address. Do not expose the router management page.',
                '请填电脑或 NAS 的内网地址。不要共享路由器管理页。'))
        ], [button(t('Review','核对共享'),() => {
            const addr = host.value.trim();
            const p = custom() ? Number(port.value) : 0;
            if (!addr || (custom() && !(Number.isInteger(p) && p >= 1 && p <= 65535))) throw new Error('invalid_target');
            const label = el('div','awa-stack',el('strong','',name.value.trim()+' · '+app.options[app.selectedIndex].text),
                el('code','',addr + (p ? ':' + p : '')), el('span','',peer.options[peer.selectedIndex].text + ' · ' + minutes.options[minutes.selectedIndex].text));
            const prefer = custom() && samePort.checked;
            if (prefer) label.append(note(t('Preferred receiver port: ', '接收端优先使用端口 ') + p));
            confirmAction(t('Allow access','确认授权'),label,() =>
                this.act('share',app.value,name.value.trim(),addr,p,peer.value,Number(minutes.value),prefer));
        },'awa-primary')]);
    },
    lan(devices, service) {
        const net = service && service.net, policy = (net && net.routing) || {};
        const name = input(service ? service.name : 'LAN',48);
        const peer = select(devices.map(d => [d.id,d.name + ' · ' + d.id.slice(0,12)]),service && service.allow[0]);
        const routes = el('textarea','cbi-input-text');
        routes.rows = 3;
        routes.maxLength = 1800;
        routes.spellcheck = false;
        routes.placeholder = '172.24.10.0/24, 172.24.30.25/32';
        if (net) routes.value = [net.subnet,...(policy.routes || [])].join(', ');
        const days = select([[1,t('1 day','1 天')],[7,t('7 days','7 天')],[30,t('30 days','30 天')],[0,t('Until revoked','直到撤销')]],7);
        const choices = actions(button(t('Choose from router','从路由表选择'),async () => {
            const list = (await this.act('lan_routes')).routes || [];
            choices.replaceChildren(note(t('Tap to add an address range. Review each selection.', '点击添加所需网段，保存前请逐项核对。')));
            for (const e of list) {
                choices.append(button(e.range + ' · ' + e.dev + (e.via ? ' → ' + e.via : ''),() => {
                    const value = routes.value.trim();
                    if (!value.split(/[,，;；\s]+/).includes(e.range))
                        routes.value = value ? value + ', ' + e.range : e.range;
                }));
            }
            if (!list.length) choices.append(note(t('No eligible networks found. Enter the addresses manually.', '没有可选条目，请手动填写。')));
        }));
        const preserve = el('input',''), inbound = el('input','');
        preserve.type = inbound.type = 'checkbox';
        preserve.checked = !!policy.preserveSource;
        inbound.checked = !!policy.allowInbound;
        const mode = select([['standard',t('TCP, UDP and ping','TCP、UDP 和 Ping')],['select',t('Protocol numbers','按 IP 协议号')],['all',t('All supported IP protocols','所有支持的 IP 协议')]],
            !policy.protocols || policy.protocols === 'standard' ? 'standard' : (policy.protocols === 'all' ? 'all' : 'select'));
        const numbers = input(mode.value === 'select' ? policy.protocols : '1,6,17,47',127);
        const custom = el('label','',t('IP protocol numbers, not ports','IP 协议号，非端口号'),numbers);
        const advanced = el('div','awa-stack',
            note(t('Route each client’s virtual /32 back through this gateway. Custom protocols require non-overlapping addresses.',
                '请让内网经此网关返回每位客户端的虚拟 /32 地址。扩展协议要求网段不冲突。')),
            el('label','',t('IP protocols','IP 协议'),mode),custom,
            el('label','awa-boot',inbound,t('Allow these LAN hosts to initiate connections to this client','允许授权网段内的主机主动访问此客户端')));
        const refresh = () => {
            advanced.style.display = preserve.checked ? 'grid' : 'none';
            custom.style.display = mode.value === 'select' ? 'grid' : 'none';
        };
        preserve.addEventListener('change',refresh); mode.addEventListener('change',refresh); refresh();
        const more = el('details','',el('summary','',t('Advanced routing','高级路由')),
            el('label','awa-boot',preserve,t('Preserve the client’s virtual IP','保留客户端源 IP')),advanced);
        more.open = preserve.checked;
        const heading = service ? t('Edit LAN access','编辑内网授权') : t('Share subnets','共享内网网段');
        modal(heading,[
            service ? el('strong','',service.name + ' · ' + service.allow[0].slice(0,12)) : el('label','',t('Name','名称'),name),
            el('label','',t('Private IPv4 subnets or hosts','私有 IPv4 网段或主机'),routes),
            note(t('Paste CIDRs or just the AllowedIPs line. Leave out keys. The gateway itself stays private.',
                '可粘贴多个网段或单独一行 AllowedIPs，请勿粘贴密钥。此授权不含网关本身。')),
            choices, service ? null : el('label','',t('Allow device','授权设备'),peer),
            service ? note(t('The current session will stop. Both devices must review changes.', '修改将断开此授权的当前连接，双方需要重新核对。')) :
                el('label','',t('Grant duration','有效期'),days),more
        ], [button(t('Review','核对共享'),() => {
            const list = routes.value.trim(), keep = preserve.checked;
            if (!list || list.length > 1800 || list.split(/[\r\n]+/).some(s => s.includes('=') && !/^\s*AllowedIPs\s*=/i.test(s)))
                throw new Error('invalid_subnet');
            const protocols = !keep ? 'standard' : mode.value === 'select' ? numbers.value.replace(/\s*,\s*/g,',').trim() : mode.value;
            if (!protocols || (keep && mode.value === 'select' && !/^\d+(,\d+)*$/.test(protocols))) throw new Error('invalid_protocols');
            const reverse = keep && inbound.checked;
            const summary = el('div','awa-stack',el('strong','',name.value.trim() + ' → ' +
                (service ? service.allow[0].slice(0,12) : peer.options[peer.selectedIndex].text)),
                el('code','',list),note((keep ? t('Preserve source','保留源 IP') : 'SNAT') + ' · ' + protocols +
                    (reverse ? t(' · LAN can initiate',' · 内网可主动访问') : t(' · Client initiates',' · 仅客户端发起'))),
                service ? null : note(days.options[days.selectedIndex].text));
            modal(t('Confirm LAN access','确认内网授权'),[summary],[
                button(t('Save and review adapter','保存并核对网卡'),async () => {
                    const result = service ? await this.act('lan_edit',service.id,list,keep,protocols,reverse,net.revision) :
                        await this.act('lan_share',peer.value,list,keep,protocols,reverse,name.value.trim(),Number(days.value));
                    ui.hideModal();
                    await this.lanPlan(result.id);
                },'awa-primary')]);
        },'awa-primary')]);
    },
    async lanPlan(id) {
        const plan = await this.act('lan_plan',id);
        const boot = el('input',''); boot.type = 'checkbox';
        modal(t('Review LAN adapter','核对内网网卡'), [
            note(t('Review all peers, destinations and next hops on this adapter. Verify a return route for every native source.',
                '请核对本次网卡上的所有设备、网段及下一跳。保留源 IP 时请确认每条回程路由可用。')),
            el('pre','awa-hops',plan.review),el('label','awa-boot',boot,t('Start this approved adapter on boot','开机时启动此次核准的网卡')),
            note(t('Enable device autostart first. Changes to peers or routes need a new approval.',
                '如需自启，请先勾选设备服务的开机启动。设备或出口路由变化后需重新核准。'))
        ],[button(t('Start adapter','启动网卡'),async () => {
            await this.act('lan_start',id,plan.hash,boot.checked);
            ui.hideModal();
        },'awa-primary')]);
    },
    async webLogin(endpoint) {
        const result = await this.act('web_code');
        const port = Number(endpoint.split(':').pop());
        const hint = 'ssh -N -L 127.0.0.1:' + port + ':127.0.0.1:' + port + ' root@' + location.hostname;
        const token = el('code','',result.code);
        modal(t('Local web console','独立 Web 控制台'), [
            note(t('On your computer, forward the router loopback port over SSH. Keep the terminal open.',
                '在管理电脑上执行 SSH 端口转发，保持终端打开。')),
            el('pre','',hint),
            note(t('Open this address on that computer. Enter the single-use code within 90 seconds.',
                '在同一台电脑打开下列地址，90 秒内输入一次性登录码。')),
            el('code','','http://127.0.0.1:' + port + '/'),token
        ], [button(t('New code','换一个码'),() => this.webLogin(endpoint),'awa-primary')]);
        window.setTimeout(() => { token.textContent = t('Expired','已过期'); }, 90000);
    },
    firewall(fw, write) {
        const panel = card(t('Inbound firewall','入站防火墙'),
            note(fw.active ? t('fw4 is active. Only review blocked connections. Rules persist until you remove them.',
                '检测到 fw4 正在运行。仅在直连受阻时按需放行，保存的规则会永久保留，直至手动移除。') :
                t('fw4 is inactive. Saved rules will apply when it starts.', 'fw4 未运行。已保存的规则将在启动后生效。')));
        for (const zone of ['lan','wan']) {
            const item = fw[zone];
            if (!item || (item.state === 'unavailable' && !item.owned)) continue;
            const ports = fw.ports.split(' ').filter(s => s && (zone === 'lan' || !s.startsWith('discovery'))).join(' ');
            const display = parts => parts.split(' ').filter(Boolean).map(s => {
                const [kind,port] = s.split(':');
                return kind === 'discovery4' ? t('Discovery UDP ','局域网发现 UDP ') + port :
                    kind.slice(0,3).toUpperCase() + ' (IPv' + kind.slice(-1) + ') ' + port;
            }).join(' · ');
            const current = item.allowed && item.allowed.split(' ').sort().join(' ') === ports.split(' ').sort().join(' ');
            const label = item.state === 'accept' ? t('Zone accepts input','区域已允许入站') :
                current ? t('Rules saved','已保存规则') : t('Check if blocked','直连不通时可检查');
            const buttons = actions();
            if (write && item.state === 'review' && !current && ports) {
                const title = t('Allow inbound on ','允许入站 · ') + zone.toUpperCase();
                buttons.append(button(t('Review ports','核对端口'),() => {
                    const hint = zone === 'wan' ?
                        t('Public traffic can reach these AwaConnect listeners. Use only if you need a public entry point.',
                            '这些 AwaConnect 端口将允许外网访问。只在确需公网入口时开启。') :
                        t('Devices in the LAN zone can reach these listeners.', 'LAN 区域内的设备将能访问以下端口。');
                    modal(title, [el('div','',hint),el('code','',display(ports)),
                        note(t('Replaces our rules in this zone permanently. Remove them here when no longer needed, including before uninstalling.',
                            '仅替换本应用在该区域的规则，重启和停止服务后仍保留。不再使用或卸载前，请在此移除。'))],
                        [button(t('Allow permanently','永久放行'),async () => {
                            await this.act('firewall_allow',zone,ports); ui.hideModal();
                        },zone === 'wan' ? 'cbi-button-negative' : 'awa-primary')]);
                }));
            }
            if (write && item.owned)
                buttons.append(button(t('Remove rules','移除规则'),() => confirmAction(
                    t('Remove rules · ','移除规则 · ')+zone.toUpperCase(),
                    t('This can interrupt a direct connection.', '可能中断正在使用的直连。'),
                    () => this.act('firewall_remove',zone),true)));
            panel.append(row(stack(el('b','',zone.toUpperCase() + ' · ' + label),
                note(item.allowed ? display(item.allowed) : display(ports))),buttons));
        }
        return panel;
    },
    draw(status) {
        const snapshot = JSON.stringify(status);
        if (this.last === snapshot) return;
        this.last = snapshot;
        const live = !!(status.agent && status.agent.ok);
        const d = live ? status.agent.data : {};
        const write = this.canWrite && !status.unavailable;
        const update = (label, method, primary) => write ? button(label, () => this.act(method), primary ? 'awa-primary' : '') : null;
        const danger = (label, message, method, ...args) => write ? button(label,
            () => confirmAction(label, message, () => this.act(method, ...args), true)) : null;
        const boot = el('input','');
        boot.type = 'checkbox';
        boot.checked = !!status.enabled;
        boot.disabled = !write;
        boot.addEventListener('change', async () => {
            boot.disabled = true;
            try { await this.act(boot.checked ? 'enable' : 'disable'); }
            catch (e) { boot.checked = !!status.enabled; alertError(e); }
            finally { boot.disabled = !write; }
        });
        const hero = el('div','awa-hero',row(stack(
            el('strong','',el('span',live ? 'awa-led awa-on' : 'awa-led'),'AwaConnect'),
            note(live ? d.name + '  ·  v' + d.version + '  ·  ' + t('Running','运行中') :
                t('Service stopped or unavailable','服务未运行或暂不可用'))),
            actions(button(t('Refresh','刷新'), () => this.sync()),
                live ? danger(t('Stop','停止'),t('This disconnects all active sessions.','将中断路由器上的全部连接。'),'stop')
                    : update(t('Start','启动'),'start',true))),
            row(el('label','awa-boot',boot,t('Start on boot','开机自启')),
                note(t('Applies at the next router boot.', '下次路由器开机时生效。'))));
        const sections = [hero];
        if (status.unavailable) sections.push(note(t('Waiting for the router…', '正在等待路由器响应…')));
        else if (!write) sections.push(note(t('Read-only access','当前账号仅可查看状态')));
        if (status.firewall && (status.firewall.ports || (status.firewall.lan && status.firewall.lan.owned) ||
            (status.firewall.wan && status.firewall.wan.owned)))
            sections.push(this.firewall(status.firewall,write));
        if (live) {
            const pair = d.pair || {};
            const pending = pair.phase === 'incoming';
            const listening = pair.phase === 'listening';
            const standalone = d.network === 'independent' || d.phase === 'unpaired' || d.phase === 'pair_expired';
            const states = {
                connected:t('Connected','已连接'), connecting:t('Connecting','正在连接'),
                interrupted:t('Interrupted','连接中断'), failed:t('Connection failed','连接失败'),
                online:t('Online','在线'), disconnected:t('Disconnected','未连接'),
                paired:t('Paired','已配对'), direct:t('Direct available','可尝试直连'),
                offline:t('Offline','离线'), verify:t('Unverified','待核验'), expired:t('Expired','配对已过期')
            };
            const peers = d.devices || [];
            const trusted = peers.filter(p => p.trusted && p.state !== 'expired');
            const peerName = id => {
                const peer = peers.find(p => p.id === id);
                return peer ? peer.name : String(id).slice(0,8);
            };
            const devices = card(t('Devices','设备'),
                row(stack(standalone ? t('Independent pairing','独立配对') : t('Managed by the center','已加入中心'),
                    note('↓ ' + bytes(d.received) + '   ↑ ' + bytes(d.sent))),
                actions(write && pending ? button(t('Review request','核对配对请求'),() => this.confirmPair(pair),'awa-primary') : null,
                    listening || pending ? danger(t('Cancel invitation','取消邀请'),t('Invalidate this QR code?','使此次邀请失效？'),'cancel') :
                    write && standalone && (!peers.length || d.phase === 'pair_expired') ?
                        button(t('Pair a device','独立配对'),() => this.invitation(),'awa-primary') : null)));
            if (pending) devices.append(note(t('Request from ','以下设备申请配对　') + pair.name));
            else if (listening) devices.append(note(t('Waiting for a scan. Cancel to create another invitation.', '等待扫码。需要新码时，请先取消本次邀请。')));
            else if (!peers.length) devices.append(note(t('No device yet. Start with your phone on the same LAN.', '暂无设备。可先用同一局域网内的手机扫码配对。')));
            for (const p of peers)
                devices.append(row(stack(el('b','',p.name),note(p.id.slice(0,12))),
                    el('span','awa-value',(states[p.state] || p.state) + (p.carrier ? ' · ' + p.carrier.toUpperCase() : ''))));
            sections.push(devices);
            const networkLabel = net => {
                const label = ({ classic: 'IPv4', dual: 'IPv4 + IPv6',
                    discovery: t('Dual stack + discovery','双栈与发现'),
                    bridge: t('Isolated bridge','隔离网桥'), exit: t('Public IPv4 exit','公网 IPv4 出口') })[net.kind];
                const range = net.subnet && [net.subnet,...((net.routing || {}).routes || [])].map(cidr => {
                    const alias = cidr === net.subnet ? net.alias : (net.aliases || {})[cidr];
                    return alias ? cidr + ' → ' + alias : cidr;
                }).join(', ') + ((net.routing || {}).preserveSource ? t(' · Return route ', ' · 回程 ') + net.client + '/32' : '');
                return (range ? range + ' · ' : '') + (label || 'IP') + ' · MTU ' + net.mtu + ' · ' +
                    (net.running ? t('Adapter up','网卡已启动') : t('Adapter down','网卡未启动'));
            };
            const services = card(t('Shared LAN services','内网共享服务'),
                row(note(t('Share a single application with a trusted device.', '指定可信设备，只开放所需的应用。')),
                    write && trusted.length ? actions(button(t('Share subnets','共享内网网段'),() => this.lan(trusted)),
                        button(t('Share a service','共享服务'),() => this.share(trusted),'awa-primary')) : null));
            if (!trusted.length) services.append(note(t('Pair or verify a device before sharing.', '请先配对或核验设备。')));
            for (const s of d.services || []) {
                const target = s.net ? networkLabel(s.net) : (s.preset || s.protocol || '').toUpperCase() + ' · ' + s.target;
                const recipients = Array.isArray(s.allow) ? s.allow.map(peerName).join(', ') : '';
                const lan = write && s.net && s.net.subnet && s.net.mesh && s.enabled;
                services.append(row(stack(el('b','',s.name + (s.enabled ? '' : t(' (disabled)','（已停用）'))),
                    note(target + (s.samePort ? t(' · same port preferred', ' · 优先同端口') : '') + (recipients ? ' → ' + recipients : ''))),
                    actions(lan ? button(t('Edit subnets','编辑网段'),() => this.lan(trusted,s)) : null,
                        !lan ? null : s.net.running ? danger(t('Stop adapter','停止网卡'),
                            t('Stop this link and remove its startup approval?', '停止此链路并移除此项的启动授权？'),'lan_stop',s.id) :
                            button(t('Review adapter','核对网卡'),() => this.lanPlan(s.id),'awa-primary'),
                        danger(t('Remove share','取消共享'), t('Stop sharing ','将取消共享「') + s.name +
                            (s.net ? t(' and disconnect this link?', '」并断开此链路，确认继续？') :
                            t(' including all its associated ports?', '」及其全部关联端口，确认继续？')),'unshare',s.id))));
            }
            sections.push(services);
            if (d.accesses && d.accesses.length) {
                const access = card(t('Local entry points','本机入口'));
                for (const a of d.accesses)
                    access.append(row(stack(el('b','',a.name),note(peerName(a.peer))),
                        a.net ? networkLabel(a.net) : a.bound || t('Inactive','未启用')));
                sections.push(access);
            }
            sections.push(card(t('Local web console','独立 Web 控制台'),
                row(stack(d.web || t('Off','未开启'),
                    note(!status.installed ? t('Install the optional awaconnect-web package first.', '请先安装可选的 awaconnect-web 包。')
                        : !d.webAvailable ? t('Restart the service to load the console.', '请重启设备服务以加载控制台。')
                        : t('Loopback only. Connect over SSH. Restarting the service turns it off.', '仅监听回环地址，通过 SSH 访问。重启设备服务后自动关闭。'))),
                    actions(d.web && write ? button(t('Get login code','获取登录码'),() => this.webLogin(d.web),'awa-primary') : null,
                        d.web ? update(t('Turn off','关闭控制台'),'web_disable') :
                            d.webAvailable && status.installed ? update(t('Enable console','开启控制台'),'web_enable',true) : null))));
            if (this.qr && this.qr.isConnected && !listening) {
                this.qr = null;
                if (pending && write) this.confirmPair(pair);
                else ui.hideModal();
            }
        } else {
            if (this.qr && this.qr.isConnected) { this.qr = null; ui.hideModal(); }
            sections.push(note(t('Start the service to see devices and shares. This page refreshes automatically.',
                '启动服务后即可查看设备及共享服务。本页会自动刷新。')));
        }
        this.area.replaceChildren(...sections);
    },
    render(initial) {
        this.canWrite = L.hasViewPermission() === true;
        this.area = el('div','awa');
        this.draw(initial);
        poll.add(async () => {
            try { await this.sync(); }
            catch (e) {
                if (this.area.isConnected)
                    this.draw({agent: {ok:false}, unavailable:true});
            }
        },5);
        return el('div','',el('style','',style),this.area);
    }
});
