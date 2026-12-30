//! The terminal is a thin client. It never edits a profile or stores a
//! password, and it uses the same shortcuts as one-shot command invocations.
use super::*;
use console::{Key, Term};

fn input(prompt: &str) -> Result<String> {
    eprintln!("  {prompt}");
    let text = Term::stdout().read_line()?;
    ensure!(!text.trim().is_empty(), "cancelled");
    Ok(text.trim().to_owned())
}

fn select<T: AsRef<str>>(title: &str, items: &[T]) -> Result<usize> {
    ensure!(!items.is_empty(), "no_match");
    let term = Term::stdout();
    ensure!(term.is_term() && interactive(), "confirmation_required");
    let color = term.features().colors_supported();
    let mut index = 0;
    let mut clear = 0;
    loop {
        let (height, width) = term.size();
        let columns = usize::from(width).saturating_sub(2).clamp(16, 94);
        let count = usize::from(height)
            .saturating_sub(6)
            .clamp(1, 12)
            .min(items.len());
        let first = index / count * count;
        let mut lines = vec![];
        let layout = TerminalRows::new(columns, color);
        let paint = |text, code: &str| layout.line(text, code);
        lines.push(paint(
            format!(
                "  AwaConnect   /   {}    ·    {}",
                env!("CARGO_PKG_VERSION"),
                safe(title)
            ),
            "1;36",
        ));
        lines.push(paint(layout.rule(columns - 4), "2"));
        for (i, entry) in items.iter().enumerate().skip(first).take(count) {
            let prefix = if i != index {
                " "
            } else if layout.legacy {
                ">"
            } else {
                "›"
            };
            lines.push(paint(
                format!("  {prefix}  {:>2}   {}", i + 1, safe(entry.as_ref())),
                if i == index { "1;30;46" } else { "0" },
            ));
        }
        lines.push(paint(layout.rule(columns - 4), "2"));
        lines.push(paint(
            format!(
                "  ↑ ↓  选择     Enter 确认     Esc / q 返回       {} / {}",
                index + 1,
                items.len()
            ),
            "36",
        ));
        if clear != 0 {
            term.clear_last_lines(clear)?
        }
        term.write_line(&lines.join("\n"))?;
        clear = lines.len();
        match term.read_key_raw().context("cancelled")? {
            Key::ArrowUp | Key::Char('k') => index = (index + items.len() - 1) % items.len(),
            Key::ArrowDown | Key::Char('j') | Key::Tab => index = (index + 1) % items.len(),
            Key::Home => index = 0,
            Key::End => index = items.len() - 1,
            Key::Char(c @ '1'..='9') if (c as usize - '0' as usize) <= items.len() => {
                index = c as usize - '1' as usize
            }
            Key::Enter => {
                term.clear_last_lines(clear)?;
                return Ok(index);
            }
            Key::Escape | Key::Char('q') | Key::CtrlC | Key::Unknown => {
                term.clear_last_lines(clear)?;
                bail!("cancelled")
            }
            _ => {}
        }
    }
}

fn device(st: &Value) -> Result<String> {
    let devices: Vec<_> = rows(&st["devices"])
        .iter()
        .filter(|v| v["trusted"] == true)
        .collect();
    if devices.is_empty() {
        println!("  请先添加并核验设备 / Pair or verify a device first");
        bail!("cancelled")
    }
    let mut labels = Vec::new();
    for v in &devices {
        let (state, carrier) = peer_summary(st, v);
        labels.push(format!(
            "{}  ·  {state}  {carrier}   [{}]",
            name(v),
            short(field(v, "id")?)
        ));
    }
    Ok(field(devices[select("选择设备  ·  Devices", &labels)?], "id")?.to_owned())
}

async fn shortcut(root: &Path, op: Shortcut) -> Result<()> {
    // The menu only constructs leaf commands. Box this edge to keep the
    // state on the heap when compiling the static library for small stacks.
    Box::pin(super::run(root, op, false)).await?;
    #[cfg(not(any(target_os = "android", feature = "router")))]
    super::super::host::after_change(root, false).await;
    Ok(())
}

async fn connect(root: &Path, st: &Value) -> Result<()> {
    let peer = device(st)?;
    let catalog = list(root, st, peer.clone(), Mode::Auto, false).await?;
    let items = rows(&catalog["items"]);
    if items.is_empty() {
        println!("  已连通，暂无共享 / Connected, no shares");
        return Ok(());
    }
    let labels = items
        .iter()
        .map(|v| format!("{}   ·   {}", name(v), scope(v)))
        .collect::<Vec<_>>();
    let offer = &items[select("打开共享  ·  Connect", &labels)?];
    if offer["network"].is_object() {
        println!("  {}", scope(offer));
        confirm("Add network? / 确认添加虚拟网络？")?;
    }
    open::connect(root, st, &peer, offer, open::Options::default()).await?;
    #[cfg(not(any(target_os = "android", feature = "router")))]
    super::super::host::after_change(root, false).await;
    Ok(())
}
async fn share(root: &Path, st: &Value) -> Result<()> {
    let id = device(st)?;
    let peer = choose(&st["devices"], "id", Some(&id))?;
    let apps = [
        "Moonlight",
        "SSH",
        "RDP",
        "HTTP",
        "HTTPS",
        "VNC",
        "SMB",
        "Minecraft",
        "TCP / UDP",
    ];
    let choice = select("共享应用  ·  Share", &apps)?;
    let app = match choice {
        8 => input("TCP / UDP   ·   tcp://127.0.0.1:8080")?,
        i => apps[i].to_ascii_lowercase(),
    };
    let same_port = choice == 8
        && select(
            "接收端口  ·  Receiver port",
            &[
                "自动分配 / Automatic",
                "两端端口一致，占用时自动分配 / Prefer same port",
            ],
        )? == 1;
    let duration = match select(
        "有效期  ·  Access duration",
        &["1 小时", "24 小时", "7 天", "长期 / No scheduled expiry"],
    )? {
        0 => Some(3600),
        1 => Some(86400),
        2 => Some(7 * 86400),
        _ => None,
    };
    println!("  {}   →   {}   [{}]", safe(&app), name(peer), short(&id));
    confirm("Share only with this device? / 确认只授权这台设备？")?;
    shortcut(
        root,
        Shortcut::Share {
            app,
            to: vec![id],
            name: None,
            host: None,
            same_port,
            expires: 0,
            duration,
            days: None,
        },
    )
    .await
}
async fn import(root: &Path) -> Result<()> {
    let path = PathBuf::from(input("二维码图片或配对文件  ·  PNG / JPEG / .awapair")?);
    let raw = qr::read(&path)?;
    scan_text(root, raw.clone(), None, None, false, None, false).await?;
    if raw.starts_with("awapair1.") {
        let preview = crate::pairing::inspect(&raw)?;
        let fp = input("请从对方独立核对并输入完整指纹 / Verified fingerprint")?;
        ensure!(fp == preview["fingerprint"], "pair_mismatch");
        if preview["kind"] == "offer" {
            let manual = preview["preferReply"] == true;
            let mut methods = ["直接发送请求  ·  Send request", "回传应答  ·  Return QR"];
            if manual {
                methods.swap(0, 1);
            }
            if select("选择配对方式  ·  Pair", &methods)? == usize::from(manual) {
                scan_text(root, raw, Some(true), Some(fp), false, None, false).await?;
            } else {
                // Use exactly the inspected bytes instead of reopening a path.
                pairing::export(
                    root,
                    Action::PairImport {
                        document: raw,
                        fingerprint: fp,
                        fixed: vec![],
                    },
                    None,
                    None,
                    false,
                )
                .await?;
            }
        } else {
            confirm("Apply verified reply or address update? / 确认导入应答或地址更新？")?;
            call(
                root,
                &Action::PairImport {
                    document: raw,
                    fingerprint: fp,
                    fixed: vec![],
                },
            )
            .await?;
            println!("  已导入 / Imported");
        }
    } else if raw.starts_with("awa1.")
        || raw.starts_with("awa2.")
        || raw.starts_with("awaapprove1.")
        || raw.starts_with("awaverify1.")
        || raw.starts_with("awatransfer1.")
    {
        confirm("Apply this verified code? / 请核对来源和内容，确认应用此码？")?;
        scan_text(root, raw, None, None, true, None, false).await?;
    } else {
        println!("  请按照预览结果使用 auth、join 或 paths / Preview only");
    }
    #[cfg(not(any(target_os = "android", feature = "router")))]
    super::super::host::after_change(root, false).await;
    Ok(())
}

async fn add(root: &Path, st: &Value) -> Result<()> {
    let choices = [
        "生成邀请二维码     New invitation",
        "导入二维码或文件   Import",
        "继续配对           Resume pairing",
        "中心账号登录       Sign in",
        "添加设备二维码     Login QR",
        "显示审批二维码     Approval QR",
        "取消当前邀请       Cancel pairing",
    ];
    let command = match select("配对与账号  ·  Pairing", &choices)? {
        0 => {
            let replace = st["personal"]["inviting"] == true;
            if replace {
                confirm("Replace the current invitation? / 确认作废原邀请？")?;
            }
            Shortcut::Pair {
                days: 7,
                png: None,
                out: None,
                replace,
                peer: None,
                fixed: vec![],
                no_wait: false,
            }
        }
        1 => return import(root).await,
        2 => Shortcut::PairWait {},
        3 => {
            let center = input("管理中心 HTTPS 地址 / 登录二维码文件   Center URL or QR path")?;
            let account = if Path::new(&center).is_file()
                && qr::read(Path::new(&center))?.starts_with("awalogin1.")
            {
                None
            } else {
                Some(input("设备账号   Account")?)
            };
            Shortcut::Auth {
                center,
                account,
                name: None,
                fingerprint: None,
                password_stdin: false,
            }
        }
        4 => Shortcut::Qr {
            kind: Kind::Login,
            item: None,
            png: None,
        },
        5 => Shortcut::Qr {
            kind: Kind::Approval,
            item: None,
            png: None,
        },
        _ => {
            confirm("Cancel pairing? / 确认取消当前配对请求？")?;
            Shortcut::CancelPair {}
        }
    };
    shortcut(root, command).await
}

async fn manage(root: &Path, st: &Value) -> Result<()> {
    let mut entries = Vec::new();
    let mut labels = Vec::new();
    for (list, local) in [("accesses", true), ("services", false)] {
        for row in rows(&st[list]) {
            let detail = if local { &row["share"] } else { row };
            if detail["bundle"]["slot"].as_u64().unwrap_or_default() > 0 || row["withdrawn"] == true
            {
                continue;
            }
            labels.push(format!(
                "{}   {}   ·   {}   {}",
                if local {
                    "本机入口"
                } else {
                    "我的共享"
                },
                name(detail),
                if row["enabled"] == true {
                    "已启用"
                } else {
                    "已停用"
                },
                safe(row["bound"].as_str().unwrap_or(""))
            ));
            entries.push((row, local));
        }
    }
    if entries.is_empty() {
        println!("  没有入口或共享 / No saved mappings");
        return Ok(());
    }
    let index = select("入口和共享  ·  Mappings", &labels)?;
    let (v, local) = entries[index];
    let enabled = v["enabled"] == true;
    let mut items = vec![
        if enabled {
            "停用 / Pause"
        } else {
            "启用 / Resume"
        },
        if local {
            "删除本机入口 / Close"
        } else {
            "撤销共享 / Unshare"
        },
    ];
    if !local {
        items.push("显示共享二维码 / Share QR")
    }
    let op = select(&labels[index], &items)?;
    let id = field(v, "id")?.to_owned();
    if op == 2 {
        return shortcut(
            root,
            Shortcut::Qr {
                kind: Kind::Share,
                item: Some(id),
                png: None,
            },
        )
        .await;
    }
    confirm(&format!("{}   ·   {}  ?", items[op], labels[index]))?;
    let cmd = if op == 1 {
        Action::Remove { id }
    } else if enabled {
        Action::Disable { id }
    } else {
        Action::Enable {
            id,
            if_match: tag(st)?,
        }
    };
    call(root, &cmd).await?;
    println!("  已更新 / Updated");
    Ok(())
}

async fn settings(root: &Path, st: &Value) -> Result<()> {
    let mut v = json!({"op":"paths","ifMatch":field(st,"configTag")?});
    let title = format!(
        "连接设置   ·   {}   /   {}",
        st["personal"]["transport"].as_str().unwrap_or("auto"),
        st["personal"]["carrier"].as_str().unwrap_or("auto")
    );
    match select(
        &title,
        &[
            "出站方式        Transport",
            "中继协议        Relay carrier",
            "打洞重试        Traversal retries",
            "自动检查更新    Check for updates",
        ],
    )? {
        0 => {
            v["transport"] = json!(
                ["auto", "quic", "tcp", "relay"][select(
                    "出站方式",
                    &["自动选择", "仅 QUIC 直连", "仅 TCP 直连", "仅中继"]
                )?]
            )
        }
        1 => {
            v["carrier"] = json!(
                ["auto", "quic", "h2", "wss", "tcp"][select(
                    "中继协议",
                    &["自动选择", "QUIC", "HTTP/2", "WebSocket TLS", "TCP TLS"]
                )?]
            )
        }
        2 => {
            v["traversalRetries"] = json!(select(
                "直连失败后的额外协调次数",
                &["0", "1", "2 · 默认", "3", "4"]
            )?)
        }
        _ => {
            v = json!({"op":"preferences","autoUpdate":select("自动检查 GitHub 正式版",&["开启 / On","关闭 / Off"])?==0})
        }
    }
    confirm("Apply these settings? / 确认应用所选设置？")?;
    call(root, &serde_json::from_value(v).context("invalid_request")?).await?;
    println!("  已保存 / Saved");
    Ok(())
}

#[cfg(not(target_os = "android"))]
async fn networks(root: &Path, st: &Value) -> Result<()> {
    let items = network::entries(st);
    if items.is_empty() {
        println!("  请先添加或共享网络   ·   awaconnect publish-mesh --help");
        return Ok(());
    }
    let labels = items
        .iter()
        .map(|v| {
            format!(
                "{}  ·  {}  ·  [{}]",
                name(v),
                scope(v),
                short(v["id"].as_str().unwrap_or_default())
            )
        })
        .collect::<Vec<_>>();
    let entry = &items[select("虚拟组网  ·  Networks", &labels)?];
    let id = field(entry, "id")?.to_owned();
    let cmd = if entry["active"] == true {
        confirm("Disconnect this link? / 确认断开此连接？")?;
        network::Network::Down { name: id }
    } else {
        let uid = if cfg!(target_os = "linux")
            && entry["network"]["kind"] == "exit"
            && entry["publish"] != true
        {
            Some(
                input("出口使用者 UID   ·   Local UID")?
                    .parse()
                    .context("exit_uid_required")?,
            )
        } else {
            None
        };
        network::Network::Up {
            name: id,
            exit_uid: uid,
            approve: None,
        }
    };
    network::run(root, cmd, false).await?;
    Ok(())
}

pub(super) async fn run(root: &Path) -> Result<()> {
    let mut check = true;
    loop {
        let st = match status(root).await {
            Ok(st) => st,
            #[cfg(not(target_os = "android"))]
            Err(_) => {
                if !matches!(
                    select(
                        "设备服务未运行",
                        &["启动后台   ·  Start service", "退出       ·  Quit"],
                    ),
                    Ok(0)
                ) {
                    return Ok(());
                }
                start(root, None).await?
            }
            #[cfg(target_os = "android")]
            Err(e) => return Err(e),
        };
        if check {
            upgrade::automatic(root, &st);
            check = false;
        }
        if let Some(notice) = upgrade::notice(&st) {
            println!("  {notice}");
        }
        let title = format!(
            "{}    {}   ·   {} 台设备",
            name(&st),
            field(&st, "phase")?,
            rows(&st["devices"]).len()
        );
        let choice = match tokio::task::spawn_blocking(move || {
            select(
                &title,
                &[
                    "连接设备      Connect to a device",
                    "共享应用      Share an app",
                    "配对与账号    Pair & sign in",
                    "实时监测      Live dashboard",
                    "入口和共享    Manage mappings",
                    "虚拟组网      Virtual networks",
                    "连接设置      Preferences",
                    "检查更新      Check for updates",
                    "设备概览      Device summary",
                    "退出菜单      Quit menu",
                ],
            )
        })
        .await
        .context("cancelled")?
        {
            Err(_) | Ok(9) => return Ok(()),
            Ok(i) => i,
        };
        let result = match choice {
            0 => connect(root, &st).await,
            1 => share(root, &st).await,
            2 => add(root, &st).await,
            3 => {
                live::watch(root, None, 1, None, false).await?;
                continue;
            }
            4 => manage(root, &st).await,
            #[cfg(not(target_os = "android"))]
            5 => networks(root, &st).await,
            #[cfg(target_os = "android")]
            5 => Err(anyhow::anyhow!("not_supported")),
            6 => settings(root, &st).await,
            7 => upgrade::run(root, false, None, None, false)
                .await
                .map(|_| ()),
            _ => summary(&st),
        };
        if let Err(err) = result {
            let code = crate::engine::reason(&err);
            if code == "cancelled" {
                continue;
            }
            eprintln!("  {code}  ·  {}", hint(code));
        }
        println!("\n  Enter 返回菜单  ·  Return to menu");
        Term::stdout().read_line()?;
    }
}
