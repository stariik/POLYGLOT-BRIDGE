//! POLYGLOT BRIDGE demo worker. Announces the `img.process` service over UDP,
//! accepts tiles over TCP, does the pixel math on a fixed thread pool sized
//! to the CPU, and reports its true load in heartbeats so the scheduler's
//! least-loaded routing has something honest to route on.
//!
//! Run several of these and kill one mid-job: the scheduler notices the
//! missed heartbeats within 3.5 s and reassigns the dead worker's tiles.

mod effects;

use bridge::node::{Config, Handler, Node};
use bridge::wire::{self, KIND_WORKER};
use std::collections::HashMap;

fn main() {
    let mut name = format!("worker-{}", std::process::id());
    let mut threads = 0usize;
    let mut args = std::env::args().skip(1);
    while let Some(a) = args.next() {
        match a.as_str() {
            "--name" => name = args.next().expect("--name needs a value"),
            "--threads" => threads = args.next().and_then(|v| v.parse().ok()).expect("--threads needs a number"),
            other => {
                eprintln!("unknown arg: {other}\nusage: worker [--name NAME] [--threads N]");
                std::process::exit(2);
            }
        }
    }

    let mut handlers: HashMap<String, Handler> = HashMap::new();
    handlers.insert("img.process".into(), Box::new(|payload: &[u8]| {
        // request: u8 effect, u16 w, u16 h, bytes rgba  (PROTOCOL.md §7.1)
        if payload.len() < 9 {
            return Err((wire::ERR_BAD_REQUEST, "img.process payload too short".into()));
        }
        let effect = payload[0];
        let w = u16::from_be_bytes([payload[1], payload[2]]) as usize;
        let h = u16::from_be_bytes([payload[3], payload[4]]) as usize;
        let n = u32::from_be_bytes([payload[5], payload[6], payload[7], payload[8]]) as usize;
        let rgba = &payload[9..];
        if rgba.len() != n {
            return Err((wire::ERR_BAD_REQUEST, "rgba length prefix mismatch".into()));
        }
        let out = effects::apply(effect, w, h, rgba).map_err(|e| (wire::ERR_BAD_REQUEST, e))?;
        // response: bytes rgba
        let mut resp = Vec::with_capacity(4 + out.len());
        resp.extend_from_slice(&(out.len() as u32).to_be_bytes());
        resp.extend_from_slice(&out);
        Ok(resp)
    }));

    let node = Node::start(
        Config {
            kind: KIND_WORKER,
            name: name.clone(),
            services: vec!["img.process".into()],
            listen: true,
            announce: true,
            wanted: vec![],
            pool_size: threads,
            discovery_port: bridge::node::DISCOVERY_PORT,
        },
        handlers,
    )
    .expect("worker failed to start");

    eprintln!("[worker] '{name}' ready on tcp port {} — ctrl-c (or kill it mid-job) to stop", node.listen_port);
    loop {
        std::thread::sleep(std::time::Duration::from_secs(60));
    }
}
