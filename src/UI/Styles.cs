namespace AwaConnect.UI;

internal static class Styles
{
    // Animate position and the scrim color independently. Group opacity
    // allocates a page-sized intermediate layer. On the GLES direct path
    // mixing these layers with the window can also clip the whole frame.
    public const string All = """
    @keyframes page-in { from { transform:translateY(6px); } to { transform:translateY(0px); } }
    @keyframes dialog-in { from { transform:translateY(12px); } to { transform:translateY(0px); } }
    @keyframes veil-in { from { background-color:#02071100; } to { background-color:#020711B8; } }
    .page { animation:page-in 175ms ease-out; }
    .modal-veil { animation:veil-in 140ms ease-out; }
    .modal,.toast { animation:dialog-in 180ms ease-out; }
    .quiet .page,.quiet .modal,.quiet .modal-veil,.quiet .toast,.quiet .awa-button { animation:none; transition:none; }
    .safe-viewport {
        width:100%; height:100%; display:flex; flex-direction:column; background-color:var(--ac-base);
        padding-top:env(safe-area-inset-top,0px); padding-right:env(safe-area-inset-right,0px);
        padding-bottom:env(safe-area-inset-bottom,0px); padding-left:env(safe-area-inset-left,0px);
    }
    .awa {
        position:relative; width:100%; flex:1; min-height:0; display:flex; flex-direction:column; overflow:hidden;
        color:var(--ac-ink); background-color:var(--ac-base);
        font-family: "Inter","Segoe UI","AwaConnect Console","AwaConnect Names","PingFang SC","Noto Sans CJK SC","Microsoft YaHei UI",sans-serif;
        font-size:14px; line-height:1.48;
    }
    .frame { position:relative; z-index:0; display:flex; flex-direction:row; width:100%; height:100%; min-width:0; min-height:0; }
    .row { display:flex; flex-direction:row; align-items:center; gap:10px; min-width:0; }
    .stack { display:flex; flex-direction:column; gap:10px; min-width:0; }
    .tight { gap:3px; }
    .grow, .spacer { flex:1; min-width:0; }
    .row.end { justify-content:flex-end; }
    .row.center { justify-content:center; }
    .ellipsis { overflow:hidden; white-space:nowrap; text-overflow:ellipsis; min-width:0; flex-shrink:1; }
    .strong { font-weight:600; }
    .light { color:var(--ac-ink); }
    .small { font-size:13px; }
    .micro { font-size:12px; }
    .tiny { font-size:11px; }
    .mono { font-family:"SF Mono","Consolas","DejaVu Sans Mono","AwaConnect Mono",monospace; }
    .dim { color:var(--ac-subtle); }
    .muted { color:var(--ac-muted); }
    .centered { text-align:center; }
    .fg-mint { color:var(--ac-accent); }
    .fg-blue { color:var(--ac-companion); }
    .fg-amber { color:var(--ac-warning); }
    .paragraph { font-size:14px; line-height:1.8; color:var(--ac-muted); }
    .click { cursor:pointer; transition:background-color 150ms ease,color 150ms ease,border-color 150ms ease; }
    .click:focus-visible { outline:2px solid var(--ac-accent); outline-offset:2px; }
    .click:active { background-color:var(--ac-raised); color:var(--ac-accent-hover); }
    .quiet .click, .quiet .panel { transition:none; animation:none; }
    .sidebar { width:218px; flex-shrink:0; display:flex; flex-direction:column; padding:0 15px 16px; gap:6px;
        background-color:var(--ac-nav); border-right:1px solid var(--ac-edge); overflow-y:auto; scrollbar-width:thin; }
    .brand { height:86px; padding-left:9px; gap:10px; margin-bottom:18px; flex-shrink:0; }
    .wordmark { font-weight:700; font-size:21px; letter-spacing:-0.5px; color:var(--ac-ink); }
    .mark { display:flex; align-items:center; justify-content:center; flex-shrink:0; }
    .nav { padding:0 15px; height:45px; gap:14px; color:var(--ac-muted); border-radius:10px; flex-shrink:0; }
    .nav-title { font-size:14px; font-weight:500; }
    .nav:hover, .account:hover { background-color:var(--ac-hover); color:var(--ac-ink); }
    .nav.active { color:var(--ac-accent); background-color:var(--ac-accent-subtle); }
    .nav.active .nav-title { font-weight:600; }
    .counter { display:flex; justify-content:center; align-items:center; border-radius:6px; min-width:21px;
        font-size:12px; height:21px; background-color:var(--ac-edge); color:var(--ac-muted); }
    .side-divider { height:1px; background-color:var(--ac-edge); margin:11px 5px 8px; }
    .account { padding:10px 7px; gap:10px; border-radius:10px; flex-shrink:0; }
    .main { flex:1; min-width:0; min-height:0; display:flex; flex-direction:column; }
    .topbar { height:85px; gap:14px; flex-shrink:0; padding:0 32px; }
    .title { font-size:24px; font-weight:700; color:var(--ac-ink); letter-spacing:-0.4px; }
    .sync { gap:8px; }
    .dot { width:7px; height:7px; border-radius:4px; flex-shrink:0; }
    .mint { background-color:var(--ac-accent); }
    .grey { background-color:var(--ac-subtle); }
    .amber { background-color:var(--ac-warning); }
    .icon-btn,.mini-btn { display:flex; justify-content:center; align-items:center; padding:0;
        width:34px; height:34px; color:var(--ac-muted); border-radius:9px; flex-shrink:0; }
    .mini-btn { width:26px; height:26px; border-radius:6px; }
    .icon-btn:hover,.mini-btn:hover { color:var(--ac-ink); background-color:var(--ac-hover); }
    .divider-v { width:1px; height:23px; margin-right:4px; background-color:var(--ac-edge); }
    .awa .awa-button { min-height:38px; border-radius:9px; padding:9px 15px; cursor:pointer; font-weight:600;
        border:1px solid var(--ac-stroke); background-color:var(--ac-raised); color:var(--ac-ink); transition:background-color 160ms ease; }
    .awa .awa-button:hover {background-color:var(--ac-hover);}
    .awa .awa-button.primary { border-color:var(--ac-accent); background-color:var(--ac-accent); color:var(--ac-on-accent); }
    .awa .awa-button.primary:hover { border-color:var(--ac-accent-hover); background-color:var(--ac-accent-hover); }
    .awa .awa-button.danger { border-color:var(--ac-danger-edge); background-color:var(--ac-danger-bg); color:var(--ac-danger); }
    .awa .awa-button.danger:hover { background-color:var(--ac-danger-hover); }
    .awa .awa-button:disabled { opacity:1; background-color:var(--ac-raised); border-color:var(--ac-stroke); color:var(--ac-subtle); }
    .button-inner { justify-content:center; gap:7px; }
    .btn-label { font-size:13px; font-weight:600; white-space:nowrap; }
    .link { display:flex; flex-direction:row; align-items:center; gap:4px; color:var(--ac-accent); font-size:13px; }
    .link:hover { color:var(--ac-accent-hover); }
    .viewport { scrollbar-width:thin; scrollbar-color:var(--ac-stroke) var(--ac-base); display:flex; flex-direction:column; flex:1; min-height:0; min-width:0; overflow-y:auto; overflow-x:hidden; }
    .page { width:100%; max-width:1500px; align-self:center; padding:0 32px 32px;
        display:flex; flex-direction:column; gap:20px; flex-shrink:0; }
    .panel { display:flex; flex-direction:column; min-width:0; background-color:var(--ac-paper);
        border:1px solid var(--ac-edge); border-radius:16px; overflow:hidden; flex-shrink:0; }
    .padded { padding:22px 24px; gap:10px; }
    .hero { background-color:var(--ac-inset); border-color:var(--ac-edge); }
    .hero-scene { position:relative; display:flex; flex-direction:column; height:210px; flex-shrink:0;
        justify-content:center; overflow:hidden; }
    .artwork,.backdrop { position:absolute; left:0; top:0; width:100%; height:100%; }
    .hero-intro { position:relative; z-index:2; padding:0 30px; width:57%; gap:9px; align-items:flex-start; }
    .hero-eyebrow { gap:12px; margin-bottom:5px; }
    .hero-tag { color:var(--ac-muted); font-size:12px; font-weight:500; letter-spacing:1.1px; }
    .live-pill { gap:8px; border-radius:16px; padding:4px 12px; background-color:var(--ac-accent-subtle); color:var(--ac-accent); }
    .waiting { background-color:var(--ac-warn-bg); color:var(--ac-warning); }
    .hero-title { font-size:30px; font-weight:700; color:var(--ac-ink); letter-spacing:-0.5px; max-width:100%; }
    .separator { width:1px; height:13px; background-color:#38505B; }
    .detail { gap:8px; }
    .hero-desc { color:var(--ac-muted); font-size:14px; }
    .hero-meta,.key-line { gap:8px; margin-top:10px; color:var(--ac-muted); }
    .key-line { font-size:12px; }
    .key-line:hover { color:var(--ac-accent); }
    .metrics { padding:6px 8px; gap:2px; min-height:97px; border-top:1px solid var(--ac-edge); background-color:var(--ac-paper); }
    .metric { flex:1; flex-shrink:1; display:flex; flex-direction:column; justify-content:center;
        border-radius:10px; padding:10px 21px; gap:3px; }
    .metric:hover { background-color:var(--ac-hover); }
    .metric-label { color:var(--ac-muted); gap:8px; font-size:13px; }
    .metric-value { gap:8px; align-items:baseline; }
    .number { color:var(--ac-ink); font-size:26px; font-weight:600; }
    .unit { color:var(--ac-subtle); font-size:14px; font-weight:500; }
    .split { display:flex; flex-direction:row; gap:20px; min-width:0; flex-shrink:0; align-items:stretch; }
    .section { min-height:26px; gap:8px; margin-bottom:6px; flex-shrink:0; }
    .section-title { font-size:17px; font-weight:600; color:var(--ac-ink); }
    .info-panel,.device-summary { width:36%; }
    .info-panel { gap:14px; }
    .info-panel .link { align-self:flex-start; }
    .security-icon { width:48px; height:48px; border-radius:14px; display:flex; justify-content:center; align-items:center;
        background-color:var(--ac-accent-subtle); margin-bottom:5px; }
    .step { padding:19px 0; gap:14px; border-top:1px solid var(--ac-edge); }
    .step-index,.device-avatar,.tile { width:38px; height:38px; border-radius:11px; flex-shrink:0; color:var(--ac-muted);
        background-color:var(--ac-raised); display:flex; align-items:center; justify-content:center; }
    .step-index { width:29px; height:29px; border-radius:15px; font-size:13px; font-weight:600; }
    .done,.online,.green { color:var(--ac-accent); background-color:var(--ac-accent-subtle); }
    .blue { color:var(--ac-companion); background-color:var(--ac-companion-subtle); }
    .traffic,.device-summary,.routes { padding:20px 23px; }
    .traffic,.device-summary { min-height:236px; }
    .realtime { gap:7px; }
    .realtime .dot { width:6px; height:6px; }
    .rates { gap:26px; margin:8px 0 10px; }
    .rate { gap:6px; align-items:center; }
    .rate-num { font-size:18px; font-weight:600; }
    .peer-rates { gap:13px; margin-top:3px; flex-wrap:wrap; }
    .peer-speed { gap:3px; }
    .peer-spark { width:104px; height:36px; }
    .traffic.peer-history { padding:14px; min-height:204px; }
    .peer-history .rates { flex-wrap:wrap; gap:14px; }
    .peer-history .rate { gap:4px; }
    .peer-history .rate-num { font-size:15px; }
    .phone .peer-rates { gap:8px; }
    .phone .peer-rates .micro { font-size:11px; }
    .plot-row { display:flex; flex-direction:row; flex:1; min-height:78px; gap:6px; }
    .plot-labels { display:flex; flex-direction:column; width:46px; }
    .plot { flex:1; min-width:0; height:100%; min-height:78px; }
    .plot-times { padding-left:52px; justify-content:space-between; margin-top:6px; }
    .peer,.table-row { border-top:1px solid var(--ac-edge); gap:13px; min-height:70px; padding:9px 3px; }
    .peer:hover,.table-row:hover { background-color:var(--ac-hover); }
    .peer.simple { border-top-width:0; min-height:56px; padding:8px 0; gap:11px; }
    .peer.simple .device-avatar { width:36px; height:36px; }
    .inline-title { gap:7px; }
    .online-text { gap:7px; }
    .trust-col { width:76px; text-align:center; }
    .local-peer { padding:8px 0; }
    .routes { padding-bottom:12px; }
    .routes .section { margin-bottom:12px; }
    .table-row { min-height:57px; }
    .table-head { gap:13px; padding:8px 3px; font-size:12px; color:var(--ac-subtle); }
    .table-head .grow { padding-left:2px; }
    .route-name { gap:12px; }
    .route-name .tile { width:33px; height:33px; border-radius:9px; }
    .proto-col { width:11%; }
    .address-col { width:24%; }
    .role-col { width:15%; }
    .state-col { width:14%; gap:8px; }
    .chevron-col { width:16px; }
    .protocol { font-size:11px; color:var(--ac-muted); background-color:var(--ac-raised); font-weight:600; border-radius:5px; padding:3px 7px; }
    .empty { flex:1; padding:27px 12px; gap:9px; align-items:center; justify-content:center; }
    .empty-icon { margin-bottom:3px; color:var(--ac-subtle); }
    .routes .center { padding-bottom:13px; }
    .segments { padding:4px; background-color:var(--ac-inset); border:1px solid var(--ac-edge); border-radius:11px; gap:3px; }
    .tab { color:var(--ac-muted); padding:8px 16px; border-radius:7px; display:flex; justify-content:center; align-items:center; }
    .tab:hover { background-color:var(--ac-hover); color:var(--ac-ink); }
    .tab.chosen { background-color:var(--ac-raised); color:var(--ac-ink); }
    .session { border-top:1px solid var(--ac-edge); padding:15px 0; gap:13px; }
    .session-open { padding:5px 6px; border-radius:9px; }
    .session-open:hover { background-color:var(--ac-hover); }
    .connection-stats { background-color:var(--ac-inset); border:1px solid var(--ac-edge); border-radius:12px; padding:13px 15px; gap:4px; }
    .connection-stats .info-line { padding:3px 0; }
    .subnet-ip { text-align:right; white-space:nowrap; }
    .inspection-link { padding:13px 14px; border-radius:11px; background-color:var(--ac-raised); gap:12px; }
    .inspection-link:hover { background-color:var(--ac-hover); }
    .inspection { gap:0; padding:14px 15px; }
    .inspection-head { margin-bottom:12px; }
    .inspection-step { gap:11px; }
    .step-badge { display:flex; width:23px; height:23px; flex-shrink:0; align-items:center;
        justify-content:center; border-radius:12px; background-color:var(--ac-raised); color:var(--ac-muted); }
    .step-done { background-color:var(--ac-accent-subtle); color:var(--ac-accent); }
    .step-wait { background-color:var(--ac-companion-subtle); color:var(--ac-companion); }
    .step-fail { background-color:var(--ac-warn-bg); color:var(--ac-warning); }
    .step-line { margin:2px 0 2px 11px; width:1px; height:12px; background-color:var(--ac-stroke); }
    .step-line.complete { background-color:var(--ac-accent-edge); }
    .inspection-hint { margin-top:12px; }
    .path-bar { display:flex; flex-direction:row; height:7px; flex-shrink:0; border-radius:4px; overflow:hidden;
        margin:10px 8px 13px 8px; background-color:var(--ac-edge); gap:2px; }
    .path-color { flex-basis:0; height:100%; }
    .connect-progress { gap:12px; padding:16px; border:1px solid var(--ac-accent-edge); border-radius:14px; background-color:var(--ac-accent-subtle); }
    .connect-track { height:5px; border-radius:3px; background-color:var(--ac-accent-edge); overflow:hidden; flex-shrink:0; }
    .connect-track-fill { height:100%; border-radius:3px; background-color:var(--ac-accent); }
    .periwinkle { background-color:var(--ac-companion); }
    .path-category { border-radius:9px; padding:0 10px; min-height:42px; color:var(--ac-muted); }
    .path-category:hover,.path-category.chosen { background-color:var(--ac-hover); color:var(--ac-ink); }
    .session-data { flex-wrap:wrap; gap:9px; color:var(--ac-muted); }
    .event-row,.info-line,.setting-row,.permit-row { padding:13px 0; border-top:1px solid var(--ac-edge); }
    .event-row { gap:14px; }
    .info-line { gap:8px; }
    .management { padding-top:8px; }
    .shared-link { gap:9px; padding:11px 12px; border-radius:9px; background-color:var(--ac-raised); }
    .shared-link:hover { background-color:var(--ac-hover); }
    .modal-veil,.login {
        position:absolute; z-index:20; top:0; left:0; width:100%; height:100%; display:flex;
        align-items:center; justify-content:center; background-color:#020711B8; padding:22px; }
    .modal { scrollbar-width:thin; scrollbar-color:var(--ac-stroke) var(--ac-dialog); width:468px; max-width:100%; max-height:100%; overflow-y:auto; background-color:var(--ac-dialog);
        border:1px solid var(--ac-stroke); border-radius:18px; gap:15px; padding:23px 26px 26px;
        box-shadow:0 22px 68px #00000060; }
    .modal-head { flex-shrink:0; }
    .dialog-title { font-size:21px; font-weight:700; }
    .form { gap:17px; flex-shrink:0; }
    .form .info-line { padding:5px 0; border-top-width:0; }
    .form.network-form { gap:10px; }
    .pair-form { gap:12px; }
    .match-code { align-items:center; gap:6px; padding:17px 12px; background-color:var(--ac-accent-subtle); border:1px solid var(--ac-accent-edge); border-radius:13px; }
    .pair-form .option { padding:13px 15px; }
    .pair-form .actions { padding-top:3px; }
    .qr-paper { align-self:center; align-items:center; justify-content:center; max-width:100%;
        flex-shrink:0; background-color:#FFFFFF; border-radius:9px; overflow:hidden; }
    .qr-actions { gap:15px; flex-wrap:wrap; align-items:center; }
    .qr-tools { justify-content:center; gap:20px; flex-wrap:wrap; }
    .qr-tools .link { gap:5px; }
    .modal.qr-wide { width:818px; }
    .qr-columns { gap:24px; align-items:center; flex-shrink:0; }
    .qr-controls { gap:15px; }
    .modal.qr-zoom,.phone .modal.qr-zoom { width:846px; padding:12px; gap:12px; }
    .awa .modal-veil.qr-full { padding:10px; }
    .awa.desktop .modal-veil.qr-full { padding-top:50px; padding-bottom:10px; }
    .qr-meta { justify-content:space-between; }
    .qr-time { color:var(--ac-accent); font-size:13px; }
    .phone .qr-tools { gap:13px; }
    .phone .pair-form { gap:10px; }
    .phone .pair-form .option { padding:12px; gap:10px; }
    .network-form .permit-row { padding:7px 0; }
    .network-form .field { gap:5px; }
    .network-form .actions { padding-top:3px; }
    .network-form .note { padding:10px 12px; }
    .network-form .connection-stats { padding:10px 12px; }
    .preset-grid { gap:4px; }
    .preset-grid .tab { padding:8px 6px; }
    .field { gap:7px; }
    /* Keep the full inset clickable. Arc puts the editable node inside a frame. */
    .awa .text-input { border-radius:9px; height:44px; min-height:44px; color:var(--ac-ink); background-color:var(--ac-inset);
        border:1px solid var(--ac-stroke); padding:0; font-size:14px; }
    .awa .text-input [data-slot="arc-input-control"] { width:100%; height:100%; padding:9px 12px; }
    .awa .text-input:focus-within { border-color:var(--ac-accent); }
    .option { gap:15px; padding:17px; border:1px solid var(--ac-stroke); background-color:var(--ac-raised); border-radius:12px; }
    .app-offer { border-radius:12px; gap:13px; padding:14px; background-color:var(--ac-raised); border:1px solid var(--ac-stroke); }
    .app-offer .row { gap:10px; }
    .option:hover { background-color:var(--ac-hover); border-color:var(--ac-accent-edge); }
    .note { padding:13px 14px; border-radius:10px; background-color:var(--ac-raised); align-items:flex-start; }
    .warn { background-color:var(--ac-warn-bg); }
    .fingerprint-box { background-color:var(--ac-inset); padding:14px; gap:5px; border-radius:10px; }
    .fp-text { font-size:14px; color:var(--ac-accent); }
    .actions { padding-top:7px; gap:12px; }
    .code-box { padding:14px; background-color:var(--ac-inset); border-radius:10px; }
    .toast { position:absolute; z-index:30; bottom:24px; align-self:center; background-color:var(--ac-raised); color:var(--ac-ink); max-width:90%;
        padding:13px 20px; border:1px solid var(--ac-accent-edge); border-radius:12px; box-shadow:0 12px 42px #00000044; }
    .login { background-color:var(--ac-base); overflow-y:auto; }
    .login-panel { max-width:100%; max-height:100%; width:466px; flex-shrink:0; border-radius:20px; overflow-y:auto; }
    .login-art { height:148px; }
    .login-brand { position:relative; z-index:2; padding:27px; align-items:flex-start; gap:4px; }
    .login-form { padding:26px 30px 31px; }
    .login-panel .login-form { flex-shrink:0; }
    .short .login-art { display:none; }
    .short .login-form { padding:16px 24px; gap:10px; }
    .compact .sidebar { width:78px; padding:0 10px 14px; }
    .compact .sidebar .nav,.compact .brand,.compact .account { justify-content:center; padding:0; }
    .compact .split { flex-direction:column; }
    .compact .info-panel,.compact .device-summary { width:100%; }
    .compact .device-summary { min-height:0; }
    .compact .metric { padding:10px 12px; }
    .compact .state-col { width:auto; }
    .compact .topbar { padding:0 21px; }
    .compact .page { padding:0 21px 24px; gap:16px; }
    .compact .hero-intro { width:65%; padding:0 22px; }
    .compact .hero-title { font-size:26px; }
    .short .sidebar { padding-bottom:5px; gap:3px; }
    .short .sidebar .brand { height:52px; margin-bottom:2px; }
    .short .sidebar .nav { height:42px; }
    .short .topbar { height:60px; }
    .phone .page { padding:0 14px 22px; gap:14px; }
    .phone .topbar { padding:0 15px; height:68px; gap:9px; }
    .phone .title { font-size:20px; }
    .phone .divider-v { display:none; }
    .phone .bottom { flex-shrink:0; height:65px; padding:5px 4px; gap:0; background-color:var(--ac-nav); border-top:1px solid var(--ac-edge); }
    .phone .nav { flex:1; padding:0; gap:3px; height:52px; justify-content:center; flex-direction:column; }
    .phone .nav-title { font-size:11px; }
    .phone .hero-intro { width:82%; padding:0 17px; gap:6px; }
    .phone .hero-scene { height:180px; }
    .phone .hero-title { font-size:23px; }
    .phone .hero-desc { font-size:12px; }
    .phone .hero-meta { gap:6px; }
    .phone .hero-meta .small { font-size:11px; }
    .phone .artwork { width:144%; left:-5%; }
    .phone .metrics { padding:5px; min-height:80px; }
    .phone .metric { padding:9px 3px; align-items:center; }
    .phone .metric-label { font-size:11px; }
    .phone .number { font-size:19px; }
    .phone .unit { font-size:11px; }
    .phone .metric-value { gap:4px; }
    .phone .padded,.phone .traffic,.phone .device-summary,.phone .routes { padding:16px; }
    .phone .session-data { gap:6px; }
    .phone .step { gap:8px; }
    .phone .rate { gap:4px; }
    .phone .rates { gap:12px; }
    .phone .rate-num { font-size:16px; }
    .phone .tab { padding:7px 10px; }
    .phone .modal-veil,.phone .login { padding:10px; }
    .phone .modal,.phone .login-form { padding:17px; }
    .phone .fp-text { font-size:12px; }
    .phone .toast { bottom:75px; }
    """;
}
