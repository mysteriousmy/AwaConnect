//! Only the live request with the reviewed ticket and fingerprint can finish.
//! Printing a QR or waiting for a peer never approves it.
use super::*;
use std::io::Write;

fn matches_code(hash: &str, code: &str) -> bool {
    let code = code.trim().replace(' ', "").to_ascii_lowercase();
    matches!(code.len(), 8 | 64) && model::is_hex(hash, 64) && hash.starts_with(&code)
}

pub(super) fn accept(exchange: &Value, code: &str) -> Result<Action> {
    ensure!(exchange["phase"] == "incoming", "not_ready");
    let hash = field(exchange, "fingerprint")?;
    ensure!(matches_code(hash, code), "pair_mismatch");
    Ok(Action::PairFinish {
        ticket: field(exchange, "ticket")?.to_owned(),
        fingerprint: hash.to_owned(),
        manual: false,
    })
}

pub(super) fn verify_offer(
    view: &Value,
    supplied: Option<String>,
    noninteractive: bool,
) -> Result<String> {
    ensure!(view["kind"] == "offer", "pair_mismatch");
    let expected = field(view, "fingerprint")?;
    let actual = match supplied {
        Some(s) => s,
        None => {
            ensure!(!noninteractive && interactive(), "fingerprint_required");
            println!("{}   ·   {}", name(view), expected);
            println!("Enter the full fingerprint from the host / 请从邀请方独立核对并输入完整指纹");
            console::Term::stdout().read_line()?.trim().to_owned()
        }
    };
    ensure!(
        actual == expected && model::is_hex(expected, 64),
        "pair_mismatch"
    );
    Ok(actual)
}

fn pending(exchange: &Value, fingerprint: Option<&str>, json: bool) -> Result<Action> {
    ensure!(exchange["phase"] == "unreachable", "not_ready");
    let hash = field(exchange, "fingerprint")?;
    if let Some(fp) = fingerprint {
        ensure!(fp == hash && model::is_hex(hash, 64), "pair_mismatch");
    } else {
        ensure!(!json, "fingerprint_required");
        println!("{}  ·  {}", name(exchange), safe(hash));
        confirm(
            "Accept locally and return the signed reply? / 在本机接受之前核对过的邀请并回传应答？",
        )?;
    }
    Ok(Action::PairFinish {
        ticket: field(exchange, "ticket")?.to_owned(),
        fingerprint: hash.to_owned(),
        manual: true,
    })
}

pub(super) async fn reply(
    root: &Path,
    file: Option<PathBuf>,
    fingerprint: Option<String>,
    out: Option<PathBuf>,
    png: Option<PathBuf>,
    json: bool,
) -> Result<Option<Value>> {
    let action = if let Some(file) = file {
        let document = qr::read(&file)?;
        let view = crate::pairing::inspect(&document)?;
        let fingerprint = verify_offer(&view, fingerprint, json)?;
        Action::PairImport {
            document,
            fingerprint,
            fixed: vec![],
        }
    } else {
        pending(
            &status(root).await?["pairExchange"],
            fingerprint.as_deref(),
            json,
        )?
    };
    export(root, action, out, png, json).await
}

pub(super) async fn export(
    root: &Path,
    action: Action,
    out: Option<PathBuf>,
    png: Option<PathBuf>,
    json: bool,
) -> Result<Option<Value>> {
    ensure!(out.is_none() || out != png, "invalid_request");
    // Detect bad paths and unwritable destinations before committing a grant.
    let stage = |dest: &Path| -> Result<tempfile::NamedTempFile> {
        ensure!(!dest.try_exists()?, "file_exists");
        let dir = dest
            .parent()
            .filter(|v| !v.as_os_str().is_empty())
            .unwrap_or(Path::new("."));
        tempfile::NamedTempFile::new_in(dir).context("save_failed")
    };
    let raw_file = out.as_deref().map(stage).transpose()?;
    let image_file = png.as_deref().map(stage).transpose()?;
    let mut result = call(root, &action).await?;
    let raw = result
        .as_object_mut()
        .and_then(|o| o.remove("document"))
        .context("invalid_pair")?;
    let doc = raw.as_str().context("invalid_pair")?;
    let commit = |mut f: tempfile::NamedTempFile, path: PathBuf, bytes: &[u8]| -> Result<()> {
        f.write_all(bytes).context("save_failed")?;
        f.as_file().sync_all().context("save_failed")?;
        f.persist_noclobber(path).context("save_failed")?;
        Ok(())
    };
    if let (Some(f), Some(dest)) = (raw_file, out) {
        commit(f, dest, doc.as_bytes())?;
        result["saved"] = json!(true);
    }
    if let (Some(f), Some(dest)) = (image_file, png) {
        let matrix = qr::matrix(&qr::pack(doc)?)?;
        commit(f, dest, &qr::image(&matrix)?)?;
        result["png"] = json!(true);
    } else if result["saved"] != true {
        return emit(result, doc, None, json, true);
    }
    present(result, json, |data| {
        println!("Reply saved / 已接受邀请，请将应答交给邀请设备导入");
        println!("Fingerprint / 应答指纹   {}", field(data, "fingerprint")?);
        Ok(())
    })
}

pub(super) async fn wait(root: &Path, ticket: &str) -> Result<Option<Value>> {
    let mut last = String::new();
    let term = console::Term::stdout();
    let color = term.features().colors_supported();
    loop {
        let st = status(root).await?;
        if st["pairedTicket"] == ticket {
            println!("Paired / 已配对  ·  awaconnect ls");
            return Ok(None);
        }
        let x = &st["pairExchange"];
        ensure!(x["ticket"] == ticket, "pair_cancelled");
        let seconds = x["expires"]
            .as_u64()
            .unwrap_or(0)
            .saturating_sub(model::now());
        ensure!(seconds > 0, "pair_expired");
        let phase = field(x, "phase")?;
        let message = match phase {
            "listening" => {
                format!("Waiting / 等待配对  ·  {seconds}s  ·  Ctrl+C 暂离，pair-wait 继续")
            }
            "sending" => format!(
                "Connecting / 正在打洞  ·  第 {} 轮  ·  剩余 {}s",
                x["round"], x["remaining"]
            ),
            "waiting" => {
                format!("Waiting for approval / 已送达，在邀请设备上核对配对码  ·  {seconds}s")
            }
            "delivering" => "Sending securely / 正通过加密通道发送请求".to_owned(),
            "accepted" => "Saving / 对端已确认，正在保存".to_owned(),
            "incoming" => {
                println!("\nIncoming / 收到配对请求   {}", name(x));
                let hash = field(x, "fingerprint")?;
                ensure!(model::is_hex(hash, 64), "invalid_response");
                println!(
                    "Compare / 两端核对   {}  {}",
                    hash[..4].to_uppercase(),
                    hash[4..8].to_uppercase()
                );
                println!(
                    "Enter the matching code / 输入对方的 8 位配对码确认，n 拒绝，直接回车稍后处理"
                );
                let code = term.read_line()?;
                if code.trim().is_empty() {
                    return Ok(None);
                }
                if code.trim().eq_ignore_ascii_case("n") {
                    call(
                        root,
                        &Action::PairCancel {
                            ticket: ticket.to_owned(),
                            reject: true,
                        },
                    )
                    .await?;
                    println!("Rejected / 已拒绝");
                    return Ok(None);
                }
                call(root, &accept(x, &code)?).await?;
                println!("Paired / 已配对  ·  awaconnect ls");
                return Ok(None);
            }
            "unreachable" => {
                println!(
                    "\nNo direct response / 没有收到应答。可运行 awaconnect reply --png reply.png 回传二维码。"
                );
                let action = pending(x, None, false)?;
                return export(root, action, None, None, false).await;
            }
            "saveFailed" => {
                confirm("Retry saving the approved pairing? / 对方已确认，重试保存？")?;
                call(
                    root,
                    &Action::PairFinish {
                        ticket: ticket.to_owned(),
                        fingerprint: field(x, "fingerprint")?.to_owned(),
                        manual: false,
                    },
                )
                .await?;
                println!("Paired / 配对已保存");
                return Ok(None);
            }
            "lost" => {
                println!(
                    "\nConfirmation lost / 确认中断，先核对两端配对状态，再决定是否重新邀请。"
                );
                bail!("connection_lost")
            }
            "declined" => bail!("pair_cancelled"),
            _ => bail!("pair_mismatch"),
        };
        if message != last {
            if !last.is_empty() {
                term.clear_last_lines(1)?;
            }
            let cols = usize::from(term.size().1).saturating_sub(1);
            term.write_line(&TerminalRows::new(cols, color).line(message.clone(), "0"))?;
            last = message;
        }
        sleep(Duration::from_millis(450)).await;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_the_matching_exchange_can_be_approved() {
        let hash = "abcd1234".repeat(8);
        let mut x = json!({"ticket":"new","phase":"incoming","fingerprint":hash});
        assert!(accept(&x, "ABCD 1234").is_ok());
        assert!(accept(&x, "abcd").is_err());
        assert!(pending(&x, Some(&hash), true).is_err());
        x["phase"] = json!("unreachable");
        assert!(accept(&x, &hash).is_err());
        assert!(pending(&x, None, true).is_err());
        assert!(pending(&x, Some("abcd1234"), true).is_err());
        assert!(pending(&x, Some(&hash), true).is_ok());
    }
    #[test]
    fn a_short_pairing_code_cannot_verify_an_invitation() {
        let hash = "abcd1234".repeat(8);
        let v = json!({"kind":"offer","fingerprint":hash});
        assert!(verify_offer(&v, None, true).is_err());
        assert!(verify_offer(&v, Some("abcd1234".into()), true).is_err());
        assert!(verify_offer(&v, Some(hash), true).is_ok());
    }
}
