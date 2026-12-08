//! 4-state arbitrary-width SystemVerilog integer (SVInt) and single-bit Logic value.
//! Uses zero-allocation inline storage for <= 64-bit values.

use std::fmt;

/// Single 4-state SystemVerilog bit: 0, 1, X, or Z.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Logic {
    Zero,
    One,
    X,
    Z,
}

impl Logic {
    pub const fn as_char(self) -> char {
        match self {
            Logic::Zero => '0',
            Logic::One => '1',
            Logic::X => 'x',
            Logic::Z => 'z',
        }
    }

    pub const fn is_unknown(self) -> bool {
        matches!(self, Logic::X | Logic::Z)
    }
}

impl fmt::Display for Logic {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}", self.as_char())
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
enum SVIntRepr {
    Small { val: u64, unk: u64 },
    Big { val: Box<[u64]>, unk: Option<Box<[u64]>> },
}

/// Arbitrary-width 4-state SystemVerilog integer with zero-allocation inline storage for <= 64 bits.
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct SVInt {
    bit_width: u32,
    is_signed: bool,
    repr: SVIntRepr,
}

impl Default for SVInt {
    fn default() -> Self {
        Self::from_u64(32, 0, false)
    }
}

impl SVInt {
    pub const MAX_BITS: u32 = (1 << 24) - 1;

    #[inline]
    fn mask_small(bw: u32) -> u64 {
        if bw >= 64 {
            u64::MAX
        } else {
            (1u64 << bw) - 1
        }
    }

    #[inline]
    pub fn from_u64(bit_width: u32, value: u64, is_signed: bool) -> Self {
        let bw = bit_width.max(1);
        if bw <= 64 {
            let mask = Self::mask_small(bw);
            return Self {
                bit_width: bw,
                is_signed,
                repr: SVIntRepr::Small {
                    val: value & mask,
                    unk: 0,
                },
            };
        }
        let words = ((bw as usize) + 63) / 64;
        let mut val = vec![0u64; words].into_boxed_slice();
        val[0] = value;
        let mut res = Self {
            bit_width: bw,
            is_signed,
            repr: SVIntRepr::Big { val, unk: None },
        };
        res.clear_unused_bits();
        res
    }

    #[inline]
    pub fn from_i64(bit_width: u32, value: i64, is_signed: bool) -> Self {
        let bw = bit_width.max(1);
        if bw <= 64 {
            let mask = Self::mask_small(bw);
            return Self {
                bit_width: bw,
                is_signed,
                repr: SVIntRepr::Small {
                    val: (value as u64) & mask,
                    unk: 0,
                },
            };
        }
        let words = ((bw as usize) + 63) / 64;
        let fill = if value < 0 { u64::MAX } else { 0 };
        let mut val = vec![fill; words].into_boxed_slice();
        val[0] = value as u64;
        let mut res = Self {
            bit_width: bw,
            is_signed,
            repr: SVIntRepr::Big { val, unk: None },
        };
        res.clear_unused_bits();
        res
    }

    pub fn from_logic(bit_width: u32, bit: Logic, is_signed: bool) -> Self {
        let bw = bit_width.max(1);
        let (v_fill, u_fill) = match bit {
            Logic::Zero => (0u64, 0u64),
            Logic::One => (u64::MAX, 0u64),
            Logic::X => (0u64, u64::MAX),
            Logic::Z => (u64::MAX, u64::MAX),
        };
        if bw <= 64 {
            let mask = Self::mask_small(bw);
            return Self {
                bit_width: bw,
                is_signed,
                repr: SVIntRepr::Small {
                    val: v_fill & mask,
                    unk: u_fill & mask,
                },
            };
        }
        let words = ((bw as usize) + 63) / 64;
        let mut res = Self {
            bit_width: bw,
            is_signed,
            repr: SVIntRepr::Big {
                val: vec![v_fill; words].into_boxed_slice(),
                unk: if u_fill != 0 {
                    Some(vec![u_fill; words].into_boxed_slice())
                } else {
                    None
                },
            },
        };
        res.clear_unused_bits();
        res
    }

    pub fn from_words(bit_width: u32, val: Vec<u64>, unk: Option<Vec<u64>>, is_signed: bool) -> Self {
        let bw = bit_width.max(1);
        if bw <= 64 {
            let mask = Self::mask_small(bw);
            let v0 = val.first().copied().unwrap_or(0) & mask;
            let u0 = unk.as_ref().and_then(|u| u.first().copied()).unwrap_or(0) & mask;
            return Self {
                bit_width: bw,
                is_signed,
                repr: SVIntRepr::Small { val: v0, unk: u0 },
            };
        }
        let words = ((bw as usize) + 63) / 64;
        let mut v = val;
        v.resize(words, 0);
        let u = unk.and_then(|mut uvec| {
            uvec.resize(words, 0);
            if uvec.iter().all(|&w| w == 0) {
                None
            } else {
                Some(uvec.into_boxed_slice())
            }
        });
        let mut res = Self {
            bit_width: bw,
            is_signed,
            repr: SVIntRepr::Big {
                val: v.into_boxed_slice(),
                unk: u,
            },
        };
        res.clear_unused_bits();
        res
    }

    #[inline]
    pub const fn bit_width(&self) -> u32 {
        self.bit_width
    }

    #[inline]
    pub const fn is_signed(&self) -> bool {
        self.is_signed
    }

    #[inline]
    pub fn has_unknown(&self) -> bool {
        match &self.repr {
            SVIntRepr::Small { unk, .. } => *unk != 0,
            SVIntRepr::Big { unk, .. } => unk.as_ref().is_some_and(|u| u.iter().any(|&w| w != 0)),
        }
    }

    #[inline]
    pub fn as_u64(&self) -> Option<u64> {
        match &self.repr {
            SVIntRepr::Small { val, unk } => {
                if *unk == 0 {
                    Some(*val)
                } else {
                    None
                }
            }
            SVIntRepr::Big { val, unk } => {
                if unk.as_ref().is_some_and(|u| u.iter().any(|&w| w != 0)) {
                    return None;
                }
                if val.iter().skip(1).any(|&w| w != 0) {
                    return None;
                }
                Some(val[0])
            }
        }
    }

    pub fn as_i64(&self) -> Option<i64> {
        if self.has_unknown() {
            return None;
        }
        if !self.is_signed {
            let v = self.as_u64()?;
            return i64::try_from(v).ok();
        }
        match &self.repr {
            SVIntRepr::Small { val, .. } => {
                let raw = *val;
                if self.bit_width == 64 {
                    Some(raw as i64)
                } else {
                    let shift = 64 - self.bit_width;
                    Some(((raw << shift) as i64) >> shift)
                }
            }
            SVIntRepr::Big { val, .. } => {
                let sign_word = if (val[0] >> 63) != 0 { u64::MAX } else { 0 };
                let rem = self.bit_width % 64;
                let top_expected = if sign_word != 0 && rem != 0 {
                    (1u64 << rem) - 1
                } else {
                    sign_word
                };
                let n = val.len();
                if val[1..n - 1].iter().all(|&w| w == sign_word) && val[n - 1] == top_expected {
                    Some(val[0] as i64)
                } else {
                    None
                }
            }
        }
    }

    pub fn get_bit(&self, idx: u32) -> Logic {
        if idx >= self.bit_width {
            return Logic::Zero;
        }
        let (v, u) = match &self.repr {
            SVIntRepr::Small { val, unk } => ((*val >> idx) & 1, (*unk >> idx) & 1),
            SVIntRepr::Big { val, unk } => {
                let word = (idx / 64) as usize;
                let bit = idx % 64;
                let v = (val[word] >> bit) & 1;
                let u = unk.as_ref().map_or(0, |uv| (uv[word] >> bit) & 1);
                (v, u)
            }
        };
        match (u, v) {
            (0, 0) => Logic::Zero,
            (0, 1) => Logic::One,
            (1, 0) => Logic::X,
            _ => Logic::Z,
        }
    }

    pub fn set_bit(&mut self, idx: u32, logic: Logic) {
        if idx >= self.bit_width {
            return;
        }
        match &mut self.repr {
            SVIntRepr::Small { val, unk } => {
                let mask = 1u64 << idx;
                match logic {
                    Logic::Zero => {
                        *val &= !mask;
                        *unk &= !mask;
                    }
                    Logic::One => {
                        *val |= mask;
                        *unk &= !mask;
                    }
                    Logic::X => {
                        *val &= !mask;
                        *unk |= mask;
                    }
                    Logic::Z => {
                        *val |= mask;
                        *unk |= mask;
                    }
                }
            }
            SVIntRepr::Big { val, unk } => {
                let word = (idx / 64) as usize;
                let bit = idx % 64;
                let mask = 1u64 << bit;
                match logic {
                    Logic::Zero => {
                        val[word] &= !mask;
                        if let Some(u) = unk {
                            u[word] &= !mask;
                        }
                    }
                    Logic::One => {
                        val[word] |= mask;
                        if let Some(u) = unk {
                            u[word] &= !mask;
                        }
                    }
                    Logic::X => {
                        val[word] &= !mask;
                        let u = unk.get_or_insert_with(|| vec![0; val.len()].into_boxed_slice());
                        u[word] |= mask;
                    }
                    Logic::Z => {
                        val[word] |= mask;
                        let u = unk.get_or_insert_with(|| vec![0; val.len()].into_boxed_slice());
                        u[word] |= mask;
                    }
                }
            }
        }
    }

    fn clear_unused_bits(&mut self) {
        let rem = self.bit_width % 64;
        if rem != 0 {
            let mask = (1u64 << rem) - 1;
            match &mut self.repr {
                SVIntRepr::Small { val, unk } => {
                    *val &= mask;
                    *unk &= mask;
                }
                SVIntRepr::Big { val, unk } => {
                    if let Some(last) = val.last_mut() {
                        *last &= mask;
                    }
                    if let Some(u) = unk {
                        if let Some(last) = u.last_mut() {
                            *last &= mask;
                        }
                        if u.iter().all(|&w| w == 0) {
                            *unk = None;
                        }
                    }
                }
            }
        }
    }
}

impl fmt::Display for SVInt {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        if let Some(v) = self.as_u64() {
            if !self.is_signed {
                return write!(f, "{}'d{}", self.bit_width, v);
            }
        }
        if let Some(v) = self.as_i64() {
            if self.is_signed {
                return write!(f, "{}'sd{}", self.bit_width, v);
            }
        }
        write!(f, "{}'{}b", self.bit_width, if self.is_signed { "s" } else { "" })?;
        for i in (0..self.bit_width).rev() {
            write!(f, "{}", self.get_bit(i).as_char())?;
        }
        Ok(())
    }
}
