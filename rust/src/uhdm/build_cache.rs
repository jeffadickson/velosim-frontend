//! Content-hashed "skip identical" cache for `--uhdm` outputs (parity with the C# and C++26 frontends).
//!
//! A sidecar manifest records the option digest, the output hash and the SHA-256 of every source/include
//! read. Hits are verified in parallel; on misses dependency hashing runs on background threads concurrently
//! with elaboration. The cache is best-effort and never fails the compile path.

use std::collections::{BTreeSet, HashMap};
use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::thread;
use std::time::UNIX_EPOCH;

use crate::parsing::LanguageVersion;

const MAGIC: &str = "vfe.cache.v1";

/// One hashed input (source or transitively included header) recorded in a cache manifest.
#[derive(Debug, Clone)]
pub struct UhdmCacheDep {
    pub path: PathBuf,
    pub size: u64,
    pub mtime_ns: i128,
    pub sha256: String,
}

/// Everything besides file contents that influences the generated UHDM.
#[derive(Debug, Clone)]
pub struct UhdmCacheKey {
    pub top_module: String,
    pub language_version: LanguageVersion,
    pub single_unit: bool,
    pub input_files: Vec<String>,
    pub include_dirs: Vec<String>,
    pub predefines: Vec<String>,
    pub undefines: Vec<String>,
    pub param_overrides: HashMap<String, i64>,
}

// ---- SHA-256 (FIPS 180-4) ------------------------------------------------------------------
const K: [u32; 64] = [
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
    0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
    0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
    0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
];

struct Sha256 {
    h: [u32; 8],
    buf: [u8; 64],
    used: usize,
    total: u64,
}

impl Sha256 {
    fn new() -> Self {
        Self {
            h: [
                0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab,
                0x5be0cd19,
            ],
            buf: [0; 64],
            used: 0,
            total: 0,
        }
    }

    fn update(&mut self, mut data: &[u8]) {
        self.total += data.len() as u64;
        while !data.is_empty() {
            let take = data.len().min(64 - self.used);
            self.buf[self.used..self.used + take].copy_from_slice(&data[..take]);
            self.used += take;
            data = &data[take..];
            if self.used == 64 {
                let block = self.buf;
                self.block(&block);
                self.used = 0;
            }
        }
    }

    fn block(&mut self, p: &[u8; 64]) {
        let mut w = [0u32; 64];
        for i in 0..16 {
            w[i] = u32::from_be_bytes([p[i * 4], p[i * 4 + 1], p[i * 4 + 2], p[i * 4 + 3]]);
        }
        for i in 16..64 {
            let s0 = w[i - 15].rotate_right(7) ^ w[i - 15].rotate_right(18) ^ (w[i - 15] >> 3);
            let s1 = w[i - 2].rotate_right(17) ^ w[i - 2].rotate_right(19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16]
                .wrapping_add(s0)
                .wrapping_add(w[i - 7])
                .wrapping_add(s1);
        }
        let [mut a, mut b, mut c, mut d, mut e, mut f, mut g, mut h] = self.h;
        for i in 0..64 {
            let s1 = e.rotate_right(6) ^ e.rotate_right(11) ^ e.rotate_right(25);
            let ch = (e & f) ^ (!e & g);
            let t1 = h
                .wrapping_add(s1)
                .wrapping_add(ch)
                .wrapping_add(K[i])
                .wrapping_add(w[i]);
            let s0 = a.rotate_right(2) ^ a.rotate_right(13) ^ a.rotate_right(22);
            let maj = (a & b) ^ (a & c) ^ (b & c);
            let t2 = s0.wrapping_add(maj);
            h = g;
            g = f;
            f = e;
            e = d.wrapping_add(t1);
            d = c;
            c = b;
            b = a;
            a = t1.wrapping_add(t2);
        }
        for (slot, v) in self.h.iter_mut().zip([a, b, c, d, e, f, g, h]) {
            *slot = slot.wrapping_add(v);
        }
    }

    fn finish_hex(mut self) -> String {
        let bits = self.total * 8;
        self.update(&[0x80]);
        while self.used != 56 {
            self.update(&[0]);
        }
        self.update(&bits.to_be_bytes());
        let mut out = String::with_capacity(64);
        for word in self.h {
            out.push_str(&format!("{word:08x}"));
        }
        out
    }
}

/// SHA-256 of `data` as lowercase hex.
pub fn sha256_hex(data: &[u8]) -> String {
    let mut h = Sha256::new();
    h.update(data);
    h.finish_hex()
}

/// Streaming SHA-256 of a file as lowercase hex.
pub fn sha256_file_hex(path: &Path) -> std::io::Result<String> {
    let mut f = fs::File::open(path)?;
    let mut h = Sha256::new();
    let mut buf = vec![0u8; 1 << 16];
    loop {
        let n = f.read(&mut buf)?;
        if n == 0 {
            break;
        }
        h.update(&buf[..n]);
    }
    Ok(h.finish_hex())
}

// ---- helpers ---------------------------------------------------------------------------------
fn canon(p: &str) -> String {
    std::path::absolute(p)
        .map(|a| a.to_string_lossy().into_owned())
        .unwrap_or_else(|_| p.to_string())
}

fn mtime_ns(p: &Path) -> i128 {
    fs::metadata(p)
        .and_then(|m| m.modified())
        .ok()
        .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
        .map(|d| d.as_nanos() as i128)
        .unwrap_or(0)
}

fn tool_fingerprint() -> String {
    match std::env::current_exe() {
        Ok(exe) => {
            let size = fs::metadata(&exe).map(|m| m.len()).unwrap_or(0);
            format!("{}|{}|{}", exe.display(), size, mtime_ns(&exe))
        }
        Err(_) => "unknown".to_string(),
    }
}

/// Runs `f(i)` for `i in 0..n` on a small scoped thread pool.
fn parallel_for<F: Fn(usize) + Sync>(n: usize, f: F) {
    if n == 0 {
        return;
    }
    if n == 1 {
        f(0);
        return;
    }
    let workers = thread::available_parallelism()
        .map(|c| c.get())
        .unwrap_or(1)
        .min(n);
    let cursor = AtomicUsize::new(0);
    thread::scope(|s| {
        for _ in 0..workers {
            s.spawn(|| loop {
                let i = cursor.fetch_add(1, Ordering::Relaxed);
                if i >= n {
                    return;
                }
                f(i);
            });
        }
    });
}

/// Path of the sidecar manifest for a `.uhdm` output.
pub fn manifest_path(uhdm_path: &Path) -> PathBuf {
    let mut s = uhdm_path.as_os_str().to_os_string();
    s.push(".vfe_cache");
    PathBuf::from(s)
}

/// Digest of every non-content input that influences the generated UHDM.
pub fn compute_options_digest(key: &UhdmCacheKey) -> String {
    let mut s = String::new();
    s.push_str(MAGIC);
    s.push('\n');
    s.push_str(&tool_fingerprint());
    s.push('\n');
    s.push_str(&format!("top={}\n", key.top_module));
    s.push_str(&format!("std={}\n", key.language_version as i32));
    s.push_str(&format!("single={}\n", if key.single_unit { 1 } else { 0 }));
    for f in &key.input_files {
        s.push_str(&format!("file={}\n", canon(f)));
    }
    for d in &key.include_dirs {
        s.push_str(&format!("inc={}\n", canon(d)));
    }
    for d in &key.predefines {
        s.push_str(&format!("def={d}\n"));
    }
    for d in &key.undefines {
        s.push_str(&format!("undef={d}\n"));
    }
    let mut names: Vec<&String> = key.param_overrides.keys().collect();
    names.sort();
    for n in names {
        s.push_str(&format!("param={}={}\n", n, key.param_overrides[n]));
    }
    sha256_hex(s.as_bytes())
}

/// True only when the output and every recorded input still hash identically and options match.
pub fn try_check_hit(uhdm_path: &Path, key: &UhdmCacheKey) -> bool {
    check_hit_inner(uhdm_path, key).unwrap_or(false)
}

fn check_hit_inner(uhdm_path: &Path, key: &UhdmCacheKey) -> Option<bool> {
    let manifest = manifest_path(uhdm_path);
    if !uhdm_path.exists() || !manifest.exists() {
        return Some(false);
    }
    let text = fs::read_to_string(&manifest).ok()?;
    let lines: Vec<&str> = text
        .lines()
        .map(|l| l.trim_end_matches('\r'))
        .filter(|l| !l.is_empty())
        .collect();
    if lines.len() < 3 || lines[0] != MAGIC {
        return Some(false);
    }
    let mut options = String::new();
    let mut output: Option<(u64, String)> = None;
    let mut deps: Vec<UhdmCacheDep> = Vec::new();
    for line in &lines[1..] {
        if let Some(v) = line.strip_prefix("options=") {
            options = v.to_string();
        } else if let Some(v) = line.strip_prefix("output=") {
            let p: Vec<&str> = v.splitn(3, '|').collect();
            if p.len() != 3 {
                return Some(false);
            }
            let size: u64 = p[0].parse().ok()?;
            let _mt: i128 = p[1].parse().ok()?;
            output = Some((size, p[2].to_string()));
        } else if let Some(v) = line.strip_prefix("dep=") {
            let p: Vec<&str> = v.splitn(4, '|').collect();
            if p.len() != 4 {
                return Some(false);
            }
            deps.push(UhdmCacheDep {
                size: p[0].parse().ok()?,
                mtime_ns: p[1].parse().ok()?,
                sha256: p[2].to_string(),
                path: PathBuf::from(p[3]),
            });
        }
    }
    let (out_size, out_sha) = output?;
    if options.is_empty() || deps.is_empty() || options != compute_options_digest(key) {
        return Some(false);
    }
    if fs::metadata(uhdm_path).ok()?.len() != out_size {
        return Some(false);
    }
    if sha256_file_hex(uhdm_path).ok()? != out_sha {
        return Some(false);
    }
    let miss = AtomicBool::new(false);
    parallel_for(deps.len(), |i| {
        if miss.load(Ordering::Relaxed) {
            return;
        }
        let d = &deps[i];
        let ok = fs::metadata(&d.path)
            .map(|m| m.len() == d.size)
            .unwrap_or(false)
            && sha256_file_hex(&d.path)
                .map(|h| h == d.sha256)
                .unwrap_or(false);
        if !ok {
            miss.store(true, Ordering::Relaxed);
        }
    });
    Some(!miss.load(Ordering::Relaxed))
}

/// Starts hashing every dependency on a background thread (which fans out internally) so it overlaps elaboration.
pub fn begin_hash_dependencies(paths: Vec<PathBuf>) -> thread::JoinHandle<Vec<UhdmCacheDep>> {
    let unique: Vec<PathBuf> = paths.into_iter().collect::<BTreeSet<_>>().into_iter().collect();
    thread::spawn(move || {
        let slots: Vec<std::sync::Mutex<Option<UhdmCacheDep>>> =
            unique.iter().map(|_| std::sync::Mutex::new(None)).collect();
        let failed = AtomicBool::new(false);
        parallel_for(unique.len(), |i| {
            let p = &unique[i];
            let dep = fs::metadata(p).ok().and_then(|m| {
                sha256_file_hex(p).ok().map(|sha| UhdmCacheDep {
                    path: p.clone(),
                    size: m.len(),
                    mtime_ns: mtime_ns(p),
                    sha256: sha,
                })
            });
            match dep {
                Some(d) => *slots[i].lock().unwrap() = Some(d),
                None => failed.store(true, Ordering::Relaxed),
            }
        });
        if failed.load(Ordering::Relaxed) {
            return Vec::new();
        }
        slots
            .into_iter()
            .filter_map(|m| m.into_inner().ok().flatten())
            .collect()
    })
}

/// Writes the sidecar manifest atomically; failures are swallowed so a good compile is never broken.
pub fn save_manifest(
    uhdm_path: &Path,
    key: &UhdmCacheKey,
    handle: thread::JoinHandle<Vec<UhdmCacheDep>>,
) {
    let Ok(deps) = handle.join() else { return };
    if deps.is_empty() || !uhdm_path.exists() {
        return;
    }
    let Ok(meta) = fs::metadata(uhdm_path) else { return };
    let Ok(out_sha) = sha256_file_hex(uhdm_path) else { return };
    let mut text = String::new();
    text.push_str(MAGIC);
    text.push('\n');
    text.push_str(&format!("options={}\n", compute_options_digest(key)));
    text.push_str(&format!(
        "output={}|{}|{}\n",
        meta.len(),
        mtime_ns(uhdm_path),
        out_sha
    ));
    for d in &deps {
        text.push_str(&format!(
            "dep={}|{}|{}|{}\n",
            d.size,
            d.mtime_ns,
            d.sha256,
            d.path.display()
        ));
    }
    let manifest = manifest_path(uhdm_path);
    let mut tmp = manifest.as_os_str().to_os_string();
    tmp.push(format!(".{}.{:?}.tmp", std::process::id(), thread::current().id()));
    let tmp = PathBuf::from(tmp);
    if fs::write(&tmp, text.as_bytes()).is_err() {
        let _ = fs::remove_file(&tmp);
        return;
    }
    if fs::rename(&tmp, &manifest).is_err() {
        let _ = fs::remove_file(&manifest);
        if fs::rename(&tmp, &manifest).is_err() {
            let _ = fs::remove_file(&tmp);
        }
    }
}
