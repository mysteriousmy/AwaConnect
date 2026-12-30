//! Minimal OpenWrt management surface. The rpcd method, never a JSON field,
//! decides which operation is allowed. Read access cannot issue invitations,
//! expose approval codes, local IPC credentials, or browser login material.
use super::*;
use base64::engine::general_purpose::STANDARD;

fn summary(st: &Value) -> Value {
    let devices = rows(&st["devices"])
        .iter()
        .map(|d| {
            let (state, carrier) = peer_summary(st, d);
            json!({"id":d["id"],"name":d["name"],"trusted":d["trusted"],
            "state":state.split(' ').next(),"carrier":carrier})
        })
        .collect::<Vec<_>>();
    let network = |row: &Value, offer: &Value| {
        offer["network"].is_object().then(|| {
            json!({
                "kind":offer["network"]["kind"].as_str().unwrap_or("classic"),
                "mtu":offer["network"]["mtu"].as_u64().unwrap_or(1420),
                "subnet":offer["network"]["subnet"],"alias":row["alias"],
                "running":rows(&st["adapters"]).contains(&row["id"])
            })
        })
    };
    let services = rows(&st["services"]).iter()
        .filter(|s| s["bundle"]["slot"].as_u64().unwrap_or(0)==0)
        .map(|s| json!({"id":s["id"],"name":s["name"],"protocol":s["protocol"],
            "enabled":s["enabled"],"allow":s["allow"],"target":s["target"],"preset":s["bundle"]["app"],
            "samePort":s["samePort"]==true,"net":network(s,s),"expires":s["expires"]})).collect::<Vec<_>>();
    let accesses = rows(&st["accesses"])
        .iter()
        .filter(|a| a["withdrawn"] != true)
        .map(|a| {
            json!({"name":a["share"]["name"],"peer":a["share"]["peer"],
            "net":network(a,&a["share"]), "protocol":a["share"]["protocol"],"bound":a["bound"],"enabled":a["enabled"]})
        })
        .collect::<Vec<_>>();
    let exchange = &st["pairExchange"];
    json!({"name":st["name"],"version":st["version"],"phase":st["phase"],
        "network":st["networkKind"],"web":st["web"],"webAvailable":st["webAvailable"],
        "pair":{"phase":exchange["phase"],"name":exchange["name"],"expires":exchange["expires"]},
        "devices":devices,"services":services,"accesses":accesses,
        "udpPorts":st["udpPorts"],"tcpPorts":st["personal"]["tcpPorts"],"discoveryPort":st["discoveryPort"],
        "received":st["totals"]["received"],"sent":st["totals"]["sent"]})
}

fn number(data: &Value, key: &str) -> Result<u64> {
    data[key].as_u64().context("invalid_request")
}

fn share(input: &Value) -> Result<Shortcut> {
    let peer = field(input, "peer")?;
    ensure!(model::is_hex(peer, 64), "invalid_request");
    let app = field(input, "app")?;
    let ip: IpAddr = field(input, "host")?.parse().context("invalid_target")?;
    let seconds = number(input, "minutes")?;
    ensure!(
        matches!(seconds, 30 | 120 | 1440 | 10080),
        "invalid_request"
    );
    let port = if matches!(app, "tcp" | "udp") {
        u16::try_from(number(input, "port")?).context("invalid_target")?
    } else {
        Preset::from_str(app, true).map_err(|_| anyhow::anyhow!("invalid_preset"))?;
        1
    };
    let target = SocketAddr::new(ip, port);
    ensure!(model::local_target(target), "invalid_target");
    let custom = matches!(app, "tcp" | "udp");
    let same_port = match input.get("samePort") {
        None => false,
        Some(value) => value.as_bool().context("invalid_request")?,
    };
    ensure!(custom || !same_port, "invalid_preset");
    let name = field(input, "name")?;
    ensure!(model::name_ok(name), "invalid_name");
    Ok(Shortcut::Share {
        app: if custom {
            format!("{app}://{target}")
        } else {
            app.to_owned()
        },
        host: (!custom).then_some(ip),
        same_port,
        name: Some(name.to_owned()),
        to: vec![peer.to_owned()],
        days: None,
        expires: 0,
        duration: Some(seconds * 60),
    })
}

pub(in crate::cli) async fn invoke(root: &Path, method: &str) -> Result<Value> {
    let mut bytes = zeroize::Zeroizing::new(Vec::new());
    std::io::stdin().take(4097).read_to_end(&mut bytes)?;
    ensure!(bytes.len() <= 4096, "invalid_request");
    let input: Value = serde_json::from_slice(&bytes).context("invalid_request")?;
    ensure!(input.is_object(), "invalid_request");
    let action = match method {
        "status" => return Ok(ok(summary(&status(root).await?))),
        "invite" => {
            let days = u8::try_from(number(&input, "days")?).context("invalid_request")?;
            ensure!(matches!(days, 1 | 7 | 30), "invalid_request");
            Shortcut::Pair {
                days,
                png: None,
                out: None,
                replace: false,
                peer: None,
                fixed: vec![],
                no_wait: true,
            }
        }
        "accept" => Shortcut::Accept {
            code: field(&input, "code")?.to_owned(),
        },
        "cancel" => Shortcut::CancelPair {},
        "share" => share(&input)?,
        "unshare" => {
            let id = field(&input, "id")?;
            ensure!(model::is_hex(id, 32), "invalid_request");
            Shortcut::Unshare {
                service: id.to_owned(),
            }
        }
        "web_enable" => return request(root, &Action::WebEnable { port: 18562 }).await,
        "web_code" => return request(root, &Action::WebCode {}).await,
        "web_disable" => return request(root, &Action::WebDisable {}).await,
        _ => bail!("invalid_request"),
    };
    let reply = run(root, action, true).await?.context("invalid_response")?;
    ensure!(reply["ok"] == true, "invalid_response");
    if method == "invite" {
        let text = field(&reply["data"], "qr")?;
        let image = qr::image(&qr::matrix(text)?)?;
        return Ok(ok(
            json!({"image":STANDARD.encode(image),"expires":reply["data"]["expires"]}),
        ));
    }
    Ok(ok(json!({})))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn read_view_whitelists_fields_even_during_pairing() {
        let st = json!({"account":{"code":"secret"},"webCodeId":"secret","center":{"endpoint":"secret"},
            "pairExchange":{"name":"Phone","ticket":"secret","fingerprint":"secret","phase":"incoming"},
            "devices":[{"id":"d","trusted":true,"contact":{"catalog":"secret"}}],
            "services":[{"id":"s","extra":"secret"}],
            "accesses":[{"withdrawn":true,"share":{"name":"secret"}}]});
        let view = summary(&st);
        assert!(!view.to_string().contains("secret"));
        assert_eq!(view["pair"]["name"], "Phone");
        assert!(rows(&view["accesses"]).is_empty());
    }
    #[test]
    fn router_grants_are_bounded_and_scoped_to_one_device() {
        let request = json!({"peer":"f".repeat(64),"app":"tcp","host":"192.168.2.10",
            "port":8080,"name":"Test","minutes":120,"samePort":true});
        assert!(matches!(
            share(&request),
            Ok(Shortcut::Share {
                duration: Some(7200),
                same_port: true,
                ..
            })
        ));
        for (key, value) in [
            ("host", json!("8.8.8.8")),
            ("port", json!(0)),
            ("port", json!(65537)),
            ("samePort", json!(1)),
            ("app", json!("ssh")),
            ("app", json!("run")),
            ("minutes", json!(0)),
            ("peer", json!("any")),
        ] {
            let mut invalid = request.clone();
            invalid[key] = value;
            assert!(share(&invalid).is_err());
        }
    }
}
