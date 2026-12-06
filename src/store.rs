//! Persistent device state on disk (survives restarts).
//!
//! Layout of the state directory:
//! - `device.key`        private key (PEM, 0600)
//! - `device.csr`        certificate signing request (PEM)
//! - `registration.json` request ID + poll secret while waiting for approval (0600)
//! - `device.json`       device ID assigned by the master
//! - `device.crt`        signed device certificate (PEM)
//! - `ca.crt`            CA certificate of the master (PEM)

use std::fs;
use std::io::ErrorKind;
use std::path::{Path, PathBuf};

use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PendingRegistration {
    pub request_id: String,
    pub poll_secret: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DeviceInfo {
    pub device_id: String,
}

#[derive(Debug, Clone)]
pub struct Credentials {
    pub device_id: String,
    pub cert_pem: String,
    pub ca_pem: String,
}

pub struct Store {
    dir: PathBuf,
}

impl Store {
    pub fn open(dir: &Path) -> Result<Self> {
        fs::create_dir_all(dir)
            .with_context(|| format!("cannot create state dir {}", dir.display()))?;
        set_permissions(dir, 0o700)?;
        Ok(Self { dir: dir.to_path_buf() })
    }

    fn path(&self, name: &str) -> PathBuf {
        self.dir.join(name)
    }

    // --- key / csr -------------------------------------------------------

    pub fn read_key(&self) -> Result<Option<String>> {
        self.read("device.key")
    }

    pub fn write_key(&self, pem: &str) -> Result<()> {
        self.write("device.key", pem, true)
    }

    pub fn read_csr(&self) -> Result<Option<String>> {
        self.read("device.csr")
    }

    pub fn write_csr(&self, pem: &str) -> Result<()> {
        self.write("device.csr", pem, false)
    }

    pub fn clear_csr(&self) -> Result<()> {
        self.remove("device.csr")
    }

    // --- registration ----------------------------------------------------

    pub fn read_registration(&self) -> Result<Option<PendingRegistration>> {
        self.read_json("registration.json")
    }

    pub fn write_registration(&self, reg: &PendingRegistration) -> Result<()> {
        self.write("registration.json", &serde_json::to_string_pretty(reg)?, true)
    }

    pub fn clear_registration(&self) -> Result<()> {
        self.remove("registration.json")
    }

    // --- credentials -----------------------------------------------------

    pub fn read_credentials(&self) -> Result<Option<Credentials>> {
        let info: Option<DeviceInfo> = self.read_json("device.json")?;
        let cert = self.read("device.crt")?;
        let ca = self.read("ca.crt")?;
        Ok(match (info, cert, ca) {
            (Some(info), Some(cert_pem), Some(ca_pem)) => Some(Credentials {
                device_id: info.device_id,
                cert_pem,
                ca_pem,
            }),
            _ => None,
        })
    }

    pub fn write_credentials(&self, creds: &Credentials) -> Result<()> {
        self.write("device.crt", &creds.cert_pem, false)?;
        self.write("ca.crt", &creds.ca_pem, false)?;
        let info = DeviceInfo { device_id: creds.device_id.clone() };
        self.write("device.json", &serde_json::to_string_pretty(&info)?, false)
    }

    /// Removes device ID + certificates (e.g. after the certificate expired), so the device
    /// registers again. Key and CSR are kept.
    pub fn clear_credentials(&self) -> Result<()> {
        self.remove("device.crt")?;
        self.remove("ca.crt")?;
        self.remove("device.json")
    }

    // --- helpers ---------------------------------------------------------

    fn read(&self, name: &str) -> Result<Option<String>> {
        match fs::read_to_string(self.path(name)) {
            Ok(s) => Ok(Some(s)),
            Err(e) if e.kind() == ErrorKind::NotFound => Ok(None),
            Err(e) => Err(e).with_context(|| format!("cannot read {name}")),
        }
    }

    fn read_json<T: for<'de> Deserialize<'de>>(&self, name: &str) -> Result<Option<T>> {
        self.read(name)?
            .map(|s| serde_json::from_str(&s).with_context(|| format!("{name} is corrupt")))
            .transpose()
    }

    /// Writes atomically (tmp file + rename).
    fn write(&self, name: &str, content: &str, secret: bool) -> Result<()> {
        let target = self.path(name);
        let tmp = self.path(&format!("{name}.tmp"));
        fs::write(&tmp, content).with_context(|| format!("cannot write {name}"))?;
        set_permissions(&tmp, if secret { 0o600 } else { 0o644 })?;
        fs::rename(&tmp, &target).with_context(|| format!("cannot replace {name}"))?;
        Ok(())
    }

    fn remove(&self, name: &str) -> Result<()> {
        match fs::remove_file(self.path(name)) {
            Ok(()) => Ok(()),
            Err(e) if e.kind() == ErrorKind::NotFound => Ok(()),
            Err(e) => Err(e).with_context(|| format!("cannot remove {name}")),
        }
    }
}

#[cfg(unix)]
fn set_permissions(path: &Path, mode: u32) -> Result<()> {
    use std::os::unix::fs::PermissionsExt;
    fs::set_permissions(path, fs::Permissions::from_mode(mode))
        .with_context(|| format!("cannot set permissions on {}", path.display()))
}

#[cfg(not(unix))]
fn set_permissions(_path: &Path, _mode: u32) -> Result<()> {
    Ok(())
}
