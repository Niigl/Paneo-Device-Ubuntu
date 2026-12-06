//! mTLS gRPC connection to the worker after approval: Hello + periodic status.

use std::time::Duration;

use anyhow::{Context, Result, bail};
use tonic::transport::{Certificate, Channel, ClientTlsConfig, Endpoint, Identity as TlsIdentity};

use crate::config::Config;
use crate::proto::device_service_client::DeviceServiceClient;
use crate::proto::{ConnectedDisplay, HelloRequest, StatusReport};
use crate::status::StatusCollector;
use crate::store::Credentials;

pub struct DeviceConnection<'a> {
    cfg: &'a Config,
    creds: &'a Credentials,
    key_pem: &'a str,
}

impl<'a> DeviceConnection<'a> {
    pub fn new(cfg: &'a Config, creds: &'a Credentials, key_pem: &'a str) -> Self {
        Self { cfg, creds, key_pem }
    }

    /// Keeps the connection alive forever, reconnecting with backoff on errors.
    pub async fn run(&self) -> Result<()> {
        let mut collector = StatusCollector::new();
        let mut backoff = Duration::from_secs(2);
        loop {
            match self.session(&mut collector, &mut backoff).await {
                Ok(()) => unreachable!("session only returns on error"),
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

    async fn session(&self, collector: &mut StatusCollector, backoff: &mut Duration) -> Result<()> {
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
        tracing::info!(device_id = %self.creds.device_id, "connected, reporting status every {}s", interval.as_secs());
        *backoff = Duration::from_secs(2);

        let mut ticker = tokio::time::interval(interval);
        ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        ticker.tick().await; // first tick fires immediately; hello already carried a status
        loop {
            ticker.tick().await;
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
