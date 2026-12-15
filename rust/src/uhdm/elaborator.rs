//! SystemVerilog CST -> Elaborated UHDM Database elaborator.
//!
//! Performs full module hierarchy unrolling, parameter override & constant evaluation,
//! generate-if / generate-for / generate-case expansion, package imports, typedef
//! (packed struct / union / enum) & bitwidth resolution, unpacked array/memory typespecs,
//! port connections, continuous assignments, procedural blocks, functions/tasks, and expressions.

use std::collections::{BTreeMap, HashMap, HashSet};

use crate::parsing::token_kind::TokenKind;
use crate::parsing::Token;
use crate::syntax::all_syntax::*;
use crate::syntax::{SyntaxKind, SyntaxList, SyntaxNodeLike, SyntaxTree};
use crate::text::SourceManager;

use super::graph::{UhdmDatabase, UhdmNodeId};
use super::vpi::*;

#[derive(Debug, Clone)]
pub struct ElaborationOptions {
    pub top_module: String,
    pub max_hierarchy_depth: usize,
    pub max_generate_iterations: usize,
    /// Auto-elaborate portless IEEE 1800 / OpenTitan / JasperGold bind-wrapper modules
    /// (`*_bind_fpv`, `*_bind`, or portless modules containing `bind` directives) alongside `--top`.
    pub auto_elaborate_bind_wrappers: bool,
    /// Flatten multi-dimensional unpacked arrays into 1D memories and linearize multi-index accesses.
    pub flatten_multidim_arrays: bool,
    /// Top-module integer parameter overrides (equivalent to CLI `-G` / `--param NAME=VAL`).
    pub param_overrides: HashMap<String, i64>,
}

impl Default for ElaborationOptions {
    fn default() -> Self {
        Self::new()
    }
}

impl ElaborationOptions {
    pub fn new() -> Self {
        Self {
            top_module: String::new(),
            max_hierarchy_depth: 64,
            max_generate_iterations: 4096,
            auto_elaborate_bind_wrappers: true,
            flatten_multidim_arrays: true,
            param_overrides: HashMap::new(),
        }
    }
}

pub struct UhdmElaborator;

impl UhdmElaborator {
    pub fn elaborate(trees: &[&SyntaxTree], options: &ElaborationOptions) -> UhdmDatabase {
        let _wide_guard = WidePoolGuard::enter();
        let mut opts = options.clone();
        if opts.max_hierarchy_depth == 0 {
            opts.max_hierarchy_depth = 64;
        }
        if opts.max_generate_iterations == 0 {
            opts.max_generate_iterations = 4096;
        }
        let mut imp = ElaboratorImpl::new(opts);
        imp.run(trees)
    }
}

#[derive(Clone, Copy)]
struct ModuleDef<'a> {
    decl: &'a ModuleDeclarationSyntax,
    sm: &'a SourceManager,
}

#[derive(Clone)]
struct BindEntry<'a> {
    target_module: String,
    raw_target: String,
    instantiation: &'a HierarchyInstantiationSyntax,
    sm: &'a SourceManager,
}

#[derive(Default)]
struct FxHasher {
    hash: u64,
}

impl std::hash::Hasher for FxHasher {
    #[inline(always)]
    fn write(&mut self, bytes: &[u8]) {
        const K: u64 = 0x517cc1b727220a95;
        let mut h = self.hash ^ (bytes.len() as u64);
        let mut i = 0usize;
        let len = bytes.len();
        while i + 8 <= len {
            let w = u64::from_ne_bytes([
                bytes[i],
                bytes[i + 1],
                bytes[i + 2],
                bytes[i + 3],
                bytes[i + 4],
                bytes[i + 5],
                bytes[i + 6],
                bytes[i + 7],
            ]);
            h = (h.rotate_left(5) ^ w).wrapping_mul(K);
            i += 8;
        }
        if i + 4 <= len {
            let w = u32::from_ne_bytes([bytes[i], bytes[i + 1], bytes[i + 2], bytes[i + 3]]) as u64;
            h = (h.rotate_left(5) ^ w).wrapping_mul(K);
            i += 4;
        }
        while i < len {
            h = (h.rotate_left(5) ^ bytes[i] as u64).wrapping_mul(K);
            i += 1;
        }
        self.hash = h;
    }

    #[inline(always)]
    fn write_u8(&mut self, i: u8) {
        self.hash = (self.hash.rotate_left(5) ^ i as u64).wrapping_mul(0x517cc1b727220a95);
    }

    #[inline(always)]
    fn write_u64(&mut self, i: u64) {
        self.hash = (self.hash.rotate_left(5) ^ i).wrapping_mul(0x517cc1b727220a95);
    }

    #[inline(always)]
    fn write_usize(&mut self, i: usize) {
        self.write_u64(i as u64);
    }

    #[inline(always)]
    fn finish(&self) -> u64 {
        self.hash
    }
}

type FxHashMap<K, V> = HashMap<K, V, std::hash::BuildHasherDefault<FxHasher>>;

thread_local! {
    static WIDE_POOL: std::cell::RefCell<Vec<Vec<u64>>> = const { std::cell::RefCell::new(Vec::new()) };
    static WIDE_POOL_DEPTH: std::cell::Cell<usize> = const { std::cell::Cell::new(0) };
}

struct WidePoolGuard;

impl WidePoolGuard {
    fn enter() -> Self {
        WIDE_POOL_DEPTH.with(|d| {
            let cur = d.get();
            if cur == 0 {
                WIDE_POOL.with(|p| p.borrow_mut().clear());
            }
            d.set(cur + 1);
        });
        Self
    }
}

impl Drop for WidePoolGuard {
    fn drop(&mut self) {
        WIDE_POOL_DEPTH.with(|d| {
            let next = d.get().saturating_sub(1);
            d.set(next);
            if next == 0 {
                WIDE_POOL.with(|p| {
                    let mut v = p.borrow_mut();
                    v.clear();
                    v.shrink_to_fit();
                });
            }
        });
    }
}

/// 16-byte Copy arbitrary-width bit vector with NonZeroU32 width niche so
/// `size_of::<ConstBits>() == 16` and `size_of::<Option<ConstBits>>() == 16`
/// (fits in two 64-bit registers RAX:RDX with zero heap/TLS traffic for <= 64 bits).
#[derive(Copy, Clone, Debug)]
struct ConstBits {
    lo: u64,
    width: std::num::NonZeroU32,
    /// bit 31 = is_signed, bits 0..30 = 1-based WIDE_POOL index (0 = inline <= 64 bits)
    meta: u32,
}

const _: () = assert!(std::mem::size_of::<ConstBits>() == 16);
const _: () = assert!(std::mem::size_of::<Option<ConstBits>>() == 16);

impl Default for ConstBits {
    #[inline(always)]
    fn default() -> Self {
        Self {
            lo: 0,
            width: std::num::NonZeroU32::new(32).unwrap(),
            meta: 0,
        }
    }
}

impl ConstBits {
    const SIGN_BIT: u32 = 0x8000_0000;
    const POOL_MASK: u32 = 0x7FFF_FFFF;

    #[inline(always)]
    fn width(self) -> u32 {
        self.width.get()
    }

    #[inline(always)]
    fn is_signed(self) -> bool {
        (self.meta & Self::SIGN_BIT) != 0
    }

    #[inline(always)]
    fn set_signed(&mut self, s: bool) {
        if s {
            self.meta |= Self::SIGN_BIT;
        } else {
            self.meta &= !Self::SIGN_BIT;
        }
    }

    #[inline(always)]
    fn pool_idx(self) -> usize {
        (self.meta & Self::POOL_MASK) as usize
    }

    #[inline(always)]
    fn is_wide(self) -> bool {
        (self.meta & Self::POOL_MASK) != 0
    }

    #[inline(always)]
    fn num_words(w: u32) -> usize {
        (w as usize).div_ceil(64)
    }

    #[inline(always)]
    fn top_mask(w: u32) -> u64 {
        let rem = w & 63;
        if rem == 0 {
            !0u64
        } else {
            (1u64 << rem) - 1
        }
    }

    #[inline(always)]
    fn make_inline(lo: u64, w: u32, is_signed: bool) -> Self {
        let clamped = w.clamp(1, 64);
        Self {
            lo: lo & Self::top_mask(clamped),
            width: std::num::NonZeroU32::new(clamped).unwrap(),
            meta: if is_signed { Self::SIGN_BIT } else { 0 },
        }
    }

    #[cold]
    #[inline(never)]
    fn from_words(mut words: Vec<u64>, width: u32, is_signed: bool) -> Self {
        let w = width.clamp(1, 65536);
        let nw = Self::num_words(w);
        words.resize(nw, 0);
        let rem = w & 63;
        if rem != 0 {
            words[nw - 1] &= (1u64 << rem) - 1;
        }
        let lo = words[0];
        if nw <= 1 {
            return Self::make_inline(lo, w, is_signed);
        }
        let idx = WIDE_POOL.with(|pool| {
            let mut p = pool.borrow_mut();
            p.push(words);
            p.len() as u32
        });
        Self {
            lo,
            width: std::num::NonZeroU32::new(w).unwrap(),
            meta: (idx & Self::POOL_MASK) | if is_signed { Self::SIGN_BIT } else { 0 },
        }
    }

    #[inline]
    fn get_word(self, i: usize) -> u64 {
        if i == 0 {
            return self.lo;
        }
        let pi = self.pool_idx();
        if pi == 0 {
            return 0;
        }
        WIDE_POOL.with(|pool| {
            let p = pool.borrow();
            p.get(pi - 1)
                .and_then(|v| v.get(i))
                .copied()
                .unwrap_or(0)
        })
    }

    #[inline(always)]
    fn zero(width: u32, is_signed: bool) -> Self {
        let w = width.clamp(1, 65536);
        if w <= 64 {
            return Self {
                lo: 0,
                width: std::num::NonZeroU32::new(w).unwrap(),
                meta: if is_signed { Self::SIGN_BIT } else { 0 },
            };
        }
        Self::zero_wide(w, is_signed)
    }

    #[cold]
    #[inline(never)]
    fn zero_wide(w: u32, is_signed: bool) -> Self {
        Self::from_words(vec![0u64; Self::num_words(w)], w, is_signed)
    }

    #[inline(always)]
    fn from_u64(v: u64, width: u32, is_signed: bool) -> Self {
        let w = width.clamp(1, 65536);
        if w <= 64 {
            return Self {
                lo: v & Self::top_mask(w),
                width: std::num::NonZeroU32::new(w).unwrap(),
                meta: if is_signed { Self::SIGN_BIT } else { 0 },
            };
        }
        Self::from_u64_wide(v, w, is_signed)
    }

    #[cold]
    #[inline(never)]
    fn from_u64_wide(v: u64, w: u32, is_signed: bool) -> Self {
        let mut words = vec![0u64; Self::num_words(w)];
        words[0] = v;
        Self::from_words(words, w, is_signed)
    }

    #[inline(always)]
    fn from_i64(v: i64, width: u32, is_signed: bool) -> Self {
        let w = width.clamp(1, 65536);
        if w <= 64 {
            return Self {
                lo: (v as u64) & Self::top_mask(w),
                width: std::num::NonZeroU32::new(w).unwrap(),
                meta: if is_signed { Self::SIGN_BIT } else { 0 },
            };
        }
        Self::from_i64_wide(v, w, is_signed)
    }

    #[cold]
    #[inline(never)]
    fn from_i64_wide(v: i64, w: u32, is_signed: bool) -> Self {
        let fill = if v < 0 { !0u64 } else { 0u64 };
        let mut words = vec![fill; Self::num_words(w)];
        words[0] = v as u64;
        Self::from_words(words, w, is_signed)
    }

    #[inline(always)]
    fn mask_top(&mut self) {
        if !self.is_wide() {
            self.lo &= Self::top_mask(self.width());
            return;
        }
        self.mask_top_wide();
    }

    #[cold]
    #[inline(never)]
    fn mask_top_wide(&mut self) {
        let pi = self.pool_idx();
        let w = self.width();
        let words = WIDE_POOL.with(|pool| pool.borrow()[pi - 1].clone());
        *self = Self::from_words(words, w, self.is_signed());
    }

    #[inline]
    fn or_low_bits(&mut self, bits: u64) {
        if !self.is_wide() {
            self.lo = (self.lo | bits) & Self::top_mask(self.width());
            return;
        }
        self.or_low_bits_wide(bits);
    }

    #[cold]
    #[inline(never)]
    fn or_low_bits_wide(&mut self, bits: u64) {
        let pi = self.pool_idx();
        let mut words = WIDE_POOL.with(|pool| pool.borrow()[pi - 1].clone());
        if !words.is_empty() {
            words[0] |= bits;
        }
        *self = Self::from_words(words, self.width(), self.is_signed());
    }

    #[inline(always)]
    fn is_zero(self) -> bool {
        if !self.is_wide() {
            return self.lo == 0;
        }
        self.is_zero_wide()
    }

    #[cold]
    #[inline(never)]
    fn is_zero_wide(self) -> bool {
        let pi = self.pool_idx();
        WIDE_POOL.with(|pool| pool.borrow()[pi - 1].iter().all(|&w| w == 0))
    }

    #[inline(always)]
    fn is_negative(self) -> bool {
        self.is_signed() && self.get_bit(self.width() - 1)
    }

    #[inline(always)]
    fn get_bit(self, idx: u32) -> bool {
        let w = self.width();
        if idx >= w {
            return false;
        }
        if !self.is_wide() {
            return ((self.lo >> idx) & 1) != 0;
        }
        ((self.get_word((idx >> 6) as usize) >> (idx & 63)) & 1) != 0
    }

    #[inline(always)]
    fn set_bit(&mut self, idx: u32, val: bool) {
        let w = self.width();
        if idx >= w {
            return;
        }
        if !self.is_wide() {
            let bit = 1u64 << idx;
            if val {
                self.lo |= bit;
            } else {
                self.lo &= !bit;
            }
            return;
        }
        self.set_bit_wide(idx, val);
    }

    #[cold]
    #[inline(never)]
    fn set_bit_wide(&mut self, idx: u32, val: bool) {
        let pi = self.pool_idx();
        let mut words = WIDE_POOL.with(|pool| pool.borrow()[pi - 1].clone());
        let wi = (idx >> 6) as usize;
        if wi < words.len() {
            let bit = 1u64 << (idx & 63);
            if val {
                words[wi] |= bit;
            } else {
                words[wi] &= !bit;
            }
        }
        *self = Self::from_words(words, self.width(), self.is_signed());
    }

    #[inline(always)]
    fn to_u64(self) -> u64 {
        self.lo
    }

    #[inline(always)]
    fn extend_u64(self, sign_extend: bool) -> u64 {
        let mut v = self.lo;
        let w = self.width();
        if sign_extend && w < 64 && ((v >> (w - 1)) & 1) != 0 {
            v |= !0u64 << w;
        }
        v
    }

    #[inline(always)]
    fn to_extended_u64(self) -> u64 {
        self.extend_u64(self.is_signed())
    }

    #[inline(always)]
    fn to_i64(self) -> i64 {
        self.to_extended_u64() as i64
    }

    #[inline(always)]
    fn resize(self, new_w: u32, new_signed: bool) -> Self {
        self.resize_with_ext(new_w, self.is_signed(), new_signed)
    }

    #[inline(always)]
    fn resize_with_ext(self, new_w: u32, sign_extend: bool, new_signed: bool) -> Self {
        let w = new_w.clamp(1, 65536);
        if w == self.width() && new_signed == self.is_signed() {
            return self;
        }
        if w <= 64 && !self.is_wide() {
            return Self::make_inline(self.extend_u64(sign_extend), w, new_signed);
        }
        self.resize_wide(w, sign_extend, new_signed)
    }

    #[cold]
    #[inline(never)]
    fn resize_wide(self, w: u32, sign_extend: bool, new_signed: bool) -> Self {
        let old_w = self.width();
        let nw = Self::num_words(w);
        if nw == 1 {
            return Self::make_inline(self.extend_u64(sign_extend), w, new_signed);
        }
        let mut dst = vec![0u64; nw];
        let old_nw = Self::num_words(old_w);
        let copy = old_nw.min(nw);
        for (i, slot) in dst.iter_mut().take(copy).enumerate() {
            *slot = self.get_word(i);
        }
        if w > old_w && sign_extend && self.get_bit(old_w - 1) {
            let rem = old_w & 63;
            let top = (old_w / 64) as usize;
            if rem != 0 && top < nw {
                dst[top] |= !0u64 << rem;
            }
            for slot in dst.iter_mut().skip(top + usize::from(rem != 0)) {
                *slot = !0u64;
            }
        }
        Self::from_words(dst, w, new_signed)
    }

    #[inline(always)]
    fn bit_not(self) -> Self {
        if !self.is_wide() {
            return Self::make_inline(!self.lo, self.width(), self.is_signed());
        }
        self.bit_not_wide()
    }

    #[cold]
    #[inline(never)]
    fn bit_not_wide(self) -> Self {
        let pi = self.pool_idx();
        let mut dst = WIDE_POOL.with(|pool| pool.borrow()[pi - 1].clone());
        for w in &mut dst {
            *w = !*w;
        }
        Self::from_words(dst, self.width(), self.is_signed())
    }

    #[inline(always)]
    fn bit_and(self, o: &Self) -> Self {
        let w = self.width().max(o.width());
        let sg = self.is_signed() && o.is_signed();
        if w <= 64 && !self.is_wide() && !o.is_wide() {
            return Self::make_inline(self.extend_u64(sg) & o.extend_u64(sg), w, sg);
        }
        self.bit_and_wide(*o, w, sg)
    }

    #[cold]
    #[inline(never)]
    fn bit_and_wide(self, o: Self, w: u32, sg: bool) -> Self {
        let a = self.resize_with_ext(w, sg, sg);
        let b = o.resize_with_ext(w, sg, sg);
        let nw = Self::num_words(w);
        let mut dst = vec![0u64; nw];
        for (i, slot) in dst.iter_mut().enumerate() {
            *slot = a.get_word(i) & b.get_word(i);
        }
        Self::from_words(dst, w, sg)
    }

    #[inline(always)]
    fn bit_or(self, o: &Self) -> Self {
        let w = self.width().max(o.width());
        let sg = self.is_signed() && o.is_signed();
        if w <= 64 && !self.is_wide() && !o.is_wide() {
            return Self::make_inline(self.extend_u64(sg) | o.extend_u64(sg), w, sg);
        }
        self.bit_or_wide(*o, w, sg)
    }

    #[cold]
    #[inline(never)]
    fn bit_or_wide(self, o: Self, w: u32, sg: bool) -> Self {
        let a = self.resize_with_ext(w, sg, sg);
        let b = o.resize_with_ext(w, sg, sg);
        let nw = Self::num_words(w);
        let mut dst = vec![0u64; nw];
        for (i, slot) in dst.iter_mut().enumerate() {
            *slot = a.get_word(i) | b.get_word(i);
        }
        Self::from_words(dst, w, sg)
    }

    #[inline(always)]
    fn bit_xor(self, o: &Self) -> Self {
        let w = self.width().max(o.width());
        let sg = self.is_signed() && o.is_signed();
        if w <= 64 && !self.is_wide() && !o.is_wide() {
            return Self::make_inline(self.extend_u64(sg) ^ o.extend_u64(sg), w, sg);
        }
        self.bit_xor_wide(*o, w, sg)
    }

    #[cold]
    #[inline(never)]
    fn bit_xor_wide(self, o: Self, w: u32, sg: bool) -> Self {
        let a = self.resize_with_ext(w, sg, sg);
        let b = o.resize_with_ext(w, sg, sg);
        let nw = Self::num_words(w);
        let mut dst = vec![0u64; nw];
        for (i, slot) in dst.iter_mut().enumerate() {
            *slot = a.get_word(i) ^ b.get_word(i);
        }
        Self::from_words(dst, w, sg)
    }

    #[inline(always)]
    fn add(self, o: &Self) -> Self {
        let w = self.width().max(o.width());
        let sg = self.is_signed() && o.is_signed();
        if w <= 64 && !self.is_wide() && !o.is_wide() {
            return Self::make_inline(
                self.extend_u64(sg).wrapping_add(o.extend_u64(sg)),
                w,
                sg,
            );
        }
        self.add_wide(*o, w, sg)
    }

    #[cold]
    #[inline(never)]
    fn add_wide(self, o: Self, w: u32, sg: bool) -> Self {
        let a = self.resize_with_ext(w, sg, sg);
        let b = o.resize_with_ext(w, sg, sg);
        let nw = Self::num_words(w);
        let mut dst = vec![0u64; nw];
        let mut carry = 0u64;
        for (i, slot) in dst.iter_mut().enumerate() {
            let aw = a.get_word(i);
            let bw = b.get_word(i);
            let (s1, c1) = aw.overflowing_add(bw);
            let (s2, c2) = s1.overflowing_add(carry);
            *slot = s2;
            carry = u64::from(c1 || c2);
        }
        Self::from_words(dst, w, sg)
    }

    #[inline(always)]
    fn sub(self, o: &Self) -> Self {
        let w = self.width().max(o.width());
        let sg = self.is_signed() && o.is_signed();
        if w <= 64 && !self.is_wide() && !o.is_wide() {
            return Self::make_inline(
                self.extend_u64(sg).wrapping_sub(o.extend_u64(sg)),
                w,
                sg,
            );
        }
        self.sub_wide(*o, w, sg)
    }

    #[cold]
    #[inline(never)]
    fn sub_wide(self, o: Self, w: u32, sg: bool) -> Self {
        let a = self.resize_with_ext(w, sg, sg);
        let b = o.resize_with_ext(w, sg, sg);
        let nw = Self::num_words(w);
        let mut dst = vec![0u64; nw];
        let mut borrow = 0u64;
        for (i, slot) in dst.iter_mut().enumerate() {
            let aw = a.get_word(i);
            let bw = b.get_word(i);
            let (d1, b1) = aw.overflowing_sub(bw);
            let (d2, b2) = d1.overflowing_sub(borrow);
            *slot = d2;
            borrow = u64::from(b1 || b2);
        }
        Self::from_words(dst, w, sg)
    }

    #[inline(always)]
    fn neg(self) -> Self {
        if !self.is_wide() {
            return Self::make_inline(0u64.wrapping_sub(self.lo), self.width(), self.is_signed());
        }
        Self::zero(self.width(), self.is_signed()).sub(&self)
    }

    #[inline(always)]
    fn mul(self, o: &Self) -> Self {
        let w = self.width().max(o.width());
        let sg = self.is_signed() && o.is_signed();
        if w <= 64 && !self.is_wide() && !o.is_wide() {
            return Self::make_inline(
                self.extend_u64(sg).wrapping_mul(o.extend_u64(sg)),
                w,
                sg,
            );
        }
        self.mul_wide(*o, w, sg)
    }

    #[cold]
    #[inline(never)]
    fn mul_wide(self, o: Self, w: u32, sg: bool) -> Self {
        let a = self.resize_with_ext(w, sg, sg);
        let b = o.resize_with_ext(w, sg, sg);
        let nw = Self::num_words(w);
        let mut dst = vec![0u64; nw];
        for i in 0..nw {
            let mut carry = 0u128;
            let aw = a.get_word(i) as u128;
            for j in 0..(nw - i) {
                let prod = aw * (b.get_word(j) as u128) + (dst[i + j] as u128) + carry;
                dst[i + j] = prod as u64;
                carry = prod >> 64;
            }
        }
        Self::from_words(dst, w, sg)
    }

    #[inline(always)]
    fn shl(self, shift: u32) -> Self {
        if shift == 0 {
            return self;
        }
        let w = self.width();
        if !self.is_wide() {
            if shift >= w {
                return Self::zero(w, self.is_signed());
            }
            return Self::make_inline(self.lo << shift, w, self.is_signed());
        }
        self.shl_wide(shift)
    }

    #[cold]
    #[inline(never)]
    fn shl_wide(self, shift: u32) -> Self {
        let w = self.width();
        if shift >= w {
            return Self::zero(w, self.is_signed());
        }
        let nw = Self::num_words(w);
        let mut dst = vec![0u64; nw];
        let ws = (shift / 64) as usize;
        let bs = shift & 63;
        for i in (ws..nw).rev() {
            let mut v = self.get_word(i - ws) << bs;
            if bs != 0 && i > ws {
                v |= self.get_word(i - ws - 1) >> (64 - bs);
            }
            dst[i] = v;
        }
        Self::from_words(dst, w, self.is_signed())
    }

    #[inline(always)]
    fn lshr(self, shift: u32) -> Self {
        if shift == 0 {
            return self;
        }
        let w = self.width();
        if !self.is_wide() {
            if shift >= w {
                return Self::zero(w, self.is_signed());
            }
            return Self::make_inline(self.lo >> shift, w, self.is_signed());
        }
        self.lshr_wide(shift)
    }

    #[cold]
    #[inline(never)]
    fn lshr_wide(self, shift: u32) -> Self {
        let w = self.width();
        if shift >= w {
            return Self::zero(w, self.is_signed());
        }
        let nw = Self::num_words(w);
        let mut dst = vec![0u64; nw];
        let ws = (shift / 64) as usize;
        let bs = shift & 63;
        for (i, slot) in dst.iter_mut().take(nw - ws).enumerate() {
            let mut v = self.get_word(i + ws) >> bs;
            if bs != 0 && i + ws + 1 < nw {
                v |= self.get_word(i + ws + 1) << (64 - bs);
            }
            *slot = v;
        }
        Self::from_words(dst, w, self.is_signed())
    }

    #[inline]
    fn ashr(self, shift: u32) -> Self {
        if shift == 0 {
            return self;
        }
        if !self.is_negative() {
            return self.lshr(shift);
        }
        let w = self.width();
        if !self.is_wide() {
            if shift >= w {
                return Self::make_inline(!0u64, w, self.is_signed());
            }
            let v = (self.lo >> shift) | (!0u64 << (w - shift));
            return Self::make_inline(v, w, self.is_signed());
        }
        self.ashr_wide(shift)
    }

    #[cold]
    #[inline(never)]
    fn ashr_wide(self, shift: u32) -> Self {
        let w = self.width();
        if shift >= w {
            return Self::from_words(vec![!0u64; Self::num_words(w)], w, self.is_signed());
        }
        let mut r = self.lshr_wide(shift);
        let fill_from = w - shift;
        let pi = r.pool_idx();
        let mut dst = WIDE_POOL.with(|pool| pool.borrow()[pi - 1].clone());
        for b in fill_from..w {
            dst[(b >> 6) as usize] |= 1u64 << (b & 63);
        }
        r = Self::from_words(dst, w, self.is_signed());
        r
    }

    #[inline(always)]
    fn cmp_val(self, o: &Self) -> i32 {
        if !self.is_wide() && !o.is_wide() {
            if self.width() == 32 && o.width() == 32 && self.is_signed() && o.is_signed() {
                let ia = (self.lo as u32) as i32;
                let ib = (o.lo as u32) as i32;
                return if ia < ib { -1 } else if ia > ib { 1 } else { 0 };
            }
            let w = self.width().max(o.width());
            let sg = self.is_signed() && o.is_signed();
            let mask = Self::top_mask(w);
            let av = self.extend_u64(sg) & mask;
            let bv = o.extend_u64(sg) & mask;
            if sg {
                let sbit = 1u64 << (w - 1);
                let na = (av & sbit) != 0;
                let nb = (bv & sbit) != 0;
                if na != nb {
                    return if na { -1 } else { 1 };
                }
            }
            return if av < bv { -1 } else if av > bv { 1 } else { 0 };
        }
        self.cmp_val_wide(*o)
    }

    #[cold]
    #[inline(never)]
    fn cmp_val_wide(self, o: Self) -> i32 {
        let w = self.width().max(o.width());
        let sg = self.is_signed() && o.is_signed();
        let a = self.resize_with_ext(w, sg, sg);
        let b = o.resize_with_ext(w, sg, sg);
        if sg {
            let na = a.is_negative();
            let nb = b.is_negative();
            if na != nb {
                return if na { -1 } else { 1 };
            }
        }
        let nw = Self::num_words(w);
        for i in (0..nw).rev() {
            let aw = a.get_word(i);
            let bw = b.get_word(i);
            if aw != bw {
                return if aw < bw { -1 } else { 1 };
            }
        }
        0
    }

    #[inline(always)]
    fn eq_val(self, o: &Self) -> bool {
        self.cmp_val(o) == 0
    }

    #[inline(always)]
    fn slice(self, hi: i64, lo: i64) -> Self {
        if hi < lo {
            return Self::zero(1, false);
        }
        let w = ((hi - lo + 1) as u32).clamp(1, 65536);
        if !self.is_wide() && w <= 64 && lo >= 0 {
            let v = if lo < 64 { self.lo >> (lo as u32) } else { 0 };
            return Self::make_inline(v, w, false);
        }
        self.slice_wide(lo, w)
    }

    #[cold]
    #[inline(never)]
    fn slice_wide(self, lo: i64, w: u32) -> Self {
        let sw = self.width();
        if w <= 64 {
            let mut acc = 0u64;
            for b in 0..w {
                let src = lo + b as i64;
                if src >= 0 && (src as u32) < sw && self.get_bit(src as u32) {
                    acc |= 1u64 << b;
                }
            }
            return Self::make_inline(acc, w, false);
        }
        let mut dst = vec![0u64; Self::num_words(w)];
        for b in 0..w {
            let src = lo + b as i64;
            if src >= 0 && (src as u32) < sw && self.get_bit(src as u32) {
                dst[(b >> 6) as usize] |= 1u64 << (b & 63);
            }
        }
        Self::from_words(dst, w, false)
    }

    #[inline]
    fn set_slice(&mut self, hi: i64, lo: i64, rhs: &Self) {
        if hi < lo {
            return;
        }
        let w = ((hi - lo + 1) as u32).clamp(1, 65536);
        if !self.is_wide() {
            let sw = self.width();
            for b in 0..w {
                let dst = lo + b as i64;
                if dst >= 0 && (dst as u32) < sw {
                    let bit = 1u64 << (dst as u32);
                    if rhs.get_bit(b) {
                        self.lo |= bit;
                    } else {
                        self.lo &= !bit;
                    }
                }
            }
            return;
        }
        self.set_slice_wide(lo, w, *rhs);
    }

    #[cold]
    #[inline(never)]
    fn set_slice_wide(&mut self, lo: i64, w: u32, rhs: Self) {
        let sw = self.width();
        let pi = self.pool_idx();
        let mut dst = WIDE_POOL.with(|pool| pool.borrow()[pi - 1].clone());
        for b in 0..w {
            let d = lo + b as i64;
            if d >= 0 && (d as u32) < sw {
                let wi = ((d as u32) >> 6) as usize;
                let bit = 1u64 << ((d as u32) & 63);
                if rhs.get_bit(b) {
                    dst[wi] |= bit;
                } else {
                    dst[wi] &= !bit;
                }
            }
        }
        *self = Self::from_words(dst, sw, self.is_signed());
    }

    fn concat(parts: &[ConstBits]) -> Self {
        let mut total = 0u32;
        for p in parts {
            total = total.saturating_add(p.width());
        }
        if total == 0 || total > 65536 {
            return Self::zero(1, false);
        }
        if total <= 64 {
            let mut acc = 0u64;
            let mut pos = 0u32;
            for p in parts.iter().rev() {
                let pw = p.width();
                acc |= (p.lo & Self::top_mask(pw)) << pos;
                pos += pw;
            }
            return Self::make_inline(acc, total, false);
        }
        let mut dst = vec![0u64; Self::num_words(total)];
        let mut pos = 0u32;
        for p in parts.iter().rev() {
            let pw = p.width();
            if !p.is_wide() {
                let pv = p.lo & Self::top_mask(pw);
                let wi = (pos >> 6) as usize;
                let sh = pos & 63;
                dst[wi] |= pv << sh;
                if sh != 0 && wi + 1 < dst.len() {
                    dst[wi + 1] |= pv >> (64 - sh);
                }
            } else {
                for b in 0..pw {
                    if p.get_bit(b) {
                        let d = pos + b;
                        dst[(d >> 6) as usize] |= 1u64 << (d & 63);
                    }
                }
            }
            pos += pw;
        }
        Self::from_words(dst, total, false)
    }

    #[inline]
    fn popcount(self) -> u32 {
        if !self.is_wide() {
            return self.lo.count_ones();
        }
        let pi = self.pool_idx();
        WIDE_POOL.with(|pool| pool.borrow()[pi - 1].iter().map(|w| w.count_ones()).sum())
    }

    #[inline]
    fn reduce_and(self) -> bool {
        self.popcount() == self.width()
    }

    #[inline]
    fn reduce_or(self) -> bool {
        !self.is_zero()
    }

    #[inline]
    fn reduce_xor(self) -> bool {
        (self.popcount() & 1) != 0
    }

    fn to_hex_string(self) -> String {
        let w = self.width();
        let nw = Self::num_words(w);
        let nibbles = (w as usize).div_ceil(4);
        let mut out = String::with_capacity(nibbles);
        const HEX: &[u8; 16] = b"0123456789abcdef";
        for n in (0..nibbles).rev() {
            let bit_lo = (n * 4) as u32;
            let wi = (bit_lo >> 6) as usize;
            let v = if wi < nw {
                ((self.get_word(wi) >> (bit_lo & 63)) & 0xF) as usize
            } else {
                0
            };
            if !out.is_empty() || v != 0 || n == 0 {
                out.push(HEX[v] as char);
            }
        }
        out
    }
}

#[derive(Clone)]
struct LocalConstArray {
    elem_width: u32,
    elem_signed: bool,
    elem_struct_ts: Option<UhdmNodeId>,
    dim0_left: i64,
    dim0_right: i64,
    dim0_lo: i64,
    dim0_hi: i64,
    dims: Vec<(i64, i64)>,
    strides: Vec<usize>,
    elems: Vec<ConstBits>,
}

impl LocalConstArray {
    fn new(elem_width: u32, elem_signed: bool, dims: Vec<(i64, i64)>) -> Self {
        let mut strides = vec![1usize; dims.len()];
        let mut total = 1usize;
        for i in (0..dims.len()).rev() {
            strides[i] = total;
            let sz = ((dims[i].0 - dims[i].1).abs() + 1).max(1) as usize;
            total = total.saturating_mul(sz).min(131072);
        }
        let (dim0_left, dim0_right, dim0_lo, dim0_hi) = if dims.len() == 1 {
            let (l, r) = dims[0];
            (l, r, l.min(r), l.max(r))
        } else {
            (0, -1, 0, -1)
        };
        Self {
            elem_width,
            elem_signed,
            elem_struct_ts: None,
            dim0_left,
            dim0_right,
            dim0_lo,
            dim0_hi,
            dims,
            strides,
            elems: vec![ConstBits::zero(elem_width, elem_signed); total],
        }
    }

    #[inline(always)]
    fn flat_index_1d(&self, idx: i64) -> Option<usize> {
        if idx < self.dim0_lo || idx > self.dim0_hi {
            return None;
        }
        let off = if self.dim0_left <= self.dim0_right {
            (idx - self.dim0_left) as usize
        } else {
            (self.dim0_left - idx) as usize
        };
        (off < self.elems.len()).then_some(off)
    }

    fn flat_index(&self, indices: &[i64]) -> Option<usize> {
        if indices.len() != self.dims.len() {
            return None;
        }
        if self.dims.len() == 1 {
            return self.flat_index_1d(indices[0]);
        }
        let mut flat = 0usize;
        for (i, &idx) in indices.iter().enumerate() {
            let (l, r) = self.dims[i];
            let lo = l.min(r);
            let hi = l.max(r);
            if idx < lo || idx > hi {
                return None;
            }
            let off = if l <= r { (idx - l) as usize } else { (l - idx) as usize };
            flat += off * self.strides[i];
        }
        (flat < self.elems.len()).then_some(flat)
    }
}

struct ConstEvalFrame {
    scalars: FxHashMap<String, ConstBits>,
    array_index: FxHashMap<String, usize>,
    arrays: Vec<LocalConstArray>,
    param_cache: FxHashMap<String, ConstBits>,
    local_params: FxHashMap<String, i64>,
    local_wide_params: FxHashMap<String, ConstBits>,
    local_string_params: FxHashMap<String, String>,
    return_name: String,
    return_val: Option<ConstBits>,
    steps: usize,
    aborted: bool,
}

impl ConstEvalFrame {
    const MAX_STEPS: usize = 500_000;

    #[inline(always)]
    fn insert_array(&mut self, name: String, arr: LocalConstArray) {
        if let Some(&idx) = self.array_index.get(&name) {
            self.arrays[idx] = arr;
        } else {
            let idx = self.arrays.len();
            self.arrays.push(arr);
            self.array_index.insert(name, idx);
        }
    }

    #[inline(always)]
    fn find_array(&self, name: &str) -> Option<usize> {
        if self.arrays.is_empty() {
            return None;
        }
        self.array_index.get(name).copied()
    }
}

#[derive(Clone)]
struct ArrayDim {
    left: i64,
    right: i64,
    low: i64,
    length: i64,
    stride: i64,
}

#[derive(Clone)]
struct ArrayDimInfo {
    dims: Vec<ArrayDim>,
    total_depth: i64,
}

#[derive(Clone, Default)]
struct ScopeContext {
    params: FxHashMap<String, i64>,
    wide_params: FxHashMap<String, ConstBits>,
    string_params: FxHashMap<String, String>,
    const_arrays: HashMap<String, LocalConstArray>,
    param_packed_dims: HashMap<String, Vec<(i64, i64)>>,
    decls: HashMap<String, UhdmNodeId>,
    typedefs: HashMap<String, UhdmNodeId>,
    var_typespecs: HashMap<String, UhdmNodeId>,
    enum_consts: FxHashMap<String, i64>,
    struct_members: HashMap<UhdmNodeId, HashMap<String, UhdmNodeId>>,
    array_dims: HashMap<String, ArrayDimInfo>,
    checkers: HashSet<String>,
    iface_arrays: HashMap<String, (String, Vec<i64>)>,
    iface_port_mp_members: HashMap<String, HashSet<String>>,
    iface_inst_params: HashMap<String, HashMap<String, (i64, Option<ConstBits>)>>,
    default_clocking_event: Option<SyntaxNode>,
    default_disable_expr: Option<SyntaxNode>,
    parent: Option<Box<ScopeContext>>,
}

impl ScopeContext {
    fn child(&self) -> Self {
        Self {
            parent: Some(Box::new(self.clone())),
            ..Self::default()
        }
    }

    fn lookup_const_array(&self, name: &str) -> Option<&LocalConstArray> {
        if let Some(a) = self.const_arrays.get(name) {
            return Some(a);
        }
        self.parent
            .as_deref()
            .and_then(|p| p.lookup_const_array(name))
    }

    fn lookup_param_packed_dims(&self, name: &str) -> Option<&[(i64, i64)]> {
        if let Some(d) = self.param_packed_dims.get(name) {
            return Some(d.as_slice());
        }
        self.parent
            .as_deref()
            .and_then(|p| p.lookup_param_packed_dims(name))
    }

    fn lookup_param(&self, name: &str) -> Option<i64> {
        if !self.params.is_empty() {
            if let Some(&v) = self.params.get(name) {
                return Some(v);
            }
        }
        if !self.enum_consts.is_empty() {
            if let Some(&v) = self.enum_consts.get(name) {
                return Some(v);
            }
        }
        self.parent.as_deref().and_then(|p| p.lookup_param(name))
    }

    fn lookup_wide_param(&self, name: &str) -> Option<ConstBits> {
        if !self.wide_params.is_empty() {
            if let Some(&v) = self.wide_params.get(name) {
                return Some(v);
            }
        }
        self.parent
            .as_deref()
            .and_then(|p| p.lookup_wide_param(name))
    }

    fn lookup_string_param(&self, name: &str) -> Option<String> {
        if let Some(v) = self.string_params.get(name) {
            return Some(v.clone());
        }
        self.parent
            .as_deref()
            .and_then(|p| p.lookup_string_param(name))
    }

    fn lookup_decl(&self, name: &str) -> Option<UhdmNodeId> {
        if let Some(&id) = self.decls.get(name) {
            return Some(id);
        }
        self.parent.as_deref().and_then(|p| p.lookup_decl(name))
    }

    fn lookup_typedef(&self, name: &str) -> Option<UhdmNodeId> {
        if let Some(&id) = self.typedefs.get(name) {
            return Some(id);
        }
        self.parent.as_deref().and_then(|p| p.lookup_typedef(name))
    }

    fn lookup_default_clocking_event(&self) -> Option<&SyntaxNode> {
        if let Some(ev) = self.default_clocking_event.as_ref() {
            return Some(ev);
        }
        self.parent
            .as_deref()
            .and_then(|p| p.lookup_default_clocking_event())
    }

    fn lookup_default_disable_expr(&self) -> Option<&SyntaxNode> {
        if let Some(de) = self.default_disable_expr.as_ref() {
            return Some(de);
        }
        self.parent
            .as_deref()
            .and_then(|p| p.lookup_default_disable_expr())
    }

    fn lookup_var_typespec(&self, name: &str) -> Option<UhdmNodeId> {
        if let Some(&id) = self.var_typespecs.get(name) {
            return Some(id);
        }
        self.parent
            .as_deref()
            .and_then(|p| p.lookup_var_typespec(name))
    }

    fn lookup_struct_member(&self, ts: UhdmNodeId, member: &str) -> Option<UhdmNodeId> {
        if let Some(m) = self.struct_members.get(&ts) {
            if let Some(&id) = m.get(member) {
                return Some(id);
            }
        }
        self.parent
            .as_deref()
            .and_then(|p| p.lookup_struct_member(ts, member))
    }

    fn lookup_array_dims(&self, name: &str) -> Option<ArrayDimInfo> {
        if let Some(a) = self.array_dims.get(name) {
            return Some(a.clone());
        }
        self.parent
            .as_deref()
            .and_then(|p| p.lookup_array_dims(name))
    }

    fn has_checker(&self, name: &str) -> bool {
        self.checkers.contains(name)
            || self
                .parent
                .as_deref()
                .is_some_and(|p| p.has_checker(name))
    }

    fn lookup_iface_array(&self, name: &str) -> Option<(String, Vec<i64>)> {
        if let Some(a) = self.iface_arrays.get(name) {
            return Some(a.clone());
        }
        self.parent
            .as_deref()
            .and_then(|p| p.lookup_iface_array(name))
    }

    fn lookup_iface_port_mp_members(&self, name: &str) -> Option<&HashSet<String>> {
        if let Some(m) = self.iface_port_mp_members.get(name) {
            return Some(m);
        }
        self.parent
            .as_deref()
            .and_then(|p| p.lookup_iface_port_mp_members(name))
    }

    fn lookup_iface_inst_params(&self, name: &str) -> Option<HashMap<String, (i64, Option<ConstBits>)>> {
        if let Some(m) = self.iface_inst_params.get(name) {
            return Some(m.clone());
        }
        self.parent
            .as_deref()
            .and_then(|p| p.lookup_iface_inst_params(name))
    }
}

#[derive(Clone)]
struct IfacePortInfo {
    iface_name: String,
    indices: Option<Vec<i64>>,
    expanded: Vec<(Option<i64>, String, UhdmNodeId)>,
}

#[derive(Clone)]
enum LogicalPort {
    Scalar(UhdmNodeId),
    Interface(String),
}

struct ElaboratorImpl<'a> {
    opts: ElaborationOptions,
    db: UhdmDatabase,
    design_id: UhdmNodeId,
    modules: BTreeMap<String, ModuleDef<'a>>,
    module_order: Vec<String>,
    packages: BTreeMap<String, ModuleDef<'a>>,
    interfaces: BTreeMap<String, ModuleDef<'a>>,
    known_non_modules: HashSet<String>,
    pkg_params: HashMap<String, FxHashMap<String, i64>>,
    pkg_wide_params: HashMap<String, FxHashMap<String, ConstBits>>,
    pkg_param_packed_dims: HashMap<String, HashMap<String, Vec<(i64, i64)>>>,
    pkg_const_arrays: HashMap<String, HashMap<String, LocalConstArray>>,
    pkg_typedefs: HashMap<String, HashMap<String, UhdmNodeId>>,
    pkg_enum_consts: HashMap<String, FxHashMap<String, i64>>,
    pkg_struct_members: HashMap<UhdmNodeId, HashMap<String, UhdmNodeId>>,
    pkg_func_decls: HashMap<String, HashMap<String, &'a FunctionDeclarationSyntax>>,
    pkg_prop_decls: HashMap<String, HashMap<String, std::rc::Rc<PropertyDeclarationSyntax>>>,
    pkg_seq_decls: HashMap<String, HashMap<String, std::rc::Rc<SequenceDeclarationSyntax>>>,
    pkg_let_decls: HashMap<String, HashMap<String, std::rc::Rc<LetDeclarationSyntax>>>,
    pkg_checkers: HashMap<String, HashSet<String>>,
    mod_func_decls: HashMap<UhdmNodeId, HashMap<String, &'a FunctionDeclarationSyntax>>,
    mod_prop_decls: HashMap<UhdmNodeId, HashMap<String, std::rc::Rc<PropertyDeclarationSyntax>>>,
    mod_seq_decls: HashMap<UhdmNodeId, HashMap<String, std::rc::Rc<SequenceDeclarationSyntax>>>,
    mod_let_decls: HashMap<UhdmNodeId, HashMap<String, std::rc::Rc<LetDeclarationSyntax>>>,
    top_let_decls: HashMap<String, std::rc::Rc<LetDeclarationSyntax>>,
    let_arg_frames: Vec<HashMap<String, SyntaxNode>>,
    let_depth: usize,
    iface_ports: HashMap<UhdmNodeId, HashMap<String, IfacePortInfo>>,
    iface_inst_params_by_hier: HashMap<String, HashMap<String, (i64, Option<ConstBits>)>>,
    logical_ports: HashMap<UhdmNodeId, Vec<LogicalPort>>,
    packed_dims_by_ts: HashMap<UhdmNodeId, Vec<(i64, i64)>>,
    port_defaults: HashMap<UhdmNodeId, (&'a SyntaxNode, &'a SourceManager)>,
    top_typedefs: HashMap<String, UhdmNodeId>,
    top_enum_consts: FxHashMap<String, i64>,
    top_params: FxHashMap<String, i64>,
    top_wide_params: FxHashMap<String, ConstBits>,
    top_string_params: FxHashMap<String, String>,
    top_struct_members: HashMap<UhdmNodeId, HashMap<String, UhdmNodeId>>,
    top_func_decls: HashMap<String, &'a FunctionDeclarationSyntax>,
    top_funcs: HashMap<String, UhdmNodeId>,
    elem_struct_ts_by_ts: HashMap<UhdmNodeId, UhdmNodeId>,
    instantiated_defs: HashSet<String>,
    bind_entries: Vec<BindEntry<'a>>,
    pending_net_inits: Vec<(UhdmNodeId, UhdmNodeId, String, SyntaxNode, Token)>,
    current_module_id: Option<UhdmNodeId>,
    module_gclk: HashMap<UhdmNodeId, UhdmNodeId>,
    gen_counter: usize,
    signed_const_ts: Option<UhdmNodeId>,
    unsigned_const_ts: Option<UhdmNodeId>,
}

impl<'a> ElaboratorImpl<'a> {
    fn new(opts: ElaborationOptions) -> Self {
        let mut db = UhdmDatabase::new();
        let design_id = db.create(UhdmObjectType::Design);
        db.add_design(design_id);
        Self {
            opts,
            db,
            design_id,
            modules: BTreeMap::new(),
            module_order: Vec::new(),
            packages: BTreeMap::new(),
            interfaces: BTreeMap::new(),
            known_non_modules: HashSet::new(),
            pkg_params: HashMap::new(),
            pkg_wide_params: HashMap::new(),
            pkg_param_packed_dims: HashMap::new(),
            pkg_const_arrays: HashMap::new(),
            pkg_typedefs: HashMap::new(),
            pkg_enum_consts: HashMap::new(),
            pkg_struct_members: HashMap::new(),
            pkg_func_decls: HashMap::new(),
            pkg_prop_decls: HashMap::new(),
            pkg_seq_decls: HashMap::new(),
            pkg_let_decls: HashMap::new(),
            pkg_checkers: HashMap::new(),
            mod_func_decls: HashMap::new(),
            mod_prop_decls: HashMap::new(),
            mod_seq_decls: HashMap::new(),
            mod_let_decls: HashMap::new(),
            top_let_decls: HashMap::new(),
            let_arg_frames: Vec::new(),
            let_depth: 0,
            iface_ports: HashMap::new(),
            iface_inst_params_by_hier: HashMap::new(),
            logical_ports: HashMap::new(),
            packed_dims_by_ts: HashMap::new(),
            port_defaults: HashMap::new(),
            top_typedefs: HashMap::new(),
            top_enum_consts: FxHashMap::default(),
            top_params: FxHashMap::default(),
            top_wide_params: FxHashMap::default(),
            top_string_params: FxHashMap::default(),
            top_struct_members: HashMap::new(),
            top_func_decls: HashMap::new(),
            top_funcs: HashMap::new(),
            elem_struct_ts_by_ts: HashMap::new(),
            instantiated_defs: HashSet::new(),
            bind_entries: Vec::new(),
            pending_net_inits: Vec::new(),
            current_module_id: None,
            module_gclk: HashMap::new(),
            gen_counter: 0,
            signed_const_ts: None,
            unsigned_const_ts: None,
        }
    }

    fn set_loc(&mut self, node_id: UhdmNodeId, syn: &SyntaxNode, sm: &SourceManager) {
        if let Some(first) = syn.first_token() {
            let loc = first.location();
            if loc.buffer().valid() {
                let n = self.db.node_mut(node_id);
                n.file = sm.get_file_name(loc).to_string();
                n.line_no = sm.get_line_number(loc) as u32;
                n.column_no = sm.get_column_number(loc) as u16;
            }
        }
        if let Some(last) = syn.last_token() {
            let loc = last.location();
            if loc.buffer().valid() {
                let n = self.db.node_mut(node_id);
                n.end_line_no = sm.get_line_number(loc) as u32;
                n.end_column_no = (sm.get_column_number(loc) + last.raw_text().len()) as u16;
            }
        }
    }

    fn set_loc_token(&mut self, node_id: UhdmNodeId, tok: &Token, sm: &SourceManager) {
        let loc = tok.location();
        if !loc.buffer().valid() {
            return;
        }
        let n = self.db.node_mut(node_id);
        n.file = sm.get_file_name(loc).to_string();
        n.line_no = sm.get_line_number(loc) as u32;
        n.column_no = sm.get_column_number(loc) as u16;
        n.end_line_no = n.line_no;
        n.end_column_no = (n.column_no as usize + tok.raw_text().len()) as u16;
    }

    #[inline]
    fn eval_clog2(v: i64) -> i64 {
        if v <= 1 {
            return 0;
        }
        (64 - ((v - 1) as u64).leading_zeros()) as i64
    }

    #[inline]
    fn safe_sdiv(a: i64, b: i64) -> Option<i64> {
        if b == 0 {
            return None;
        }
        if a == i64::MIN && b == -1 {
            return Some(i64::MIN);
        }
        Some(a / b)
    }

    #[inline]
    fn safe_smod(a: i64, b: i64) -> Option<i64> {
        if b == 0 {
            return None;
        }
        if a == i64::MIN && b == -1 {
            return Some(0);
        }
        Some(a % b)
    }

    fn eval_power(base: i64, exp: i64) -> Option<i64> {
        if exp == 0 {
            return Some(1);
        }
        if exp < 0 {
            return Some(match base {
                1 => 1,
                -1 => if exp % 2 == 0 { 1 } else { -1 },
                _ => 0,
            });
        }
        if exp > 63 && !matches!(base, 0 | 1 | -1) {
            return None;
        }
        let mut result = 1u64;
        let mut b = base as u64;
        let mut e = exp as u64;
        while e > 0 {
            if (e & 1) != 0 {
                result = result.wrapping_mul(b);
            }
            e >>= 1;
            if e > 0 {
                b = b.wrapping_mul(b);
            }
        }
        Some(result as i64)
    }

    fn attach_attributes(
        &mut self,
        node_id: UhdmNodeId,
        attrs: &SyntaxList<AttributeInstanceSyntax>,
        scope: &ScopeContext,
        sm: &SourceManager,
    ) -> (bool, bool) {
        let mut saw_full = false;
        let mut saw_parallel = false;
        for inst in attrs.iter() {
            for spec in inst.specs.nodes() {
                let aname = spec.name.value_text().to_string();
                if aname.is_empty() {
                    continue;
                }
                if aname == "full_case" {
                    saw_full = true;
                }
                if aname == "parallel_case" {
                    saw_parallel = true;
                }
                let attr = self.db.create(UhdmObjectType::Attribute);
                self.db.node_mut(attr).parent = Some(node_id);
                self.set_loc_token(attr, &spec.name, sm);
                self.db.node_mut(attr).set_string("VpiName", &aname);
                if let Some(val_clause) = &spec.value {
                    let vstr = if let Some(cv) = self.eval_const(&val_clause.expr, scope) {
                        format!("INT:{cv}")
                    } else {
                        val_clause.expr.to_source_string().trim().to_string()
                    };
                    self.db.node_mut(attr).set_string("VpiValue", vstr);
                }
                self.db.node_mut(node_id).add_list_ref("Attributes", attr);
            }
        }
        (saw_full, saw_parallel)
    }

    fn unwrap_prop_expr(n: &SyntaxNode) -> Option<&SyntaxNode> {
        match n {
            SyntaxNode::SimplePropertyExpr(sp) => match sp.expr.as_ref() {
                SyntaxNode::SimpleSequenceExpr(ss) => Some(ss.expr.as_ref()),
                other => Some(other),
            },
            SyntaxNode::SimpleSequenceExpr(ss) => Some(ss.expr.as_ref()),
            other => Some(other),
        }
    }

    fn parse_int_text(raw: &str) -> Option<i64> {
        let clean: String = raw.chars().filter(|&c| c != '_').collect();
        clean.parse::<i64>().ok()
    }

    fn eval_const_string(&mut self, expr: &SyntaxNode, scope: &ScopeContext) -> Option<String> {
        self.eval_const_string_with_frame(expr, scope, None)
    }

    fn eval_const_string_with_frame(
        &mut self,
        expr: &SyntaxNode,
        scope: &ScopeContext,
        frame: Option<&ConstEvalFrame>,
    ) -> Option<String> {
        match expr {
            SyntaxNode::ParenthesizedExpression(pe) => {
                self.eval_const_string_with_frame(&pe.expression, scope, frame)
            }
            SyntaxNode::LiteralExpression(lit) if lit.kind == SyntaxKind::StringLiteralExpression => {
                let raw = lit.literal.raw_text();
                if raw.len() >= 2 && raw.starts_with('"') && raw.ends_with('"') {
                    Some(raw[1..raw.len() - 1].to_string())
                } else {
                    Some(lit.literal.value_text().to_string())
                }
            }
            SyntaxNode::IdentifierName(id) => {
                let nm = id.identifier.value_text();
                if let Some(fr) = frame {
                    if !fr.local_string_params.is_empty() {
                        if let Some(v) = fr.local_string_params.get(nm) {
                            return Some(v.clone());
                        }
                    }
                }
                scope.lookup_string_param(nm)
            }
            SyntaxNode::ConditionalExpression(ce) => {
                let first_cond = ce.predicate.conditions.nodes().next()?;
                let cv = self.eval_const(&first_cond.expr, scope)?;
                if cv != 0 {
                    self.eval_const_string_with_frame(&ce.left, scope, frame)
                } else {
                    self.eval_const_string_with_frame(&ce.right, scope, frame)
                }
            }
            _ => None,
        }
    }

    fn parse_vector_literal_bits(vec: &IntegerVectorExpressionSyntax) -> Option<ConstBits> {
        let base_txt = vec.base.raw_text().to_ascii_lowercase();
        let val_txt: String = vec
            .value
            .raw_text()
            .chars()
            .filter(|&c| c != '_')
            .collect();
        if val_txt.is_empty()
            || val_txt.contains('x')
            || val_txt.contains('X')
            || val_txt.contains('z')
            || val_txt.contains('Z')
            || val_txt.contains('?')
        {
            return None;
        }
        let is_signed = base_txt.contains('s');
        let radix: u32 = if base_txt.contains('h') {
            16
        } else if base_txt.contains('b') {
            2
        } else if base_txt.contains('o') {
            8
        } else {
            10
        };
        let explicit_w: Option<u32> = if vec.size.kind != TokenKind::Unknown {
            Self::parse_int_text(vec.size.raw_text()).and_then(|v| (v > 0).then_some(v as u32))
        } else {
            None
        };
        let width: u32 = explicit_w
            .unwrap_or_else(|| {
                let bits = match radix {
                    2 => val_txt.len() as u32,
                    8 => (val_txt.len() as u32) * 3,
                    16 => (val_txt.len() as u32) * 4,
                    _ => 32,
                };
                bits.max(32)
            })
            .clamp(1, 65536);

        let mut acc = ConstBits::zero(width, is_signed);
        let radix_bits = ConstBits::from_u64(radix as u64, width, false);
        for ch in val_txt.chars() {
            let d = ch.to_digit(radix)?;
            if radix == 2 {
                acc = acc.shl(1);
                if d != 0 {
                    acc.set_bit(0, true);
                }
            } else if radix == 8 {
                acc = acc.shl(3);
                acc.or_low_bits(d as u64);
            } else if radix == 16 {
                acc = acc.shl(4);
                acc.or_low_bits(d as u64);
            } else {
                acc = acc.mul(&radix_bits);
                let db = ConstBits::from_u64(d as u64, width, false);
                acc = acc.add(&db);
            }
        }
        acc.set_signed(is_signed);
        acc.mask_top();
        Some(acc)
    }

    fn parse_vector_literal(vec: &IntegerVectorExpressionSyntax) -> Option<i64> {
        Self::parse_vector_literal_bits(vec).map(|b| b.to_i64())
    }

    fn eval_const(&mut self, expr: &SyntaxNode, scope: &ScopeContext) -> Option<i64> {
        match expr {
            SyntaxNode::ParenthesizedExpression(pe) => self.eval_const(&pe.expression, scope),
            SyntaxNode::LiteralExpression(lit) => match lit.kind {
                SyntaxKind::IntegerLiteralExpression => {
                    if let Some(u) = lit.literal.int_value().and_then(|iv| iv.as_u64()) {
                        return Some(u as i64);
                    }
                    Self::parse_int_text(lit.literal.raw_text())
                }
                SyntaxKind::UnbasedUnsizedLiteralExpression => match lit.literal.raw_text() {
                    "'0" => Some(0),
                    "'1" => Some(1),
                    _ => None,
                },
                _ => None,
            },
            SyntaxNode::IntegerVectorExpression(vec) => Self::parse_vector_literal(vec),
            SyntaxNode::IdentifierName(id) => {
                let nm = id.identifier.value_text();
                if let Some((subst, tail)) = self.lookup_let_arg_pop(nm) {
                    self.let_depth += 1;
                    let out = self.eval_const(&subst, scope);
                    self.let_depth -= 1;
                    self.restore_let_arg_frames(tail);
                    return out;
                }
                if let Some(did) = scope.lookup_decl(nm) {
                    if self.db.node(did).object_type() != UhdmObjectType::Parameter {
                        return None;
                    }
                }
                scope.lookup_param(nm)
            }
            SyntaxNode::ElementSelectExpression(_)
            | SyntaxNode::IdentifierSelectName(_)
            | SyntaxNode::MemberAccessExpression(_) => {
                self.eval_const_bits(expr, scope, None, 0).map(|b| b.to_i64())
            }
            SyntaxNode::ScopedName(sn) => {
                if let (SyntaxNode::IdentifierName(_), SyntaxNode::IdentifierSelectName(_)) =
                    (sn.left.as_ref(), sn.right.as_ref())
                {
                    return self.eval_const_bits(expr, scope, None, 0).map(|b| b.to_i64());
                }
                if let (SyntaxNode::IdentifierName(pkg), SyntaxNode::IdentifierName(sym)) =
                    (sn.left.as_ref(), sn.right.as_ref())
                {
                    let pn = pkg.identifier.value_text();
                    let sname = sym.identifier.value_text();
                    if let Some(pm) = self.pkg_params.get(pn) {
                        if let Some(&pv) = pm.get(sname) {
                            return Some(pv);
                        }
                    }
                    if self.packages.contains_key(pn) {
                        let mut tmp = ScopeContext::default();
                        self.import_package_into(pn, "*", &mut tmp);
                        return tmp.lookup_param(sname);
                    }
                }
                None
            }
            SyntaxNode::PrefixUnaryExpression(un) => {
                let uv = self.eval_const(&un.operand, scope)?;
                match un.kind {
                    SyntaxKind::UnaryPlusExpression => Some(uv),
                    SyntaxKind::UnaryMinusExpression => Some(uv.wrapping_neg()),
                    SyntaxKind::UnaryLogicalNotExpression => Some(if uv == 0 { 1 } else { 0 }),
                    SyntaxKind::UnaryBitwiseNotExpression => Some(!uv),
                    _ => None,
                }
            }
            SyntaxNode::BinaryExpression(b) => {
                if matches!(
                    b.kind,
                    SyntaxKind::EqualityExpression
                        | SyntaxKind::CaseEqualityExpression
                        | SyntaxKind::InequalityExpression
                        | SyntaxKind::CaseInequalityExpression
                ) {
                    if let (Some(ls), Some(rs)) = (
                        self.eval_const_string(&b.left, scope),
                        self.eval_const_string(&b.right, scope),
                    ) {
                        let eq = ls == rs;
                        return Some(match b.kind {
                            SyntaxKind::EqualityExpression | SyntaxKind::CaseEqualityExpression => {
                                i64::from(eq)
                            }
                            _ => i64::from(!eq),
                        });
                    }
                }
                let lv = self.eval_const(&b.left, scope)?;
                if b.kind == SyntaxKind::LogicalAndExpression && lv == 0 {
                    return Some(0);
                }
                if b.kind == SyntaxKind::LogicalOrExpression && lv != 0 {
                    return Some(1);
                }
                let rv = self.eval_const(&b.right, scope)?;
                match b.kind {
                    SyntaxKind::AddExpression => Some(lv.wrapping_add(rv)),
                    SyntaxKind::SubtractExpression => Some(lv.wrapping_sub(rv)),
                    SyntaxKind::MultiplyExpression => Some(lv.wrapping_mul(rv)),
                    SyntaxKind::DivideExpression => Self::safe_sdiv(lv, rv),
                    SyntaxKind::ModExpression => Self::safe_smod(lv, rv),
                    SyntaxKind::PowerExpression => Self::eval_power(lv, rv),
                    SyntaxKind::BinaryAndExpression => Some(lv & rv),
                    SyntaxKind::BinaryOrExpression => Some(lv | rv),
                    SyntaxKind::BinaryXorExpression => Some(lv ^ rv),
                    SyntaxKind::BinaryXnorExpression => Some(!(lv ^ rv)),
                    SyntaxKind::LogicalShiftLeftExpression | SyntaxKind::ArithmeticShiftLeftExpression => {
                        Some(lv.wrapping_shl((rv & 63) as u32))
                    }
                    SyntaxKind::LogicalShiftRightExpression => {
                        Some(((lv as u64) >> ((rv & 63) as u32)) as i64)
                    }
                    SyntaxKind::ArithmeticShiftRightExpression => {
                        Some(lv.wrapping_shr((rv & 63) as u32))
                    }
                    SyntaxKind::EqualityExpression | SyntaxKind::CaseEqualityExpression => {
                        Some(if lv == rv { 1 } else { 0 })
                    }
                    SyntaxKind::InequalityExpression | SyntaxKind::CaseInequalityExpression => {
                        Some(if lv != rv { 1 } else { 0 })
                    }
                    SyntaxKind::LessThanExpression => Some(if lv < rv { 1 } else { 0 }),
                    SyntaxKind::LessThanEqualExpression => Some(if lv <= rv { 1 } else { 0 }),
                    SyntaxKind::GreaterThanExpression => Some(if lv > rv { 1 } else { 0 }),
                    SyntaxKind::GreaterThanEqualExpression => Some(if lv >= rv { 1 } else { 0 }),
                    SyntaxKind::LogicalAndExpression => Some(if lv != 0 && rv != 0 { 1 } else { 0 }),
                    SyntaxKind::LogicalOrExpression => Some(if lv != 0 || rv != 0 { 1 } else { 0 }),
                    SyntaxKind::LogicalImplicationExpression => {
                        Some(if lv == 0 || rv != 0 { 1 } else { 0 })
                    }
                    SyntaxKind::LogicalEquivalenceExpression => {
                        Some(if (lv != 0) == (rv != 0) { 1 } else { 0 })
                    }
                    _ => None,
                }
            }
            SyntaxNode::ConditionalExpression(ce) => {
                let first_cond = ce.predicate.conditions.nodes().next()?;
                let cv = self.eval_const(&first_cond.expr, scope)?;
                if cv != 0 {
                    self.eval_const(&ce.left, scope)
                } else {
                    self.eval_const(&ce.right, scope)
                }
            }
            SyntaxNode::InvocationExpression(inv) => {
                let callee = match inv.left.as_ref() {
                    SyntaxNode::SystemName(sn) => sn.system_identifier.value_text(),
                    SyntaxNode::IdentifierName(id) => id.identifier.value_text(),
                    _ => "",
                };
                if let SyntaxNode::ScopedName(sc) = inv.left.as_ref() {
                    if let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierName(f)) =
                        (sc.left.as_ref(), sc.right.as_ref())
                    {
                        let pn = p.identifier.value_text();
                        let fn_name = f.identifier.value_text();
                        if !self.pkg_params.contains_key(pn) && self.packages.contains_key(pn) {
                            let mut tmp = ScopeContext::default();
                            self.import_package_into(pn, "*", &mut tmp);
                        }
                        if let Some(fd) = self
                            .pkg_func_decls
                            .get(pn)
                            .and_then(|m| m.get(fn_name))
                            .copied()
                        {
                            let mut args = Vec::new();
                            if let Some(a_list) = &inv.arguments {
                                for a in a_list.parameters.nodes() {
                                    if let SyntaxNode::OrderedArgument(oa) = a {
                                        let inner = Self::unwrap_prop_expr(&oa.expr)?;
                                        args.push(self.eval_const(inner, scope)?);
                                    }
                                }
                            }
                            let mut pscope = ScopeContext::default();
                            self.import_package_into(pn, "*", &mut pscope);
                            return self.eval_const_func(fd, &args, &pscope, 0);
                        }
                    }
                }
                let inner0 = inv
                    .arguments
                    .as_ref()
                    .and_then(|a| a.parameters.nodes().next())
                    .and_then(|a| match a {
                        SyntaxNode::OrderedArgument(oa) => Self::unwrap_prop_expr(&oa.expr),
                        _ => None,
                    });
                if callee == "$clog2" {
                    if let Some(inner) = inner0 {
                        if let Some(v) = self.eval_const(inner, scope) {
                            return Some(Self::eval_clog2(v));
                        }
                    }
                } else if callee == "$bits" {
                    if let Some(inner) = inner0 {
                        return self.eval_bits_of_expr(inner, scope);
                    }
                } else if matches!(
                    callee,
                    "$left" | "$right" | "$high" | "$low" | "$size" | "$increment"
                ) {
                    if let Some(SyntaxNode::IdentifierName(id)) = inner0 {
                        let nm = id.identifier.value_text();
                        let bounds: Option<(i64, i64)> = if let Some(ad) = scope.lookup_array_dims(nm)
                        {
                            ad.dims.first().map(|d| (d.left, d.right))
                        } else if let Some(ts) = scope
                            .lookup_var_typespec(nm)
                            .or_else(|| scope.lookup_typedef(nm))
                        {
                            Some(self.typespec_bounds(ts))
                        } else {
                            None
                        };
                        if let Some((l, r)) = bounds {
                            return Some(match callee {
                                "$left" => l,
                                "$right" => r,
                                "$high" => l.max(r),
                                "$low" => l.min(r),
                                "$size" => (l - r).abs() + 1,
                                "$increment" => if l >= r { 1 } else { -1 },
                                _ => 0,
                            });
                        }
                    }
                } else if matches!(callee, "$signed" | "$unsigned") {
                    if let Some(inner) = inner0 {
                        return self.eval_const(inner, scope);
                    }
                } else if callee == "$countones" {
                    if let Some(v) = inner0.and_then(|e| self.eval_const(e, scope)) {
                        return Some((v as u64).count_ones() as i64);
                    }
                } else if callee == "$onehot" {
                    if let Some(v) = inner0.and_then(|e| self.eval_const(e, scope)) {
                        return Some(if (v as u64).count_ones() == 1 { 1 } else { 0 });
                    }
                } else if callee == "$onehot0" {
                    if let Some(v) = inner0.and_then(|e| self.eval_const(e, scope)) {
                        return Some(if (v as u64).count_ones() <= 1 { 1 } else { 0 });
                    }
                } else if !callee.is_empty() && !callee.starts_with('$') {
                    let fd = self
                        .current_module_id
                        .and_then(|mid| self.mod_func_decls.get(&mid))
                        .and_then(|m| m.get(callee))
                        .copied()
                        .or_else(|| self.top_func_decls.get(callee).copied());
                    if let Some(fd) = fd {
                        let mut args = Vec::new();
                        if let Some(a_list) = &inv.arguments {
                            for a in a_list.parameters.nodes() {
                                if let SyntaxNode::OrderedArgument(oa) = a {
                                    let inner = Self::unwrap_prop_expr(&oa.expr)?;
                                    args.push(self.eval_const(inner, scope)?);
                                }
                            }
                        }
                        return self.eval_const_func(fd, &args, scope, 0);
                    }
                }
                if matches!(
                    callee,
                    "$high" | "$low" | "$left" | "$right" | "$size" | "$dimensions" | "$unpacked_dimensions"
                ) {
                    if let Some(args) = &inv.arguments {
                        let mut it = args.parameters.nodes();
                        if let Some(SyntaxNode::OrderedArgument(oa)) = it.next() {
                            if let Some(SyntaxNode::IdentifierName(id)) = Self::unwrap_prop_expr(&oa.expr) {
                                let nm = id.identifier.value_text();
                                let dim_idx = it
                                    .next()
                                    .and_then(|a| match a {
                                        SyntaxNode::OrderedArgument(oa2) => {
                                            Self::unwrap_prop_expr(&oa2.expr)
                                                .and_then(|e| self.eval_const(e, scope))
                                        }
                                        _ => None,
                                    })
                                    .unwrap_or(1)
                                    .max(1) as usize;
                                if let Some(adi) = scope.lookup_array_dims(nm) {
                                    if callee == "$unpacked_dimensions" {
                                        return Some(adi.dims.len() as i64);
                                    }
                                    if callee == "$dimensions" {
                                        let has_packed = scope
                                            .lookup_var_typespec(nm)
                                            .map(|ts| self.typespec_width(ts) > 1)
                                            .unwrap_or(false);
                                        return Some(adi.dims.len() as i64 + if has_packed { 1 } else { 0 });
                                    }
                                    if dim_idx >= 1 && dim_idx <= adi.dims.len() {
                                        let d = &adi.dims[dim_idx - 1];
                                        return Some(match callee {
                                            "$left" => d.left,
                                            "$right" => d.right,
                                            "$high" => d.left.max(d.right),
                                            "$low" => d.low,
                                            "$size" => d.length,
                                            _ => unreachable!(),
                                        });
                                    }
                                }
                                if let Some(ts) = scope
                                    .lookup_typedef(nm)
                                    .or_else(|| scope.lookup_var_typespec(nm))
                                {
                                    let w = self.typespec_width(ts);
                                    return Some(match callee {
                                        "$left" | "$high" => (w - 1).max(0),
                                        "$right" | "$low" => 0,
                                        "$size" => w,
                                        "$unpacked_dimensions" => 0,
                                        "$dimensions" => if w > 1 { 1 } else { 0 },
                                        _ => unreachable!(),
                                    });
                                }
                            }
                        }
                    }
                }
                None
            }
            SyntaxNode::CastExpression(ce) => self.eval_const(&ce.right.expression, scope),
            SyntaxNode::SignedCastExpression(sce) => self.eval_const(&sce.inner.expression, scope),
            _ => None,
        }
    }

    fn typespec_bounds(&self, ts_id: UhdmNodeId) -> (i64, i64) {
        let ts = self.db.node(ts_id);
        let ranges = ts.get_list_field("Ranges");
        if let Some(&r0) = ranges.first() {
            let r = self.db.node(r0);
            let l = r
                .get_ref_field("Left_expr")
                .and_then(|c| self.const_int_value(c))
                .unwrap_or(0);
            let ri = r
                .get_ref_field("Right_expr")
                .and_then(|c| self.const_int_value(c))
                .unwrap_or(0);
            return (l, ri);
        }
        (self.typespec_width(ts_id) - 1, 0)
    }

    fn is_data_type_node(node: &SyntaxNode) -> bool {
        matches!(
            node,
            SyntaxNode::IntegerType(_)
                | SyntaxNode::ImplicitType(_)
                | SyntaxNode::NamedType(_)
                | SyntaxNode::StructUnionType(_)
                | SyntaxNode::EnumType(_)
                | SyntaxNode::KeywordType(_)
        )
    }

    fn eval_bits_of_expr(&mut self, expr: &SyntaxNode, scope: &ScopeContext) -> Option<i64> {
        match expr {
            SyntaxNode::IdentifierName(id) => {
                let nm = id.identifier.value_text();
                if let Some(carr) = scope.lookup_const_array(nm) {
                    return Some((carr.elem_width as i64) * (carr.elems.len() as i64));
                }
                if let Some(ad) = scope.lookup_array_dims(nm) {
                    let elem_w = scope
                        .lookup_var_typespec(nm)
                        .map(|ts| {
                            let n = self.db.node(ts);
                            if n.object_type() == UhdmObjectType::ArrayTypespec {
                                n.get_ref_field("Elem_typespec")
                                    .map(|e| self.typespec_width(e))
                                    .unwrap_or(1)
                            } else {
                                self.typespec_width(ts)
                            }
                        })
                        .unwrap_or(1);
                    return Some(elem_w * ad.total_depth);
                }
                if let Some(ts) = scope
                    .lookup_typedef(nm)
                    .or_else(|| scope.lookup_var_typespec(nm))
                {
                    return Some(self.typespec_width(ts));
                }
                if let Some(wb) = scope.lookup_wide_param(nm) {
                    return Some(wb.width() as i64);
                }
                if scope.lookup_param(nm).is_some() {
                    return Some(32);
                }
                None
            }
            SyntaxNode::ScopedName(sn) => {
                if let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierName(s)) =
                    (sn.left.as_ref(), sn.right.as_ref())
                {
                    let pn = p.identifier.value_text();
                    let sym = s.identifier.value_text();
                    if !self.pkg_typedefs.contains_key(pn) && self.packages.contains_key(pn) {
                        let mut tmp = ScopeContext::default();
                        self.import_package_into(pn, "*", &mut tmp);
                    }
                    if let Some(&ts) = self.pkg_typedefs.get(pn).and_then(|m| m.get(sym)) {
                        return Some(self.typespec_width(ts));
                    }
                    if let Some(ca) = self.pkg_const_arrays.get(pn).and_then(|m| m.get(sym)) {
                        return Some((ca.elem_width as i64) * (ca.elems.len() as i64));
                    }
                    if let Some(wb) = self.pkg_wide_params.get(pn).and_then(|m| m.get(sym)) {
                        return Some(wb.width() as i64);
                    }
                    if self.pkg_params.get(pn).and_then(|m| m.get(sym)).is_some() {
                        return Some(32);
                    }
                }
                self.eval_const_bits(expr, scope, None, 0)
                    .map(|b| b.width() as i64)
            }
            dt if Self::is_data_type_node(dt) => {
                let mut tmp = scope.clone();
                let dummy_sm = SourceManager::new();
                let ts = self.lower_typespec(Some(dt), &mut tmp, None, &dummy_sm, "");
                Some(self.typespec_width(ts))
            }
            SyntaxNode::ParenthesizedExpression(pe) => self.eval_bits_of_expr(&pe.expression, scope),
            SyntaxNode::CastExpression(ce) => {
                if let Some(w) = self.eval_const(&ce.left, scope) {
                    if w > 0 {
                        return Some(w);
                    }
                }
                self.eval_bits_of_expr(&ce.left, scope)
            }
            SyntaxNode::MemberAccessExpression(ma) => {
                let mut parts = Vec::new();
                if self.collect_dotted_parts_eval(expr, scope, &mut parts) && parts.len() >= 2 {
                    let dotted = parts.join(".");
                    if let Some(ts) = scope.lookup_var_typespec(&dotted) {
                        return Some(self.typespec_width(ts));
                    }
                    if let Some(wb) = scope.lookup_wide_param(&dotted) {
                        return Some(wb.width() as i64);
                    }
                }
                if let Some(ts_id) = self.resolve_expr_struct_typespec(&ma.left, scope) {
                    if let Some((hi, lo, _)) =
                        self.find_struct_member_range(ts_id, ma.name.value_text())
                    {
                        return Some((hi - lo + 1).max(1) as i64);
                    }
                }
                None
            }
            _ => self
                .eval_const_bits(expr, scope, None, 0)
                .map(|b| b.width() as i64),
        }
    }

    fn name_text(node: &SyntaxNode) -> String {
        match node {
            SyntaxNode::IdentifierName(id) => id.identifier.value_text().to_string(),
            SyntaxNode::ScopedName(sn) => {
                format!("{}{}", Self::name_text(&sn.left), sn.separator.raw_text)
                    + &Self::name_text(&sn.right)
            }
            _ => node.to_source_string().trim().to_string(),
        }
    }

    fn resolve_type_width_const(&mut self, dt: &SyntaxNode, scope: &ScopeContext) -> (u32, bool) {
        match dt {
            SyntaxNode::IntegerType(it) => {
                let mut sg = it.signing.kind == TokenKind::SignedKeyword;
                match it.kind {
                    SyntaxKind::LogicType | SyntaxKind::RegType | SyntaxKind::BitType => {
                        let mut total = 1i64;
                        for d in it.dimensions.iter() {
                            let (l, r) = self.eval_dim_range(d, scope);
                            total = total.saturating_mul((l - r).abs() + 1);
                        }
                        (total.clamp(1, 65536) as u32, sg)
                    }
                    SyntaxKind::ByteType => {
                        if it.signing.kind != TokenKind::UnsignedKeyword {
                            sg = true;
                        }
                        (8, sg)
                    }
                    SyntaxKind::ShortIntType => {
                        if it.signing.kind != TokenKind::UnsignedKeyword {
                            sg = true;
                        }
                        (16, sg)
                    }
                    SyntaxKind::LongIntType => {
                        if it.signing.kind != TokenKind::UnsignedKeyword {
                            sg = true;
                        }
                        (64, sg)
                    }
                    SyntaxKind::TimeType => (64, sg),
                    _ => {
                        if it.signing.kind != TokenKind::UnsignedKeyword {
                            sg = true;
                        }
                        (32, sg)
                    }
                }
            }
            SyntaxNode::ImplicitType(imp) => {
                let sg = imp.signing.kind == TokenKind::SignedKeyword;
                let mut total = 1i64;
                for d in imp.dimensions.iter() {
                    let (l, r) = self.eval_dim_range(d, scope);
                    total = total.saturating_mul((l - r).abs() + 1);
                }
                (total.clamp(1, 65536) as u32, sg)
            }
            SyntaxNode::NamedType(nt) => {
                let nm = Self::name_text(&nt.name);
                if let Some(ts) = scope.lookup_typedef(&nm) {
                    let w = self.typespec_width(ts).clamp(1, 65536) as u32;
                    let sg = self.db.node(ts).get_bool_field("VpiSigned");
                    return (w, sg);
                }
                if let SyntaxNode::ScopedName(sn) = nt.name.as_ref() {
                    if let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierName(s)) =
                        (sn.left.as_ref(), sn.right.as_ref())
                    {
                        let pn = p.identifier.value_text();
                        let snm = s.identifier.value_text();
                        if !self.pkg_typedefs.contains_key(pn) && self.packages.contains_key(pn) {
                            let mut tmp = ScopeContext::default();
                            self.import_package_into(pn, "*", &mut tmp);
                        }
                        if let Some(&ts) = self.pkg_typedefs.get(pn).and_then(|m| m.get(snm)) {
                            let w = self.typespec_width(ts).clamp(1, 65536) as u32;
                            let sg = self.db.node(ts).get_bool_field("VpiSigned");
                            return (w, sg);
                        }
                    }
                }
                (32, false)
            }
            _ => (32, false),
        }
    }

    fn eval_const_bits(
        &mut self,
        expr: &SyntaxNode,
        scope: &ScopeContext,
        mut frame: Option<&mut ConstEvalFrame>,
        depth: usize,
    ) -> Option<ConstBits> {
        if let Some(fr) = frame.as_deref() {
            if fr.aborted {
                return None;
            }
        }
        match expr {
            SyntaxNode::ParenthesizedExpression(pe) => {
                self.eval_const_bits(&pe.expression, scope, frame, depth)
            }
            SyntaxNode::LiteralExpression(lit) => match lit.kind {
                SyntaxKind::IntegerLiteralExpression => {
                    let raw = lit.literal.raw_text();
                    let bytes = raw.as_bytes();
                    if bytes.len() == 1 {
                        let d = bytes[0].wrapping_sub(b'0');
                        if d <= 9 {
                            return Some(ConstBits::from_i64(d as i64, 32, true));
                        }
                    }
                    let v = if let Some(u) = lit.literal.int_value().and_then(|iv| iv.as_u64()) {
                        u as i64
                    } else {
                        Self::parse_int_text(raw)?
                    };
                    Some(ConstBits::from_i64(v, 32, true))
                }
                SyntaxKind::UnbasedUnsizedLiteralExpression => match lit.literal.raw_text() {
                    "'0" => Some(ConstBits::from_u64(0, 1, false)),
                    "'1" => Some(ConstBits::from_u64(1, 1, false)),
                    _ => None,
                },
                SyntaxKind::StringLiteralExpression => {
                    let bytes = lit.literal.value_text().as_bytes();
                    let width = (bytes.len() * 8).max(1) as u32;
                    let mut acc = ConstBits::zero(width, false);
                    for &b in bytes {
                        acc = acc.shl(8);
                        acc.or_low_bits(b as u64);
                    }
                    Some(acc)
                }
                _ => None,
            },
            SyntaxNode::IntegerVectorExpression(vec) => Self::parse_vector_literal_bits(vec),
            SyntaxNode::IdentifierName(id) => {
                let nm = id.identifier.value_text();
                if let Some((subst, tail)) = self.lookup_let_arg_pop(nm) {
                    self.let_depth += 1;
                    let out = self.eval_const_bits(&subst, scope, frame, depth);
                    self.let_depth -= 1;
                    self.restore_let_arg_frames(tail);
                    return out;
                }
                if let Some(fr) = frame.as_deref_mut() {
                    if let Some(&v) = fr.scalars.get(nm) {
                        return Some(v);
                    }
                    if let Some(&v) = fr.param_cache.get(nm) {
                        return Some(v);
                    }
                    if !fr.local_wide_params.is_empty() {
                        if let Some(&v) = fr.local_wide_params.get(nm) {
                            return Some(v);
                        }
                    }
                    if !fr.local_params.is_empty() {
                        if let Some(&pv) = fr.local_params.get(nm) {
                            return Some(ConstBits::from_i64(pv, 32, true));
                        }
                    }
                    if let Some(wb) = scope.lookup_wide_param(nm) {
                        fr.param_cache.insert(nm.to_string(), wb);
                        return Some(wb);
                    }
                    if let Some(pv) = scope.lookup_param(nm) {
                        let cb = ConstBits::from_i64(pv, 32, true);
                        fr.param_cache.insert(nm.to_string(), cb);
                        return Some(cb);
                    }
                    return None;
                }
                if let Some(did) = scope.lookup_decl(nm) {
                    if self.db.node(did).object_type() != UhdmObjectType::Parameter {
                        return None;
                    }
                }
                if let Some(wb) = scope.lookup_wide_param(nm) {
                    return Some(wb);
                }
                if let Some(sv) = scope.lookup_string_param(nm) {
                    let bytes = sv.as_bytes();
                    let width = (bytes.len() * 8).max(1) as u32;
                    let mut acc = ConstBits::zero(width, false);
                    for &b in bytes {
                        acc = acc.shl(8);
                        acc.or_low_bits(b as u64);
                    }
                    return Some(acc);
                }
                if let Some(pv) = scope.lookup_param(nm) {
                    return Some(ConstBits::from_i64(pv, 32, true));
                }
                None
            }
            SyntaxNode::MemberAccessExpression(ma) => {
                let mut parts = Vec::new();
                if self.collect_dotted_parts_eval(expr, scope, &mut parts) && parts.len() >= 2 {
                    let dotted = parts.join(".");
                    if let Some(wb) = scope.lookup_wide_param(&dotted) {
                        return Some(wb);
                    }
                }
                let base_bits =
                    self.eval_const_bits(&ma.left, scope, frame.as_deref_mut(), depth)?;
                let ts_id = self.resolve_expr_struct_typespec(&ma.left, scope)?;
                let (hi, lo, mts) =
                    self.find_struct_member_range(ts_id, ma.name.value_text())?;
                let mw = hi.checked_sub(lo)? + 1;
                let msg = mts
                    .map(|t| self.db.node(t).get_bool_field("VpiSigned"))
                    .unwrap_or(false);
                let mut mb = ConstBits::zero(mw, msg);
                for b in 0..mw {
                    if base_bits.get_bit(lo + b) {
                        mb.set_bit(b, true);
                    }
                }
                Some(mb)
            }
            SyntaxNode::ScopedName(sn) => {
                if let (SyntaxNode::IdentifierName(pkg), SyntaxNode::IdentifierSelectName(isn)) =
                    (sn.left.as_ref(), sn.right.as_ref())
                {
                    let pn = pkg.identifier.value_text();
                    let sname = isn.identifier.value_text();
                    if !self.pkg_params.contains_key(pn) && self.packages.contains_key(pn) {
                        let mut tmp = ScopeContext::default();
                        self.import_package_into(pn, "*", &mut tmp);
                    }
                    let mut tmp = scope.child();
                    if let Some(wb) = self.pkg_wide_params.get(pn).and_then(|m| m.get(sname)) {
                        tmp.wide_params.insert(sname.to_string(), *wb);
                    }
                    if let Some(&pv) = self.pkg_params.get(pn).and_then(|m| m.get(sname)) {
                        tmp.params.insert(sname.to_string(), pv);
                    }
                    if let Some(pd) = self
                        .pkg_param_packed_dims
                        .get(pn)
                        .and_then(|m| m.get(sname))
                    {
                        tmp.param_packed_dims.insert(sname.to_string(), pd.clone());
                    }
                    if let Some(ca) = self.pkg_const_arrays.get(pn).and_then(|m| m.get(sname)) {
                        tmp.const_arrays.insert(sname.to_string(), ca.clone());
                    }
                    let sels: Vec<&ElementSelectSyntax> = isn.selectors.iter().collect();
                    return self.eval_select_chain_bits(sname, None, &sels, &tmp, frame, depth);
                }
                if let (SyntaxNode::IdentifierName(pkg), SyntaxNode::IdentifierName(sym)) =
                    (sn.left.as_ref(), sn.right.as_ref())
                {
                    let pn = pkg.identifier.value_text();
                    let sname = sym.identifier.value_text();
                    if let Some(pm) = self.pkg_wide_params.get(pn) {
                        if let Some(&wb) = pm.get(sname) {
                            return Some(wb);
                        }
                    }
                    if let Some(pm) = self.pkg_params.get(pn) {
                        if let Some(&pv) = pm.get(sname) {
                            return Some(ConstBits::from_i64(pv, 32, true));
                        }
                    }
                    if self.packages.contains_key(pn) {
                        let mut tmp = ScopeContext::default();
                        self.import_package_into(pn, "*", &mut tmp);
                        if let Some(wb) = tmp.lookup_wide_param(sname) {
                            return Some(wb);
                        }
                        if let Some(pv) = tmp.lookup_param(sname) {
                            return Some(ConstBits::from_i64(pv, 32, true));
                        }
                    }
                }
                None
            }
            SyntaxNode::IdentifierSelectName(isn) => {
                if isn.selectors.len() == 1 {
                    if let Some(s0) = isn.selectors.iter().next() {
                        if let Some(SyntaxNode::BitSelect(bs)) = s0.selector.as_deref() {
                            let bname = isn.identifier.value_text();
                            let arr_id = frame
                                .as_deref()
                                .and_then(|fr| fr.find_array(bname))
                                .filter(|&ai| frame.as_deref().unwrap().arrays[ai].dims.len() == 1);
                            if let Some(ai) = arr_id {
                                let idx = self
                                    .eval_const_bits(&bs.expr, scope, frame.as_deref_mut(), depth)?
                                    .to_i64();
                                let arr = &frame.as_deref()?.arrays[ai];
                                return Some(match arr.flat_index_1d(idx) {
                                    Some(fi) => arr.elems[fi],
                                    None => ConstBits::zero(arr.elem_width, arr.elem_signed),
                                });
                            }
                        }
                    }
                }
                let mut stk: [Option<&ElementSelectSyntax>; 8] = [None; 8];
                let mut n = 0usize;
                let mut overflow: Option<Vec<&ElementSelectSyntax>> = None;
                for s in isn.selectors.iter() {
                    if let Some(ref mut v) = overflow {
                        v.push(s);
                    } else if n < 8 {
                        stk[n] = Some(s);
                        n += 1;
                    } else {
                        let mut v = Vec::with_capacity(16);
                        for x in stk.iter().flatten() {
                            v.push(*x);
                        }
                        v.push(s);
                        overflow = Some(v);
                    }
                }
                if let Some(v) = overflow {
                    self.eval_select_chain_bits(
                        isn.identifier.value_text(),
                        None,
                        &v,
                        scope,
                        frame,
                        depth,
                    )
                } else {
                    let mut refs: [&ElementSelectSyntax; 8] = [stk[0]?; 8];
                    for i in 1..n {
                        refs[i] = stk[i].unwrap();
                    }
                    self.eval_select_chain_bits(
                        isn.identifier.value_text(),
                        None,
                        &refs[..n],
                        scope,
                        frame,
                        depth,
                    )
                }
            }
            SyntaxNode::ElementSelectExpression(es0) => {
                if let (
                    SyntaxNode::IdentifierName(id0),
                    Some(SyntaxNode::BitSelect(bs0)),
                ) = (es0.left.as_ref(), es0.select.selector.as_deref())
                {
                    let bname = id0.identifier.value_text();
                    let arr_id = frame
                        .as_deref()
                        .and_then(|fr| fr.find_array(bname))
                        .filter(|&ai| frame.as_deref().unwrap().arrays[ai].dims.len() == 1);
                    if let Some(ai) = arr_id {
                        let idx = self
                            .eval_const_bits(&bs0.expr, scope, frame.as_deref_mut(), depth)?
                            .to_i64();
                        let arr = &frame.as_deref()?.arrays[ai];
                        return Some(match arr.flat_index_1d(idx) {
                            Some(fi) => arr.elems[fi],
                            None => ConstBits::zero(arr.elem_width, arr.elem_signed),
                        });
                    }
                }
                let mut stk: [Option<&ElementSelectSyntax>; 8] = [None; 8];
                let mut n = 0usize;
                let mut overflow: Option<Vec<&ElementSelectSyntax>> = None;
                let mut cur: &SyntaxNode = expr;
                while let SyntaxNode::ElementSelectExpression(es) = cur {
                    let s = es.select.as_ref();
                    if let Some(ref mut v) = overflow {
                        v.push(s);
                    } else if n < 8 {
                        stk[n] = Some(s);
                        n += 1;
                    } else {
                        let mut v = Vec::with_capacity(16);
                        for x in stk.iter().flatten() {
                            v.push(*x);
                        }
                        v.push(s);
                        overflow = Some(v);
                    }
                    cur = es.left.as_ref();
                }
                if let Some(mut v) = overflow {
                    v.reverse();
                    match cur {
                        SyntaxNode::IdentifierName(id) => self.eval_select_chain_bits(
                            id.identifier.value_text(),
                            None,
                            &v,
                            scope,
                            frame,
                            depth,
                        ),
                        other => self.eval_select_chain_bits("", Some(other), &v, scope, frame, depth),
                    }
                } else {
                    let mut refs: [&ElementSelectSyntax; 8] = [stk[0]?; 8];
                    for i in 0..n {
                        refs[i] = stk[n - 1 - i].unwrap();
                    }
                    match cur {
                        SyntaxNode::IdentifierName(id) => self.eval_select_chain_bits(
                            id.identifier.value_text(),
                            None,
                            &refs[..n],
                            scope,
                            frame,
                            depth,
                        ),
                        other => {
                            self.eval_select_chain_bits("", Some(other), &refs[..n], scope, frame, depth)
                        }
                    }
                }
            }
            SyntaxNode::ConcatenationExpression(cc) => {
                let mut parts: Vec<ConstBits> = Vec::new();
                let mut f = frame;
                for item in cc.expressions.nodes() {
                    if self.is_zero_width_expr(item, scope) {
                        continue;
                    }
                    if let SyntaxNode::MultipleConcatenationExpression(mc) = item {
                        let cnt = self
                            .eval_const_bits(&mc.expression, scope, f.as_deref_mut(), depth)?
                            .to_i64();
                        if cnt <= 0 {
                            continue;
                        }
                    }
                    let pb = self.eval_const_bits(item, scope, f.as_deref_mut(), depth)?;
                    parts.push(pb);
                }
                if parts.is_empty() {
                    return Some(ConstBits::zero(1, false));
                }
                Some(ConstBits::concat(&parts))
            }
            SyntaxNode::MultipleConcatenationExpression(mc) => {
                let mut f = frame;
                let cnt = self
                    .eval_const_bits(&mc.expression, scope, f.as_deref_mut(), depth)?
                    .to_i64();
                if cnt <= 0 {
                    return Some(ConstBits::zero(1, false));
                }
                let inner = self.eval_const_bits(
                    &SyntaxNode::ConcatenationExpression(mc.concatenation.clone()),
                    scope,
                    f,
                    depth,
                )?;
                let mut parts = Vec::with_capacity(cnt as usize);
                for _ in 0..cnt {
                    parts.push(inner);
                }
                Some(ConstBits::concat(&parts))
            }
            SyntaxNode::PrefixUnaryExpression(un) => {
                let uv = self.eval_const_bits(&un.operand, scope, frame, depth)?;
                match un.kind {
                    SyntaxKind::UnaryPlusExpression => Some(uv),
                    SyntaxKind::UnaryMinusExpression => Some(uv.neg()),
                    SyntaxKind::UnaryLogicalNotExpression => {
                        Some(ConstBits::from_u64(u64::from(uv.is_zero()), 1, false))
                    }
                    SyntaxKind::UnaryBitwiseNotExpression => Some(uv.bit_not()),
                    SyntaxKind::UnaryBitwiseAndExpression => {
                        Some(ConstBits::from_u64(u64::from(uv.reduce_and()), 1, false))
                    }
                    SyntaxKind::UnaryBitwiseNandExpression => {
                        Some(ConstBits::from_u64(u64::from(!uv.reduce_and()), 1, false))
                    }
                    SyntaxKind::UnaryBitwiseOrExpression => {
                        Some(ConstBits::from_u64(u64::from(uv.reduce_or()), 1, false))
                    }
                    SyntaxKind::UnaryBitwiseNorExpression => {
                        Some(ConstBits::from_u64(u64::from(!uv.reduce_or()), 1, false))
                    }
                    SyntaxKind::UnaryBitwiseXorExpression => {
                        Some(ConstBits::from_u64(u64::from(uv.reduce_xor()), 1, false))
                    }
                    SyntaxKind::UnaryBitwiseXnorExpression => {
                        Some(ConstBits::from_u64(u64::from(!uv.reduce_xor()), 1, false))
                    }
                    _ => None,
                }
            }
            SyntaxNode::BinaryExpression(b) => {
                if matches!(
                    b.kind,
                    SyntaxKind::EqualityExpression
                        | SyntaxKind::CaseEqualityExpression
                        | SyntaxKind::InequalityExpression
                        | SyntaxKind::CaseInequalityExpression
                ) {
                    let could_be_str = !matches!(
                        b.right.as_ref(),
                        SyntaxNode::LiteralExpression(l) if l.kind == SyntaxKind::IntegerLiteralExpression
                    ) && !matches!(
                        b.left.as_ref(),
                        SyntaxNode::LiteralExpression(l) if l.kind == SyntaxKind::IntegerLiteralExpression
                    );
                    if could_be_str {
                        if let (Some(ls), Some(rs)) = (
                            self.eval_const_string_with_frame(&b.left, scope, frame.as_deref()),
                            self.eval_const_string_with_frame(&b.right, scope, frame.as_deref()),
                        ) {
                            let eq = ls == rs;
                            let v = match b.kind {
                                SyntaxKind::EqualityExpression | SyntaxKind::CaseEqualityExpression => {
                                    u64::from(eq)
                                }
                                _ => u64::from(!eq),
                            };
                            return Some(ConstBits::from_u64(v, 1, false));
                        }
                    }
                }
                let mut f = frame;
                let lv = self.eval_const_bits(&b.left, scope, f.as_deref_mut(), depth)?;
                if b.kind == SyntaxKind::LogicalAndExpression && lv.is_zero() {
                    return Some(ConstBits::from_u64(0, 1, false));
                }
                if b.kind == SyntaxKind::LogicalOrExpression && !lv.is_zero() {
                    return Some(ConstBits::from_u64(1, 1, false));
                }
                let rv = self.eval_const_bits(&b.right, scope, f, depth)?;
                match b.kind {
                    SyntaxKind::AddExpression => Some(lv.add(&rv)),
                    SyntaxKind::SubtractExpression => Some(lv.sub(&rv)),
                    SyntaxKind::MultiplyExpression => Some(lv.mul(&rv)),
                    SyntaxKind::DivideExpression => {
                        let w = lv.width().max(rv.width());
                        let sg = lv.is_signed() && rv.is_signed();
                        if sg {
                            Self::safe_sdiv(lv.to_i64(), rv.to_i64())
                                .map(|q| ConstBits::from_i64(q, w, true))
                        } else {
                            let ud = rv.to_u64();
                            (ud != 0).then(|| ConstBits::from_u64(lv.to_u64() / ud, w, false))
                        }
                    }
                    SyntaxKind::ModExpression => {
                        let w = lv.width().max(rv.width());
                        let sg = lv.is_signed() && rv.is_signed();
                        if sg {
                            Self::safe_smod(lv.to_i64(), rv.to_i64())
                                .map(|rem| ConstBits::from_i64(rem, w, true))
                        } else {
                            let ud = rv.to_u64();
                            (ud != 0).then(|| ConstBits::from_u64(lv.to_u64() % ud, w, false))
                        }
                    }
                    SyntaxKind::PowerExpression => {
                        let p = Self::eval_power(lv.to_i64(), rv.to_i64())?;
                        Some(ConstBits::from_i64(p, lv.width(), lv.is_signed()))
                    }
                    SyntaxKind::BinaryAndExpression => Some(lv.bit_and(&rv)),
                    SyntaxKind::BinaryOrExpression => Some(lv.bit_or(&rv)),
                    SyntaxKind::BinaryXorExpression => Some(lv.bit_xor(&rv)),
                    SyntaxKind::BinaryXnorExpression => Some(lv.bit_xor(&rv).bit_not()),
                    SyntaxKind::LogicalShiftLeftExpression
                    | SyntaxKind::ArithmeticShiftLeftExpression => {
                        let sh = rv.to_u64().min(65536) as u32;
                        Some(lv.shl(sh))
                    }
                    SyntaxKind::LogicalShiftRightExpression => {
                        let sh = rv.to_u64().min(65536) as u32;
                        Some(lv.lshr(sh))
                    }
                    SyntaxKind::ArithmeticShiftRightExpression => {
                        let sh = rv.to_u64().min(65536) as u32;
                        Some(lv.ashr(sh))
                    }
                    SyntaxKind::EqualityExpression | SyntaxKind::CaseEqualityExpression => {
                        Some(ConstBits::from_u64(u64::from(lv.eq_val(&rv)), 1, false))
                    }
                    SyntaxKind::InequalityExpression | SyntaxKind::CaseInequalityExpression => {
                        Some(ConstBits::from_u64(u64::from(!lv.eq_val(&rv)), 1, false))
                    }
                    SyntaxKind::LessThanExpression => {
                        Some(ConstBits::from_u64(u64::from(lv.cmp_val(&rv) < 0), 1, false))
                    }
                    SyntaxKind::LessThanEqualExpression => {
                        Some(ConstBits::from_u64(u64::from(lv.cmp_val(&rv) <= 0), 1, false))
                    }
                    SyntaxKind::GreaterThanExpression => {
                        Some(ConstBits::from_u64(u64::from(lv.cmp_val(&rv) > 0), 1, false))
                    }
                    SyntaxKind::GreaterThanEqualExpression => {
                        Some(ConstBits::from_u64(u64::from(lv.cmp_val(&rv) >= 0), 1, false))
                    }
                    SyntaxKind::LogicalAndExpression => Some(ConstBits::from_u64(
                        u64::from(!lv.is_zero() && !rv.is_zero()),
                        1,
                        false,
                    )),
                    SyntaxKind::LogicalOrExpression => Some(ConstBits::from_u64(
                        u64::from(!lv.is_zero() || !rv.is_zero()),
                        1,
                        false,
                    )),
                    SyntaxKind::LogicalImplicationExpression => Some(ConstBits::from_u64(
                        u64::from(lv.is_zero() || !rv.is_zero()),
                        1,
                        false,
                    )),
                    SyntaxKind::LogicalEquivalenceExpression => Some(ConstBits::from_u64(
                        u64::from(lv.is_zero() == rv.is_zero()),
                        1,
                        false,
                    )),
                    _ => None,
                }
            }
            SyntaxNode::ConditionalExpression(ce) => {
                let first_cond = ce.predicate.conditions.nodes().next()?;
                let mut f = frame;
                let cv = self.eval_const_bits(&first_cond.expr, scope, f.as_deref_mut(), depth)?;
                if !cv.is_zero() {
                    self.eval_const_bits(&ce.left, scope, f, depth)
                } else {
                    self.eval_const_bits(&ce.right, scope, f, depth)
                }
            }
            SyntaxNode::CastExpression(ce) => {
                let mut f = frame;
                let inner = self.eval_const_bits(&ce.right.expression, scope, f.as_deref_mut(), depth)?;
                if let Some(w) = self.eval_const(&ce.left, scope) {
                    if w > 0 {
                        return Some(inner.resize(w as u32, inner.is_signed()));
                    }
                }
                if Self::is_data_type_node(&ce.left) {
                    let (w, s) = self.resolve_type_width_const(&ce.left, scope);
                    return Some(inner.resize(w, s));
                }
                match ce.left.as_ref() {
                    SyntaxNode::IdentifierName(id) => {
                        if let Some(ts) = scope.lookup_typedef(id.identifier.value_text()) {
                            let w = self.typespec_width(ts).clamp(1, 65536) as u32;
                            let s = self.db.node(ts).get_bool_field("VpiSigned");
                            return Some(inner.resize(w, s));
                        }
                    }
                    SyntaxNode::ScopedName(sn) => {
                        if let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierName(t)) =
                            (sn.left.as_ref(), sn.right.as_ref())
                        {
                            let pn = p.identifier.value_text();
                            let tn = t.identifier.value_text();
                            if !self.pkg_typedefs.contains_key(pn) && self.packages.contains_key(pn) {
                                let mut tmp = ScopeContext::default();
                                self.import_package_into(pn, "*", &mut tmp);
                            }
                            if let Some(&ts) = self.pkg_typedefs.get(pn).and_then(|m| m.get(tn)) {
                                let w = self.typespec_width(ts).clamp(1, 65536) as u32;
                                let s = self.db.node(ts).get_bool_field("VpiSigned");
                                return Some(inner.resize(w, s));
                            }
                        }
                    }
                    _ => {}
                }
                Some(inner)
            }
            SyntaxNode::SignedCastExpression(sce) => {
                let mut inner = self.eval_const_bits(&sce.inner.expression, scope, frame, depth)?;
                inner.set_signed(sce.signing.kind == TokenKind::SignedKeyword);
                Some(inner)
            }
            SyntaxNode::InvocationExpression(inv) => {
                let callee = match inv.left.as_ref() {
                    SyntaxNode::SystemName(sn) => sn.system_identifier.value_text(),
                    SyntaxNode::IdentifierName(id) => id.identifier.value_text(),
                    _ => "",
                };
                if callee.starts_with('$') {
                    let inner0 = inv
                        .arguments
                        .as_ref()
                        .and_then(|a| a.parameters.nodes().next())
                        .and_then(|a| match a {
                            SyntaxNode::OrderedArgument(oa) => Self::unwrap_prop_expr(&oa.expr),
                            _ => None,
                        });
                    if callee == "$signed" || callee == "$unsigned" {
                        let inner = inner0?;
                        let mut v = self.eval_const_bits(inner, scope, frame, depth)?;
                        v.set_signed(callee == "$signed");
                        return Some(v);
                    }
                    if callee == "$clog2" {
                        let inner = inner0?;
                        let v = self.eval_const_bits(inner, scope, frame, depth)?;
                        return Some(ConstBits::from_i64(Self::eval_clog2(v.to_i64()), 32, true));
                    }
                    if callee == "$countones" {
                        let inner = inner0?;
                        let v = self.eval_const_bits(inner, scope, frame, depth)?;
                        return Some(ConstBits::from_u64(v.popcount() as u64, 32, false));
                    }
                    if callee == "$onehot" {
                        let inner = inner0?;
                        let v = self.eval_const_bits(inner, scope, frame, depth)?;
                        return Some(ConstBits::from_u64(u64::from(v.popcount() == 1), 1, false));
                    }
                    if callee == "$onehot0" {
                        let inner = inner0?;
                        let v = self.eval_const_bits(inner, scope, frame, depth)?;
                        return Some(ConstBits::from_u64(u64::from(v.popcount() <= 1), 1, false));
                    }
                    if callee == "$bits" {
                        if let Some(inner) = inner0 {
                            if let Some(bw) = self.eval_bits_of_expr(inner, scope) {
                                return Some(ConstBits::from_i64(bw, 32, true));
                            }
                            if let Some(v) = self.eval_const_bits(inner, scope, frame, depth) {
                                return Some(ConstBits::from_i64(v.width() as i64, 32, true));
                            }
                        }
                        return None;
                    }
                    if let Some(iv) = self.eval_const(expr, scope) {
                        return Some(ConstBits::from_i64(iv, 32, true));
                    }
                    return None;
                }
                self.try_fold_const_call(inv, scope, frame, depth)
            }
            _ => None,
        }
    }

    fn fill_const_array_pattern(
        &mut self,
        expr: &SyntaxNode,
        elem_w: u32,
        elem_s: bool,
        elem_struct_ts: Option<UhdmNodeId>,
        dims: &[(i64, i64)],
        strides: &[usize],
        dim_idx: usize,
        base_off: usize,
        elems: &mut [ConstBits],
        scope: &ScopeContext,
    ) -> bool {
        if dim_idx >= dims.len() {
            if let Some(sts) = elem_struct_ts {
                if let Some((sb, _)) = self.eval_const_struct_by_ts(sts, expr, scope, 0) {
                    if base_off < elems.len() {
                        elems[base_off] = sb.resize(elem_w, elem_s);
                    }
                    return true;
                }
            }
            if let Some(bv) = self.eval_const_bits(expr, scope, None, 0) {
                if base_off < elems.len() {
                    elems[base_off] = bv.resize(elem_w, elem_s);
                }
                return true;
            }
            return false;
        }
        let dim_len = ((dims[dim_idx].0 - dims[dim_idx].1).abs() + 1).max(1) as usize;
        let stride = strides[dim_idx];
        match expr {
            SyntaxNode::AssignmentPatternExpression(ap) => match ap.pattern.as_ref() {
                SyntaxNode::SimpleAssignmentPattern(sap) => {
                    let mut ok = true;
                    for (i, item) in sap.items.nodes().enumerate() {
                        if i >= dim_len {
                            break;
                        }
                        if !self.fill_const_array_pattern(
                            item,
                            elem_w,
                            elem_s,
                            elem_struct_ts,
                            dims,
                            strides,
                            dim_idx + 1,
                            base_off + i * stride,
                            elems,
                            scope,
                        ) {
                            ok = false;
                        }
                    }
                    ok
                }
                SyntaxNode::ReplicatedAssignmentPattern(rap) => {
                    let cnt = self
                        .eval_const(&rap.count_expr, scope)
                        .unwrap_or(0)
                        .max(0) as usize;
                    let items: Vec<&SyntaxNode> = rap.items.nodes().collect();
                    if items.is_empty() {
                        return false;
                    }
                    let mut idx = 0usize;
                    let mut ok = true;
                    for _ in 0..cnt {
                        for &item in &items {
                            if idx >= dim_len {
                                break;
                            }
                            if !self.fill_const_array_pattern(
                                item,
                                elem_w,
                                elem_s,
                                elem_struct_ts,
                                dims,
                                strides,
                                dim_idx + 1,
                                base_off + idx * stride,
                                elems,
                                scope,
                            ) {
                                ok = false;
                            }
                            idx += 1;
                        }
                    }
                    ok
                }
                _ => false,
            },
            SyntaxNode::ParenthesizedExpression(pe) => self.fill_const_array_pattern(
                &pe.expression,
                elem_w,
                elem_s,
                elem_struct_ts,
                dims,
                strides,
                dim_idx,
                base_off,
                elems,
                scope,
            ),
            _ => false,
        }
    }

    fn resolve_packed_struct_array_info(
        &mut self,
        dt: &SyntaxNode,
        scope: &ScopeContext,
    ) -> Option<(UhdmNodeId, u32, bool, Vec<(i64, i64)>)> {
        let SyntaxNode::NamedType(nt) = dt else {
            return None;
        };
        let (base_ts, sels): (UhdmNodeId, &SyntaxList<ElementSelectSyntax>) = match nt.name.as_ref()
        {
            SyntaxNode::IdentifierSelectName(isn) => {
                let ts = scope.lookup_typedef(isn.identifier.value_text())?;
                (ts, &isn.selectors)
            }
            SyntaxNode::ScopedName(sn) => {
                let SyntaxNode::IdentifierName(p) = sn.left.as_ref() else {
                    return None;
                };
                let SyntaxNode::IdentifierSelectName(isn) = sn.right.as_ref() else {
                    return None;
                };
                let pn = p.identifier.value_text();
                let snm = isn.identifier.value_text();
                if !self.pkg_typedefs.contains_key(pn) && self.packages.contains_key(pn) {
                    let mut tmp = ScopeContext::default();
                    self.import_package_into(pn, "*", &mut tmp);
                }
                let ts = *self.pkg_typedefs.get(pn).and_then(|m| m.get(snm))?;
                (ts, &isn.selectors)
            }
            _ => return None,
        };
        if sels.is_empty() {
            return None;
        }
        let sts = self.unwrap_to_struct_typespec(base_ts)?;
        let ew = self.typespec_width(sts).clamp(1, 65536) as u32;
        let es = self.db.node(sts).get_bool_field("VpiSigned");
        let mut dims = Vec::new();
        for sel in sels.iter() {
            let Some(inner) = sel.selector.as_deref() else {
                return None;
            };
            match inner {
                SyntaxNode::RangeSelect(rs) => {
                    let l = self.eval_const(&rs.left, scope)?;
                    let r = self.eval_const(&rs.right, scope)?;
                    dims.push((l, r));
                }
                SyntaxNode::BitSelect(bs) => {
                    let sz = self.eval_const(&bs.expr, scope)?;
                    dims.push((0, (sz - 1).max(0)));
                }
                _ => return None,
            }
        }
        (!dims.is_empty()).then_some((sts, ew, es, dims))
    }

    fn eval_const_array_param(
        &mut self,
        pd: &ParameterDeclarationSyntax,
        decl: &DeclaratorSyntax,
        scope: &ScopeContext,
    ) -> Option<LocalConstArray> {
        let init = decl.initializer.as_ref()?;
        let (ew, es, elem_struct_ts, dims) = if !decl.dimensions.is_empty() {
            let (ew, es) = self.resolve_type_width_const(&pd.type_, scope);
            let sts = self.resolve_struct_typespec_id(&pd.type_, scope);
            let mut dims = Vec::new();
            for dim in decl.dimensions.iter() {
                dims.push(self.eval_dim_range(dim, scope));
            }
            (ew, es, sts, dims)
        } else {
            let (sts, ew, es, dims) = self.resolve_packed_struct_array_info(&pd.type_, scope)?;
            (ew, es, Some(sts), dims)
        };
        let mut arr = LocalConstArray::new(ew, es, dims.clone());
        arr.elem_struct_ts = elem_struct_ts;
        let strides = arr.strides.clone();
        if self.fill_const_array_pattern(
            &init.expr,
            ew,
            es,
            elem_struct_ts,
            &dims,
            &strides,
            0,
            0,
            &mut arr.elems,
            scope,
        ) {
            Some(arr)
        } else {
            None
        }
    }

    fn resolve_explicit_param_type(
        &mut self,
        dt: &SyntaxNode,
        scope: &ScopeContext,
    ) -> Option<(u32, bool, Vec<(i64, i64)>)> {
        match dt {
            SyntaxNode::ImplicitType(imp) if imp.dimensions.is_empty() => None,
            SyntaxNode::IntegerType(it) => {
                let (w, sg) = self.resolve_type_width_const(dt, scope);
                let mut pdims = Vec::new();
                for d in it.dimensions.iter() {
                    pdims.push(self.eval_dim_range(d, scope));
                }
                Some((w, sg, pdims))
            }
            SyntaxNode::ImplicitType(imp) => {
                let (w, sg) = self.resolve_type_width_const(dt, scope);
                let mut pdims = Vec::new();
                for d in imp.dimensions.iter() {
                    pdims.push(self.eval_dim_range(d, scope));
                }
                Some((w, sg, pdims))
            }
            SyntaxNode::NamedType(nt) => {
                let nm = Self::name_text(&nt.name);
                let ts = if let Some(ts) = scope.lookup_typedef(&nm) {
                    ts
                } else if let SyntaxNode::ScopedName(sn) = nt.name.as_ref() {
                    if let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierName(s)) =
                        (sn.left.as_ref(), sn.right.as_ref())
                    {
                        let pn = p.identifier.value_text();
                        let tn = s.identifier.value_text();
                        if !self.pkg_typedefs.contains_key(pn) && self.packages.contains_key(pn) {
                            let mut tmp = ScopeContext::default();
                            self.import_package_into(pn, "*", &mut tmp);
                        }
                        self.pkg_typedefs
                            .get(pn)
                            .and_then(|m| m.get(tn).copied())?
                    } else {
                        return None;
                    }
                } else {
                    return None;
                };
                let w = self.typespec_width(ts).clamp(1, 65536) as u32;
                let sg = self.db.node(ts).get_bool_field("VpiSigned");
                let pdims = self.packed_dims_by_ts.get(&ts).cloned().unwrap_or_default();
                Some((w, sg, pdims))
            }
            _ => None,
        }
    }

    fn resolve_struct_typespec_id(
        &mut self,
        dt: &SyntaxNode,
        scope: &ScopeContext,
    ) -> Option<UhdmNodeId> {
        let mut ts = match dt {
            SyntaxNode::NamedType(nt) => match nt.name.as_ref() {
                SyntaxNode::IdentifierName(id) => scope.lookup_typedef(id.identifier.value_text())?,
                SyntaxNode::ScopedName(sn) => {
                    if let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierName(s)) =
                        (sn.left.as_ref(), sn.right.as_ref())
                    {
                        let pn = p.identifier.value_text();
                        let snm = s.identifier.value_text();
                        if !self.pkg_params.contains_key(pn) && self.packages.contains_key(pn) {
                            let mut tmp = ScopeContext::default();
                            self.import_package_into(pn, "*", &mut tmp);
                        }
                        self.pkg_typedefs
                            .get(pn)
                            .and_then(|m| m.get(snm).copied())?
                    } else {
                        return None;
                    }
                }
                _ => return None,
            },
            _ => return None,
        };
        for _ in 0..8 {
            if matches!(
                self.db.node(ts).object_type(),
                UhdmObjectType::StructTypespec | UhdmObjectType::UnionTypespec
            ) {
                return Some(ts);
            }
            if let Some(base) = self.db.node(ts).get_ref_field("Base_typespec") {
                ts = base;
            } else {
                break;
            }
        }
        None
    }

    fn eval_const_struct_by_ts(
        &mut self,
        ts_id: UhdmNodeId,
        init_expr: &SyntaxNode,
        scope: &ScopeContext,
        depth: usize,
    ) -> Option<(ConstBits, Vec<(String, ConstBits)>)> {
        if depth > 8 {
            return None;
        }
        let mut cur_expr = init_expr;
        while let SyntaxNode::ParenthesizedExpression(pe) = cur_expr {
            cur_expr = pe.expression.as_ref();
        }
        let is_union = self.db.node(ts_id).object_type() == UhdmObjectType::UnionTypespec;
        let members: Vec<UhdmNodeId> = self.db.node(ts_id).get_list_field("Members").to_vec();
        if members.is_empty() {
            return None;
        }
        let mut mem_info: Vec<(String, u32, bool, Option<UhdmNodeId>)> = Vec::new();
        let mut total_w = 0u32;
        for mid in members {
            let mname = self
                .db
                .node(mid)
                .get_string_field("VpiName")
                .unwrap_or("")
                .to_string();
            let mts = self.db.node(mid).get_ref_field("Typespec");
            let mw = mts
                .map(|t| self.typespec_width(t).clamp(1, 65536) as u32)
                .unwrap_or(1);
            let msg = mts
                .map(|t| self.db.node(t).get_bool_field("VpiSigned"))
                .unwrap_or(false);
            if is_union {
                total_w = total_w.max(mw);
            } else {
                total_w = total_w.saturating_add(mw);
            }
            mem_info.push((mname, mw, msg, mts));
        }
        if total_w == 0 || total_w > 65536 {
            return None;
        }

        // Unwrap AssignmentPatternExpression if present
        let pat_node = match cur_expr {
            SyntaxNode::AssignmentPatternExpression(ap) => Some(ap.pattern.as_ref()),
            _ => None,
        };

        let mut full = ConstBits::zero(total_w, false);
        let mut fields: Vec<(String, ConstBits)> = Vec::new();

        if let Some(pat) = pat_node {
            let mut named_map: HashMap<String, &SyntaxNode> = HashMap::new();
            let mut pos_list: Vec<&SyntaxNode> = Vec::new();
            let mut default_expr: Option<&SyntaxNode> = None;
            match pat {
                SyntaxNode::StructuredAssignmentPattern(sap) => {
                    for item in sap.items.nodes() {
                        if let SyntaxNode::IdentifierName(id) = item.key.as_ref() {
                            named_map.insert(
                                id.identifier.value_text().to_string(),
                                item.expr.as_ref(),
                            );
                        } else {
                            default_expr = Some(item.expr.as_ref());
                        }
                    }
                }
                SyntaxNode::SimpleAssignmentPattern(sap) => {
                    for item in sap.items.nodes() {
                        pos_list.push(item);
                    }
                }
                _ => return None,
            }
            if is_union {
                let mut chosen: Option<(u32, bool, Option<UhdmNodeId>, &SyntaxNode)> = None;
                for &(ref mname, mw, msg, mts) in &mem_info {
                    if let Some(&e) = named_map.get(mname) {
                        chosen = Some((mw, msg, mts, e));
                        break;
                    }
                }
                if chosen.is_none() {
                    if let Some((_mname, mw, msg, mts)) = mem_info.first() {
                        if let Some(e) = pos_list.first().copied().or(default_expr) {
                            chosen = Some((*mw, *msg, *mts, e));
                        }
                    }
                }
                if let Some((mw, msg, mts, e)) = chosen {
                    let sub_ts = mts.and_then(|t| self.unwrap_to_struct_typespec(t));
                    let mbits = if let Some(sts) = sub_ts {
                        if let Some((sb, _)) =
                            self.eval_const_struct_by_ts(sts, e, scope, depth + 1)
                        {
                            sb.resize(mw, msg)
                        } else {
                            let bv = self
                                .eval_const_bits(e, scope, None, 0)
                                .unwrap_or_else(|| ConstBits::zero(mw, msg));
                            Self::coerce_param_bits(Some(e), bv, Some((mw, msg)))
                        }
                    } else {
                        let bv = self
                            .eval_const_bits(e, scope, None, 0)
                            .unwrap_or_else(|| ConstBits::zero(mw, msg));
                        Self::coerce_param_bits(Some(e), bv, Some((mw, msg)))
                    };
                    for b in 0..mw {
                        if mbits.get_bit(b) {
                            full.set_bit(b, true);
                        }
                    }
                }
                for (mname, mw, msg, mts) in mem_info {
                    let mut mbits = ConstBits::zero(mw, msg);
                    for b in 0..mw {
                        if full.get_bit(b) {
                            mbits.set_bit(b, true);
                        }
                    }
                    if !mname.is_empty() {
                        if let Some(sub_ts) = mts.and_then(|t| self.unwrap_to_struct_typespec(t)) {
                            self.collect_struct_subfields(
                                sub_ts,
                                &mbits,
                                &mname,
                                &mut fields,
                                depth + 1,
                            );
                        }
                        fields.push((mname, mbits));
                    }
                }
                return Some((full, fields));
            }
            let mut hi = total_w;
            for (idx, (mname, mw, msg, mts)) in mem_info.into_iter().enumerate() {
                let lo = hi - mw;
                let expr_opt = named_map
                    .get(&mname)
                    .copied()
                    .or_else(|| pos_list.get(idx).copied())
                    .or(default_expr);
                let sub_ts = mts.and_then(|t| self.unwrap_to_struct_typespec(t));
                let mbits = if let (Some(sts), Some(e)) = (sub_ts, expr_opt) {
                    if let Some((sb, sub_fields)) =
                        self.eval_const_struct_by_ts(sts, e, scope, depth + 1)
                    {
                        for (sf, sfb) in sub_fields {
                            if !mname.is_empty() {
                                fields.push((format!("{mname}.{sf}"), sfb));
                            }
                        }
                        sb.resize(mw, msg)
                    } else {
                        let bv = self
                            .eval_const_bits(e, scope, None, 0)
                            .unwrap_or_else(|| ConstBits::zero(mw, msg));
                        Self::coerce_param_bits(Some(e), bv, Some((mw, msg)))
                    }
                } else if let Some(e) = expr_opt {
                    let bv = self
                        .eval_const_bits(e, scope, None, 0)
                        .unwrap_or_else(|| ConstBits::zero(mw, msg));
                    Self::coerce_param_bits(Some(e), bv, Some((mw, msg)))
                } else {
                    ConstBits::zero(mw, msg)
                };
                for b in 0..mw {
                    if mbits.get_bit(b) {
                        full.set_bit(lo + b, true);
                    }
                }
                if !mname.is_empty() {
                    fields.push((mname, mbits));
                }
                hi = lo;
            }
            return Some((full, fields));
        }

        // Scalar / concat initializer for a packed struct or union parameter: slice out fields
        let raw = self.eval_const_bits(cur_expr, scope, None, 0)?;
        let full = Self::coerce_param_bits(Some(cur_expr), raw, Some((total_w, false)));
        let mut hi = total_w;
        for (mname, mw, msg, mts) in mem_info {
            let lo = if is_union { 0 } else { hi - mw };
            let mut mbits = ConstBits::zero(mw, msg);
            for b in 0..mw {
                if full.get_bit(lo + b) {
                    mbits.set_bit(b, true);
                }
            }
            if !mname.is_empty() {
                if let Some(sub_ts) = mts.and_then(|t| self.unwrap_to_struct_typespec(t)) {
                    self.collect_struct_subfields(sub_ts, &mbits, &mname, &mut fields, depth + 1);
                }
                fields.push((mname, mbits));
            }
            if !is_union {
                hi = lo;
            }
        }
        Some((full, fields))
    }

    fn collect_struct_subfields(
        &self,
        ts_id: UhdmNodeId,
        val: &ConstBits,
        prefix: &str,
        out: &mut Vec<(String, ConstBits)>,
        depth: usize,
    ) {
        if depth > 8 {
            return;
        }
        let is_union = self.db.node(ts_id).object_type() == UhdmObjectType::UnionTypespec;
        let members = self.db.node(ts_id).get_list_field("Members");
        let mut mems = Vec::with_capacity(members.len());
        let mut total_w = 0u32;
        for &mid in members {
            let mn = self.db.node(mid);
            let mname = mn.get_string_field("VpiName").unwrap_or("");
            let mts = mn.get_ref_field("Typespec");
            let mw = mts
                .map(|t| self.typespec_width(t).clamp(1, 65536) as u32)
                .unwrap_or(1);
            let msg = mts
                .map(|t| self.db.node(t).get_bool_field("VpiSigned"))
                .unwrap_or(false);
            if is_union {
                total_w = total_w.max(mw);
            } else {
                total_w = total_w.saturating_add(mw);
            }
            mems.push((mname, mw, msg, mts));
        }
        let mut hi = total_w;
        for (mname, mw, msg, mts) in mems {
            if !is_union && hi < mw {
                break;
            }
            let lo = if is_union { 0 } else { hi - mw };
            let mut mb = ConstBits::zero(mw, msg);
            for b in 0..mw {
                if val.get_bit(lo + b) {
                    mb.set_bit(b, true);
                }
            }
            if !mname.is_empty() {
                let full_name = format!("{prefix}.{mname}");
                if let Some(sub_ts) = mts.and_then(|t| self.unwrap_to_struct_typespec(t)) {
                    self.collect_struct_subfields(sub_ts, &mb, &full_name, out, depth + 1);
                }
                out.push((full_name, mb));
            }
            if !is_union {
                hi = lo;
            }
        }
    }

    fn eval_const_struct_param(
        &mut self,
        dt: &SyntaxNode,
        init_expr: &SyntaxNode,
        scope: &ScopeContext,
    ) -> Option<(ConstBits, Vec<(String, ConstBits)>)> {
        let ts_id = self.resolve_struct_typespec_id(dt, scope)?;
        self.eval_const_struct_by_ts(ts_id, init_expr, scope, 0)
    }

    fn coerce_param_bits(
        expr: Option<&SyntaxNode>,
        bv: ConstBits,
        explicit_ty: Option<(u32, bool)>,
    ) -> ConstBits {
        let Some((tw, ts)) = explicit_ty else {
            return bv;
        };
        if let Some(SyntaxNode::LiteralExpression(lit)) = expr {
            if lit.kind == SyntaxKind::UnbasedUnsizedLiteralExpression
                && lit.literal.raw_text() == "'1"
            {
                return ConstBits::zero(tw, ts).bit_not();
            }
        }
        bv.resize(tw, ts)
    }

    fn eval_select_chain_bits(
        &mut self,
        base_name: &str,
        base_node: Option<&SyntaxNode>,
        sels: &[&ElementSelectSyntax],
        scope: &ScopeContext,
        mut frame: Option<&mut ConstEvalFrame>,
        depth: usize,
    ) -> Option<ConstBits> {
        let mut sel_idx = 0usize;
        let mut packed_dims_for_base: Option<Vec<(i64, i64)>> = None;
        let mut cur_val: ConstBits = if !base_name.is_empty() {
            let arr_info = frame
                .as_deref()
                .and_then(|fr| fr.find_array(base_name).map(|ai| (ai, fr.arrays[ai].dims.len())));
            if let Some((ai, ndims)) = arr_info {
                if sels.len() < ndims {
                    return None;
                }
                let mut idx_stk = [0i64; 8];
                let mut idx_vec: Option<Vec<i64>> = (ndims > 8).then(|| Vec::with_capacity(ndims));
                for (i, s) in sels[..ndims].iter().enumerate() {
                    let selector = s.selector.as_deref()?;
                    let SyntaxNode::BitSelect(bs) = selector else {
                        return None;
                    };
                    let iv = self
                        .eval_const_bits(&bs.expr, scope, frame.as_deref_mut(), depth)?
                        .to_i64();
                    if let Some(ref mut v) = idx_vec {
                        v.push(iv);
                    } else {
                        idx_stk[i] = iv;
                    }
                }
                let idx_slice: &[i64] = match idx_vec.as_deref() {
                    Some(v) => v,
                    None => &idx_stk[..ndims],
                };
                let fr = frame.as_deref()?;
                let arr = &fr.arrays[ai];
                let fi = arr.flat_index(idx_slice)?;
                sel_idx = ndims;
                arr.elems[fi]
            } else if let Some(carr) = scope.lookup_const_array(base_name) {
                let ndims = carr.dims.len();
                if sels.len() < ndims {
                    return None;
                }
                let mut idx_stk = [0i64; 8];
                let mut idx_vec: Option<Vec<i64>> = (ndims > 8).then(|| Vec::with_capacity(ndims));
                for (i, s) in sels[..ndims].iter().enumerate() {
                    let selector = s.selector.as_deref()?;
                    let SyntaxNode::BitSelect(bs) = selector else {
                        return None;
                    };
                    let iv = self
                        .eval_const_bits(&bs.expr, scope, frame.as_deref_mut(), depth)?
                        .to_i64();
                    if let Some(ref mut v) = idx_vec {
                        v.push(iv);
                    } else {
                        idx_stk[i] = iv;
                    }
                }
                let idx_slice: &[i64] = match idx_vec.as_deref() {
                    Some(v) => v,
                    None => &idx_stk[..ndims],
                };
                let fi = carr.flat_index(idx_slice)?;
                sel_idx = ndims;
                carr.elems[fi]
            } else if let Some(&v) = frame.as_deref().and_then(|fr| fr.scalars.get(base_name)) {
                v
            } else if let Some(&v) = frame
                .as_deref()
                .and_then(|fr| fr.local_wide_params.get(base_name))
            {
                v
            } else if let Some(&pv) = frame
                .as_deref()
                .and_then(|fr| fr.local_params.get(base_name))
            {
                ConstBits::from_i64(pv, 32, true)
            } else if let Some(wb) = scope.lookup_wide_param(base_name) {
                if let Some(pd) = scope.lookup_param_packed_dims(base_name) {
                    if pd.len() >= 2 {
                        packed_dims_for_base = Some(pd.to_vec());
                    }
                }
                wb
            } else if let Some(pv) = scope.lookup_param(base_name) {
                ConstBits::from_i64(pv, 32, true)
            } else {
                return None;
            }
        } else {
            let bn = base_node?;
            if let SyntaxNode::ScopedName(sn) = bn {
                if let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierName(s)) =
                    (sn.left.as_ref(), sn.right.as_ref())
                {
                    let pn = p.identifier.value_text();
                    let snm = s.identifier.value_text();
                    if !self.pkg_params.contains_key(pn) && self.packages.contains_key(pn) {
                        let mut tmp = ScopeContext::default();
                        self.import_package_into(pn, "*", &mut tmp);
                    }
                    if let Some(pd) = self
                        .pkg_param_packed_dims
                        .get(pn)
                        .and_then(|m| m.get(snm))
                    {
                        if pd.len() >= 2 {
                            packed_dims_for_base = Some(pd.clone());
                        }
                    }
                }
            }
            if packed_dims_for_base.is_none() {
                if let Some(pd) = self
                    .resolve_expr_packed_dims(bn, scope)
                    .filter(|pd| pd.len() >= 2)
                {
                    packed_dims_for_base = Some(pd);
                }
            }
            self.eval_const_bits(bn, scope, frame.as_deref_mut(), depth)?
        };

        // Slice multi-dimensional packed parameters (e.g. `localparam logic [1:0][7:0] P; P[k]`)
        if let Some(pdims) = packed_dims_for_base {
            let mut dim_i = 0usize;
            while dim_i + 1 < pdims.len() && sel_idx < sels.len() {
                let Some(SyntaxNode::BitSelect(bs)) = sels[sel_idx].selector.as_deref() else {
                    break;
                };
                let idx = self
                    .eval_const_bits(&bs.expr, scope, frame.as_deref_mut(), depth)?
                    .to_i64();
                let mut elem_w = 1i64;
                for &(l, r) in &pdims[dim_i + 1..] {
                    elem_w *= (l - r).abs() + 1;
                }
                let (dl, dr) = pdims[dim_i];
                let off = if dl >= dr { idx - dr } else { dr - idx };
                let lo = off * elem_w;
                let hi = lo + elem_w - 1;
                cur_val = cur_val.slice(hi, lo);
                sel_idx += 1;
                dim_i += 1;
            }
        }

        for s in &sels[sel_idx..] {
            let selector = s.selector.as_deref()?;
            match selector {
                SyntaxNode::BitSelect(bs) => {
                    let idx = self
                        .eval_const_bits(&bs.expr, scope, frame.as_deref_mut(), depth)?
                        .to_i64();
                    let bit = if idx >= 0 && (idx as u32) < cur_val.width() {
                        cur_val.get_bit(idx as u32)
                    } else {
                        false
                    };
                    cur_val = ConstBits::from_u64(u64::from(bit), 1, false);
                }
                SyntaxNode::RangeSelect(rs) => {
                    let lv = self
                        .eval_const_bits(&rs.left, scope, frame.as_deref_mut(), depth)?
                        .to_i64();
                    let rv = self
                        .eval_const_bits(&rs.right, scope, frame.as_deref_mut(), depth)?
                        .to_i64();
                    let (hi, lo) = match rs.kind {
                        SyntaxKind::SimpleRangeSelect => (lv.max(rv), lv.min(rv)),
                        SyntaxKind::AscendingRangeSelect => (lv + rv - 1, lv),
                        _ => (lv, lv - rv + 1),
                    };
                    cur_val = cur_val.slice(hi, lo);
                }
                _ => return None,
            }
        }
        Some(cur_val)
    }

    fn try_fold_const_call(
        &mut self,
        inv: &InvocationExpressionSyntax,
        scope: &ScopeContext,
        mut caller_frame: Option<&mut ConstEvalFrame>,
        depth: usize,
    ) -> Option<ConstBits> {
        if depth > 16 {
            return None;
        }
        if matches!(inv.left.as_ref(), SyntaxNode::SystemName(_)) {
            return None;
        }

        let (fd, fn_scope): (&'a FunctionDeclarationSyntax, Option<ScopeContext>) =
            match inv.left.as_ref() {
                SyntaxNode::ScopedName(sc) => {
                    if let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierName(f)) =
                        (sc.left.as_ref(), sc.right.as_ref())
                    {
                        let pn = p.identifier.value_text();
                        let fn_name = f.identifier.value_text();
                        if !self.pkg_params.contains_key(pn) && self.packages.contains_key(pn) {
                            let mut tmp = ScopeContext::default();
                            self.import_package_into(pn, "*", &mut tmp);
                        }
                        let fd = self
                            .pkg_func_decls
                            .get(pn)
                            .and_then(|m| m.get(fn_name))
                            .copied()?;
                        let mut pscope = ScopeContext::default();
                        self.import_package_into(pn, "*", &mut pscope);
                        (fd, Some(pscope))
                    } else {
                        return None;
                    }
                }
                SyntaxNode::IdentifierName(id) => {
                    let callee = id.identifier.value_text();
                    if callee.is_empty() || callee.starts_with('$') {
                        return None;
                    }
                    let fd = self
                        .current_module_id
                        .and_then(|mid| self.mod_func_decls.get(&mid))
                        .and_then(|m| m.get(callee))
                        .copied()
                        .or_else(|| self.top_func_decls.get(callee).copied())?;
                    (fd, None)
                }
                _ => return None,
            };

        let mut args: Vec<ConstBits> = Vec::new();
        if let Some(a_list) = &inv.arguments {
            for a in a_list.parameters.nodes() {
                if let SyntaxNode::OrderedArgument(oa) = a {
                    let inner = Self::unwrap_prop_expr(&oa.expr)?;
                    let av = self.eval_const_bits(inner, scope, caller_frame.as_deref_mut(), depth)?;
                    args.push(av);
                } else {
                    return None;
                }
            }
        }

        if let Some(ps) = fn_scope {
            self.eval_const_func_bits(fd, &args, &ps, depth + 1)
        } else {
            self.eval_const_func_bits(fd, &args, scope, depth + 1)
        }
    }

    fn eval_const_func_bits(
        &mut self,
        fd: &FunctionDeclarationSyntax,
        args: &[ConstBits],
        outer_scope: &ScopeContext,
        depth: usize,
    ) -> Option<ConstBits> {
        if depth > 16 {
            return None;
        }
        let mut fscope = outer_scope.child();
        let fname = Self::name_text(&fd.prototype.name);
        let (ret_w, ret_signed) = self.resolve_type_width_const(&fd.prototype.return_type, &fscope);
        if let Some(rts) = self.resolve_struct_typespec_id(&fd.prototype.return_type, &fscope) {
            fscope.var_typespecs.insert(fname.clone(), rts);
        }

        let mut frame = ConstEvalFrame {
            scalars: FxHashMap::default(),
            array_index: FxHashMap::default(),
            arrays: Vec::new(),
            param_cache: FxHashMap::default(),
            local_params: FxHashMap::default(),
            local_wide_params: FxHashMap::default(),
            local_string_params: FxHashMap::default(),
            return_name: fname.clone(),
            return_val: None,
            steps: 0,
            aborted: false,
        };
        frame
            .scalars
            .insert(fname.clone(), ConstBits::zero(ret_w, ret_signed));

        let mut arg_idx = 0usize;
        if let Some(pl) = &fd.prototype.port_list {
            let mut last_w = 32u32;
            let mut last_s = false;
            let mut last_dt: Option<&SyntaxNode> = None;
            for fp_node in pl.ports.nodes() {
                if let SyntaxNode::FunctionPort(fp) = fp_node {
                    if fp.direction.kind == TokenKind::OutputKeyword
                        || fp.direction.kind == TokenKind::InOutKeyword
                        || fp.direction.kind == TokenKind::RefKeyword
                    {
                        return None;
                    }
                    let (pw, ps) = fp
                        .data_type
                        .as_deref()
                        .map(|dt| self.resolve_type_width_const(dt, &fscope))
                        .unwrap_or((32, false));
                    let is_plain_implicit = match fp.data_type.as_deref() {
                        None => true,
                        Some(SyntaxNode::ImplicitType(imp)) => {
                            imp.dimensions.is_empty() && imp.signing.kind == TokenKind::Unknown
                        }
                        _ => false,
                    };
                    let (eff_w, eff_s, eff_dt) = if is_plain_implicit && arg_idx > 0 {
                        (last_w, last_s, last_dt)
                    } else {
                        last_w = pw;
                        last_s = ps;
                        last_dt = fp.data_type.as_deref();
                        (pw, ps, fp.data_type.as_deref())
                    };
                    let pname = fp.declarator.name.value_text().to_string();
                    if let Some(pts) = eff_dt.and_then(|dt| self.resolve_struct_typespec_id(dt, &fscope))
                    {
                        fscope.var_typespecs.insert(pname.clone(), pts);
                    }
                    let val = if arg_idx < args.len() {
                        args[arg_idx].resize(eff_w, eff_s)
                    } else if let Some(init) = &fp.declarator.initializer {
                        self.eval_const_bits(&init.expr, &fscope, Some(&mut frame), depth)?
                            .resize(eff_w, eff_s)
                    } else {
                        ConstBits::zero(eff_w, eff_s)
                    };
                    frame.scalars.insert(pname, val);
                    arg_idx += 1;
                }
            }
        }

        // Pre-bind Verilog-1995 non-ANSI PortDeclaration items (and reject output/inout/ref)
        for item in fd.items.iter() {
            if let SyntaxNode::PortDeclaration(pd) = item {
                let (dir_kind, dt) = match pd.header.as_ref() {
                    SyntaxNode::VariablePortHeader(vph) => {
                        (vph.direction.kind, Some(vph.data_type.as_ref()))
                    }
                    SyntaxNode::NetPortHeader(nph) => {
                        (nph.direction.kind, Some(nph.data_type.as_ref()))
                    }
                    _ => (TokenKind::Unknown, None),
                };
                if matches!(
                    dir_kind,
                    TokenKind::OutputKeyword | TokenKind::InOutKeyword | TokenKind::RefKeyword
                ) {
                    return None;
                }
                let (ew, es) = dt
                    .map(|t| self.resolve_type_width_const(t, &fscope))
                    .unwrap_or((32, false));
                let pts_opt = dt.and_then(|t| self.resolve_struct_typespec_id(t, &fscope));
                for d in pd.declarators.nodes() {
                    let nm = d.name.value_text().to_string();
                    if let Some(pts) = pts_opt {
                        fscope.var_typespecs.insert(nm.clone(), pts);
                    }
                    let val = if arg_idx < args.len() {
                        args[arg_idx].resize(ew, es)
                    } else {
                        ConstBits::zero(ew, es)
                    };
                    frame.scalars.insert(nm, val);
                    arg_idx += 1;
                }
            }
        }

        for item in fd.items.iter() {
            if frame.aborted {
                return None;
            }
            let fl = self.exec_const_stmt_bits(item, &mut fscope, &mut frame, depth);
            if frame.aborted {
                return None;
            }
            if fl == 1 {
                break;
            }
        }
        if frame.aborted {
            return None;
        }
        if let Some(rv) = frame.return_val {
            return Some(rv.resize(ret_w, ret_signed));
        }
        frame
            .scalars
            .get(&fname)
            .map(|v| v.resize(ret_w, ret_signed))
    }

    // Returns: 0 = Normal, 1 = Return, 2 = Break, 3 = Continue
    fn exec_const_stmt_bits(
        &mut self,
        item: &SyntaxNode,
        fscope: &mut ScopeContext,
        frame: &mut ConstEvalFrame,
        depth: usize,
    ) -> u8 {
        frame.steps += 1;
        if frame.steps > ConstEvalFrame::MAX_STEPS {
            frame.aborted = true;
            return 1;
        }
        match item {
            SyntaxNode::DataDeclaration(dd) => {
                let (ew, es) = self.resolve_type_width_const(&dd.type_, fscope);
                let ts_opt = self.resolve_struct_typespec_id(&dd.type_, fscope);
                for d in dd.declarators.nodes() {
                    let nm = d.name.value_text().to_string();
                    if !d.dimensions.is_empty() {
                        let mut dims = Vec::new();
                        for dim in d.dimensions.iter() {
                            dims.push(self.eval_dim_range(dim, fscope));
                        }
                        frame.insert_array(nm, LocalConstArray::new(ew, es, dims));
                    } else {
                        if let Some(ts) = ts_opt {
                            fscope.var_typespecs.insert(nm.clone(), ts);
                        }
                        let v = if let Some(init) = &d.initializer {
                            if let Some(iv) = self.eval_const_bits(&init.expr, fscope, Some(frame), depth) {
                                iv.resize(ew, es)
                            } else {
                                ConstBits::zero(ew, es)
                            }
                        } else {
                            ConstBits::zero(ew, es)
                        };
                        frame.scalars.insert(nm, v);
                    }
                }
                0
            }
            SyntaxNode::PortDeclaration(_) => 0,
            SyntaxNode::ParameterDeclarationStatement(pds) => {
                if let SyntaxNode::ParameterDeclaration(pd) = pds.parameter.as_ref() {
                    for d in pd.declarators.nodes() {
                        if let Some(init) = &d.initializer {
                            let nm = d.name.value_text().to_string();
                            if let Some(sv) =
                                self.eval_const_string_with_frame(&init.expr, fscope, Some(frame))
                            {
                                frame.local_string_params.insert(nm, sv);
                            } else if let Some(bv) =
                                self.eval_const_bits(&init.expr, fscope, Some(frame), depth)
                            {
                                frame.local_params.insert(nm.clone(), bv.to_i64());
                                frame.local_wide_params.insert(nm, bv);
                                frame.param_cache.clear();
                            }
                        }
                    }
                }
                0
            }
            SyntaxNode::BlockStatement(blk) => {
                for sub in blk.items.iter() {
                    let fl = self.exec_const_stmt_bits(sub, fscope, frame, depth);
                    if frame.aborted || fl != 0 {
                        return fl;
                    }
                }
                0
            }
            SyntaxNode::ReturnStatement(rs) => {
                frame.return_val = if let Some(rv) = &rs.return_value {
                    self.eval_const_bits(rv, fscope, Some(frame), depth)
                } else {
                    frame.scalars.get(&frame.return_name).cloned()
                };
                1
            }
            SyntaxNode::JumpStatement(js) => {
                if js.break_or_continue.kind == TokenKind::BreakKeyword {
                    2
                } else {
                    3
                }
            }
            SyntaxNode::EmptyStatement(_) => 0,
            SyntaxNode::ExpressionStatement(es) => {
                if let SyntaxNode::InvocationExpression(inv) = es.expr.as_ref() {
                    if let SyntaxNode::SystemName(sn) = inv.left.as_ref() {
                        let sys = sn.system_identifier.value_text();
                        if matches!(sys, "$error" | "$fatal" | "$finish") {
                            frame.aborted = true;
                            return 1;
                        }
                        return 0;
                    }
                }
                self.exec_const_assign_bits(&es.expr, fscope, frame, depth);
                0
            }
            SyntaxNode::ConditionalStatement(cs) => {
                let Some(c0) = cs.predicate.conditions.nodes().next() else {
                    frame.aborted = true;
                    return 1;
                };
                let Some(cv) = self.eval_const_bits(&c0.expr, fscope, Some(frame), depth) else {
                    frame.aborted = true;
                    return 1;
                };
                if !cv.is_zero() {
                    self.exec_const_stmt_bits(&cs.statement, fscope, frame, depth)
                } else if let Some(ec) = &cs.else_clause {
                    self.exec_const_stmt_bits(&ec.clause, fscope, frame, depth)
                } else {
                    0
                }
            }
            SyntaxNode::CaseStatement(cs) => {
                let Some(sel) = self.eval_const_bits(&cs.expr, fscope, Some(frame), depth) else {
                    frame.aborted = true;
                    return 1;
                };
                let mut default_stmt: Option<&SyntaxNode> = None;
                for ci in cs.items.iter() {
                    match ci {
                        SyntaxNode::StandardCaseItem(sc) => {
                            for ce in sc.expressions.nodes() {
                                if let Some(cv) = self.eval_const_bits(ce, fscope, Some(frame), depth)
                                {
                                    if sel.eq_val(&cv) {
                                        return self.exec_const_stmt_bits(
                                            &sc.clause, fscope, frame, depth,
                                        );
                                    }
                                }
                            }
                        }
                        SyntaxNode::DefaultCaseItem(dc) => {
                            default_stmt = Some(dc.clause.as_ref());
                        }
                        _ => {}
                    }
                }
                if let Some(ds) = default_stmt {
                    return self.exec_const_stmt_bits(ds, fscope, frame, depth);
                }
                0
            }
            SyntaxNode::ForLoopStatement(fl) => {
                for init_n in fl.initializers.nodes() {
                    match init_n {
                        SyntaxNode::ForVariableDeclaration(fvd) => {
                            let (vw, vs) = fvd
                                .type_
                                .as_deref()
                                .map(|dt| self.resolve_type_width_const(dt, fscope))
                                .unwrap_or((32, true));
                            let v = fvd
                                .declarator
                                .initializer
                                .as_ref()
                                .and_then(|i| {
                                    self.eval_const_bits(&i.expr, fscope, Some(frame), depth)
                                })
                                .map(|b| b.resize(vw, vs))
                                .unwrap_or_else(|| ConstBits::zero(vw, vs));
                            frame
                                .scalars
                                .insert(fvd.declarator.name.value_text().to_string(), v);
                        }
                        other => self.exec_const_assign_bits(other, fscope, frame, depth),
                    }
                    if frame.aborted {
                        return 1;
                    }
                }
                while !frame.aborted && frame.steps < ConstEvalFrame::MAX_STEPS {
                    if let Some(stop) = &fl.stop_expr {
                        match self.eval_const_bits(stop, fscope, Some(frame), depth) {
                            Some(v) if !v.is_zero() => {}
                            Some(_) => break,
                            None => {
                                frame.aborted = true;
                                return 1;
                            }
                        }
                    }
                    let bf = self.exec_const_stmt_bits(&fl.statement, fscope, frame, depth);
                    if frame.aborted || bf == 1 {
                        return 1;
                    }
                    if bf == 2 {
                        break;
                    }
                    for st in fl.steps.nodes() {
                        self.exec_const_assign_bits(st, fscope, frame, depth);
                        if frame.aborted {
                            return 1;
                        }
                    }
                }
                0
            }
            SyntaxNode::LoopStatement(lp) => {
                if lp.repeat_or_while.kind == TokenKind::WhileKeyword {
                    while !frame.aborted && frame.steps < ConstEvalFrame::MAX_STEPS {
                        match self.eval_const_bits(&lp.expr, fscope, Some(frame), depth) {
                            Some(v) if !v.is_zero() => {}
                            Some(_) => break,
                            None => {
                                frame.aborted = true;
                                return 1;
                            }
                        }
                        let bf = self.exec_const_stmt_bits(&lp.statement, fscope, frame, depth);
                        if frame.aborted || bf == 1 {
                            return 1;
                        }
                        if bf == 2 {
                            break;
                        }
                    }
                } else {
                    let Some(cnt_b) = self.eval_const_bits(&lp.expr, fscope, Some(frame), depth) else {
                        frame.aborted = true;
                        return 1;
                    };
                    let cnt = cnt_b.to_i64();
                    for _ in 0..cnt {
                        if frame.aborted || frame.steps >= ConstEvalFrame::MAX_STEPS {
                            break;
                        }
                        let bf = self.exec_const_stmt_bits(&lp.statement, fscope, frame, depth);
                        if frame.aborted || bf == 1 {
                            return 1;
                        }
                        if bf == 2 {
                            break;
                        }
                    }
                }
                0
            }
            SyntaxNode::DoWhileStatement(dw) => {
                while !frame.aborted && frame.steps < ConstEvalFrame::MAX_STEPS {
                    let bf = self.exec_const_stmt_bits(&dw.statement, fscope, frame, depth);
                    if frame.aborted || bf == 1 {
                        return 1;
                    }
                    if bf == 2 {
                        break;
                    }
                    match self.eval_const_bits(&dw.expr, fscope, Some(frame), depth) {
                        Some(v) if !v.is_zero() => {}
                        Some(_) => break,
                        None => {
                            frame.aborted = true;
                            return 1;
                        }
                    }
                }
                0
            }
            _ => {
                frame.aborted = true;
                1
            }
        }
    }

    #[inline(always)]
    fn apply_compound_op(kind: SyntaxKind, lv: &ConstBits, rv: &ConstBits) -> Option<ConstBits> {
        let lw = lv.width();
        let ls = lv.is_signed();
        let nv = match kind {
            SyntaxKind::AssignmentExpression | SyntaxKind::NonblockingAssignmentExpression => {
                rv.resize(lw, ls)
            }
            SyntaxKind::AddAssignmentExpression => lv.add(rv).resize(lw, ls),
            SyntaxKind::SubtractAssignmentExpression => lv.sub(rv).resize(lw, ls),
            SyntaxKind::MultiplyAssignmentExpression => lv.mul(rv).resize(lw, ls),
            SyntaxKind::DivideAssignmentExpression => {
                if ls && rv.is_signed() {
                    let q = Self::safe_sdiv(lv.to_i64(), rv.to_i64()).unwrap_or(0);
                    ConstBits::from_i64(q, lw, true)
                } else {
                    let ud = rv.to_u64();
                    let q = if ud != 0 { lv.to_u64() / ud } else { 0 };
                    ConstBits::from_u64(q, lw, ls)
                }
            }
            SyntaxKind::ModAssignmentExpression => {
                if ls && rv.is_signed() {
                    let rem = Self::safe_smod(lv.to_i64(), rv.to_i64()).unwrap_or(0);
                    ConstBits::from_i64(rem, lw, true)
                } else {
                    let ud = rv.to_u64();
                    let rem = if ud != 0 { lv.to_u64() % ud } else { 0 };
                    ConstBits::from_u64(rem, lw, ls)
                }
            }
            SyntaxKind::AndAssignmentExpression => lv.bit_and(rv).resize(lw, ls),
            SyntaxKind::OrAssignmentExpression => lv.bit_or(rv).resize(lw, ls),
            SyntaxKind::XorAssignmentExpression => lv.bit_xor(rv).resize(lw, ls),
            SyntaxKind::LogicalLeftShiftAssignmentExpression
            | SyntaxKind::ArithmeticLeftShiftAssignmentExpression => {
                lv.shl(rv.to_u64().min(65536) as u32)
            }
            SyntaxKind::LogicalRightShiftAssignmentExpression => {
                lv.lshr(rv.to_u64().min(65536) as u32)
            }
            SyntaxKind::ArithmeticRightShiftAssignmentExpression => {
                lv.ashr(rv.to_u64().min(65536) as u32)
            }
            _ => return None,
        };
        Some(nv)
    }

    fn exec_const_assign_bits(
        &mut self,
        e: &SyntaxNode,
        fscope: &ScopeContext,
        frame: &mut ConstEvalFrame,
        depth: usize,
    ) {
        match e {
            SyntaxNode::PostfixUnaryExpression(pu) => {
                if let SyntaxNode::IdentifierName(id) = pu.operand.as_ref() {
                    let nm = id.identifier.value_text();
                    let one = ConstBits::from_u64(1, 32, true);
                    if let Some(slot) = frame.scalars.get_mut(nm) {
                        let o = ConstBits::from_u64(1, slot.width(), slot.is_signed());
                        *slot = if pu.kind == SyntaxKind::PostincrementExpression {
                            slot.add(&o)
                        } else {
                            slot.sub(&o)
                        };
                    } else {
                        let cur = ConstBits::zero(32, true);
                        let nv = if pu.kind == SyntaxKind::PostincrementExpression {
                            cur.add(&one)
                        } else {
                            cur.sub(&one)
                        };
                        frame.scalars.insert(nm.to_string(), nv);
                    }
                }
            }
            SyntaxNode::PrefixUnaryExpression(pu)
                if matches!(
                    pu.kind,
                    SyntaxKind::UnaryPreincrementExpression
                        | SyntaxKind::UnaryPredecrementExpression
                ) =>
            {
                if let SyntaxNode::IdentifierName(id) = pu.operand.as_ref() {
                    let nm = id.identifier.value_text();
                    let one = ConstBits::from_u64(1, 32, true);
                    if let Some(slot) = frame.scalars.get_mut(nm) {
                        let o = ConstBits::from_u64(1, slot.width(), slot.is_signed());
                        *slot = if pu.kind == SyntaxKind::UnaryPreincrementExpression {
                            slot.add(&o)
                        } else {
                            slot.sub(&o)
                        };
                    } else {
                        let cur = ConstBits::zero(32, true);
                        let nv = if pu.kind == SyntaxKind::UnaryPreincrementExpression {
                            cur.add(&one)
                        } else {
                            cur.sub(&one)
                        };
                        frame.scalars.insert(nm.to_string(), nv);
                    }
                }
            }
            SyntaxNode::BinaryExpression(bin) => {
                let Some(rv) = self.eval_const_bits(&bin.right, fscope, Some(frame), depth) else {
                    frame.aborted = true;
                    return;
                };
                match bin.left.as_ref() {
                    SyntaxNode::IdentifierName(id) => {
                        let nm = id.identifier.value_text();
                        if let Some(slot) = frame.scalars.get_mut(nm) {
                            if let Some(nv) = Self::apply_compound_op(bin.kind, slot, &rv) {
                                *slot = nv;
                            } else {
                                frame.aborted = true;
                            }
                        } else {
                            let lv = ConstBits::zero(32, true);
                            if let Some(nv) = Self::apply_compound_op(bin.kind, &lv, &rv) {
                                frame.scalars.insert(nm.to_string(), nv);
                            } else {
                                frame.aborted = true;
                            }
                        }
                    }
                    SyntaxNode::IdentifierSelectName(isn) => {
                        if isn.selectors.len() == 1 {
                            if let Some(s0) = isn.selectors.iter().next() {
                                if let Some(SyntaxNode::BitSelect(bs0)) = s0.selector.as_deref() {
                                    let bname = isn.identifier.value_text();
                                    if let Some(ai) = frame
                                        .find_array(bname)
                                        .filter(|&ai| frame.arrays[ai].dims.len() == 1)
                                    {
                                        let Some(iv) = self.eval_const_bits(
                                            &bs0.expr,
                                            fscope,
                                            Some(frame),
                                            depth,
                                        ) else {
                                            frame.aborted = true;
                                            return;
                                        };
                                        let arr = &mut frame.arrays[ai];
                                        if let Some(fi) = arr.flat_index_1d(iv.to_i64()) {
                                            let elem = &mut arr.elems[fi];
                                            if let Some(nv) =
                                                Self::apply_compound_op(bin.kind, elem, &rv)
                                            {
                                                *elem = nv;
                                            } else {
                                                frame.aborted = true;
                                            }
                                        }
                                        return;
                                    }
                                }
                            }
                        }
                        let mut stk: [Option<&ElementSelectSyntax>; 8] = [None; 8];
                        let mut n = 0usize;
                        let mut overflow: Option<Vec<&ElementSelectSyntax>> = None;
                        for s in isn.selectors.iter() {
                            if let Some(ref mut v) = overflow {
                                v.push(s);
                            } else if n < 8 {
                                stk[n] = Some(s);
                                n += 1;
                            } else {
                                let mut v = Vec::with_capacity(16);
                                for x in stk.iter().flatten() {
                                    v.push(*x);
                                }
                                v.push(s);
                                overflow = Some(v);
                            }
                        }
                        if let Some(v) = overflow {
                            self.exec_select_assign_bits(
                                isn.identifier.value_text(),
                                &v,
                                bin.kind,
                                &rv,
                                fscope,
                                frame,
                                depth,
                            );
                        } else if n > 0 {
                            let mut refs: [&ElementSelectSyntax; 8] = [stk[0].unwrap(); 8];
                            for i in 1..n {
                                refs[i] = stk[i].unwrap();
                            }
                            self.exec_select_assign_bits(
                                isn.identifier.value_text(),
                                &refs[..n],
                                bin.kind,
                                &rv,
                                fscope,
                                frame,
                                depth,
                            );
                        } else {
                            frame.aborted = true;
                        }
                    }
                    SyntaxNode::ElementSelectExpression(es0) => {
                        if let (
                            SyntaxNode::IdentifierName(id0),
                            Some(SyntaxNode::BitSelect(bs0)),
                        ) = (es0.left.as_ref(), es0.select.selector.as_deref())
                        {
                            let bname = id0.identifier.value_text();
                            if let Some(ai) = frame
                                .find_array(bname)
                                .filter(|&ai| frame.arrays[ai].dims.len() == 1)
                            {
                                let Some(iv) =
                                    self.eval_const_bits(&bs0.expr, fscope, Some(frame), depth)
                                else {
                                    frame.aborted = true;
                                    return;
                                };
                                let arr = &mut frame.arrays[ai];
                                if let Some(fi) = arr.flat_index_1d(iv.to_i64()) {
                                    let elem = &mut arr.elems[fi];
                                    if let Some(nv) = Self::apply_compound_op(bin.kind, elem, &rv) {
                                        *elem = nv;
                                    } else {
                                        frame.aborted = true;
                                    }
                                }
                                return;
                            }
                        }
                        let mut stk: [Option<&ElementSelectSyntax>; 8] = [None; 8];
                        let mut n = 0usize;
                        let mut overflow: Option<Vec<&ElementSelectSyntax>> = None;
                        let mut cur = bin.left.as_ref();
                        while let SyntaxNode::ElementSelectExpression(es) = cur {
                            let s = es.select.as_ref();
                            if let Some(ref mut v) = overflow {
                                v.push(s);
                            } else if n < 8 {
                                stk[n] = Some(s);
                                n += 1;
                            } else {
                                let mut v = Vec::with_capacity(16);
                                for x in stk.iter().flatten() {
                                    v.push(*x);
                                }
                                v.push(s);
                                overflow = Some(v);
                            }
                            cur = es.left.as_ref();
                        }
                        if let SyntaxNode::IdentifierName(id) = cur {
                            if let Some(mut v) = overflow {
                                v.reverse();
                                self.exec_select_assign_bits(
                                    id.identifier.value_text(),
                                    &v,
                                    bin.kind,
                                    &rv,
                                    fscope,
                                    frame,
                                    depth,
                                );
                            } else if n > 0 {
                                let mut refs: [&ElementSelectSyntax; 8] = [stk[0].unwrap(); 8];
                                for i in 0..n {
                                    refs[i] = stk[n - 1 - i].unwrap();
                                }
                                self.exec_select_assign_bits(
                                    id.identifier.value_text(),
                                    &refs[..n],
                                    bin.kind,
                                    &rv,
                                    fscope,
                                    frame,
                                    depth,
                                );
                            } else {
                                self.exec_const_struct_assign(bin.left.as_ref(), bin.kind, &rv, fscope, frame, depth);
                            }
                        } else {
                            self.exec_const_struct_assign(bin.left.as_ref(), bin.kind, &rv, fscope, frame, depth);
                        }
                    }
                    SyntaxNode::MemberAccessExpression(_) => {
                        self.exec_const_struct_assign(bin.left.as_ref(), bin.kind, &rv, fscope, frame, depth);
                    }
                    _ => {
                        frame.aborted = true;
                    }
                }
            }
            _ => {}
        }
    }

    fn resolve_const_struct_lhs(
        &mut self,
        expr: &SyntaxNode,
        fscope: &ScopeContext,
        frame: &mut ConstEvalFrame,
        depth: usize,
    ) -> Option<(String, u32, u32, bool, Option<UhdmNodeId>)> {
        match expr {
            SyntaxNode::ParenthesizedExpression(pe) => {
                self.resolve_const_struct_lhs(&pe.expression, fscope, frame, depth)
            }
            SyntaxNode::IdentifierName(id) => {
                let nm = id.identifier.value_text();
                let sc = frame.scalars.get(nm)?;
                let w = sc.width();
                let s = sc.is_signed();
                let ts = fscope.lookup_var_typespec(nm);
                Some((nm.to_string(), 0, w, s, ts))
            }
            SyntaxNode::MemberAccessExpression(ma) => {
                let (bname, blo, _, _, bts_opt) =
                    self.resolve_const_struct_lhs(&ma.left, fscope, frame, depth)?;
                let ts_id = bts_opt.and_then(|t| {
                    self.unwrap_to_struct_typespec(t)
                        .or_else(|| self.elem_struct_ts_by_ts.get(&t).copied())
                })?;
                let (hi, lo, mts) = self.find_struct_member_range(ts_id, ma.name.value_text())?;
                let mw = hi.checked_sub(lo)? + 1;
                let ms = mts
                    .map(|t| self.db.node(t).get_bool_field("VpiSigned"))
                    .unwrap_or(false);
                Some((bname, blo + lo, mw, ms, mts))
            }
            SyntaxNode::ElementSelectExpression(ese) => {
                let (bname, blo, bw, _bs, bts_opt) =
                    self.resolve_const_struct_lhs(&ese.left, fscope, frame, depth)?;
                let sel = ese.select.selector.as_deref()?;
                match sel {
                    SyntaxNode::BitSelect(bs) => {
                        let iv = self
                            .eval_const_bits(&bs.expr, fscope, Some(frame), depth)?
                            .to_i64();
                        if let Some(bts) = bts_opt {
                            if let Some(pdims) = self.packed_dims_by_ts.get(&bts).filter(|d| !d.is_empty())
                            {
                                let (dl, dr) = pdims[0];
                                let mut elem_w = 1u32;
                                if pdims.len() > 1 {
                                    let mut w = 1i64;
                                    for &(l, r) in &pdims[1..] {
                                        w *= (l - r).abs() + 1;
                                    }
                                    elem_w = (w.max(1)) as u32;
                                } else if let Some(elem_ts) = self.elem_struct_ts_by_ts.get(&bts) {
                                    elem_w = (self.typespec_width(*elem_ts).max(1)) as u32;
                                }
                                let off = if dl >= dr { iv - dr } else { dr - iv };
                                let count = ((dl - dr).abs() + 1).max(1);
                                if off < 0 || off >= count {
                                    return None;
                                }
                                let lo_off = (off as u32) * elem_w;
                                let next_ts = self.elem_struct_ts_by_ts.get(&bts).copied();
                                return Some((bname, blo + lo_off, elem_w, false, next_ts));
                            }
                        }
                        if iv < 0 || (iv as u32) >= bw {
                            return None;
                        }
                        Some((bname, blo + (iv as u32), 1, false, None))
                    }
                    SyntaxNode::RangeSelect(rs) => {
                        let lv = self
                            .eval_const_bits(&rs.left, fscope, Some(frame), depth)?
                            .to_i64();
                        let rv_r = self
                            .eval_const_bits(&rs.right, fscope, Some(frame), depth)?
                            .to_i64();
                        let (hi, lo) = match rs.kind {
                            SyntaxKind::SimpleRangeSelect => (lv.max(rv_r), lv.min(rv_r)),
                            SyntaxKind::AscendingRangeSelect => (lv + rv_r - 1, lv),
                            _ => (lv, lv - rv_r + 1),
                        };
                        if lo < 0 || hi < lo || (hi as u32) >= bw {
                            return None;
                        }
                        Some((
                            bname,
                            blo + (lo as u32),
                            ((hi - lo + 1) as u32).max(1),
                            false,
                            None,
                        ))
                    }
                    _ => None,
                }
            }
            _ => None,
        }
    }

    fn exec_const_struct_assign(
        &mut self,
        lhs: &SyntaxNode,
        op_kind: SyntaxKind,
        rv: &ConstBits,
        fscope: &ScopeContext,
        frame: &mut ConstEvalFrame,
        depth: usize,
    ) {
        if let Some((bname, lo, mw, ms, _)) =
            self.resolve_const_struct_lhs(lhs, fscope, frame, depth)
        {
            if let Some(cur_full) = frame.scalars.get(&bname).copied() {
                let hi = lo + mw.saturating_sub(1);
                let cur_slice = cur_full.slice(hi as i64, lo as i64).resize(mw, ms);
                if let Some(nv) = Self::apply_compound_op(op_kind, &cur_slice, rv) {
                    let nv_sized = nv.resize(mw, ms);
                    let target = frame.scalars.get_mut(&bname).unwrap();
                    target.set_slice(hi as i64, lo as i64, &nv_sized);
                    return;
                }
            }
        }
        frame.aborted = true;
    }

    #[allow(clippy::too_many_arguments)]
    fn exec_select_assign_bits(
        &mut self,
        base_name: &str,
        sels: &[&ElementSelectSyntax],
        op_kind: SyntaxKind,
        rv: &ConstBits,
        fscope: &ScopeContext,
        frame: &mut ConstEvalFrame,
        depth: usize,
    ) {
        if let Some(ai) = frame.find_array(base_name) {
            let ndims = frame.arrays[ai].dims.len();
            if sels.len() < ndims {
                frame.aborted = true;
                return;
            }
            let mut idx_stk = [0i64; 8];
            let mut idx_vec: Option<Vec<i64>> = (ndims > 8).then(|| Vec::with_capacity(ndims));
            for (i, s) in sels[..ndims].iter().enumerate() {
                let Some(SyntaxNode::BitSelect(bs)) = s.selector.as_deref() else {
                    frame.aborted = true;
                    return;
                };
                let Some(iv) = self.eval_const_bits(&bs.expr, fscope, Some(frame), depth) else {
                    frame.aborted = true;
                    return;
                };
                if let Some(ref mut v) = idx_vec {
                    v.push(iv.to_i64());
                } else {
                    idx_stk[i] = iv.to_i64();
                }
            }
            let idx_slice: &[i64] = match idx_vec.as_deref() {
                Some(v) => v,
                None => &idx_stk[..ndims],
            };
            let Some(fi) = frame.arrays[ai].flat_index(idx_slice) else {
                return;
            };
            if sels.len() == ndims {
                let elem = &mut frame.arrays[ai].elems[fi];
                if let Some(nv) = Self::apply_compound_op(op_kind, elem, rv) {
                    *elem = nv;
                } else {
                    frame.aborted = true;
                }
                return;
            }
            if sels.len() == ndims + 1 {
                let Some(sel) = sels[ndims].selector.as_deref() else {
                    frame.aborted = true;
                    return;
                };
                match sel {
                    SyntaxNode::BitSelect(bs) => {
                        let Some(bidx) = self.eval_const_bits(&bs.expr, fscope, Some(frame), depth)
                        else {
                            frame.aborted = true;
                            return;
                        };
                        let bi = bidx.to_i64();
                        let elem = &mut frame.arrays[ai].elems[fi];
                        if bi >= 0 && (bi as u32) < elem.width() {
                            let cur_b = ConstBits::from_u64(u64::from(elem.get_bit(bi as u32)), 1, false);
                            if let Some(nv) = Self::apply_compound_op(op_kind, &cur_b, rv) {
                                elem.set_bit(bi as u32, nv.get_bit(0));
                            }
                        }
                    }
                    SyntaxNode::RangeSelect(rs) => {
                        let (Some(lv), Some(rv_r)) = (
                            self.eval_const_bits(&rs.left, fscope, Some(frame), depth),
                            self.eval_const_bits(&rs.right, fscope, Some(frame), depth),
                        ) else {
                            frame.aborted = true;
                            return;
                        };
                        let l = lv.to_i64();
                        let r = rv_r.to_i64();
                        let (hi, lo) = match rs.kind {
                            SyntaxKind::SimpleRangeSelect => (l.max(r), l.min(r)),
                            SyntaxKind::AscendingRangeSelect => (l + r - 1, l),
                            _ => (l, l - r + 1),
                        };
                        let elem = &mut frame.arrays[ai].elems[fi];
                        let cur_s = elem.slice(hi, lo);
                        if let Some(nv) = Self::apply_compound_op(op_kind, &cur_s, rv) {
                            elem.set_slice(hi, lo, &nv);
                        }
                    }
                    _ => frame.aborted = true,
                }
                return;
            }
            frame.aborted = true;
            return;
        }

        if frame.scalars.contains_key(base_name) && sels.len() == 1 {
            let Some(sel) = sels[0].selector.as_deref() else {
                frame.aborted = true;
                return;
            };
            match sel {
                SyntaxNode::BitSelect(bs) => {
                    let Some(bidx) = self.eval_const_bits(&bs.expr, fscope, Some(frame), depth)
                    else {
                        frame.aborted = true;
                        return;
                    };
                    let bi = bidx.to_i64();
                    let target = frame.scalars.get_mut(base_name).unwrap();
                    if bi >= 0 && (bi as u32) < target.width() {
                        let cur_b =
                            ConstBits::from_u64(u64::from(target.get_bit(bi as u32)), 1, false);
                        if let Some(nv) = Self::apply_compound_op(op_kind, &cur_b, rv) {
                            target.set_bit(bi as u32, nv.get_bit(0));
                        }
                    }
                }
                SyntaxNode::RangeSelect(rs) => {
                    let (Some(lv), Some(rv_r)) = (
                        self.eval_const_bits(&rs.left, fscope, Some(frame), depth),
                        self.eval_const_bits(&rs.right, fscope, Some(frame), depth),
                    ) else {
                        frame.aborted = true;
                        return;
                    };
                    let l = lv.to_i64();
                    let r = rv_r.to_i64();
                    let (hi, lo) = match rs.kind {
                        SyntaxKind::SimpleRangeSelect => (l.max(r), l.min(r)),
                        SyntaxKind::AscendingRangeSelect => (l + r - 1, l),
                        _ => (l, l - r + 1),
                    };
                    let target = frame.scalars.get_mut(base_name).unwrap();
                    let cur_s = target.slice(hi, lo);
                    if let Some(nv) = Self::apply_compound_op(op_kind, &cur_s, rv) {
                        target.set_slice(hi, lo, &nv);
                    }
                }
                _ => frame.aborted = true,
            }
            return;
        }

        frame.aborted = true;
    }

    fn eval_const_func(
        &mut self,
        fd: &FunctionDeclarationSyntax,
        args: &[i64],
        outer_scope: &ScopeContext,
        depth: usize,
    ) -> Option<i64> {
        let bargs: Vec<ConstBits> = args
            .iter()
            .map(|&v| ConstBits::from_i64(v, 32, true))
            .collect();
        self.eval_const_func_bits(fd, &bargs, outer_scope, depth)
            .map(|b| b.to_i64())
    }

    fn typespec_width(&self, ts_id: UhdmNodeId) -> i64 {
        let ts = self.db.node(ts_id);
        match ts.object_type() {
            UhdmObjectType::IntTypespec | UhdmObjectType::IntegerTypespec => 32,
            UhdmObjectType::ByteTypespec => 8,
            UhdmObjectType::ShortIntTypespec => 16,
            UhdmObjectType::LongIntTypespec | UhdmObjectType::TimeTypespec => 64,
            UhdmObjectType::LogicTypespec | UhdmObjectType::BitTypespec => {
                let ranges = ts.get_list_field("Ranges");
                if ranges.is_empty() {
                    return 1;
                }
                let mut total = 1i64;
                for &r_id in ranges {
                    let r = self.db.node(r_id);
                    let l = r
                        .get_ref_field("Left_expr")
                        .and_then(|c| self.const_int_value(c))
                        .unwrap_or(0);
                    let ri = r
                        .get_ref_field("Right_expr")
                        .and_then(|c| self.const_int_value(c))
                        .unwrap_or(0);
                    total *= (l - ri).abs() + 1;
                }
                total
            }
            UhdmObjectType::StructTypespec => {
                let mut sum = 0i64;
                for &m_id in ts.get_list_field("Members") {
                    if let Some(mts) = self.db.node(m_id).get_ref_field("Typespec") {
                        sum += self.typespec_width(mts);
                    }
                }
                sum.max(1)
            }
            UhdmObjectType::UnionTypespec => {
                let mut mx = 1i64;
                for &m_id in ts.get_list_field("Members") {
                    if let Some(mts) = self.db.node(m_id).get_ref_field("Typespec") {
                        mx = mx.max(self.typespec_width(mts));
                    }
                }
                mx
            }
            UhdmObjectType::EnumTypespec => ts
                .get_ref_field("Base_typespec")
                .map(|b| self.typespec_width(b))
                .unwrap_or(32),
            UhdmObjectType::PackedArrayTypespec => {
                let mut w = ts
                    .get_ref_field("Elem_typespec")
                    .map(|e| self.typespec_width(e))
                    .unwrap_or(1);
                for &r_id in ts.get_list_field("Ranges") {
                    let r = self.db.node(r_id);
                    let l = r
                        .get_ref_field("Left_expr")
                        .and_then(|c| self.const_int_value(c))
                        .unwrap_or(0);
                    let ri = r
                        .get_ref_field("Right_expr")
                        .and_then(|c| self.const_int_value(c))
                        .unwrap_or(0);
                    w *= (l - ri).abs() + 1;
                }
                w
            }
            _ => 1,
        }
    }

    fn const_int_value(&self, c_id: UhdmNodeId) -> Option<i64> {
        let s = self.db.node(c_id).get_string_field("VpiValue")?;
        let body = s.split_once(':').map(|(_, r)| r).unwrap_or(s);
        body.parse::<i64>().ok()
    }

    fn make_int_const(&mut self, value: i64, size: i32) -> UhdmNodeId {
        let c = self.db.create(UhdmObjectType::Constant);
        let n = self.db.node_mut(c);
        n.set_int("VpiConstType", VPI_INT_CONST as i64);
        n.set_string("VpiValue", format!("INT:{value}"));
        n.set_string("VpiDecompile", value.to_string());
        n.set_int("VpiSize", size as i64);
        c
    }

    fn make_uint_const(&mut self, value: i64, size: i32) -> UhdmNodeId {
        let c = self.db.create(UhdmObjectType::Constant);
        let n = self.db.node_mut(c);
        if value < 0 {
            n.set_int("VpiConstType", VPI_INT_CONST as i64);
            n.set_string("VpiValue", format!("INT:{value}"));
        } else {
            n.set_int("VpiConstType", 9 /* vpiUIntConst */);
            n.set_string("VpiValue", format!("UINT:{value}"));
        }
        n.set_string("VpiDecompile", value.to_string());
        n.set_int("VpiSize", size as i64);
        c
    }

    fn get_signed_const_ts(&mut self) -> UhdmNodeId {
        if let Some(ts) = self.signed_const_ts {
            return ts;
        }
        let ts = self.db.create(UhdmObjectType::LogicTypespec);
        self.db.node_mut(ts).set_bool("VpiSigned", true);
        self.signed_const_ts = Some(ts);
        ts
    }

    fn get_unsigned_const_ts(&mut self) -> UhdmNodeId {
        if let Some(ts) = self.unsigned_const_ts {
            return ts;
        }
        let ts = self.db.create(UhdmObjectType::LogicTypespec);
        self.db.node_mut(ts).set_bool("VpiSigned", false);
        self.unsigned_const_ts = Some(ts);
        ts
    }

    fn make_bits_const(&mut self, bits: &ConstBits) -> UhdmNodeId {
        let signed_ts = if bits.is_signed() {
            Some(self.get_signed_const_ts())
        } else {
            None
        };
        let c = self.db.create(UhdmObjectType::Constant);
        let n = self.db.node_mut(c);
        let w = bits.width();
        n.set_int("VpiSize", w as i64);
        if let Some(ts) = signed_ts {
            n.set_ref("Typespec", ts);
        }
        if w <= 32 && bits.is_signed() {
            let v = bits.to_i64();
            n.set_int("VpiConstType", VPI_INT_CONST as i64);
            n.set_string("VpiValue", format!("INT:{v}"));
            n.set_string("VpiDecompile", v.to_string());
        } else {
            let hex = bits.to_hex_string();
            n.set_int("VpiConstType", VPI_HEX_CONST as i64);
            n.set_string("VpiValue", format!("HEX:{hex}"));
            n.set_string("VpiDecompile", format!("{w}'h{hex}"));
        }
        c
    }

    fn make_range(&mut self, left: i64, right: i64, parent: Option<UhdmNodeId>) -> UhdmNodeId {
        let r = self.db.create(UhdmObjectType::Range);
        let lc = self.make_int_const(left, 32);
        let rc = self.make_int_const(right, 32);
        self.db.node_mut(lc).parent = Some(r);
        self.db.node_mut(rc).parent = Some(r);
        let rn = self.db.node_mut(r);
        rn.parent = parent;
        rn.set_ref("Left_expr", lc);
        rn.set_ref("Right_expr", rc);
        r
    }

    fn eval_dim_range(&mut self, dim: &VariableDimensionSyntax, scope: &ScopeContext) -> (i64, i64) {
        self.resolved_axis(dim,scope).unwrap_or((0,0))
    }

    // A fallback dimension cannot be used to authorize a selected write.
    fn resolved_axis(&mut self, dim: &VariableDimensionSyntax, scope: &ScopeContext) -> Option<(i64,i64)> {
        let spec = dim.specifier.as_ref()?;
        let inner = match spec.as_ref() {
            SyntaxNode::RangeDimensionSpecifier(rds) => rds.selector.as_ref(),
            other => other,
        };
        match inner {
            SyntaxNode::RangeSelect(rs) => {
                Some((self.eval_const(&rs.left,scope)?,self.eval_const(&rs.right,scope)?))
            }
            SyntaxNode::BitSelect(bs) => {
                let sz = self.eval_const(&bs.expr,scope)?;
                (sz>0).then(|| (0,sz-1))
            }
            _ => None,
        }
    }

    fn lower_typespec(
        &mut self,
        dt: Option<&SyntaxNode>,
        scope: &mut ScopeContext,
        parent: Option<UhdmNodeId>,
        sm: &SourceManager,
        type_name: &str,
    ) -> UhdmNodeId {
        let Some(dt) = dt else {
            let ts = self.db.create(UhdmObjectType::LogicTypespec);
            self.db.node_mut(ts).parent = parent;
            return ts;
        };

        match dt {
            SyntaxNode::IntegerType(it) => match it.kind {
                SyntaxKind::LogicType | SyntaxKind::RegType | SyntaxKind::BitType => {
                    let obj = if it.kind == SyntaxKind::BitType {
                        UhdmObjectType::BitTypespec
                    } else {
                        UhdmObjectType::LogicTypespec
                    };
                    let ts = self.db.create(obj);
                    self.set_loc(ts, dt, sm);
                    self.db.node_mut(ts).parent = parent;
                    if !type_name.is_empty() {
                        self.db.node_mut(ts).set_string("VpiName", type_name);
                    }
                    if it.signing.kind == TokenKind::SignedKeyword {
                        self.db.node_mut(ts).set_bool("VpiSigned", true);
                    }
                    let mut dims: Vec<(i64, i64)> = Vec::new();
                    for d in it.dimensions.iter() {
                        dims.push(self.eval_dim_range(d, scope));
                    }
                    if dims.len() == 1 {
                        let (l, r) = dims[0];
                        let rng = self.make_range(l, r, Some(ts));
                        self.db.node_mut(ts).add_list_ref("Ranges", rng);
                    } else if dims.len() >= 2 {
                        // Serialize axes in declaration order, preserving their orientation.
                        for &(l, r) in &dims {
                            let rng = self.make_range(l, r, Some(ts));
                            self.db.node_mut(ts).add_list_ref("Ranges", rng);
                        }
                        self.packed_dims_by_ts.insert(ts, dims);
                    }
                    ts
                }
                _ => {
                    let (obj, signed_default) = match it.kind {
                        SyntaxKind::ByteType => (UhdmObjectType::ByteTypespec, true),
                        SyntaxKind::ShortIntType => (UhdmObjectType::ShortIntTypespec, true),
                        SyntaxKind::LongIntType => (UhdmObjectType::LongIntTypespec, true),
                        SyntaxKind::IntegerType => (UhdmObjectType::IntegerTypespec, true),
                        SyntaxKind::TimeType => (UhdmObjectType::TimeTypespec, false),
                        _ => (UhdmObjectType::IntTypespec, true),
                    };
                    let ts = self.db.create(obj);
                    self.set_loc(ts, dt, sm);
                    self.db.node_mut(ts).parent = parent;
                    if !type_name.is_empty() {
                        self.db.node_mut(ts).set_string("VpiName", type_name);
                    }
                    let is_signed = if it.signing.kind == TokenKind::UnsignedKeyword {
                        false
                    } else if it.signing.kind == TokenKind::SignedKeyword {
                        true
                    } else {
                        signed_default
                    };
                    self.db.node_mut(ts).set_bool("VpiSigned", is_signed);
                    ts
                }
            },
            SyntaxNode::ImplicitType(imp) => {
                let ts = self.db.create(UhdmObjectType::LogicTypespec);
                self.set_loc(ts, dt, sm);
                self.db.node_mut(ts).parent = parent;
                if imp.signing.kind == TokenKind::SignedKeyword {
                    self.db.node_mut(ts).set_bool("VpiSigned", true);
                }
                let mut dims: Vec<(i64, i64)> = Vec::new();
                for d in imp.dimensions.iter() {
                    dims.push(self.eval_dim_range(d, scope));
                }
                if dims.len() == 1 {
                    let (l, r) = dims[0];
                    let rng = self.make_range(l, r, Some(ts));
                    self.db.node_mut(ts).add_list_ref("Ranges", rng);
                } else if dims.len() >= 2 {
                    // Serialize axes in declaration order, preserving their orientation.
                    for &(l, r) in &dims {
                        let rng = self.make_range(l, r, Some(ts));
                        self.db.node_mut(ts).add_list_ref("Ranges", rng);
                    }
                    self.packed_dims_by_ts.insert(ts, dims);
                }
                ts
            }
            SyntaxNode::NamedType(nt) => {
                let mut found: Option<UhdmNodeId> = None;
                let mut extra_dims: Vec<(i64, i64)> = Vec::new();
                match nt.name.as_ref() {
                    SyntaxNode::IdentifierName(id) => {
                        let nm = id.identifier.value_text();
                        found = scope
                            .lookup_typedef(nm)
                            .or_else(|| self.top_typedefs.get(nm).copied());
                    }
                    SyntaxNode::IdentifierSelectName(isn) => {
                        let nm = isn.identifier.value_text();
                        found = scope
                            .lookup_typedef(nm)
                            .or_else(|| self.top_typedefs.get(nm).copied());
                        for sel in isn.selectors.iter() {
                            if let Some(snode) = &sel.selector {
                                match snode.as_ref() {
                                    SyntaxNode::RangeSelect(rs) => {
                                        let l = self.eval_const(&rs.left, scope).unwrap_or(0);
                                        let r = self.eval_const(&rs.right, scope).unwrap_or(0);
                                        extra_dims.push((l, r));
                                    }
                                    SyntaxNode::BitSelect(bs) => {
                                        let sz = self.eval_const(&bs.expr, scope).unwrap_or(1);
                                        extra_dims.push((0, (sz - 1).max(0)));
                                    }
                                    _ => {}
                                }
                            }
                        }
                    }
                    SyntaxNode::ScopedName(sn) => {
                        if let SyntaxNode::IdentifierName(p) = sn.left.as_ref() {
                            let pn = p.identifier.value_text();
                            let sname = match sn.right.as_ref() {
                                SyntaxNode::IdentifierName(s) => Some(s.identifier.value_text()),
                                SyntaxNode::IdentifierSelectName(isn) => {
                                    for sel in isn.selectors.iter() {
                                        if let Some(snode) = &sel.selector {
                                            match snode.as_ref() {
                                                SyntaxNode::RangeSelect(rs) => {
                                                    let l = self
                                                        .eval_const(&rs.left, scope)
                                                        .unwrap_or(0);
                                                    let r = self
                                                        .eval_const(&rs.right, scope)
                                                        .unwrap_or(0);
                                                    extra_dims.push((l, r));
                                                }
                                                SyntaxNode::BitSelect(bs) => {
                                                    let sz = self
                                                        .eval_const(&bs.expr, scope)
                                                        .unwrap_or(1);
                                                    extra_dims.push((0, (sz - 1).max(0)));
                                                }
                                                _ => {}
                                            }
                                        }
                                    }
                                    Some(isn.identifier.value_text())
                                }
                                _ => None,
                            };
                            if let Some(sname) = sname {
                                // The export cache is only complete after the body.
                                // Looking up P::T within P must not re-enter elaboration.
                                if let Some(package) = parent.filter(|&id| {
                                    let node = self.db.node(id);
                                    node.object_type() == UhdmObjectType::Package
                                        && node.get_string_field("VpiName") == Some(pn)
                                }) {
                                    found = scope.typedefs.get(sname).copied();
                                    if found.is_none() {
                                        let node = self.db.node(package);
                                        let message = format!("VFE_PACKAGE_TYPE {}:{} unknown package type {pn}::{sname}",
                                                              node.file, node.line_no);
                                        self.db.add_elaboration_error(message);
                                    }
                                } else {
                                    if !self.pkg_typedefs.contains_key(pn) && self.packages.contains_key(pn) {
                                        let mut tmp = ScopeContext::default();
                                        self.import_package_into(pn, "*", &mut tmp);
                                    }
                                    found = self.pkg_typedefs.get(pn).and_then(|m| m.get(sname)).copied();
                                }
                            }
                        }
                    }
                    _ => {}
                }
                if let Some(id) = found {
                    if extra_dims.is_empty() {
                        return id;
                    }
                    let base_w = self.typespec_width(id).max(1);
                    let mut all_dims = extra_dims;
                    if let Some(base_dims) = self.packed_dims_by_ts.get(&id).cloned() {
                        all_dims.extend(base_dims);
                    } else if !self.db.node(id).get_list_field("Ranges").is_empty() {
                        all_dims.push(self.typespec_bounds(id));
                    } else if base_w > 1 {
                        all_dims.push((base_w - 1, 0));
                    }
                    let ts = self.db.create(UhdmObjectType::LogicTypespec);
                    self.set_loc(ts, dt, sm);
                    self.db.node_mut(ts).parent = parent;
                    for &(l, r) in &all_dims {
                        let rng = self.make_range(l, r, Some(ts));
                        self.db.node_mut(ts).add_list_ref("Ranges", rng);
                    }
                    if all_dims.len() >= 2 {
                        self.packed_dims_by_ts.insert(ts, all_dims);
                    }
                    if let Some(sts) = self
                        .unwrap_to_struct_typespec(id)
                        .or_else(|| self.elem_struct_ts_by_ts.get(&id).copied())
                    {
                        self.elem_struct_ts_by_ts.insert(ts, sts);
                    }
                    return ts;
                }
                let ts = self.db.create(UhdmObjectType::LogicTypespec);
                self.set_loc(ts, dt, sm);
                self.db.node_mut(ts).parent = parent;
                ts
            }
            SyntaxNode::StructUnionType(su) => {
                let is_union = su.kind == SyntaxKind::UnionType;
                let ts = self.db.create(if is_union {
                    UhdmObjectType::UnionTypespec
                } else {
                    UhdmObjectType::StructTypespec
                });
                self.set_loc(ts, dt, sm);
                self.db.node_mut(ts).parent = parent;
                if !type_name.is_empty() {
                    self.db.node_mut(ts).set_string("VpiName", type_name);
                }
                if su.packed.kind == TokenKind::PackedKeyword {
                    self.db.node_mut(ts).set_bool("VpiPacked", true);
                }
                if su.signing.kind == TokenKind::SignedKeyword {
                    self.db.node_mut(ts).set_bool("VpiSigned", true);
                }
                let mut mmap = HashMap::new();
                for mem in su.members.iter() {
                    let mts = self.lower_typespec(Some(&mem.type_), scope, Some(ts), sm, "");
                    for decl in mem.declarators.nodes() {
                        let mnode = self.db.create(UhdmObjectType::TypespecMember);
                        self.db.node_mut(mnode).parent = Some(ts);
                        self.set_loc_token(mnode, &decl.name, sm);
                        let mname = decl.name.value_text().to_string();
                        self.db.node_mut(mnode).set_string("VpiName", &mname);
                        let final_mts = if !decl.dimensions.is_empty() {
                            let pa = self.db.create(UhdmObjectType::PackedArrayTypespec);
                            self.db.node_mut(pa).parent = Some(mnode);
                            self.db.node_mut(pa).set_ref("Elem_typespec", mts);
                            for d in decl.dimensions.iter() {
                                let (l, r) = self.eval_dim_range(d, scope);
                                let rng = self.make_range(l, r, Some(pa));
                                self.db.node_mut(pa).add_list_ref("Ranges", rng);
                            }
                            pa
                        } else {
                            mts
                        };
                        self.db.node_mut(mnode).set_ref("Typespec", final_mts);
                        self.db.node_mut(ts).add_list_ref("Members", mnode);
                        mmap.insert(mname, mnode);
                    }
                }
                scope.struct_members.insert(ts, mmap.clone());
                self.top_struct_members.insert(ts, mmap);
                ts
            }
            SyntaxNode::EnumType(en) => {
                let ts = self.db.create(UhdmObjectType::EnumTypespec);
                self.set_loc(ts, dt, sm);
                self.db.node_mut(ts).parent = parent;
                if !type_name.is_empty() {
                    self.db.node_mut(ts).set_string("VpiName", type_name);
                }
                let bts = if let Some(bt) = &en.base_type {
                    self.lower_typespec(Some(bt), scope, Some(ts), sm, "")
                } else {
                    let b = self.db.create(UhdmObjectType::IntTypespec);
                    self.db.node_mut(b).parent = Some(ts);
                    self.db.node_mut(b).set_bool("VpiSigned", true);
                    b
                };
                self.db.node_mut(ts).set_ref("Base_typespec", bts);
                let bts_width = self.typespec_width(bts);
                let bts_signed = self.db.node(bts).get_bool_field("VpiSigned");
                let mut next_val = 0i64;
                for d in en.members.nodes() {
                    if let Some(init) = &d.initializer {
                        if let Some(v) = self.eval_const(&init.expr, scope) {
                            next_val = v;
                        }
                    }
                    let base_name = d.name.value_text().to_string();
                    let names: Vec<String> = if let Some(dim0) = d.dimensions.iter().next() {
                        let (s_idx, e_idx) = self.eval_dim_range(dim0, scope);
                        let step = if s_idx <= e_idx { 1 } else { -1 };
                        let mut out = Vec::new();
                        let mut idx = s_idx;
                        for _ in 0..1024 {
                            out.push(format!("{base_name}{idx}"));
                            if idx == e_idx {
                                break;
                            }
                            idx += step;
                        }
                        out
                    } else {
                        vec![base_name]
                    };
                    for ename in names {
                        let val = next_val;
                        next_val += 1;
                        let ec = self.db.create(UhdmObjectType::EnumConst);
                        self.db.node_mut(ec).parent = Some(ts);
                        self.set_loc_token(ec, &d.name, sm);
                        let n = self.db.node_mut(ec);
                        n.set_string("VpiName", &ename);
                        n.set_int("VpiConstType", VPI_INT_CONST as i64);
                        n.set_string("VpiValue", format!("INT:{val}"));
                        n.set_string("VpiDecompile", val.to_string());
                        n.set_int("VpiSize", bts_width);
                        self.db.node_mut(ts).add_list_ref("Enum_consts", ec);
                        scope.enum_consts.insert(ename.clone(), val);
                        scope.wide_params.insert(
                            ename,
                            ConstBits::from_i64(val, bts_width.max(1) as u32, bts_signed),
                        );
                    }
                }
                ts
            }
            SyntaxNode::VirtualInterfaceType(vit) => {
                let ts = self.db.create(UhdmObjectType::InterfaceTypespec);
                self.set_loc(ts, dt, sm);
                self.db.node_mut(ts).parent = parent;
                self.db.node_mut(ts).set_string("VpiName", vit.name.value_text());
                ts
            }
            SyntaxNode::KeywordType(kt) => {
                let obj = match kt.kind {
                    SyntaxKind::VoidType => UhdmObjectType::VoidTypespec,
                    SyntaxKind::RealType | SyntaxKind::ShortRealType => {
                        UhdmObjectType::RealTypespec
                    }
                    SyntaxKind::StringType => UhdmObjectType::StringTypespec,
                    _ => UhdmObjectType::LogicTypespec,
                };
                let ts = self.db.create(obj);
                self.set_loc(ts, dt, sm);
                self.db.node_mut(ts).parent = parent;
                ts
            }
            _ => {
                let ts = self.db.create(UhdmObjectType::LogicTypespec);
                self.set_loc(ts, dt, sm);
                self.db.node_mut(ts).parent = parent;
                ts
            }
        }
    }

    /// Wraps an actual typespec in a `ref_typespec` (UHDM >= 1.85 / Surelog layout) for use as a node's `Typespec`.
    fn wrap_ref_typespec(&mut self, actual: UhdmNodeId, parent: UhdmNodeId) -> UhdmNodeId {
        if self.db.node(actual).object_type() == UhdmObjectType::RefTypespec {
            return actual;
        }
        let name: Option<String> = self
            .db
            .node(actual)
            .get_string_field("VpiName")
            .filter(|s| !s.is_empty())
            .map(|s| s.to_string());
        let rt = self.db.create(UhdmObjectType::RefTypespec);
        self.db.node_mut(rt).parent = Some(parent);
        if let Some(n) = name {
            self.db.node_mut(rt).set_string("VpiName", n);
        }
        self.db.node_mut(rt).set_ref("Actual_typespec", actual);
        rt
    }

    fn var_type_for_typespec(&self, ts_id: UhdmNodeId) -> UhdmObjectType {
        match self.db.node(ts_id).object_type() {
            UhdmObjectType::StructTypespec => UhdmObjectType::StructVar,
            UhdmObjectType::UnionTypespec => UhdmObjectType::UnionVar,
            UhdmObjectType::EnumTypespec => UhdmObjectType::EnumVar,
            UhdmObjectType::IntTypespec => UhdmObjectType::IntVar,
            UhdmObjectType::IntegerTypespec => UhdmObjectType::IntegerVar,
            UhdmObjectType::ByteTypespec => UhdmObjectType::ByteVar,
            UhdmObjectType::ShortIntTypespec => UhdmObjectType::ShortIntVar,
            UhdmObjectType::LongIntTypespec => UhdmObjectType::LongIntVar,
            UhdmObjectType::TimeTypespec => UhdmObjectType::TimeVar,
            UhdmObjectType::RealTypespec => UhdmObjectType::RealVar,
            UhdmObjectType::StringTypespec => UhdmObjectType::StringVar,
            UhdmObjectType::BitTypespec => UhdmObjectType::BitVar,
            UhdmObjectType::ArrayTypespec => UhdmObjectType::ArrayVar,
            _ => UhdmObjectType::LogicVar,
        }
    }

    fn create_signal(
        &mut self,
        name: &str,
        base_ts: UhdmNodeId,
        unpacked_dims: &SyntaxList<VariableDimensionSyntax>,
        is_net: bool,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        decl_tok: Option<&Token>,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        let mut ts = base_ts;
        let is_array = !unpacked_dims.is_empty();
        let mut eval_ranges: Vec<(i64, i64)> = Vec::new();
        let mut flat_range: Option<(i64, i64)> = None;
        let mut resolved = true;
        if is_array {
            for d in unpacked_dims.iter() {
                let range = self.resolved_axis(d,scope);
                resolved &= range.is_some();
                eval_ranges.push(range.unwrap_or((0,0)));
            }
            if !eval_ranges.is_empty() {
                let mut dims = vec![
                    ArrayDim {
                        left: 0,
                        right: 0,
                        low: 0,
                        length: 1,
                        stride: 1,
                    };
                    eval_ranges.len()
                ];
                let mut stride = 1i64;
                for i in (0..eval_ranges.len()).rev() {
                    let (l, r) = eval_ranges[i];
                    let len = (l - r).abs() + 1;
                    dims[i] = ArrayDim {
                        left: l,
                        right: r,
                        low: l.min(r),
                        length: len,
                        stride,
                    };
                    stride = stride.saturating_mul(len);
                }
                if self.opts.flatten_multidim_arrays && eval_ranges.len() > 1 {
                    flat_range = Some((0, (stride - 1).max(0)));
                }
                scope.array_dims.insert(
                    name.to_string(),
                    ArrayDimInfo {
                        dims,
                        total_depth: stride,
                    },
                );
            }
            let ats = self.db.create(UhdmObjectType::ArrayTypespec);
            self.db.node_mut(ats).parent = Some(parent);
            self.db.node_mut(ats).set_ref("Elem_typespec", base_ts);
            self.db
                .node_mut(ats)
                .set_int("VpiArrayType", VPI_STATIC_ARRAY as i64);
            if let Some((fl, fr)) = flat_range {
                let rng = self.make_range(fl, fr, Some(ats));
                self.db.node_mut(ats).add_list_ref("Ranges", rng);
            } else {
                for &(l, r) in &eval_ranges {
                    let rng = self.make_range(l, r, Some(ats));
                    self.db.node_mut(ats).add_list_ref("Ranges", rng);
                }
            }
            if let Some(&sts) = self.elem_struct_ts_by_ts.get(&base_ts) {
                self.elem_struct_ts_by_ts.insert(ats, sts);
            }
            if let Some(pdims) = self.packed_dims_by_ts.get(&base_ts).cloned() {
                self.packed_dims_by_ts.insert(ats, pdims);
            }
            ts = ats;
        }

        let sig = if is_net && !is_array {
            let net = self.db.create(UhdmObjectType::LogicNet);
            self.db.node_mut(net).parent = Some(parent);
            if let Some(tok) = decl_tok {
                self.set_loc_token(net, tok, sm);
            }
            self.db.node_mut(net).set_string("VpiName", name);
            self.db.node_mut(net).set_int("VpiNetType", VPI_WIRE as i64);
            let net_rts = self.wrap_ref_typespec(ts, net);
            self.db.node_mut(net).set_ref("Typespec", net_rts);
            if self.db.node(ts).object_type() == UhdmObjectType::LogicTypespec {
                let ranges: Vec<UhdmNodeId> = self.db.node(ts).get_list_field("Ranges").to_vec();
                let mut width = 1i64;
                for &r_id in &ranges {
                    let l = self
                        .db
                        .node(r_id)
                        .get_ref_field("Left_expr")
                        .and_then(|c| self.const_int_value(c))
                        .unwrap_or(0);
                    let ri = self
                        .db
                        .node(r_id)
                        .get_ref_field("Right_expr")
                        .and_then(|c| self.const_int_value(c))
                        .unwrap_or(0);
                    width *= (l - ri).abs() + 1;
                }
                self.db.node_mut(net).set_int("VpiSize", width);
            }
            self.db.node_mut(parent).add_list_ref("Nets", net);
            net
        } else if is_array {
            let av = self.db.create(UhdmObjectType::ArrayVar);
            self.db.node_mut(av).parent = Some(parent);
            if let Some(tok) = decl_tok {
                self.set_loc_token(av, tok, sm);
            }
            self.db.node_mut(av).set_string("VpiName", name);
            let av_rts = self.wrap_ref_typespec(ts, av);
            self.db.node_mut(av).set_ref("Typespec", av_rts);
            self.db
                .node_mut(av)
                .set_int("VpiArrayType", VPI_STATIC_ARRAY as i64);
            if let Some((fl, fr)) = flat_range {
                // Keep signed bounds in declaration order, including descending axes.
                if resolved {
                    for (left,right) in &eval_ranges {
                        let axis = self.db.create(UhdmObjectType::Attribute);
                        self.db.node_mut(axis).parent = Some(av);
                        self.db.node_mut(axis).set_string("VpiName","vfe.fixed_axis.1");
                        self.db.node_mut(axis).set_string("VpiValue",format!("{left}:{right}"));
                        self.db.node_mut(av).add_list_ref("Attributes",axis);
                    }
                }
                let rng = self.make_range(fl, fr, Some(av));
                self.db.node_mut(av).add_list_ref("Ranges", rng);
            } else {
                for &(l, r) in &eval_ranges {
                    let rng = self.make_range(l, r, Some(av));
                    self.db.node_mut(av).add_list_ref("Ranges", rng);
                }
            }
            let elem_obj = self.var_type_for_typespec(base_ts);
            let elem_v = self.db.create(elem_obj);
            self.db.node_mut(elem_v).parent = Some(av);
            self.db.node_mut(elem_v).set_string("VpiName", name);
            let elem_rts = self.wrap_ref_typespec(base_ts, elem_v);
            self.db.node_mut(elem_v).set_ref("Typespec", elem_rts);
            self.db.node_mut(av).add_list_ref("Variables", elem_v);
            self.db.node_mut(parent).add_list_ref("Variables", av);
            av
        } else {
            let vobj = self.var_type_for_typespec(ts);
            let v = self.db.create(vobj);
            self.db.node_mut(v).parent = Some(parent);
            if let Some(tok) = decl_tok {
                self.set_loc_token(v, tok, sm);
            }
            self.db.node_mut(v).set_string("VpiName", name);
            let v_rts = self.wrap_ref_typespec(ts, v);
            self.db.node_mut(v).set_ref("Typespec", v_rts);
            if matches!(
                self.db.node(ts).object_type(),
                UhdmObjectType::LogicTypespec | UhdmObjectType::BitTypespec
            ) {
                let ranges: Vec<UhdmNodeId> = self.db.node(ts).get_list_field("Ranges").to_vec();
                let mut width = 1i64;
                for &r_id in &ranges {
                    let l = self
                        .db
                        .node(r_id)
                        .get_ref_field("Left_expr")
                        .and_then(|c| self.const_int_value(c))
                        .unwrap_or(0);
                    let ri = self
                        .db
                        .node(r_id)
                        .get_ref_field("Right_expr")
                        .and_then(|c| self.const_int_value(c))
                        .unwrap_or(0);
                    width *= (l - ri).abs() + 1;
                }
                self.db.node_mut(v).set_int("VpiSize", width);
            }
            self.db.node_mut(parent).add_list_ref("Variables", v);
            v
        };

        scope.decls.insert(name.to_string(), sig);
        scope.var_typespecs.insert(name.to_string(), ts);
        sig
    }

    fn try_resolve_type_expr(
        &mut self,
        expr: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: Option<UhdmNodeId>,
        sm: &SourceManager,
    ) -> Option<UhdmNodeId> {
        match expr {
            SyntaxNode::IdentifierName(id) => {
                let nm = id.identifier.value_text();
                scope
                    .lookup_typedef(nm)
                    .or_else(|| self.top_typedefs.get(nm).copied())
            }
            SyntaxNode::ScopedName(sn) => {
                if let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierName(s)) =
                    (sn.left.as_ref(), sn.right.as_ref())
                {
                    let pn = p.identifier.value_text();
                    let sym = s.identifier.value_text();
                    if !self.pkg_typedefs.contains_key(pn) && self.packages.contains_key(pn) {
                        let mut tmp = ScopeContext::default();
                        self.import_package_into(pn, "*", &mut tmp);
                    }
                    return self.pkg_typedefs.get(pn).and_then(|m| m.get(sym).copied());
                }
                None
            }
            dt if Self::is_data_type_node(dt) => {
                Some(self.lower_typespec(Some(dt), scope, parent, sm, ""))
            }
            _ => None,
        }
    }

    fn import_package_into(&mut self, pkg_name: &str, item_name: &str, scope: &mut ScopeContext) {
        let all = item_name.is_empty() || item_name == "*";
        if !self.pkg_params.contains_key(pkg_name) {
            if let Some(&pdef) = self.packages.get(pkg_name) {
                // Mark the package in progress before resolving dependencies.
                // The complete parameter table replaces this entry after the body.
                self.pkg_params.insert(pkg_name.to_string(), FxHashMap::default());
                let mut pscope = ScopeContext::default();
                let mut pfuncs: HashMap<String, &'a FunctionDeclarationSyntax> = HashMap::new();
                let mut pprops: HashMap<String, std::rc::Rc<PropertyDeclarationSyntax>> =
                    HashMap::new();
                let mut pseqs: HashMap<String, std::rc::Rc<SequenceDeclarationSyntax>> =
                    HashMap::new();
                let mut plets: HashMap<String, std::rc::Rc<LetDeclarationSyntax>> = HashMap::new();
                let mut pcheckers: HashSet<String> = HashSet::new();
                let pnode = self.db.create(UhdmObjectType::Package);
                self.db.node_mut(pnode).parent = Some(self.design_id);
                self.set_loc_token(pnode, &pdef.decl.header.name, pdef.sm);
                self.db.node_mut(pnode).set_string("VpiName", pkg_name);
                self.db
                    .node_mut(self.design_id)
                    .add_list_ref("AllPackages", pnode);
                for mem in pdef.decl.members.iter() {
                    match mem {
                        SyntaxNode::ParameterDeclarationStatement(pds) => {
                            if let SyntaxNode::ParameterDeclaration(pd) = pds.parameter.as_ref() {
                                let is_local = pd.keyword.kind == TokenKind::LocalParamKeyword;
                                let explicit_type_info =
                                    self.resolve_explicit_param_type(&pd.type_, &pscope);
                                let explicit_ws =
                                    explicit_type_info.as_ref().map(|&(w, sg, _)| (w, sg));
                                for decl in pd.declarators.nodes() {
                                    let pname = decl.name.value_text().to_string();
                                    if let Some((_, _, ref pdims)) = explicit_type_info {
                                        if pdims.len() >= 2 {
                                            pscope
                                                .param_packed_dims
                                                .insert(pname.clone(), pdims.clone());
                                        }
                                    }
                                    if let Some(carr) =
                                        self.eval_const_array_param(pd, decl, &pscope)
                                    {
                                        pscope.const_arrays.insert(pname, carr);
                                        continue;
                                    }
                                    if let Some(init) = &decl.initializer {
                                        if let Some(sv) =
                                            self.eval_const_string(&init.expr, &pscope)
                                        {
                                            pscope.string_params.insert(pname, sv);
                                            continue;
                                        }
                                        if let Some((cb, fields)) = self.eval_const_struct_param(
                                            &pd.type_,
                                            &init.expr,
                                            &pscope,
                                        ) {
                                            self.emit_param(
                                                pnode,
                                                &pname,
                                                cb.to_i64(),
                                                Some(&cb),
                                                is_local,
                                                &decl.name,
                                                &mut pscope,
                                                pdef.sm,
                                            );
                                            for (fname, fb) in fields {
                                                let fk = format!("{pname}.{fname}");
                                                pscope.params.insert(fk.clone(), fb.to_i64());
                                                pscope.wide_params.insert(fk, fb);
                                            }
                                            continue;
                                        }
                                        if let Some(bv) =
                                            self.eval_const_bits(&init.expr, &pscope, None, 0)
                                        {
                                            let cb = Self::coerce_param_bits(
                                                Some(&init.expr),
                                                bv,
                                                explicit_ws,
                                            );
                                            self.emit_param(
                                                pnode,
                                                &pname,
                                                cb.to_i64(),
                                                Some(&cb),
                                                is_local,
                                                &decl.name,
                                                &mut pscope,
                                                pdef.sm,
                                            );
                                            continue;
                                        }
                                    }
                                    let val = decl
                                        .initializer
                                        .as_ref()
                                        .and_then(|init| self.eval_const(&init.expr, &pscope))
                                        .unwrap_or(0);
                                    let cb_opt = explicit_ws
                                        .map(|(w, sg)| ConstBits::from_i64(val, w, sg));
                                    self.emit_param(
                                        pnode,
                                        &pname,
                                        val,
                                        cb_opt.as_ref(),
                                        is_local,
                                        &decl.name,
                                        &mut pscope,
                                        pdef.sm,
                                    );
                                }
                            }
                        }
                        SyntaxNode::TypedefDeclaration(td) => {
                            let tname = td.name.value_text().to_string();
                            let ts = self.lower_typespec(
                                Some(&td.type_),
                                &mut pscope,
                                Some(pnode),
                                pdef.sm,
                                &tname,
                            );
                            pscope.typedefs.insert(tname, ts);
                            self.db.node_mut(pnode).add_list_ref("Typespecs", ts);
                        }
                        SyntaxNode::FunctionDeclaration(fd) => {
                            let fname = Self::name_text(&fd.prototype.name);
                            if !fname.is_empty() {
                                pfuncs.insert(fname, fd);
                            }
                            self.elaborate_func_task(fd, &mut pscope, pnode, pdef.sm);
                        }
                        SyntaxNode::PropertyDeclaration(pd) => {
                            let pname = pd.name.value_text().to_string();
                            if !pname.is_empty() {
                                pprops.insert(pname, std::rc::Rc::new(pd.as_ref().clone()));
                            }
                        }
                        SyntaxNode::SequenceDeclaration(sd) => {
                            let sname = sd.name.value_text().to_string();
                            if !sname.is_empty() {
                                pseqs.insert(sname, std::rc::Rc::new(sd.as_ref().clone()));
                            }
                        }
                        SyntaxNode::LetDeclaration(ld) => {
                            let lname = ld.identifier.value_text().to_string();
                            if !lname.is_empty() {
                                plets.insert(lname, std::rc::Rc::new(ld.as_ref().clone()));
                            }
                        }
                        SyntaxNode::CheckerDeclaration(chk) => {
                            let cname = chk.name.value_text().to_string();
                            if !cname.is_empty() {
                                pcheckers.insert(cname);
                            }
                        }
                        _ => {}
                    }
                }
                self.pkg_params.insert(pkg_name.to_string(), pscope.params);
                self.pkg_wide_params
                    .insert(pkg_name.to_string(), pscope.wide_params);
                self.pkg_param_packed_dims
                    .insert(pkg_name.to_string(), pscope.param_packed_dims);
                self.pkg_const_arrays
                    .insert(pkg_name.to_string(), pscope.const_arrays);
                self.pkg_typedefs
                    .insert(pkg_name.to_string(), pscope.typedefs);
                self.pkg_enum_consts
                    .insert(pkg_name.to_string(), pscope.enum_consts);
                self.pkg_func_decls.insert(pkg_name.to_string(), pfuncs);
                self.pkg_prop_decls.insert(pkg_name.to_string(), pprops);
                self.pkg_seq_decls.insert(pkg_name.to_string(), pseqs);
                self.pkg_let_decls.insert(pkg_name.to_string(), plets);
                self.pkg_checkers.insert(pkg_name.to_string(), pcheckers);
                for (k, v) in pscope.struct_members {
                    self.pkg_struct_members.insert(k, v);
                }
            }
        }
        if let Some(m) = self.pkg_params.get(pkg_name) {
            for (k, &v) in m {
                if all || k == item_name {
                    scope.params.insert(k.clone(), v);
                }
            }
        }
        if let Some(m) = self.pkg_wide_params.get(pkg_name) {
            for (k, &v) in m {
                if all || k == item_name {
                    scope.wide_params.insert(k.clone(), v);
                }
            }
        }
        if let Some(m) = self.pkg_param_packed_dims.get(pkg_name) {
            for (k, v) in m {
                if all || k == item_name {
                    scope.param_packed_dims.insert(k.clone(), v.clone());
                }
            }
        }
        if let Some(m) = self.pkg_const_arrays.get(pkg_name) {
            for (k, v) in m {
                if all || k == item_name {
                    scope.const_arrays.insert(k.clone(), v.clone());
                }
            }
        }
        if let Some(m) = self.pkg_typedefs.get(pkg_name) {
            for (k, &v) in m {
                if all || k == item_name {
                    scope.typedefs.insert(k.clone(), v);
                }
            }
        }
        if let Some(m) = self.pkg_enum_consts.get(pkg_name) {
            for (k, &v) in m {
                if all || k == item_name {
                    scope.enum_consts.insert(k.clone(), v);
                }
            }
        }
        if let Some(cs) = self.pkg_checkers.get(pkg_name) {
            for c in cs {
                if all || c == item_name {
                    scope.checkers.insert(c.clone());
                }
            }
        }
        if let Some(mid) = self.current_module_id {
            if let Some(pf) = self.pkg_func_decls.get(pkg_name) {
                let entry = self.mod_func_decls.entry(mid).or_default();
                for (k, &v) in pf {
                    if all || k == item_name {
                        entry.insert(k.clone(), v);
                    }
                }
            }
            if let Some(pp) = self.pkg_prop_decls.get(pkg_name) {
                let entry = self.mod_prop_decls.entry(mid).or_default();
                for (k, v) in pp {
                    if all || k == item_name {
                        entry.insert(k.clone(), std::rc::Rc::clone(v));
                    }
                }
            }
            if let Some(ps) = self.pkg_seq_decls.get(pkg_name) {
                let entry = self.mod_seq_decls.entry(mid).or_default();
                for (k, v) in ps {
                    if all || k == item_name {
                        entry.insert(k.clone(), std::rc::Rc::clone(v));
                    }
                }
            }
            if let Some(pl) = self.pkg_let_decls.get(pkg_name) {
                let entry = self.mod_let_decls.entry(mid).or_default();
                for (k, v) in pl {
                    if all || k == item_name {
                        entry.insert(k.clone(), std::rc::Rc::clone(v));
                    }
                }
            }
        }
        for (&k, v) in &self.pkg_struct_members {
            scope.struct_members.insert(k, v.clone());
        }
    }

    fn vpi_direction(tok: TokenKind) -> i32 {
        match tok {
            TokenKind::InputKeyword => VPI_INPUT,
            TokenKind::OutputKeyword => VPI_OUTPUT,
            TokenKind::InOutKeyword => VPI_INOUT,
            _ => VPI_INPUT,
        }
    }

    fn run(&mut self, trees: &[&'a SyntaxTree]) -> UhdmDatabase {
        self.db
            .node_mut(self.design_id)
            .set_string("VpiName", "design");
        self.db
            .node_mut(self.design_id)
            .set_bool("VpiElaborated", true);

        // VeloSim capability marker
        let cap = self.db.create(UhdmObjectType::VoidTypespec);
        self.db.node_mut(cap).parent = Some(self.design_id);
        self.db
            .node_mut(cap)
            .set_string("VpiName", "velosim frontend capability: union tags v1");
        self.db
            .node_mut(self.design_id)
            .add_list_ref("Typespecs", cap);

        // Index all compilation units
        let mut top_scope = ScopeContext::default();
        let mut cu_funcs: Vec<(&'a FunctionDeclarationSyntax, &'a SourceManager)> = Vec::new();
        for tree in trees {
            let sm = tree.source_manager();
            if let SyntaxNode::CompilationUnit(cu) = tree.root() {
                for mem in cu.members.iter() {
                    match mem {
                        SyntaxNode::ModuleDeclaration(md) => {
                            let name = md.header.name.value_text().to_string();
                            if md.kind == SyntaxKind::PackageDeclaration {
                                self.packages.insert(name, ModuleDef { decl: md, sm });
                            } else if md.kind == SyntaxKind::ModuleDeclaration {
                                if !self.modules.contains_key(&name) {
                                    self.module_order.push(name.clone());
                                }
                                self.modules.insert(name, ModuleDef { decl: md, sm });
                                self.scan_instantiated_defs(md);
                            } else if md.kind == SyntaxKind::InterfaceDeclaration {
                                if !name.is_empty() {
                                    self.interfaces.insert(name, ModuleDef { decl: md, sm });
                                }
                            } else if !name.is_empty() {
                                self.known_non_modules.insert(name);
                            }
                        }
                        SyntaxNode::UdpDeclaration(udp) => {
                            let name = udp.name.value_text().to_string();
                            if !name.is_empty() {
                                self.known_non_modules.insert(name);
                            }
                        }
                        SyntaxNode::CheckerDeclaration(chk) => {
                            let name = chk.name.value_text().to_string();
                            if !name.is_empty() {
                                self.known_non_modules.insert(name);
                            }
                        }
                        SyntaxNode::LetDeclaration(ld) => {
                            let name = ld.identifier.value_text().to_string();
                            if !name.is_empty() {
                                self.top_let_decls
                                    .insert(name, std::rc::Rc::new(ld.as_ref().clone()));
                            }
                        }
                        SyntaxNode::TypedefDeclaration(td) => {
                            let tname = td.name.value_text().to_string();
                            let ts = self.lower_typespec(
                                Some(&td.type_),
                                &mut top_scope,
                                Some(self.design_id),
                                sm,
                                &tname,
                            );
                            top_scope.typedefs.insert(tname.clone(), ts);
                            self.top_typedefs.insert(tname, ts);
                            self.db
                                .node_mut(self.design_id)
                                .add_list_ref("Typespecs", ts);
                        }
                        SyntaxNode::ParameterDeclarationStatement(pds) => {
                            if let SyntaxNode::ParameterDeclaration(pd) = pds.parameter.as_ref() {
                                let explicit_ws = self
                                    .resolve_explicit_param_type(&pd.type_, &top_scope)
                                    .map(|(w, sg, _)| (w, sg));
                                for decl in pd.declarators.nodes() {
                                    let pname = decl.name.value_text().to_string();
                                    if let Some(carr) =
                                        self.eval_const_array_param(pd, decl, &top_scope)
                                    {
                                        top_scope.const_arrays.insert(pname, carr);
                                        continue;
                                    }
                                    if let Some(init) = &decl.initializer {
                                        if let Some(bv) =
                                            self.eval_const_bits(&init.expr, &top_scope, None, 0)
                                        {
                                            let cb = Self::coerce_param_bits(
                                                Some(&init.expr),
                                                bv,
                                                explicit_ws,
                                            );
                                            top_scope.params.insert(pname.clone(), cb.to_i64());
                                            top_scope.wide_params.insert(pname, cb);
                                            continue;
                                        }
                                    }
                                    let val = decl
                                        .initializer
                                        .as_ref()
                                        .and_then(|init| self.eval_const(&init.expr, &top_scope))
                                        .unwrap_or(0);
                                    top_scope.params.insert(pname, val);
                                }
                            }
                        }
                        SyntaxNode::FunctionDeclaration(fd) => {
                            let fname = match fd.prototype.name.as_ref() {
                                SyntaxNode::IdentifierName(id) => {
                                    id.identifier.value_text().to_string()
                                }
                                other => other.to_source_string().trim().to_string(),
                            };
                            if !fname.is_empty() {
                                self.top_func_decls.insert(fname, fd);
                                cu_funcs.push((fd, sm));
                            }
                        }
                        SyntaxNode::BindDirective(bd) => {
                            self.collect_bind_directive(bd, sm);
                        }
                        _ => {}
                    }
                }
            }
        }
        for (cu_fd, cu_sm) in cu_funcs {
            self.elaborate_func_task(cu_fd, &mut top_scope, self.design_id, cu_sm);
        }
        for (fname, fid) in top_scope.decls.iter() {
            if matches!(
                self.db.node(*fid).object_type(),
                UhdmObjectType::Function | UhdmObjectType::Task
            ) {
                self.top_funcs.insert(fname.clone(), *fid);
            }
        }
        self.top_enum_consts = top_scope.enum_consts.clone();
        self.top_params = top_scope.params.clone();
        self.top_wide_params = top_scope.wide_params.clone();
        self.top_string_params = top_scope.string_params.clone();

        // Collect bind directives from all modules, and record portless bind-wrapper modules
        let mut bind_wrappers: Vec<String> = Vec::new();
        {
            let order = self.module_order.clone();
            for name in order {
                if let Some(&mdef) = self.modules.get(&name) {
                    self.collect_binds_in_members(&mdef.decl.members, mdef.sm);
                    if self.opts.auto_elaborate_bind_wrappers
                        && Self::is_portless_bind_wrapper(&name, mdef.decl)
                    {
                        bind_wrappers.push(name);
                    }
                }
            }
        }
        for be in &self.bind_entries {
            self.instantiated_defs
                .insert(be.instantiation.type_.value_text().to_string());
        }

        // Pick top module(s)
        let tops: Vec<String> = if !self.opts.top_module.is_empty() {
            if self.modules.contains_key(&self.opts.top_module) {
                vec![self.opts.top_module.clone()]
            } else {
                Vec::new()
            }
        } else {
            let uninst: Vec<String> = self
                .module_order
                .iter()
                .filter(|m| !self.instantiated_defs.contains(*m) && !bind_wrappers.contains(*m))
                .cloned()
                .collect();
            let filtered: Vec<String> = uninst
                .iter()
                .filter(|m| {
                    self.modules
                        .get(*m)
                        .is_none_or(|md| !Self::has_required_param(md.decl))
                })
                .cloned()
                .collect();
            let mut chosen = if !filtered.is_empty() {
                filtered
            } else {
                uninst
            };
            if chosen.is_empty() {
                if let Some(last) = self.module_order.last() {
                    chosen.push(last.clone());
                }
            }
            chosen
        };

        let top_overrides = self.opts.param_overrides.clone();
        let empty_str_ov: HashMap<String, String> = HashMap::new();
        let empty_bits_ov: HashMap<String, ConstBits> = HashMap::new();
        let empty_type_ov: HashMap<String, UhdmNodeId> = HashMap::new();
        let empty_iface_ov: HashMap<String, HashMap<String, (i64, Option<ConstBits>)>> =
            HashMap::new();
        for top_name in &tops {
            if let Some(&mdef) = self.modules.get(top_name) {
                let mut root_scope = top_scope.clone();
                let inst = self.elaborate_module(
                    mdef,
                    top_name,
                    top_name,
                    &top_overrides,
                    &[],
                    &empty_str_ov,
                    &[],
                    &empty_bits_ov,
                    &[],
                    &empty_type_ov,
                    &[],
                    &empty_iface_ov,
                    true,
                    self.design_id,
                    &mut root_scope,
                    0,
                );
                self.db
                    .node_mut(self.design_id)
                    .add_list_ref("TopModules", inst);
                self.db
                    .node_mut(self.design_id)
                    .add_list_ref("AllModules", inst);
            }
        }

        // Auto-elaborate portless bind-wrapper modules alongside --top
        for bw_name in &bind_wrappers {
            if tops.contains(bw_name) {
                continue;
            }
            if let Some(&mdef) = self.modules.get(bw_name) {
                let mut root_scope = top_scope.clone();
                let inst = self.elaborate_module(
                    mdef,
                    bw_name,
                    bw_name,
                    &HashMap::new(),
                    &[],
                    &empty_str_ov,
                    &[],
                    &empty_bits_ov,
                    &[],
                    &empty_type_ov,
                    &[],
                    &empty_iface_ov,
                    false,
                    self.design_id,
                    &mut root_scope,
                    0,
                );
                self.db
                    .node_mut(self.design_id)
                    .add_list_ref("AllModules", inst);
            }
        }

        std::mem::take(&mut self.db)
    }

    fn is_portless_module(md: &ModuleDeclarationSyntax) -> bool {
        match md.header.ports.as_deref() {
            None => true,
            Some(SyntaxNode::AnsiPortList(apl)) => apl.ports.nodes().next().is_none(),
            Some(SyntaxNode::NonAnsiPortList(napl)) => napl.ports.nodes().next().is_none(),
            _ => false,
        }
    }

    fn has_bind_directive(members: &SyntaxList<SyntaxNode>) -> bool {
        for m in members.iter() {
            match m {
                SyntaxNode::BindDirective(_) => return true,
                SyntaxNode::GenerateRegion(gr) if Self::has_bind_directive(&gr.members) => {
                    return true
                }
                SyntaxNode::GenerateBlock(gb) if Self::has_bind_directive(&gb.members) => {
                    return true
                }
                _ => {}
            }
        }
        false
    }

    fn has_hierarchy_inst(members: &SyntaxList<SyntaxNode>) -> bool {
        for m in members.iter() {
            match m {
                SyntaxNode::HierarchyInstantiation(_) => return true,
                SyntaxNode::GenerateRegion(gr) if Self::has_hierarchy_inst(&gr.members) => {
                    return true
                }
                SyntaxNode::GenerateBlock(gb) if Self::has_hierarchy_inst(&gb.members) => {
                    return true
                }
                _ => {}
            }
        }
        false
    }

    fn is_portless_bind_wrapper(name: &str, md: &ModuleDeclarationSyntax) -> bool {
        if !Self::is_portless_module(md) {
            return false;
        }
        if name.ends_with("_bind_fpv") || name.ends_with("_bind") {
            return true;
        }
        Self::has_bind_directive(&md.members) && !Self::has_hierarchy_inst(&md.members)
    }

    fn has_required_param(md: &ModuleDeclarationSyntax) -> bool {
        let Some(plist) = &md.header.parameters else {
            return false;
        };
        for pnode in plist.declarations.nodes() {
            match pnode {
                SyntaxNode::ParameterDeclaration(pd) => {
                    if pd.keyword.kind == TokenKind::LocalParamKeyword {
                        continue;
                    }
                    for decl in pd.declarators.nodes() {
                        if decl.initializer.is_none() {
                            return true;
                        }
                    }
                }
                SyntaxNode::TypeParameterDeclaration(tpd) => {
                    if tpd.keyword.kind == TokenKind::LocalParamKeyword {
                        continue;
                    }
                    for decl in tpd.declarators.nodes() {
                        if decl.assignment.is_none() {
                            return true;
                        }
                    }
                }
                _ => {}
            }
        }
        false
    }

    fn collect_bind_directive(&mut self, bd: &'a BindDirectiveSyntax, sm: &'a SourceManager) {
        if let SyntaxNode::HierarchyInstantiation(hi) = bd.instantiation.as_ref() {
            let raw = match bd.target.as_ref() {
                SyntaxNode::IdentifierName(id) => id.identifier.value_text().to_string(),
                other => other.to_source_string().trim().to_string(),
            };
            let tgt = if let Some((_, tail)) = raw.rsplit_once('.') {
                tail.to_string()
            } else {
                raw.clone()
            };
            if !tgt.is_empty() {
                self.bind_entries.push(BindEntry {
                    target_module: tgt,
                    raw_target: raw,
                    instantiation: hi,
                    sm,
                });
            }
        }
    }

    fn collect_binds_in_members(&mut self, members: &'a SyntaxList<SyntaxNode>, sm: &'a SourceManager) {
        for m in members.iter() {
            match m {
                SyntaxNode::BindDirective(bd) => self.collect_bind_directive(bd, sm),
                SyntaxNode::GenerateRegion(gr) => self.collect_binds_in_members(&gr.members, sm),
                SyntaxNode::GenerateBlock(gb) => self.collect_binds_in_members(&gb.members, sm),
                _ => {}
            }
        }
    }

    fn scan_instantiated_defs(&mut self, md: &ModuleDeclarationSyntax) {
        self.scan_members_for_insts(&md.members);
    }

    fn scan_members_for_insts(&mut self, members: &SyntaxList<SyntaxNode>) {
        for mem in members.iter() {
            match mem {
                SyntaxNode::HierarchyInstantiation(hi) => {
                    self.instantiated_defs
                        .insert(hi.type_.value_text().to_string());
                }
                SyntaxNode::GenerateRegion(gr) => self.scan_members_for_insts(&gr.members),
                SyntaxNode::GenerateBlock(gb) => self.scan_members_for_insts(&gb.members),
                SyntaxNode::IfGenerate(ig) => {
                    self.scan_single_member_for_insts(&ig.block);
                    if let Some(ec) = &ig.else_clause {
                        self.scan_single_member_for_insts(&ec.clause);
                    }
                }
                SyntaxNode::LoopGenerate(lg) => self.scan_single_member_for_insts(&lg.block),
                SyntaxNode::CaseGenerate(cg) => {
                    for item in cg.items.iter() {
                        match item {
                            SyntaxNode::StandardCaseItem(sc) => {
                                self.scan_single_member_for_insts(&sc.clause)
                            }
                            SyntaxNode::DefaultCaseItem(dc) => {
                                self.scan_single_member_for_insts(&dc.clause)
                            }
                            _ => {}
                        }
                    }
                }
                _ => {}
            }
        }
    }

    fn scan_single_member_for_insts(&mut self, mem: &SyntaxNode) {
        match mem {
            SyntaxNode::HierarchyInstantiation(hi) => {
                self.instantiated_defs
                    .insert(hi.type_.value_text().to_string());
            }
            SyntaxNode::GenerateBlock(gb) => self.scan_members_for_insts(&gb.members),
            SyntaxNode::GenerateRegion(gr) => self.scan_members_for_insts(&gr.members),
            SyntaxNode::IfGenerate(ig) => {
                self.scan_single_member_for_insts(&ig.block);
                if let Some(ec) = &ig.else_clause {
                    self.scan_single_member_for_insts(&ec.clause);
                }
            }
            SyntaxNode::LoopGenerate(lg) => self.scan_single_member_for_insts(&lg.block),
            _ => {}
        }
    }

    fn emit_type_param(
        &mut self,
        parent: UhdmNodeId,
        name: &str,
        ts: UhdmNodeId,
        is_local: bool,
        tok: &Token,
        scope: &mut ScopeContext,
        sm: &SourceManager,
    ) {
        scope.typedefs.insert(name.to_string(), ts);
        let tp = self.db.create(UhdmObjectType::TypeParameter);
        self.db.node_mut(tp).parent = Some(parent);
        self.set_loc_token(tp, tok, sm);
        let tp_rts = self.wrap_ref_typespec(ts, tp);
        {
            let tn = self.db.node_mut(tp);
            tn.set_string("VpiName", name);
            if is_local {
                tn.set_bool("VpiLocalParam", true);
            }
            tn.set_ref("Typespec", tp_rts);
        }
        self.db.node_mut(parent).add_list_ref("Parameters", tp);
    }

    fn lookup_let_decl(&self, name: &str) -> Option<std::rc::Rc<LetDeclarationSyntax>> {
        if let Some(mid) = self.current_module_id {
            if let Some(ld) = self.mod_let_decls.get(&mid).and_then(|m| m.get(name)) {
                return Some(std::rc::Rc::clone(ld));
            }
        }
        self.top_let_decls.get(name).map(std::rc::Rc::clone)
    }

    #[allow(clippy::type_complexity)]
    fn lookup_module_prop_seq(
        &self,
        mod_name: &str,
        name: &str,
    ) -> (
        Option<std::rc::Rc<PropertyDeclarationSyntax>>,
        Option<std::rc::Rc<SequenceDeclarationSyntax>>,
    ) {
        let Some(&mdef) = self.modules.get(mod_name) else {
            return (None, None);
        };
        for mem in mdef.decl.members.iter() {
            match mem {
                SyntaxNode::PropertyDeclaration(pd) if pd.name.value_text() == name => {
                    return (Some(std::rc::Rc::new(pd.as_ref().clone())), None);
                }
                SyntaxNode::SequenceDeclaration(sd) if sd.name.value_text() == name => {
                    return (None, Some(std::rc::Rc::new(sd.as_ref().clone())));
                }
                _ => {}
            }
        }
        (None, None)
    }

    fn lookup_prop_decl(
        &mut self,
        pkg_name: Option<&str>,
        name: &str,
    ) -> Option<std::rc::Rc<PropertyDeclarationSyntax>> {
        if let Some(pn) = pkg_name {
            if !self.pkg_params.contains_key(pn) && self.packages.contains_key(pn) {
                let mut tmp = ScopeContext::default();
                self.import_package_into(pn, "*", &mut tmp);
            }
            return self
                .pkg_prop_decls
                .get(pn)
                .and_then(|m| m.get(name))
                .map(std::rc::Rc::clone);
        }
        if let Some(mid) = self.current_module_id {
            if let Some(pd) = self.mod_prop_decls.get(&mid).and_then(|m| m.get(name)) {
                return Some(std::rc::Rc::clone(pd));
            }
        }
        None
    }

    fn lookup_seq_decl(
        &mut self,
        pkg_name: Option<&str>,
        name: &str,
    ) -> Option<std::rc::Rc<SequenceDeclarationSyntax>> {
        if let Some(pn) = pkg_name {
            if !self.pkg_params.contains_key(pn) && self.packages.contains_key(pn) {
                let mut tmp = ScopeContext::default();
                self.import_package_into(pn, "*", &mut tmp);
            }
            return self
                .pkg_seq_decls
                .get(pn)
                .and_then(|m| m.get(name))
                .map(std::rc::Rc::clone);
        }
        if let Some(mid) = self.current_module_id {
            if let Some(sd) = self.mod_seq_decls.get(&mid).and_then(|m| m.get(name)) {
                return Some(std::rc::Rc::clone(sd));
            }
        }
        None
    }

    fn push_assertion_args(
        &mut self,
        port_list: Option<&AssertionItemPortListSyntax>,
        args: Option<&ArgumentListSyntax>,
    ) {
        let mut frame: HashMap<String, SyntaxNode> = HashMap::new();
        if let Some(pl) = port_list {
            let formals: Vec<&AssertionItemPortSyntax> = pl.ports.nodes().collect();
            let mut positional = Vec::new();
            let mut named = HashMap::new();
            if let Some(al) = args {
                for arg in al.parameters.nodes() {
                    match arg {
                        SyntaxNode::OrderedArgument(oa) => {
                            if let Some(inner) = Self::unwrap_prop_expr(&oa.expr) {
                                positional.push(inner.clone());
                            }
                        }
                        SyntaxNode::NamedArgument(na) => {
                            if let Some(e) = &na.expr {
                                if let Some(inner) = Self::unwrap_prop_expr(e) {
                                    named.insert(na.name.value_text().to_string(), inner.clone());
                                }
                            }
                        }
                        _ => {}
                    }
                }
            }
            for (idx, fp) in formals.iter().enumerate() {
                let fname = fp.name.value_text().to_string();
                let val = named
                    .remove(&fname)
                    .or_else(|| positional.get(idx).cloned())
                    .or_else(|| {
                        fp.default_value
                            .as_ref()
                            .and_then(|dv| Self::unwrap_prop_expr(&dv.expr).cloned())
                    });
                if let Some(v) = val {
                    frame.insert(fname, v);
                }
            }
        }
        self.let_arg_frames.push(frame);
    }

    fn pop_assertion_args(&mut self) {
        self.let_arg_frames.pop();
    }

    fn lookup_let_arg_pop(
        &mut self,
        name: &str,
    ) -> Option<(SyntaxNode, Vec<HashMap<String, SyntaxNode>>)> {
        if self.let_depth >= 16 {
            return None;
        }
        for idx in (0..self.let_arg_frames.len()).rev() {
            if let Some(val) = self.let_arg_frames[idx].get(name).cloned() {
                let tail = self.let_arg_frames.split_off(idx);
                return Some((val, tail));
            }
        }
        None
    }

    fn restore_let_arg_frames(&mut self, tail: Vec<HashMap<String, SyntaxNode>>) {
        self.let_arg_frames.extend(tail);
    }

    fn interface_has_modport(idef: ModuleDef<'a>, mp_name: &str) -> bool {
        for mem in idef.decl.members.iter() {
            if let SyntaxNode::ModportDeclaration(mpd) = mem {
                for item in mpd.items.nodes() {
                    if item.name.value_text() == mp_name {
                        return true;
                    }
                }
            }
        }
        false
    }

    fn extract_modport_dirs(
        idef: ModuleDef<'a>,
        modport_name: Option<&str>,
    ) -> HashMap<String, TokenKind> {
        let mut dirs = HashMap::new();
        let Some(target) = modport_name else {
            return dirs;
        };
        for mem in idef.decl.members.iter() {
            if let SyntaxNode::ModportDeclaration(mpd) = mem {
                for item in mpd.items.nodes() {
                    if item.name.value_text() == target {
                        for p in item.ports.ports.nodes() {
                            if let SyntaxNode::ModportSimplePortList(spl) = p {
                                let dir = spl.direction.kind;
                                for mp in spl.ports.nodes() {
                                    match mp {
                                        SyntaxNode::ModportNamedPort(np) => {
                                            dirs.insert(np.name.value_text().to_string(), dir);
                                        }
                                        SyntaxNode::ModportExplicitPort(ep) => {
                                            dirs.insert(ep.name.value_text().to_string(), dir);
                                        }
                                        _ => {}
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        dirs
    }

    fn extract_iface_from_data_type(&self, dt: &SyntaxNode) -> Option<String> {
        if let SyntaxNode::NamedType(nt) = dt {
            if let SyntaxNode::IdentifierName(id) = nt.name.as_ref() {
                let nm = id.identifier.value_text();
                if self.interfaces.contains_key(nm) {
                    return Some(nm.to_string());
                }
            }
        }
        None
    }

    fn eval_unpacked_dim_indices(
        &mut self,
        dims: &SyntaxList<VariableDimensionSyntax>,
        scope: &ScopeContext,
    ) -> Option<Vec<i64>> {
        let first = dims.iter().next()?;
        let spec = first.specifier.as_ref()?;
        let inner = match spec.as_ref() {
            SyntaxNode::RangeDimensionSpecifier(rds) => rds.selector.as_ref(),
            other => other,
        };
        let mut indices = Vec::new();
        match inner {
            SyntaxNode::RangeSelect(rs) => {
                let lv = self.eval_const(&rs.left, scope)?;
                let rv = self.eval_const(&rs.right, scope)?;
                let count = (lv - rv).abs() + 1;
                if count <= 0 || count > 4096 {
                    return None;
                }
                let step = if lv <= rv { 1 } else { -1 };
                let mut cur = lv;
                for _ in 0..count {
                    indices.push(cur);
                    cur += step;
                }
            }
            SyntaxNode::BitSelect(bs) => {
                let sz = self.eval_const(&bs.expr, scope)?;
                if sz <= 0 || sz > 4096 {
                    return None;
                }
                for k in 0..sz {
                    indices.push(k);
                }
            }
            _ => return None,
        }
        Some(indices)
    }

    fn eval_iface_scope_params(
        &mut self,
        iface_def: ModuleDef<'a>,
        port_param_ov: Option<&HashMap<String, (i64, Option<ConstBits>)>>,
    ) -> ScopeContext {
        let mut iface_scope = ScopeContext {
            typedefs: self.top_typedefs.clone(),
            enum_consts: self.top_enum_consts.clone(),
            wide_params: self.top_wide_params.clone(),
            struct_members: self.top_struct_members.clone(),
            ..ScopeContext::default()
        };
        if let Some(plist) = &iface_def.decl.header.parameters {
            for pnode in plist.declarations.nodes() {
                if let SyntaxNode::ParameterDeclaration(pd) = pnode {
                    let is_local = pd.keyword.kind == TokenKind::LocalParamKeyword;
                    for decl in pd.declarators.nodes() {
                        let k = decl.name.value_text().to_string();
                        if !is_local {
                            if let Some((v, wb_opt)) = port_param_ov.and_then(|m| m.get(&k)).copied()
                            {
                                iface_scope.params.insert(k.clone(), v);
                                iface_scope.wide_params.insert(
                                    k,
                                    wb_opt.unwrap_or_else(|| ConstBits::from_i64(v, 32, true)),
                                );
                                continue;
                            }
                        }
                        if let Some(init) = &decl.initializer {
                            if let Some(wb) =
                                self.eval_const_bits(&init.expr, &iface_scope, None, 0)
                            {
                                iface_scope.params.insert(k.clone(), wb.to_i64());
                                iface_scope.wide_params.insert(k, wb);
                            } else if let Some(v) = self.eval_const(&init.expr, &iface_scope) {
                                iface_scope.params.insert(k.clone(), v);
                                iface_scope
                                    .wide_params
                                    .insert(k, ConstBits::from_i64(v, 32, true));
                            }
                        }
                    }
                }
            }
        }
        for mem in iface_def.decl.members.iter() {
            if let SyntaxNode::ParameterDeclarationStatement(pds) = mem {
                if let SyntaxNode::ParameterDeclaration(pd) = pds.parameter.as_ref() {
                    let is_local = pd.keyword.kind == TokenKind::LocalParamKeyword;
                    for decl in pd.declarators.nodes() {
                        let k = decl.name.value_text().to_string();
                        if !is_local {
                            if let Some((v, wb_opt)) = port_param_ov.and_then(|m| m.get(&k)).copied()
                            {
                                iface_scope.params.insert(k.clone(), v);
                                iface_scope.wide_params.insert(
                                    k,
                                    wb_opt.unwrap_or_else(|| ConstBits::from_i64(v, 32, true)),
                                );
                                continue;
                            }
                        }
                        if let Some(init) = &decl.initializer {
                            if let Some(wb) =
                                self.eval_const_bits(&init.expr, &iface_scope, None, 0)
                            {
                                iface_scope.params.insert(k.clone(), wb.to_i64());
                                iface_scope.wide_params.insert(k, wb);
                            } else if let Some(v) = self.eval_const(&init.expr, &iface_scope) {
                                iface_scope.params.insert(k.clone(), v);
                                iface_scope
                                    .wide_params
                                    .insert(k, ConstBits::from_i64(v, 32, true));
                            }
                        }
                    }
                }
            }
        }
        iface_scope
    }

    #[allow(clippy::too_many_arguments)]
    fn elaborate_interface_ansi_port(
        &mut self,
        iface_name: &str,
        iface_def: ModuleDef<'a>,
        modport_name: Option<&str>,
        pname: &str,
        port_dims: &SyntaxList<VariableDimensionSyntax>,
        loc_tok: &Token,
        scope: &mut ScopeContext,
        mod_id: UhdmNodeId,
        sm: &SourceManager,
        port_param_ov: Option<&HashMap<String, (i64, Option<ConstBits>)>>,
    ) -> IfacePortInfo {
        let mut iface_scope = self.eval_iface_scope_params(iface_def, port_param_ov);
        for (k, &v) in &iface_scope.params {
            scope.params.insert(format!("{pname}.{k}"), v);
        }
        for (k, &wb) in &iface_scope.wide_params {
            scope.wide_params.insert(format!("{pname}.{k}"), wb);
        }
        let mp_dirs = Self::extract_modport_dirs(iface_def, modport_name);
        let filter_by_mp = modport_name.is_some() && !mp_dirs.is_empty();
        if filter_by_mp {
            scope
                .iface_port_mp_members
                .insert(pname.to_string(), mp_dirs.keys().cloned().collect());
        }
        let indices = self.eval_unpacked_dim_indices(port_dims, scope);
        if let Some(ref idxs) = indices {
            scope
                .iface_arrays
                .insert(pname.to_string(), (iface_name.to_string(), idxs.clone()));
        }

        let mut expanded = Vec::new();
        let prefixes: Vec<(Option<i64>, String)> = match &indices {
            Some(idxs) => idxs
                .iter()
                .map(|&idx| (Some(idx), format!("{pname}[{idx}]")))
                .collect(),
            None => vec![(None, pname.to_string())],
        };

        for (opt_idx, pfx) in prefixes {
            for mem in iface_def.decl.members.iter() {
                match mem {
                    SyntaxNode::DataDeclaration(dd) => {
                        let ts = self.lower_typespec(
                            Some(&dd.type_),
                            &mut iface_scope,
                            Some(mod_id),
                            iface_def.sm,
                            "",
                        );
                        for decl in dd.declarators.nodes() {
                            let mname = decl.name.value_text().to_string();
                            if filter_by_mp && !mp_dirs.contains_key(&mname) {
                                continue;
                            }
                            let dir_tok = mp_dirs
                                .get(&mname)
                                .copied()
                                .unwrap_or(TokenKind::InOutKeyword);
                            let flat_name = format!("{pfx}.{mname}");
                            let sig = self.create_signal(
                                &flat_name,
                                ts,
                                &decl.dimensions,
                                false,
                                scope,
                                mod_id,
                                Some(loc_tok),
                                sm,
                            );
                            let port = self.db.create(UhdmObjectType::Port);
                            self.db.node_mut(port).parent = Some(mod_id);
                            self.set_loc_token(port, loc_tok, sm);
                            let lc = self.db.create(UhdmObjectType::RefObj);
                            self.db.node_mut(lc).parent = Some(port);
                            self.db.node_mut(lc).set_string("VpiName", &flat_name);
                            self.db.node_mut(lc).set_ref("Actual_group", sig);
                            {
                                let pn = self.db.node_mut(port);
                                pn.set_string("VpiName", &flat_name);
                                pn.set_int("VpiDirection", Self::vpi_direction(dir_tok) as i64);
                                pn.set_ref("Low_conn", lc);
                            }
                            self.db.node_mut(mod_id).add_list_ref("Ports", port);
                            expanded.push((opt_idx, mname, port));
                        }
                    }
                    SyntaxNode::NetDeclaration(nd) => {
                        let ts = self.lower_typespec(
                            Some(&nd.type_),
                            &mut iface_scope,
                            Some(mod_id),
                            iface_def.sm,
                            "",
                        );
                        for decl in nd.declarators.nodes() {
                            let mname = decl.name.value_text().to_string();
                            if filter_by_mp && !mp_dirs.contains_key(&mname) {
                                continue;
                            }
                            let dir_tok = mp_dirs
                                .get(&mname)
                                .copied()
                                .unwrap_or(TokenKind::InOutKeyword);
                            let flat_name = format!("{pfx}.{mname}");
                            let sig = self.create_signal(
                                &flat_name,
                                ts,
                                &decl.dimensions,
                                true,
                                scope,
                                mod_id,
                                Some(loc_tok),
                                sm,
                            );
                            let port = self.db.create(UhdmObjectType::Port);
                            self.db.node_mut(port).parent = Some(mod_id);
                            self.set_loc_token(port, loc_tok, sm);
                            let lc = self.db.create(UhdmObjectType::RefObj);
                            self.db.node_mut(lc).parent = Some(port);
                            self.db.node_mut(lc).set_string("VpiName", &flat_name);
                            self.db.node_mut(lc).set_ref("Actual_group", sig);
                            {
                                let pn = self.db.node_mut(port);
                                pn.set_string("VpiName", &flat_name);
                                pn.set_int("VpiDirection", Self::vpi_direction(dir_tok) as i64);
                                pn.set_ref("Low_conn", lc);
                            }
                            self.db.node_mut(mod_id).add_list_ref("Ports", port);
                            expanded.push((opt_idx, mname, port));
                        }
                    }
                    _ => {}
                }
            }
        }
        IfacePortInfo {
            iface_name: iface_name.to_string(),
            indices,
            expanded,
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn elaborate_module(
        &mut self,
        mdef: ModuleDef<'a>,
        inst_name: &str,
        hier_path: &str,
        named_overrides: &HashMap<String, i64>,
        pos_overrides: &[i64],
        named_str_overrides: &HashMap<String, String>,
        pos_str_overrides: &[Option<String>],
        named_bits_overrides: &HashMap<String, ConstBits>,
        pos_bits_overrides: &[Option<ConstBits>],
        named_type_overrides: &HashMap<String, UhdmNodeId>,
        pos_type_overrides: &[Option<UhdmNodeId>],
        iface_param_overrides: &HashMap<String, HashMap<String, (i64, Option<ConstBits>)>>,
        is_top: bool,
        parent: UhdmNodeId,
        outer_scope: &mut ScopeContext,
        depth: usize,
    ) -> UhdmNodeId {
        let md = mdef.decl;
        let sm = mdef.sm;
        let def_name = md.header.name.value_text().to_string();

        let mod_id = self.db.create(UhdmObjectType::ModuleInst);
        self.db.node_mut(mod_id).parent = Some(parent);
        self.set_loc_token(mod_id, &md.header.name, sm);
        {
            let mn = self.db.node_mut(mod_id);
            mn.set_string("VpiDefName", format!("work@{def_name}"));
            mn.set_string("VpiName", inst_name);
            mn.set_string("VpiFullName", hier_path);
            if is_top {
                mn.set_bool("VpiTopModule", true);
            }
        }

        let prev_mod = self.current_module_id;
        self.current_module_id = Some(mod_id);

        let mut scope = ScopeContext {
            params: self.top_params.clone(),
            wide_params: self.top_wide_params.clone(),
            string_params: self.top_string_params.clone(),
            typedefs: self.top_typedefs.clone(),
            enum_consts: self.top_enum_consts.clone(),
            struct_members: self.top_struct_members.clone(),
            ..ScopeContext::default()
        };

        // 0. Header package imports
        for imp in md.header.imports.iter() {
            for item in imp.items.nodes() {
                self.import_package_into(
                    item.package.value_text(),
                    item.item.value_text(),
                    &mut scope,
                );
            }
        }

        // 1. Parameter port list (value + type parameters)
        let mut pos_idx = 0usize;
        if let Some(plist) = &md.header.parameters {
            for pnode in plist.declarations.nodes() {
                if let SyntaxNode::ParameterDeclaration(pd) = pnode {
                    let is_local = pd.keyword.kind == TokenKind::LocalParamKeyword;
                    let explicit_type_info = self.resolve_explicit_param_type(&pd.type_, &scope);
                    let explicit_ws = explicit_type_info.as_ref().map(|&(w, sg, _)| (w, sg));
                    for decl in pd.declarators.nodes() {
                        let pname = decl.name.value_text().to_string();
                        if let Some((_, _, ref pdims)) = explicit_type_info {
                            if pdims.len() >= 2 {
                                scope.param_packed_dims.insert(pname.clone(), pdims.clone());
                            }
                        }
                        let cur_pos = pos_idx;
                        if !is_local {
                            pos_idx += 1;
                        }
                        if !is_local {
                            if let Some(sov) = named_str_overrides.get(&pname) {
                                scope.string_params.insert(pname, sov.clone());
                                continue;
                            }
                            if let Some(Some(psov)) = pos_str_overrides.get(cur_pos) {
                                scope.string_params.insert(pname, psov.clone());
                                continue;
                            }
                            if let Some(bov) = named_bits_overrides.get(&pname) {
                                let cb = Self::coerce_param_bits(None, *bov, explicit_ws);
                                self.emit_param(
                                    mod_id,
                                    &pname,
                                    cb.to_i64(),
                                    Some(&cb),
                                    is_local,
                                    &decl.name,
                                    &mut scope,
                                    sm,
                                );
                                if let Some(sts) = self.resolve_struct_typespec_id(&pd.type_, &scope) {
                                    let mut subfields = Vec::new();
                                    self.collect_struct_subfields(sts, &cb, &pname, &mut subfields, 0);
                                    for (fk, sfb) in subfields {
                                        scope.params.entry(fk.clone()).or_insert_with(|| sfb.to_i64());
                                        scope.wide_params.entry(fk).or_insert(sfb);
                                    }
                                }
                                continue;
                            }
                            if let Some(Some(pbov)) = pos_bits_overrides.get(cur_pos) {
                                let cb = Self::coerce_param_bits(None, *pbov, explicit_ws);
                                self.emit_param(
                                    mod_id,
                                    &pname,
                                    cb.to_i64(),
                                    Some(&cb),
                                    is_local,
                                    &decl.name,
                                    &mut scope,
                                    sm,
                                );
                                continue;
                            }
                            if let Some(&ov) = named_overrides.get(&pname) {
                                let cb_opt = explicit_ws.map(|(w, sg)| ConstBits::from_i64(ov, w, sg));
                                self.emit_param(
                                    mod_id,
                                    &pname,
                                    ov,
                                    cb_opt.as_ref(),
                                    is_local,
                                    &decl.name,
                                    &mut scope,
                                    sm,
                                );
                                continue;
                            }
                            if cur_pos < pos_overrides.len() {
                                let ov = pos_overrides[cur_pos];
                                let cb_opt = explicit_ws.map(|(w, sg)| ConstBits::from_i64(ov, w, sg));
                                self.emit_param(
                                    mod_id,
                                    &pname,
                                    ov,
                                    cb_opt.as_ref(),
                                    is_local,
                                    &decl.name,
                                    &mut scope,
                                    sm,
                                );
                                continue;
                            }
                        }
                        if let Some(carr) = self.eval_const_array_param(pd, decl, &scope) {
                            scope.const_arrays.insert(pname, carr);
                            continue;
                        }
                        if let Some(init) = &decl.initializer {
                            if let Some(sv) = self.eval_const_string(&init.expr, &scope) {
                                scope.string_params.insert(pname, sv);
                                continue;
                            }
                            if let Some((cb, fields)) =
                                self.eval_const_struct_param(&pd.type_, &init.expr, &scope)
                            {
                                self.emit_param(
                                    mod_id,
                                    &pname,
                                    cb.to_i64(),
                                    Some(&cb),
                                    is_local,
                                    &decl.name,
                                    &mut scope,
                                    sm,
                                );
                                for (fname, fb) in fields {
                                    let fk = format!("{pname}.{fname}");
                                    scope.params.insert(fk.clone(), fb.to_i64());
                                    scope.wide_params.insert(fk, fb);
                                }
                                continue;
                            }
                            if let Some(bv) = self.eval_const_bits(&init.expr, &scope, None, 0) {
                                let cb = Self::coerce_param_bits(Some(&init.expr), bv, explicit_ws);
                                self.emit_param(
                                    mod_id,
                                    &pname,
                                    cb.to_i64(),
                                    Some(&cb),
                                    is_local,
                                    &decl.name,
                                    &mut scope,
                                    sm,
                                );
                                continue;
                            }
                        }
                        let val = decl
                            .initializer
                            .as_ref()
                            .and_then(|init| self.eval_const(&init.expr, &scope))
                            .unwrap_or(0);
                        let cb_opt = explicit_ws.map(|(w, sg)| ConstBits::from_i64(val, w, sg));
                        self.emit_param(
                            mod_id,
                            &pname,
                            val,
                            cb_opt.as_ref(),
                            is_local,
                            &decl.name,
                            &mut scope,
                            sm,
                        );
                    }
                } else if let SyntaxNode::TypeParameterDeclaration(tpd) = pnode {
                    let is_local = tpd.keyword.kind == TokenKind::LocalParamKeyword;
                    for decl in tpd.declarators.nodes() {
                        let pname = decl.name.value_text().to_string();
                        // Do not lower an unavailable header binding to a scalar.
                        let overridden = !is_local && (named_type_overrides.contains_key(&pname)
                            || matches!(pos_type_overrides.get(pos_idx), Some(Some(_))));
                        if !overridden {
                            if let Some(dt @ SyntaxNode::NamedType(nt)) =
                                decl.assignment.as_ref().map(|a| a.type_.as_ref())
                            {
                                if matches!(nt.name.as_ref(), SyntaxNode::ScopedName(s) if s.separator.kind == TokenKind::Dot) {
                                    let bad = self.db.create(UhdmObjectType::UnsupportedExpr);
                                    self.set_loc(bad, dt, sm);
                                    let n = self.db.node(bad);
                                    let message = format!("VFE_INTERFACE_TYPE {}:{} interface unavailable in parameter header", n.file, n.line_no);
                                    self.db.add_elaboration_error(message);
                                    if !is_local { pos_idx += 1; }
                                    continue;
                                }
                            }
                        }
                        let ts = if !is_local {
                            if let Some(&ov) = named_type_overrides.get(&pname) {
                                ov
                            } else if pos_idx < pos_type_overrides.len()
                                && pos_type_overrides[pos_idx].is_some()
                            {
                                pos_type_overrides[pos_idx].unwrap()
                            } else {
                                self.lower_typespec(
                                    decl.assignment.as_ref().map(|a| a.type_.as_ref()),
                                    &mut scope,
                                    Some(mod_id),
                                    sm,
                                    &pname,
                                )
                            }
                        } else {
                            self.lower_typespec(
                                decl.assignment.as_ref().map(|a| a.type_.as_ref()),
                                &mut scope,
                                Some(mod_id),
                                sm,
                                &pname,
                            )
                        };
                        if !is_local {
                            pos_idx += 1;
                        }
                        self.emit_type_param(
                            mod_id,
                            &pname,
                            ts,
                            is_local,
                            &decl.name,
                            &mut scope,
                            sm,
                        );
                    }
                }
            }
        }

        fn flatten_generate_regions<'m>(
            members: &'m SyntaxList<SyntaxNode>,
            out: &mut Vec<&'m SyntaxNode>,
        ) {
            for mem in members.iter() {
                if let SyntaxNode::GenerateRegion(gr) = mem {
                    flatten_generate_regions(&gr.members, out);
                } else {
                    out.push(mem);
                }
            }
        }
        let mut flat_members: Vec<&SyntaxNode> = Vec::with_capacity(md.members.len());
        flatten_generate_regions(&md.members, &mut flat_members);

        // 2a. Pre-register body imports, typedefs, and function ASTs
        for mem in flat_members.iter().copied() {
            match mem {
                SyntaxNode::PackageImportDeclaration(pid) => {
                    for item in pid.items.nodes() {
                        self.import_package_into(
                            item.package.value_text(),
                            item.item.value_text(),
                            &mut scope,
                        );
                    }
                }
                SyntaxNode::TypedefDeclaration(td) => {
                    let tname = td.name.value_text().to_string();
                    let ts =
                        self.lower_typespec(Some(&td.type_), &mut scope, Some(mod_id), sm, &tname);
                    scope.typedefs.insert(tname, ts);
                    self.db.node_mut(mod_id).add_list_ref("Typespecs", ts);
                }
                SyntaxNode::FunctionDeclaration(fd) => {
                    let fname = Self::name_text(&fd.prototype.name);
                    if !fname.is_empty() {
                        self.mod_func_decls
                            .entry(mod_id)
                            .or_default()
                            .insert(fname, fd);
                    }
                }
                SyntaxNode::LetDeclaration(ld) => {
                    let lname = ld.identifier.value_text().to_string();
                    if !lname.is_empty() {
                        self.mod_let_decls
                            .entry(mod_id)
                            .or_default()
                            .insert(lname, std::rc::Rc::new(ld.as_ref().clone()));
                    }
                }
                _ => {}
            }
        }

        // 2b. ANSI ports (before body localparams so $bits/$left/$size(port) work)
        let mut non_ansi_port_names: Vec<String> = Vec::new();
        let mut mod_logical_ports: Vec<LogicalPort> = Vec::new();
        if let Some(ports_node) = &md.header.ports {
            match ports_node.as_ref() {
                SyntaxNode::AnsiPortList(apl) => {
                    let mut last_dir = TokenKind::InputKeyword;
                    let mut last_is_net = false;
                    let mut last_dt: Option<&SyntaxNode> = None;
                    for p in apl.ports.nodes() {
                        if let SyntaxNode::ImplicitAnsiPort(iap) = p {
                            if let SyntaxNode::InterfacePortHeader(iph) = iap.header.as_ref() {
                                let iface_name = iph.name_or_keyword.value_text().to_string();
                                let modport_name = iph
                                    .modport
                                    .as_ref()
                                    .map(|dm| dm.member.value_text().to_string());
                                let pname = iap.declarator.name.value_text().to_string();
                                if let Some(&iface_def) = self.interfaces.get(&iface_name) {
                                    let ov = iface_param_overrides.get(&pname);
                                    let info = self.elaborate_interface_ansi_port(
                                        &iface_name,
                                        iface_def,
                                        modport_name.as_deref(),
                                        &pname,
                                        &iap.declarator.dimensions,
                                        &iap.declarator.name,
                                        &mut scope,
                                        mod_id,
                                        sm,
                                        ov,
                                    );
                                    self.iface_ports
                                        .entry(mod_id)
                                        .or_default()
                                        .insert(pname.clone(), info);
                                    mod_logical_ports.push(LogicalPort::Interface(pname));
                                    continue;
                                }
                            } else if let SyntaxNode::VariablePortHeader(vph) = iap.header.as_ref() {
                                if vph.direction.kind == TokenKind::Unknown
                                    && vph.var_keyword.kind == TokenKind::Unknown
                                {
                                    if let Some(iface_name) =
                                        self.extract_iface_from_data_type(&vph.data_type)
                                    {
                                        if let Some(&iface_def) = self.interfaces.get(&iface_name) {
                                            let pname = iap.declarator.name.value_text().to_string();
                                            let ov = iface_param_overrides.get(&pname);
                                            let info = self.elaborate_interface_ansi_port(
                                                &iface_name,
                                                iface_def,
                                                None,
                                                &pname,
                                                &iap.declarator.dimensions,
                                                &iap.declarator.name,
                                                &mut scope,
                                                mod_id,
                                                sm,
                                                ov,
                                            );
                                            self.iface_ports
                                                .entry(mod_id)
                                                .or_default()
                                                .insert(pname.clone(), info);
                                            mod_logical_ports.push(LogicalPort::Interface(pname));
                                            continue;
                                        }
                                    }
                                }
                            }
                            let (dir_tok, is_net, dt) = match iap.header.as_ref() {
                                SyntaxNode::VariablePortHeader(vph) => {
                                    let is_empty_implicit = matches!(
                                        vph.data_type.as_ref(),
                                        SyntaxNode::ImplicitType(imp)
                                            if imp.signing.kind == TokenKind::Unknown
                                                && imp.dimensions.is_empty()
                                    );
                                    if vph.direction.kind == TokenKind::Unknown
                                        && vph.var_keyword.kind == TokenKind::Unknown
                                        && is_empty_implicit
                                    {
                                        (last_dir, last_is_net, last_dt)
                                    } else {
                                        let d = if vph.direction.kind != TokenKind::Unknown {
                                            vph.direction.kind
                                        } else {
                                            last_dir
                                        };
                                        (d, false, Some(vph.data_type.as_ref()))
                                    }
                                }
                                SyntaxNode::NetPortHeader(nph) => {
                                    let d = if nph.direction.kind != TokenKind::Unknown {
                                        nph.direction.kind
                                    } else {
                                        last_dir
                                    };
                                    (d, true, Some(nph.data_type.as_ref()))
                                }
                                _ => (last_dir, last_is_net, last_dt),
                            };
                            last_dir = dir_tok;
                            last_is_net = is_net;
                            last_dt = dt;

                            let pname = iap.declarator.name.value_text().to_string();
                            let ts = self.lower_typespec(dt, &mut scope, Some(mod_id), sm, "");
                            let sig = self.create_signal(
                                &pname,
                                ts,
                                &iap.declarator.dimensions,
                                is_net,
                                &mut scope,
                                mod_id,
                                Some(&iap.declarator.name),
                                sm,
                            );
                            self.attach_attributes(sig, &iap.attributes, &scope, sm);
                            let port = self.db.create(UhdmObjectType::Port);
                            self.db.node_mut(port).parent = Some(mod_id);
                            self.set_loc_token(port, &iap.declarator.name, sm);
                            let lc = self.db.create(UhdmObjectType::RefObj);
                            self.db.node_mut(lc).parent = Some(port);
                            self.db.node_mut(lc).set_string("VpiName", &pname);
                            self.db.node_mut(lc).set_ref("Actual_group", sig);
                            {
                                let pn = self.db.node_mut(port);
                                pn.set_string("VpiName", &pname);
                                pn.set_int("VpiDirection", Self::vpi_direction(dir_tok) as i64);
                                pn.set_ref("Low_conn", lc);
                            }
                            self.attach_attributes(port, &iap.attributes, &scope, sm);
                            if let Some(init) = &iap.declarator.initializer {
                                self.port_defaults.insert(port, (&init.expr, sm));
                            }
                            self.db.node_mut(mod_id).add_list_ref("Ports", port);
                            mod_logical_ports.push(LogicalPort::Scalar(port));
                        }
                    }
                    if !mod_logical_ports.is_empty() {
                        self.logical_ports.insert(mod_id, mod_logical_ports);
                    }
                }
                SyntaxNode::NonAnsiPortList(napl) => {
                    for p in napl.ports.nodes() {
                        if let SyntaxNode::ImplicitNonAnsiPort(inap) = p {
                            if let SyntaxNode::PortReference(pr) = inap.expr.as_ref() {
                                non_ansi_port_names.push(pr.name.value_text().to_string());
                            }
                        } else if let SyntaxNode::ExplicitNonAnsiPort(enap) = p {
                            non_ansi_port_names.push(enap.name.value_text().to_string());
                        }
                    }
                }
                _ => {}
            }
        }

        // 4. Declarations in source order (body parameters/localparams, port declarations, data declarations, net declarations)
        let mut non_ansi_iface_ports: HashSet<String> = HashSet::new();
        let non_ansi_name_set: HashSet<&str> =
            non_ansi_port_names.iter().map(String::as_str).collect();
        let mut non_ansi_ports: HashMap<
            String,
            (
                TokenKind,
                UhdmNodeId,
                Token,
                &SyntaxList<AttributeInstanceSyntax>,
            ),
        > = HashMap::new();
        for mem in flat_members.iter().copied() {
            match mem {
                SyntaxNode::ParameterDeclarationStatement(pds) => {
                    if let SyntaxNode::ParameterDeclaration(pd) = pds.parameter.as_ref() {
                        let is_local = pd.keyword.kind == TokenKind::LocalParamKeyword;
                        let explicit_type_info = self.resolve_explicit_param_type(&pd.type_, &scope);
                        let explicit_ws = explicit_type_info.as_ref().map(|&(w, sg, _)| (w, sg));
                        for decl in pd.declarators.nodes() {
                            let pname = decl.name.value_text().to_string();
                            if let Some((_, _, ref pdims)) = explicit_type_info {
                                if pdims.len() >= 2 {
                                    scope.param_packed_dims.insert(pname.clone(), pdims.clone());
                                }
                            }
                            if !is_local {
                                if let Some(sov) = named_str_overrides.get(&pname) {
                                    scope.string_params.insert(pname, sov.clone());
                                    continue;
                                }
                                if let Some(bov) = named_bits_overrides.get(&pname) {
                                    let cb = Self::coerce_param_bits(None, *bov, explicit_ws);
                                    self.emit_param(
                                        mod_id,
                                        &pname,
                                        cb.to_i64(),
                                        Some(&cb),
                                        is_local,
                                        &decl.name,
                                        &mut scope,
                                        sm,
                                    );
                                    continue;
                                }
                                if let Some(&ov) = named_overrides.get(&pname) {
                                    let cb_opt = explicit_ws.map(|(w, sg)| ConstBits::from_i64(ov, w, sg));
                                    self.emit_param(
                                        mod_id,
                                        &pname,
                                        ov,
                                        cb_opt.as_ref(),
                                        is_local,
                                        &decl.name,
                                        &mut scope,
                                        sm,
                                    );
                                    continue;
                                }
                            }
                            if let Some(carr) = self.eval_const_array_param(pd, decl, &scope) {
                                scope.const_arrays.insert(pname, carr);
                                continue;
                            }
                            if let Some(init) = &decl.initializer {
                                if let Some(sv) = self.eval_const_string(&init.expr, &scope) {
                                    scope.string_params.insert(pname, sv);
                                    continue;
                                }
                                if let Some((cb, fields)) =
                                    self.eval_const_struct_param(&pd.type_, &init.expr, &scope)
                                {
                                    self.emit_param(
                                        mod_id,
                                        &pname,
                                        cb.to_i64(),
                                        Some(&cb),
                                        is_local,
                                        &decl.name,
                                        &mut scope,
                                        sm,
                                    );
                                    for (fname, fb) in fields {
                                        let fk = format!("{pname}.{fname}");
                                        scope.params.insert(fk.clone(), fb.to_i64());
                                        scope.wide_params.insert(fk, fb);
                                    }
                                    continue;
                                }
                                if let Some(bv) = self.eval_const_bits(&init.expr, &scope, None, 0) {
                                    let cb = Self::coerce_param_bits(Some(&init.expr), bv, explicit_ws);
                                    self.emit_param(
                                        mod_id,
                                        &pname,
                                        cb.to_i64(),
                                        Some(&cb),
                                        is_local,
                                        &decl.name,
                                        &mut scope,
                                        sm,
                                    );
                                    continue;
                                }
                            }
                            let val = decl
                                .initializer
                                .as_ref()
                                .and_then(|init| self.eval_const(&init.expr, &scope))
                                .unwrap_or(0);
                            let cb_opt = explicit_ws.map(|(w, sg)| ConstBits::from_i64(val, w, sg));
                            self.emit_param(
                                mod_id,
                                &pname,
                                val,
                                cb_opt.as_ref(),
                                is_local,
                                &decl.name,
                                &mut scope,
                                sm,
                            );
                        }
                    } else if let SyntaxNode::TypeParameterDeclaration(tpd) = pds.parameter.as_ref() {
                        let is_local = tpd.keyword.kind == TokenKind::LocalParamKeyword;
                        for decl in tpd.declarators.nodes() {
                            let pname = decl.name.value_text().to_string();
                            // Avoid a scalar fallback until actual interface typedefs
                            // are available under the formal's qualified name.
                            if is_local || !named_type_overrides.contains_key(&pname) {
                                if let Some(dt @ SyntaxNode::NamedType(nt)) =
                                    decl.assignment.as_ref().map(|a| a.type_.as_ref())
                                {
                                    if matches!(nt.name.as_ref(), SyntaxNode::ScopedName(s) if s.separator.kind == TokenKind::Dot) {
                                        let bad = self.db.create(UhdmObjectType::UnsupportedExpr);
                                        self.set_loc(bad, dt, sm);
                                        let n = self.db.node(bad);
                                        let message = format!("VFE_INTERFACE_TYPE {}:{} cannot bind interface member type for {pname}", n.file, n.line_no);
                                        self.db.add_elaboration_error(message);
                                        continue;
                                    }
                                }
                            }
                            let ts = if !is_local {
                                if let Some(&ov) = named_type_overrides.get(&pname) {
                                    ov
                                } else {
                                    self.lower_typespec(
                                        decl.assignment.as_ref().map(|a| a.type_.as_ref()),
                                        &mut scope,
                                        Some(mod_id),
                                        sm,
                                        &pname,
                                    )
                                }
                            } else {
                                self.lower_typespec(
                                    decl.assignment.as_ref().map(|a| a.type_.as_ref()),
                                    &mut scope,
                                    Some(mod_id),
                                    sm,
                                    &pname,
                                )
                            };
                            self.emit_type_param(
                                mod_id,
                                &pname,
                                ts,
                                is_local,
                                &decl.name,
                                &mut scope,
                                sm,
                            );
                        }
                    }
                }
                SyntaxNode::PortDeclaration(pd) => {
                    if let SyntaxNode::InterfacePortHeader(iph) = pd.header.as_ref() {
                        let iface_name = iph.name_or_keyword.value_text().to_string();
                        let modport_name = iph
                            .modport
                            .as_ref()
                            .map(|dm| dm.member.value_text().to_string());
                        if let Some(&iface_def) = self.interfaces.get(&iface_name) {
                            for decl in pd.declarators.nodes() {
                                let pname = decl.name.value_text().to_string();
                                let ov = iface_param_overrides.get(&pname);
                                let info = self.elaborate_interface_ansi_port(
                                    &iface_name,
                                    iface_def,
                                    modport_name.as_deref(),
                                    &pname,
                                    &decl.dimensions,
                                    &decl.name,
                                    &mut scope,
                                    mod_id,
                                    sm,
                                    ov,
                                );
                                self.iface_ports
                                    .entry(mod_id)
                                    .or_default()
                                    .insert(pname.clone(), info);
                                non_ansi_iface_ports.insert(pname);
                            }
                            continue;
                        }
                    }
                    let (dir_tok, is_net, dt) = match pd.header.as_ref() {
                        SyntaxNode::VariablePortHeader(vph) => {
                            (vph.direction.kind, false, Some(vph.data_type.as_ref()))
                        }
                        SyntaxNode::NetPortHeader(nph) => {
                            (nph.direction.kind, true, Some(nph.data_type.as_ref()))
                        }
                        _ => (TokenKind::InputKeyword, false, None),
                    };
                    let ts = self.lower_typespec(dt, &mut scope, Some(mod_id), sm, "");
                    for decl in pd.declarators.nodes() {
                        let pname = decl.name.value_text().to_string();
                        let sig = self.create_signal(
                            &pname,
                            ts,
                            &decl.dimensions,
                            is_net,
                            &mut scope,
                            mod_id,
                            Some(&decl.name),
                            sm,
                        );
                        self.attach_attributes(sig, &pd.attributes, &scope, sm);
                        non_ansi_ports.insert(pname, (dir_tok, sig, decl.name.clone(), &pd.attributes));
                    }
                }
                SyntaxNode::DataDeclaration(dd) => {
                    if !non_ansi_name_set.is_empty() {
                        if let Some(iface_name) = self.extract_iface_from_data_type(&dd.type_) {
                            if let Some(&iface_def) = self.interfaces.get(&iface_name) {
                                let any_iface_port = dd
                                    .declarators
                                    .nodes()
                                    .any(|d| non_ansi_name_set.contains(d.name.value_text()));
                                if any_iface_port {
                                    for decl in dd.declarators.nodes() {
                                        let pname = decl.name.value_text().to_string();
                                        if non_ansi_name_set.contains(pname.as_str()) {
                                            let ov = iface_param_overrides.get(&pname);
                                            let info = self.elaborate_interface_ansi_port(
                                                &iface_name,
                                                iface_def,
                                                None,
                                                &pname,
                                                &decl.dimensions,
                                                &decl.name,
                                                &mut scope,
                                                mod_id,
                                                sm,
                                                ov,
                                            );
                                            self.iface_ports
                                                .entry(mod_id)
                                                .or_default()
                                                .insert(pname.clone(), info);
                                            non_ansi_iface_ports.insert(pname);
                                        }
                                    }
                                    continue;
                                }
                            }
                        }
                    }
                    self.elaborate_data_decl(dd, &mut scope, mod_id, sm);
                }
                SyntaxNode::NetDeclaration(nd) => {
                    self.elaborate_net_decl(nd, &mut scope, mod_id, sm);
                }
                _ => {}
            }
        }

        if !non_ansi_port_names.is_empty() {
            let mut non_ansi_logical_ports = Vec::new();
            for pname in &non_ansi_port_names {
                if non_ansi_iface_ports.contains(pname) {
                    non_ansi_logical_ports.push(LogicalPort::Interface(pname.clone()));
                } else if let Some((dir_tok, sig, tok, pattrs)) = non_ansi_ports.get(pname) {
                    let port = self.db.create(UhdmObjectType::Port);
                    self.db.node_mut(port).parent = Some(mod_id);
                    self.set_loc_token(port, tok, sm);
                    let lc = self.db.create(UhdmObjectType::RefObj);
                    self.db.node_mut(lc).parent = Some(port);
                    self.db.node_mut(lc).set_string("VpiName", pname);
                    self.db.node_mut(lc).set_ref("Actual_group", *sig);
                    {
                        let pn = self.db.node_mut(port);
                        pn.set_string("VpiName", pname);
                        pn.set_int("VpiDirection", Self::vpi_direction(*dir_tok) as i64);
                        pn.set_ref("Low_conn", lc);
                    }
                    self.attach_attributes(port, pattrs, &scope, sm);
                    self.db.node_mut(mod_id).add_list_ref("Ports", port);
                    non_ansi_logical_ports.push(LogicalPort::Scalar(port));
                }
            }
            if !non_ansi_logical_ports.is_empty() {
                self.logical_ports.insert(mod_id, non_ansi_logical_ports);
            }
        }

        // 5. Functions / tasks
        let mut has_tf = false;
        for mem in flat_members.iter().copied() {
            if let SyntaxNode::FunctionDeclaration(fd) = mem {
                self.elaborate_func_task(fd, &mut scope, mod_id, sm);
                has_tf = true;
            }
        }
        if has_tf {
            let attr = self.db.create(UhdmObjectType::Attribute);
            self.db.node_mut(attr).parent = Some(mod_id);
            self.db
                .node_mut(attr)
                .set_string("VpiName", "velosim frontend argument slots v4");
            self.db.node_mut(mod_id).add_list_ref("Attributes", attr);
        }

        // 6. Behavioral & structural members
        self.elaborate_members(&md.members, &mut scope, mod_id, hier_path, sm, depth);
        self.flush_pending_net_inits(mod_id, &mut scope, sm);

        // 7. Apply IEEE 1800 bind directives targeting this module definition or instance path
        let matching_binds: Vec<BindEntry<'a>> = self
            .bind_entries
            .iter()
            .filter(|be| be.target_module == def_name || be.raw_target == hier_path)
            .cloned()
            .collect();
        for be in matching_binds {
            let empty = HashSet::new();
            self.predeclare_implicit_port_nets_hi(be.instantiation, &mut scope, mod_id, be.sm, &empty);
            self.elaborate_hierarchy_inst(
                be.instantiation,
                &mut scope,
                mod_id,
                hier_path,
                be.sm,
                depth + 1,
            );
        }
        self.attach_attributes(mod_id, &md.attributes, &scope, sm);

        if md.kind == SyntaxKind::InterfaceDeclaration {
            let mut iparams: HashMap<String, (i64, Option<ConstBits>)> = HashMap::new();
            for (k, &v) in &scope.params {
                let wb = scope.wide_params.get(k).copied();
                iparams.insert(k.clone(), (v, wb));
            }
            outer_scope
                .iface_inst_params
                .insert(inst_name.to_string(), iparams.clone());
            self.iface_inst_params_by_hier
                .insert(hier_path.to_string(), iparams);
        }

        self.current_module_id = prev_mod;
        mod_id
    }

    #[allow(clippy::too_many_arguments)]
    fn emit_param(
        &mut self,
        parent: UhdmNodeId,
        name: &str,
        val: i64,
        wide_val: Option<&ConstBits>,
        is_local: bool,
        tok: &Token,
        scope: &mut ScopeContext,
        sm: &SourceManager,
    ) {
        scope.params.insert(name.to_string(), val);
        if let Some(wb) = wide_val {
            scope.wide_params.insert(name.to_string(), *wb);
        } else {
            scope
                .wide_params
                .insert(name.to_string(), ConstBits::from_i64(val, 32, true));
        }
        let p = self.db.create(UhdmObjectType::Parameter);
        self.db.node_mut(p).parent = Some(parent);
        self.set_loc_token(p, tok, sm);
        let (rhs, psize, is_signed) = if let Some(wb) = wide_val {
            if wb.width() != 32 || !wb.is_signed() {
                (self.make_bits_const(wb), wb.width() as i64, wb.is_signed())
            } else {
                (self.make_int_const(val, 32), 32, true)
            }
        } else {
            (self.make_int_const(val, 32), 32, true)
        };
        let int_ts = self.db.create(UhdmObjectType::IntTypespec);
        self.db.node_mut(int_ts).parent = Some(p);
        self.db.node_mut(int_ts).set_bool("VpiSigned", is_signed);
        self.db.node_mut(rhs).parent = Some(p);
        let int_rts = self.wrap_ref_typespec(int_ts, p);
        {
            let pn = self.db.node_mut(p);
            pn.set_string("VpiName", name);
            if is_local {
                pn.set_bool("VpiLocalParam", true);
            }
            pn.set_bool("VpiSigned", is_signed);
            pn.set_int("VpiSize", psize);
            pn.set_ref("Typespec", int_rts);
            pn.set_ref("Expr", rhs);
        }
        let pa = self.db.create(UhdmObjectType::ParamAssign);
        self.db.node_mut(pa).parent = Some(parent);
        self.set_loc_token(pa, tok, sm);
        self.db.node_mut(pa).set_ref("Lhs", p);
        self.db.node_mut(pa).set_ref("Rhs", rhs);
        self.db.node_mut(parent).add_list_ref("Param_assigns", pa);
        self.db.node_mut(parent).add_list_ref("Parameters", p);
        scope.decls.insert(name.to_string(), p);
    }

    fn elaborate_data_decl(
        &mut self,
        dd: &DataDeclarationSyntax,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) {
        let ts = self.lower_typespec(Some(&dd.type_), scope, Some(parent), sm, "");
        for decl in dd.declarators.nodes() {
            let name = decl.name.value_text().to_string();
            let sig = self.create_signal(
                &name,
                ts,
                &decl.dimensions,
                false,
                scope,
                parent,
                Some(&decl.name),
                sm,
            );
            if dd.modifiers.iter().any(|m| m.kind==TokenKind::ConstKeyword) {
                self.db.node_mut(sig).set_bool("VpiConstantVariable",true);
            }
            self.attach_attributes(sig, &dd.attributes, scope, sm);
            if let Some(init) = &decl.initializer {
                let expr = self.lower_expr(&init.expr, scope, sig, sm);
                self.db.node_mut(sig).set_ref("Expr", expr);
            }
        }
    }

    // Net controls use Exprs and driver controls use Delay. Preserve
    // both stages, including unsupported multi-value syntax for diagnostics.
    fn attach_driver_delay(
        &mut self, owner: UhdmNodeId, delay: Option<&SyntaxNode>,
        scope: &mut ScopeContext, sm: &SourceManager, net: bool,
    ) {
        let Some(delay) = delay else { return };
        let control = self.db.create(UhdmObjectType::DelayControl);
        self.db.node_mut(control).parent = Some(owner);
        self.set_loc(control, delay, sm);
        if net && self.db.node(owner).object_type() != UhdmObjectType::LogicNet {
            let n = self.db.node(control);
            let message = format!("VFE_UNSUPPORTED_NET_DELAY {}:{} requires a packed logic net",
                                  n.file, n.line_no);
            self.db.add_elaboration_error(message);
            return;
        }
        self.db.node_mut(control).set_string("VpiDelay", delay.to_source_string().trim_start());
        if let SyntaxNode::Delay(dc) = delay {
            let value = self.lower_expr(&dc.delay_value, scope, control, sm);
            self.db.node_mut(control).set_ref("Delay", value);
        }
        if net {
            self.db.node_mut(owner).add_list_ref("Exprs", control);
        } else {
            self.db.node_mut(owner).set_ref("Delay", control);
        }
    }

    fn elaborate_net_decl(
        &mut self,
        nd: &NetDeclarationSyntax,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) {
        let ts = self.lower_typespec(Some(&nd.type_), scope, Some(parent), sm, "");
        for decl in nd.declarators.nodes() {
            let name = decl.name.value_text().to_string();
            let sig = self.create_signal(
                &name,
                ts,
                &decl.dimensions,
                true,
                scope,
                parent,
                Some(&decl.name),
                sm,
            );
            self.attach_attributes(sig, &nd.attributes, scope, sm);
            self.attach_driver_delay(sig, nd.delay.as_deref(), scope, sm, true);
            if let Some(init) = &decl.initializer {
                self.pending_net_inits.push((
                    parent,
                    sig,
                    name,
                    init.expr.as_ref().clone(),
                    decl.name.clone(),
                ));
            }
        }
    }

    fn flush_pending_net_inits(
        &mut self,
        owner: UhdmNodeId,
        scope: &mut ScopeContext,
        sm: &SourceManager,
    ) {
        let mut remaining = Vec::new();
        let pending = std::mem::take(&mut self.pending_net_inits);
        for (item_owner, sig, name, rhs_expr, loc_tok) in pending {
            if item_owner != owner {
                remaining.push((item_owner, sig, name, rhs_expr, loc_tok));
                continue;
            }
            let ca = self.db.create(UhdmObjectType::ContAssign);
            self.db.node_mut(ca).parent = Some(owner);
            self.set_loc_token(ca, &loc_tok, sm);
            self.db.node_mut(ca).set_bool("VpiNetDeclAssign", true);
            let lhs = self.db.create(UhdmObjectType::RefObj);
            self.db.node_mut(lhs).parent = Some(ca);
            self.db.node_mut(lhs).set_string("VpiName", &name);
            self.db.node_mut(lhs).set_ref("Actual_group", sig);
            let rhs = self.lower_expr(&rhs_expr, scope, ca, sm);
            self.db.node_mut(ca).set_ref("Lhs", lhs);
            self.db.node_mut(ca).set_ref("Rhs", rhs);
            self.db.node_mut(owner).add_list_ref("Cont_assigns", ca);
        }
        self.pending_net_inits = remaining;
    }

    fn is_known_in_scope(&self, name: &str, scope: &ScopeContext) -> bool {
        scope.lookup_decl(name).is_some()
            || scope.lookup_param(name).is_some()
            || scope.lookup_wide_param(name).is_some()
            || scope.lookup_const_array(name).is_some()
            || self.top_func_decls.contains_key(name)
            || scope.lookup_typedef(name).is_some()
            || scope.lookup_string_param(name).is_some()
            || scope.lookup_iface_array(name).is_some()
            || self.interfaces.contains_key(name)
    }

    fn ensure_implicit_net_expr(
        &mut self,
        expr: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) {
        if let SyntaxNode::IdentifierName(id) = expr {
            let nm = id.identifier.value_text();
            let is_child_mod = self
                .db
                .node(parent)
                .get_list_field("Modules")
                .iter()
                .any(|&cid| self.db.node(cid).get_string_field("VpiName") == Some(nm));
            if !nm.is_empty() && !is_child_mod && !self.is_known_in_scope(nm, scope) {
                let ts = self.db.create(UhdmObjectType::LogicTypespec);
                self.db.node_mut(ts).parent = Some(parent);
                let net = self.db.create(UhdmObjectType::LogicNet);
                self.db.node_mut(net).parent = Some(parent);
                self.set_loc_token(net, &id.identifier, sm);
                self.db.node_mut(net).set_string("VpiName", nm);
                self.db.node_mut(net).set_int("VpiNetType", VPI_WIRE as i64);
                let ia_rts = self.wrap_ref_typespec(ts, net);
                self.db.node_mut(net).set_ref("Typespec", ia_rts);
                self.db.node_mut(net).set_int("VpiSize", 1);
                self.db.node_mut(parent).add_list_ref("Nets", net);
                scope.decls.insert(nm.to_string(), net);
                scope.var_typespecs.insert(nm.to_string(), ts);
            }
        }
    }

    fn collect_hier_inst_names(members: &SyntaxList<SyntaxNode>, out: &mut HashSet<String>) {
        for mem in members.iter() {
            match mem {
                SyntaxNode::GenerateRegion(gr) => {
                    Self::collect_hier_inst_names(&gr.members, out);
                }
                SyntaxNode::HierarchyInstantiation(hi) => {
                    for inst in hi.instances.nodes() {
                        if let Some(decl) = &inst.decl {
                            out.insert(decl.name.value_text().to_string());
                        }
                    }
                }
                _ => {}
            }
        }
    }

    fn predeclare_implicit_port_nets_hi(
        &mut self,
        hi: &HierarchyInstantiationSyntax,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
        inst_names: &HashSet<String>,
    ) {
        for inst in hi.instances.nodes() {
            for conn in inst.connections.nodes() {
                let port_expr = match conn {
                    SyntaxNode::NamedPortConnection(nc) => {
                        nc.expr.as_deref().and_then(Self::unwrap_prop_expr)
                    }
                    SyntaxNode::OrderedPortConnection(oc) => Self::unwrap_prop_expr(&oc.expr),
                    _ => None,
                };
                if let Some(pe) = port_expr {
                    if let SyntaxNode::IdentifierName(id) = pe {
                        if inst_names.contains(id.identifier.value_text()) {
                            continue;
                        }
                    }
                    self.ensure_implicit_net_expr(pe, scope, parent, sm);
                }
            }
        }
    }

    fn predeclare_implicit_port_nets_inner(
        &mut self,
        members: &SyntaxList<SyntaxNode>,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
        inst_names: &HashSet<String>,
    ) {
        for mem in members.iter() {
            match mem {
                SyntaxNode::GenerateRegion(gr) => {
                    self.predeclare_implicit_port_nets_inner(
                        &gr.members,
                        scope,
                        parent,
                        sm,
                        inst_names,
                    );
                }
                SyntaxNode::HierarchyInstantiation(hi) => {
                    self.predeclare_implicit_port_nets_hi(hi, scope, parent, sm, inst_names);
                }
                _ => {}
            }
        }
    }

    fn predeclare_implicit_port_nets(
        &mut self,
        members: &SyntaxList<SyntaxNode>,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) {
        let mut inst_names = HashSet::new();
        Self::collect_hier_inst_names(members, &mut inst_names);
        self.predeclare_implicit_port_nets_inner(members, scope, parent, sm, &inst_names);
    }

    fn elaborate_func_task(
        &mut self,
        fd: &FunctionDeclarationSyntax,
        outer_scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) {
        let is_task = fd.kind == SyntaxKind::TaskDeclaration;
        let tf = self.db.create(if is_task {
            UhdmObjectType::Task
        } else {
            UhdmObjectType::Function
        });
        self.db.node_mut(tf).parent = Some(parent);
        let fname = match fd.prototype.name.as_ref() {
            SyntaxNode::IdentifierName(id) => id.identifier.value_text().to_string(),
            other => other.to_source_string().trim().to_string(),
        };
        self.db.node_mut(tf).set_string("VpiName", &fname);
        self.set_loc(tf, &fd.prototype.name, sm);

        let mut fscope = outer_scope.child();
        if !is_task {
            let rts = self.lower_typespec(Some(&fd.prototype.return_type), &mut fscope, Some(tf), sm, "");
            if self.db.node(rts).object_type() != UhdmObjectType::VoidTypespec {
                let rvar = self.db.create(self.var_type_for_typespec(rts));
                self.db.node_mut(rvar).parent = Some(tf);
                self.db.node_mut(rvar).set_string("VpiName", &fname);
                let rvar_rts = self.wrap_ref_typespec(rts, rvar);
                self.db.node_mut(rvar).set_ref("Typespec", rvar_rts);
                self.db.node_mut(tf).set_ref("Return", rvar);
                fscope.decls.insert(fname.clone(), rvar);
                fscope.var_typespecs.insert(fname.clone(), rts);
            }
        }

        if let Some(pl) = &fd.prototype.port_list {
            // IEEE 1800 §13.3/§13.5: a port with neither direction nor type inherits both from the previous port.
            let mut last_dir: u32 = VPI_INPUT as u32;
            let mut last_dt: Option<&SyntaxNode> = None;
            for p in pl.ports.nodes() {
                if let SyntaxNode::FunctionPort(fp) = p {
                    let pname = fp.declarator.name.value_text().to_string();
                    let has_dir = fp.direction.kind != TokenKind::Unknown;
                    let plain_implicit = match fp.data_type.as_deref() {
                        None => true,
                        Some(SyntaxNode::ImplicitType(imp)) => {
                            imp.dimensions.is_empty() && imp.signing.kind == TokenKind::Unknown
                        }
                        _ => false,
                    };
                    let eff_dt: Option<&SyntaxNode> = if !has_dir && plain_implicit && last_dt.is_some() {
                        last_dt
                    } else {
                        fp.data_type.as_deref()
                    };
                    last_dt = eff_dt;
                    let pts = self.lower_typespec(
                        eff_dt,
                        &mut fscope,
                        Some(tf),
                        sm,
                        "",
                    );
                    let io = self.db.create(UhdmObjectType::IoDecl);
                    self.db.node_mut(io).parent = Some(tf);
                    self.set_loc_token(io, &fp.declarator.name, sm);
                    let dir = if has_dir {
                        Self::vpi_direction(fp.direction.kind) as u32
                    } else {
                        last_dir
                    };
                    last_dir = dir;
                    self.db.node_mut(io).set_string("VpiName", &pname);
                    self.db.node_mut(io).set_int("VpiDirection", dir as i64);
                    let io_rts = self.wrap_ref_typespec(pts, io);
                    self.db.node_mut(io).set_ref("Typespec", io_rts);
                    // Preserve the declaration default even when no call site is visible yet.
                    if let Some(init) = &fp.declarator.initializer {
                        let expr = self.lower_expr(&init.expr, &mut fscope, io, sm);
                        self.db.node_mut(io).set_ref("Expr", expr);
                    }
                    self.db.node_mut(tf).add_list_ref("Io_decls", io);
                    fscope.decls.insert(pname.clone(), io);
                    fscope.var_typespecs.insert(pname, pts);
                }
            }
        }

        let body = self.db.create(UhdmObjectType::Begin);
        self.db.node_mut(body).parent = Some(tf);
        for item in fd.items.iter() {
            match item {
                SyntaxNode::DataDeclaration(dd) => {
                    self.elaborate_data_decl(dd, &mut fscope, tf, sm);
                }
                SyntaxNode::PortDeclaration(pd) => {
                    let (dir, dt) = match pd.header.as_ref() {
                        SyntaxNode::VariablePortHeader(vph) => (
                            if vph.direction.kind != TokenKind::Unknown {
                                Self::vpi_direction(vph.direction.kind)
                            } else {
                                VPI_INPUT
                            },
                            Some(vph.data_type.as_ref()),
                        ),
                        SyntaxNode::NetPortHeader(nph) => (
                            if nph.direction.kind != TokenKind::Unknown {
                                Self::vpi_direction(nph.direction.kind)
                            } else {
                                VPI_INPUT
                            },
                            Some(nph.data_type.as_ref()),
                        ),
                        _ => (VPI_INPUT, None),
                    };
                    let pts = self.lower_typespec(dt, &mut fscope, Some(tf), sm, "");
                    for decl in pd.declarators.nodes() {
                        let pname = decl.name.value_text().to_string();
                        let io = self.db.create(UhdmObjectType::IoDecl);
                        self.db.node_mut(io).parent = Some(tf);
                        self.set_loc_token(io, &decl.name, sm);
                        self.db.node_mut(io).set_string("VpiName", &pname);
                        self.db.node_mut(io).set_int("VpiDirection", dir as i64);
                        let io_rts = self.wrap_ref_typespec(pts, io);
                        self.db.node_mut(io).set_ref("Typespec", io_rts);
                        self.db.node_mut(tf).add_list_ref("Io_decls", io);
                        fscope.decls.insert(pname.clone(), io);
                        fscope.var_typespecs.insert(pname, pts);
                    }
                }
                _ => {
                    if let Some(st) = self.lower_stmt(item, &mut fscope, body, sm) {
                        self.db.node_mut(body).add_list_ref("Stmts", st);
                    }
                }
            }
        }
        self.db.node_mut(tf).set_ref("Stmt", body);
        self.db.node_mut(parent).add_list_ref("Task_funcs", tf);
        outer_scope.decls.insert(fname, tf);
    }

    fn elaborate_members(
        &mut self,
        members: &SyntaxList<SyntaxNode>,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        hier_path: &str,
        sm: &SourceManager,
        depth: usize,
    ) {
        self.predeclare_implicit_port_nets(members, scope, parent, sm);
        for mem in members.iter() {
            if let SyntaxNode::LetDeclaration(ld) = mem {
                let name = ld.identifier.value_text().to_string();
                if !name.is_empty() {
                    if let Some(mid) = self.current_module_id {
                        self.mod_let_decls
                            .entry(mid)
                            .or_default()
                            .insert(name, std::rc::Rc::new(ld.as_ref().clone()));
                    }
                }
            }
        }
        for mem in members.iter() {
            if let SyntaxNode::SequenceDeclaration(sd) = mem {
                let name = sd.name.value_text().to_string();
                if !name.is_empty() {
                    if let Some(mid) = self.current_module_id {
                        self.mod_seq_decls
                            .entry(mid)
                            .or_default()
                            .insert(name.clone(), std::rc::Rc::new(sd.as_ref().clone()));
                    }
                    if sd.port_list.is_some() {
                        continue;
                    }
                    let sdecl = self.db.create(UhdmObjectType::SequenceDecl);
                    self.db.node_mut(sdecl).parent = Some(parent);
                    self.set_loc(sdecl, mem, sm);
                    self.db.node_mut(sdecl).set_string("VpiName", &name);
                    let full = if hier_path.is_empty() {
                        name.clone()
                    } else {
                        format!("{hier_path}.{name}")
                    };
                    self.db.node_mut(sdecl).set_string("VpiFullName", &full);
                    self.attach_attributes(sdecl, &sd.attributes, scope, sm);
                    let seq_expr = self.lower_property_expr(&sd.seq_expr, scope, sdecl, sm);
                    self.db
                        .node_mut(sdecl)
                        .set_ref("Sequence_expr_multiclock_group", seq_expr);
                    self.db
                        .node_mut(parent)
                        .add_list_ref("Sequence_decls", sdecl);
                    scope.decls.insert(name, sdecl);
                }
            }
        }
        for mem in members.iter() {
            if let SyntaxNode::PropertyDeclaration(pd) = mem {
                let name = pd.name.value_text().to_string();
                if !name.is_empty() {
                    if let Some(mid) = self.current_module_id {
                        self.mod_prop_decls
                            .entry(mid)
                            .or_default()
                            .insert(name.clone(), std::rc::Rc::new(pd.as_ref().clone()));
                    }
                    if pd.port_list.is_some() {
                        continue;
                    }
                    let pdecl = self.db.create(UhdmObjectType::PropertyDecl);
                    self.db.node_mut(pdecl).parent = Some(parent);
                    self.set_loc(pdecl, mem, sm);
                    self.db.node_mut(pdecl).set_string("VpiName", &name);
                    let full = if hier_path.is_empty() {
                        name.clone()
                    } else {
                        format!("{hier_path}.{name}")
                    };
                    self.db.node_mut(pdecl).set_string("VpiFullName", &full);
                    self.attach_attributes(pdecl, &pd.attributes, scope, sm);
                    let pspec = self.lower_property_spec(&pd.property_spec, scope, pdecl, sm);
                    self.db.node_mut(pdecl).set_ref("Property_spec", pspec);
                    self.db
                        .node_mut(parent)
                        .add_list_ref("Property_decls", pdecl);
                    scope.decls.insert(name, pdecl);
                }
            }
        }
        for mem in members.iter() {
            self.elaborate_one_member(mem, scope, parent, hier_path, sm, depth);
        }
    }

    fn elaborate_one_member(
        &mut self,
        mem: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        hier_path: &str,
        sm: &SourceManager,
        depth: usize,
    ) {
        match mem {
            SyntaxNode::CheckerDeclaration(chk) => {
                let cname = chk.name.value_text().to_string();
                if !cname.is_empty() {
                    scope.checkers.insert(cname);
                }
            }
            SyntaxNode::SpecifyBlock(sb) => {
                for item in sb.items.iter() {
                    let SyntaxNode::SystemTimingCheck(stc) = item else {
                        continue;
                    };
                    let tc_name = stc.name.value_text();
                    if tc_name != "$setuphold" && tc_name != "$recrem" {
                        continue;
                    }
                    for (ai, arg) in stc.args.nodes().enumerate() {
                        if !(7..=8).contains(&ai) {
                            continue;
                        }
                        if let SyntaxNode::ExpressionTimingCheckArg(ea) = arg {
                            if let SyntaxNode::IdentifierName(_) = ea.expr.as_ref() {
                                self.ensure_implicit_net_expr(&ea.expr, scope, parent, sm);
                            }
                        }
                    }
                }
            }
            SyntaxNode::ContinuousAssign(ca) => {
                for expr in ca.assignments.nodes() {
                    if let SyntaxNode::BinaryExpression(b) = expr {
                        self.ensure_implicit_net_expr(&b.left, scope, parent, sm);
                        let node = self.db.create(UhdmObjectType::ContAssign);
                        self.db.node_mut(node).parent = Some(parent);
                        self.set_loc(node, expr, sm);
                        self.attach_driver_delay(node, ca.delay.as_deref(), scope, sm, false);
                        let lhs = self.lower_expr(&b.left, scope, node, sm);
                        let rhs = self.lower_expr(&b.right, scope, node, sm);
                        self.db.node_mut(node).set_ref("Lhs", lhs);
                        self.db.node_mut(node).set_ref("Rhs", rhs);
                        self.db.node_mut(parent).add_list_ref("Cont_assigns", node);
                    }
                }
            }
            SyntaxNode::ProceduralBlock(pb) => {
                self.elaborate_procedural_block(pb, scope, parent, sm);
            }
            SyntaxNode::ConcurrentAssertionMember(cam) => {
                let node = self.lower_concurrent_assertion(
                    &cam.statement,
                    Some(&cam.attributes),
                    mem,
                    scope,
                    parent,
                    sm,
                );
                self.db.node_mut(parent).add_list_ref("Assertions", node);
            }
            SyntaxNode::ClockingDeclaration(cd) => {
                if cd.global_or_default.kind == TokenKind::DefaultKeyword
                    || (cd.global_or_default.kind == TokenKind::GlobalKeyword
                        && scope.default_clocking_event.is_none())
                {
                    scope.default_clocking_event = Some((*cd.event).clone());
                }
            }
            SyntaxNode::DefaultDisableDeclaration(dd) => {
                scope.default_disable_expr = Some((*dd.expr).clone());
            }
            SyntaxNode::HierarchyInstantiation(hi) => {
                self.elaborate_hierarchy_inst(hi, scope, parent, hier_path, sm, depth);
            }
            SyntaxNode::GenerateRegion(gr) => {
                self.elaborate_members(&gr.members, scope, parent, hier_path, sm, depth);
            }
            SyntaxNode::GenerateBlock(gb) => {
                self.elaborate_generate_block(gb, scope, parent, hier_path, sm, depth);
            }
            SyntaxNode::IfGenerate(ig) => {
                self.elaborate_if_generate(ig, scope, parent, hier_path, sm, depth);
            }
            SyntaxNode::LoopGenerate(lg) => {
                self.elaborate_loop_generate(lg, scope, parent, hier_path, sm, depth);
            }
            SyntaxNode::CaseGenerate(cg) => {
                self.elaborate_case_generate(cg, scope, parent, hier_path, sm, depth);
            }
            _ => {}
        }
    }

    fn elaborate_procedural_block(
        &mut self,
        pb: &ProceduralBlockSyntax,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) {
        let proc = match pb.kind {
            SyntaxKind::InitialBlock => self.db.create(UhdmObjectType::Initial),
            SyntaxKind::FinalBlock => self.db.create(UhdmObjectType::FinalStmt),
            _ => {
                let a = self.db.create(UhdmObjectType::Always);
                let atype = match pb.kind {
                    SyntaxKind::AlwaysCombBlock => VPI_ALWAYS_COMB,
                    SyntaxKind::AlwaysFFBlock => VPI_ALWAYS_FF,
                    SyntaxKind::AlwaysLatchBlock => VPI_ALWAYS_LATCH,
                    _ => VPI_ALWAYS,
                };
                self.db.node_mut(a).set_int("VpiAlwaysType", atype as i64);
                a
            }
        };
        self.db.node_mut(proc).parent = Some(parent);
        self.set_loc_token(proc, &pb.keyword, sm);
        self.attach_attributes(proc, &pb.attributes, scope, sm);
        if let Some(st) = self.lower_stmt(&pb.statement, scope, proc, sm) {
            self.db.node_mut(proc).set_ref("Stmt", st);
        }
        self.db.node_mut(parent).add_list_ref("Process", proc);
    }

    fn find_hi_inst_in_members(
        members: &'a SyntaxList<SyntaxNode>,
        target_name: &str,
    ) -> Option<(&'a HierarchyInstantiationSyntax, &'a HierarchicalInstanceSyntax)> {
        for mem in members.iter() {
            match mem {
                SyntaxNode::HierarchyInstantiation(hi) => {
                    for inst in hi.instances.nodes() {
                        if let Some(d) = &inst.decl {
                            if d.name.value_text() == target_name {
                                return Some((hi, inst));
                            }
                        }
                    }
                }
                SyntaxNode::GenerateRegion(gr) => {
                    if let Some(r) = Self::find_hi_inst_in_members(&gr.members, target_name) {
                        return Some(r);
                    }
                }
                SyntaxNode::GenerateBlock(gb) => {
                    if let Some(r) = Self::find_hi_inst_in_members(&gb.members, target_name) {
                        return Some(r);
                    }
                }
                _ => {}
            }
        }
        None
    }

    fn collect_target_iface_ports(&self, target_def: ModuleDef<'a>) -> Vec<(String, String)> {
        let mut res = Vec::new();
        let Some(ports_node) = &target_def.decl.header.ports else {
            return res;
        };
        match ports_node.as_ref() {
            SyntaxNode::AnsiPortList(apl) => {
                for p in apl.ports.nodes() {
                    if let SyntaxNode::ImplicitAnsiPort(iap) = p {
                        if let SyntaxNode::InterfacePortHeader(iph) = iap.header.as_ref() {
                            let iname = iph.name_or_keyword.value_text().to_string();
                            if self.interfaces.contains_key(&iname) {
                                res.push((iap.declarator.name.value_text().to_string(), iname));
                            }
                        } else if let SyntaxNode::VariablePortHeader(vph) = iap.header.as_ref() {
                            if vph.direction.kind == TokenKind::Unknown
                                && vph.var_keyword.kind == TokenKind::Unknown
                            {
                                if let Some(iname) =
                                    self.extract_iface_from_data_type(&vph.data_type)
                                {
                                    res.push((iap.declarator.name.value_text().to_string(), iname));
                                }
                            }
                        }
                    }
                }
            }
            SyntaxNode::NonAnsiPortList(napl) => {
                let mut port_ifaces: HashMap<String, String> = HashMap::new();
                for mem in target_def.decl.members.iter() {
                    match mem {
                        SyntaxNode::PortDeclaration(pd) => {
                            if let SyntaxNode::InterfacePortHeader(iph) = pd.header.as_ref() {
                                let iname = iph.name_or_keyword.value_text().to_string();
                                if self.interfaces.contains_key(&iname) {
                                    for decl in pd.declarators.nodes() {
                                        port_ifaces.insert(
                                            decl.name.value_text().to_string(),
                                            iname.clone(),
                                        );
                                    }
                                }
                            }
                        }
                        SyntaxNode::DataDeclaration(dd) => {
                            if let Some(iname) = self.extract_iface_from_data_type(&dd.type_) {
                                for decl in dd.declarators.nodes() {
                                    port_ifaces.insert(
                                        decl.name.value_text().to_string(),
                                        iname.clone(),
                                    );
                                }
                            }
                        }
                        _ => {}
                    }
                }
                for p in napl.ports.nodes() {
                    let pname = match p {
                        SyntaxNode::ImplicitNonAnsiPort(inap) => {
                            if let SyntaxNode::PortReference(pr) = inap.expr.as_ref() {
                                pr.name.value_text().to_string()
                            } else {
                                continue;
                            }
                        }
                        SyntaxNode::ExplicitNonAnsiPort(enap) => enap.name.value_text().to_string(),
                        _ => continue,
                    };
                    if let Some(iname) = port_ifaces.get(&pname) {
                        res.push((pname, iname.clone()));
                    }
                }
            }
            _ => {}
        }
        res
    }

    fn resolve_hi_param_map(
        &mut self,
        hi: &HierarchyInstantiationSyntax,
        target_def: ModuleDef<'a>,
        eval_scope: &ScopeContext,
    ) -> HashMap<String, (i64, Option<ConstBits>)> {
        let mut pos_vals: Vec<(i64, Option<ConstBits>)> = Vec::new();
        let mut named_vals: HashMap<String, (i64, Option<ConstBits>)> = HashMap::new();
        if let Some(pva) = &hi.parameters {
            for pa in pva.parameters.nodes() {
                match pa {
                    SyntaxNode::OrderedParamAssignment(oa) => {
                        if let Some(bv) = self.eval_const_bits(&oa.expr, eval_scope, None, 0) {
                            pos_vals.push((bv.to_i64(), Some(bv)));
                        } else if let Some(v) = self.eval_const(&oa.expr, eval_scope) {
                            pos_vals.push((v, None));
                        } else {
                            pos_vals.push((0, None));
                        }
                    }
                    SyntaxNode::NamedParamAssignment(na) => {
                        if let Some(e) = &na.expr {
                            let pn = na.name.value_text().to_string();
                            if let Some(bv) = self.eval_const_bits(e, eval_scope, None, 0) {
                                named_vals.insert(pn, (bv.to_i64(), Some(bv)));
                            } else if let Some(v) = self.eval_const(e, eval_scope) {
                                named_vals.insert(pn, (v, None));
                            }
                        }
                    }
                    _ => {}
                }
            }
        }
        let mut result = named_vals;
        let mut pidx = 0usize;
        if let Some(plist) = &target_def.decl.header.parameters {
            for pnode in plist.declarations.nodes() {
                if let SyntaxNode::ParameterDeclaration(pd) = pnode {
                    if pd.keyword.kind == TokenKind::LocalParamKeyword {
                        continue;
                    }
                    for decl in pd.declarators.nodes() {
                        let pn = decl.name.value_text().to_string();
                        if !result.contains_key(&pn) && pidx < pos_vals.len() {
                            result.insert(pn, pos_vals[pidx]);
                        }
                        pidx += 1;
                    }
                }
            }
        }
        for mem in target_def.decl.members.iter() {
            if let SyntaxNode::ParameterDeclarationStatement(pds) = mem {
                if let SyntaxNode::ParameterDeclaration(pd) = pds.parameter.as_ref() {
                    if pd.keyword.kind == TokenKind::LocalParamKeyword {
                        continue;
                    }
                    for decl in pd.declarators.nodes() {
                        let pn = decl.name.value_text().to_string();
                        if !result.contains_key(&pn) && pidx < pos_vals.len() {
                            result.insert(pn, pos_vals[pidx]);
                        }
                        pidx += 1;
                    }
                }
            }
        }
        result
    }

    fn resolve_actual_iface_params(
        &mut self,
        actual_expr: &SyntaxNode,
        iface_name: &str,
        parent: UhdmNodeId,
        hier_path: &str,
        scope: &ScopeContext,
    ) -> Option<HashMap<String, (i64, Option<ConstBits>)>> {
        let mut parts = Vec::new();
        if !self.collect_dotted_parts_eval(actual_expr, scope, &mut parts) || parts.is_empty() {
            return None;
        }
        if parts.len() >= 2 {
            if let Some(&idef) = self.interfaces.get(iface_name) {
                let last = parts.last().map(|s| s.as_str()).unwrap_or("");
                if Self::interface_has_modport(idef, last) {
                    parts.pop();
                }
            }
        }
        if parts.len() == 1 {
            if let Some(p) = scope.lookup_iface_inst_params(&parts[0]) {
                return Some(p);
            }
        }
        let full_hier = format!("{hier_path}.{}", parts.join("."));
        if let Some(p) = self.iface_inst_params_by_hier.get(&full_hier) {
            return Some(p.clone());
        }
        let parent_def_name = self
            .db
            .node(parent)
            .get_string_field("VpiDefName")
            .and_then(|s| s.strip_prefix("work@"))
            .map(str::to_string)?;
        let mut cur_def = *self.modules.get(&parent_def_name)?;
        let mut cur_scope = scope.clone();
        for (i, part) in parts.iter().enumerate() {
            let base = part.split('[').next().unwrap_or(part);
            let (hi, _) = Self::find_hi_inst_in_members(&cur_def.decl.members, base)?;
            let sub_type = hi.type_.value_text();
            if i + 1 == parts.len() {
                let &idef = self.interfaces.get(sub_type)?;
                let ov = self.resolve_hi_param_map(hi, idef, &cur_scope);
                let iscope = self.eval_iface_scope_params(idef, Some(&ov));
                let mut out = HashMap::new();
                for (k, v) in iscope.params {
                    let wb = iscope.wide_params.get(&k).copied();
                    out.insert(k, (v, wb));
                }
                return Some(out);
            }
            let &mdef = self.modules.get(sub_type)?;
            let ov = self.resolve_hi_param_map(hi, mdef, &cur_scope);
            let mut next_scope = ScopeContext {
                typedefs: self.top_typedefs.clone(),
                enum_consts: self.top_enum_consts.clone(),
                wide_params: self.top_wide_params.clone(),
                struct_members: self.top_struct_members.clone(),
                ..ScopeContext::default()
            };
            for (k, (v, wb_opt)) in ov {
                next_scope.params.insert(k.clone(), v);
                next_scope.wide_params.insert(
                    k,
                    wb_opt.unwrap_or_else(|| ConstBits::from_i64(v, 32, true)),
                );
            }
            cur_def = mdef;
            cur_scope = next_scope;
        }
        None
    }

    fn wire_interface_port_conn(
        &mut self,
        ifinfo: &IfacePortInfo,
        actual_expr: Option<&SyntaxNode>,
        fallback_name: &str,
        scope: &ScopeContext,
        sm: &SourceManager,
    ) {
        let mut base_parts: Vec<String> = Vec::new();
        if let Some(e) = actual_expr {
            if let Some(inner) = Self::unwrap_prop_expr(e) {
                if !self.collect_dotted_parts_eval(inner, scope, &mut base_parts) {
                    let s = inner.to_source_string().trim().to_string();
                    if !s.is_empty() {
                        base_parts = s.split('.').map(|p| p.trim().to_string()).collect();
                    }
                }
            }
        } else if !fallback_name.is_empty() {
            base_parts.push(fallback_name.to_string());
        }
        if base_parts.is_empty() {
            return;
        }
        // Strip trailing modport qualifier (e.g. `u_tl.dev` -> `u_tl`) when it matches a modport on the interface
        if base_parts.len() >= 2 {
            if let Some(&idef) = self.interfaces.get(&ifinfo.iface_name) {
                let last = base_parts.last().map(|s| s.as_str()).unwrap_or("");
                if Self::interface_has_modport(idef, last) {
                    base_parts.pop();
                }
            }
        }
        let actual_array_idxs = if ifinfo.indices.is_some() && base_parts.len() == 1 {
            scope.lookup_iface_array(&base_parts[0]).map(|(_, idxs)| idxs)
        } else {
            None
        };
        let allowed_mp_members = if base_parts.len() == 1 {
            let base_root = base_parts[0].split('[').next().unwrap_or(&base_parts[0]);
            scope.lookup_iface_port_mp_members(base_root)
        } else {
            None
        };
        for (opt_fidx, mname, pid) in &ifinfo.expanded {
            if let Some(allowed) = allowed_mp_members {
                if !allowed.contains(mname) {
                    continue;
                }
            }
            let mut full_parts = base_parts.clone();
            if let (Some(fidx), Some(fidxs), Some(aidxs)) =
                (*opt_fidx, &ifinfo.indices, &actual_array_idxs)
            {
                if let Some(pos) = fidxs.iter().position(|&x| x == fidx) {
                    if let Some(&aidx) = aidxs.get(pos) {
                        if let Some(last) = full_parts.last_mut() {
                            last.push_str(&format!("[{aidx}]"));
                        }
                    }
                }
            }
            full_parts.push(mname.clone());
            let hp = self.db.create(UhdmObjectType::HierPath);
            self.db.node_mut(hp).parent = Some(*pid);
            if let Some(e) = actual_expr {
                self.set_loc(hp, e, sm);
            }
            self.db
                .node_mut(hp)
                .set_string("VpiFullName", full_parts.join("."));
            for (i, part) in full_parts.iter().enumerate() {
                let ro = self.db.create(UhdmObjectType::RefObj);
                self.db.node_mut(ro).parent = Some(hp);
                self.db.node_mut(ro).set_string("VpiName", part);
                if i == 0 {
                    if let Some(decl_id) = scope.lookup_decl(part) {
                        self.db.node_mut(ro).set_ref("Actual_group", decl_id);
                    }
                }
                self.db.node_mut(hp).add_list_ref("Path_elems", ro);
            }
            self.db.node_mut(*pid).set_ref("High_conn", hp);
        }
    }

    fn elaborate_hierarchy_inst(
        &mut self,
        hi: &HierarchyInstantiationSyntax,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        hier_path: &str,
        sm: &SourceManager,
        depth: usize,
    ) {
        if depth >= self.opts.max_hierarchy_depth {
            return;
        }
        let target_name = hi.type_.value_text().to_string();
        let (target_def, is_iface) = if let Some(&d) = self.modules.get(&target_name) {
            (d, false)
        } else if let Some(&d) = self.interfaces.get(&target_name) {
            (d, true)
        } else {
            if !self.known_non_modules.contains(&target_name) && !scope.has_checker(&target_name) {
                self.db
                    .add_elaboration_error(format!("unknown module '{target_name}'"));
            }
            return;
        };

        let mut named_ov = HashMap::new();
        let mut pos_ov = Vec::new();
        let mut named_str_ov: HashMap<String, String> = HashMap::new();
        let mut pos_str_ov: Vec<Option<String>> = Vec::new();
        let mut named_bits_ov: HashMap<String, ConstBits> = HashMap::new();
        let mut pos_bits_ov: Vec<Option<ConstBits>> = Vec::new();
        let mut named_type_ov = HashMap::new();
        let mut pos_type_ov: Vec<Option<UhdmNodeId>> = Vec::new();
        if let Some(pva) = &hi.parameters {
            for pa in pva.parameters.nodes() {
                match pa {
                    SyntaxNode::OrderedParamAssignment(oa) => {
                        if let Some(sv) = self.eval_const_string(&oa.expr, scope) {
                            pos_ov.push(0);
                            pos_str_ov.push(Some(sv));
                            pos_bits_ov.push(None);
                            pos_type_ov.push(None);
                        } else if let Some(bv) = self.eval_const_bits(&oa.expr, scope, None, 0) {
                            pos_ov.push(bv.to_i64());
                            pos_str_ov.push(None);
                            pos_bits_ov.push(Some(bv));
                            pos_type_ov.push(None);
                        } else if let Some(v) = self.eval_const(&oa.expr, scope) {
                            pos_ov.push(v);
                            pos_str_ov.push(None);
                            pos_bits_ov.push(None);
                            pos_type_ov.push(None);
                        } else if let Some(ts) =
                            self.try_resolve_type_expr(&oa.expr, scope, Some(parent), sm)
                        {
                            pos_ov.push(0);
                            pos_str_ov.push(None);
                            pos_bits_ov.push(None);
                            pos_type_ov.push(Some(ts));
                        }
                    }
                    SyntaxNode::NamedParamAssignment(na) => {
                        if let Some(e) = &na.expr {
                            let pname = na.name.value_text().to_string();
                            if let Some(sv) = self.eval_const_string(e, scope) {
                                named_str_ov.insert(pname, sv);
                            } else if let Some(bv) = self.eval_const_bits(e, scope, None, 0) {
                                named_ov.insert(pname.clone(), bv.to_i64());
                                named_bits_ov.insert(pname, bv);
                            } else if let Some(v) = self.eval_const(e, scope) {
                                named_ov.insert(pname, v);
                            } else if let Some(ts) =
                                self.try_resolve_type_expr(e, scope, Some(parent), sm)
                            {
                                named_type_ov.insert(pname, ts);
                            }
                        }
                    }
                    _ => {}
                }
            }
        }

        let target_iface_ports = if !is_iface {
            self.collect_target_iface_ports(target_def)
        } else {
            Vec::new()
        };

        for inst in hi.instances.nodes() {
            let iname = inst
                .decl
                .as_ref()
                .map(|d| d.name.value_text().to_string())
                .unwrap_or_else(|| target_name.clone());

            if is_iface {
                if let Some(arr_indices) = inst
                    .decl
                    .as_ref()
                    .and_then(|d| self.eval_unpacked_dim_indices(&d.dimensions, scope))
                {
                    scope
                        .iface_arrays
                        .insert(iname.clone(), (target_name.clone(), arr_indices.clone()));
                    let empty_iface_ov = HashMap::new();
                    for idx in arr_indices {
                        let elem_iname = format!("{iname}[{idx}]");
                        let child_hier = format!("{hier_path}.{elem_iname}");
                        let sub_mod = self.elaborate_module(
                            target_def,
                            &elem_iname,
                            &child_hier,
                            &named_ov,
                            &pos_ov,
                            &named_str_ov,
                            &pos_str_ov,
                            &named_bits_ov,
                            &pos_bits_ov,
                            &named_type_ov,
                            &pos_type_ov,
                            &empty_iface_ov,
                            false,
                            parent,
                            scope,
                            depth + 1,
                        );
                        self.db.node_mut(parent).add_list_ref("Modules", sub_mod);
                    }
                    continue;
                }
            }

            let mut iface_port_param_ov: HashMap<String, HashMap<String, (i64, Option<ConstBits>)>> =
                HashMap::new();
            if !target_iface_ports.is_empty() {
                let mut by_port: HashMap<&str, &str> = HashMap::new();
                for (pn, itype) in &target_iface_ports {
                    by_port.insert(pn.as_str(), itype.as_str());
                }
                let mut ord_iface_idx = 0usize;
                for conn in inst.connections.nodes() {
                    match conn {
                        SyntaxNode::NamedPortConnection(nc) => {
                            let pn = nc.name.value_text();
                            if let Some(&itype) = by_port.get(pn) {
                                if let Some(inner) =
                                    nc.expr.as_deref().and_then(Self::unwrap_prop_expr)
                                {
                                    if let Some(p) = self.resolve_actual_iface_params(
                                        inner, itype, parent, hier_path, scope,
                                    ) {
                                        iface_port_param_ov.insert(pn.to_string(), p);
                                    }
                                }
                            }
                        }
                        SyntaxNode::OrderedPortConnection(oc) => {
                            if let Some((pn, itype)) = target_iface_ports.get(ord_iface_idx) {
                                if let Some(inner) = Self::unwrap_prop_expr(&oc.expr) {
                                    if let Some(p) = self.resolve_actual_iface_params(
                                        inner, itype, parent, hier_path, scope,
                                    ) {
                                        iface_port_param_ov.insert(pn.clone(), p);
                                    }
                                }
                            }
                            ord_iface_idx += 1;
                        }
                        _ => {}
                    }
                }
            }

            let child_hier = format!("{hier_path}.{iname}");
            let sub_mod = self.elaborate_module(
                target_def,
                &iname,
                &child_hier,
                &named_ov,
                &pos_ov,
                &named_str_ov,
                &pos_str_ov,
                &named_bits_ov,
                &pos_bits_ov,
                &named_type_ov,
                &pos_type_ov,
                &iface_port_param_ov,
                false,
                parent,
                scope,
                depth + 1,
            );

            // Wire port High_conn connections
            let sub_ports: Vec<UhdmNodeId> =
                self.db.node(sub_mod).get_list_field("Ports").to_vec();
            let mut port_by_name: HashMap<String, UhdmNodeId> = HashMap::new();
            for &pid in &sub_ports {
                if let Some(pn) = self.db.node(pid).get_string_field("VpiName") {
                    port_by_name.insert(pn.to_string(), pid);
                }
            }
            let sub_iface_ports = self.iface_ports.get(&sub_mod).cloned().unwrap_or_default();
            let sub_logical_ports = self.logical_ports.get(&sub_mod).cloned();

            let mut conn_idx = 0usize;
            for conn in inst.connections.nodes() {
                match conn {
                    SyntaxNode::NamedPortConnection(nc) => {
                        let pname = nc.name.value_text().to_string();
                        if let Some(ifinfo) = sub_iface_ports.get(&pname) {
                            self.wire_interface_port_conn(
                                ifinfo,
                                nc.expr.as_deref(),
                                &pname,
                                scope,
                                sm,
                            );
                        } else if let Some(&pid) = port_by_name.get(&pname) {
                            if let Some(e) = &nc.expr {
                                if let Some(inner) = Self::unwrap_prop_expr(e) {
                                    let hc = self.lower_expr(inner, scope, pid, sm);
                                    self.db.node_mut(pid).set_ref("High_conn", hc);
                                }
                            } else if let Some(decl_id) = scope.lookup_decl(&pname) {
                                let hc = self.db.create(UhdmObjectType::RefObj);
                                self.db.node_mut(hc).parent = Some(pid);
                                self.db.node_mut(hc).set_string("VpiName", &pname);
                                self.db.node_mut(hc).set_ref("Actual_group", decl_id);
                                self.db.node_mut(pid).set_ref("High_conn", hc);
                            }
                        }
                    }
                    SyntaxNode::OrderedPortConnection(oc) => {
                        if let Some(ref lports) = sub_logical_ports {
                            if let Some(lp) = lports.get(conn_idx) {
                                match lp {
                                    LogicalPort::Scalar(pid) => {
                                        if let Some(inner) = Self::unwrap_prop_expr(&oc.expr) {
                                            let hc = self.lower_expr(inner, scope, *pid, sm);
                                            self.db.node_mut(*pid).set_ref("High_conn", hc);
                                        }
                                    }
                                    LogicalPort::Interface(pname) => {
                                        if let Some(ifinfo) = sub_iface_ports.get(pname) {
                                            self.wire_interface_port_conn(
                                                ifinfo,
                                                Some(&oc.expr),
                                                pname,
                                                scope,
                                                sm,
                                            );
                                        }
                                    }
                                }
                            }
                        } else if conn_idx < sub_ports.len() {
                            let pid = sub_ports[conn_idx];
                            if let Some(inner) = Self::unwrap_prop_expr(&oc.expr) {
                                let hc = self.lower_expr(inner, scope, pid, sm);
                                self.db.node_mut(pid).set_ref("High_conn", hc);
                            }
                        }
                        conn_idx += 1;
                    }
                    SyntaxNode::WildcardPortConnection(_) => {
                        for (pname, ifinfo) in &sub_iface_ports {
                            if ifinfo
                                .expanded
                                .iter()
                                .all(|(_, _, pid)| self.db.node(*pid).get_ref_field("High_conn").is_none())
                            {
                                self.wire_interface_port_conn(ifinfo, None, pname, scope, sm);
                            }
                        }
                        for &pid in &sub_ports {
                            if self.db.node(pid).get_ref_field("High_conn").is_none() {
                                let pname = self
                                    .db
                                    .node(pid)
                                    .get_string_field("VpiName")
                                    .unwrap_or("")
                                    .to_string();
                                if let Some(decl_id) = scope.lookup_decl(&pname) {
                                    let hc = self.db.create(UhdmObjectType::RefObj);
                                    self.db.node_mut(hc).parent = Some(pid);
                                    self.db.node_mut(hc).set_string("VpiName", &pname);
                                    self.db.node_mut(hc).set_ref("Actual_group", decl_id);
                                    self.db.node_mut(pid).set_ref("High_conn", hc);
                                }
                            }
                        }
                    }
                    _ => {}
                }
            }

            // IEEE 1800 §23.2.2.2: bind ANSI default values on unconnected input ports
            for &pid in &sub_ports {
                if self.db.node(pid).get_ref_field("High_conn").is_none() {
                    if let Some(&(def_expr, def_sm)) = self.port_defaults.get(&pid) {
                        let hc = self.lower_expr(def_expr, scope, pid, def_sm);
                        self.db.node_mut(pid).set_ref("High_conn", hc);
                    }
                }
            }

            self.db.node_mut(parent).add_list_ref("Modules", sub_mod);
        }
    }

    fn next_gen_name(&mut self, branch: &SyntaxNode) -> String {
        if let SyntaxNode::GenerateBlock(gb) = branch {
            if let Some(bn) = &gb.begin_name {
                let s = bn.name.value_text();
                if !s.is_empty() {
                    return s.to_string();
                }
            }
            if let Some(lb) = &gb.label {
                let s = lb.name.value_text();
                if !s.is_empty() {
                    return s.to_string();
                }
            }
        }
        self.gen_counter += 1;
        format!("genblk{}", self.gen_counter)
    }

    fn elaborate_generate_block(
        &mut self,
        gb: &GenerateBlockSyntax,
        outer_scope: &ScopeContext,
        parent: UhdmNodeId,
        hier_path: &str,
        sm: &SourceManager,
        depth: usize,
    ) {
        let mut gscope = outer_scope.child();
        let bname = gb
            .begin_name
            .as_ref()
            .map(|n| n.name.value_text().to_string())
            .or_else(|| gb.label.as_ref().map(|l| l.name.value_text().to_string()))
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| {
                self.gen_counter += 1;
                format!("genblk{}", self.gen_counter)
            });
        let next_hier = format!("{hier_path}.{bname}");
        let gsa = self.db.create(UhdmObjectType::GenScopeArray);
        self.db.node_mut(gsa).parent = Some(parent);
        self.set_loc_token(gsa, &gb.begin, sm);
        self.db.node_mut(gsa).set_string("VpiName", &bname);
        self.db.node_mut(gsa).set_string("VpiFullName", &next_hier);
        self.db
            .node_mut(parent)
            .add_list_ref("Gen_scope_arrays", gsa);

        let gs = self.db.create(UhdmObjectType::GenScope);
        self.db.node_mut(gs).parent = Some(gsa);
        self.set_loc_token(gs, &gb.begin, sm);
        self.db.node_mut(gs).set_string("VpiName", &bname);
        self.db.node_mut(gs).set_string("VpiFullName", &next_hier);
        self.db.node_mut(gsa).add_list_ref("Gen_scopes", gs);

        self.predeclare_implicit_port_nets(&gb.members, &mut gscope, gs, sm);
        for m in gb.members.iter() {
            self.elaborate_generate_member(m, &mut gscope, gs, &next_hier, sm, depth);
        }
        self.flush_pending_net_inits(gs, &mut gscope, sm);
    }

    fn elaborate_generate_member(
        &mut self,
        mem: &SyntaxNode,
        scope: &mut ScopeContext,
        gs: UhdmNodeId,
        hier_path: &str,
        sm: &SourceManager,
        depth: usize,
    ) {
        match mem {
            SyntaxNode::GenerateBlock(gb) => {
                for m in gb.members.iter() {
                    self.elaborate_generate_member(m, scope, gs, hier_path, sm, depth);
                }
            }
            SyntaxNode::DataDeclaration(dd) => self.elaborate_data_decl(dd, scope, gs, sm),
            SyntaxNode::NetDeclaration(nd) => self.elaborate_net_decl(nd, scope, gs, sm),
            SyntaxNode::TypedefDeclaration(td) => {
                let tname = td.name.value_text().to_string();
                let ts = self.lower_typespec(Some(&td.type_), scope, Some(gs), sm, &tname);
                scope.typedefs.insert(tname, ts);
                self.db.node_mut(gs).add_list_ref("Typespecs", ts);
            }
            SyntaxNode::LetDeclaration(ld) => {
                let lname = ld.identifier.value_text().to_string();
                if !lname.is_empty() {
                    if let Some(mid) = self.current_module_id {
                        self.mod_let_decls
                            .entry(mid)
                            .or_default()
                            .insert(lname, std::rc::Rc::new(ld.as_ref().clone()));
                    }
                }
            }
            SyntaxNode::ParameterDeclarationStatement(pds) => {
                if let SyntaxNode::ParameterDeclaration(pd) = pds.parameter.as_ref() {
                    let is_local = pd.keyword.kind == TokenKind::LocalParamKeyword;
                    for decl in pd.declarators.nodes() {
                        let pname = decl.name.value_text().to_string();
                        if let Some(init) = &decl.initializer {
                            if let Some(sv) = self.eval_const_string(&init.expr, scope) {
                                scope.string_params.insert(pname, sv);
                                continue;
                            }
                            if let Some(bv) = self.eval_const_bits(&init.expr, scope, None, 0) {
                                self.emit_param(
                                    gs,
                                    &pname,
                                    bv.to_i64(),
                                    Some(&bv),
                                    is_local,
                                    &decl.name,
                                    scope,
                                    sm,
                                );
                                continue;
                            }
                        }
                        let val = decl
                            .initializer
                            .as_ref()
                            .and_then(|init| self.eval_const(&init.expr, scope))
                            .unwrap_or(0);
                        self.emit_param(gs, &pname, val, None, is_local, &decl.name, scope, sm);
                    }
                }
            }
            _ => self.elaborate_one_member(mem, scope, gs, hier_path, sm, depth),
        }
    }

    fn elaborate_if_generate(
        &mut self,
        ig: &IfGenerateSyntax,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        hier_path: &str,
        sm: &SourceManager,
        depth: usize,
    ) {
        let cond = self.eval_const(&ig.condition, scope).unwrap_or(0);
        let chosen = if cond != 0 {
            Some(ig.block.as_ref())
        } else {
            ig.else_clause.as_ref().map(|e| e.clause.as_ref())
        };
        if let Some(branch) = chosen {
            if let SyntaxNode::IfGenerate(nested_ig) = branch {
                self.elaborate_if_generate(nested_ig, scope, parent, hier_path, sm, depth);
                return;
            }
            let bname = self.next_gen_name(branch);
            let next_hier = format!("{hier_path}.{bname}");
            let gsa = self.db.create(UhdmObjectType::GenScopeArray);
            self.db.node_mut(gsa).parent = Some(parent);
            self.set_loc_token(gsa, &ig.keyword, sm);
            self.db.node_mut(gsa).set_string("VpiName", &bname);
            self.db.node_mut(gsa).set_string("VpiFullName", &next_hier);
            self.db
                .node_mut(parent)
                .add_list_ref("Gen_scope_arrays", gsa);

            let gs = self.db.create(UhdmObjectType::GenScope);
            self.db.node_mut(gs).parent = Some(gsa);
            self.set_loc(gs, branch, sm);
            self.db.node_mut(gs).set_string("VpiName", &bname);
            self.db.node_mut(gs).set_string("VpiFullName", &next_hier);
            self.db.node_mut(gsa).add_list_ref("Gen_scopes", gs);

            let mut bscope = scope.child();
            self.elaborate_generate_member(branch, &mut bscope, gs, &next_hier, sm, depth + 1);
            self.flush_pending_net_inits(gs, &mut bscope, sm);
        }
    }

    fn elaborate_loop_generate(
        &mut self,
        lg: &LoopGenerateSyntax,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        hier_path: &str,
        sm: &SourceManager,
        depth: usize,
    ) {
        let Some(init_val) = self.eval_const(&lg.initial_expr, scope) else {
            return;
        };
        let var_name = lg.identifier.value_text().to_string();
        let bname = self.next_gen_name(&lg.block);

        let gsa = self.db.create(UhdmObjectType::GenScopeArray);
        self.db.node_mut(gsa).parent = Some(parent);
        self.set_loc_token(gsa, &lg.keyword, sm);
        self.db.node_mut(gsa).set_string("VpiName", &bname);
        self.db
            .node_mut(gsa)
            .set_string("VpiFullName", format!("{hier_path}.{bname}"));
        self.db
            .node_mut(parent)
            .add_list_ref("Gen_scope_arrays", gsa);

        let mut cur = init_val;
        for _ in 0..self.opts.max_generate_iterations {
            let mut iter_scope = scope.child();
            iter_scope.params.insert(var_name.clone(), cur);
            if self.eval_const(&lg.stop_expr, &iter_scope).unwrap_or(0) == 0 {
                break;
            }
            let gs = self.db.create(UhdmObjectType::GenScope);
            self.db.node_mut(gs).parent = Some(gsa);
            self.set_loc(gs, &lg.block, sm);
            let sname = format!("{bname}[{cur}]");
            let iter_hier = format!("{hier_path}.{sname}");
            self.db.node_mut(gs).set_string("VpiName", &sname);
            self.db.node_mut(gs).set_string("VpiFullName", &iter_hier);
            self.db.node_mut(gs).set_bool("VpiArrayMember", true);
            let idx_c = self.make_uint_const(cur, 32);
            self.db.node_mut(idx_c).parent = Some(gs);
            self.db.node_mut(gs).set_ref("VpiIndex", idx_c);
            self.db.node_mut(gsa).add_list_ref("Gen_scopes", gs);

            // Emit synthetic genvar parameter with lexical source coordinates
            let p = self.db.create(UhdmObjectType::Parameter);
            self.db.node_mut(p).parent = Some(gs);
            self.set_loc_token(p, &lg.identifier, sm);
            self.db.node_mut(p).set_string("VpiName", &var_name);
            self.db.node_mut(p).set_bool("VpiLocalParam", true);
            let pa = self.db.create(UhdmObjectType::ParamAssign);
            self.db.node_mut(pa).parent = Some(gs);
            self.set_loc_token(pa, &lg.identifier, sm);
            let rhs = self.make_uint_const(cur, 32);
            self.db.node_mut(rhs).parent = Some(pa);
            self.db.node_mut(pa).set_ref("Lhs", p);
            self.db.node_mut(pa).set_ref("Rhs", rhs);
            self.db.node_mut(gs).add_list_ref("Param_assigns", pa);
            iter_scope.decls.insert(var_name.clone(), p);

            self.elaborate_generate_member(&lg.block, &mut iter_scope, gs, &iter_hier, sm, depth + 1);
            self.flush_pending_net_inits(gs, &mut iter_scope, sm);

            let next = match lg.iteration_expr.as_ref() {
                SyntaxNode::BinaryExpression(b) => match b.kind {
                    SyntaxKind::AssignmentExpression => self.eval_const(&b.right, &iter_scope),
                    SyntaxKind::AddAssignmentExpression => {
                        self.eval_const(&b.right, &iter_scope).map(|r| cur + r)
                    }
                    SyntaxKind::SubtractAssignmentExpression => {
                        self.eval_const(&b.right, &iter_scope).map(|r| cur - r)
                    }
                    _ => None,
                },
                SyntaxNode::PostfixUnaryExpression(pu) => match pu.kind {
                    SyntaxKind::PostincrementExpression => Some(cur + 1),
                    SyntaxKind::PostdecrementExpression => Some(cur - 1),
                    _ => None,
                },
                SyntaxNode::PrefixUnaryExpression(pu) => match pu.kind {
                    SyntaxKind::UnaryPreincrementExpression => Some(cur + 1),
                    SyntaxKind::UnaryPredecrementExpression => Some(cur - 1),
                    _ => None,
                },
                _ => None,
            };
            let Some(nv) = next else { break };
            cur = nv;
        }
    }

    fn elaborate_case_generate(
        &mut self,
        cg: &CaseGenerateSyntax,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        hier_path: &str,
        sm: &SourceManager,
        depth: usize,
    ) {
        let Some(sel) = self.eval_const(&cg.condition, scope) else {
            return;
        };
        let mut matched: Option<&SyntaxNode> = None;
        let mut default_clause: Option<&SyntaxNode> = None;
        for item in cg.items.iter() {
            match item {
                SyntaxNode::StandardCaseItem(sc) => {
                    for expr in sc.expressions.nodes() {
                        if self.eval_const(expr, scope) == Some(sel) {
                            matched = Some(sc.clause.as_ref());
                            break;
                        }
                    }
                    if matched.is_some() {
                        break;
                    }
                }
                SyntaxNode::DefaultCaseItem(dc) => {
                    default_clause = Some(dc.clause.as_ref());
                }
                _ => {}
            }
        }
        if let Some(clause) = matched.or(default_clause) {
            let bname = self.next_gen_name(clause);
            let next_hier = format!("{hier_path}.{bname}");
            let gsa = self.db.create(UhdmObjectType::GenScopeArray);
            self.db.node_mut(gsa).parent = Some(parent);
            self.set_loc_token(gsa, &cg.keyword, sm);
            self.db.node_mut(gsa).set_string("VpiName", &bname);
            self.db.node_mut(gsa).set_string("VpiFullName", &next_hier);
            self.db
                .node_mut(parent)
                .add_list_ref("Gen_scope_arrays", gsa);

            let gs = self.db.create(UhdmObjectType::GenScope);
            self.db.node_mut(gs).parent = Some(gsa);
            self.set_loc(gs, clause, sm);
            self.db.node_mut(gs).set_string("VpiName", &bname);
            self.db.node_mut(gs).set_string("VpiFullName", &next_hier);
            self.db.node_mut(gsa).add_list_ref("Gen_scopes", gs);

            let mut bscope = scope.child();
            self.elaborate_generate_member(clause, &mut bscope, gs, &next_hier, sm, depth + 1);
            self.flush_pending_net_inits(gs, &mut bscope, sm);
        }
    }

    // A bare guard cannot be deferred as an unresolved RefObj.
    fn production_guard(&mut self, expr: &SyntaxNode, scope: &ScopeContext, sm: &SourceManager) -> Option<()> {
        if let SyntaxNode::IdentifierName(id) = expr {
            let name = id.identifier.value_text();
            if scope.lookup_decl(name).is_none() && self.eval_const(expr, scope).is_none() {
                let loc = self.db.create(UhdmObjectType::UnsupportedExpr);
                self.set_loc(loc, expr, sm);
                let n = self.db.node(loc);
                let msg = format!("VFE_RS_GUARD {}:{} unresolved production guard {name}", n.file, n.line_no);
                self.db.add_elaboration_error(msg);
                return None;
            }
        }
        Some(())
    }

    // Expand only a bounded tree. Each call gets a fresh subtree, so
    // repeated actions have independent parents and execute in order.
    fn expand_production(
        &mut self,
        name: &str,
        defs: &HashMap<String, &ProductionSyntax>,
        active: &mut HashSet<String>,
        budget: &mut usize,
        scope: &mut ScopeContext,
        owner: UhdmNodeId,
        sm: &SourceManager,
    ) -> Option<UhdmNodeId> {
        let def = *defs.get(name)?;
        if active.len() >= 32 || !active.insert(name.to_owned()) ||
            def.data_type.is_some() || def.port_list.is_some() {
            return None;
        }
        *budget = budget.checked_sub(1)?;
        let count = def.rules.nodes().count();
        if count == 0 { return None; }
        let choice = count > 1;
        let root = self.db.create(if choice { UhdmObjectType::CaseStmt } else { UhdmObjectType::Begin });
        self.db.node_mut(root).parent = Some(owner);
        self.set_loc_token(root, &def.name, sm);
        if choice { self.db.node_mut(root).set_int("VpiRandType", 2); }
        for rule in def.rules.nodes() {
            let wc = rule.weight_clause.as_deref();
            if rule.rand_join.is_some() || wc.is_some_and(|w| !choice || w.code_block.is_some()) {
                return None;
            }
            let mut body = root;
            if choice {
                let arm = self.db.create(UhdmObjectType::CaseItem);
                self.db.node_mut(arm).parent = Some(root);
                self.set_loc_token(arm, &def.name, sm);
                let weight = if let Some(w) = wc {
                    self.lower_expr(&w.weight, scope, arm, sm)
                } else {
                    self.make_int_const(1, 32)
                };
                self.db.node_mut(weight).parent = Some(arm);
                self.db.node_mut(arm).add_list_ref("VpiExprs", weight);
                body = self.db.create(UhdmObjectType::Begin);
                self.db.node_mut(body).parent = Some(arm);
                self.set_loc_token(body, &def.name, sm);
                self.db.node_mut(arm).set_ref("Stmt", body);
                self.db.node_mut(root).add_list_ref("Case_items", arm);
            }
            for part in rule.prods.iter() {
                *budget = budget.checked_sub(1)?;
                let mut invoke = |this: &mut Self, call: &RsProdItemSyntax, parent, scope: &mut ScopeContext| {
                    if call.arg_list.is_some() { return None; }
                    this.expand_production(call.name.value_text(), defs, active, budget, scope, parent, sm)
                };
                let node = match part {
                    SyntaxNode::RsCodeBlock(block) => {
                        for action in block.items.iter() {
                            if let SyntaxNode::ConditionalStatement(c) = action {
                                let pred = c.predicate.conditions.nodes().next()?;
                                self.production_guard(&pred.expr, scope, sm)?;
                                if !matches!(c.statement.as_ref(), SyntaxNode::ExpressionStatement(_)) ||
                                    c.else_clause.as_ref().is_some_and(|alt|
                                        !matches!(alt.clause.as_ref(), SyntaxNode::ExpressionStatement(_))) {
                                    return None;
                                }
                            } else if !matches!(action, SyntaxNode::ExpressionStatement(_)) {
                                return None;
                            }
                            *budget = budget.checked_sub(1)?;
                            let a = self.lower_stmt(action, scope, body, sm)?;
                            self.db.node_mut(body).add_list_ref("Stmts", a);
                        }
                        continue;
                    }
                    SyntaxNode::RsProdItem(call) => invoke(self, call, body, scope)?,
                    SyntaxNode::RsRepeat(_) | SyntaxNode::RsIfElse(_) => {
                        let (kind, expr, call, alt) = match part {
                            SyntaxNode::RsRepeat(rep) => (UhdmObjectType::Repeat, &rep.expr, &rep.item, None),
                            SyntaxNode::RsIfElse(c) => (
                                if c.else_clause.is_some() { UhdmObjectType::IfElse } else { UhdmObjectType::IfStmt },
                                &c.condition, &c.if_item, c.else_clause.as_deref()),
                            _ => unreachable!(),
                        };
                        let n = self.db.create(kind);
                        self.db.node_mut(n).parent = Some(body);
                        self.set_loc(n, part, sm);
                        self.production_guard(expr, scope, sm)?;
                        let cond = self.lower_expr(expr, scope, n, sm);
                        self.db.node_mut(n).set_ref("VpiCondition", cond);
                        let yes = invoke(self, call, n, scope)?;
                        self.db.node_mut(n).set_ref("VpiStmt", yes);
                        if let Some(a) = alt {
                            let no = invoke(self, &a.item, n, scope)?;
                            self.db.node_mut(n).set_ref("VpiElseStmt", no);
                        }
                        n
                    }
                    _ => return None,
                };
                self.db.node_mut(body).add_list_ref("Stmts", node);
            }
        }
        active.remove(name);
        Some(root)
    }

    fn lower_stmt(
        &mut self,
        stmt: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> Option<UhdmNodeId> {
        match stmt {
            SyntaxNode::RandSequenceStatement(seq) => {
                let mut defs = HashMap::new();
                let mut first = seq.first_production.value_text();
                let mut valid = true;
                for def in seq.productions.iter() {
                    if first.is_empty() { first = def.name.value_text(); }
                    valid &= defs.insert(def.name.value_text().to_string(), def).is_none();
                }
                let mut budget = 4096;
                if valid {
                    if let Some(n) = self.expand_production(first, &defs, &mut HashSet::new(),
                        &mut budget, scope, parent, sm) {
                        return Some(n);
                    }
                }
                let bad = self.db.create(UhdmObjectType::UnsupportedStmt);
                self.db.node_mut(bad).parent = Some(parent);
                self.set_loc(bad, stmt, sm);
                let n = self.db.node(bad);
                let message = format!("VFE_UNSUPPORTED_RANDSEQUENCE {}:{} expected finite parameterless productions with expression actions (depth 32, budget 4096)", n.file, n.line_no);
                self.db.add_elaboration_error(message);
                Some(bad)
            }
            SyntaxNode::EmptyStatement(_) => None,
            // Operand-free child controls still affect parent execution.
            SyntaxNode::WaitForkStatement(_) | SyntaxNode::DisableForkStatement(_) => {
                let kind = if matches!(stmt, SyntaxNode::WaitForkStatement(_)) {
                    UhdmObjectType::WaitFork
                } else {
                    UhdmObjectType::DisableFork
                };
                let node = self.db.create(kind);
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, stmt, sm);
                Some(node)
            }
            SyntaxNode::BlockStatement(bs) => {
                let is_named = bs.block_name.is_some() || bs.label.is_some();
                // Parallel block identity and its barrier must survive packing.
                let parallel = bs.kind == SyntaxKind::ParallelBlockStatement;
                let b = self.db.create(match (parallel, is_named) {
                    (true, true) => UhdmObjectType::NamedFork,
                    (true, false) => UhdmObjectType::ForkStmt,
                    (false, true) => UhdmObjectType::NamedBegin,
                    (false, false) => UhdmObjectType::Begin,
                });
                if parallel {
                    let mode = match bs.end.kind {
                        TokenKind::JoinNoneKeyword => VPI_JOIN_NONE,
                        TokenKind::JoinAnyKeyword => VPI_JOIN_ANY,
                        _ => VPI_JOIN,
                    };
                    self.db.node_mut(b).set_int("VpiJoinType", mode as i64);
                }
                self.db.node_mut(b).parent = Some(parent);
                self.set_loc(b, stmt, sm);
                if let Some(bn) = &bs.block_name {
                    self.db
                        .node_mut(b)
                        .set_string("VpiName", bn.name.value_text());
                } else if let Some(lbl) = &bs.label {
                    self.db
                        .node_mut(b)
                        .set_string("VpiName", lbl.name.value_text());
                }
                let mut bscope = scope.child();
                for item in bs.items.iter() {
                    if let SyntaxNode::DataDeclaration(dd) = item {
                        self.elaborate_data_decl(dd, &mut bscope, b, sm);
                    } else if let Some(lowered) = self.lower_stmt(item, &mut bscope, b, sm) {
                        self.db.node_mut(b).add_list_ref("Stmts", lowered);
                    }
                }
                Some(b)
            }
            SyntaxNode::TimingControlStatement(tcs) => {
                if let SyntaxNode::Delay(dc) = tcs.timing_control.as_ref() {
                    let node = self.db.create(UhdmObjectType::DelayControl);
                    self.db.node_mut(node).parent = Some(parent);
                    self.set_loc(node, stmt, sm);
                    self.db
                        .node_mut(node)
                        .set_string("VpiDelay", format!("#{}", dc.delay_value.to_source_string()));
                    let d = self.lower_expr(&dc.delay_value, scope, node, sm);
                    self.db.node_mut(node).set_ref("Delay", d);
                    if let Some(body) = self.lower_stmt(&tcs.statement, scope, node, sm) {
                        self.db.node_mut(node).set_ref("Stmt", body);
                    }
                    return Some(node);
                }
                let ec = self.db.create(UhdmObjectType::EventControl);
                self.db.node_mut(ec).parent = Some(parent);
                self.set_loc(ec, stmt, sm);
                match tcs.timing_control.as_ref() {
                    SyntaxNode::EventControlWithExpression(ecwe) => {
                        if let Some(cond) = self.lower_event_expr(&ecwe.expr, scope, ec, sm) {
                            self.db.node_mut(ec).set_ref("VpiCondition", cond);
                        }
                    }
                    SyntaxNode::EventControl(ecn) => {
                        let cond = self.lower_expr(&ecn.event_name, scope, ec, sm);
                        self.db.node_mut(ec).set_ref("VpiCondition", cond);
                    }
                    _ => {}
                }
                if let Some(body) = self.lower_stmt(&tcs.statement, scope, ec, sm) {
                    self.db.node_mut(ec).set_ref("Stmt", body);
                }
                Some(ec)
            }
            SyntaxNode::ExpressionStatement(es) => self.lower_expr_stmt(&es.expr, scope, parent, sm),
            SyntaxNode::ConditionalStatement(cs) => {
                // Direct constant string equality needs no numeric sizing.
                let direct = |v: &SyntaxNode| matches!(v, SyntaxNode::IdentifierName(_))
                    || matches!(v, SyntaxNode::LiteralExpression(lit) if lit.kind == SyntaxKind::StringLiteralExpression);
                if let Some(first_cond) = cs.predicate.conditions.nodes().next()
                    .filter(|c| match c.expr.as_ref() {
                        SyntaxNode::IdentifierName(_) => true,
                        SyntaxNode::BinaryExpression(b) if matches!(b.kind, SyntaxKind::EqualityExpression | SyntaxKind::InequalityExpression) =>
                            direct(&b.left) && direct(&b.right) &&
                            self.eval_const_string(&b.left, scope).is_some() &&
                            self.eval_const_string(&b.right, scope).is_some(),
                        _ => false,
                    }) {
                    if let Some(cv) = self.eval_const(&first_cond.expr, scope) {
                        if cv != 0 {
                            return self.lower_stmt(&cs.statement, scope, parent, sm);
                        }
                        if let Some(ec) = &cs.else_clause {
                            return self.lower_stmt(&ec.clause, scope, parent, sm);
                        }
                        let n = self.db.create(UhdmObjectType::NullStmt);
                        self.db.node_mut(n).parent = Some(parent);
                        self.set_loc(n, stmt, sm);
                        return Some(n);
                    }
                }
                let has_else = cs.else_clause.is_some();
                let node = self.db.create(if has_else {
                    UhdmObjectType::IfElse
                } else {
                    UhdmObjectType::IfStmt
                });
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, stmt, sm);
                if matches!(
                    cs.unique_or_priority.kind,
                    TokenKind::UniqueKeyword | TokenKind::Unique0Keyword
                ) {
                    self.db
                        .node_mut(node)
                        .set_int("VpiQualifier", VPI_UNIQUE_QUALIFIER as i64);
                } else if cs.unique_or_priority.kind == TokenKind::PriorityKeyword {
                    self.db
                        .node_mut(node)
                        .set_int("VpiQualifier", VPI_PRIORITY_QUALIFIER as i64);
                }
                self.attach_attributes(node, &cs.attributes, scope, sm);
                if let Some(first_cond) = cs.predicate.conditions.nodes().next() {
                    let c = self.lower_expr(&first_cond.expr, scope, node, sm);
                    self.db.node_mut(node).set_ref("VpiCondition", c);
                }
                if let Some(ts) = self.lower_stmt(&cs.statement, scope, node, sm) {
                    self.db.node_mut(node).set_ref("VpiStmt", ts);
                }
                if let Some(ec) = &cs.else_clause {
                    if let Some(els) = self.lower_stmt(&ec.clause, scope, node, sm) {
                        self.db.node_mut(node).set_ref("VpiElseStmt", els);
                    }
                }
                Some(node)
            }
            SyntaxNode::CaseStatement(cs) => {
                let node = self.db.create(UhdmObjectType::CaseStmt);
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, stmt, sm);
                let ctype = if cs.matches_or_inside.kind == TokenKind::InsideKeyword {
                    VPI_CASE_INSIDE
                } else {
                    match cs.case_keyword.kind {
                        TokenKind::CaseXKeyword => VPI_CASE_X,
                        TokenKind::CaseZKeyword => VPI_CASE_Z,
                        _ => VPI_CASE_EXACT,
                    }
                };
                self.db.node_mut(node).set_int("VpiCaseType", ctype as i64);
                let (saw_full, saw_parallel) =
                    self.attach_attributes(node, &cs.attributes, scope, sm);
                let qual = match cs.unique_or_priority.kind {
                    TokenKind::UniqueKeyword | TokenKind::Unique0Keyword => VPI_UNIQUE_QUALIFIER,
                    TokenKind::PriorityKeyword => VPI_PRIORITY_QUALIFIER,
                    _ if saw_full && saw_parallel => VPI_UNIQUE_QUALIFIER,
                    _ if saw_full => VPI_PRIORITY_QUALIFIER,
                    _ => VPI_NO_QUALIFIER,
                };
                if qual != VPI_NO_QUALIFIER {
                    self.db
                        .node_mut(node)
                        .set_int("VpiQualifier", qual as i64);
                }
                let cond = self.lower_expr(&cs.expr, scope, node, sm);
                self.db.node_mut(node).set_ref("VpiCondition", cond);
                for item in cs.items.iter() {
                    match item {
                        SyntaxNode::StandardCaseItem(sc) => {
                            let ci = self.db.create(UhdmObjectType::CaseItem);
                            self.db.node_mut(ci).parent = Some(node);
                            self.set_loc(ci, item, sm);
                            for e in sc.expressions.nodes() {
                                if let SyntaxNode::ValueRangeExpression(vre) = e {
                                    // Preserve order and dynamic bounds without enumerating.
                                    let range = self.db.create(UhdmObjectType::Range);
                                    self.db.node_mut(range).parent = Some(ci);
                                    self.set_loc(range, e, sm);
                                    let lo = self.lower_expr(&vre.left, scope, range, sm);
                                    let hi = self.lower_expr(&vre.right, scope, range, sm);
                                    self.db.node_mut(range).set_ref("Left_expr", lo);
                                    self.db.node_mut(range).set_ref("Right_expr", hi);
                                    self.db.node_mut(ci).add_list_ref("VpiExprs", range);
                                } else {
                                    let ce = self.lower_expr(e, scope, ci, sm);
                                    self.db.node_mut(ci).add_list_ref("VpiExprs", ce);
                                }
                            }
                            if let Some(st) = self.lower_stmt(&sc.clause, scope, ci, sm) {
                                self.db.node_mut(ci).set_ref("Stmt", st);
                            }
                            self.db.node_mut(node).add_list_ref("Case_items", ci);
                        }
                        SyntaxNode::DefaultCaseItem(dc) => {
                            let ci = self.db.create(UhdmObjectType::CaseItem);
                            self.db.node_mut(ci).parent = Some(node);
                            self.set_loc(ci, item, sm);
                            if let Some(st) = self.lower_stmt(&dc.clause, scope, ci, sm) {
                                self.db.node_mut(ci).set_ref("Stmt", st);
                            }
                            self.db.node_mut(node).add_list_ref("Case_items", ci);
                        }
                        _ => {}
                    }
                }
                Some(node)
            }
            SyntaxNode::ForLoopStatement(fl) => {
                let node = self.db.create(UhdmObjectType::ForStmt);
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, stmt, sm);
                let mut lscope = scope.child();
                for init in fl.initializers.nodes() {
                    match init {
                        SyntaxNode::ForVariableDeclaration(fvd) => {
                            let ts = self.lower_typespec(
                                fvd.type_.as_deref(),
                                &mut lscope,
                                Some(node),
                                sm,
                                "",
                            );
                            let vname = fvd.declarator.name.value_text().to_string();
                            let sig = self.create_signal(
                                &vname,
                                ts,
                                &fvd.declarator.dimensions,
                                false,
                                &mut lscope,
                                node,
                                Some(&fvd.declarator.name),
                                sm,
                            );
                            if let Some(eq) = &fvd.declarator.initializer {
                                let a = self.db.create(UhdmObjectType::Assignment);
                                self.db.node_mut(a).parent = Some(node);
                                self.db.node_mut(a).set_bool("VpiBlocking", true);
                                let lhs = self.db.create(UhdmObjectType::RefObj);
                                self.db.node_mut(lhs).parent = Some(a);
                                self.db.node_mut(lhs).set_string("VpiName", &vname);
                                self.db.node_mut(lhs).set_ref("Actual_group", sig);
                                let rhs = self.lower_expr(&eq.expr, &mut lscope, a, sm);
                                self.db.node_mut(a).set_ref("Lhs", lhs);
                                self.db.node_mut(a).set_ref("Rhs", rhs);
                                self.db.node_mut(node).add_list_ref("VpiForInitStmts", a);
                            }
                        }
                        _ => {
                            if let Some(a) = self.lower_expr_stmt(init, &mut lscope, node, sm) {
                                self.db.node_mut(node).add_list_ref("VpiForInitStmts", a);
                            }
                        }
                    }
                }
                if let Some(stop) = &fl.stop_expr {
                    let c = self.lower_expr(stop, &mut lscope, node, sm);
                    self.db.node_mut(node).set_ref("VpiCondition", c);
                }
                for step in fl.steps.nodes() {
                    if let Some(st) = self.lower_expr_stmt(step, &mut lscope, node, sm) {
                        self.db.node_mut(node).add_list_ref("VpiForIncStmts", st);
                    }
                }
                if let Some(body) = self.lower_stmt(&fl.statement, &mut lscope, node, sm) {
                    self.db.node_mut(node).set_ref("VpiStmt", body);
                }
                Some(node)
            }
            SyntaxNode::LoopStatement(ls) => {
                let is_while = ls.repeat_or_while.kind == TokenKind::WhileKeyword;
                let node = self.db.create(if is_while {
                    UhdmObjectType::WhileStmt
                } else {
                    UhdmObjectType::Repeat
                });
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, stmt, sm);
                let c = self.lower_expr(&ls.expr, scope, node, sm);
                self.db.node_mut(node).set_ref("VpiCondition", c);
                if let Some(body) = self.lower_stmt(&ls.statement, scope, node, sm) {
                    self.db.node_mut(node).set_ref("VpiStmt", body);
                }
                Some(node)
            }
            SyntaxNode::ForeverStatement(fs) => {
                let node = self.db.create(UhdmObjectType::ForeverStmt);
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, stmt, sm);
                if let Some(body) = self.lower_stmt(&fs.statement, scope, node, sm) {
                    self.db.node_mut(node).set_ref("VpiStmt", body);
                }
                Some(node)
            }
            SyntaxNode::WaitStatement(wait) => {
                // Empty bodies still suspend on the predicate.
                let node = self.db.create(UhdmObjectType::WaitStmt);
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, stmt, sm);
                let condition = self.lower_expr(&wait.expr, scope, node, sm);
                self.db.node_mut(node).set_ref("VpiCondition", condition);
                if let Some(body) = self.lower_stmt(&wait.statement, scope, node, sm) {
                    self.db.node_mut(node).set_ref("VpiStmt", body);
                }
                Some(node)
            }
            SyntaxNode::DoWhileStatement(dw) => {
                let node = self.db.create(UhdmObjectType::DoWhile);
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, stmt, sm);
                let c = self.lower_expr(&dw.expr, scope, node, sm);
                self.db.node_mut(node).set_ref("VpiCondition", c);
                if let Some(body) = self.lower_stmt(&dw.statement, scope, node, sm) {
                    self.db.node_mut(node).set_ref("VpiStmt", body);
                }
                Some(node)
            }
            SyntaxNode::ReturnStatement(rs) => {
                let node = self.db.create(UhdmObjectType::ReturnStmt);
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, stmt, sm);
                if let Some(rv) = &rs.return_value {
                    let e = self.lower_expr(rv, scope, node, sm);
                    self.db.node_mut(node).set_ref("VpiCondition", e);
                }
                Some(node)
            }
            SyntaxNode::JumpStatement(js) => {
                let obj = if js.break_or_continue.kind == TokenKind::BreakKeyword {
                    UhdmObjectType::BreakStmt
                } else {
                    UhdmObjectType::ContinueStmt
                };
                let node = self.db.create(obj);
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, stmt, sm);
                Some(node)
            }
            SyntaxNode::ForeachLoopStatement(fe) => {
                let first_var = fe.loop_list.loop_variables.nodes().next();
                let Some(fv) = first_var else {
                    return self.lower_stmt(&fe.statement, scope, parent, sm);
                };
                let arr_name = match fe.loop_list.array_name.as_ref() {
                    SyntaxNode::IdentifierName(id) => id.identifier.value_text().to_string(),
                    other => other.to_source_string().trim().to_string(),
                };
                let (left_b, right_b) = if let Some(ad) = scope.lookup_array_dims(&arr_name) {
                    if !ad.dims.is_empty() {
                        (ad.dims[0].left, ad.dims[0].right)
                    } else {
                        (0, 0)
                    }
                } else if let Some(ts) = scope.lookup_var_typespec(&arr_name) {
                    self.typespec_bounds(ts)
                } else {
                    (0, 0)
                };
                let vname = match fv {
                    SyntaxNode::IdentifierName(id) => id.identifier.value_text().to_string(),
                    other => {
                        let t = other.to_source_string().trim().to_string();
                        if t.is_empty() { "_fe_i".to_string() } else { t }
                    }
                };
                let node = self.db.create(UhdmObjectType::ForStmt);
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, stmt, sm);
                let mut lscope = ScopeContext::child(scope);
                let mod_owner = self.current_module_id.unwrap_or(node);
                let int_ts = self.db.create(UhdmObjectType::IntTypespec);
                self.db.node_mut(int_ts).parent = Some(mod_owner);
                self.db.node_mut(int_ts).set_bool("VpiSigned", true);
                let empty_dims: SyntaxList<VariableDimensionSyntax> = SyntaxList::default();
                let sig = self.create_signal(
                    &vname,
                    int_ts,
                    &empty_dims,
                    false,
                    &mut lscope,
                    mod_owner,
                    None,
                    sm,
                );

                let init_a = self.db.create(UhdmObjectType::Assignment);
                self.db.node_mut(init_a).parent = Some(node);
                self.db.node_mut(init_a).set_bool("VpiBlocking", true);
                let init_lhs = self.db.create(UhdmObjectType::RefObj);
                self.db.node_mut(init_lhs).parent = Some(init_a);
                self.db.node_mut(init_lhs).set_string("VpiName", &vname);
                self.db.node_mut(init_lhs).set_ref("Actual_group", sig);
                let init_rhs = if left_b < 0 {
                    self.make_int_const(left_b, 32)
                } else {
                    self.make_uint_const(left_b, 32)
                };
                self.db.node_mut(init_rhs).parent = Some(init_a);
                self.db.node_mut(init_a).set_ref("Lhs", init_lhs);
                self.db.node_mut(init_a).set_ref("Rhs", init_rhs);
                self.db.node_mut(node).add_list_ref("VpiForInitStmts", init_a);
                self.db.node_mut(node).set_ref("VpiForInitStmt", init_a);

                let asc = left_b <= right_b;
                let cond = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(cond).parent = Some(node);
                self.db.node_mut(cond).set_int(
                    "VpiOpType",
                    if asc { VPI_LE_OP as i64 } else { VPI_GE_OP as i64 },
                );
                let cond_lhs = self.db.create(UhdmObjectType::RefObj);
                self.db.node_mut(cond_lhs).parent = Some(cond);
                self.db.node_mut(cond_lhs).set_string("VpiName", &vname);
                self.db.node_mut(cond_lhs).set_ref("Actual_group", sig);
                let bound_c = if right_b < 0 {
                    self.make_int_const(right_b, 32)
                } else {
                    self.make_uint_const(right_b, 32)
                };
                self.db.node_mut(bound_c).parent = Some(cond);
                self.db.node_mut(cond).add_list_ref("Operands", cond_lhs);
                self.db.node_mut(cond).add_list_ref("Operands", bound_c);
                self.db.node_mut(node).set_ref("VpiCondition", cond);

                let inc_a = self.db.create(UhdmObjectType::Assignment);
                self.db.node_mut(inc_a).parent = Some(node);
                self.db.node_mut(inc_a).set_bool("VpiBlocking", true);
                let inc_lhs = self.db.create(UhdmObjectType::RefObj);
                self.db.node_mut(inc_lhs).parent = Some(inc_a);
                self.db.node_mut(inc_lhs).set_string("VpiName", &vname);
                self.db.node_mut(inc_lhs).set_ref("Actual_group", sig);
                let step_op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(step_op).parent = Some(inc_a);
                self.db.node_mut(step_op).set_int(
                    "VpiOpType",
                    if asc { VPI_ADD_OP as i64 } else { VPI_SUB_OP as i64 },
                );
                let step_lhs = self.db.create(UhdmObjectType::RefObj);
                self.db.node_mut(step_lhs).parent = Some(step_op);
                self.db.node_mut(step_lhs).set_string("VpiName", &vname);
                self.db.node_mut(step_lhs).set_ref("Actual_group", sig);
                let one_c = self.make_uint_const(1, 32);
                self.db.node_mut(one_c).parent = Some(step_op);
                self.db.node_mut(step_op).add_list_ref("Operands", step_lhs);
                self.db.node_mut(step_op).add_list_ref("Operands", one_c);
                self.db.node_mut(inc_a).set_ref("Lhs", inc_lhs);
                self.db.node_mut(inc_a).set_ref("Rhs", step_op);
                self.db.node_mut(node).add_list_ref("VpiForIncStmts", inc_a);
                self.db.node_mut(node).set_ref("VpiForIncStmt", inc_a);

                if let Some(body) = self.lower_stmt(&fe.statement, &mut lscope, node, sm) {
                    self.db.node_mut(node).set_ref("VpiStmt", body);
                }
                Some(node)
            }
            SyntaxNode::ImmediateAssertionStatement(ia) => {
                let ot = match ia.kind {
                    SyntaxKind::ImmediateAssertStatement => UhdmObjectType::ImmediateAssert,
                    SyntaxKind::ImmediateAssumeStatement => UhdmObjectType::ImmediateAssume,
                    _ => UhdmObjectType::ImmediateCover,
                };
                let node = self.db.create(ot);
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, stmt, sm);
                if let Some(lbl) = &ia.label {
                    if !lbl.name.is_empty() {
                        self.db
                            .node_mut(node)
                            .set_string("VpiName", lbl.name.value_text());
                    }
                }
                self.attach_attributes(node, &ia.attributes, scope, sm);
                let e = self.lower_expr(&ia.expr.expression, scope, node, sm);
                self.db.node_mut(node).set_ref("Expr", e);
                if let Some(st) = &ia.action.statement {
                    if !matches!(st.as_ref(), SyntaxNode::EmptyStatement(_)) {
                        if let Some(s) = self.lower_stmt(st, scope, node, sm) {
                            self.db.node_mut(node).set_ref("Stmt", s);
                        }
                    }
                }
                if ot != UhdmObjectType::ImmediateCover {
                    if let Some(ec) = &ia.action.else_clause {
                        if let Some(es) = self.lower_stmt(&ec.clause, scope, node, sm) {
                            self.db.node_mut(node).set_ref("Else_stmt", es);
                        }
                    }
                }
                Some(node)
            }
            SyntaxNode::ConcurrentAssertionStatement(cas) => {
                Some(self.lower_concurrent_assertion(cas, None, stmt, scope, parent, sm))
            }
            _ => None,
        }
    }

    fn lower_concurrent_assertion(
        &mut self,
        cas: &ConcurrentAssertionStatementSyntax,
        outer_attrs: Option<&SyntaxList<AttributeInstanceSyntax>>,
        loc_syn: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        let ot = match cas.keyword.kind {
            TokenKind::AssertKeyword => UhdmObjectType::AssertStmt,
            TokenKind::AssumeKeyword => UhdmObjectType::Assume,
            TokenKind::RestrictKeyword => UhdmObjectType::Restrict,
            _ => UhdmObjectType::Cover,
        };
        let node = self.db.create(ot);
        self.db.node_mut(node).parent = Some(parent);
        self.set_loc(node, loc_syn, sm);
        if let Some(lbl) = &cas.label {
            if !lbl.name.is_empty() {
                self.db
                    .node_mut(node)
                    .set_string("VpiName", lbl.name.value_text());
            }
        }
        if let Some(attrs) = outer_attrs {
            self.attach_attributes(node, attrs, scope, sm);
        }
        self.attach_attributes(node, &cas.attributes, scope, sm);
        let pspec = self.lower_property_spec(&cas.property_spec, scope, node, sm);
        if !self.uhdm_has_disable(pspec) {
            if let Some(de) = scope.lookup_default_disable_expr().cloned() {
                let cond = self.lower_expr(&de, scope, pspec, sm);
                self.db
                    .node_mut(pspec)
                    .set_ref("VpiDisableCondition", cond);
            }
        }
        if !self.uhdm_has_clocking(pspec) {
            if let Some(ev) = scope.lookup_default_clocking_event().cloned() {
                if let Some(ce) = self.lower_clocking_event(&ev, scope, pspec, sm) {
                    self.db.node_mut(pspec).set_ref("VpiClockingEvent", ce);
                }
            }
        }
        self.db.node_mut(node).set_ref("VpiProperty", pspec);
        if let Some(ce) = self.db.node(pspec).get_ref_field("VpiClockingEvent") {
            self.db.node_mut(node).set_ref("Clocking_event", ce);
        }
        if let Some(st) = &cas.action.statement {
            if !matches!(st.as_ref(), SyntaxNode::EmptyStatement(_)) {
                if let Some(s) = self.lower_stmt(st, scope, node, sm) {
                    self.db.node_mut(node).set_ref("Stmt", s);
                }
            }
        }
        if let Some(ec) = &cas.action.else_clause {
            // Only assert_stmt has a failure slot in the pinned concurrent UHDM layout.
            if ot != UhdmObjectType::AssertStmt {
                let n = self.db.node(node);
                let message = format!(
                    "VFE_UNSUPPORTED_SVA_ELSE {}:{} concurrent failure action requires UHDM Else_stmt support",
                    n.file, n.line_no
                );
                self.db.add_elaboration_error(message);
            } else if let Some(es) = self.lower_stmt(&ec.clause, scope, node, sm) {
                self.db.node_mut(node).set_ref("Else_stmt", es);
            }
        }
        node
    }

    fn uhdm_has_clocking(&self, id: UhdmNodeId) -> bool {
        let n = self.db.node(id);
        match n.object_type() {
            UhdmObjectType::PropertySpec => {
                if n.get_ref_field("VpiClockingEvent").is_some() {
                    return true;
                }
                n.get_ref_field("VpiPropertyExpr")
                    .is_some_and(|p| self.uhdm_has_clocking(p))
            }
            UhdmObjectType::ClockedProperty => {
                if n.get_ref_field("VpiClockingEvent").is_some() {
                    return true;
                }
                n.get_ref_field("VpiPropertyExpr")
                    .is_some_and(|p| self.uhdm_has_clocking(p))
            }
            UhdmObjectType::PropertyInst => n
                .get_ref_field("Property_decl")
                .and_then(|pd| self.db.node(pd).get_ref_field("Property_spec"))
                .is_some_and(|ps| self.uhdm_has_clocking(ps)),
            UhdmObjectType::Operation => n
                .get_list_field("Operands")
                .iter()
                .any(|&op| self.uhdm_has_clocking(op)),
            _ => false,
        }
    }

    fn uhdm_has_disable(&self, id: UhdmNodeId) -> bool {
        let n = self.db.node(id);
        match n.object_type() {
            UhdmObjectType::PropertySpec => {
                if n.get_ref_field("VpiDisableCondition").is_some() {
                    return true;
                }
                n.get_ref_field("VpiPropertyExpr")
                    .is_some_and(|p| self.uhdm_has_disable(p))
            }
            UhdmObjectType::ClockedProperty => n
                .get_ref_field("VpiPropertyExpr")
                .is_some_and(|p| self.uhdm_has_disable(p)),
            UhdmObjectType::PropertyInst => n
                .get_ref_field("Property_decl")
                .and_then(|pd| self.db.node(pd).get_ref_field("Property_spec"))
                .is_some_and(|ps| self.uhdm_has_disable(ps)),
            UhdmObjectType::Operation => n
                .get_list_field("Operands")
                .iter()
                .any(|&op| self.uhdm_has_disable(op)),
            _ => false,
        }
    }

    fn lower_clocking_event(
        &mut self,
        clk: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> Option<UhdmNodeId> {
        let ec = self.db.create(UhdmObjectType::EventControl);
        self.db.node_mut(ec).parent = Some(parent);
        self.set_loc(ec, clk, sm);
        match clk {
            SyntaxNode::EventControlWithExpression(ecwe) => {
                if let Some(cond) = self.lower_event_expr(&ecwe.expr, scope, ec, sm) {
                    self.db.node_mut(ec).set_ref("VpiCondition", cond);
                }
            }
            SyntaxNode::EventControl(ecn) => {
                let cond = self.lower_expr(&ecn.event_name, scope, ec, sm);
                self.db.node_mut(ec).set_ref("VpiCondition", cond);
            }
            other => {
                if let Some(cond) = self.lower_event_expr(other, scope, ec, sm) {
                    self.db.node_mut(ec).set_ref("VpiCondition", cond);
                }
            }
        }
        Some(ec)
    }

    /// Lowers an inlined property declaration body to a property_expr (a nested property_spec is not valid inside a property_expr_group).
    fn lower_inlined_property_spec(
        &mut self,
        ps: &PropertySpecSyntax,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        if ps.disable.is_some() {
            return self.lower_property_spec(ps, scope, parent, sm);
        }
        if let Some(clk) = &ps.clocking {
            let cp = self.db.create(UhdmObjectType::ClockedProperty);
            self.db.node_mut(cp).parent = Some(parent);
            self.set_loc(cp, &ps.expr, sm);
            if let Some(ce) = self.lower_clocking_event(clk, scope, cp, sm) {
                self.db.node_mut(cp).set_ref("VpiClockingEvent", ce);
            }
            let pe = self.lower_property_expr(&ps.expr, scope, cp, sm);
            self.db.node_mut(cp).set_ref("VpiPropertyExpr", pe);
            return cp;
        }
        self.lower_property_expr(&ps.expr, scope, parent, sm)
    }

    fn lower_property_spec(
        &mut self,
        ps: &PropertySpecSyntax,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        let node = self.db.create(UhdmObjectType::PropertySpec);
        self.db.node_mut(node).parent = Some(parent);
        self.set_loc(node, &ps.expr, sm);
        if let Some(clk) = &ps.clocking {
            if let Some(ce) = self.lower_clocking_event(clk, scope, node, sm) {
                self.db.node_mut(node).set_ref("VpiClockingEvent", ce);
            }
        }
        if let Some(dis) = &ps.disable {
            let cond = self.lower_expr(&dis.expr, scope, node, sm);
            self.db.node_mut(node).set_ref("VpiDisableCondition", cond);
        }
        let pexpr = self.lower_property_expr(&ps.expr, scope, node, sm);
        self.db.node_mut(node).set_ref("VpiPropertyExpr", pexpr);
        node
    }

    fn lower_sva_bound(
        &mut self,
        expr: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        if let SyntaxNode::LiteralExpression(lit) = expr {
            if lit.kind == SyntaxKind::WildcardLiteralExpression
                || lit.literal.kind == TokenKind::Dollar
            {
                let c = self.db.create(UhdmObjectType::Constant);
                self.db.node_mut(c).parent = Some(parent);
                self.set_loc(c, expr, sm);
                self.db
                    .node_mut(c)
                    .set_int("VpiConstType", VPI_STRING_CONST as i64);
                self.db.node_mut(c).set_string("VpiValue", "STRING:$");
                self.db.node_mut(c).set_string("VpiDecompile", "$");
                return c;
            }
        }
        self.lower_expr(expr, scope, parent, sm)
    }

    fn lower_sva_range(
        &mut self,
        sel: Option<&SyntaxNode>,
        op_tok: &Token,
        loc_syn: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        let rng = self.db.create(UhdmObjectType::Range);
        self.db.node_mut(rng).parent = Some(parent);
        self.set_loc(rng, loc_syn, sm);
        if sel.is_none() && op_tok.kind == TokenKind::Star {
            let zero = self.make_int_const(0, 32);
            self.db.node_mut(zero).parent = Some(rng);
            let inf = self.db.create(UhdmObjectType::Constant);
            self.db.node_mut(inf).parent = Some(rng);
            self.db
                .node_mut(inf)
                .set_int("VpiConstType", VPI_STRING_CONST as i64);
            self.db.node_mut(inf).set_string("VpiValue", "STRING:$");
            self.db.node_mut(inf).set_string("VpiDecompile", "$");
            self.db.node_mut(rng).set_ref("Left_expr", zero);
            self.db.node_mut(rng).set_ref("Right_expr", inf);
            return rng;
        }
        if sel.is_none() && op_tok.kind == TokenKind::Plus {
            let one = self.make_int_const(1, 32);
            self.db.node_mut(one).parent = Some(rng);
            let inf = self.db.create(UhdmObjectType::Constant);
            self.db.node_mut(inf).parent = Some(rng);
            self.db
                .node_mut(inf)
                .set_int("VpiConstType", VPI_STRING_CONST as i64);
            self.db.node_mut(inf).set_string("VpiValue", "STRING:$");
            self.db.node_mut(inf).set_string("VpiDecompile", "$");
            self.db.node_mut(rng).set_ref("Left_expr", one);
            self.db.node_mut(rng).set_ref("Right_expr", inf);
            return rng;
        }
        match sel {
            Some(SyntaxNode::RangeSelect(rs)) => {
                let l = self.lower_sva_bound(&rs.left, scope, rng, sm);
                let r = self.lower_sva_bound(&rs.right, scope, rng, sm);
                self.db.node_mut(rng).set_ref("Left_expr", l);
                self.db.node_mut(rng).set_ref("Right_expr", r);
            }
            Some(SyntaxNode::BitSelect(bs)) => {
                let v = self.lower_sva_bound(&bs.expr, scope, rng, sm);
                let v2 = self.lower_sva_bound(&bs.expr, scope, rng, sm);
                self.db.node_mut(rng).set_ref("Left_expr", v);
                self.db.node_mut(rng).set_ref("Right_expr", v2);
            }
            Some(other) => {
                let v = self.lower_sva_bound(other, scope, rng, sm);
                let v2 = self.lower_sva_bound(other, scope, rng, sm);
                self.db.node_mut(rng).set_ref("Left_expr", v);
                self.db.node_mut(rng).set_ref("Right_expr", v2);
            }
            None => {
                let zero = self.make_int_const(0, 32);
                let zero2 = self.make_int_const(0, 32);
                self.db.node_mut(zero).parent = Some(rng);
                self.db.node_mut(zero2).parent = Some(rng);
                self.db.node_mut(rng).set_ref("Left_expr", zero);
                self.db.node_mut(rng).set_ref("Right_expr", zero2);
            }
        }
        rng
    }

    fn apply_sequence_repetition(
        &mut self,
        inner: UhdmNodeId,
        rep: &SequenceRepetitionSyntax,
        loc_syn: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        let op_type = match rep.op.kind {
            TokenKind::MinusArrow => VPI_GOTO_REPEAT_OP,
            TokenKind::Equals => VPI_NON_CONSEC_REPEAT_OP,
            _ => VPI_CONSEC_REPEAT_OP,
        };
        let op = self.db.create(UhdmObjectType::Operation);
        self.db.node_mut(op).parent = Some(parent);
        self.set_loc(op, loc_syn, sm);
        self.db.node_mut(op).set_int("VpiOpType", op_type as i64);
        self.db.node_mut(inner).parent = Some(op);
        let rng = self.lower_sva_range(
            rep.selector.as_deref(),
            &rep.op,
            loc_syn,
            scope,
            op,
            sm,
        );
        self.db.node_mut(op).add_list_ref("Operands", inner);
        self.db.node_mut(op).add_list_ref("Operands", rng);
        op
    }

    fn lower_property_expr(
        &mut self,
        expr: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        match expr {
            SyntaxNode::SimplePropertyExpr(sp) => {
                self.lower_property_expr(&sp.expr, scope, parent, sm)
            }
            SyntaxNode::SimpleSequenceExpr(ss) => {
                let inner = self.lower_property_expr(&ss.expr, scope, parent, sm);
                if let Some(rep) = &ss.repetition {
                    self.apply_sequence_repetition(inner, rep, expr, scope, parent, sm)
                } else {
                    inner
                }
            }
            SyntaxNode::ParenthesizedPropertyExpr(pp) => {
                self.lower_property_expr(&pp.expr, scope, parent, sm)
            }
            SyntaxNode::ParenthesizedSequenceExpr(ps) => {
                let inner = self.lower_property_expr(&ps.expr, scope, parent, sm);
                if let Some(rep) = &ps.repetition {
                    self.apply_sequence_repetition(inner, rep, expr, scope, parent, sm)
                } else {
                    inner
                }
            }
            SyntaxNode::ClockingPropertyExpr(cp) => {
                let node = self.db.create(UhdmObjectType::ClockedProperty);
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, expr, sm);
                if let Some(ce) = self.lower_clocking_event(&cp.event, scope, node, sm) {
                    self.db.node_mut(node).set_ref("VpiClockingEvent", ce);
                }
                if let Some(inner) = &cp.expr {
                    let pe = self.lower_property_expr(inner, scope, node, sm);
                    self.db.node_mut(node).set_ref("VpiPropertyExpr", pe);
                }
                node
            }
            SyntaxNode::ClockingSequenceExpr(cs) => {
                let node = self.db.create(UhdmObjectType::ClockedProperty);
                self.db.node_mut(node).parent = Some(parent);
                self.set_loc(node, expr, sm);
                if let Some(ce) = self.lower_clocking_event(&cs.event, scope, node, sm) {
                    self.db.node_mut(node).set_ref("VpiClockingEvent", ce);
                }
                let pe = self.lower_property_expr(&cs.expr, scope, node, sm);
                self.db.node_mut(node).set_ref("VpiPropertyExpr", pe);
                node
            }
            SyntaxNode::BinaryPropertyExpr(bp) => {
                let op_type = match bp.op.kind {
                    TokenKind::OrMinusArrow => VPI_OVERLAP_IMPLY_OP,
                    TokenKind::OrEqualsArrow => VPI_NON_OVERLAP_IMPLY_OP,
                    TokenKind::HashMinusHash => VPI_OVERLAP_FOLLOWED_BY_OP,
                    TokenKind::HashEqualsHash => VPI_NON_OVERLAP_FOLLOWED_BY_OP,
                    TokenKind::AndKeyword => VPI_LOG_AND_OP,
                    TokenKind::OrKeyword => VPI_LOG_OR_OP,
                    TokenKind::IffKeyword => VPI_IFF_OP,
                    TokenKind::ImpliesKeyword => VPI_IMPLY_OP,
                    TokenKind::UntilKeyword => VPI_UNTIL_OP,
                    TokenKind::SUntilKeyword => VPI_S_UNTIL_OP,
                    TokenKind::UntilWithKeyword => VPI_UNTIL_WITH_OP,
                    TokenKind::SUntilWithKeyword => VPI_S_UNTIL_WITH_OP,
                    _ => VPI_LOG_AND_OP,
                };
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db.node_mut(op).set_int("VpiOpType", op_type as i64);
                let l = self.lower_property_expr(&bp.left, scope, op, sm);
                let r = self.lower_property_expr(&bp.right, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", l);
                self.db.node_mut(op).add_list_ref("Operands", r);
                op
            }
            SyntaxNode::BinarySequenceExpr(bs) => {
                let op_type = match bs.op.kind {
                    TokenKind::OrKeyword => VPI_LOG_OR_OP,
                    TokenKind::ThroughoutKeyword => VPI_THROUGHOUT_OP,
                    TokenKind::IntersectKeyword => VPI_INTERSECT_OP,
                    TokenKind::WithinKeyword => VPI_WITHIN_OP,
                    _ => VPI_LOG_AND_OP,
                };
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db.node_mut(op).set_int("VpiOpType", op_type as i64);
                let l = self.lower_property_expr(&bs.left, scope, op, sm);
                let r = self.lower_property_expr(&bs.right, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", l);
                self.db.node_mut(op).add_list_ref("Operands", r);
                op
            }
            SyntaxNode::FirstMatchSequenceExpr(fm) => {
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db
                    .node_mut(op)
                    .set_int("VpiOpType", VPI_FIRST_MATCH_OP as i64);
                let inner = self.lower_property_expr(&fm.expr, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", inner);
                op
            }
            SyntaxNode::AcceptOnPropertyExpr(ao) => {
                let op_type = match ao.keyword.kind {
                    TokenKind::RejectOnKeyword => VPI_REJECT_ON_OP,
                    TokenKind::SyncAcceptOnKeyword => VPI_SYNC_ACCEPT_ON_OP,
                    TokenKind::SyncRejectOnKeyword => VPI_SYNC_REJECT_ON_OP,
                    _ => VPI_ACCEPT_ON_OP,
                };
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db.node_mut(op).set_int("VpiOpType", op_type as i64);
                let cond = self.lower_expr(&ao.condition, scope, op, sm);
                let inner = self.lower_property_expr(&ao.expr, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", cond);
                self.db.node_mut(op).add_list_ref("Operands", inner);
                op
            }
            SyntaxNode::UnaryPropertyExpr(up) => {
                let op_type = match up.op.kind {
                    TokenKind::NotKeyword => VPI_NOT_OP,
                    TokenKind::NextTimeKeyword => VPI_NEXTTIME_OP,
                    TokenKind::SNextTimeKeyword => VPI_S_NEXTTIME_OP,
                    TokenKind::AlwaysKeyword => VPI_ALWAYS_OP,
                    TokenKind::SAlwaysKeyword => VPI_S_ALWAYS_OP,
                    TokenKind::EventuallyKeyword => VPI_EVENTUALLY_OP,
                    TokenKind::SEventuallyKeyword => VPI_S_EVENTUALLY_OP,
                    _ => VPI_NOT_OP,
                };
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db.node_mut(op).set_int("VpiOpType", op_type as i64);
                let inner = self.lower_property_expr(&up.expr, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", inner);
                op
            }
            SyntaxNode::UnarySelectPropertyExpr(usp) => {
                let op_type = match usp.op.kind {
                    TokenKind::NextTimeKeyword => VPI_NEXTTIME_OP,
                    TokenKind::SNextTimeKeyword => VPI_S_NEXTTIME_OP,
                    TokenKind::AlwaysKeyword => VPI_ALWAYS_OP,
                    TokenKind::SAlwaysKeyword => VPI_S_ALWAYS_OP,
                    TokenKind::EventuallyKeyword => VPI_EVENTUALLY_OP,
                    TokenKind::SEventuallyKeyword => VPI_S_EVENTUALLY_OP,
                    _ => VPI_ALWAYS_OP,
                };
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db.node_mut(op).set_int("VpiOpType", op_type as i64);
                let inner = self.lower_property_expr(&usp.expr, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", inner);
                if usp.selector.is_some() {
                    let empty_tok = Token::empty();
                    let rng = self.lower_sva_range(
                        usp.selector.as_deref(),
                        &empty_tok,
                        expr,
                        scope,
                        op,
                        sm,
                    );
                    self.db.node_mut(op).add_list_ref("Operands", rng);
                }
                op
            }
            SyntaxNode::StrongWeakPropertyExpr(sw) => {
                let op_type = if sw.keyword.kind == TokenKind::StrongKeyword {
                    VPI_STRONG_OP
                } else {
                    VPI_WEAK_OP
                };
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db.node_mut(op).set_int("VpiOpType", op_type as i64);
                let inner = self.lower_property_expr(&sw.expr, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", inner);
                op
            }
            SyntaxNode::ConditionalPropertyExpr(cp) => {
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                let op_type = if cp.else_clause.is_some() {
                    VPI_IF_ELSE_OP
                } else {
                    VPI_IF_OP
                };
                self.db.node_mut(op).set_int("VpiOpType", op_type as i64);
                let cond = self.lower_expr(&cp.condition, scope, op, sm);
                let then_p = self.lower_property_expr(&cp.expr, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", cond);
                self.db.node_mut(op).add_list_ref("Operands", then_p);
                if let Some(ec) = &cp.else_clause {
                    let else_p = self.lower_property_expr(&ec.expr, scope, op, sm);
                    self.db.node_mut(op).add_list_ref("Operands", else_p);
                }
                op
            }
            SyntaxNode::DelayedSequenceExpr(ds) => {
                let mut cur: Option<UhdmNodeId> = ds
                    .first
                    .as_deref()
                    .map(|f| self.lower_property_expr(f, scope, parent, sm));
                for elem in ds.elements.iter() {
                    let op = self.db.create(UhdmObjectType::Operation);
                    self.db.node_mut(op).parent = Some(parent);
                    self.set_loc(op, expr, sm);
                    self.db
                        .node_mut(op)
                        .set_int("VpiOpType", VPI_CYCLE_DELAY_OP as i64);
                    let rng = if let Some(dv) = &elem.delay_val {
                        let r = self.db.create(UhdmObjectType::Range);
                        self.db.node_mut(r).parent = Some(op);
                        self.set_loc(r, dv, sm);
                        let v1 = self.lower_sva_bound(dv, scope, r, sm);
                        let v2 = self.lower_sva_bound(dv, scope, r, sm);
                        self.db.node_mut(r).set_ref("Left_expr", v1);
                        self.db.node_mut(r).set_ref("Right_expr", v2);
                        r
                    } else {
                        self.lower_sva_range(
                            elem.range.as_deref(),
                            &elem.op,
                            expr,
                            scope,
                            op,
                            sm,
                        )
                    };
                    let rhs = self.lower_property_expr(&elem.expr, scope, op, sm);
                    if let Some(lhs) = cur {
                        self.db.node_mut(lhs).parent = Some(op);
                        self.db.node_mut(op).add_list_ref("Operands", lhs);
                    }
                    self.db.node_mut(op).add_list_ref("Operands", rng);
                    self.db.node_mut(op).add_list_ref("Operands", rhs);
                    cur = Some(op);
                }
                cur.unwrap_or_else(|| self.make_int_const(1, 1))
            }
            SyntaxNode::InvocationExpression(inv) => {
                let (pkg_opt, callee) = match inv.left.as_ref() {
                    SyntaxNode::IdentifierName(id) => {
                        (None, id.identifier.value_text().to_string())
                    }
                    SyntaxNode::ScopedName(sn) if sn.separator.kind != TokenKind::Dot => {
                        if let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierName(s)) =
                            (sn.left.as_ref(), sn.right.as_ref())
                        {
                            (
                                Some(p.identifier.value_text().to_string()),
                                s.identifier.value_text().to_string(),
                            )
                        } else {
                            (None, String::new())
                        }
                    }
                    _ => (None, String::new()),
                };
                if callee.is_empty() && self.let_depth < 16 {
                    let mut xparts = Vec::new();
                    if Self::collect_dotted_parts(&inv.left, &mut xparts) && xparts.len() >= 2 {
                        let xcallee = xparts[xparts.len() - 1].clone();
                        let xmod = xparts[xparts.len() - 2].clone();
                        let (xp, xs) = self.lookup_module_prop_seq(&xmod, &xcallee);
                        if let Some(pd) = xp {
                            self.push_assertion_args(
                                pd.port_list.as_deref(),
                                inv.arguments.as_deref(),
                            );
                            self.let_depth += 1;
                            let out = self.lower_inlined_property_spec(&pd.property_spec, scope, parent, sm);
                            self.let_depth -= 1;
                            self.pop_assertion_args();
                            return out;
                        }
                        if let Some(sd) = xs {
                            self.push_assertion_args(
                                sd.port_list.as_deref(),
                                inv.arguments.as_deref(),
                            );
                            self.let_depth += 1;
                            let out = self.lower_property_expr(&sd.seq_expr, scope, parent, sm);
                            self.let_depth -= 1;
                            self.pop_assertion_args();
                            return out;
                        }
                    }
                }
                if !callee.is_empty() && self.let_depth < 16 {
                    if let Some(pd) = self.lookup_prop_decl(pkg_opt.as_deref(), &callee) {
                        self.push_assertion_args(
                            pd.port_list.as_deref(),
                            inv.arguments.as_deref(),
                        );
                        self.let_depth += 1;
                        let out = self.lower_inlined_property_spec(&pd.property_spec, scope, parent, sm);
                        self.let_depth -= 1;
                        self.pop_assertion_args();
                        return out;
                    }
                    if let Some(sd) = self.lookup_seq_decl(pkg_opt.as_deref(), &callee) {
                        self.push_assertion_args(
                            sd.port_list.as_deref(),
                            inv.arguments.as_deref(),
                        );
                        self.let_depth += 1;
                        let out = self.lower_property_expr(&sd.seq_expr, scope, parent, sm);
                        self.let_depth -= 1;
                        self.pop_assertion_args();
                        return out;
                    }
                }
                self.lower_expr(expr, scope, parent, sm)
            }
            SyntaxNode::IdentifierName(id) => {
                let name = id.identifier.value_text();
                if let Some((subst, tail)) = self.lookup_let_arg_pop(name) {
                    self.let_depth += 1;
                    let out = self.lower_property_expr(&subst, scope, parent, sm);
                    self.let_depth -= 1;
                    self.restore_let_arg_frames(tail);
                    return out;
                }
                if let Some(decl_id) = scope.lookup_decl(name) {
                    let decl_ty = self.db.node(decl_id).object_type();
                    if decl_ty == UhdmObjectType::PropertyDecl {
                        let pinst = self.db.create(UhdmObjectType::PropertyInst);
                        self.db.node_mut(pinst).parent = Some(parent);
                        self.set_loc(pinst, expr, sm);
                        self.db.node_mut(pinst).set_string("VpiName", name);
                        self.db.node_mut(pinst).set_ref("Property_decl", decl_id);
                        return pinst;
                    }
                    if decl_ty == UhdmObjectType::SequenceDecl {
                        let sinst = self.db.create(UhdmObjectType::SequenceInst);
                        self.db.node_mut(sinst).parent = Some(parent);
                        self.set_loc(sinst, expr, sm);
                        self.db.node_mut(sinst).set_string("VpiName", name);
                        self.db.node_mut(sinst).set_ref("Sequence_decl", decl_id);
                        return sinst;
                    }
                }
                if self.let_depth < 16 {
                    if let Some(pd) = self.lookup_prop_decl(None, name) {
                        self.let_depth += 1;
                        let out = self.lower_inlined_property_spec(&pd.property_spec, scope, parent, sm);
                        self.let_depth -= 1;
                        return out;
                    }
                    if let Some(sd) = self.lookup_seq_decl(None, name) {
                        self.let_depth += 1;
                        let out = self.lower_property_expr(&sd.seq_expr, scope, parent, sm);
                        self.let_depth -= 1;
                        return out;
                    }
                }
                self.lower_expr(expr, scope, parent, sm)
            }
            SyntaxNode::MemberAccessExpression(_) if self.let_depth < 16 => {
                let mut mparts = Vec::new();
                if Self::collect_dotted_parts(expr, &mut mparts) && mparts.len() >= 2 {
                    let mname = mparts[mparts.len() - 2].clone();
                    let pname = mparts[mparts.len() - 1].clone();
                    let (xp, xs) = self.lookup_module_prop_seq(&mname, &pname);
                    if let Some(pd) = xp {
                        self.push_assertion_args(pd.port_list.as_deref(), None);
                        self.let_depth += 1;
                        let out = self.lower_inlined_property_spec(&pd.property_spec, scope, parent, sm);
                        self.let_depth -= 1;
                        self.pop_assertion_args();
                        return out;
                    }
                    if let Some(sd) = xs {
                        self.push_assertion_args(sd.port_list.as_deref(), None);
                        self.let_depth += 1;
                        let out = self.lower_property_expr(&sd.seq_expr, scope, parent, sm);
                        self.let_depth -= 1;
                        self.pop_assertion_args();
                        return out;
                    }
                }
                self.lower_expr(expr, scope, parent, sm)
            }
            _ => self.lower_expr(expr, scope, parent, sm),
        }
    }

    fn ensure_global_clock(
        &mut self,
        scope: &mut ScopeContext,
        loc_syn: &SyntaxNode,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        let mod_id = self.current_module_id.unwrap_or(self.design_id);
        if let Some(&existing) = self.module_gclk.get(&mod_id) {
            return existing;
        }
        let ts = self.lower_typespec(None, scope, Some(mod_id), sm, "");
        let empty_dims: SyntaxList<VariableDimensionSyntax> = SyntaxList::default();
        let gclk = self.create_signal(
            "__vf_gbl_clk",
            ts,
            &empty_dims,
            false,
            scope,
            mod_id,
            None,
            sm,
        );
        self.set_loc(gclk, loc_syn, sm);
        let attr = self.db.create(UhdmObjectType::Attribute);
        self.db.node_mut(attr).parent = Some(gclk);
        self.set_loc(attr, loc_syn, sm);
        self.db.node_mut(attr).set_string("VpiName", "gclk");
        self.db.node_mut(gclk).add_list_ref("Attributes", attr);
        if self.db.node(mod_id).get_bool(VPI_TOP_MODULE) {
            let port = self.db.create(UhdmObjectType::Port);
            self.db.node_mut(port).parent = Some(mod_id);
            self.set_loc(port, loc_syn, sm);
            let lc = self.db.create(UhdmObjectType::RefObj);
            self.db.node_mut(lc).parent = Some(port);
            self.db.node_mut(lc).set_string("VpiName", "__vf_gbl_clk");
            self.db.node_mut(lc).set_ref("Actual_group", gclk);
            {
                let pn = self.db.node_mut(port);
                pn.set_string("VpiName", "__vf_gbl_clk");
                pn.set_int("VpiDirection", VPI_INPUT as i64);
                pn.set_ref("Low_conn", lc);
            }
            let pattr = self.db.create(UhdmObjectType::Attribute);
            self.db.node_mut(pattr).parent = Some(port);
            self.set_loc(pattr, loc_syn, sm);
            self.db.node_mut(pattr).set_string("VpiName", "gclk");
            self.db.node_mut(port).add_list_ref("Attributes", pattr);
            self.db.node_mut(mod_id).add_list_ref("Ports", port);
        }
        self.module_gclk.insert(mod_id, gclk);
        gclk
    }

    fn lower_event_expr(
        &mut self,
        ev: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> Option<UhdmNodeId> {
        match ev {
            SyntaxNode::ParenthesizedEventExpression(pe) => {
                self.lower_event_expr(&pe.expr, scope, parent, sm)
            }
            SyntaxNode::BinaryEventExpression(be) => {
                let or_op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(or_op).parent = Some(parent);
                self.set_loc(or_op, ev, sm);
                self.db
                    .node_mut(or_op)
                    .set_int("VpiOpType", VPI_EVENT_OR_OP as i64);
                if let Some(l) = self.lower_event_expr(&be.left, scope, or_op, sm) {
                    self.db.node_mut(or_op).add_list_ref("Operands", l);
                }
                if let Some(r) = self.lower_event_expr(&be.right, scope, or_op, sm) {
                    self.db.node_mut(or_op).add_list_ref("Operands", r);
                }
                Some(or_op)
            }
            SyntaxNode::SignalEventExpression(se) => {
                if let SyntaxNode::SystemName(sn) = se.expr.as_ref() {
                    if sn.system_identifier.value_text() == "$global_clock" {
                        let gclk = self.ensure_global_clock(scope, &se.expr, sm);
                        let op = self.db.create(UhdmObjectType::Operation);
                        self.db.node_mut(op).parent = Some(parent);
                        self.set_loc(op, ev, sm);
                        let ot = if se.edge.kind == TokenKind::NegEdgeKeyword {
                            VPI_NEGEDGE_OP
                        } else {
                            VPI_POSEDGE_OP
                        };
                        self.db.node_mut(op).set_int("VpiOpType", ot as i64);
                        let r = self.db.create(UhdmObjectType::RefObj);
                        self.db.node_mut(r).parent = Some(op);
                        self.set_loc(r, &se.expr, sm);
                        self.db.node_mut(r).set_string("VpiName", "__vf_gbl_clk");
                        self.db.node_mut(r).set_ref("Actual_group", gclk);
                        self.db.node_mut(op).add_list_ref("Operands", r);
                        return Some(op);
                    }
                }
                let op_type = match se.edge.kind {
                    TokenKind::PosEdgeKeyword => Some(VPI_POSEDGE_OP),
                    TokenKind::NegEdgeKeyword => Some(VPI_NEGEDGE_OP),
                    _ => None,
                };
                if let Some(ot) = op_type {
                    let op = self.db.create(UhdmObjectType::Operation);
                    self.db.node_mut(op).parent = Some(parent);
                    self.set_loc(op, ev, sm);
                    self.db.node_mut(op).set_int("VpiOpType", ot as i64);
                    let sig = self.lower_expr(&se.expr, scope, op, sm);
                    self.db.node_mut(op).add_list_ref("Operands", sig);
                    Some(op)
                } else if se.edge.kind == TokenKind::EdgeKeyword {
                    let or_op = self.db.create(UhdmObjectType::Operation);
                    self.db.node_mut(or_op).parent = Some(parent);
                    self.set_loc(or_op, ev, sm);
                    self.db
                        .node_mut(or_op)
                        .set_int("VpiOpType", VPI_EVENT_OR_OP as i64);
                    for ot in [VPI_POSEDGE_OP, VPI_NEGEDGE_OP] {
                        let sub_op = self.db.create(UhdmObjectType::Operation);
                        self.db.node_mut(sub_op).parent = Some(or_op);
                        self.set_loc(sub_op, ev, sm);
                        self.db.node_mut(sub_op).set_int("VpiOpType", ot as i64);
                        let sig = self.lower_expr(&se.expr, scope, sub_op, sm);
                        self.db.node_mut(sub_op).add_list_ref("Operands", sig);
                        self.db.node_mut(or_op).add_list_ref("Operands", sub_op);
                    }
                    Some(or_op)
                } else {
                    Some(self.lower_expr(&se.expr, scope, parent, sm))
                }
            }
            _ => Some(self.lower_expr(ev, scope, parent, sm)),
        }
    }

    fn lower_expr_stmt(
        &mut self,
        expr: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> Option<UhdmNodeId> {
        if let Some(draw)=self.selected_draw(expr,scope,parent,sm,true) { return Some(draw); }
        match expr {
            SyntaxNode::BinaryExpression(b) => {
                let (is_assign, is_blocking, compound_op) = match b.kind {
                    SyntaxKind::AssignmentExpression => (true, true, 0),
                    SyntaxKind::NonblockingAssignmentExpression => (true, false, 0),
                    SyntaxKind::AddAssignmentExpression => (true, true, VPI_ADD_OP),
                    SyntaxKind::SubtractAssignmentExpression => (true, true, VPI_SUB_OP),
                    SyntaxKind::MultiplyAssignmentExpression => (true, true, VPI_MULT_OP),
                    SyntaxKind::DivideAssignmentExpression => (true, true, VPI_DIV_OP),
                    SyntaxKind::ModAssignmentExpression => (true, true, VPI_MOD_OP),
                    SyntaxKind::AndAssignmentExpression => (true, true, VPI_BIT_AND_OP),
                    SyntaxKind::OrAssignmentExpression => (true, true, VPI_BIT_OR_OP),
                    SyntaxKind::XorAssignmentExpression => (true, true, VPI_BIT_XOR_OP),
                    SyntaxKind::LogicalLeftShiftAssignmentExpression => (true, true, VPI_L_SHIFT_OP),
                    SyntaxKind::LogicalRightShiftAssignmentExpression => (true, true, VPI_R_SHIFT_OP),
                    SyntaxKind::ArithmeticLeftShiftAssignmentExpression => {
                        (true, true, VPI_ARITH_L_SHIFT_OP)
                    }
                    SyntaxKind::ArithmeticRightShiftAssignmentExpression => {
                        (true, true, VPI_ARITH_R_SHIFT_OP)
                    }
                    _ => (false, true, 0),
                };
                if is_assign {
                    let a = self.db.create(UhdmObjectType::Assignment);
                    self.db.node_mut(a).parent = Some(parent);
                    self.set_loc(a, expr, sm);
                    self.db.node_mut(a).set_bool("VpiBlocking", is_blocking);
                    let lhs = self.lower_expr(&b.left, scope, a, sm);
                    // Share the assignment-owned lvalue with the implicit read, as in C++ and C#.
                    let rhs = if compound_op != 0 {
                        let op = self.db.create(UhdmObjectType::Operation);
                        self.db.node_mut(op).parent = Some(a);
                        self.set_loc(op, expr, sm);
                        self.db.node_mut(op).set_int("VpiOpType", compound_op as i64);
                        let value = self.lower_expr(&b.right, scope, op, sm);
                        self.db.node_mut(op).add_list_ref("Operands", lhs);
                        self.db.node_mut(op).add_list_ref("Operands", value);
                        op
                    } else {
                        self.lower_expr(&b.right, scope, a, sm)
                    };
                    self.db.node_mut(a).set_ref("Lhs", lhs);
                    self.db.node_mut(a).set_ref("Rhs", rhs);
                    return Some(a);
                }
                None
            }
            SyntaxNode::InvocationExpression(inv) => {
                let (callee, is_sys) = match inv.left.as_ref() {
                    SyntaxNode::SystemName(sn) => {
                        (sn.system_identifier.value_text().to_string(), true)
                    }
                    SyntaxNode::IdentifierName(id) => (id.identifier.value_text().to_string(), false),
                    other => (other.to_source_string().trim().to_string(), false),
                };
                let call = self.db.create(if is_sys {
                    UhdmObjectType::SysTaskCall
                } else {
                    UhdmObjectType::TaskCall
                });
                self.db.node_mut(call).parent = Some(parent);
                self.set_loc(call, expr, sm);
                self.db.node_mut(call).set_string("VpiName", &callee);
                if !is_sys {
                    if let Some(tf) = scope.lookup_decl(&callee) {
                        self.db.node_mut(call).set_ref("Task", tf);
                    }
                }
                if let Some(args) = &inv.arguments {
                    for arg in args.parameters.nodes() {
                        match arg {
                            SyntaxNode::OrderedArgument(oa) => {
                                if let Some(inner) = Self::unwrap_prop_expr(&oa.expr) {
                                    let ae = self.lower_expr(inner, scope, call, sm);
                                    self.db.node_mut(call).add_list_ref("Tf_call_args", ae);
                                }
                            }
                            SyntaxNode::NamedArgument(na) => {
                                if let Some(e) = &na.expr {
                                    if let Some(inner) = Self::unwrap_prop_expr(e) {
                                        let ae = self.lower_expr(inner, scope, call, sm);
                                        self.db.node_mut(call).add_list_ref("Tf_call_args", ae);
                                    }
                                }
                            }
                            _ => {}
                        }
                    }
                }
                Some(call)
            }
            SyntaxNode::PostfixUnaryExpression(pu) => {
                if matches!(
                    pu.kind,
                    SyntaxKind::PostincrementExpression | SyntaxKind::PostdecrementExpression
                ) {
                    let a = self.db.create(UhdmObjectType::Assignment);
                    self.db.node_mut(a).parent = Some(parent);
                    self.set_loc(a, expr, sm);
                    self.db.node_mut(a).set_bool("VpiBlocking", true);
                    let lhs = self.lower_expr(&pu.operand, scope, a, sm);
                    let op = self.db.create(UhdmObjectType::Operation);
                    self.db.node_mut(op).parent = Some(a);
                    self.db.node_mut(op).set_int(
                        "VpiOpType",
                        if pu.kind == SyntaxKind::PostincrementExpression {
                            VPI_ADD_OP as i64
                        } else {
                            VPI_SUB_OP as i64
                        },
                    );
                    let one = self.make_int_const(1, 32);
                    self.db.node_mut(one).parent = Some(op);
                    self.db.node_mut(op).add_list_ref("Operands", lhs);
                    self.db.node_mut(op).add_list_ref("Operands", one);
                    self.db.node_mut(a).set_ref("Lhs", lhs);
                    self.db.node_mut(a).set_ref("Rhs", op);
                    return Some(a);
                }
                None
            }
            SyntaxNode::PrefixUnaryExpression(pu) => {
                if matches!(
                    pu.kind,
                    SyntaxKind::UnaryPreincrementExpression | SyntaxKind::UnaryPredecrementExpression
                ) {
                    let a = self.db.create(UhdmObjectType::Assignment);
                    self.db.node_mut(a).parent = Some(parent);
                    self.set_loc(a, expr, sm);
                    self.db.node_mut(a).set_bool("VpiBlocking", true);
                    let lhs = self.lower_expr(&pu.operand, scope, a, sm);
                    let op = self.db.create(UhdmObjectType::Operation);
                    self.db.node_mut(op).parent = Some(a);
                    self.db.node_mut(op).set_int(
                        "VpiOpType",
                        if pu.kind == SyntaxKind::UnaryPreincrementExpression {
                            VPI_ADD_OP as i64
                        } else {
                            VPI_SUB_OP as i64
                        },
                    );
                    let one = self.make_int_const(1, 32);
                    self.db.node_mut(one).parent = Some(op);
                    self.db.node_mut(op).add_list_ref("Operands", lhs);
                    self.db.node_mut(op).add_list_ref("Operands", one);
                    self.db.node_mut(a).set_ref("Lhs", lhs);
                    self.db.node_mut(a).set_ref("Rhs", op);
                    return Some(a);
                }
                None
            }
            _ => None,
        }
    }

    fn is_zero_width_expr(&mut self, mut expr: &SyntaxNode, scope: &ScopeContext) -> bool {
        while let SyntaxNode::ParenthesizedExpression(pe) = expr {
            expr = &pe.expression;
        }
        match expr {
            SyntaxNode::MultipleConcatenationExpression(mc) => {
                if let Some(r) = self.eval_const(&mc.expression, scope) {
                    if r <= 0 {
                        return true;
                    }
                }
                self.is_empty_concat(&mc.concatenation, scope)
            }
            SyntaxNode::ConcatenationExpression(cc) => self.is_empty_concat(cc, scope),
            _ => false,
        }
    }

    fn is_empty_concat(&mut self, cc: &ConcatenationExpressionSyntax, scope: &ScopeContext) -> bool {
        for e in cc.expressions.nodes() {
            if !self.is_zero_width_expr(e, scope) {
                return false;
            }
        }
        true
    }

    fn collect_concat_operands<'b>(
        &mut self,
        cc: &'b ConcatenationExpressionSyntax,
        scope: &ScopeContext,
        out: &mut Vec<&'b SyntaxNode>,
    ) {
        for e in cc.expressions.nodes() {
            if self.is_zero_width_expr(e, scope) {
                continue;
            }
            if let SyntaxNode::ConcatenationExpression(inner_cc) = e {
                self.collect_concat_operands(inner_cc, scope, out);
            } else {
                out.push(e);
            }
        }
    }

    fn lower_concat_list(
        &mut self,
        cc: &ConcatenationExpressionSyntax,
        loc_syn: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        let mut active: Vec<&SyntaxNode> = Vec::new();
        self.collect_concat_operands(cc, scope, &mut active);
        if active.is_empty() {
            let z = self.make_uint_const(0, 0);
            self.db.node_mut(z).parent = Some(parent);
            self.set_loc(z, loc_syn, sm);
            return z;
        }
        if active.len() == 1 {
            return self.lower_expr(active[0], scope, parent, sm);
        }
        let op = self.db.create(UhdmObjectType::Operation);
        self.db.node_mut(op).parent = Some(parent);
        self.set_loc(op, loc_syn, sm);
        self.db
            .node_mut(op)
            .set_int("VpiOpType", VPI_CONCAT_OP as i64);
        for e in active {
            let le = self.lower_expr(e, scope, op, sm);
            self.db.node_mut(op).add_list_ref("Operands", le);
        }
        op
    }

    fn lower_flattened_array_index(
        &mut self,
        adi: &ArrayDimInfo,
        sels: &[&ElementSelectSyntax],
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        let mut all_const = true;
        let mut flat_const = 0i64;
        for (i, d) in adi.dims.iter().enumerate() {
            if let Some(SyntaxNode::BitSelect(bs)) = sels[i].selector.as_deref() {
                if let Some(iv) = self.eval_const(&bs.expr, scope) {
                    flat_const += (iv - d.low) * d.stride;
                } else {
                    all_const = false;
                    break;
                }
            } else {
                all_const = false;
                break;
            }
        }
        if all_const {
            let c = self.make_uint_const(flat_const, 32);
            self.db.node_mut(c).parent = Some(parent);
            return c;
        }

        let mut acc: Option<UhdmNodeId> = None;
        for (i, d) in adi.dims.iter().enumerate() {
            let Some(SyntaxNode::BitSelect(bs)) = sels[i].selector.as_deref() else {
                continue;
            };
            let term = if let Some(iv) = self.eval_const(&bs.expr, scope) {
                let cval = (iv - d.low) * d.stride;
                if cval == 0 {
                    continue;
                }
                self.make_uint_const(cval, 32)
            } else {
                let mut t = self.lower_expr(&bs.expr, scope, parent, sm);
                if d.low != 0 {
                    let sub = self.db.create(UhdmObjectType::Operation);
                    self.db.node_mut(sub).parent = Some(parent);
                    self.db
                        .node_mut(sub)
                        .set_int("VpiOpType", VPI_SUB_OP as i64);
                    self.db.node_mut(t).parent = Some(sub);
                    let lo_c = self.make_uint_const(d.low, 32);
                    self.db.node_mut(lo_c).parent = Some(sub);
                    self.db.node_mut(sub).add_list_ref("Operands", t);
                    self.db.node_mut(sub).add_list_ref("Operands", lo_c);
                    t = sub;
                }
                if d.stride != 1 {
                    let mul = self.db.create(UhdmObjectType::Operation);
                    self.db.node_mut(mul).parent = Some(parent);
                    self.db
                        .node_mut(mul)
                        .set_int("VpiOpType", VPI_MULT_OP as i64);
                    self.db.node_mut(t).parent = Some(mul);
                    let st_c = self.make_uint_const(d.stride, 32);
                    self.db.node_mut(st_c).parent = Some(mul);
                    self.db.node_mut(mul).add_list_ref("Operands", t);
                    self.db.node_mut(mul).add_list_ref("Operands", st_c);
                    t = mul;
                }
                t
            };
            acc = match acc {
                None => Some(term),
                Some(prev) => {
                    let add = self.db.create(UhdmObjectType::Operation);
                    self.db.node_mut(add).parent = Some(parent);
                    self.db
                        .node_mut(add)
                        .set_int("VpiOpType", VPI_ADD_OP as i64);
                    self.db.node_mut(prev).parent = Some(add);
                    self.db.node_mut(term).parent = Some(add);
                    self.db.node_mut(add).add_list_ref("Operands", prev);
                    self.db.node_mut(add).add_list_ref("Operands", term);
                    Some(add)
                }
            };
        }
        acc.unwrap_or_else(|| {
            let z = self.make_uint_const(0, 32);
            self.db.node_mut(z).parent = Some(parent);
            z
        })
    }

    fn unwrap_to_struct_typespec(&self, mut ts_id: UhdmNodeId) -> Option<UhdmNodeId> {
        for _ in 0..8 {
            let n = self.db.node(ts_id);
            match n.object_type() {
                UhdmObjectType::StructTypespec | UhdmObjectType::UnionTypespec => {
                    return Some(ts_id);
                }
                UhdmObjectType::ArrayTypespec => {
                    if let Some(et) = n.get_ref_field("Elem_typespec") {
                        ts_id = et;
                        continue;
                    }
                    if let Some(&sts) = self.elem_struct_ts_by_ts.get(&ts_id) {
                        return Some(sts);
                    }
                    return None;
                }
                _ => {
                    if let Some(bt) = n.get_ref_field("Base_typespec") {
                        ts_id = bt;
                        continue;
                    }
                    if let Some(&sts) = self.elem_struct_ts_by_ts.get(&ts_id) {
                        return Some(sts);
                    }
                    return None;
                }
            }
        }
        None
    }

    fn find_struct_member_range(
        &self,
        ts_id: UhdmNodeId,
        field: &str,
    ) -> Option<(u32, u32, Option<UhdmNodeId>)> {
        let is_union = self.db.node(ts_id).object_type() == UhdmObjectType::UnionTypespec;
        let members = self.db.node(ts_id).get_list_field("Members");
        let mut widths: Vec<(String, u32, Option<UhdmNodeId>)> = Vec::new();
        let mut total = 0u32;
        for &mid in members {
            let mn = self.db.node(mid);
            let mname = mn.get_string_field("VpiName").unwrap_or("").to_string();
            let mts = mn.get_ref_field("Typespec");
            let mw = mts
                .map(|t| self.typespec_width(t).clamp(1, 65536) as u32)
                .unwrap_or(1);
            total += mw;
            widths.push((mname, mw, mts));
        }
        if is_union {
            for (mname, mw, mts) in widths {
                if mname == field {
                    return Some((mw.saturating_sub(1), 0, mts));
                }
            }
            return None;
        }
        let mut hi = total;
        for (mname, mw, mts) in widths {
            let lo = hi - mw;
            if mname == field {
                return Some((hi - 1, lo, mts));
            }
            hi = lo;
        }
        None
    }

    fn resolve_expr_packed_dims(
        &self,
        expr: &SyntaxNode,
        scope: &ScopeContext,
    ) -> Option<Vec<(i64, i64)>> {
        match expr {
            SyntaxNode::ParenthesizedExpression(pe) => {
                self.resolve_expr_packed_dims(&pe.expression, scope)
            }
            SyntaxNode::MemberAccessExpression(ma) => {
                let parent_ts = self.resolve_expr_struct_typespec(&ma.left, scope)?;
                let (_, _, mts) =
                    self.find_struct_member_range(parent_ts, ma.name.value_text())?;
                self.packed_dims_by_ts.get(&mts?).cloned()
            }
            _ => None,
        }
    }

    fn resolve_expr_struct_typespec(
        &self,
        expr: &SyntaxNode,
        scope: &ScopeContext,
    ) -> Option<UhdmNodeId> {
        match expr {
            SyntaxNode::ParenthesizedExpression(pe) => {
                self.resolve_expr_struct_typespec(&pe.expression, scope)
            }
            SyntaxNode::IdentifierName(id) => {
                let nm = id.identifier.value_text();
                if let Some(ts) = scope.lookup_var_typespec(nm) {
                    return self
                        .unwrap_to_struct_typespec(ts)
                        .or_else(|| self.elem_struct_ts_by_ts.get(&ts).copied());
                }
                scope
                    .lookup_const_array(nm)
                    .and_then(|c| c.elem_struct_ts)
            }
            SyntaxNode::IdentifierSelectName(isn) => {
                let nm = isn.identifier.value_text();
                if let Some(ts) = scope.lookup_var_typespec(nm) {
                    return self
                        .unwrap_to_struct_typespec(ts)
                        .or_else(|| self.elem_struct_ts_by_ts.get(&ts).copied());
                }
                scope
                    .lookup_const_array(nm)
                    .and_then(|c| c.elem_struct_ts)
            }
            SyntaxNode::ScopedName(sn) => {
                if let SyntaxNode::IdentifierName(p) = sn.left.as_ref() {
                    let pn = p.identifier.value_text();
                    let sname = match sn.right.as_ref() {
                        SyntaxNode::IdentifierName(s) => Some(s.identifier.value_text()),
                        SyntaxNode::IdentifierSelectName(isn) => Some(isn.identifier.value_text()),
                        _ => None,
                    }?;
                    return self
                        .pkg_const_arrays
                        .get(pn)
                        .and_then(|m| m.get(sname))
                        .and_then(|c| c.elem_struct_ts);
                }
                None
            }
            SyntaxNode::ElementSelectExpression(ese) => {
                self.resolve_expr_struct_typespec(&ese.left, scope)
            }
            SyntaxNode::MemberAccessExpression(ma) => {
                let parent_ts = self.resolve_expr_struct_typespec(&ma.left, scope)?;
                let (_, _, mts) =
                    self.find_struct_member_range(parent_ts, ma.name.value_text())?;
                self.unwrap_to_struct_typespec(mts?)
            }
            _ => None,
        }
    }

    fn build_packed_param_mux(
        &mut self,
        wb: ConstBits,
        pdims: &[(i64, i64)],
        selectors: &[&ElementSelectSyntax],
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> Option<UhdmNodeId> {
        if pdims.len() < 2 || selectors.is_empty() {
            return None;
        }
        let Some(SyntaxNode::BitSelect(bs0)) = selectors[0].selector.as_deref() else {
            return None;
        };
        let (dl, dr) = pdims[0];
        let count = ((dl - dr).abs() + 1) as usize;
        if count == 0 || count > 256 {
            return None;
        }
        let mut elem_w = 1i64;
        for &(l, r) in &pdims[1..] {
            elem_w *= (l - r).abs() + 1;
        }
        let lo_idx = dl.min(dr);
        let hi_idx = dl.max(dr);
        let idx_node = self.lower_expr(&bs0.expr, scope, parent, sm);
        let mut cur_expr: Option<UhdmNodeId> = None;
        for idx in (lo_idx..=hi_idx).rev() {
            let off = if dl >= dr { idx - dr } else { dr - idx };
            let lo = off * elem_w;
            let hi = lo + elem_w - 1;
            let elem_bits = wb.slice(hi, lo);
            let elem_c = self.make_bits_const(&elem_bits);
            if let Some(prev) = cur_expr {
                let cond_op = self.db.create(UhdmObjectType::Operation);
                self.db
                    .node_mut(cond_op)
                    .set_int("VpiOpType", VPI_CONDITION_OP as i64);
                let eq_op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(eq_op).parent = Some(cond_op);
                self.db.node_mut(eq_op).set_int("VpiOpType", VPI_EQ_OP as i64);
                let idx_c = self.make_int_const(idx, 32);
                self.db.node_mut(idx_c).parent = Some(eq_op);
                let idx_dup = if idx == lo_idx {
                    idx_node
                } else {
                    self.lower_expr(&bs0.expr, scope, eq_op, sm)
                };
                self.db.node_mut(idx_dup).parent = Some(eq_op);
                self.db.node_mut(eq_op).add_list_ref("Operands", idx_dup);
                self.db.node_mut(eq_op).add_list_ref("Operands", idx_c);
                self.db.node_mut(elem_c).parent = Some(cond_op);
                self.db.node_mut(prev).parent = Some(cond_op);
                self.db.node_mut(cond_op).add_list_ref("Operands", eq_op);
                self.db.node_mut(cond_op).add_list_ref("Operands", elem_c);
                self.db.node_mut(cond_op).add_list_ref("Operands", prev);
                cur_expr = Some(cond_op);
            } else {
                cur_expr = Some(elem_c);
            }
        }
        let root = cur_expr?;
        self.db.node_mut(root).parent = Some(parent);
        if selectors.len() == 1 {
            Some(root)
        } else {
            Some(self.lower_select_chain("", Some(root), &selectors[1..], scope, parent, sm))
        }
    }

    fn try_lower_scoped_packed_param_mux(
        &mut self,
        base: &SyntaxNode,
        selectors: &[&ElementSelectSyntax],
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> Option<UhdmNodeId> {
        let SyntaxNode::ScopedName(sn) = base else {
            return None;
        };
        let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierName(s)) =
            (sn.left.as_ref(), sn.right.as_ref())
        else {
            return None;
        };
        let pn = p.identifier.value_text();
        let snm = s.identifier.value_text();
        if !self.pkg_params.contains_key(pn) && self.packages.contains_key(pn) {
            let mut tmp = ScopeContext::default();
            self.import_package_into(pn, "*", &mut tmp);
        }
        let wb = self.pkg_wide_params.get(pn).and_then(|m| m.get(snm).copied())?;
        let pdims = self
            .pkg_param_packed_dims
            .get(pn)
            .and_then(|m| m.get(snm))
            .cloned()?;
        self.build_packed_param_mux(wb, &pdims, selectors, scope, parent, sm)
    }

    fn lower_select_chain(
        &mut self,
        base_name: &str,
        base_actual: Option<UhdmNodeId>,
        selectors: &[&ElementSelectSyntax],
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        self.lower_select_chain_with_pdims(base_name, base_actual, selectors, None, scope, parent, sm)
    }

    fn lower_select_chain_with_pdims(
        &mut self,
        base_name: &str,
        mut base_actual: Option<UhdmNodeId>,
        selectors: &[&ElementSelectSyntax],
        base_pdims: Option<&[(i64, i64)]>,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        let mut cur_name = base_name.to_string();
        let mut result: Option<UhdmNodeId> = None;
        let mut start_idx = 0usize;

        // Multi-dimensional packed parameter constant selects (static fold or dynamic mux)
        if !base_name.is_empty() && !selectors.is_empty() {
            if let Some(pdims) = scope.lookup_param_packed_dims(base_name).map(|d| d.to_vec()) {
                if pdims.len() >= 2 {
                    if let Some(val) =
                        self.eval_select_chain_bits(base_name, None, selectors, scope, None, 0)
                    {
                        let c = self.make_bits_const(&val);
                        self.db.node_mut(c).parent = Some(parent);
                        return c;
                    }
                    if let Some(wb) = scope.lookup_wide_param(base_name) {
                        if let Some(mux) =
                            self.build_packed_param_mux(wb, &pdims, selectors, scope, parent, sm)
                        {
                            return mux;
                        }
                    }
                }
            }
        }

        // Constant unpacked localparam/parameter array lookups (1D/2D/ND static or dynamic LUTs)
        if !base_name.is_empty() && !selectors.is_empty() {
            if let Some(carr) = scope.lookup_const_array(base_name).cloned() {
                let nd = carr.dims.len();
                if selectors.len() >= nd
                    && selectors[..nd]
                        .iter()
                        .all(|s| matches!(s.selector.as_deref(), Some(SyntaxNode::BitSelect(_))))
                {
                    let mut const_indices = Vec::with_capacity(nd);
                    let mut all_const = true;
                    for s in &selectors[..nd] {
                        let Some(SyntaxNode::BitSelect(bs)) = s.selector.as_deref() else {
                            all_const = false;
                            break;
                        };
                        if let Some(iv) = self.eval_const(&bs.expr, scope) {
                            const_indices.push(iv);
                        } else {
                            all_const = false;
                            break;
                        }
                    }
                    if all_const {
                        let mut val = carr
                            .flat_index(&const_indices)
                            .map(|fi| carr.elems[fi])
                            .unwrap_or_else(|| ConstBits::zero(carr.elem_width, carr.elem_signed));
                        let mut consumed = nd;
                        while consumed < selectors.len() {
                            match selectors[consumed].selector.as_deref() {
                                Some(SyntaxNode::BitSelect(bs)) => {
                                    if let Some(idx) = self.eval_const(&bs.expr, scope) {
                                        let bit = if idx >= 0 && (idx as u32) < val.width() {
                                            val.get_bit(idx as u32)
                                        } else {
                                            false
                                        };
                                        val = ConstBits::from_u64(u64::from(bit), 1, false);
                                        consumed += 1;
                                    } else {
                                        break;
                                    }
                                }
                                Some(SyntaxNode::RangeSelect(rs)) => {
                                    if let (Some(lv), Some(rv)) = (
                                        self.eval_const(&rs.left, scope),
                                        self.eval_const(&rs.right, scope),
                                    ) {
                                        let (hi, lo) = match rs.kind {
                                            SyntaxKind::SimpleRangeSelect => (lv.max(rv), lv.min(rv)),
                                            SyntaxKind::AscendingRangeSelect => (lv + rv - 1, lv),
                                            _ => (lv, lv - rv + 1),
                                        };
                                        val = val.slice(hi, lo);
                                        consumed += 1;
                                    } else {
                                        break;
                                    }
                                }
                                _ => break,
                            }
                        }
                        let c = self.make_bits_const(&val);
                        self.db.node_mut(c).parent = Some(parent);
                        if consumed == selectors.len() {
                            return c;
                        }
                        base_actual = Some(c);
                        cur_name.clear();
                        result = Some(c);
                        start_idx = consumed;
                    } else if !carr.elems.is_empty() && carr.elems.len() <= 1024 {
                        // Dynamic 1D/2D/ND constant LUT lookup: lower to UHDM VpiConditionOp mux chain
                        let mut idx_exprs = Vec::with_capacity(nd);
                        for s in &selectors[..nd] {
                            let Some(SyntaxNode::BitSelect(bs)) = s.selector.as_deref() else {
                                unreachable!()
                            };
                            idx_exprs.push(self.lower_expr(&bs.expr, scope, parent, sm));
                        }
                        let mut cur_node = self.make_bits_const(&carr.elems[carr.elems.len() - 1]);
                        self.db.node_mut(cur_node).parent = Some(parent);
                        for flat in (0..carr.elems.len() - 1).rev() {
                            let mut rem = flat;
                            let mut cond_node: Option<UhdmNodeId> = None;
                            for d in 0..nd {
                                let stride = carr.strides[d].max(1);
                                let off = rem / stride;
                                rem %= stride;
                                let (d_left, d_right) = carr.dims[d];
                                let raw_idx = if d_left <= d_right {
                                    d_left + off as i64
                                } else {
                                    d_left - off as i64
                                };
                                let eq_op = self.db.create(UhdmObjectType::Operation);
                                self.db.node_mut(eq_op).set_int("VpiOpType", VPI_EQ_OP as i64);
                                let idx_c = self.make_int_const(raw_idx, 32);
                                self.db.node_mut(idx_c).parent = Some(eq_op);
                                self.db.node_mut(eq_op).add_list_ref("Operands", idx_exprs[d]);
                                self.db.node_mut(eq_op).add_list_ref("Operands", idx_c);
                                cond_node = Some(match cond_node {
                                    None => eq_op,
                                    Some(prev_c) => {
                                        let and_op = self.db.create(UhdmObjectType::Operation);
                                        self.db
                                            .node_mut(and_op)
                                            .set_int("VpiOpType", VPI_LOG_AND_OP as i64);
                                        self.db.node_mut(prev_c).parent = Some(and_op);
                                        self.db.node_mut(eq_op).parent = Some(and_op);
                                        self.db.node_mut(and_op).add_list_ref("Operands", prev_c);
                                        self.db.node_mut(and_op).add_list_ref("Operands", eq_op);
                                        and_op
                                    }
                                });
                            }
                            let cond = cond_node.unwrap();
                            let elem_c = self.make_bits_const(&carr.elems[flat]);
                            let mux = self.db.create(UhdmObjectType::Operation);
                            self.db.node_mut(mux).parent = Some(parent);
                            self.db
                                .node_mut(mux)
                                .set_int("VpiOpType", VPI_CONDITION_OP as i64);
                            self.db.node_mut(cond).parent = Some(mux);
                            self.db.node_mut(elem_c).parent = Some(mux);
                            self.db.node_mut(cur_node).parent = Some(mux);
                            self.db.node_mut(mux).add_list_ref("Operands", cond);
                            self.db.node_mut(mux).add_list_ref("Operands", elem_c);
                            self.db.node_mut(mux).add_list_ref("Operands", cur_node);
                            cur_node = mux;
                        }
                        if selectors.len() == nd {
                            return cur_node;
                        }
                        base_actual = Some(cur_node);
                        cur_name.clear();
                        result = Some(cur_node);
                        start_idx = nd;
                    }
                }
            }
        }

        let unpacked_nd = if !base_name.is_empty() {
            scope.lookup_array_dims(base_name).map_or(0, |a| a.dims.len())
        } else {
            0
        };
        if self.opts.flatten_multidim_arrays && unpacked_nd >= 2 && selectors.len() >= unpacked_nd {
            if let Some(adi) = scope.lookup_array_dims(base_name) {
                let nd = adi.dims.len();
                let all_bit = selectors[..nd]
                    .iter()
                    .all(|s| matches!(s.selector.as_deref(), Some(SyntaxNode::BitSelect(_))));
                if all_bit {
                    let node = self.db.create(UhdmObjectType::BitSelect);
                    self.db.node_mut(node).parent = Some(parent);
                    if let Some(inner) = selectors[0].selector.as_deref() {
                        self.set_loc(node, inner, sm);
                    }
                    self.db.node_mut(node).set_string("VpiName", base_name);
                    if let Some(act) = base_actual {
                        self.db.node_mut(node).set_ref("Actual_group", act);
                    }
                    let flat_idx =
                        self.lower_flattened_array_index(&adi, &selectors[..nd], scope, node, sm);
                    self.db.node_mut(node).set_ref("VpiIndex", flat_idx);
                    base_actual = Some(node);
                    cur_name.clear();
                    result = Some(node);
                    start_idx = nd;
                }
            }
        } else if start_idx == 0 && unpacked_nd >= 1 && selectors.len() >= unpacked_nd {
            let all_bit = selectors[..unpacked_nd]
                .iter()
                .all(|s| matches!(s.selector.as_deref(), Some(SyntaxNode::BitSelect(_))));
            if all_bit {
                for sel in &selectors[..unpacked_nd] {
                    let Some(SyntaxNode::BitSelect(bs)) = sel.selector.as_deref() else {
                        unreachable!()
                    };
                    let node = self.db.create(UhdmObjectType::BitSelect);
                    self.db.node_mut(node).parent = Some(parent);
                    if let Some(inner) = sel.selector.as_deref() {
                        self.set_loc(node, inner, sm);
                    }
                    if !cur_name.is_empty() {
                        self.db.node_mut(node).set_string("VpiName", &cur_name);
                    }
                    if let Some(act) = base_actual {
                        self.db.node_mut(node).set_ref("Actual_group", act);
                    }
                    let idx_node = if let Some(iv) = self.eval_const(&bs.expr, scope) {
                        let c = self.make_uint_const(iv, 32);
                        self.db.node_mut(c).parent = Some(node);
                        c
                    } else {
                        self.lower_expr(&bs.expr, scope, node, sm)
                    };
                    self.db.node_mut(node).set_ref("VpiIndex", idx_node);
                    base_actual = Some(node);
                    cur_name.clear();
                    result = Some(node);
                    start_idx += 1;
                }
            }
        }

        // IEEE 1800 §7.4.1 multi-dimensional packed array slicing (e.g. logic [3:0][7:0] p; p[2] -> p[23:16])
        if start_idx == unpacked_nd && start_idx < selectors.len() {
            let pdims_opt = if !base_name.is_empty() {
                scope
                    .lookup_var_typespec(base_name)
                    .and_then(|ts_id| self.packed_dims_by_ts.get(&ts_id).cloned())
            } else {
                base_pdims.filter(|d| d.len() >= 2).map(|d| d.to_vec())
            };
            if let Some(pdims) = pdims_opt {
                if true {
                    let mut pdim_idx = 0usize;
                    while pdim_idx + 1 < pdims.len() && start_idx < selectors.len() {
                        let mut elem_w = 1i64;
                        for &(l, r) in &pdims[pdim_idx + 1..] {
                            elem_w *= (l - r).abs() + 1;
                        }
                        let (l0, r0) = pdims[pdim_idx];
                        match selectors[start_idx].selector.as_deref() {
                            Some(SyntaxNode::RangeSelect(rs0)) => {
                                let norm = |iv: i64| if l0 >= r0 { iv - r0 } else { r0 - iv };
                                let bounds = match (
                                    rs0.kind,
                                    self.eval_const(&rs0.left, scope),
                                    self.eval_const(&rs0.right, scope),
                                ) {
                                    (SyntaxKind::SimpleRangeSelect, Some(lv), Some(rv)) => {
                                        let a = norm(lv);
                                        let b = norm(rv);
                                        Some((a.min(b), a.max(b)))
                                    }
                                    (SyntaxKind::AscendingRangeSelect, Some(lv), Some(rv))
                                        if rv > 0 =>
                                    {
                                        let a = norm(lv);
                                        let b = norm(lv + rv - 1);
                                        Some((a.min(b), a.max(b)))
                                    }
                                    (SyntaxKind::DescendingRangeSelect, Some(lv), Some(rv))
                                        if rv > 0 =>
                                    {
                                        let a = norm(lv);
                                        let b = norm(lv - rv + 1);
                                        Some((a.min(b), a.max(b)))
                                    }
                                    _ => None,
                                };
                                if let Some((lo_idx, hi_idx)) = bounds {
                                    let lo = lo_idx * elem_w;
                                    let hi = (hi_idx + 1) * elem_w - 1;
                                    let ps = self.db.create(UhdmObjectType::PartSelect);
                                    self.db.node_mut(ps).parent = Some(parent);
                                    if let Some(inner) = selectors[start_idx].selector.as_deref() {
                                        self.set_loc(ps, inner, sm);
                                    }
                                    if !cur_name.is_empty() {
                                        self.db.node_mut(ps).set_string("VpiName", &cur_name);
                                    }
                                    if let Some(act) = base_actual {
                                        self.db.node_mut(ps).set_ref("Actual_group", act);
                                    }
                                    self.db.node_mut(ps).set_bool("VpiConstantSelect", true);
                                    let lc = self.make_uint_const(hi, 32);
                                    self.db.node_mut(lc).parent = Some(ps);
                                    let rc = self.make_uint_const(lo, 32);
                                    self.db.node_mut(rc).parent = Some(ps);
                                    self.db.node_mut(ps).set_ref("Left_range", lc);
                                    self.db.node_mut(ps).set_ref("Right_range", rc);
                                    base_actual = Some(ps);
                                    cur_name.clear();
                                    result = Some(ps);
                                    start_idx += 1;
                                }
                                break;
                            }
                            Some(SyntaxNode::BitSelect(bs0)) => {
                                if let Some(iv) = self.eval_const(&bs0.expr, scope) {
                                    let idx_from_lsb = if l0 >= r0 { iv - r0 } else { r0 - iv };
                                    let lo = idx_from_lsb * elem_w;
                                    let hi = lo + elem_w - 1;
                                    let ps = self.db.create(UhdmObjectType::PartSelect);
                                    self.db.node_mut(ps).parent = Some(parent);
                                    if let Some(inner) = selectors[start_idx].selector.as_deref() {
                                        self.set_loc(ps, inner, sm);
                                    }
                                    if !cur_name.is_empty() {
                                        self.db.node_mut(ps).set_string("VpiName", &cur_name);
                                    }
                                    if let Some(act) = base_actual {
                                        self.db.node_mut(ps).set_ref("Actual_group", act);
                                    }
                                    self.db.node_mut(ps).set_bool("VpiConstantSelect", true);
                                    let lc = self.make_uint_const(hi, 32);
                                    self.db.node_mut(lc).parent = Some(ps);
                                    let rc = self.make_uint_const(lo, 32);
                                    self.db.node_mut(rc).parent = Some(ps);
                                    self.db.node_mut(ps).set_ref("Left_range", lc);
                                    self.db.node_mut(ps).set_ref("Right_range", rc);
                                    base_actual = Some(ps);
                                    cur_name.clear();
                                    result = Some(ps);
                                } else {
                                    let ips = self.db.create(UhdmObjectType::IndexedPartSelect);
                                    self.db.node_mut(ips).parent = Some(parent);
                                    if let Some(inner) = selectors[start_idx].selector.as_deref() {
                                        self.set_loc(ips, inner, sm);
                                    }
                                    if !cur_name.is_empty() {
                                        self.db.node_mut(ips).set_string("VpiName", &cur_name);
                                    }
                                    if let Some(act) = base_actual {
                                        self.db.node_mut(ips).set_ref("Actual_group", act);
                                    }
                                    self.db
                                        .node_mut(ips)
                                        .set_int("VpiIndexedPartSelectType", VPI_POS_INDEXED as i64);
                                    let mut base_e = self.lower_expr(&bs0.expr, scope, ips, sm);
                                    if l0 < r0 {
                                        let sub = self.db.create(UhdmObjectType::Operation);
                                        self.db.node_mut(sub).parent = Some(ips);
                                        self.db
                                            .node_mut(sub)
                                            .set_int("VpiOpType", VPI_SUB_OP as i64);
                                        self.db.node_mut(base_e).parent = Some(sub);
                                        let r0c = self.make_uint_const(r0, 32);
                                        self.db.node_mut(r0c).parent = Some(sub);
                                        self.db.node_mut(sub).add_list_ref("Operands", r0c);
                                        self.db.node_mut(sub).add_list_ref("Operands", base_e);
                                        base_e = sub;
                                    } else if r0 != 0 {
                                        let sub = self.db.create(UhdmObjectType::Operation);
                                        self.db.node_mut(sub).parent = Some(ips);
                                        self.db
                                            .node_mut(sub)
                                            .set_int("VpiOpType", VPI_SUB_OP as i64);
                                        self.db.node_mut(base_e).parent = Some(sub);
                                        let r0c = self.make_uint_const(r0, 32);
                                        self.db.node_mut(r0c).parent = Some(sub);
                                        self.db.node_mut(sub).add_list_ref("Operands", base_e);
                                        self.db.node_mut(sub).add_list_ref("Operands", r0c);
                                        base_e = sub;
                                    }
                                    if elem_w != 1 {
                                        let mul = self.db.create(UhdmObjectType::Operation);
                                        self.db.node_mut(mul).parent = Some(ips);
                                        self.db
                                            .node_mut(mul)
                                            .set_int("VpiOpType", VPI_MULT_OP as i64);
                                        self.db.node_mut(base_e).parent = Some(mul);
                                        let ew = self.make_uint_const(elem_w, 32);
                                        self.db.node_mut(ew).parent = Some(mul);
                                        self.db.node_mut(mul).add_list_ref("Operands", base_e);
                                        self.db.node_mut(mul).add_list_ref("Operands", ew);
                                        base_e = mul;
                                    }
                                    let we = self.make_uint_const(elem_w, 32);
                                    self.db.node_mut(we).parent = Some(ips);
                                    self.db.node_mut(ips).set_ref("Base_expr", base_e);
                                    self.db.node_mut(ips).set_ref("Width_expr", we);
                                    base_actual = Some(ips);
                                    cur_name.clear();
                                    result = Some(ips);
                                }
                                start_idx += 1;
                                pdim_idx += 1;
                            }
                            _ => break,
                        }
                    }
                }
            }
        }

        for sel in &selectors[start_idx..] {
            let Some(inner) = sel.selector.as_deref() else {
                continue;
            };
            match inner {
                SyntaxNode::BitSelect(bs) => {
                    let node = self.db.create(UhdmObjectType::BitSelect);
                    self.db.node_mut(node).parent = Some(parent);
                    self.set_loc(node, inner, sm);
                    if !cur_name.is_empty() {
                        self.db.node_mut(node).set_string("VpiName", &cur_name);
                    }
                    if let Some(act) = base_actual {
                        self.db.node_mut(node).set_ref("Actual_group", act);
                    }
                    let idx = if let Some(iv) = self.eval_const(&bs.expr, scope) {
                        let c = self.make_uint_const(iv, 32);
                        self.db.node_mut(c).parent = Some(node);
                        c
                    } else {
                        self.lower_expr(&bs.expr, scope, node, sm)
                    };
                    self.db.node_mut(node).set_ref("VpiIndex", idx);
                    base_actual = Some(node);
                    cur_name.clear();
                    result = Some(node);
                }
                SyntaxNode::RangeSelect(rs) => {
                    if rs.kind == SyntaxKind::SimpleRangeSelect {
                        let ps = self.db.create(UhdmObjectType::PartSelect);
                        self.db.node_mut(ps).parent = Some(parent);
                        self.set_loc(ps, inner, sm);
                        if !cur_name.is_empty() {
                            self.db.node_mut(ps).set_string("VpiName", &cur_name);
                        }
                        if let Some(act) = base_actual {
                            self.db.node_mut(ps).set_ref("Actual_group", act);
                        }
                        self.db.node_mut(ps).set_bool("VpiConstantSelect", true);
                        let le = if let Some(lv) = self.eval_const(&rs.left, scope) {
                            let c = self.make_uint_const(lv, 32);
                            self.db.node_mut(c).parent = Some(ps);
                            c
                        } else {
                            self.lower_expr(&rs.left, scope, ps, sm)
                        };
                        let re = if let Some(rv) = self.eval_const(&rs.right, scope) {
                            let c = self.make_uint_const(rv, 32);
                            self.db.node_mut(c).parent = Some(ps);
                            c
                        } else {
                            self.lower_expr(&rs.right, scope, ps, sm)
                        };
                        self.db.node_mut(ps).set_ref("Left_range", le);
                        self.db.node_mut(ps).set_ref("Right_range", re);
                        base_actual = Some(ps);
                        cur_name.clear();
                        result = Some(ps);
                    } else {
                        let ips = self.db.create(UhdmObjectType::IndexedPartSelect);
                        self.db.node_mut(ips).parent = Some(parent);
                        self.set_loc(ips, inner, sm);
                        if !cur_name.is_empty() {
                            self.db.node_mut(ips).set_string("VpiName", &cur_name);
                        }
                        if let Some(act) = base_actual {
                            self.db.node_mut(ips).set_ref("Actual_group", act);
                        }
                        let itype = if rs.kind == SyntaxKind::AscendingRangeSelect {
                            VPI_POS_INDEXED
                        } else {
                            VPI_NEG_INDEXED
                        };
                        self.db
                            .node_mut(ips)
                            .set_int("VpiIndexedPartSelectType", itype as i64);
                        let be = if let Some(bv) = self.eval_const(&rs.left, scope) {
                            self.db.node_mut(ips).set_bool("VpiConstantSelect", true);
                            let c = self.make_uint_const(bv, 32);
                            self.db.node_mut(c).parent = Some(ips);
                            c
                        } else {
                            self.lower_expr(&rs.left, scope, ips, sm)
                        };
                        let we = if let Some(wv) = self.eval_const(&rs.right, scope) {
                            let c = self.make_uint_const(wv, 32);
                            self.db.node_mut(c).parent = Some(ips);
                            c
                        } else {
                            self.lower_expr(&rs.right, scope, ips, sm)
                        };
                        self.db.node_mut(ips).set_ref("Base_expr", be);
                        self.db.node_mut(ips).set_ref("Width_expr", we);
                        base_actual = Some(ips);
                        cur_name.clear();
                        result = Some(ips);
                    }
                }
                _ => {}
            }
        }
        if let Some(r) = result {
            r
        } else {
            let ro = self.db.create(UhdmObjectType::RefObj);
            self.db.node_mut(ro).parent = Some(parent);
            self.db.node_mut(ro).set_string("VpiName", base_name);
            if let Some(act) = base_actual {
                self.db.node_mut(ro).set_ref("Actual_group", act);
            }
            ro
        }
    }

    fn build_hier_path(
        &mut self,
        parts: &[String],
        syn: &SyntaxNode,
        scope: &ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        let hp = self.db.create(UhdmObjectType::HierPath);
        self.db.node_mut(hp).parent = Some(parent);
        self.set_loc(hp, syn, sm);
        let full = parts.join(".");
        self.db.node_mut(hp).set_string("VpiFullName", &full);

        let mut cur_ts = parts
            .first()
            .and_then(|r| scope.lookup_var_typespec(r));

        for (i, part) in parts.iter().enumerate() {
            let ro = self.db.create(UhdmObjectType::RefObj);
            self.db.node_mut(ro).parent = Some(hp);
            self.db.node_mut(ro).set_string("VpiName", part);
            if i == 0 {
                if let Some(decl_id) = scope.lookup_decl(part) {
                    self.db.node_mut(ro).set_ref("Actual_group", decl_id);
                }
            } else if let Some(ts) = cur_ts {
                let mnode = scope.lookup_struct_member(ts, part).or_else(|| {
                    self.top_struct_members
                        .get(&ts)
                        .and_then(|m| m.get(part).copied())
                });
                if let Some(mn) = mnode {
                    self.db.node_mut(ro).set_ref("Actual_group", mn);
                    cur_ts = self.db.node(mn).get_ref_field("Typespec");
                } else {
                    cur_ts = None;
                }
            }
            self.db.node_mut(hp).add_list_ref("Path_elems", ro);
        }
        hp
    }

    fn collect_dotted_parts_eval(
        &mut self,
        expr: &SyntaxNode,
        scope: &ScopeContext,
        out: &mut Vec<String>,
    ) -> bool {
        match expr {
            SyntaxNode::SystemName(sn) if sn.system_identifier.value_text() == "$root" => {
                out.push("$root".to_string());
                true
            }
            SyntaxNode::KeywordName(kn) if kn.kind == SyntaxKind::RootScope => {
                out.push("$root".to_string());
                true
            }
            SyntaxNode::IdentifierName(id) => {
                out.push(id.identifier.value_text().to_string());
                true
            }
            SyntaxNode::IdentifierSelectName(isn) => {
                let bname = isn.identifier.value_text();
                if scope.lookup_iface_array(bname).is_none() {
                    return false;
                }
                let mut name = bname.to_string();
                for sel in isn.selectors.iter() {
                    if let Some(SyntaxNode::BitSelect(bs)) = sel.selector.as_deref() {
                        if let Some(idx) = self.eval_const(&bs.expr, scope) {
                            name.push_str(&format!("[{idx}]"));
                            continue;
                        }
                    }
                    return false;
                }
                out.push(name);
                true
            }
            SyntaxNode::ElementSelectExpression(es) => {
                if !self.collect_dotted_parts_eval(&es.left, scope, out) || out.is_empty() {
                    return false;
                }
                let last_is_iface_arr = out
                    .last()
                    .is_some_and(|nm| scope.lookup_iface_array(nm).is_some());
                if !last_is_iface_arr {
                    return false;
                }
                if let Some(SyntaxNode::BitSelect(bs)) = es.select.selector.as_deref() {
                    if let Some(idx) = self.eval_const(&bs.expr, scope) {
                        if let Some(last) = out.last_mut() {
                            last.push_str(&format!("[{idx}]"));
                        }
                        return true;
                    }
                }
                false
            }
            SyntaxNode::MemberAccessExpression(ma) => {
                if !self.collect_dotted_parts_eval(&ma.left, scope, out) {
                    return false;
                }
                out.push(ma.name.value_text().to_string());
                true
            }
            SyntaxNode::ScopedName(sn) if sn.separator.kind == TokenKind::Dot => {
                self.collect_dotted_parts_eval(&sn.left, scope, out)
                    && self.collect_dotted_parts_eval(&sn.right, scope, out)
            }
            _ => false,
        }
    }

    fn collect_dotted_parts(expr: &SyntaxNode, out: &mut Vec<String>) -> bool {
        match expr {
            SyntaxNode::SystemName(sn) if sn.system_identifier.value_text() == "$root" => {
                out.push("$root".to_string());
                true
            }
            SyntaxNode::KeywordName(kn) if kn.kind == SyntaxKind::RootScope => {
                out.push("$root".to_string());
                true
            }
            SyntaxNode::IdentifierName(id) => {
                out.push(id.identifier.value_text().to_string());
                true
            }
            SyntaxNode::MemberAccessExpression(ma) => {
                if !Self::collect_dotted_parts(&ma.left, out) {
                    return false;
                }
                out.push(ma.name.value_text().to_string());
                true
            }
            SyntaxNode::ScopedName(sn) if sn.separator.kind == TokenKind::Dot => {
                Self::collect_dotted_parts(&sn.left, out)
                    && Self::collect_dotted_parts(&sn.right, out)
            }
            _ => false,
        }
    }

    // Bind paths before emitting the call. Preserve ordinary VPI operations
    // for both comparisons and additions so reload needs no source text.
    fn joint_draw(&mut self, method: &SyntaxNode, body: &ConstraintBlockSyntax,
                  scope: &mut ScopeContext, owner: UhdmNodeId, sm: &SourceManager,
                  task: bool) -> Option<UhdmNodeId> {
        let SyntaxNode::InvocationExpression(inv)=method else {return None};
        if !inv.attributes.is_empty() || body.items.is_empty() {return None;}
        let mut paths=Vec::new();
        let mut targets=Vec::new();
        for arg in inv.arguments.as_ref()?.parameters.nodes() {
            let SyntaxNode::OrderedArgument(ordered)=arg else {return None};
            let e=Self::unwrap_prop_expr(&ordered.expr)?;
            let mut path=Vec::new();
            if !Self::collect_dotted_parts(e,&mut path) || paths.contains(&path) {return None;}
            let decl=self.db.node(scope.lookup_decl(path.first()?)?);
            if path.len()==1 && (decl.get_bool_field("VpiConstantVariable") ||
                decl.object_type()==UhdmObjectType::ArrayVar) {return None;}
            paths.push(path);
            targets.push(e);
        }
        if targets.is_empty() || targets.len()>8 {return None;}
        let operand=|e:&SyntaxNode| -> Option<bool> {
            if let SyntaxNode::LiteralExpression(lit)=e {
                let raw=lit.literal.raw_text();
                if lit.kind!=SyntaxKind::IntegerLiteralExpression || raw.len()>10 ||
                    !raw.bytes().all(|b| b.is_ascii_digit()) || raw.parse::<i32>().is_err() {return None;}
                return Some(false);
            }
            let mut path=Vec::new();
            if !Self::collect_dotted_parts(e,&mut path) {return None;}
            scope.lookup_decl(path.first()?)?;
            if paths.contains(&path) {Some(true)} else if path.len()==1 {Some(false)} else {None}
        };
        let mut terms=Vec::new();
        let mut relational=targets.len()>1 || paths[0].len()>1;
        // Keep one conditional arm intact so the runtime can skip its
        // bounds when the constraint is inactive.
        let mut guard=None;
        let mut body=body;
        if body.items.len()==1 {
            if let SyntaxNode::ConditionalConstraint(branch)=body.items.iter().next()? {
                if relational || branch.else_clause.is_some() {return None;}
                let SyntaxNode::ConstraintBlock(arm)=branch.constraints.as_ref() else {return None};
                if arm.items.is_empty() {return None;}
                guard=Some(branch.condition.as_ref());
                body=arm;
            }
        }
        for item in body.items.iter() {
            let SyntaxNode::ExpressionConstraint(term)=item else {return None};
            if !term.soft.is_empty() {return None;}
            if guard.is_some() {terms.push(term.expr.as_ref()); continue;}
            let SyntaxNode::BinaryExpression(b)=term.expr.as_ref() else {return None};
            if !matches!(b.kind,SyntaxKind::EqualityExpression |
                SyntaxKind::LessThanExpression | SyntaxKind::GreaterThanExpression |
                SyntaxKind::LessThanEqualExpression | SyntaxKind::GreaterThanEqualExpression) {return None;}
            let l=operand(&b.left)?;
            let r=if let SyntaxNode::BinaryExpression(sum)=b.right.as_ref() {
                if sum.kind!=SyntaxKind::AddExpression || !operand(&sum.left)? ||
                    sum.right.kind()!=SyntaxKind::IntegerLiteralExpression || operand(&sum.right)? {return None;}
                relational=true;
                true
            } else {operand(&b.right)?};
            if !l && !r {return None;}
            relational |= (!l && b.left.kind()==SyntaxKind::IdentifierName) ||
                          (!r && b.right.kind()==SyntaxKind::IdentifierName);
            terms.push(term.expr.as_ref());
        }
        let call=self.db.create(if task {UhdmObjectType::MethodTaskCall} else {UhdmObjectType::MethodFuncCall});
        self.db.node_mut(call).parent=Some(owner);
        self.set_loc(call,method,sm);
        self.db.node_mut(call).set_string("VpiName",if guard.is_some() {"vfe.std.guarded.1"}
            else if relational {"vfe.std.joint.1"} else {"vfe.std.randomize.1"});
        if let Some(condition)=guard {
            let id=self.lower_expr(condition,scope,call,sm);
            self.db.node_mut(call).add_list_ref("Tf_call_args",id);
        }
        for (i,e) in targets.iter().enumerate() {
            let id=self.lower_expr(e,scope,call,sm);
            if i==0 {self.db.node_mut(call).set_ref("Prefix",id);}
            else {self.db.node_mut(call).add_list_ref("Tf_call_args",id);}
        }
        let block=self.db.create(UhdmObjectType::Constraint);
        self.db.node_mut(block).parent=Some(call);
        self.set_loc_token(block,&body.open_brace,sm);
        self.db.node_mut(block).set_bool("VpiIsConstraintEnabled",true);
        self.db.node_mut(call).set_ref("With",block);
        for term in terms {
            let op=self.lower_expr(term,scope,block,sm);
            self.db.node_mut(block).add_list_ref("Constraint_items",op);
        }
        Some(call)
    }

    // Keep receiver-relative names free of caller bindings. A complete
    // dotted target must identify this exact receiver before the field.
    // Match a simple or indexed receiver structurally before removing
    // its repeated prefix. Keep the child index as a constant node.
    fn handle_slot(&mut self, receiver: &SyntaxNode, body: &ConstraintBlockSyntax,
                   scope: &mut ScopeContext, owner: UhdmNodeId, sm: &SourceManager,
                   task: bool) -> Option<UhdmNodeId> {
        fn split<'s>(e:&'s SyntaxNode, p:&mut Vec<(&'s str,Option<&'s SyntaxNode>)>) -> Option<()> {
            if p.len()>=3 {return None;}
            match e {
                SyntaxNode::ElementSelectExpression(s) => {
                    split(&s.left,p)?;
                    let entry=p.last_mut()?;
                    let SyntaxNode::BitSelect(bit)=s.select.selector.as_deref()? else {return None};
                    if entry.1.is_some() || !matches!(bit.expr.kind(),SyntaxKind::IdentifierName|SyntaxKind::IntegerLiteralExpression) {return None;}
                    entry.1=Some(&bit.expr);
                }
                SyntaxNode::ScopedName(d) if d.separator.kind==TokenKind::Dot => {
                    split(&d.left,p)?;
                    split(&d.right,p)?;
                }
                SyntaxNode::MemberAccessExpression(m) => {
                    split(&m.left,p)?;
                    p.push((m.name.value_text(),None));
                }
                SyntaxNode::IdentifierName(id) => p.push((id.identifier.value_text(),None)),
                SyntaxNode::IdentifierSelectName(id) if id.selectors.len()==1 => {
                    let SyntaxNode::BitSelect(bit)=id.selectors.iter().next()?.selector.as_deref()? else {return None};
                    if !matches!(bit.expr.kind(),SyntaxKind::IdentifierName|SyntaxKind::IntegerLiteralExpression) {return None;}
                    p.push((id.identifier.value_text(),Some(&bit.expr)));
                }
                _ => return None,
            }
            Some(())
        }
        fn index(e:Option<&SyntaxNode>) -> Option<&str> {
            match e {
                Some(SyntaxNode::IdentifierName(n))=>Some(n.identifier.value_text()),
                Some(SyntaxNode::LiteralExpression(n))=>Some(n.literal.raw_text()),
                _=>None,
            }
        }
        fn decimal(raw:&str)->bool {
            raw.len()<=10 && raw.bytes().all(|c| c.is_ascii_digit()) && raw.parse::<i32>().is_ok()
        }
        let mut root=Vec::new();
        split(receiver,&mut root)?;
        if root.len()!=1 || body.items.is_empty() {return None;}
        scope.lookup_decl(root[0].0)?;
        let mut terms=Vec::new();
        for item in body.items.iter() {
            let SyntaxNode::ExpressionConstraint(term)=item else {return None};
            let SyntaxNode::BinaryExpression(b)=term.expr.as_ref() else {return None};
            if !term.soft.is_empty() || !b.attributes.is_empty() {return None;}
            let kind=match b.kind {
                SyntaxKind::EqualityExpression => VPI_EQ_OP,
                SyntaxKind::LessThanExpression => VPI_LT_OP,
                SyntaxKind::LessThanEqualExpression => VPI_LE_OP,
                SyntaxKind::GreaterThanExpression => VPI_GT_OP,
                SyntaxKind::GreaterThanEqualExpression => VPI_GE_OP,
                _ => return None,
            };
            let mut parts=Vec::new();
            split(&b.left,&mut parts)?;
            let (member,None)=parts.pop()? else {return None};
            let (array,Some(slot))=parts.pop()? else {return None};
            if !parts.is_empty() && (parts.len()!=1 || parts[0].0!=root[0].0 ||
                index(parts[0].1)!=index(root[0].1)) {return None;}
            if slot.kind()!=SyntaxKind::IntegerLiteralExpression || !decimal(index(Some(slot))?) {return None;}
            match b.right.as_ref() {
                SyntaxNode::LiteralExpression(l) if l.kind==SyntaxKind::IntegerLiteralExpression &&
                    decimal(l.literal.raw_text()) => (),
                SyntaxNode::IntegerVectorExpression(v) if !v.size.raw_text().is_empty() &&
                    v.base.raw_text().eq_ignore_ascii_case("'d") && !v.value.raw_text().is_empty() &&
                    v.value.raw_text().bytes().all(|c| c.is_ascii_digit()) => (),
                _=>return None,
            }
            terms.push((term,b,kind,array,slot,member));
        }
        let call=self.db.create(if task {UhdmObjectType::MethodTaskCall} else {UhdmObjectType::MethodFuncCall});
        self.db.node_mut(call).parent=Some(owner);
        self.set_loc(call,receiver,sm);
        self.db.node_mut(call).set_string("VpiName","randomize");
        let prefix=self.lower_expr(receiver,scope,call,sm);
        self.db.node_mut(call).set_ref("Prefix",prefix);
        let block=self.db.create(UhdmObjectType::Constraint);
        self.db.node_mut(block).parent=Some(call);
        self.set_loc_token(block,&body.open_brace,sm);
        self.db.node_mut(block).set_bool("VpiIsConstraintEnabled",true);
        self.db.node_mut(call).set_ref("With",block);
        let attr=self.db.create(UhdmObjectType::Attribute);
        self.db.node_mut(attr).parent=Some(block);
        self.db.node_mut(attr).set_string("VpiName","vfe.handle_slot.1");
        self.db.node_mut(block).add_list_ref("Attributes",attr);
        for (term,b,kind,array,slot,member) in terms {
            let op=self.db.create(UhdmObjectType::Operation);
            self.db.node_mut(op).parent=Some(block);
            self.set_loc(op,&term.expr,sm);
            self.db.node_mut(op).set_int("VpiOpType",kind as i64);
            let path=self.db.create(UhdmObjectType::HierPath);
            self.db.node_mut(path).parent=Some(op);
            self.set_loc(path,&b.left,sm);
            let select=self.db.create(UhdmObjectType::BitSelect);
            self.db.node_mut(select).parent=Some(path);
            self.db.node_mut(select).set_string("VpiName",array);
            let ix=self.lower_expr(slot,scope,select,sm);
            self.db.node_mut(select).set_ref("VpiIndex",ix);
            let field=self.db.create(UhdmObjectType::RefObj);
            self.db.node_mut(field).parent=Some(path);
            self.db.node_mut(field).set_string("VpiName",member);
            self.db.node_mut(path).add_list_ref("Path_elems",select);
            self.db.node_mut(path).add_list_ref("Path_elems",field);
            let rhs=self.lower_expr(&b.right,scope,op,sm);
            self.db.node_mut(op).add_list_ref("Operands",path);
            self.db.node_mut(op).add_list_ref("Operands",rhs);
            self.db.node_mut(block).add_list_ref("Constraint_items",op);
        }
        Some(call)
    }

    // The loop binds one index. Every operation projects a member of
    // that exact element. Validate the entire body before publishing it.
    fn handle_foreach(&mut self, receiver: &SyntaxNode, body: &ConstraintBlockSyntax,
                      scope: &mut ScopeContext, owner: UhdmNodeId, sm: &SourceManager,
                      task: bool) -> Option<UhdmNodeId> {
        let SyntaxNode::IdentifierName(root)=receiver else {return None};
        scope.lookup_decl(root.identifier.value_text())?;
        let source=body.items.iter().next()?;
        let SyntaxNode::LoopConstraint(clause)=source else {return None};
        let list=&clause.loop_list;
        let SyntaxNode::IdentifierName(array)=list.array_name.as_ref() else {return None};
        let SyntaxNode::IdentifierName(index)=list.loop_variables.nodes().next()? else {return None};
        let array=array.identifier.value_text();
        let index=index.identifier.value_text();
        let SyntaxNode::ConstraintBlock(arm)=clause.constraints.as_ref() else {return None};
        if list.loop_variables.len()!=1 || array==index || array.is_empty() || index.is_empty() ||
            arm.items.is_empty() {return None;}
        let mut terms=Vec::new();
        for item in arm.items.iter() {
            let SyntaxNode::ExpressionConstraint(term)=item else {return None};
            let SyntaxNode::BinaryExpression(b)=term.expr.as_ref() else {return None};
            let kind=match b.kind {
                SyntaxKind::EqualityExpression => VPI_EQ_OP,
                SyntaxKind::LessThanExpression => VPI_LT_OP,
                SyntaxKind::LessThanEqualExpression => VPI_LE_OP,
                SyntaxKind::GreaterThanExpression => VPI_GT_OP,
                SyntaxKind::GreaterThanEqualExpression => VPI_GE_OP,
                _ => return None,
            };
            let SyntaxNode::LiteralExpression(value)=b.right.as_ref() else {return None};
            let raw=value.literal.raw_text();
            if !term.soft.is_empty() || !b.attributes.is_empty() ||
                value.kind!=SyntaxKind::IntegerLiteralExpression || raw.len()>10 ||
                !raw.bytes().all(|c| c.is_ascii_digit()) || raw.parse::<i32>().is_err() {return None;}
            let (base,field)=match b.left.as_ref() {
                SyntaxNode::ScopedName(dot) if dot.separator.kind==TokenKind::Dot => {
                    let SyntaxNode::IdentifierName(name)=dot.right.as_ref() else {return None};
                    (dot.left.as_ref(),name.identifier.value_text())
                }
                SyntaxNode::MemberAccessExpression(dot) => (dot.left.as_ref(),dot.name.value_text()),
                _ => return None,
            };
            let SyntaxNode::IdentifierSelectName(path)=base else {return None};
            if path.identifier.value_text()!=array || path.selectors.len()!=1 || field.is_empty() {return None;}
            let SyntaxNode::BitSelect(bit)=path.selectors.iter().next()?.selector.as_deref()? else {return None};
            let SyntaxNode::IdentifierName(key)=bit.expr.as_ref() else {return None};
            if key.identifier.value_text()!=index {return None;}
            terms.push((term,b,kind,field));
        }
        let call=self.db.create(if task {UhdmObjectType::MethodTaskCall} else {UhdmObjectType::MethodFuncCall});
        self.db.node_mut(call).parent=Some(owner);
        self.set_loc(call,receiver,sm);
        self.db.node_mut(call).set_string("VpiName","randomize");
        let prefix=self.lower_expr(receiver,scope,call,sm);
        self.db.node_mut(call).set_ref("Prefix",prefix);
        let block=self.db.create(UhdmObjectType::Constraint);
        self.db.node_mut(block).parent=Some(call);
        self.set_loc_token(block,&body.open_brace,sm);
        self.db.node_mut(block).set_bool("VpiIsConstraintEnabled",true);
        self.db.node_mut(call).set_ref("With",block);
        let attr=self.db.create(UhdmObjectType::Attribute);
        self.db.node_mut(attr).parent=Some(block);
        self.db.node_mut(attr).set_string("VpiName","vfe.handle_foreach.1");
        self.db.node_mut(block).add_list_ref("Attributes",attr);
        let group=self.db.create(UhdmObjectType::ConstrForeach);
        self.db.node_mut(group).parent=Some(block);
        self.set_loc(group,source,sm);
        self.db.node_mut(block).add_list_ref("Constraint_items",group);
        let variable=self.db.create(UhdmObjectType::RefObj);
        self.db.node_mut(variable).parent=Some(group);
        self.db.node_mut(variable).set_string("VpiName",array);
        self.db.node_mut(group).set_ref("Variable",variable);
        let binder=self.db.create(UhdmObjectType::IntVar);
        self.db.node_mut(binder).parent=Some(group);
        self.db.node_mut(binder).set_string("VpiName",index);
        self.db.node_mut(group).add_list_ref("VpiLoopVars",binder);
        for (term,b,kind,field) in terms {
            let op=self.db.create(UhdmObjectType::Operation);
            self.db.node_mut(op).parent=Some(group);
            self.set_loc(op,&term.expr,sm);
            self.db.node_mut(op).set_int("VpiOpType",kind as i64);
            let lhs=self.db.create(UhdmObjectType::RefObj);
            self.db.node_mut(lhs).parent=Some(op);
            self.db.node_mut(lhs).set_string("VpiName",field);
            self.set_loc(lhs,&b.left,sm);
            let rhs=self.lower_expr(&b.right,scope,op,sm);
            self.db.node_mut(op).add_list_ref("Operands",lhs);
            self.db.node_mut(op).add_list_ref("Operands",rhs);
            self.db.node_mut(group).add_list_ref("Constraint_exprs",op);
        }
        Some(call)
    }

    // Preserve unsigned bounds and leave field binding to the receiver,
    // even when the caller also has a field of that name.
    fn receiver_bounds(&mut self, receiver: &SyntaxNode, body: &ConstraintBlockSyntax,
                       scope: &mut ScopeContext, owner: UhdmNodeId, sm: &SourceManager,
                       task: bool, selected: Option<&str>) -> Option<UhdmNodeId> {
        if body.items.is_empty() {return None;}
        let mut terms=Vec::new();
        let mut pending=Vec::new();
        for item in body.items.iter() {
            let SyntaxNode::ExpressionConstraint(term)=item else {return None};
            if !term.soft.is_empty() {return None;}
            pending.push(term.expr.as_ref());
        }
        pending.reverse();
        while let Some(expr)=pending.pop() {
            let SyntaxNode::BinaryExpression(b)=expr else {return None};
            if !b.attributes.is_empty() {return None;}
            if b.kind==SyntaxKind::LogicalAndExpression {
                // Preserve source order when flattening a conjunction.
                pending.push(b.right.as_ref());
                pending.push(b.left.as_ref());
                continue;
            }
            let kind=match b.kind {
                SyntaxKind::EqualityExpression => VPI_EQ_OP,
                SyntaxKind::InequalityExpression => VPI_NEQ_OP,
                SyntaxKind::LessThanExpression => VPI_LT_OP,
                SyntaxKind::LessThanEqualExpression => VPI_LE_OP,
                SyntaxKind::GreaterThanExpression => VPI_GT_OP,
                SyntaxKind::GreaterThanEqualExpression => VPI_GE_OP,
                _ => return None,
            };
            let name=match b.left.as_ref() {
                SyntaxNode::IdentifierName(n) => n.identifier.value_text(),
                SyntaxNode::ScopedName(d) if d.left.kind()==SyntaxKind::ThisHandle && d.separator.kind==TokenKind::Dot => {
                    let SyntaxNode::IdentifierName(n)=d.right.as_ref() else {return None};
                    n.identifier.value_text()
                }
                SyntaxNode::MemberAccessExpression(m) if m.left.kind()==SyntaxKind::ThisHandle => m.name.value_text(),
                _=>return None,
            };
            if let Some(target)=selected {
                let SyntaxNode::LiteralExpression(n)=b.right.as_ref() else {return None};
                let raw=n.literal.raw_text();
                if name!=target || b.kind==SyntaxKind::InequalityExpression ||
                    n.kind!=SyntaxKind::IntegerLiteralExpression ||
                    !raw.bytes().all(|c| c.is_ascii_digit()) {return None;}
                terms.push((expr,b,kind,name,32,raw.parse::<i32>().ok()? as i64,None));
                continue;
            }
            // Preserve signed int endpoints for decimal exclusions and
            // for any other decimal conjunct in the same expression.
            if let (SyntaxNode::IdentifierName(_),SyntaxNode::LiteralExpression(n))=(b.left.as_ref(),b.right.as_ref()) {
                let raw=n.literal.raw_text();
                if n.kind!=SyntaxKind::IntegerLiteralExpression || raw.len()>10 ||
                    !raw.bytes().all(|c| c.is_ascii_digit()) {return None;}
                terms.push((expr,b,kind,name,32,raw.parse::<i32>().ok()? as i64,None));
                continue;
            }
            // Preserve receiver lookup on both sides after serialization.
            if let (SyntaxNode::IdentifierName(_),SyntaxNode::IdentifierName(rhs))=(b.left.as_ref(),b.right.as_ref()) {
                if !matches!(b.kind,SyntaxKind::GreaterThanExpression|SyntaxKind::LessThanExpression) {return None;}
                terms.push((expr,b,kind,name,0,0,Some(rhs.identifier.value_text())));
                continue;
            }
            let SyntaxNode::IntegerVectorExpression(v)=b.right.as_ref() else {return None};
            if name.is_empty() || !v.base.raw_text().eq_ignore_ascii_case("'d") ||
                !v.size.raw_text().bytes().all(|c| c.is_ascii_digit()) ||
                !v.value.raw_text().bytes().all(|c| c.is_ascii_digit()) {return None;}
            let width=v.size.raw_text().parse::<i32>().ok()?;
            let value=v.value.raw_text().parse::<u32>().ok()? as i64;
            if !(1..=32).contains(&width) || value>=(1i64<<width) {return None;}
            terms.push((expr,b,kind,name,width,value,None));
        }
        let order=terms.first()?.6.is_some();
        if terms.iter().any(|t| t.6.is_some()!=order) {return None;}
        let call=self.db.create(if task {UhdmObjectType::MethodTaskCall} else {UhdmObjectType::MethodFuncCall});
        self.db.node_mut(call).parent=Some(owner);
        self.set_loc(call,receiver,sm);
        self.db.node_mut(call).set_string("VpiName","randomize");
        let prefix=self.lower_expr(receiver,scope,call,sm);
        self.db.node_mut(call).set_ref("Prefix",prefix);
        if let Some(target)=selected {
            let arg=self.db.create(UhdmObjectType::RefObj);
            self.db.node_mut(arg).parent=Some(call);
            self.db.node_mut(arg).set_string("VpiName",target);
            self.db.node_mut(call).add_list_ref("Tf_call_args",arg);
        }
        let block=self.db.create(UhdmObjectType::Constraint);
        self.db.node_mut(block).parent=Some(call);
        self.set_loc_token(block,&body.open_brace,sm);
        self.db.node_mut(block).set_bool("VpiIsConstraintEnabled",true);
        self.db.node_mut(call).set_ref("With",block);
        let attr=self.db.create(UhdmObjectType::Attribute);
        self.db.node_mut(attr).parent=Some(block);
        let typed=terms.iter().any(|t| t.1.kind==SyntaxKind::InequalityExpression ||
            t.1.right.kind()==SyntaxKind::IntegerVectorExpression);
        self.db.node_mut(attr).set_string("VpiName",if order {"vfe.field_order.1"}
            else if selected.is_some() {"vfe.object.field.1"}
            else if typed {"vfe.hard_intervals.4"} else {"vfe.hard_intervals.1"});
        self.db.node_mut(block).add_list_ref("Attributes",attr);
        for (expr,b,kind,name,width,value,peer) in terms {
            let op=self.db.create(UhdmObjectType::Operation);
            self.db.node_mut(op).parent=Some(block);
            self.set_loc(op,expr,sm);
            self.db.node_mut(op).set_int("VpiOpType",kind as i64);
            let field=self.db.create(UhdmObjectType::RefObj);
            self.db.node_mut(field).parent=Some(op);
            self.db.node_mut(field).set_string("VpiName",name);
            let bound=if let Some(other)=peer {
                let rhs=self.db.create(UhdmObjectType::RefObj);
                self.db.node_mut(rhs).set_string("VpiName",other);
                rhs
            } else if b.right.kind()==SyntaxKind::IntegerLiteralExpression {self.make_int_const(value,width)}
                      else {self.make_uint_const(value,width)};
            self.db.node_mut(bound).parent=Some(op);
            self.set_loc(bound,&b.right,sm);
            self.db.node_mut(op).add_list_ref("Operands",field);
            self.db.node_mut(op).add_list_ref("Operands",bound);
            self.db.node_mut(block).add_list_ref("Constraint_items",op);
        }
        Some(call)
    }

    fn object_relation(&mut self, receiver: &SyntaxNode, body: &ConstraintBlockSyntax,
                       scope: &mut ScopeContext, owner: UhdmNodeId, sm: &SourceManager,
                       task: bool) -> Option<UhdmNodeId> {
        if body.items.len()!=1 {return None;}
        if matches!(body.items.iter().next()?,SyntaxNode::LoopConstraint(_)) {
            return self.handle_foreach(receiver,body,scope,owner,sm,task);
        }
        // The .8 selector controls the second equality. It is not a hard pin.
        let mut item=body.items.iter().next()?;
        let mut selector=Vec::new();
        let guard=if let SyntaxNode::ConditionalConstraint(branch)=item {
            let SyntaxNode::BinaryExpression(test)=branch.condition.as_ref() else {return None};
            let SyntaxNode::LiteralExpression(value)=test.right.as_ref() else {return None};
            let raw=value.literal.raw_text();
            if branch.else_clause.is_some() || test.kind!=SyntaxKind::EqualityExpression ||
                value.kind!=SyntaxKind::IntegerLiteralExpression || raw.len()>10 ||
                !raw.bytes().all(|b| b.is_ascii_digit()) || raw.parse::<i32>().is_err() ||
                !Self::collect_dotted_parts(&test.left,&mut selector) || selector.is_empty() {return None;}
            item=branch.constraints.as_ref();
            Some((branch.condition.as_ref(),test))
        } else {None};
        let SyntaxNode::ExpressionConstraint(term)=item else {return None};
        if !term.soft.is_empty() {return None;}
        let SyntaxNode::BinaryExpression(b)=term.expr.as_ref() else {return None};
        let kind=match b.kind {
            SyntaxKind::EqualityExpression => VPI_EQ_OP,
            SyntaxKind::LessThanExpression => VPI_LT_OP,
            SyntaxKind::LessThanEqualExpression => VPI_LE_OP,
            SyntaxKind::GreaterThanExpression => VPI_GT_OP,
            SyntaxKind::GreaterThanEqualExpression => VPI_GE_OP,
            _ => return None,
        };
        let mut names=Vec::new();
        let mut path=Vec::new();
        if !Self::collect_dotted_parts(receiver,&mut names) || !Self::collect_dotted_parts(&b.left,&mut path)
            || path.is_empty() || (path.len()>1 && (path.len()!=names.len()+1 || !path.starts_with(&names))) {
            return None;
        }
        scope.lookup_decl(names.first()?)?;
        if guard.is_some() && (kind!=VPI_EQ_OP || (selector.len()>1 &&
            (selector.len()!=names.len()+1 || !selector.starts_with(&names)))) {return None;}
        let mut input=None;
        let name=match b.right.as_ref() {
            SyntaxNode::LiteralExpression(lit) if lit.kind==SyntaxKind::IntegerLiteralExpression => {
                let raw=lit.literal.raw_text();
                if raw.len()>10 || !raw.bytes().all(|b| b.is_ascii_digit()) || raw.parse::<i32>().is_err() {return None;}
                None
            }
            SyntaxNode::ScopedName(local) if kind==VPI_EQ_OP && local.left.kind()==SyntaxKind::LocalScope &&
                    local.separator.kind==TokenKind::DoubleColon => {
                let SyntaxNode::IdentifierName(id)=local.right.as_ref() else {return None};
                let key=id.identifier.value_text();
                let decl=scope.lookup_decl(key)?;
                let n=self.db.node(decl);
                if n.object_type()!=UhdmObjectType::IntVar ||
                    self.db.node(n.parent?).object_type()!=UhdmObjectType::ModuleInst {return None;}
                input=Some(decl);
                Some(key)
            }
            SyntaxNode::IdentifierName(id) if kind==VPI_EQ_OP &&
                !scope.enum_consts.contains_key(id.identifier.value_text()) => Some(id.identifier.value_text()),
            _ => return None,
        };
        let call=self.db.create(if task {UhdmObjectType::MethodTaskCall} else {UhdmObjectType::MethodFuncCall});
        self.db.node_mut(call).parent=Some(owner);
        self.set_loc(call,receiver,sm);
        self.db.node_mut(call).set_string("VpiName","randomize");
        let prefix=self.lower_expr(receiver,scope,call,sm);
        self.db.node_mut(call).set_ref("Prefix",prefix);
        let block=self.db.create(UhdmObjectType::Constraint);
        self.db.node_mut(block).parent=Some(call);
        self.set_loc_token(block,&body.open_brace,sm);
        self.db.node_mut(block).set_bool("VpiIsConstraintEnabled",true);
        self.db.node_mut(call).set_ref("With",block);
        let attr=self.db.create(UhdmObjectType::Attribute);
        self.db.node_mut(attr).parent=Some(block);
        self.db.node_mut(attr).set_string("VpiName",if guard.is_some() {
            "vfe.hard_intervals.8"
        } else if path.len()==1 && name.is_none() {
            "vfe.hard_intervals.1"
        } else {"vfe.hard_intervals.7"});
        self.db.node_mut(block).add_list_ref("Attributes",attr);
        if let Some((condition,test))=guard {
            let op=self.db.create(UhdmObjectType::Operation);
            self.db.node_mut(op).parent=Some(block);
            self.set_loc(op,condition,sm);
            self.db.node_mut(op).set_int("VpiOpType",VPI_EQ_OP as i64);
            let key=if selector.len()==1 {
                let r=self.db.create(UhdmObjectType::RefObj);
                self.db.node_mut(r).parent=Some(op);
                self.db.node_mut(r).set_string("VpiName",&selector[0]);
                r
            } else {self.lower_expr(&test.left,scope,op,sm)};
            self.set_loc(key,&test.left,sm);
            let value=self.lower_expr(&test.right,scope,op,sm);
            self.db.node_mut(op).add_list_ref("Operands",key);
            self.db.node_mut(op).add_list_ref("Operands",value);
            self.db.node_mut(block).add_list_ref("Constraint_items",op);
        }
        let op=self.db.create(UhdmObjectType::Operation);
        self.db.node_mut(op).parent=Some(block);
        self.set_loc(op,&term.expr,sm);
        self.db.node_mut(op).set_int("VpiOpType",kind as i64);
        let left=if path.len()==1 {
            let r=self.db.create(UhdmObjectType::RefObj);
            self.db.node_mut(r).parent=Some(op);
            self.db.node_mut(r).set_string("VpiName",&path[0]);
            r
        } else {self.lower_expr(&b.left,scope,op,sm)};
        let right=if let Some(key)=name {
            let r=self.db.create(UhdmObjectType::RefObj);
            self.db.node_mut(r).parent=Some(op);
            self.db.node_mut(r).set_string("VpiName",key);
            if let Some(decl)=input {self.db.node_mut(r).set_ref("Actual_group",decl);}
            r
        } else {self.lower_expr(&b.right,scope,op,sm)};
        self.set_loc(left,&b.left,sm);
        self.set_loc(right,&b.right,sm);
        self.db.node_mut(op).add_list_ref("Operands",left);
        self.db.node_mut(op).add_list_ref("Operands",right);
        self.db.node_mut(block).add_list_ref("Constraint_items",op);
        Some(call)
    }

    // Keep a pure terminal subscript list separate from the bound path.
    // Sharing Prefix with the predicate prevents a second index evaluation.
    fn selected_draw(
        &mut self,
        expr: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
        task: bool,
    ) -> Option<UhdmNodeId> {
        let SyntaxNode::ArrayOrRandomizeMethodExpression(aw) = expr else { return None };
        let SyntaxNode::InvocationExpression(inv) = aw.method.as_ref() else { return None };
        let body = aw.constraints.as_ref()?;
        if let SyntaxNode::MemberAccessExpression(m)=inv.left.as_ref() {
            if m.name.value_text()=="randomize" && aw.args.is_none() && inv.attributes.is_empty() &&
                inv.arguments.as_ref()?.parameters.len()==1 {
                if let Some(SyntaxNode::OrderedArgument(oa))=inv.arguments.as_ref()?.parameters.nodes().next() {
                    if let Some(SyntaxNode::IdentifierName(id))=Self::unwrap_prop_expr(&oa.expr) {
                        if matches!(body.items.iter().next(),Some(SyntaxNode::ExpressionConstraint(c))
                            if matches!(c.expr.as_ref(),SyntaxNode::BinaryExpression(_))) {
                            if let Some(call)=self.receiver_bounds(&m.left,body,scope,parent,sm,task,
                                Some(id.identifier.value_text())) {return Some(call);}
                            let bad=self.db.create(if task {UhdmObjectType::UnsupportedStmt} else {UhdmObjectType::UnsupportedExpr});
                            self.db.node_mut(bad).parent=Some(parent);
                            self.set_loc(bad,expr,sm);
                            let n=self.db.node(bad);
                            self.db.add_elaboration_error(format!("VFE_UNSUPPORTED_INLINE_CONSTRAINT {}:{} unsupported explicit field",n.file,n.line_no));
                            return Some(bad);
                        }
                    }
                }
            }
            if m.name.value_text()=="randomize" && inv.arguments.as_ref()?.parameters.is_empty() {
                if aw.args.is_none() && inv.attributes.is_empty() {
                    if let Some(call)=self.receiver_bounds(&m.left,body,scope,parent,sm,task,None) {return Some(call);}
                    if let Some(call)=self.handle_slot(&m.left,body,scope,parent,sm,task) {return Some(call);}
                    if let Some(call)=self.object_relation(&m.left,body,scope,parent,sm,task) {return Some(call);}
                }
                let bad=self.db.create(if task {UhdmObjectType::UnsupportedStmt} else {UhdmObjectType::UnsupportedExpr});
                self.db.node_mut(bad).parent=Some(parent);
                self.set_loc(bad,expr,sm);
                let n=self.db.node(bad);
                let msg=format!("VFE_UNSUPPORTED_INLINE_CONSTRAINT {}:{} unsupported object relation",n.file,n.line_no);
                self.db.add_elaboration_error(msg);
                return Some(bad);
            }
        }
        // Preserve the object receiver for explicit subobject predicates.
        let receiver = match inv.left.as_ref() {
            SyntaxNode::ScopedName(sc) if sc.separator.kind == TokenKind::DoubleColon &&
                Self::name_text(&sc.left)=="std" && Self::name_text(&sc.right)=="randomize" => None,
            SyntaxNode::MemberAccessExpression(m) if m.name.value_text()=="randomize" &&
                inv.arguments.as_ref()?.parameters.len()==1 => {
                let SyntaxNode::IdentifierName(id)=m.left.as_ref() else {return None};
                Some(id.identifier.value_text())
            }
            _ => return None,
        };
        if receiver.is_none() && aw.args.is_none() {
            if let Some(call)=self.joint_draw(&aw.method,body,scope,parent,sm,task) {return Some(call);}
        }
        fn path<'s>(e: &'s SyntaxNode, names: &mut Vec<String>, indices: &mut Vec<&'s SyntaxNode>) -> bool {
            fn index<'s>(s: &'s ElementSelectSyntax, indices: &mut Vec<&'s SyntaxNode>) -> bool {
                let Some(SyntaxNode::BitSelect(bit)) = s.selector.as_deref() else { return false };
                if !matches!(bit.expr.kind(),SyntaxKind::IdentifierName|SyntaxKind::IntegerLiteralExpression) {
                    return false;
                }
                indices.push(&bit.expr);
                true
            }
            match e {
                SyntaxNode::ElementSelectExpression(es) => path(&es.left,names,indices) && index(&es.select,indices),
                SyntaxNode::ScopedName(dot) => dot.separator.kind == TokenKind::Dot &&
                    ElaboratorImpl::collect_dotted_parts(&dot.left,names) && path(&dot.right,names,indices),
                SyntaxNode::IdentifierSelectName(id) => {
                    names.push(id.identifier.value_text().to_string());
                    id.selectors.iter().all(|s| index(s,indices))
                }
                _ => ElaboratorImpl::collect_dotted_parts(e,names),
            }
        }
        fn bound(e: &SyntaxNode) -> Option<i32> {
            let SyntaxNode::LiteralExpression(lit) = e else {return None};
            let raw = lit.literal.raw_text();
            if lit.kind != SyntaxKind::IntegerLiteralExpression || raw.len()>10 ||
                !raw.bytes().all(|b| b.is_ascii_digit()) {return None;}
            raw.parse().ok()
        }
        let mut lower = || -> Option<UhdmNodeId> {
            let args = &inv.arguments.as_ref()?.parameters;
            if aw.args.is_some() || !inv.attributes.is_empty() || args.len()!=1 || body.items.len()!=1 { return None; }
            let SyntaxNode::OrderedArgument(arg) = args.nodes().next()? else {return None};
            let value = Self::unwrap_prop_expr(&arg.expr)?;
            let SyntaxNode::ExpressionConstraint(term) = body.items.iter().next()? else {return None};
            let SyntaxNode::InsideExpression(inside) = term.expr.as_ref() else {return None};
            if !term.soft.is_empty() || inside.ranges.value_ranges.len()!=1 {return None;}
            let item = inside.ranges.value_ranges.nodes().next()?;
            let (mut target, mut predicate, mut source) = (Vec::new(),Vec::new(),Vec::new());
            let (mut indices, mut other) = (Vec::new(),Vec::new());
            if !path(&inside.expr,&mut predicate,&mut other) {return None;}
            if let Some(root) = receiver {
                let SyntaxNode::IdentifierName(handle)=value else {return None};
                if predicate.len()!=2 || predicate[0]!=handle.identifier.value_text() || other.is_empty() ||
                    other.iter().any(|ix| ix.kind()!=SyntaxKind::IntegerLiteralExpression) ||
                    !matches!(item,SyntaxNode::ValueRangeExpression(_)) {return None;}
                target.push(root.to_string());
                target.extend_from_slice(&predicate);
                indices.extend_from_slice(&other);
            } else if !path(value,&mut target,&mut indices) ||
                target!=predicate || indices.len()!=other.len() {return None;}
            let decl = scope.lookup_decl(target.first()?)?;
            for (x,y) in indices.iter().zip(other) {
                if x.kind()!=y.kind() || x.first_token()?.raw_text()!=y.first_token()?.raw_text() {return None;}
                if let SyntaxNode::IdentifierName(id) = x {scope.lookup_decl(id.identifier.value_text())?;}
            }
            let bounds = if let SyntaxNode::ValueRangeExpression(range) = item {
                let (lo,hi) = (bound(&range.left)?,bound(&range.right)?);
                if range.op.raw_text()!=":" || lo>hi {return None;}
                Some((lo,hi))
            } else {
                if !Self::collect_dotted_parts(item,&mut source) {return None;}
                scope.lookup_decl(source.first()?)?;
                None
            };
            if target.len()==1 && (self.db.node(decl).get_bool_field("VpiConstantVariable") ||
                indices.is_empty()==(self.db.node(decl).object_type()==UhdmObjectType::ArrayVar)) {return None;}
            let call=self.db.create(if task {UhdmObjectType::MethodTaskCall} else {UhdmObjectType::MethodFuncCall});
            self.db.node_mut(call).parent=Some(parent);
            self.set_loc(call,&aw.method,sm);
            let tag=if receiver.is_some() {"vfe.object.selection.1"} else if target.len()==1 && indices.is_empty() && source.len()<2 {
                "vfe.std.randomize.1"
            } else {"vfe.std.randomize.2"};
            self.db.node_mut(call).set_string("VpiName",tag.to_string());
            let prefix=self.draw_reference(&target,scope,call,value,sm);
            self.db.node_mut(call).set_ref("Prefix",prefix);
            for ix in indices {
                let arg=self.lower_expr(ix,scope,call,sm);
                self.db.node_mut(call).add_list_ref("Tf_call_args",arg);
            }
            let block=self.db.create(UhdmObjectType::Constraint);
            self.db.node_mut(block).parent=Some(call);
            self.set_loc_token(block,&body.open_brace,sm);
            self.db.node_mut(block).set_bool("VpiIsConstraintEnabled",true);
            self.db.node_mut(call).set_ref("With",block);
            let op=self.db.create(UhdmObjectType::Operation);
            self.db.node_mut(op).parent=Some(block);
            self.set_loc(op,&term.expr,sm);
            self.db.node_mut(op).set_int("VpiOpType",VPI_INSIDE_OP as i64);
            self.db.node_mut(block).add_list_ref("Constraint_items",op);
            self.db.node_mut(op).add_list_ref("Operands",prefix);
            let rhs=if let Some((lo,hi))=bounds {
                let r=self.db.create(UhdmObjectType::Range);
                self.db.node_mut(r).parent=Some(op);
                for (key,v) in [("Left_expr",lo),("Right_expr",hi)] {
                    let c=self.make_uint_const(v as i64,32);
                    self.db.node_mut(c).parent=Some(r);
                    self.db.node_mut(c).set_int("VpiConstType",VPI_INT_CONST as i64);
                    self.db.node_mut(c).set_string("VpiValue",format!("INT:{v}"));
                    self.db.node_mut(r).set_ref(key,c);
                }
                r
            } else {self.draw_reference(&source,scope,op,item,sm)};
            self.db.node_mut(op).add_list_ref("Operands",rhs);
            Some(call)
        };
        if let Some(call)=lower() {return Some(call);}
        let bad=self.db.create(if task {UhdmObjectType::UnsupportedStmt} else {UhdmObjectType::UnsupportedExpr});
        self.db.node_mut(bad).parent=Some(parent);
        self.set_loc(bad,&aw.method,sm);
        let n=self.db.node(bad);
        let message=format!("VFE_UNSUPPORTED_SCOPE_RANDOMIZE {}:{} invalid selected target or membership predicate",n.file,n.line_no);
        self.db.add_elaboration_error(message);
        Some(bad)
    }

    // The root has declaration identity. Member lookup is relative to the
    // receiver and must never fall back to a same-named local declaration.
    fn draw_reference(&mut self, names: &[String], scope: &ScopeContext, owner: UhdmNodeId,
                      loc: &SyntaxNode, sm: &SourceManager) -> UhdmNodeId {
        let path = (names.len()>1).then(|| self.db.create(UhdmObjectType::HierPath));
        let mut result=owner;
        for (i,name) in names.iter().enumerate() {
            let r=self.db.create(UhdmObjectType::RefObj);
            self.db.node_mut(r).parent=Some(path.unwrap_or(owner));
            self.db.node_mut(r).set_string("VpiName",name.clone());
            if i==0 {
                if let Some(root)=scope.lookup_decl(name) {self.db.node_mut(r).set_ref("Actual_group",root);}
            }
            if let Some(p)=path { self.db.node_mut(p).add_list_ref("Path_elems",r); }
            result=path.unwrap_or(r);
        }
        self.db.node_mut(result).parent=Some(owner);
        self.set_loc(result,loc,sm);
        result
    }

    fn lower_expr(
        &mut self,
        expr: &SyntaxNode,
        scope: &mut ScopeContext,
        parent: UhdmNodeId,
        sm: &SourceManager,
    ) -> UhdmNodeId {
        if let Some(draw)=self.selected_draw(expr,scope,parent,sm,false) { return draw; }
        match expr {
            SyntaxNode::ParenthesizedExpression(pe) => {
                self.lower_expr(&pe.expression, scope, parent, sm)
            }
            SyntaxNode::LiteralExpression(lit) => match lit.kind {
                SyntaxKind::IntegerLiteralExpression => {
                    let val = lit
                        .literal
                        .int_value()
                        .and_then(|iv| iv.as_u64())
                        .map(|u| u as i64)
                        .or_else(|| Self::parse_int_text(lit.literal.raw_text()))
                        .unwrap_or(0);
                    let c = self.make_int_const(val, 32);
                    let signed_ts = self.get_signed_const_ts();
                    self.db.node_mut(c).set_ref("Typespec", signed_ts);
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    c
                }
                SyntaxKind::UnbasedUnsizedLiteralExpression => {
                    let c = self.db.create(UhdmObjectType::Constant);
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    let raw = lit.literal.raw_text();
                    let ch = raw.chars().nth(1).unwrap_or('0');
                    let n = self.db.node_mut(c);
                    n.set_int("VpiConstType", VPI_BINARY_CONST as i64);
                    n.set_string("VpiValue", format!("BIN:{ch}"));
                    n.set_string("VpiDecompile", raw);
                    n.set_int("VpiSize", -1);
                    c
                }
                SyntaxKind::StringLiteralExpression => {
                    let c = self.db.create(UhdmObjectType::Constant);
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    let s = lit.literal.value_text().to_string();
                    let n = self.db.node_mut(c);
                    n.set_int("VpiConstType", VPI_STRING_CONST as i64);
                    n.set_string("VpiValue", format!("STRING:{s}"));
                    n.set_string("VpiDecompile", &s);
                    n.set_int("VpiSize", (s.len() * 8) as i64);
                    c
                }
                _ => {
                    let c = self.make_int_const(0, 32);
                    self.db.node_mut(c).parent = Some(parent);
                    c
                }
            },
            SyntaxNode::IntegerVectorExpression(vec) => {
                let base_txt = vec.base.raw_text().to_ascii_lowercase();
                let is_signed = base_txt.contains('s');
                let signed_ts = if is_signed {
                    Some(self.get_signed_const_ts())
                } else {
                    None
                };
                let c = self.db.create(UhdmObjectType::Constant);
                self.db.node_mut(c).parent = Some(parent);
                self.set_loc(c, expr, sm);
                let size = if vec.size.kind != TokenKind::Unknown {
                    Self::parse_int_text(vec.size.raw_text()).unwrap_or(32)
                } else {
                    32
                };
                let digits: String = vec
                    .value
                    .raw_text()
                    .chars()
                    .filter(|&ch| ch != '_')
                    .map(|ch| ch.to_ascii_lowercase())
                    .collect();
                let (ctype, prefix) = if base_txt.contains('h') {
                    (VPI_HEX_CONST, "HEX")
                } else if base_txt.contains('b') {
                    (VPI_BINARY_CONST, "BIN")
                } else if base_txt.contains('o') {
                    (VPI_OCT_CONST, "OCT")
                } else if is_signed {
                    (VPI_INT_CONST, "INT")
                } else {
                    (VPI_DEC_CONST, "DEC")
                };
                let full_raw = format!(
                    "{}{}{}",
                    vec.size.raw_text(),
                    vec.base.raw_text(),
                    vec.value.raw_text()
                );
                let n = self.db.node_mut(c);
                n.set_int("VpiConstType", ctype as i64);
                n.set_string("VpiValue", format!("{prefix}:{digits}"));
                n.set_string("VpiDecompile", full_raw);
                n.set_int("VpiSize", size);
                if let Some(ts) = signed_ts {
                    n.set_ref("Typespec", ts);
                }
                c
            }
            SyntaxNode::IdentifierName(id) => {
                let name = id.identifier.value_text().to_string();
                if let Some((subst, tail)) = self.lookup_let_arg_pop(&name) {
                    self.let_depth += 1;
                    let out = self.lower_expr(&subst, scope, parent, sm);
                    self.let_depth -= 1;
                    self.restore_let_arg_frames(tail);
                    return out;
                }
                if let Some(decl_id) = scope.lookup_decl(&name) {
                    let psize = if self.db.node(decl_id).object_type() == UhdmObjectType::Parameter {
                        self.db.node(decl_id).get_int_field("VpiSize").filter(|&s| s > 0)
                    } else {
                        None
                    };
                    let ro = self.db.create(UhdmObjectType::RefObj);
                    self.db.node_mut(ro).parent = Some(parent);
                    self.set_loc(ro, expr, sm);
                    self.db.node_mut(ro).set_string("VpiName", &name);
                    self.db.node_mut(ro).set_ref("Actual_group", decl_id);
                    if let Some(sz) = psize {
                        self.db.node_mut(ro).set_int("VpiSize", sz);
                    }
                    return ro;
                }
                if let Some(ld) = self.lookup_let_decl(&name) {
                    if self.let_depth < 16 {
                        self.let_depth += 1;
                        let out = self.lower_expr(&ld.expr, scope, parent, sm);
                        self.let_depth -= 1;
                        return out;
                    }
                }
                if let Some(wb) = scope.lookup_wide_param(&name) {
                    let c = if wb.width() != 32 || !wb.is_signed() {
                        self.make_bits_const(&wb)
                    } else {
                        self.make_int_const(wb.to_i64(), 32)
                    };
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    return c;
                }
                if let Some(v) = scope.lookup_param(&name) {
                    let c = self.make_int_const(v, 32);
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    return c;
                }
                if let Some(sv) = scope.lookup_string_param(&name) {
                    let c = self.db.create(UhdmObjectType::Constant);
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    let n = self.db.node_mut(c);
                    n.set_int("VpiConstType", VPI_STRING_CONST as i64);
                    n.set_string("VpiValue", format!("STRING:{sv}"));
                    n.set_string("VpiDecompile", &sv);
                    n.set_int("VpiSize", (sv.len() * 8) as i64);
                    return c;
                }
                let ro = self.db.create(UhdmObjectType::RefObj);
                self.db.node_mut(ro).parent = Some(parent);
                self.set_loc(ro, expr, sm);
                self.db.node_mut(ro).set_string("VpiName", &name);
                ro
            }
            SyntaxNode::IdentifierSelectName(isn) => {
                let name = isn.identifier.value_text().to_string();
                let sels: Vec<&ElementSelectSyntax> = isn.selectors.iter().collect();
                if let Some((subst, tail)) = self.lookup_let_arg_pop(&name) {
                    self.let_depth += 1;
                    let base = self.lower_expr(&subst, scope, parent, sm);
                    self.let_depth -= 1;
                    self.restore_let_arg_frames(tail);
                    let (bname, bactual) = if self.db.node(base).object_type() == UhdmObjectType::RefObj {
                        let bn = self
                            .db
                            .node(base)
                            .get_string_field("VpiName")
                            .unwrap_or("")
                            .to_string();
                        let ba = self.db.node(base).get_ref_field("Actual_group").or(Some(base));
                        (bn, ba)
                    } else {
                        (String::new(), Some(base))
                    };
                    return self.lower_select_chain(&bname, bactual, &sels, scope, parent, sm);
                }
                let decl_id = scope.lookup_decl(&name);
                self.lower_select_chain(&name, decl_id, &sels, scope, parent, sm)
            }
            SyntaxNode::ElementSelectExpression(_) => {
                let mut sels: Vec<&ElementSelectSyntax> = Vec::new();
                let mut cur: &SyntaxNode = expr;
                while let SyntaxNode::ElementSelectExpression(e) = cur {
                    sels.push(e.select.as_ref());
                    cur = e.left.as_ref();
                }
                sels.reverse();
                let (base_name, base_actual) = match cur {
                    SyntaxNode::IdentifierName(id) => {
                        let nm = id.identifier.value_text().to_string();
                        if let Some((subst, tail)) = self.lookup_let_arg_pop(&nm) {
                            self.let_depth += 1;
                            let base = self.lower_expr(&subst, scope, parent, sm);
                            self.let_depth -= 1;
                            self.restore_let_arg_frames(tail);
                            if self.db.node(base).object_type() == UhdmObjectType::RefObj {
                                let bn = self
                                    .db
                                    .node(base)
                                    .get_string_field("VpiName")
                                    .unwrap_or("")
                                    .to_string();
                                let ba = self
                                    .db
                                    .node(base)
                                    .get_ref_field("Actual_group")
                                    .or(Some(base));
                                (bn, ba)
                            } else {
                                (String::new(), Some(base))
                            }
                        } else {
                            let decl = scope.lookup_decl(&nm);
                            (nm, decl)
                        }
                    }
                    SyntaxNode::ScopedName(_) => {
                        if let Some(val) =
                            self.eval_select_chain_bits("", Some(cur), &sels, scope, None, 0)
                        {
                            let c = self.make_bits_const(&val);
                            self.db.node_mut(c).parent = Some(parent);
                            self.set_loc(c, expr, sm);
                            return c;
                        }
                        if let Some(mux) =
                            self.try_lower_scoped_packed_param_mux(cur, &sels, scope, parent, sm)
                        {
                            return mux;
                        }
                        let b = self.lower_expr(cur, scope, parent, sm);
                        (String::new(), Some(b))
                    }
                    other => {
                        let b = self.lower_expr(other, scope, parent, sm);
                        (String::new(), Some(b))
                    }
                };
                let base_pdims = if base_name.is_empty() {
                    self.resolve_expr_packed_dims(cur, scope)
                } else {
                    None
                };
                self.lower_select_chain_with_pdims(
                    &base_name,
                    base_actual,
                    &sels,
                    base_pdims.as_deref(),
                    scope,
                    parent,
                    sm,
                )
            }
            SyntaxNode::MemberAccessExpression(ma) => {
                let field_name = ma.name.value_text();
                let mut parts = Vec::new();
                if self.collect_dotted_parts_eval(expr, scope, &mut parts) && parts.len() >= 2 {
                    let dotted = parts.join(".");
                    if let Some(wb) = scope.lookup_wide_param(&dotted) {
                        let c = if wb.width() != 32 || !wb.is_signed() {
                            self.make_bits_const(&wb)
                        } else {
                            self.make_int_const(wb.to_i64(), 32)
                        };
                        self.db.node_mut(c).parent = Some(parent);
                        self.set_loc(c, expr, sm);
                        return c;
                    }
                    if let Some(decl_id) = scope.lookup_decl(&dotted) {
                        let ro = self.db.create(UhdmObjectType::RefObj);
                        self.db.node_mut(ro).parent = Some(parent);
                        self.db.node_mut(ro).set_string("VpiName", &dotted);
                        self.db.node_mut(ro).set_ref("Actual_group", decl_id);
                        self.set_loc(ro, expr, sm);
                        return ro;
                    }
                    return self.build_hier_path(&parts, expr, scope, parent, sm);
                }
                if let Some(ts_id) = self.resolve_expr_struct_typespec(&ma.left, scope) {
                    if let Some((hi, lo, member_type)) = self.find_struct_member_range(ts_id, field_name) {
                        let ps = self.db.create(UhdmObjectType::PartSelect);
                        self.db.node_mut(ps).parent = Some(parent);
                        self.set_loc(ps, expr, sm);
                        // Preserve the member declaration across storage lowering.
                        self.db.node_mut(ps).set_bool("VpiStructMember", true);
                        if let Some(ty) = member_type {
                            let reference = self.wrap_ref_typespec(ty, ps);
                            self.db.node_mut(ps).set_ref("Typespec", reference);
                        }
                        let base_node = self.lower_expr(&ma.left, scope, ps, sm);
                        let lr = self.make_int_const(hi as i64, 32);
                        let rr = self.make_int_const(lo as i64, 32);
                        self.db.node_mut(lr).parent = Some(ps);
                        self.db.node_mut(rr).parent = Some(ps);
                        let psn = self.db.node_mut(ps);
                        psn.set_ref("Actual_group", base_node);
                        psn.set_ref("Left_range", lr);
                        psn.set_ref("Right_range", rr);
                        psn.set_int("VpiSize", (hi - lo + 1) as i64);
                        return ps;
                    }
                }
                // Preserve a non-dotted receiver such as a queue
                // selection. A bare field loses both owner and index.
                let hp = self.db.create(UhdmObjectType::HierPath);
                self.db.node_mut(hp).parent = Some(parent);
                self.set_loc(hp, expr, sm);
                let receiver = self.lower_expr(&ma.left, scope, hp, sm);
                let field = self.db.create(UhdmObjectType::RefObj);
                self.db.node_mut(field).parent = Some(hp);
                self.db.node_mut(field).set_string("VpiName", field_name);
                self.db.node_mut(hp).add_list_ref("Path_elems", receiver);
                self.db.node_mut(hp).add_list_ref("Path_elems", field);
                hp
            }
            SyntaxNode::ScopedName(sn) => {
                if sn.separator.kind == TokenKind::Dot {
                    let mut parts = Vec::new();
                    if Self::collect_dotted_parts(expr, &mut parts) && parts.len() >= 2 {
                        let dotted = parts.join(".");
                        if let Some(wb) = scope.lookup_wide_param(&dotted) {
                            let c = if wb.width() != 32 || !wb.is_signed() {
                                self.make_bits_const(&wb)
                            } else {
                                self.make_int_const(wb.to_i64(), 32)
                            };
                            self.db.node_mut(c).parent = Some(parent);
                            self.set_loc(c, expr, sm);
                            return c;
                        }
                        return self.build_hier_path(&parts, expr, scope, parent, sm);
                    }
                }
                if let Some(wb) = self.eval_const_bits(expr, scope, None, 0) {
                    let c = if wb.width() != 32 || !wb.is_signed() {
                        self.make_bits_const(&wb)
                    } else {
                        self.make_int_const(wb.to_i64(), 32)
                    };
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    return c;
                }
                if let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierSelectName(isn)) =
                    (sn.left.as_ref(), sn.right.as_ref())
                {
                    let pn = p.identifier.value_text();
                    let snm = isn.identifier.value_text();
                    if !self.pkg_params.contains_key(pn) && self.packages.contains_key(pn) {
                        let mut tmp = ScopeContext::default();
                        self.import_package_into(pn, "*", &mut tmp);
                    }
                    let sels: Vec<&ElementSelectSyntax> = isn.selectors.iter().collect();
                    if let (Some(wb), Some(pdims)) = (
                        self.pkg_wide_params.get(pn).and_then(|m| m.get(snm).copied()),
                        self.pkg_param_packed_dims
                            .get(pn)
                            .and_then(|m| m.get(snm))
                            .cloned(),
                    ) {
                        if let Some(mux) =
                            self.build_packed_param_mux(wb, &pdims, &sels, scope, parent, sm)
                        {
                            return mux;
                        }
                    }
                }
                if let Some(v) = self.eval_const(expr, scope) {
                    let c = self.make_int_const(v, 32);
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    return c;
                }
                let ro = self.db.create(UhdmObjectType::RefObj);
                self.db.node_mut(ro).parent = Some(parent);
                self.set_loc(ro, expr, sm);
                self.db
                    .node_mut(ro)
                    .set_string("VpiName", expr.to_source_string().trim());
                ro
            }
            SyntaxNode::PrefixUnaryExpression(un) => {
                let op_type = match un.kind {
                    SyntaxKind::UnaryPlusExpression => VPI_PLUS_OP,
                    SyntaxKind::UnaryMinusExpression => VPI_MINUS_OP,
                    SyntaxKind::UnaryLogicalNotExpression => VPI_NOT_OP,
                    SyntaxKind::UnaryBitwiseNotExpression => VPI_BIT_NEG_OP,
                    SyntaxKind::UnaryBitwiseAndExpression => VPI_UNARY_AND_OP,
                    SyntaxKind::UnaryBitwiseNandExpression => VPI_UNARY_NAND_OP,
                    SyntaxKind::UnaryBitwiseOrExpression => VPI_UNARY_OR_OP,
                    SyntaxKind::UnaryBitwiseNorExpression => VPI_UNARY_NOR_OP,
                    SyntaxKind::UnaryBitwiseXorExpression => VPI_UNARY_XOR_OP,
                    SyntaxKind::UnaryBitwiseXnorExpression => VPI_UNARY_X_NOR_OP,
                    SyntaxKind::UnaryPreincrementExpression => VPI_PRE_INC_OP,
                    SyntaxKind::UnaryPredecrementExpression => VPI_PRE_DEC_OP,
                    _ => VPI_PLUS_OP,
                };
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db.node_mut(op).set_int("VpiOpType", op_type as i64);
                let operand = self.lower_expr(&un.operand, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", operand);
                op
            }
            SyntaxNode::PostfixUnaryExpression(pu) => {
                let op_type = if pu.kind == SyntaxKind::PostdecrementExpression {
                    VPI_POST_DEC_OP
                } else {
                    VPI_POST_INC_OP
                };
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db.node_mut(op).set_int("VpiOpType", op_type as i64);
                let operand = self.lower_expr(&pu.operand, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", operand);
                op
            }
            SyntaxNode::BinaryExpression(b) => {
                if b.kind == SyntaxKind::PowerExpression {
                    if let Some(cv) = self.eval_const(expr, scope) {
                        let c = self.make_uint_const(cv, 32);
                        self.db.node_mut(c).parent = Some(parent);
                        self.set_loc(c, expr, sm);
                        return c;
                    }
                    if self.eval_const(&b.left, scope) == Some(2) {
                        let op = self.db.create(UhdmObjectType::Operation);
                        self.db.node_mut(op).parent = Some(parent);
                        self.set_loc(op, expr, sm);
                        self.db
                            .node_mut(op)
                            .set_int("VpiOpType", VPI_L_SHIFT_OP as i64);
                        let one = self.make_uint_const(1, 32);
                        self.db.node_mut(one).parent = Some(op);
                        let r = self.lower_expr(&b.right, scope, op, sm);
                        self.db.node_mut(op).add_list_ref("Operands", one);
                        self.db.node_mut(op).add_list_ref("Operands", r);
                        return op;
                    }
                }
                if matches!(
                    b.kind,
                    SyntaxKind::EqualityExpression
                        | SyntaxKind::InequalityExpression
                        | SyntaxKind::CaseEqualityExpression
                        | SyntaxKind::CaseInequalityExpression
                ) {
                    if let (Some(ls), Some(rs)) = (
                        self.eval_const_string(&b.left, scope),
                        self.eval_const_string(&b.right, scope),
                    ) {
                        let is_eq = matches!(
                            b.kind,
                            SyntaxKind::EqualityExpression | SyntaxKind::CaseEqualityExpression
                        );
                        let val = i64::from((ls == rs) == is_eq);
                        let c = self.make_uint_const(val, 1);
                        self.db.node_mut(c).parent = Some(parent);
                        self.set_loc(c, expr, sm);
                        return c;
                    }
                }
                let op_type = match b.kind {
                    SyntaxKind::AddExpression => VPI_ADD_OP,
                    SyntaxKind::SubtractExpression => VPI_SUB_OP,
                    SyntaxKind::MultiplyExpression => VPI_MULT_OP,
                    SyntaxKind::DivideExpression => VPI_DIV_OP,
                    SyntaxKind::ModExpression => VPI_MOD_OP,
                    SyntaxKind::PowerExpression => VPI_POWER_OP,
                    SyntaxKind::BinaryAndExpression => VPI_BIT_AND_OP,
                    SyntaxKind::BinaryOrExpression => VPI_BIT_OR_OP,
                    SyntaxKind::BinaryXorExpression => VPI_BIT_XOR_OP,
                    SyntaxKind::BinaryXnorExpression => VPI_BIT_X_NOR_OP,
                    SyntaxKind::LogicalShiftLeftExpression => VPI_L_SHIFT_OP,
                    SyntaxKind::LogicalShiftRightExpression => VPI_R_SHIFT_OP,
                    SyntaxKind::ArithmeticShiftLeftExpression => VPI_ARITH_L_SHIFT_OP,
                    SyntaxKind::ArithmeticShiftRightExpression => VPI_ARITH_R_SHIFT_OP,
                    SyntaxKind::LogicalAndExpression => VPI_LOG_AND_OP,
                    SyntaxKind::LogicalOrExpression => VPI_LOG_OR_OP,
                    SyntaxKind::LogicalImplicationExpression => VPI_IMPLY_OP,
                    SyntaxKind::LogicalEquivalenceExpression => VPI_IFF_OP,
                    SyntaxKind::EqualityExpression => VPI_EQ_OP,
                    SyntaxKind::InequalityExpression => VPI_NEQ_OP,
                    SyntaxKind::CaseEqualityExpression => VPI_CASE_EQ_OP,
                    SyntaxKind::CaseInequalityExpression => VPI_CASE_NEQ_OP,
                    SyntaxKind::WildcardEqualityExpression => VPI_WILD_EQ_OP,
                    SyntaxKind::WildcardInequalityExpression => VPI_WILD_NEQ_OP,
                    SyntaxKind::LessThanExpression => VPI_LT_OP,
                    SyntaxKind::LessThanEqualExpression => VPI_LE_OP,
                    SyntaxKind::GreaterThanExpression => VPI_GT_OP,
                    SyntaxKind::GreaterThanEqualExpression => VPI_GE_OP,
                    _ => VPI_ADD_OP,
                };
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db.node_mut(op).set_int("VpiOpType", op_type as i64);
                let l = self.lower_expr(&b.left, scope, op, sm);
                let r = self.lower_expr(&b.right, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", l);
                self.db.node_mut(op).add_list_ref("Operands", r);
                op
            }
            SyntaxNode::ConditionalExpression(ce) => {
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db
                    .node_mut(op)
                    .set_int("VpiOpType", VPI_CONDITION_OP as i64);
                if let Some(first) = ce.predicate.conditions.nodes().next() {
                    let c = self.lower_expr(&first.expr, scope, op, sm);
                    self.db.node_mut(op).add_list_ref("Operands", c);
                }
                let t = self.lower_expr(&ce.left, scope, op, sm);
                let f = self.lower_expr(&ce.right, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", t);
                self.db.node_mut(op).add_list_ref("Operands", f);
                op
            }
            SyntaxNode::ConcatenationExpression(cc) => {
                self.lower_concat_list(cc, expr, scope, parent, sm)
            }
            SyntaxNode::MultipleConcatenationExpression(mc) => {
                let rep_const = self.eval_const(&mc.expression, scope);
                if rep_const.is_some_and(|r| r <= 0) || self.is_empty_concat(&mc.concatenation, scope)
                {
                    let z = self.make_uint_const(0, 0);
                    self.db.node_mut(z).parent = Some(parent);
                    self.set_loc(z, expr, sm);
                    return z;
                }
                if rep_const == Some(1) {
                    return self.lower_concat_list(&mc.concatenation, expr, scope, parent, sm);
                }
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db
                    .node_mut(op)
                    .set_int("VpiOpType", VPI_MULTI_CONCAT_OP as i64);
                let cnt = if let Some(rc) = rep_const {
                    let c = self.make_uint_const(rc, 32);
                    self.db.node_mut(c).parent = Some(op);
                    c
                } else {
                    self.lower_expr(&mc.expression, scope, op, sm)
                };
                self.db.node_mut(op).add_list_ref("Operands", cnt);
                let body = self.lower_concat_list(&mc.concatenation, expr, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", body);
                op
            }
            SyntaxNode::SystemName(sn) => {
                let call = self.db.create(UhdmObjectType::SysFuncCall);
                self.db.node_mut(call).parent = Some(parent);
                self.set_loc(call, expr, sm);
                self.db
                    .node_mut(call)
                    .set_string("VpiName", sn.system_identifier.value_text());
                call
            }
            SyntaxNode::InvocationExpression(inv) => {
                if let SyntaxNode::IdentifierName(id) = inv.left.as_ref() {
                    let lname = id.identifier.value_text().to_string();
                    if let Some(ld) = self.lookup_let_decl(&lname) {
                        if self.let_depth < 16 {
                            self.push_assertion_args(
                                ld.port_list.as_deref(),
                                inv.arguments.as_deref(),
                            );
                            self.let_depth += 1;
                            let out = self.lower_expr(&ld.expr, scope, parent, sm);
                            self.let_depth -= 1;
                            self.pop_assertion_args();
                            return out;
                        }
                    }
                }
                if let Some(fb) = self.try_fold_const_call(inv, scope, None, 0) {
                    let c = self.make_bits_const(&fb);
                    self.db.node_mut(c).parent = Some(parent);
                    return c;
                }
                if let Some(wb) = self.eval_const_bits(expr, scope, None, 0) {
                    let c = self.make_bits_const(&wb);
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    return c;
                }
                if let Some(cv) = self.eval_const(expr, scope) {
                    let c = self.make_int_const(cv, 32);
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    return c;
                }
                let (callee, is_sys) = match inv.left.as_ref() {
                    SyntaxNode::SystemName(sn) => {
                        (sn.system_identifier.value_text().to_string(), true)
                    }
                    SyntaxNode::IdentifierName(id) => (id.identifier.value_text().to_string(), false),
                    other => (other.to_source_string().trim().to_string(), false),
                };
                let call = self.db.create(if is_sys {
                    UhdmObjectType::SysFuncCall
                } else {
                    UhdmObjectType::FuncCall
                });
                self.db.node_mut(call).parent = Some(parent);
                self.set_loc(call, expr, sm);
                self.db.node_mut(call).set_string("VpiName", &callee);
                if !is_sys {
                    if let Some(tf) = scope
                        .lookup_decl(&callee)
                        .or_else(|| self.top_funcs.get(&callee).copied())
                    {
                        self.db.node_mut(call).set_ref("Function", tf);
                    }
                }
                if let Some(args) = &inv.arguments {
                    for arg in args.parameters.nodes() {
                        match arg {
                            SyntaxNode::OrderedArgument(oa) => {
                                if let Some(inner) = Self::unwrap_prop_expr(&oa.expr) {
                                    let ae = self.lower_expr(inner, scope, call, sm);
                                    self.db.node_mut(call).add_list_ref("Tf_call_args", ae);
                                }
                            }
                            SyntaxNode::NamedArgument(na) => {
                                if let Some(e) = &na.expr {
                                    if let Some(inner) = Self::unwrap_prop_expr(e) {
                                        let ae = self.lower_expr(inner, scope, call, sm);
                                        self.db.node_mut(call).add_list_ref("Tf_call_args", ae);
                                    }
                                }
                            }
                            _ => {}
                        }
                    }
                }
                call
            }
            SyntaxNode::CastExpression(ce) => {
                if let Some(wb) = self.eval_const_bits(expr, scope, None, 0) {
                    let c = self.make_bits_const(&wb);
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    return c;
                }
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db
                    .node_mut(op)
                    .set_int("VpiOpType", VPI_CAST_OP as i64);
                let inner = self.lower_expr(&ce.right.expression, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", inner);
                if let Some(w) = self.eval_const(&ce.left, scope) {
                    if w > 0 {
                        self.db.node_mut(op).set_int("VpiSize", w);
                    }
                } else {
                    let mut resolved_ts: Option<UhdmNodeId> = None;
                    match ce.left.as_ref() {
                        SyntaxNode::IdentifierName(id) => {
                            if let Some(ts) = scope.lookup_typedef(id.identifier.value_text()) {
                                resolved_ts = Some(ts);
                            }
                        }
                        SyntaxNode::ScopedName(sn) => {
                            if let (SyntaxNode::IdentifierName(p), SyntaxNode::IdentifierName(t)) =
                                (sn.left.as_ref(), sn.right.as_ref())
                            {
                                let pn = p.identifier.value_text();
                                let tn = t.identifier.value_text();
                                if !self.pkg_typedefs.contains_key(pn)
                                    && self.packages.contains_key(pn)
                                {
                                    let mut tmp = ScopeContext::default();
                                    self.import_package_into(pn, "*", &mut tmp);
                                }
                                if let Some(&ts) =
                                    self.pkg_typedefs.get(pn).and_then(|m| m.get(tn))
                                {
                                    resolved_ts = Some(ts);
                                }
                            }
                        }
                        _ => {}
                    }
                    if let Some(ts) = resolved_ts {
                        let w = self.typespec_width(ts);
                        if w > 0 {
                            self.db.node_mut(op).set_int("VpiSize", w);
                        }
                        self.db.node_mut(op).set_ref("Typespec", ts);
                    } else if Self::is_data_type_node(&ce.left) {
                        let ts = self.lower_typespec(Some(&ce.left), scope, Some(op), sm, "");
                        let w = self.typespec_width(ts);
                        if w > 0 {
                            self.db.node_mut(op).set_int("VpiSize", w);
                        }
                        self.db.node_mut(op).set_ref("Typespec", ts);
                    }
                }
                op
            }
            SyntaxNode::SignedCastExpression(sce) => {
                if let Some(wb) = self.eval_const_bits(expr, scope, None, 0) {
                    let c = self.make_bits_const(&wb);
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    return c;
                }
                let is_signed = sce.signing.kind == TokenKind::SignedKeyword;
                let ts = if is_signed {
                    self.get_signed_const_ts()
                } else {
                    self.get_unsigned_const_ts()
                };
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db
                    .node_mut(op)
                    .set_int("VpiOpType", VPI_CAST_OP as i64);
                self.db.node_mut(op).set_int("VpiSize", -1);
                self.db.node_mut(op).set_ref("Typespec", ts);
                let inner = self.lower_expr(&sce.inner.expression, scope, op, sm);
                self.db.node_mut(op).add_list_ref("Operands", inner);
                op
            }
            SyntaxNode::InsideExpression(ie) => {
                let mut acc: Option<UhdmNodeId> = None;
                for item in ie.ranges.value_ranges.nodes() {
                    let term = if let SyntaxNode::ValueRangeExpression(vre) = item {
                        let ge = self.db.create(UhdmObjectType::Operation);
                        self.db
                            .node_mut(ge)
                            .set_int("VpiOpType", VPI_GE_OP as i64);
                        let lhs_ge = self.lower_expr(&ie.expr, scope, ge, sm);
                        let rhs_ge = self.lower_expr(&vre.left, scope, ge, sm);
                        self.db.node_mut(ge).add_list_ref("Operands", lhs_ge);
                        self.db.node_mut(ge).add_list_ref("Operands", rhs_ge);

                        let le = self.db.create(UhdmObjectType::Operation);
                        self.db
                            .node_mut(le)
                            .set_int("VpiOpType", VPI_LE_OP as i64);
                        let lhs_le = self.lower_expr(&ie.expr, scope, le, sm);
                        let rhs_le = self.lower_expr(&vre.right, scope, le, sm);
                        self.db.node_mut(le).add_list_ref("Operands", lhs_le);
                        self.db.node_mut(le).add_list_ref("Operands", rhs_le);

                        let and_op = self.db.create(UhdmObjectType::Operation);
                        self.db
                            .node_mut(and_op)
                            .set_int("VpiOpType", VPI_LOG_AND_OP as i64);
                        self.db.node_mut(ge).parent = Some(and_op);
                        self.db.node_mut(le).parent = Some(and_op);
                        self.db.node_mut(and_op).add_list_ref("Operands", ge);
                        self.db.node_mut(and_op).add_list_ref("Operands", le);
                        and_op
                    } else {
                        let eq = self.db.create(UhdmObjectType::Operation);
                        self.db
                            .node_mut(eq)
                            .set_int("VpiOpType", VPI_WILD_EQ_OP as i64);
                        let lhs = self.lower_expr(&ie.expr, scope, eq, sm);
                        let rhs = self.lower_expr(item, scope, eq, sm);
                        self.db.node_mut(eq).add_list_ref("Operands", lhs);
                        self.db.node_mut(eq).add_list_ref("Operands", rhs);
                        eq
                    };
                    acc = match acc {
                        None => Some(term),
                        Some(prev) => {
                            let or_op = self.db.create(UhdmObjectType::Operation);
                            self.db
                                .node_mut(or_op)
                                .set_int("VpiOpType", VPI_LOG_OR_OP as i64);
                            self.db.node_mut(prev).parent = Some(or_op);
                            self.db.node_mut(term).parent = Some(or_op);
                            self.db.node_mut(or_op).add_list_ref("Operands", prev);
                            self.db.node_mut(or_op).add_list_ref("Operands", term);
                            Some(or_op)
                        }
                    };
                }
                let res = acc.unwrap_or_else(|| self.make_uint_const(0, 1));
                self.db.node_mut(res).parent = Some(parent);
                self.set_loc(res, expr, sm);
                res
            }
            SyntaxNode::AssignmentPatternExpression(ap) => match ap.pattern.as_ref() {
                SyntaxNode::SimpleAssignmentPattern(sap) => {
                    let active: Vec<&SyntaxNode> = sap
                        .items
                        .nodes()
                        .filter(|e| !self.is_zero_width_expr(e, scope))
                        .collect();
                    if active.is_empty() {
                        let z = self.make_uint_const(0, 0);
                        self.db.node_mut(z).parent = Some(parent);
                        self.set_loc(z, expr, sm);
                        z
                    } else if active.len() == 1 {
                        self.lower_expr(active[0], scope, parent, sm)
                    } else {
                        let op = self.db.create(UhdmObjectType::Operation);
                        self.db.node_mut(op).parent = Some(parent);
                        self.set_loc(op, expr, sm);
                        self.db
                            .node_mut(op)
                            .set_int("VpiOpType", VPI_CONCAT_OP as i64);
                        for e in active {
                            let le = self.lower_expr(e, scope, op, sm);
                            self.db.node_mut(op).add_list_ref("Operands", le);
                        }
                        op
                    }
                }
                SyntaxNode::ReplicatedAssignmentPattern(rap) => {
                    let cnt_v = self.eval_const(&rap.count_expr, scope);
                    if cnt_v.is_some_and(|r| r <= 0) {
                        let z = self.make_uint_const(0, 0);
                        self.db.node_mut(z).parent = Some(parent);
                        self.set_loc(z, expr, sm);
                        return z;
                    }
                    let active: Vec<&SyntaxNode> = rap
                        .items
                        .nodes()
                        .filter(|e| !self.is_zero_width_expr(e, scope))
                        .collect();
                    if active.is_empty() {
                        let z = self.make_uint_const(0, 0);
                        self.db.node_mut(z).parent = Some(parent);
                        self.set_loc(z, expr, sm);
                        return z;
                    }
                    if cnt_v == Some(1) {
                        if active.len() == 1 {
                            return self.lower_expr(active[0], scope, parent, sm);
                        }
                        let op = self.db.create(UhdmObjectType::Operation);
                        self.db.node_mut(op).parent = Some(parent);
                        self.set_loc(op, expr, sm);
                        self.db
                            .node_mut(op)
                            .set_int("VpiOpType", VPI_CONCAT_OP as i64);
                        for e in active {
                            let le = self.lower_expr(e, scope, op, sm);
                            self.db.node_mut(op).add_list_ref("Operands", le);
                        }
                        return op;
                    }
                    let op = self.db.create(UhdmObjectType::Operation);
                    self.db.node_mut(op).parent = Some(parent);
                    self.set_loc(op, expr, sm);
                    self.db
                        .node_mut(op)
                        .set_int("VpiOpType", VPI_MULTI_CONCAT_OP as i64);
                    let cnt = if let Some(rc) = cnt_v {
                        let c = self.make_uint_const(rc, 32);
                        self.db.node_mut(c).parent = Some(op);
                        c
                    } else {
                        self.lower_expr(&rap.count_expr, scope, op, sm)
                    };
                    self.db.node_mut(op).add_list_ref("Operands", cnt);
                    let body = if active.len() == 1 {
                        self.lower_expr(active[0], scope, op, sm)
                    } else {
                        let cop = self.db.create(UhdmObjectType::Operation);
                        self.db.node_mut(cop).parent = Some(op);
                        self.set_loc(cop, expr, sm);
                        self.db
                            .node_mut(cop)
                            .set_int("VpiOpType", VPI_CONCAT_OP as i64);
                        for e in active {
                            let le = self.lower_expr(e, scope, cop, sm);
                            self.db.node_mut(cop).add_list_ref("Operands", le);
                        }
                        cop
                    };
                    self.db.node_mut(op).add_list_ref("Operands", body);
                    op
                }
                SyntaxNode::StructuredAssignmentPattern(stap) => {
                    let mut default_expr: Option<&SyntaxNode> = None;
                    let mut named: Vec<(String, &SyntaxNode)> = Vec::new();
                    for item in stap.items.nodes() {
                        if let SyntaxNode::IdentifierName(id) = item.key.as_ref() {
                            named.push((
                                id.identifier.value_text().to_string(),
                                item.expr.as_ref(),
                            ));
                        } else {
                            default_expr = Some(item.expr.as_ref());
                        }
                    }
                    if named.is_empty() {
                        if let Some(de) = default_expr {
                            return self.lower_expr(de, scope, parent, sm);
                        }
                    }
                    let mut ordered: Vec<&SyntaxNode> = Vec::new();
                    if let Some(ty) = &ap.type_ {
                        let ts_id = self.lower_typespec(Some(ty), scope, Some(parent), sm, "");
                        if self.db.node(ts_id).object_type() == UhdmObjectType::StructTypespec {
                            let mems: Vec<UhdmNodeId> =
                                self.db.node(ts_id).get_list_field("Members").to_vec();
                            for m_id in mems {
                                let mname = self
                                    .db
                                    .node(m_id)
                                    .get_string_field("VpiName")
                                    .unwrap_or("")
                                    .to_string();
                                let mut chosen = default_expr;
                                for (k, e) in &named {
                                    if k == &mname {
                                        chosen = Some(*e);
                                        break;
                                    }
                                }
                                if let Some(ch) = chosen {
                                    ordered.push(ch);
                                }
                            }
                        }
                    }
                    if ordered.is_empty() {
                        for (_, e) in &named {
                            ordered.push(*e);
                        }
                    }
                    if ordered.is_empty() {
                        let c = self.make_uint_const(0, 32);
                        self.db.node_mut(c).parent = Some(parent);
                        self.set_loc(c, expr, sm);
                        c
                    } else if ordered.len() == 1 {
                        self.lower_expr(ordered[0], scope, parent, sm)
                    } else {
                        let op = self.db.create(UhdmObjectType::Operation);
                        self.db.node_mut(op).parent = Some(parent);
                        self.set_loc(op, expr, sm);
                        self.db
                            .node_mut(op)
                            .set_int("VpiOpType", VPI_CONCAT_OP as i64);
                        for e in ordered {
                            let le = self.lower_expr(e, scope, op, sm);
                            self.db.node_mut(op).add_list_ref("Operands", le);
                        }
                        op
                    }
                }
                _ => {
                    let c = self.make_uint_const(0, 32);
                    self.db.node_mut(c).parent = Some(parent);
                    self.set_loc(c, expr, sm);
                    c
                }
            },
            SyntaxNode::StreamingConcatenationExpression(sce) => {
                let is_reverse = sce.operator_token.raw_text == "<<";
                let items: Vec<&SyntaxNode> = sce
                    .expressions
                    .nodes()
                    .map(|se| se.expression.as_ref())
                    .collect();
                if items.is_empty() {
                    let z = self.make_uint_const(0, 0);
                    self.db.node_mut(z).parent = Some(parent);
                    self.set_loc(z, expr, sm);
                    return z;
                }
                if is_reverse && items.len() == 1 {
                    // Keep a located error node instead of accepting an identity operation.
                    let reject_stream = |this: &mut Self, reason: &str| {
                        let node = this.db.create(UhdmObjectType::Operation);
                        this.db.node_mut(node).parent = Some(parent);
                        this.set_loc(node, expr, sm);
                        let n = this.db.node(node);
                        let message = format!("VFE_STREAM_SLICE {}:{} {reason}", n.file, n.line_no);
                        this.db.add_elaboration_error(message);
                        node
                    };
                    let mut slice_w = 1i64;
                    if let Some(ss) = &sce.slice_size {
                        if let Some(sv) = self.eval_const(ss, scope) {
                            if sv <= 0 {
                                return reject_stream(self, "slice size must be positive");
                            }
                            slice_w = sv;
                        } else if let Some(bw) = self.eval_bits_of_expr(ss, scope) {
                            if bw > 0 {
                                slice_w = bw;
                            }
                        }
                    }
                    match self.eval_bits_of_expr(items[0], scope) {
                        Some(total_w) if total_w > slice_w => {
                            if (total_w - 1) / slice_w >= 64 {
                                return reject_stream(self, "more than 64 groups unsupported");
                            }
                            if total_w % slice_w != 0 && !matches!(items[0], SyntaxNode::IdentifierName(_)) {
                                return reject_stream(self, "partial groups require a single identifier");
                            }
                            // Include the short high group without rounding overflow.
                            // Extend repeated reads only to simple identifiers.
                            let n_slices = 1 + (total_w - 1) / slice_w;
                            let op = self.db.create(UhdmObjectType::Operation);
                            self.db.node_mut(op).parent = Some(parent);
                            self.set_loc(op, expr, sm);
                            self.db
                                .node_mut(op)
                                .set_int("VpiOpType", VPI_CONCAT_OP as i64);
                            let (bname, bactual) =
                                if let SyntaxNode::IdentifierName(id) = items[0] {
                                    let bn = id.identifier.value_text().to_string();
                                    let ba = scope.lookup_decl(&bn);
                                    (bn, ba)
                                } else {
                                    (String::new(), None)
                                };
                            // PartSelect bounds use the declared indices of a packed vector.
                            let (left, right) = scope.lookup_var_typespec(&bname)
                                .filter(|&ts| self.db.node(ts).get_list_field("Ranges").len() == 1)
                                .map(|ts| self.typespec_bounds(ts))
                                .unwrap_or((total_w - 1, 0));
                            let index = |offset| if left < right { right - offset } else { right + offset };
                            for s in 0..n_slices {
                                let start = s * slice_w;
                                let lo = index(start);
                                let hi = index(if s + 1 == n_slices { total_w - 1 } else { start + slice_w - 1 });
                                let ps = self.db.create(UhdmObjectType::PartSelect);
                                self.db.node_mut(ps).parent = Some(op);
                                self.set_loc(ps, expr, sm);
                                self.db.node_mut(ps).set_string("VpiName", &bname);
                                let act = match bactual {
                                    Some(a) => a,
                                    None => self.lower_expr(items[0], scope, ps, sm),
                                };
                                self.db.node_mut(ps).set_ref("Actual_group", act);
                                self.db.node_mut(ps).set_bool("VpiConstantSelect", true);
                                let lc = self.make_uint_const(hi, 32);
                                self.db.node_mut(lc).parent = Some(ps);
                                let rc = self.make_uint_const(lo, 32);
                                self.db.node_mut(rc).parent = Some(ps);
                                self.db.node_mut(ps).set_ref("Left_range", lc);
                                self.db.node_mut(ps).set_ref("Right_range", rc);
                                self.db.node_mut(op).add_list_ref("Operands", ps);
                            }
                            return op;
                        }
                        Some(width) if width > 0 => {} // A single group is unchanged.
                        _ => return reject_stream(self, "unknown packed source width"),
                    }
                }
                if items.len() == 1 {
                    return self.lower_expr(items[0], scope, parent, sm);
                }
                let op = self.db.create(UhdmObjectType::Operation);
                self.db.node_mut(op).parent = Some(parent);
                self.set_loc(op, expr, sm);
                self.db
                    .node_mut(op)
                    .set_int("VpiOpType", VPI_CONCAT_OP as i64);
                for e in items {
                    let le = self.lower_expr(e, scope, op, sm);
                    self.db.node_mut(op).add_list_ref("Operands", le);
                }
                op
            }
            _ => {
                let c = self.make_int_const(0, 32);
                self.db.node_mut(c).parent = Some(parent);
                self.set_loc(c, expr, sm);
                c
            }
        }
    }
}
