//! Sample existing IPC counters only. No synthetic traffic, no packets on the
//! data path, and no account codes or raw status snapshots in monitor output.
use super::*;
use console::{Term, truncate_str};
use std::{
    collections::{HashMap, VecDeque},
    io::Write,
    time::Instant,
};

fn number(v: &Value) -> u64 {
    v.as_u64().unwrap_or(0)
}
fn rate(new: u64, old: u64, elapsed: Duration) -> Option<u64> {
    if elapsed.is_zero() {
        return None;
    }
    Some((new.checked_sub(old)? as f64 / elapsed.as_secs_f64()).round() as u64)
}
fn speed(value: &Value) -> String {
    let Some(n) = value.as_u64() else {
        return "—".into();
    };
    let mut n = n as f64;
    for unit in ["B/s", "KiB/s", "MiB/s", "GiB/s"] {
        if n < 1024.0 || unit == "GiB/s" {
            return if unit == "B/s" {
                format!("{n:.0} {unit}")
            } else {
                format!("{n:.1} {unit}")
            };
        }
        n /= 1024.;
    }
    unreachable!()
}
#[derive(Default)]
struct Counter {
    last: Option<(u64, u64)>,
    points: VecDeque<(u64, u64)>,
    notice: Option<String>,
}
impl Counter {
    fn read(&mut self, data: &Value, dt: Duration) -> Value {
        let (rx, tx) = (number(&data["received"]), number(&data["sent"]));
        let (down, up) = self
            .last
            .map(|(a, b)| (rate(rx, a, dt), rate(tx, b, dt)))
            .unwrap_or_default();
        self.last = Some((rx, tx));
        if let (Some(d), Some(u)) = (down, up) {
            if self.points.len() == 60 {
                self.points.pop_front();
            }
            self.points.push_back((d, u));
        } else {
            self.points.clear();
        }
        json!({"received":rx,"sent":tx,"downBps":down,"upBps":up})
    }
    fn graph(&self, upload: bool, n: usize, legacy: bool) -> String {
        let levels = if legacy {
            ['.', ':', '-', '=', '+', '*', '#', '%', '@']
        } else {
            ['·', '▁', '▂', '▃', '▄', '▅', '▆', '▇', '█']
        };
        let series = self
            .points
            .iter()
            .skip(self.points.len().saturating_sub(n))
            .map(|&(d, u)| if upload { u } else { d });
        let peak = series.clone().max().unwrap_or_default().max(1);
        let text = series
            .map(|v| levels[((v as u128 * 8).div_ceil(peak as u128)) as usize])
            .collect::<String>();
        if legacy {
            format!("{text:.>n$}")
        } else {
            format!("{text:·>n$}")
        }
    }
}

#[derive(Default)]
struct Samples {
    owner: String,
    uptime: u64,
    all: Counter,
    peers: HashMap<String, Counter>,
    drops: HashMap<String, u64>,
    recent: VecDeque<(Instant, String)>,
}
impl Samples {
    fn sample(&mut self, st: &Value, dt: Duration, filter: Option<&str>) -> Result<Value> {
        let uptime = number(&st["uptime"]);
        if self.owner != st["id"] || self.uptime > uptime {
            *self = Self {
                owner: field(st, "id")?.to_owned(),
                ..Self::default()
            };
        }
        self.uptime = uptime;
        let mut devices = Vec::new();
        let mut events = Vec::new();
        let mut drops = HashMap::new();
        for peer in rows(&st["devices"]) {
            let id = field(peer, "id")?;
            if filter.is_some_and(|v| v != id) {
                continue;
            }
            let counter = self.peers.entry(id.to_owned()).or_default();
            let contact = &peer["contact"];
            let catalog = &contact["catalog"];
            if let Some(next) = catalog["id"].as_str() {
                if counter.last.is_some() && counter.notice.as_deref() != Some(next) {
                    let change = catalog["change"].as_str().unwrap_or("changed");
                    let label = match change {
                        "added" => "New share / 新增共享",
                        "removed" => "Withdrawn / 撤销共享",
                        _ => "Share changed / 共享已变更",
                    };
                    events.push(json!({"type":"share","device":id,"change":change}));
                    self.recent.push_back((
                        Instant::now(),
                        format!("{label} · {}  →  awaconnect ls {}", name(peer), short(id)),
                    ));
                }
                counter.notice = Some(next.to_owned());
            }
            let mut traffic = counter.read(&contact["traffic"], dt);
            let link = peer_summary(st, peer);
            let mut sample: Option<&Value> = None;
            let mut lost = 0u64;
            for s in rows(&st["sessions"])
                .iter()
                .filter(|s| s["peer"] == id && s["protocol"] != "catalog")
            {
                if s["video"] == true
                    && let (Some(key), Some(total)) = (s["id"].as_str(), s["videoDrops"].as_u64())
                {
                    if let Some(prior) = self.drops.get(key) {
                        lost = lost.saturating_add(total.saturating_sub(*prior));
                    }
                    drops.insert(key.to_owned(), total);
                }
                if s["interrupted"] != true
                    && matches!(s["path"].as_str(), Some("direct" | "relay"))
                {
                    // Prefer the video stream for latency. Its path alone
                    // cannot describe concurrent direct and relayed streams.
                    let rank = |v: &Value| (v["video"] == true, v["rttUs"].is_number());
                    if sample.is_none_or(|previous| rank(s) > rank(previous)) {
                        sample = Some(s);
                    }
                }
            }
            if lost >= 12 {
                events.push(json!({"type":"videoDrops","device":id,"count":lost}));
                self.recent.push_back((
                    Instant::now(),
                    format!(
                        "Video queue / 串流队列丢弃 +{lost} · {}  请检查链路或降低码率",
                        name(peer)
                    ),
                ));
            }
            traffic["videoDropsDelta"] = json!(lost);
            devices.push(json!({"id":id,"name":name(peer),"state":link.label.split_whitespace().next(),"label":link.label,"carrier":safe(link.carrier),
                "path":(!link.path.is_empty()).then_some(link.path),"family":sample.map(|s|&s["family"]),"rttUs":sample.map(|s|&s["rttUs"]),
                "sessions":link.streams,"traffic":traffic,"lastShareChange":catalog["change"]}));
        }
        self.drops = drops;
        self.peers
            .retain(|key, _| devices.iter().any(|p| p["id"] == *key));
        devices.sort_by(|a, b| a["name"].as_str().cmp(&b["name"].as_str()));
        while self.recent.len() > 4
            || self
                .recent
                .front()
                .is_some_and(|(t, _)| t.elapsed().as_secs() > 12)
        {
            self.recent.pop_front();
        }
        let mut totals = self.all.read(&st["totals"], dt);
        totals["dropped"] = st["totals"]["dropped"].clone();
        let tr = &st["nat"]["traversal"];
        Ok(
            json!({"at":st["now"],"name":name(st),"phase":st["phase"],"network":st["networkKind"],
            "sampleMs":dt.as_millis() as u64,"totals":totals,"devices":devices,"events":events,
            "pairing":st["pairExchange"]["phase"],"pendingApprovals":rows(&st["account"]["requests"]).len(),
            "traversal":if tr.is_object(){json!({"attempt":number(&tr["retryIndex"])+1,"max":number(&tr["retryLimit"])+1,
                "rounds":rows(&tr["rounds"]).len(),"age":tr["age"],"path":tr["path"],"durationMs":tr["durationMs"]})}else{Value::Null}}),
        )
    }
    fn render(&self, v: &Value, cols: usize, height: usize, color: bool) -> String {
        let mut lines = vec![];
        let layout = TerminalRows::new(cols.saturating_sub(1), color);
        let ink = |s, c: &str| layout.line(s, c);
        let text = |v: &Value| safe(v.as_str().unwrap_or("—"));
        let t = &v["totals"];
        let n = cols.saturating_sub(33).clamp(4, 60);
        lines.push(ink(
            format!(
                "  AwaConnect   /   LIVE    ·    {}    {}    {}    ·    {} 台设备",
                text(&v["name"]),
                text(&v["network"]),
                text(&v["phase"]),
                rows(&v["devices"]).len()
            ),
            "1;36",
        ));
        lines.push(ink(
            format!(
                "  ↓ 下载  {:>13}    {}",
                speed(&t["downBps"]),
                self.all.graph(false, n, layout.legacy)
            ),
            "1;32",
        ));
        lines.push(ink(
            format!(
                "  ↑ 上传  {:>13}    {}",
                speed(&t["upBps"]),
                self.all.graph(true, n, layout.legacy)
            ),
            "1;34",
        ));
        if let Some(notice) = v["update"].as_str() {
            lines.push(ink(format!("  {notice}"), "33"))
        }
        if let Some(pair) = v["pairing"].as_str() {
            lines.push(ink(
                format!("  Pair / 配对  ·  {}   awaconnect pair-wait", safe(pair)),
                "33",
            ))
        }
        if number(&v["pendingApprovals"]) > 0 {
            lines.push(ink(
                format!(
                    "  Approval / 待审批  ·  {}   awaconnect ls",
                    v["pendingApprovals"]
                ),
                "33",
            ))
        }
        let tr = &v["traversal"];
        if tr.is_object() && number(&tr["age"]) < 45 {
            lines.push(ink(
                format!(
                    "  IPv4  ·  协调 {}/{}  ·  探测轮次 {}  ·  {}",
                    tr["attempt"],
                    tr["max"],
                    tr["rounds"],
                    text(&tr["path"])
                ),
                "36",
            ));
        }
        for (_, message) in &self.recent {
            lines.push(ink(format!("  !  {message}"), "1;33"));
        }
        lines.push(ink(layout.rule(cols.saturating_sub(6).min(100)), "2"));
        for (i, d) in rows(&v["devices"]).iter().enumerate() {
            if lines.len() + 3 >= height {
                lines.push(ink(
                    format!(
                        "  + {}  ·  watch <device> 查看单台设备",
                        rows(&v["devices"]).len() - i
                    ),
                    "33",
                ));
                break;
            }
            let latency = d["rttUs"]
                .as_u64()
                .map(|r| format!("{:.1} ms", r as f64 / 1000.))
                .unwrap_or_else(|| "—".into());
            let id = text(&d["id"]);
            let label = text(&d["label"]);
            let state = label.split(" / ").nth(1).unwrap_or(&label);
            let path = transport(
                d["path"].as_str().unwrap_or_default(),
                d["carrier"].as_str().unwrap_or_default(),
            );
            let net = d["family"].as_str().map(safe).unwrap_or_default();
            lines.push(ink(
                format!(
                    "  {}  ·  {state}   {path} {net}   {latency}   ·  {} 条连接",
                    truncate_str(&text(&d["name"]), 24, "…"),
                    d["sessions"]
                ),
                "1",
            ));
            let c = &self.peers[&id];
            let k = cols.saturating_sub(39).clamp(4, 60) / 2;
            lines.push(ink(
                format!(
                    "    ↓ {:>11}  {}    ↑ {:>11}  {}",
                    speed(&d["traffic"]["downBps"]),
                    c.graph(false, k, layout.legacy),
                    speed(&d["traffic"]["upBps"]),
                    c.graph(true, k, layout.legacy)
                ),
                "36",
            ));
        }
        if rows(&v["devices"]).is_empty() {
            lines.push(ink(
                "  No peers / 暂无设备，使用 awaconnect pair 添加".to_owned(),
                "33",
            ));
        }
        let at = number(&v["at"]) % 86400;
        let keys = if v["waitForEnter"] == true {
            "   ·   Enter 返回"
        } else {
            ""
        };
        lines.push(ink(
            format!(
                "  {:02}:{:02}:{:02} UTC   ·   UDP dropped {}{}   ·   Ctrl+C 停止",
                at / 3600,
                at / 60 % 60,
                at % 60,
                t["dropped"],
                keys
            ),
            "2",
        ));
        lines.join("\n")
    }
}

pub(super) async fn watch(
    root: &Path,
    query: Option<String>,
    interval: u64,
    count: Option<u64>,
    json: bool,
) -> Result<Option<Value>> {
    let mut samples = Samples::default();
    let term = Term::stdout();
    let screen = !json && interactive();
    let mut previous = 0;
    let mut last = None;
    let mut filter = None;
    let mut done = 0;
    let mut leave = None;
    loop {
        let st = status(root).await?;
        if let Some(q) = &query
            && filter.is_none()
        {
            filter = Some(field(choose(&st["devices"], "id", Some(q))?, "id")?.to_owned())
        }
        let now = Instant::now();
        let dt = last
            .replace(now)
            .map(|t| now.saturating_duration_since(t))
            .unwrap_or_default();
        let mut frame = samples.sample(&st, dt, filter.as_deref())?;
        if screen && count.is_none() {
            if done % 3600 == 0 {
                upgrade::automatic(root, &st);
            }
            frame["update"] = json!(upgrade::notice(&st));
            frame["waitForEnter"] = json!(true);
        }
        if json {
            if writeln!(std::io::stdout().lock(), "{}", ok(frame)).is_err() {
                break;
            }
        } else {
            let (h, w) = if screen { term.size() } else { (u16::MAX, 106) };
            let view = samples.render(
                &frame,
                usize::from(w).clamp(24, 180),
                usize::from(h).saturating_sub(1),
                screen && term.features().colors_supported(),
            );
            if screen && previous > 0 {
                term.clear_last_lines(previous)?;
            }
            if term.write_line(&view).is_err() {
                break;
            }
            previous = view.lines().count();
        }
        done += 1;
        if count.is_some_and(|n| done >= n) {
            break;
        }
        if screen && count.is_none() && leave.is_none() {
            let (tx, rx) = tokio::sync::oneshot::channel();
            // Cooked input keeps SSH's signal handling and the cursor intact.
            std::thread::spawn(move || {
                let _ = std::io::stdin().read_line(&mut String::new());
                let _ = tx.send(());
            });
            leave = Some(rx);
        }
        let delay = sleep(Duration::from_secs(interval));
        if let Some(wait) = leave.as_mut() {
            tokio::select! {_=wait=>break,_=delay=>{}}
        } else {
            delay.await;
        }
    }
    Ok(None)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn legacy_graph_has_one_cell_per_sample_including_empty_space() {
        let mut c = Counter::default();
        assert_eq!(c.graph(false, 5, true), ".....");
        c.points.push_back((0, 1));
        c.points.push_back((10, 2));
        assert_eq!(c.graph(false, 5, true), "....@");
        assert_eq!(c.graph(false, 5, false), "····█");
    }

    #[test]
    fn rate_can_never_spike_on_reset() {
        let mut c = Counter::default();
        assert_eq!(
            c.read(&json!({"sent":2000}), Duration::ZERO)["upBps"],
            Value::Null
        );
        assert_eq!(
            c.read(&json!({"sent":3000}), Duration::from_millis(500))["upBps"],
            2000
        );
        assert!(c.read(&json!({"sent":2}), Duration::from_secs(1))["upBps"].is_null());
        assert!(c.points.is_empty());
    }
    #[test]
    fn paths_do_not_depend_on_video_or_latency_samples() {
        let mut samples = Samples::default();
        let mut st = json!({"id":"self","devices":[{"id":"pc","trusted":true}],
            "sessions":[{"peer":"pc","path":"relay","carrier":"quic"},
                {"peer":"pc","protocol":"catalog","path":"direct","carrier":"quic"}]});
        let read = |samples: &mut Samples, st: &Value| {
            samples.sample(st, Duration::from_secs(1), None).unwrap()["devices"][0].clone()
        };
        let first = read(&mut samples, &st);
        assert_eq!(first["path"], "relay");
        assert_eq!(first["sessions"], 1);
        st["sessions"][1]["protocol"] = json!("tcp");
        st["sessions"][1]["rttUs"] = json!(3000);
        let mixed = read(&mut samples, &st);
        assert_eq!(mixed["path"], "mixed");
        assert_eq!(mixed["carrier"], "quic");
        assert_eq!(mixed["sessions"], 2);
        st["sessions"][1]["interrupted"] = json!(true);
        let remaining = read(&mut samples, &st);
        assert_eq!(remaining["path"], "relay");
        assert_eq!(remaining["sessions"], 1);
        assert_eq!(remaining["rttUs"], Value::Null);
    }

    #[test]
    fn count_share_changes_once_and_only_live_video_drops() {
        let mut s = Samples::default();
        let dt = Duration::from_secs(1);
        let mut st = json!({"id":"self","account":{"code":"sensitive"},"devices":[{"id":"abc","trusted":true,"contact":{"catalog":{"id":"a","change":"added"}}}],
            "sessions":[{"id":"v","peer":"abc","video":true,"videoDrops":500}]});
        let first = s.sample(&st, dt, None).unwrap();
        assert_eq!(rows(&first["events"]).len(), 0);
        assert!(!first.to_string().contains("sensitive"));
        st["devices"][0]["contact"]["catalog"] = json!({"id":"b","change":"removed"});
        st["sessions"][0]["videoDrops"] = json!(513);
        assert_eq!(rows(&s.sample(&st, dt, None).unwrap()["events"]).len(), 2);
        assert_eq!(rows(&s.sample(&st, dt, None).unwrap()["events"]).len(), 0);
    }
}
