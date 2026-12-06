use std::path::PathBuf;
use std::time::Duration;

use clap::Parser;

/// Paneo device agent: registers the device at the worker, waits for approval
/// and then keeps an mTLS gRPC connection to the worker.
#[derive(Debug, Clone, Parser)]
#[command(version, about)]
pub struct Config {
    /// Base URL of the worker HTTP API (registration + approval polling),
    /// e.g. https://worker.example.com
    #[arg(long, env = "PANEO_WORKER_URL")]
    pub worker_url: String,

    /// gRPC endpoint of the worker used after approval (mTLS),
    /// e.g. https://worker.example.com:5001
    #[arg(long, env = "PANEO_GRPC_ENDPOINT")]
    pub grpc_endpoint: String,

    /// Overrides the TLS server name used to verify the worker's gRPC
    /// certificate (defaults to the host of --grpc-endpoint).
    #[arg(long, env = "PANEO_GRPC_DOMAIN")]
    pub grpc_domain: Option<String>,

    /// Optional PEM file with an extra CA to trust for the worker HTTP API
    /// (e.g. when the worker uses a self-signed certificate).
    #[arg(long, env = "PANEO_WORKER_CA_FILE")]
    pub worker_ca_file: Option<PathBuf>,

    /// Resolves a host name of --worker-url to a fixed IP (like curl --resolve),
    /// e.g. "localhost=172.20.224.1". TLS still verifies the certificate against the
    /// host name, so a worker certificate for "localhost" can be reached via another IP.
    #[arg(long, env = "PANEO_WORKER_RESOLVE", value_parser = parse_resolve)]
    pub worker_resolve: Option<(String, std::net::IpAddr)>,

    /// Directory where key, CSR, registration state and certificates are kept.
    #[arg(long, env = "PANEO_STATE_DIR", default_value = default_state_dir())]
    pub state_dir: PathBuf,

    /// Device name sent to the worker (defaults to the hostname).
    #[arg(long, env = "PANEO_DEVICE_NAME")]
    pub device_name: Option<String>,

    /// Seconds between approval polls.
    #[arg(long, env = "PANEO_POLL_INTERVAL", default_value_t = 5)]
    pub poll_interval_secs: u64,

    /// Seconds between status reports over gRPC.
    #[arg(long, env = "PANEO_STATUS_INTERVAL", default_value_t = 30)]
    pub status_interval_secs: u64,
}

impl Config {
    pub fn device_name(&self) -> String {
        self.device_name
            .clone()
            .unwrap_or_else(crate::status::hostname)
    }

    pub fn poll_interval(&self) -> Duration {
        Duration::from_secs(self.poll_interval_secs.max(1))
    }

    pub fn status_interval(&self) -> Duration {
        Duration::from_secs(self.status_interval_secs.max(1))
    }

    pub fn worker_url(&self) -> &str {
        self.worker_url.trim_end_matches('/')
    }
}

fn default_state_dir() -> &'static str {
    if cfg!(windows) {
        "./paneo-state"
    } else {
        "/var/lib/paneo-device"
    }
}

fn parse_resolve(value: &str) -> Result<(String, std::net::IpAddr), String> {
    let (host, ip) = value
        .split_once('=')
        .ok_or_else(|| "expected HOST=IP".to_string())?;
    let ip = ip.trim().parse().map_err(|e| format!("invalid IP '{ip}': {e}"))?;
    Ok((host.trim().to_string(), ip))
}
