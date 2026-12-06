//! Agent configuration.
//!
//! Sources, later ones win:
//! 1. built-in defaults
//! 2. config file (`/etc/paneo/config.yml`, or `--config` / `PANEO_CONFIG`)
//! 3. environment variables (`PANEO_*`)
//! 4. command line parameters

use std::net::IpAddr;
use std::path::{Path, PathBuf};
use std::time::Duration;

use anyhow::{Context, Result, bail};
use clap::Parser;
use serde::Deserialize;

pub const DEFAULT_CONFIG_PATH: &str = "/etc/paneo/config.yml";

/// Paneo device agent: registers the device at the worker, waits for approval
/// and then keeps an mTLS gRPC connection to the worker.
#[derive(Debug, Parser)]
#[command(version, about)]
struct Cli {
    /// Config file (YAML). A missing default file is fine; a missing explicit one is an error.
    #[arg(long, env = "PANEO_CONFIG")]
    config: Option<PathBuf>,

    /// Base URL of the worker HTTP API (registration + approval polling),
    /// e.g. https://worker.example.com:7098
    #[arg(long, env = "PANEO_WORKER_URL")]
    worker_url: Option<String>,

    /// gRPC endpoint of the worker used after approval (mTLS),
    /// e.g. https://worker.example.com:7052
    #[arg(long, env = "PANEO_GRPC_ENDPOINT")]
    grpc_endpoint: Option<String>,

    /// Overrides the TLS server name used to verify the worker's gRPC
    /// certificate (defaults to the host of --grpc-endpoint).
    #[arg(long, env = "PANEO_GRPC_DOMAIN")]
    grpc_domain: Option<String>,

    /// Optional PEM file with an extra CA to trust for the worker HTTP API
    /// (e.g. when the worker uses a self-signed certificate).
    #[arg(long, env = "PANEO_WORKER_CA_FILE")]
    worker_ca_file: Option<PathBuf>,

    /// Resolves a host name of --worker-url to a fixed IP (like curl --resolve),
    /// e.g. "localhost=172.20.224.1". TLS still verifies the certificate against the
    /// host name, so a worker certificate for "localhost" can be reached via another IP.
    #[arg(long, env = "PANEO_WORKER_RESOLVE")]
    worker_resolve: Option<String>,

    /// Directory where key, CSR, registration state and certificates are kept.
    #[arg(long, env = "PANEO_STATE_DIR")]
    state_dir: Option<PathBuf>,

    /// Device name sent to the worker (defaults to the hostname).
    #[arg(long, env = "PANEO_DEVICE_NAME")]
    device_name: Option<String>,

    /// Seconds between approval polls (default 5).
    #[arg(long, env = "PANEO_POLL_INTERVAL")]
    poll_interval_secs: Option<u64>,

    /// Seconds between status reports over gRPC (default 30).
    #[arg(long, env = "PANEO_STATUS_INTERVAL")]
    status_interval_secs: Option<u64>,

    /// Log filter, e.g. "info" or "debug" (RUST_LOG wins if set).
    #[arg(long, env = "PANEO_LOG_LEVEL")]
    log_level: Option<String>,

    /// Testing only: renew the certificate once right after connecting, even if not due yet.
    #[arg(long, env = "PANEO_FORCE_RENEW", hide = true)]
    force_renew: bool,
}

/// Layout of /etc/paneo/config.yml. Every field is optional.
#[derive(Debug, Default, Deserialize)]
#[serde(default, deny_unknown_fields)]
struct FileConfig {
    worker: FileWorker,
    device: FileDevice,
    intervals: FileIntervals,
    log_level: Option<String>,
}

#[derive(Debug, Default, Deserialize)]
#[serde(default, deny_unknown_fields)]
struct FileWorker {
    url: Option<String>,
    grpc_endpoint: Option<String>,
    grpc_domain: Option<String>,
    ca_file: Option<PathBuf>,
    resolve: Option<String>,
}

#[derive(Debug, Default, Deserialize)]
#[serde(default, deny_unknown_fields)]
struct FileDevice {
    name: Option<String>,
    state_dir: Option<PathBuf>,
}

#[derive(Debug, Default, Deserialize)]
#[serde(default, deny_unknown_fields)]
struct FileIntervals {
    poll_seconds: Option<u64>,
    status_seconds: Option<u64>,
}

/// Final, merged configuration.
#[derive(Debug, Clone)]
pub struct Config {
    /// File the configuration was read from (None = no file).
    pub config_file: Option<PathBuf>,
    pub worker_url: String,
    pub grpc_endpoint: String,
    pub grpc_domain: Option<String>,
    pub worker_ca_file: Option<PathBuf>,
    pub worker_resolve: Option<(String, IpAddr)>,
    pub state_dir: PathBuf,
    pub device_name: Option<String>,
    pub poll_interval_secs: u64,
    pub status_interval_secs: u64,
    pub log_level: String,
    pub force_renew: bool,
}

impl Config {
    /// Parses the command line, reads the config file and merges everything.
    pub fn load() -> Result<Self> {
        let cli = Cli::parse();
        let (file, path) = read_file(cli.config.as_deref())?;
        Self::merge(cli, file, path)
    }

    fn merge(cli: Cli, file: FileConfig, config_file: Option<PathBuf>) -> Result<Self> {
        let source = config_file
            .as_ref()
            .map(|p| p.display().to_string())
            .unwrap_or_else(|| DEFAULT_CONFIG_PATH.to_string());

        let worker_url = non_empty(cli.worker_url)
            .or(non_empty(file.worker.url))
            .with_context(|| format!("worker URL missing: set worker.url in {source} (or --worker-url / PANEO_WORKER_URL)"))?;
        let grpc_endpoint = non_empty(cli.grpc_endpoint)
            .or(non_empty(file.worker.grpc_endpoint))
            .with_context(|| {
                format!("gRPC endpoint missing: set worker.grpc_endpoint in {source} (or --grpc-endpoint / PANEO_GRPC_ENDPOINT)")
            })?;

        let worker_resolve = non_empty(cli.worker_resolve)
            .or(non_empty(file.worker.resolve))
            .map(|v| parse_resolve(&v))
            .transpose()?;

        let cfg = Self {
            config_file,
            worker_url,
            grpc_endpoint,
            grpc_domain: non_empty(cli.grpc_domain).or(non_empty(file.worker.grpc_domain)),
            worker_ca_file: cli.worker_ca_file.or(file.worker.ca_file),
            worker_resolve,
            state_dir: cli
                .state_dir
                .or(file.device.state_dir)
                .unwrap_or_else(|| PathBuf::from(default_state_dir())),
            device_name: non_empty(cli.device_name).or(non_empty(file.device.name)),
            poll_interval_secs: cli.poll_interval_secs.or(file.intervals.poll_seconds).unwrap_or(5),
            status_interval_secs: cli.status_interval_secs.or(file.intervals.status_seconds).unwrap_or(30),
            log_level: non_empty(cli.log_level)
                .or(non_empty(file.log_level))
                .unwrap_or_else(|| "info".to_string()),
            force_renew: cli.force_renew,
        };

        for (name, url) in [("worker.url", &cfg.worker_url), ("worker.grpc_endpoint", &cfg.grpc_endpoint)] {
            if !(url.starts_with("https://") || url.starts_with("http://")) {
                bail!("{name} must start with https:// (got '{url}')");
            }
        }
        Ok(cfg)
    }

    pub fn device_name(&self) -> String {
        self.device_name.clone().unwrap_or_else(crate::status::hostname)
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

/// Reads the given file, or the default one if it exists.
fn read_file(explicit: Option<&Path>) -> Result<(FileConfig, Option<PathBuf>)> {
    let path = match explicit {
        Some(p) => p.to_path_buf(),
        None => {
            let default = PathBuf::from(DEFAULT_CONFIG_PATH);
            if !default.exists() {
                return Ok((FileConfig::default(), None));
            }
            default
        }
    };

    let text = std::fs::read_to_string(&path).with_context(|| format!("cannot read config file {}", path.display()))?;
    let file = parse_file(&text).with_context(|| format!("invalid config file {}", path.display()))?;
    Ok((file, Some(path)))
}

fn parse_file(text: &str) -> Result<FileConfig> {
    // An empty file (or only comments) is a valid, empty configuration.
    if text.lines().all(|l| l.trim().is_empty() || l.trim_start().starts_with('#')) {
        return Ok(FileConfig::default());
    }
    Ok(serde_norway::from_str(text)?)
}

fn non_empty(value: Option<String>) -> Option<String> {
    value.map(|v| v.trim().to_string()).filter(|v| !v.is_empty())
}

fn default_state_dir() -> &'static str {
    if cfg!(windows) {
        "./paneo-state"
    } else {
        "/var/lib/paneo-device"
    }
}

fn parse_resolve(value: &str) -> Result<(String, IpAddr)> {
    let (host, ip) = value.split_once('=').context("worker resolve: expected HOST=IP")?;
    let ip = ip.trim().parse().with_context(|| format!("worker resolve: invalid IP '{ip}'"))?;
    Ok((host.trim().to_string(), ip))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn cli(args: &[&str]) -> Cli {
        Cli::try_parse_from(std::iter::once("paneo-device").chain(args.iter().copied())).unwrap()
    }

    const EXAMPLE: &str = include_str!("../packaging/config.yml");

    #[test]
    fn example_config_parses_but_needs_worker() {
        // The shipped example is valid YAML for this layout, but the worker still has to be set.
        let file = parse_file(EXAMPLE).unwrap();
        assert_eq!(file.intervals.status_seconds, Some(30));
        let err = Config::merge(cli(&[]), file, None).unwrap_err();
        assert!(err.to_string().contains("worker.url"));
    }

    #[test]
    fn file_values_are_used() {
        let file = parse_file(
            "worker:\n  url: https://w:7098/\n  grpc_endpoint: https://w:7052\ndevice:\n  name: foyer\nintervals:\n  status_seconds: 60\n",
        )
        .unwrap();
        let cfg = Config::merge(cli(&[]), file, None).unwrap();
        assert_eq!(cfg.worker_url(), "https://w:7098");
        assert_eq!(cfg.device_name(), "foyer");
        assert_eq!(cfg.status_interval_secs, 60);
        assert_eq!(cfg.poll_interval_secs, 5);
        assert_eq!(cfg.state_dir, PathBuf::from(default_state_dir()));
    }

    #[test]
    fn command_line_overrides_file() {
        let file = parse_file("worker:\n  url: https://file:7098\n  grpc_endpoint: https://file:7052\n").unwrap();
        let cfg = Config::merge(cli(&["--worker-url", "https://cli:7098"]), file, None).unwrap();
        assert_eq!(cfg.worker_url, "https://cli:7098");
        assert_eq!(cfg.grpc_endpoint, "https://file:7052");
    }

    #[test]
    fn missing_worker_url_is_an_error() {
        let err = Config::merge(cli(&[]), FileConfig::default(), None).unwrap_err();
        assert!(err.to_string().contains("worker.url"));
    }

    #[test]
    fn unknown_keys_are_rejected() {
        assert!(parse_file("worker:\n  urll: https://typo\n").is_err());
    }

    #[test]
    fn empty_file_is_fine() {
        assert!(parse_file("# nothing yet\n\n").is_ok());
    }
}
