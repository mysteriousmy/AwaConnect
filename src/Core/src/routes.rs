//! Operator-controlled offline migration. Nothing here is exposed as a
//! remote RPC or a browser action. A snapshot does not contain trust pins,
//! certificates, device keys, invitation tokens or live authorization.
use crate::model::*;
use crate::store::{self, Store};
use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{io::Write, path::Path};

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Backup {
    version: u8,
    created: u64,
    instance: String,
    services: Vec<Service>,
    accesses: Vec<Access>,
}

pub fn export(root: &Path, out: &Path) -> Result<Value> {
    // The profile is replaced atomically. Read exactly one version, even if
    // the running agent commits another edit during the export.
    store::private_path(root, true)?;
    let profile: Profile =
        store::read_json(&Store::active_profile_path(root)?).context("profile_unavailable")?;
    profile.validate()?;
    let snapshot = Backup {
        version: VERSION,
        created: now(),
        instance: profile.center.context("not_ready")?.instance,
        services: profile.services,
        accesses: profile.accesses,
    };
    let bytes = serde_json::to_vec_pretty(&snapshot)?;
    ensure!(
        bytes.len() as u64 <= store::MAX_PROFILE_BYTES,
        "file_too_large"
    );
    let parent = out
        .parent()
        .filter(|dir| !dir.as_os_str().is_empty())
        .unwrap_or(Path::new("."));
    let mut file = tempfile::NamedTempFile::new_in(parent).context("save_failed")?;
    file.write_all(&bytes).context("save_failed")?;
    file.as_file().sync_all().context("save_failed")?;
    file.persist_noclobber(out)
        .map_err(|e| match e.error.kind() {
            std::io::ErrorKind::AlreadyExists => anyhow::anyhow!("file_exists"),
            _ => anyhow::anyhow!("save_failed"),
        })?;
    #[cfg(unix)]
    std::fs::File::open(parent)?.sync_all()?;
    Ok(
        json!({"sha256":digest(&bytes),"services":snapshot.services.len(),"accesses":snapshot.accesses.len()}),
    )
}

pub fn import(store: &Store, file: &Path, checksum: &str) -> Result<Value> {
    let mut profile = store.load()?;
    ensure!(
        profile.services.is_empty() && profile.accesses.is_empty(),
        "routes_not_empty"
    );
    let instance = &profile.center.as_ref().context("not_ready")?.instance;
    store::private_path(file, false)?;
    let bytes = store::read_file(file, store::MAX_PROFILE_BYTES)?;
    ensure!(
        is_hex(checksum, 64) && digest(&bytes) == checksum,
        "backup_mismatch"
    );
    let snapshot: Backup = serde_json::from_slice(&bytes).context("invalid_backup")?;
    ensure!(
        snapshot.version == VERSION
            && snapshot.created != 0
            && snapshot.services.len() + snapshot.accesses.len() <= MAX_ROUTES,
        "invalid_backup"
    );
    ensure!(&snapshot.instance == instance, "instance_mismatch");

    // Allocate new local IDs even on the original device. Otherwise an
    // old share might regain its former meaning after a later regrant.
    for mut service in snapshot.services {
        ensure!(
            service.allow.len() <= 64 && service.allow.iter().all(|v| is_hex(v, 64)),
            "invalid_backup"
        );
        service.id = id(16);
        service.revision = 1;
        service.enabled = false;
        service.allow.clear();
        profile.services.push(service);
    }
    for mut access in snapshot.accesses {
        access.id = id(16);
        access.enabled = false;
        profile.accesses.push(access);
    }
    // The usual profile validation runs before the durable atomic write.
    // Enabling later also checks the target against live management sockets.
    store.save(&profile)?;
    Ok(json!({"services":profile.services.len(),"accesses":profile.accesses.len(),"enabled":0}))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn maximum_policy_profile_round_trips_without_truncation() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let storage = Store::lock(dir.path().join("profile"), true)?;
        let mut p = storage.init("本机".into())?;
        p.trusted = (0..64)
            .map(|i| (format!("{i:064x}"), "名".repeat(48)))
            .collect();
        p.services = (0..MAX_ROUTES)
            .map(|i| Service {
                id: format!("{i:032x}"),
                name: "专".repeat(48),
                protocol: Protocol::Tcp,
                network: None,
                bundle: None,
                target: "127.0.0.1:8080".parse().unwrap(),
                same_port: true,
                allow: p.trusted.keys().cloned().collect(),
                enabled: false,
                expires: 0,
                revision: 1,
            })
            .collect();
        storage.save(&p)?;
        let loaded = storage.load()?;
        assert_eq!(loaded.services.len(), MAX_ROUTES);
        assert_eq!(loaded.services.last().unwrap().allow.len(), 64);
        assert_eq!(loaded.trusted, p.trusted);
        Ok(())
    }
}
