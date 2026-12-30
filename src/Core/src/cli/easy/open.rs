//! Resolve an authenticated catalog against the *post-discovery* profile.
//! Discover can close or repair a whole bundle, changing the config tag.
use super::*;

#[derive(Default)]
pub(super) struct Options {
    pub(super) mode: Option<Mode>,
    pub(super) port: Option<u16>,
    pub(super) alias: Option<String>,
    pub(super) resume: bool,
    pub(super) no_check: bool,
    pub(super) json: bool,
}

// A repeated named use should fetch the catalog over the previously
// requested path, even before a mapping can be resolved against it.
pub(super) fn discovery_mode(st: &Value, id: &str, query: Option<&str>) -> Mode {
    let mut matching = rows(&st["accesses"]).iter().filter(|a| {
        let s = &a["share"];
        s["peer"] == id
            && a["source"].is_null()
            && s["bundle"]["slot"].as_u64().unwrap_or_default() == 0
            && query.is_none_or(|q| {
                s["name"]
                    .as_str()
                    .is_some_and(|n| n.eq_ignore_ascii_case(q))
                    || q.len() >= 8
                        && s["mapping"]
                            .as_str()
                            .is_some_and(|v| v.starts_with(&q.to_ascii_lowercase()))
            })
    });
    match (matching.next(), matching.next()) {
        (Some(a), None) => serde_json::from_value(a["mode"].clone()).unwrap_or_default(),
        _ => Mode::Auto,
    }
}

fn local<'a>(st: &'a Value, id: &str, offer: &Value) -> Option<&'a Value> {
    rows(&st["accesses"]).iter().find(|a| {
        a["share"]["peer"] == id
            && a["share"]["mapping"] == offer["mapping"]
            && a["source"].is_null()
            && a["listen"]
                .as_str()
                .is_some_and(|s| s.starts_with("127.0.0.1:"))
    })
}

fn policy(entry: Option<&Value>, opts: &Options) -> Result<Mode> {
    if let Some(old) = entry
        && old["enabled"] == false
        && old["withdrawn"] != true
        && !opts.resume
    {
        ensure!(!opts.json && interactive(), "mapping_paused");
        confirm("Resume the manually paused entry? / 该入口此前已手动停用，确认重新启用？")?;
    }
    match (opts.mode, entry) {
        (Some(mode), _) => Ok(mode),
        (None, Some(old)) => {
            serde_json::from_value(old["mode"].clone()).context("invalid_response")
        }
        _ => Ok(Mode::Auto),
    }
}

fn reuse(st: &Value, first: &Value, offer: &Value, mode: Mode, port: Option<u16>) -> Option<Value> {
    if port.is_some() || first["mode"] != json!(mode) {
        return None;
    }
    let group = &first["share"]["bundle"]["id"];
    let mut entries = rows(&st["accesses"])
        .iter()
        .filter(|a| {
            a["id"] == first["id"]
                || (group.is_string()
                    && a["share"]["bundle"]["id"] == *group
                    && a["source"].is_null()
                    && a["share"]["peer"] == offer["peer"]
                    && a["listen"]
                        .as_str()
                        .is_some_and(|s| s.starts_with("127.0.0.1:")))
        })
        .collect::<Vec<_>>();
    entries.sort_by_key(|a| a["share"]["bundle"]["slot"].as_u64());
    let network = offer["network"].is_object();
    if entries.len() != rows(&offer["ports"]).len()
        || entries.iter().any(|a| {
            a["enabled"] != true
                || a["withdrawn"] == true
                || a["mode"] != json!(mode)
                || !a["error"].is_null()
                || !network && !a["bound"].is_string()
        })
    {
        return None;
    }
    // A preset is a single grant. Check all mapping IDs, protocols, slots and
    // revisions against the authenticated catalog, not just the first port.
    let shares = entries
        .iter()
        .map(|entry| serde_json::from_value::<model::Share>(entry["share"].clone()).ok())
        .collect::<Option<Vec<_>>>()?;
    if crate::catalog::code(&shares).ok()? != offer["code"].as_str()? {
        return None;
    }
    let ids = entries.iter().map(|a| &a["id"]).collect::<Vec<_>>();
    let addresses = entries
        .iter()
        .filter_map(|a| a["bound"].as_str())
        .collect::<Vec<_>>();
    Some(
        json!({"id":first["id"],"ids":ids,"addresses":addresses,"adapter":network,"reused":true,
        "subnet":offer["network"]["subnet"],"alias":first["alias"]}),
    )
}

pub(super) async fn connect(
    root: &Path,
    before: &Value,
    id: &str,
    offer: &Value,
    opts: Options,
) -> Result<Option<Value>> {
    ensure!(field(offer, "peer")? == id, "invalid_share");
    let st = status(root).await?;
    ensure!(
        field(&st, "id")? == field(before, "id")? && st["networkKind"] == before["networkKind"],
        "config_changed"
    );
    let previous = local(before, id, offer);
    let current = local(&st, id, offer);
    // Refuse to recreate a locally deleted route or silently switch profile
    // while the remote directory was being read.
    ensure!(
        previous.map(|a| &a["id"]) == current.map(|a| &a["id"]),
        "config_changed"
    );
    let mode = policy(current, &opts)?;
    let paused = current.is_some_and(|a| a["enabled"] == false && a["withdrawn"] != true);
    let mut result = if let Some(same) = current
        .filter(|_| opts.alias.is_none())
        .and_then(|a| reuse(&st, a, offer, mode, opts.port))
    {
        same
    } else {
        let mut data = call(
            root,
            &Action::Connect {
                code: field(offer, "code")?.to_owned(),
                mode,
                bind: None,
                source: None,
                port: opts.port,
                alias: opts.alias,
                if_match: tag(&st)?,
            },
        )
        .await?;
        data["reused"] = json!(false);
        data
    };
    result["mode"] = json!(mode);
    result["resumed"] = json!(paused);
    if !opts.json {
        connected(&result)?;
    }
    if offer["preset"] == "moonlight" && !opts.no_check {
        if !opts.json {
            eprintln!("Checking Sunshine / 正在通过本机入口检测 Sunshine …");
        }
        let entry = field(&result, "id")?.to_owned();
        let response = request(root, &Action::CheckMoonlight { id: entry.clone() })
            .await
            .unwrap_or_else(|e| json!({"ok":false,"error":crate::engine::reason(&e)}));
        if !opts.json {
            if response["ok"] == true {
                println!(
                    "Sunshine HTTP 200  ·  {} ms  ·  Moonlight → 127.0.0.1",
                    response["data"]["elapsedMs"]
                );
            } else {
                eprintln!(
                    "Sunshine not verified / 本机入口已保留，尚未确认 Sunshine 可达。请检查对端服务和网络。"
                );
                eprintln!(
                    "{}  ·  awaconnect check-moonlight --id {}",
                    safe(response["error"].as_str().unwrap_or("unknown")),
                    safe(&entry)
                );
            }
        }
        // A failed application check must not make automation re-create a
        // successful mapping, or report that it never bound the ports.
        result["check"] = response;
    }
    present(result, opts.json, |_| Ok(()))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn saved_transport_and_pause_are_explicit() {
        let mut entry = json!({"enabled":true,"mode":"direct"});
        let mut args = Options {
            json: true,
            ..Default::default()
        };
        assert_eq!(policy(Some(&entry), &args).unwrap(), Mode::Direct);
        entry["enabled"] = json!(false);
        assert_eq!(
            policy(Some(&entry), &args).unwrap_err().to_string(),
            "mapping_paused"
        );
        args.resume = true;
        args.mode = Some(Mode::Relay);
        assert_eq!(policy(Some(&entry), &args).unwrap(), Mode::Relay);
        args.resume = false;
        entry["withdrawn"] = json!(true);
        assert!(policy(Some(&entry), &args).is_ok());
    }
    #[test]
    fn only_the_complete_current_grant_can_be_reused() {
        let app = Preset::Moonlight;
        let shares = app
            .ports()
            .iter()
            .enumerate()
            .map(|(slot, (protocol, _, _))| model::Share {
                version: 1,
                instance: "aa".repeat(32),
                peer: "bb".repeat(32),
                mapping: format!("{slot:032x}"),
                name: "Moonlight".into(),
                revision: 1,
                protocol: *protocol,
                network: None,
                preferred_port: None,
                bundle: Some(crate::catalog::Bundle {
                    id: "cc".repeat(16),
                    app,
                    slot: slot as u8,
                }),
            })
            .collect::<Vec<_>>();
        let offer = crate::catalog::describe(&shares).unwrap();
        let mut st = json!({"accesses":shares.iter().enumerate().map(|(i,s)| json!({
            "id":i.to_string(),"share":s,"mode":"auto","enabled":true,
            "listen":"127.0.0.1:1","bound":"127.0.0.1:1"
        })).collect::<Vec<_>>()});
        let ready = |st: &Value| reuse(st, &st["accesses"][0], &offer, Mode::Auto, None).is_some();
        assert!(ready(&st));
        st["accesses"][6]["share"]["revision"] = json!(2);
        assert!(!ready(&st));
        st["accesses"][6]["share"]["revision"] = json!(1);
        st["accesses"][6]["share"]["mapping"] = json!("de".repeat(16));
        assert!(!ready(&st));
        st["accesses"].as_array_mut().unwrap().pop();
        assert!(!ready(&st));
    }
}
