use std::env;

use async_trait::async_trait;
use pingora_core::apps::HttpServerOptions;
use pingora_core::listeners::tls::TlsSettings;
use pingora_core::server::configuration::{Opt, ServerConf};
use pingora_core::server::Server;
use pingora_core::tls::ssl::SslVersion;
use pingora_core::upstreams::peer::HttpPeer;
use pingora_core::Result;
use pingora_proxy::{ProxyHttp, ProxyServiceBuilder, Session};

const TLS13_CIPHER_SUITE: &str = "TLS_AES_128_GCM_SHA256";
const TLS12_CIPHER_SUITE: &str = "ECDHE-RSA-AES128-GCM-SHA256";

trait Tls13CipherPin {
    fn set_ciphersuites(&mut self, suite: &str) -> Result<(), i32>;
}

impl Tls13CipherPin for TlsSettings {
    fn set_ciphersuites(&mut self, suite: &str) -> Result<(), i32> {
        let id: u16 = match suite {
            "TLS_AES_128_GCM_SHA256" => 0x1301,
            "TLS_AES_256_GCM_SHA384" => 0x1302,
            "TLS_CHACHA20_POLY1305_SHA256" => 0x1303,
            _ => return Err(-1),
        };
        let rc = unsafe {
            pingora_core::tls::ssl_sys::SSL_CTX_set1_tls13_ciphers(
                self.as_ptr(),
                &id,
                std::ptr::null(),
                1,
            )
        };
        if rc == 1 {
            Ok(())
        } else {
            Err(rc)
        }
    }
}

struct Forwarder {
    upstream: String,
    origin_tls: bool,
    origin_h2: bool,
    sni: String,
}

#[async_trait]
impl ProxyHttp for Forwarder {
    type CTX = ();

    fn new_ctx(&self) -> Self::CTX {}

    async fn upstream_peer(
        &self,
        _session: &mut Session,
        _ctx: &mut Self::CTX,
    ) -> Result<Box<HttpPeer>> {
        let mut peer = HttpPeer::new(&self.upstream, self.origin_tls, self.sni.clone());
        if self.origin_tls {
            peer.options.verify_cert = false;
            peer.options.verify_hostname = false;
        }
        if self.origin_h2 {
            peer.options.set_http_version(2, 2);
            peer.options.max_h2_streams = 100;
            peer.options.h2_stream_window_size = Some(64 * 1024);
            peer.options.h2_connection_window_size = Some(1024 * 1024);
        }
        Ok(Box::new(peer))
    }
}

struct Config {
    listen: String,
    upstream: String,
    listen_tls: bool,
    listen_h2: bool,
    origin_tls: bool,
    origin_h2: bool,
    cert: Option<String>,
    sni: String,
    work_stealing: Option<bool>,
}

fn parse_args() -> Config {
    let mut cfg = Config {
        listen: "127.0.0.1:8080".to_string(),
        upstream: "127.0.0.1:8081".to_string(),
        listen_tls: false,
        listen_h2: false,
        origin_tls: false,
        origin_h2: false,
        cert: None,
        sni: "localhost".to_string(),
        work_stealing: None,
    };
    let args: Vec<String> = env::args().collect();
    let mut i = 1;
    while i < args.len() {
        let key = args[i].as_str();
        let next = || {
            args.get(i + 1)
                .cloned()
                .unwrap_or_else(|| panic!("missing value for {key}"))
        };
        match key {
            "--listen" => {
                cfg.listen = next();
                i += 1;
            }
            "--upstream" => {
                cfg.upstream = next();
                i += 1;
            }
            "--listen-tls" => cfg.listen_tls = true,
            "--listen-h2" => cfg.listen_h2 = true,
            "--origin-tls" => cfg.origin_tls = true,
            "--origin-h2" => cfg.origin_h2 = true,
            "--cert" => {
                cfg.cert = Some(next());
                i += 1;
            }
            "--sni" => {
                cfg.sni = next();
                i += 1;
            }
            "--work-stealing" => {
                let value = next();
                cfg.work_stealing = Some(match value.as_str() {
                    "on" => true,
                    "off" => false,
                    other => panic!("invalid value for --work-stealing: {other} (expected on or off)"),
                });
                i += 1;
            }
            "--version" => {
                println!(
                    "pingora-peer {} (pingora {})",
                    env!("CARGO_PKG_VERSION"),
                    "0.9.1"
                );
                std::process::exit(0);
            }
            other => panic!("unknown argument: {other}"),
        }
        i += 1;
    }
    cfg
}

fn main() {
    let cfg = parse_args();
    if cfg.listen_tls && cfg.cert.is_none() {
        eprintln!("--cert is required with --listen-tls");
        std::process::exit(2);
    }

    let mut conf = ServerConf::default();
    if let Ok(n) = std::thread::available_parallelism() {
        conf.threads = n.get();
    }
    conf.max_retries = 1;
    if let Some(work_stealing) = cfg.work_stealing {
        conf.work_stealing = work_stealing;
    }
    let mut server = Server::new_with_opt_and_conf(None::<Opt>, conf);
    server.bootstrap();

    let forwarder = Forwarder {
        upstream: cfg.upstream,
        origin_tls: cfg.origin_tls,
        origin_h2: cfg.origin_h2,
        sni: cfg.sni,
    };
    let mut server_opts = HttpServerOptions::default();
    server_opts.h2c = cfg.listen_h2 && !cfg.listen_tls;
    let mut service = ProxyServiceBuilder::new(&server.configuration, forwarder)
        .server_options(server_opts)
        .build();

    if cfg.listen_tls {
        let mut tls = TlsSettings::intermediate(cfg.cert.as_deref().unwrap(), cfg.cert.as_deref().unwrap())
            .expect("load certificate");
        tls.set_min_proto_version(Some(SslVersion::TLS1_3))
            .expect("pin TLS 1.3 minimum");
        tls.set_ciphersuites(TLS13_CIPHER_SUITE)
            .expect("pin TLS 1.3 cipher");
        tls.set_cipher_list(TLS12_CIPHER_SUITE)
            .expect("pin TLS 1.2 cipher");
        if cfg.listen_h2 {
            tls.enable_h2();
        }
        service.add_tls_with_settings(&cfg.listen, None, tls);
    } else {
        service.add_tcp(&cfg.listen);
    }

    server.add_service(service);
    server.run_forever();
}
