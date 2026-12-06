//! mTLS gRPC connection to the worker after approval: Hello, periodic status and
//! automatic certificate renewal.

use std::time::{Duration, Instant, SystemTime};

use anyhow::{Context, Result, bail};
use tonic::transport::{Certificate, Channel, ClientTlsConfig, Endpoint, Identity as TlsIdentity};

use crate::certinfo::{Validity, fmt_time};
use crate::config::Config;
use crate::proto::device_service_client::DeviceServiceClient;
use crate::proto::{ConnectedDisplay, HelloRequest, RenewCertificateRequest, StatusReport};
use crate::status::StatusCollector;
use crate::store::{Credentials, Store};

/// After a failed renewal attempt, wait this long before trying again.
const RENEW_RETRY: Duration = Duration::from_secs(60 * 60);

/// Why the connection loop ended (it never ends on network errors, those are retried).
pub enum ConnectionEnd {
    /// The certificate expired before it could be renewed: the device must register again.
    CertificateExpired,
}

enum SessionEnd {
    /// A new certificate was stored; reconnect with it right away.
    Renewed(Credentials),
}

pub struct DeviceConnection<'a> {
    cfg: &'a Config,
    store: &'a Store,
    key_pem: &'a str,
    csr_pem: &'a str,
    creds: Credentials,
    last_renew_attempt: Option<Instant>,
}

impl<'a> DeviceConnection<'a> {
    pub fn new(cfg: &'a Config, store: &'a Store, key_pem: &'a str, csr_pem: &'a str, creds: Credentials) -> Self {
        Self { cfg, store, key_pem, csr_pem, creds, last_renew_attempt: None }
    }

    /// Keeps the connection alive, reconnecting with backoff on errors. Only returns when the
    /// certificate expired.
    pub async fn run(&mut self) -> Result<ConnectionEnd> {
        let mut collector = StatusCollector::new();
        let mut backoff = Duration::from_secs(2);
        loop {
            let validity = Validity::of_pem(&self.creds.cert_pem)?;
            if validity.expired_at(SystemTime::now()) {
                return Ok(ConnectionEnd::CertificateExpired);
            }

            match self.session(&mut collector, &mut backoff, validity).await {
                Ok(SessionEnd::Renewed(creds)) => {
                    self.creds = creds;
                    backoff = Duration::from_secs(2);
                    tracing::info!("reconnecting with the renewed certificate");
                }
                Err(e) => {
                    tracing::warn!("gRPC connection lost: {e:#}; reconnecting in {}s", backoff.as_secs());
                    tokio::time::sleep(backoff).await;
                    backoff = (backoff * 2).min(Duration::from_secs(60));
                }
            }
        }
    }

    fn endpoint(&self) -> Result<Endpoint> {
        let mut tls = ClientTlsConfig::new()
            .ca_certificate(Certificate::from_pem(&self.creds.ca_pem))
            .identity(TlsIdentity::from_pem(&self.creds.cert_pem, self.key_pem));
        if let Some(domain) = &self.cfg.grpc_domain {
            tls = tls.domain_name(domain.clone());
        }

        Ok(Channel::from_shared(self.cfg.grpc_endpoint.clone())
            .context("invalid gRPC endpoint")?
            .tls_config(tls)?
            .connect_timeout(Duration::from_secs(10))
            .timeout(Duration::from_secs(15))
            .http2_keep_alive_interval(Duration::from_secs(30))
            .keep_alive_while_idle(true))
    }

    async fn session(
        &mut self,
        collector: &mut StatusCollector,
        backoff: &mut Duration,
        validity: Validity,
    ) -> Result<SessionEnd> {
        tracing::info!(endpoint = %self.cfg.grpc_endpoint, "connecting to worker via mTLS");
        let channel = self.endpoint()?.connect().await.context("connect failed")?;
        let mut client = DeviceServiceClient::new(channel);

        let status = collector.collect();
        let mut last_displays = None;
        log_display_changes(&mut last_displays, &status.displays);
        let hello = client
            .hello(HelloRequest {
                device_id: self.creds.device_id.clone(),
                device_name: self.cfg.device_name(),
                agent_version: env!("CARGO_PKG_VERSION").to_string(),
                status: Some(status),
            })
            .await
            .context("hello failed")?
            .into_inner();

        if !hello.accepted {
            bail!("worker refused hello: {}", hello.message);
        }

        let interval = match hello.status_interval_seconds {
            0 => self.cfg.status_interval(),
            s => Duration::from_secs(s.into()),
        };
        tracing::info!(
            device_id = %self.creds.device_id,
            cert_valid_until = %fmt_time(validity.not_after),
            renewal_from = %fmt_time(validity.renewal_due_at()),
            "connected, reporting status every {}s",
            interval.as_secs()
        );
        *backoff = Duration::from_secs(2);

        let mut ticker = tokio::time::interval(interval);
        ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        loop {
            // First tick fires immediately: check the certificate right after connecting.
            ticker.tick().await;

            let forced = self.cfg.force_renew && self.last_renew_attempt.is_none();
            if (forced || validity.renewal_due(SystemTime::now())) && self.renew_attempt_allowed() {
                match self.renew(&mut client).await {
                    Ok(creds) => return Ok(SessionEnd::Renewed(creds)),
                    Err(e) => tracing::warn!(
                        "certificate renewal failed: {e:#}; retrying in {} min (valid until {})",
                        RENEW_RETRY.as_secs() / 60,
                        fmt_time(validity.not_after)
                    ),
                }
            }

            let status = collector.collect();
            log_display_changes(&mut last_displays, &status.displays);
            let ack = client
                .report_status(StatusReport {
                    device_id: self.creds.device_id.clone(),
                    status: Some(status),
                })
                .await
                .context("status report failed")?
                .into_inner();
            if ack.ok {
                tracing::debug!("status reported");
            } else {
                tracing::warn!("worker did not accept status: {}", ack.message);
            }
        }
    }

    fn renew_attempt_allowed(&self) -> bool {
        self.last_renew_attempt.is_none_or(|t| t.elapsed() >= RENEW_RETRY)
    }

    /// Asks the worker (and through it the master) for a new certificate for the same key and
    /// device ID, and stores it. The old certificate stays accepted until the new one is used.
    async fn renew(&mut self, client: &mut DeviceServiceClient<Channel>) -> Result<Credentials> {
        self.last_renew_attempt = Some(Instant::now());
        tracing::info!(device_id = %self.creds.device_id, "certificate renewal due, requesting a new certificate");

        let reply = client
            .renew_certificate(RenewCertificateRequest {
                device_id: self.creds.device_id.clone(),
                csr_pem: self.csr_pem.to_string(),
            })
            .await
            .context("renew request failed")?
            .into_inner();

        let validity = Validity::of_pem(&reply.certificate_pem).context("worker returned an invalid certificate")?;
        let creds = Credentials {
            device_id: self.creds.device_id.clone(),
            cert_pem: reply.certificate_pem,
            ca_pem: if reply.ca_certificate_pem.is_empty() { self.creds.ca_pem.clone() } else { reply.ca_certificate_pem },
        };
        self.store.write_credentials(&creds)?;

        tracing::info!(
            device_id = %creds.device_id,
            valid_until = %fmt_time(validity.not_after),
            "certificate renewed"
        );
        Ok(creds)
    }
}

/// Logs connected displays at startup and whenever a monitor is plugged in / removed.
fn log_display_changes(last: &mut Option<Vec<ConnectedDisplay>>, current: &[ConnectedDisplay]) {
    if last.as_deref() == Some(current) {
        return;
    }
    if current.is_empty() {
        tracing::info!("no display connected");
    }
    for d in current {
        tracing::info!(
            connector = %d.connector,
            "display: {} {}x{} px, {}x{} mm ({}\")",
            if d.name.is_empty() { "unknown" } else { &d.name },
            d.width_px, d.height_px, d.width_mm, d.height_mm, d.diagonal_inches
        );
    }
    *last = Some(current.to_vec());
}
