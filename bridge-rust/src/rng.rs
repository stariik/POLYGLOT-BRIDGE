//! Node-id generation. Not cryptographic — node ids only need to be unique
//! on one LAN segment, so splitmix64 seeded from wall clock, monotonic clock
//! and pid is plenty. (std has no RNG and pulling a crate for 16 random bytes
//! would break the zero-dependency rule.)

use std::time::{SystemTime, UNIX_EPOCH};

pub struct SplitMix64(pub u64);

impl SplitMix64 {
    pub fn next(&mut self) -> u64 {
        self.0 = self.0.wrapping_add(0x9E3779B97F4A7C15);
        let mut z = self.0;
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58476D1CE4E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D049BB133111EB);
        z ^ (z >> 31)
    }
}

pub fn node_id() -> [u8; 16] {
    let nanos = SystemTime::now().duration_since(UNIX_EPOCH).unwrap().subsec_nanos() as u64;
    let secs = SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_secs();
    let pid = std::process::id() as u64;
    let tick = std::time::Instant::now();
    // mix in the address of a stack value for a little ASLR entropy
    let stack = &tick as *const _ as u64;
    let mut rng = SplitMix64(secs ^ (nanos << 32) ^ (pid << 17) ^ stack);
    let (a, b) = (rng.next(), rng.next());
    let mut id = [0u8; 16];
    id[..8].copy_from_slice(&a.to_be_bytes());
    id[8..].copy_from_slice(&b.to_be_bytes());
    // stamp RFC 4122 version/variant bits so the id reads as a valid UUIDv4
    id[6] = (id[6] & 0x0F) | 0x40;
    id[8] = (id[8] & 0x3F) | 0x80;
    id
}

pub fn hex(id: &[u8; 16]) -> String {
    id.iter().map(|b| format!("{b:02x}")).collect()
}
