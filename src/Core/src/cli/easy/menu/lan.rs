//! Per-device LAN grants. Selection never executes route data or imports secrets.
use super::*;
use crate::mesh::{Kind, Prefix, Routing};
use std::collections::BTreeSet;

async fn pick(root: &Path, current: &[Prefix]) -> Result<Vec<Prefix>> {
    let options = if current.is_empty() {
        &[
            "输入地址或粘贴清单 / Enter addresses",
            "从本机路由选择 / Pick local routes",
        ][..]
    } else {
        &[
            "保留原网段 / Keep current routes",
            "从本机路由选择 / Pick local routes",
            "替换全部地址 / Replace all addresses",
        ][..]
    };
    let action = select("本次授权范围  ·  Destinations", options)?;
    if action == 0 && !current.is_empty() {
        return Ok(current.to_vec());
    }
    if action != 1 {
        return network::parse_lans(&input(
            "内网地址或网段，以逗号分隔，别粘贴密钥 / Hosts or CIDRs, comma-separated  ·  172.24.10.0/24,172.24.30.25",
        )?);
    }
    let choices = call(root, &Action::LanRoutes).await?;
    let mut labels = std::collections::BTreeMap::new();
    for route in rows(&choices["routes"]) {
        let net: Prefix = field(route, "range")?.parse().map_err(anyhow::Error::msg)?;
        let dev = safe(field(route, "dev")?);
        let via = route["via"]
            .as_str()
            .map(safe)
            .unwrap_or_else(|| "直连 / Direct".into());
        labels.insert(net, format!("{net}   {dev} · {via}"));
    }
    if labels.is_empty() && current.is_empty() {
        println!("未找到可选路由 / No eligible local routes");
        return network::parse_lans(&input("输入私有 IPv4 地址或网段 / Private hosts or CIDRs")?);
    }
    let mut chosen: BTreeSet<_> = current.iter().copied().collect();
    for net in current {
        labels
            .entry(*net)
            .or_insert_with(|| format!("{net} · 已保存 / Saved"));
    }
    let mut focus = 0;
    loop {
        let mut options = Vec::new();
        if !chosen.is_empty() {
            options.push(format!("完成选择 / Done  ({})", chosen.len()));
        }
        let offset = options.len();
        options.extend(labels.iter().map(|(cidr, text)| {
            format!("[{}] {text}", if chosen.contains(cidr) { "x" } else { " " })
        }));
        let title = if chosen.is_empty() {
            "回车勾选  ·  Toggle routes"
        } else {
            "回车勾选或取消，按 1 定位完成  ·  Toggle routes, 1 for Done"
        };
        let idx = select_from(title, &options, focus)?;
        if idx < offset {
            return Ok(chosen.into_iter().collect());
        }
        let net = *labels.keys().nth(idx - offset).context("invalid_subnet")?;
        if !chosen.remove(&net) {
            chosen.insert(net);
        }
        // The Done row appears and disappears. Keep focus on the same route
        // even when the list spans several terminal pages.
        focus = idx - offset + usize::from(!chosen.is_empty());
    }
}

fn review(routing: &mut Routing, first: Prefix) -> Result<()> {
    loop {
        let src = if routing.preserve_source {
            "保留客户端虚拟 IP / Native"
        } else {
            "网关地址 / SNAT"
        };
        let direction = if routing.allow_inbound {
            "内网可发起 / Inbound enabled"
        } else {
            "仅客户端发起 / Client initiates"
        };
        println!("  {src}  ·  IP {}  ·  {direction}", routing.protocols);
        if routing.preserve_source {
            println!("  需为客户端虚拟 IP 配置 /32 回程路由。 / Check the client's return route.");
        }
        if !routing.protocols.standard() {
            println!(
                "  扩展协议要求真实网段可用 / Additional protocols require original addresses."
            );
        }
        if select(
            "内网授权  ·  LAN access",
            &["核对并保存 / Review & save", "高级选项 / Advanced options"],
        )? == 0
        {
            return Ok(());
        }
        routing.preserve_source = select(
            "内网看到的来源  ·  Source",
            &["网关地址 / SNAT", "保留源 IP / Preserve client IP"],
        )? == 1;
        let policy = if routing.preserve_source {
            match select(
                "IPv4 单播协议  ·  IP protocols",
                &[
                    "标准 TCP、UDP、Ping / Standard",
                    "按协议号 / Protocol numbers",
                    "全部 1–254 / All (restricted ICMP)",
                ],
            )? {
                1 => {
                    let numbers = input("协议号 / Protocol numbers  ·  1,6,17,47")?
                        .split([',', '，'])
                        .map(str::trim)
                        .collect::<Vec<_>>()
                        .join(",");
                    ensure!(
                        numbers.bytes().all(|b| b == b',' || b.is_ascii_digit()),
                        "invalid_protocols"
                    );
                    numbers
                }
                2 => "all".into(),
                _ => "standard".into(),
            }
        } else {
            "standard".into()
        };
        routing.protocols = policy.parse().map_err(anyhow::Error::msg)?;
        routing.allow_inbound = routing.preserve_source
            && select(
                "访问方向  ·  Direction",
                &[
                    "仅客户端发起，允许回包 / Client and replies",
                    "也允许内网主动访问 / Allow LAN initiation",
                ],
            )? == 1;
        println!("  {first}  +{}", routing.routes.len());
    }
}

pub(super) async fn share(root: &Path, st: &Value, existing: Option<&Value>) -> Result<()> {
    let mut routing = Routing::default();
    let mut current = Vec::new();
    let peer_id = if let Some(entry) = existing {
        let id = field(entry, "id")?;
        let service = rows(&st["services"])
            .iter()
            .find(|s| s["id"] == id)
            .context("config_changed")?;
        let net: crate::mesh::Network =
            serde_json::from_value(service["network"].clone()).context("invalid_network")?;
        current = net.subnets().collect();
        routing = net.routing;
        let [allowed] = rows(&service["allow"]) else {
            bail!("invalid_network")
        };
        allowed.as_str().context("invalid_network")?.to_owned()
    } else {
        device(st)?
    };
    let peer = choose(&st["devices"], "id", Some(&peer_id))?;
    if let Some(entry) = existing {
        println!("  {}", scope(entry));
    }
    routing.routes = pick(root, &current).await?;
    let mut subnet = None;
    routing.normalize(&mut subnet)?;
    let first = subnet.context("invalid_subnet")?;
    let (title, label, duration) = if let Some(entry) = existing {
        (name(entry), "期限不变 / Same expiry", None)
    } else {
        let title = input("共享名称 / Network name")?;
        ensure!(model::name_ok(&title), "invalid_name");
        let (label, duration) = access_duration()?;
        (title, label, duration)
    };
    println!(
        "  {title}  →  {} [{}]  ·  {label}",
        name(peer),
        short(&peer_id)
    );
    for net in std::iter::once(first).chain(routing.routes.iter().copied()) {
        println!("    {net}");
    }
    if first.bits < 32 || routing.routes.iter().any(|n| n.bits < 32) {
        println!("  将开放所选网段中的多台主机 / This grant covers entire subnets.");
    }
    review(&mut routing, first)?;
    let action = if let Some(entry) = existing {
        confirm(
            "修改将断开此授权，接收端需重新添加。确认？ / Replace this grant and disconnect it?",
        )?;
        Action::UpdateLan {
            id: field(entry, "id")?.into(),
            subnet,
            routing,
            if_match: tag(st)?,
        }
    } else {
        confirm("仅授权此设备？ / Grant access to this device only?")?;
        Action::PublishMesh {
            name: title,
            allow: vec![peer_id],
            subnet,
            routing,
            kind: Kind::Classic,
            mtu: crate::mesh::default_mtu(),
            interconnect: false,
            member_direct: false,
            days: None,
            expires: duration.map_or(0, |seconds| model::now() + seconds),
            if_match: tag(st)?,
        }
    };
    let result = call(root, &action).await?;
    println!("  已保存，双方需核对并启动网卡 / Review and start both adapters.");
    println!(
        "  虚拟组网 / Virtual networks  ·  [{}]",
        short(field(&result, "id")?)
    );
    Ok(())
}
