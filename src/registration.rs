//! Registration at the worker HTTP API and polling for approval.
//!
//! Expected worker endpoints (to be implemented on the worker side):
//!
//! `POST {worker}/api/devices/register`
//!   body:     { deviceName, hostname, osName, osVersion, kernelVersion,
//!               agentVersion, fingerprint, csr }
//!   response: { requestId, pollSecret }
//!
//! `GET {worker}/api/devices/register/{requestId}`  (header `X-Poll-Secret`)
//!   response: { status: "pending" | "approved" | "rejected",
//!               deviceId?, certificate?, caCertificate?, message? }
//!   404 → request unknown/expired, the device registers again.

use std::time::Duration;

use anyhow::{Context, Result, anyhow, bail};
use reqwest::StatusCode;
use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::config::Config;
use crate::identity::Identity;
use crate::status;
use crate::store::{Credentials, PendingRegistration, Store};

pub const POLL_SECRET_HEADER: &str = "X-Poll-Secret";

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct RegisterRequest<'a> {
    device_name: &'a str,
    hostname: String,
    os_name: String,
    os_version: String,
    kernel_version: String,
    agent_version: &'a str,
    fingerprint: &'a str,
    csr: &'a str,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RegisterResponse {
    request_id: String,
    poll_secret: String,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct PollResponse {
    /// String ("pending"/"Approved"/...) or numeric enum (0/1/2).
    status: Value,
    device_id: Option<String>,
    certificate: Option<String>,
    ca_certificate: Option<String>,
    message: Option<String>,
}

enum PollOutcome {
    Pending,
    Approved(Credentials),
    Rejected(Option<String>),
    /// The worker does not know the request (anymore).
    Unknown,
}

pub struct Registrar<'a> {
    cfg: &'a Config,
    store: &'a Store,
    identity: &'a Identity,
    http: reqwest::Client,
}

impl<'a> Registrar<'a> {
    pub fn new(cfg: &'a Config, store: &'a Store, identity: &'a Identity) -> Result<Self> {
        let mut builder = reqwest::Client::builder()
            .timeout(Duration::from_secs(15))
            .user_agent(concat!("paneo-device/", env!("CARGO_PKG_VERSION")));

        if let Some((host, ip)) = &cfg.worker_resolve {
            // Port 0: reqwest uses the port from the URL.
            builder = builder.resolve(host, std::net::SocketAddr::new(*ip, 0));
            tracing::info!(%host, %ip, "resolving worker host to fixed IP");
        }

        if let Some(path) = &cfg.worker_ca_file {
            let pem = std::fs::read(path)
                .with_context(|| format!("cannot read worker CA file {}", path.display()))?;
            let cert = reqwest::Certificate::from_pem(&pem).context("invalid worker CA file")?;
            builder = builder.add_root_certificate(cert);
        }

        Ok(Self { cfg, store, identity, http: builder.build()? })
    }

    /// Runs registration until the device is approved and returns the credentials.
    /// Resumes a pending registration from the store after a restart.
    pub async fn run(&self) -> Result<Credentials> {
        loop {
            let reg = match self.store.read_registration()? {
                Some(reg) => {
                    tracing::info!(request_id = %reg.request_id, "resuming pending registration");
                    reg
                }
                None => {
                    let reg = self.register_with_retry().await;
                    self.store.write_registration(&reg)?;
                    reg
                }
            };

            tracing::info!(
                request_id = %reg.request_id,
                fingerprint = %self.identity.fingerprint,
                "waiting for approval by the master, polling every {}s",
                self.cfg.poll_interval().as_secs()
            );

            match self.poll_until_decided(&reg).await? {
                PollOutcome::Approved(creds) => {
                    self.store.write_credentials(&creds)?;
                    self.store.clear_registration()?;
                    tracing::info!(device_id = %creds.device_id, "device approved, certificate stored");
                    return Ok(creds);
                }
                PollOutcome::Rejected(msg) => {
                    self.store.clear_registration()?;
                    bail!(
                        "registration was rejected by the master{}",
                        msg.map(|m| format!(": {m}")).unwrap_or_default()
                    );
                }
                PollOutcome::Unknown => {
                    tracing::warn!(request_id = %reg.request_id, "worker does not know the registration request anymore, registering again");
                    self.store.clear_registration()?;
                }
                PollOutcome::Pending => unreachable!(),
            }
        }
    }

    async fn register_with_retry(&self) -> PendingRegistration {
        let mut backoff = Duration::from_secs(2);
        loop {
            match self.register().await {
                Ok(reg) => return reg,
                Err(e) => {
                    tracing::warn!("registration failed: {e:#}; retrying in {}s", backoff.as_secs());
                    tokio::time::sleep(backoff).await;
                    backoff = (backoff * 2).min(Duration::from_secs(60));
                }
            }
        }
    }

    async fn register(&self) -> Result<PendingRegistration> {
        let device_name = self.cfg.device_name();
        let body = RegisterRequest {
            device_name: &device_name,
            hostname: status::hostname(),
            os_name: status::os_name(),
            os_version: status::os_version(),
            kernel_version: status::kernel_version(),
            agent_version: env!("CARGO_PKG_VERSION"),
            fingerprint: &self.identity.fingerprint,
            csr: &self.identity.csr_pem,
        };

        let url = format!("{}/api/devices/register", self.cfg.worker_url());
        tracing::info!(%url, device_name = %device_name, "sending registration to worker");

        let resp = self.http.post(&url).json(&body).send().await?;
        let status = resp.status();
        if !status.is_success() {
            let text = resp.text().await.unwrap_or_default();
            bail!("worker answered {status}: {text}");
        }
        let r: RegisterResponse = resp.json().await.context("invalid registration response")?;
        tracing::info!(request_id = %r.request_id, "registration accepted by worker");
        Ok(PendingRegistration { request_id: r.request_id, poll_secret: r.poll_secret })
    }

    async fn poll_until_decided(&self, reg: &PendingRegistration) -> Result<PollOutcome> {
        let mut ticker = tokio::time::interval(self.cfg.poll_interval());
        ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        loop {
            ticker.tick().await;
            match self.poll_once(reg).await {
                Ok(PollOutcome::Pending) => tracing::debug!("still pending"),
                Ok(outcome) => return Ok(outcome),
                Err(e) => tracing::warn!("approval poll failed: {e:#}"),
            }
        }
    }

    async fn poll_once(&self, reg: &PendingRegistration) -> Result<PollOutcome> {
        let url = format!("{}/api/devices/register/{}", self.cfg.worker_url(), reg.request_id);
        let resp = self
            .http
            .get(&url)
            .header(POLL_SECRET_HEADER, &reg.poll_secret)
            .send()
            .await?;

        match resp.status() {
            StatusCode::NOT_FOUND | StatusCode::GONE => return Ok(PollOutcome::Unknown),
            s if !s.is_success() => {
                let text = resp.text().await.unwrap_or_default();
                bail!("worker answered {s}: {text}");
            }
            _ => {}
        }

        let r: PollResponse = resp.json().await.context("invalid poll response")?;
        match parse_status(&r.status)? {
            Decision::Pending => Ok(PollOutcome::Pending),
            Decision::Rejected => Ok(PollOutcome::Rejected(r.message)),
            Decision::Approved => {
                let device_id = r.device_id.ok_or_else(|| anyhow!("approved without deviceId"))?;
                let cert_pem = r.certificate.ok_or_else(|| anyhow!("approved without certificate"))?;
                let ca_pem = r.ca_certificate.ok_or_else(|| anyhow!("approved without caCertificate"))?;
                Ok(PollOutcome::Approved(Credentials { device_id, cert_pem, ca_pem }))
            }
        }
    }
}

#[derive(Debug, PartialEq)]
enum Decision {
    Pending,
    Approved,
    Rejected,
}

fn parse_status(v: &Value) -> Result<Decision> {
    match v {
        Value::String(s) => match s.to_ascii_lowercase().as_str() {
            "pending" | "waiting" => Ok(Decision::Pending),
            "approved" => Ok(Decision::Approved),
            "rejected" | "notapproved" | "not_approved" | "denied" => Ok(Decision::Rejected),
            other => bail!("unknown registration status '{other}'"),
        },
        Value::Number(n) => match n.as_u64() {
            Some(0) => Ok(Decision::Pending),
            Some(1) => Ok(Decision::Approved),
            Some(2) => Ok(Decision::Rejected),
            _ => bail!("unknown registration status {n}"),
        },
        other => bail!("unexpected registration status {other}"),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn parses_string_and_numeric_status() {
        assert_eq!(parse_status(&json!("Pending")).unwrap(), Decision::Pending);
        assert_eq!(parse_status(&json!("approved")).unwrap(), Decision::Approved);
        assert_eq!(parse_status(&json!("Rejected")).unwrap(), Decision::Rejected);
        assert_eq!(parse_status(&json!(1)).unwrap(), Decision::Approved);
        assert!(parse_status(&json!("foo")).is_err());
    }
}
