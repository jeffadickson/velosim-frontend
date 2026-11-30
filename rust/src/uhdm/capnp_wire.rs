//! Zero-dependency Cap'n Proto wire codec (packed stream, multi-segment reader,
//! single-segment writer) wire-compatible with UHDM `.uhdm` archives.

use std::cell::Cell;

pub const DEFAULT_MAX_UNPACKED_BYTES: usize = 128 * 1024 * 1024;
const MAX_SEGMENTS: usize = 4096;
const MAX_TRAVERSAL_WORDS: i64 = 64 * 1024 * 1024;
const MAX_NESTING_DEPTH: usize = 128;

pub struct CapnpPackedStream;

impl CapnpPackedStream {
    #[inline]
    fn compute_tag_word(w: u64) -> u8 {
        if w == 0 {
            return 0;
        }
        let b = w.to_le_bytes();
        let mut tag = 0u8;
        if b[0] != 0 { tag |= 1 << 0; }
        if b[1] != 0 { tag |= 1 << 1; }
        if b[2] != 0 { tag |= 1 << 2; }
        if b[3] != 0 { tag |= 1 << 3; }
        if b[4] != 0 { tag |= 1 << 4; }
        if b[5] != 0 { tag |= 1 << 5; }
        if b[6] != 0 { tag |= 1 << 6; }
        if b[7] != 0 { tag |= 1 << 7; }
        tag
    }

    pub fn unpack(packed: &[u8]) -> Result<Vec<u8>, String> {
        Self::unpack_with_limit(packed, DEFAULT_MAX_UNPACKED_BYTES)
    }

    pub fn unpack_with_limit(packed: &[u8], max_bytes: usize) -> Result<Vec<u8>, String> {
        let init_cap = packed.len().saturating_mul(2).clamp(256, max_bytes.max(256));
        let mut out = Vec::with_capacity(init_cap);
        let mut pos = 0usize;
        while pos < packed.len() {
            let tag = packed[pos];
            pos += 1;
            if tag == 0x00 {
                if pos >= packed.len() {
                    return Err("truncated Cap'n Proto zero-word run".into());
                }
                let count = packed[pos] as usize + 1;
                pos += 1;
                let add_bytes = count * 8;
                if out.len().saturating_add(add_bytes) > max_bytes {
                    return Err("Cap'n Proto unpacked size exceeds limit".into());
                }
                out.resize(out.len() + add_bytes, 0);
            } else if tag == 0xFF {
                if pos + 8 > packed.len() {
                    return Err("truncated Cap'n Proto literal word".into());
                }
                if out.len().saturating_add(8) > max_bytes {
                    return Err("Cap'n Proto unpacked size exceeds limit".into());
                }
                out.extend_from_slice(&packed[pos..pos + 8]);
                pos += 8;
                if pos >= packed.len() {
                    return Err("truncated Cap'n Proto literal-word run length".into());
                }
                let literal_words = packed[pos] as usize;
                pos += 1;
                let byte_count = literal_words * 8;
                if pos + byte_count > packed.len() {
                    return Err("truncated Cap'n Proto literal-word run payload".into());
                }
                if out.len().saturating_add(byte_count) > max_bytes {
                    return Err("Cap'n Proto unpacked size exceeds limit".into());
                }
                out.extend_from_slice(&packed[pos..pos + byte_count]);
                pos += byte_count;
            } else {
                if out.len().saturating_add(8) > max_bytes {
                    return Err("Cap'n Proto unpacked size exceeds limit".into());
                }
                let pop = tag.count_ones() as usize;
                if pos + pop > packed.len() {
                    return Err("truncated Cap'n Proto packed word".into());
                }
                let mut word = [0u8; 8];
                let mut m = tag;
                while m != 0 {
                    let bit = m.trailing_zeros() as usize;
                    word[bit] = packed[pos];
                    pos += 1;
                    m &= m - 1;
                }
                out.extend_from_slice(&word);
            }
        }
        Ok(out)
    }

    pub fn pack(unpacked: &[u8]) -> Vec<u8> {
        if unpacked.len() % 8 != 0 {
            panic!("Cap'n Proto stream must be 8-byte word aligned");
        }
        let word_count = unpacked.len() / 8;
        let mut out = Vec::with_capacity(unpacked.len() / 2 + 64);
        let mut w = 0usize;
        while w < word_count {
            let word_val = read_u64_le(unpacked, w * 8);
            let tag = Self::compute_tag_word(word_val);
            if tag == 0x00 {
                let mut run = 1usize;
                while w + run < word_count && run < 256 {
                    if read_u64_le(unpacked, (w + run) * 8) == 0 {
                        run += 1;
                    } else {
                        break;
                    }
                }
                out.push(0x00);
                out.push((run - 1) as u8);
                w += run;
            } else if tag == 0xFF {
                out.push(0xFF);
                out.extend_from_slice(&unpacked[w * 8..w * 8 + 8]);
                w += 1;
                let mut lit_words = 0usize;
                while w + lit_words < word_count && lit_words < 255 {
                    let nt = Self::compute_tag_word(read_u64_le(unpacked, (w + lit_words) * 8));
                    if nt.count_zeros() < 2 {
                        lit_words += 1;
                    } else {
                        break;
                    }
                }
                out.push(lit_words as u8);
                if lit_words > 0 {
                    out.extend_from_slice(&unpacked[w * 8..(w + lit_words) * 8]);
                    w += lit_words;
                }
            } else {
                out.push(tag);
                let word = &unpacked[w * 8..w * 8 + 8];
                let mut m = tag;
                while m != 0 {
                    let bit = m.trailing_zeros() as usize;
                    out.push(word[bit]);
                    m &= m - 1;
                }
                w += 1;
            }
        }
        out
    }

    /// Directly packs a single-segment message (header word + segment words) without
    /// allocating an intermediate unpacked byte buffer.
    pub fn pack_single_segment_words(words: &[u64]) -> Vec<u8> {
        let total_words = 1 + words.len();
        let header_word: u64 = (words.len() as u64) << 32;
        let word_at = |idx: usize| -> u64 {
            if idx == 0 { header_word } else { words[idx - 1] }
        };
        let mut out = Vec::with_capacity(total_words * 4 + 64);
        let mut w = 0usize;
        while w < total_words {
            let word_val = word_at(w);
            let tag = Self::compute_tag_word(word_val);
            if tag == 0x00 {
                let mut run = 1usize;
                while w + run < total_words && run < 256 && word_at(w + run) == 0 {
                    run += 1;
                }
                out.push(0x00);
                out.push((run - 1) as u8);
                w += run;
            } else if tag == 0xFF {
                out.push(0xFF);
                out.extend_from_slice(&word_val.to_le_bytes());
                w += 1;
                let mut lit_words = 0usize;
                while w + lit_words < total_words && lit_words < 255 {
                    let nt = Self::compute_tag_word(word_at(w + lit_words));
                    if nt.count_zeros() < 2 {
                        lit_words += 1;
                    } else {
                        break;
                    }
                }
                out.push(lit_words as u8);
                for k in 0..lit_words {
                    out.extend_from_slice(&word_at(w + k).to_le_bytes());
                }
                w += lit_words;
            } else {
                out.push(tag);
                let bytes = word_val.to_le_bytes();
                let mut m = tag;
                while m != 0 {
                    let bit = m.trailing_zeros() as usize;
                    out.push(bytes[bit]);
                    m &= m - 1;
                }
                w += 1;
            }
        }
        out
    }
}

#[derive(Debug, Clone, Copy)]
struct SegmentSlice {
    byte_offset: usize,
    word_count: usize,
}

#[derive(Debug)]
pub struct CapnpMessageReader {
    data: Vec<u8>,
    segments: Vec<SegmentSlice>,
    traversal_budget: Cell<i64>,
}

#[derive(Debug, Clone, Copy)]
pub struct CapnpStruct<'a> {
    reader: &'a CapnpMessageReader,
    segment_index: usize,
    data_word_offset: usize,
    data_words: usize,
    pointer_count: usize,
    depth: usize,
}

#[derive(Debug, Clone, Copy)]
pub struct CapnpList<'a> {
    reader: &'a CapnpMessageReader,
    segment_index: usize,
    data_word_offset: usize,
    element_size: u8,
    count: usize,
    elem_data_words: usize,
    elem_pointer_count: usize,
    depth: usize,
}

#[derive(Debug, Clone, Copy)]
struct ResolvedPointer {
    segment_index: usize,
    target_word_offset: usize,
    raw_pointer: u64,
}

#[inline]
fn read_u16_le(buf: &[u8], off: usize) -> u16 {
    u16::from_le_bytes([buf[off], buf[off + 1]])
}

#[inline]
fn read_u32_le(buf: &[u8], off: usize) -> u32 {
    u32::from_le_bytes([buf[off], buf[off + 1], buf[off + 2], buf[off + 3]])
}

#[inline]
fn read_u64_le(buf: &[u8], off: usize) -> u64 {
    u64::from_le_bytes([
        buf[off],
        buf[off + 1],
        buf[off + 2],
        buf[off + 3],
        buf[off + 4],
        buf[off + 5],
        buf[off + 6],
        buf[off + 7],
    ])
}

impl CapnpMessageReader {
    pub fn from_packed_bytes(packed: &[u8]) -> Result<Self, String> {
        let unpacked = CapnpPackedStream::unpack(packed)?;
        Self::from_unpacked_bytes(unpacked)
    }

    pub fn from_unpacked_bytes(data: Vec<u8>) -> Result<Self, String> {
        if data.len() < 8 || data.len() % 8 != 0 {
            return Err("invalid Cap'n Proto message length".into());
        }
        let seg_count = (read_u32_le(&data, 0) as u64)
            .checked_add(1)
            .ok_or_else(|| "Cap'n Proto segment count overflow".to_string())? as usize;
        if seg_count > MAX_SEGMENTS {
            return Err("Cap'n Proto segment count exceeds limit".into());
        }
        let header_words = (seg_count + 2) / 2;
        let header_bytes = header_words
            .checked_mul(8)
            .ok_or_else(|| "Cap'n Proto header overflow".to_string())?;
        if header_bytes > data.len() {
            return Err("truncated Cap'n Proto segment header".into());
        }
        let mut segments = Vec::with_capacity(seg_count);
        let mut cur_byte = header_bytes;
        for i in 0..seg_count {
            let word_count = read_u32_le(&data, 4 + i * 4) as usize;
            let byte_len = word_count
                .checked_mul(8)
                .ok_or_else(|| "Cap'n Proto segment overflow".to_string())?;
            let end_byte = cur_byte
                .checked_add(byte_len)
                .ok_or_else(|| "Cap'n Proto segment offset overflow".to_string())?;
            if end_byte > data.len() {
                return Err("truncated Cap'n Proto segment body".into());
            }
            segments.push(SegmentSlice {
                byte_offset: cur_byte,
                word_count,
            });
            cur_byte = end_byte;
        }
        if segments[0].word_count < 1 {
            return Err("Cap'n Proto segment 0 is empty".into());
        }
        Ok(Self {
            data,
            segments,
            traversal_budget: Cell::new(MAX_TRAVERSAL_WORDS),
        })
    }

    #[inline]
    fn account_words(&self, words: usize) -> Option<()> {
        let cost = words.max(1) as i64;
        let rem = self.traversal_budget.get() - cost;
        if rem < 0 {
            return None;
        }
        self.traversal_budget.set(rem);
        Some(())
    }

    #[inline]
    fn read_word(&self, seg: usize, word_offset: usize) -> Option<u64> {
        let s = self.segments.get(seg)?;
        if word_offset >= s.word_count {
            return None;
        }
        Some(read_u64_le(&self.data, s.byte_offset + word_offset * 8))
    }

    #[inline]
    fn segment_bytes(&self, seg: usize) -> Option<&[u8]> {
        let s = self.segments.get(seg)?;
        Some(&self.data[s.byte_offset..s.byte_offset + s.word_count * 8])
    }

    fn resolve_pointer(&self, mut seg: usize, mut ptr_word: usize) -> Option<ResolvedPointer> {
        let mut raw = self.read_word(seg, ptr_word)?;
        if raw == 0 {
            return None;
        }
        let mut hops = 0;
        while (raw & 0x3) == 2 {
            hops += 1;
            if hops > 8 {
                return None;
            }
            let double_far = ((raw >> 2) & 0x1) != 0;
            let pad_words = ((raw >> 3) & 0x1FFF_FFFF) as usize;
            let target_seg = (raw >> 32) as usize;
            if target_seg >= self.segments.len() {
                return None;
            }
            if !double_far {
                self.account_words(1)?;
                let landing = self.read_word(target_seg, pad_words)?;
                if landing == 0 {
                    return None;
                }
                let kind = landing & 0x3;
                if kind == 0 || kind == 1 {
                    let rel = ((landing as i64) << 32) >> 34;
                    let target_i64 = (pad_words as i64).checked_add(1)?.checked_add(rel)?;
                    if target_i64 < 0 {
                        return None;
                    }
                    return Some(ResolvedPointer {
                        segment_index: target_seg,
                        target_word_offset: target_i64 as usize,
                        raw_pointer: landing,
                    });
                }
                seg = target_seg;
                ptr_word = pad_words;
                raw = landing;
            } else {
                self.account_words(2)?;
                let far2 = self.read_word(target_seg, pad_words)?;
                let tag = self.read_word(target_seg, pad_words.checked_add(1)?)?;
                if (far2 & 0x3) != 2 || ((far2 >> 2) & 0x1) != 0 {
                    return None;
                }
                let tag_kind = tag & 0x3;
                if (tag_kind != 0 && tag_kind != 1) || ((tag >> 2) & 0x3FFF_FFFF) != 0 {
                    return None;
                }
                let content_off = ((far2 >> 3) & 0x1FFF_FFFF) as usize;
                let content_seg = (far2 >> 32) as usize;
                if content_seg >= self.segments.len() {
                    return None;
                }
                return Some(ResolvedPointer {
                    segment_index: content_seg,
                    target_word_offset: content_off,
                    raw_pointer: tag,
                });
            }
        }
        let rel = ((raw as i64) << 32) >> 34;
        let target_i64 = (ptr_word as i64).checked_add(1)?.checked_add(rel)?;
        if target_i64 < 0 {
            return None;
        }
        Some(ResolvedPointer {
            segment_index: seg,
            target_word_offset: target_i64 as usize,
            raw_pointer: raw,
        })
    }

    pub fn root_struct(&self) -> Option<CapnpStruct<'_>> {
        self.read_struct_from_pointer(0, 0, 0)
    }

    fn read_struct_from_pointer(
        &self,
        seg: usize,
        ptr_word: usize,
        depth: usize,
    ) -> Option<CapnpStruct<'_>> {
        if depth >= MAX_NESTING_DEPTH {
            return None;
        }
        let r = self.resolve_pointer(seg, ptr_word)?;
        if (r.raw_pointer & 0x3) != 0 {
            return None;
        }
        let data_words = ((r.raw_pointer >> 32) & 0xFFFF) as usize;
        let ptr_count = ((r.raw_pointer >> 48) & 0xFFFF) as usize;
        let s = self.segments.get(r.segment_index)?;
        let span = data_words.checked_add(ptr_count)?;
        let end = r.target_word_offset.checked_add(span)?;
        if end > s.word_count {
            return None;
        }
        self.account_words(span)?;
        Some(CapnpStruct {
            reader: self,
            segment_index: r.segment_index,
            data_word_offset: r.target_word_offset,
            data_words,
            pointer_count: ptr_count,
            depth: depth + 1,
        })
    }

    fn read_list_from_pointer(
        &self,
        seg: usize,
        ptr_word: usize,
        depth: usize,
    ) -> Option<CapnpList<'_>> {
        if depth >= MAX_NESTING_DEPTH {
            return None;
        }
        let r = self.resolve_pointer(seg, ptr_word)?;
        if (r.raw_pointer & 0x3) != 1 {
            return None;
        }
        let elem_size = ((r.raw_pointer >> 32) & 0x7) as u8;
        let count_or_words = (r.raw_pointer >> 35) as usize;
        let s = self.segments.get(r.segment_index)?;
        if elem_size == 7 {
            let tag = self.read_word(r.segment_index, r.target_word_offset)?;
            if (tag & 0x3) != 0 {
                return None;
            }
            let count = ((tag >> 2) & 0x3FFF_FFFF) as usize;
            let elem_dw = ((tag >> 32) & 0xFFFF) as usize;
            let elem_pc = ((tag >> 48) & 0xFFFF) as usize;
            let stride = elem_dw.checked_add(elem_pc)?;
            let expected_words = count.checked_mul(stride)?;
            if expected_words != count_or_words {
                return None;
            }
            let body_word = r.target_word_offset.checked_add(1)?;
            let end = body_word.checked_add(count_or_words)?;
            if end > s.word_count {
                return None;
            }
            self.account_words(1 + count_or_words)?;
            Some(CapnpList {
                reader: self,
                segment_index: r.segment_index,
                data_word_offset: body_word,
                element_size: 7,
                count,
                elem_data_words: elem_dw,
                elem_pointer_count: elem_pc,
                depth: depth + 1,
            })
        } else {
            let word_span = match elem_size {
                0 => 0,
                1 => count_or_words.div_ceil(64),
                2 => count_or_words.div_ceil(8),
                3 => count_or_words.div_ceil(4),
                4 => count_or_words.div_ceil(2),
                5 | 6 => count_or_words,
                _ => return None,
            };
            let end = r.target_word_offset.checked_add(word_span)?;
            if end > s.word_count {
                return None;
            }
            self.account_words(word_span)?;
            Some(CapnpList {
                reader: self,
                segment_index: r.segment_index,
                data_word_offset: r.target_word_offset,
                element_size: elem_size,
                count: count_or_words,
                elem_data_words: 0,
                elem_pointer_count: 0,
                depth: depth + 1,
            })
        }
    }

    fn read_text_from_pointer(&self, seg: usize, ptr_word: usize, depth: usize) -> Option<String> {
        let list = self.read_list_from_pointer(seg, ptr_word, depth)?;
        if list.element_size != 2 || list.count == 0 {
            return Some(String::new());
        }
        let bytes = self.segment_bytes(list.segment_index)?;
        let start = list.data_word_offset.checked_mul(8)?;
        let end = start.checked_add(list.count)?;
        if end > bytes.len() || bytes[end - 1] != 0 {
            return None;
        }
        let len = list.count - 1;
        Some(String::from_utf8_lossy(&bytes[start..start + len]).into_owned())
    }
}

impl<'a> CapnpStruct<'a> {
    pub fn read_bool(&self, bit_offset: usize) -> bool {
        let byte_off = bit_offset / 8;
        if byte_off >= self.data_words * 8 {
            return false;
        }
        let Some(seg) = self.reader.segment_bytes(self.segment_index) else {
            return false;
        };
        let b = seg[self.data_word_offset * 8 + byte_off];
        ((b >> (bit_offset & 7)) & 1) != 0
    }

    pub fn read_u16(&self, byte_offset: usize) -> u16 {
        if byte_offset + 2 > self.data_words * 8 {
            return 0;
        }
        let Some(seg) = self.reader.segment_bytes(self.segment_index) else {
            return 0;
        };
        read_u16_le(seg, self.data_word_offset * 8 + byte_offset)
    }

    pub fn read_u32(&self, byte_offset: usize) -> u32 {
        if byte_offset + 4 > self.data_words * 8 {
            return 0;
        }
        let Some(seg) = self.reader.segment_bytes(self.segment_index) else {
            return 0;
        };
        read_u32_le(seg, self.data_word_offset * 8 + byte_offset)
    }

    pub fn read_u64(&self, byte_offset: usize) -> u64 {
        if byte_offset + 8 > self.data_words * 8 {
            return 0;
        }
        let Some(seg) = self.reader.segment_bytes(self.segment_index) else {
            return 0;
        };
        read_u64_le(seg, self.data_word_offset * 8 + byte_offset)
    }

    pub fn read_i64(&self, byte_offset: usize) -> i64 {
        self.read_u64(byte_offset) as i64
    }

    pub fn get_struct(&self, ptr_index: usize) -> Option<CapnpStruct<'a>> {
        if ptr_index >= self.pointer_count {
            return None;
        }
        self.reader.read_struct_from_pointer(
            self.segment_index,
            self.data_word_offset + self.data_words + ptr_index,
            self.depth,
        )
    }

    pub fn get_list(&self, ptr_index: usize) -> Option<CapnpList<'a>> {
        if ptr_index >= self.pointer_count {
            return None;
        }
        self.reader.read_list_from_pointer(
            self.segment_index,
            self.data_word_offset + self.data_words + ptr_index,
            self.depth,
        )
    }

    pub fn get_text(&self, ptr_index: usize) -> Option<String> {
        if ptr_index >= self.pointer_count {
            return None;
        }
        self.reader.read_text_from_pointer(
            self.segment_index,
            self.data_word_offset + self.data_words + ptr_index,
            self.depth,
        )
    }
}

impl<'a> CapnpList<'a> {
    pub fn len(&self) -> usize {
        self.count
    }

    pub fn is_empty(&self) -> bool {
        self.count == 0
    }

    pub fn get_struct(&self, index: usize) -> Option<CapnpStruct<'a>> {
        if index >= self.count {
            return None;
        }
        if self.element_size == 7 {
            let stride = self.elem_data_words + self.elem_pointer_count;
            Some(CapnpStruct {
                reader: self.reader,
                segment_index: self.segment_index,
                data_word_offset: self.data_word_offset + index * stride,
                data_words: self.elem_data_words,
                pointer_count: self.elem_pointer_count,
                depth: self.depth,
            })
        } else if self.element_size == 6 {
            self.reader.read_struct_from_pointer(
                self.segment_index,
                self.data_word_offset + index,
                self.depth,
            )
        } else {
            None
        }
    }

    pub fn get_u64(&self, index: usize) -> u64 {
        if index >= self.count || self.element_size != 5 {
            return 0;
        }
        self.reader
            .read_word(self.segment_index, self.data_word_offset + index)
            .unwrap_or(0)
    }

    pub fn get_u32(&self, index: usize) -> u32 {
        if index >= self.count || self.element_size != 4 {
            return 0;
        }
        let Some(seg) = self.reader.segment_bytes(self.segment_index) else {
            return 0;
        };
        let off = self.data_word_offset * 8 + index * 4;
        if off + 4 > seg.len() {
            return 0;
        }
        read_u32_le(seg, off)
    }

    pub fn get_text(&self, index: usize) -> Option<String> {
        if index >= self.count || self.element_size != 6 {
            return None;
        }
        self.reader.read_text_from_pointer(
            self.segment_index,
            self.data_word_offset + index,
            self.depth,
        )
    }
}

#[derive(Debug, Clone, Copy)]
pub struct StructHandle {
    pub data_word_offset: usize,
    pub data_words: usize,
    pub pointer_count: usize,
}

impl StructHandle {
    pub fn ptr_word(&self, slot: usize) -> usize {
        self.data_word_offset + self.data_words + slot
    }
}

#[derive(Debug, Clone, Copy)]
pub struct StructListHandle {
    pub first_elem_word: usize,
    pub count: usize,
    pub elem_data_words: usize,
    pub elem_pointer_count: usize,
}

impl StructListHandle {
    pub fn elem(&self, index: usize) -> StructHandle {
        debug_assert!(index < self.count);
        let stride = self.elem_data_words + self.elem_pointer_count;
        StructHandle {
            data_word_offset: self.first_elem_word + index * stride,
            data_words: self.elem_data_words,
            pointer_count: self.elem_pointer_count,
        }
    }
}

/// Single-segment Cap'n Proto message writer.
pub struct CapnpMessageWriter {
    words: Vec<u64>,
}

impl CapnpMessageWriter {
    pub fn new() -> Self {
        Self {
            words: vec![0u64], // word 0 is the root struct pointer
        }
    }

    fn alloc_words(&mut self, count: usize) -> usize {
        let start = self.words.len();
        self.words.resize(start + count, 0);
        start
    }

    fn encode_struct_ptr(
        ptr_word: usize,
        target_word: usize,
        data_words: usize,
        ptr_count: usize,
    ) -> u64 {
        let rel = (target_word as i64) - (ptr_word as i64) - 1;
        assert!(
            (-(1i64 << 29)..(1i64 << 29)).contains(&rel),
            "Cap'n Proto struct pointer offset out of 30-bit signed range"
        );
        assert!(
            data_words <= 0xFFFF && ptr_count <= 0xFFFF,
            "Cap'n Proto struct section sizes exceed 16-bit limit"
        );
        (((rel as u64) & 0x3FFF_FFFF) << 2)
            | ((data_words as u64) << 32)
            | ((ptr_count as u64) << 48)
    }

    fn encode_list_ptr(
        ptr_word: usize,
        target_word: usize,
        elem_size: u8,
        count_or_words: usize,
    ) -> u64 {
        let rel = (target_word as i64) - (ptr_word as i64) - 1;
        assert!(
            (-(1i64 << 29)..(1i64 << 29)).contains(&rel),
            "Cap'n Proto list pointer offset out of 30-bit signed range"
        );
        assert!(
            count_or_words <= 0x1FFF_FFFF,
            "Cap'n Proto list count/words exceeds 29-bit limit"
        );
        1u64 | (((rel as u64) & 0x3FFF_FFFF) << 2)
            | ((elem_size as u64 & 0x7) << 32)
            | ((count_or_words as u64) << 35)
    }

    pub fn allocate_root(&mut self, data_words: usize, ptr_count: usize) -> StructHandle {
        self.allocate_struct(0, data_words, ptr_count)
    }

    pub fn allocate_struct(
        &mut self,
        ptr_word: usize,
        data_words: usize,
        ptr_count: usize,
    ) -> StructHandle {
        let target = self.alloc_words(data_words + ptr_count);
        self.words[ptr_word] = Self::encode_struct_ptr(ptr_word, target, data_words, ptr_count);
        StructHandle {
            data_word_offset: target,
            data_words,
            pointer_count: ptr_count,
        }
    }

    pub fn allocate_struct_list(
        &mut self,
        ptr_word: usize,
        count: usize,
        elem_data_words: usize,
        elem_ptr_count: usize,
    ) -> StructListHandle {
        let stride = elem_data_words + elem_ptr_count;
        let body_words = count * stride;
        let tag_word = self.alloc_words(1 + body_words);
        self.words[ptr_word] = Self::encode_list_ptr(ptr_word, tag_word, 7, body_words);
        self.words[tag_word] = ((count as u64 & 0x3FFF_FFFF) << 2)
            | ((elem_data_words as u64 & 0xFFFF) << 32)
            | ((elem_ptr_count as u64 & 0xFFFF) << 48);
        StructListHandle {
            first_elem_word: tag_word + 1,
            count,
            elem_data_words,
            elem_pointer_count: elem_ptr_count,
        }
    }

    pub fn allocate_u64_list(&mut self, ptr_word: usize, values: &[u64]) {
        let start = self.alloc_words(values.len());
        self.words[ptr_word] = Self::encode_list_ptr(ptr_word, start, 5, values.len());
        self.words[start..start + values.len()].copy_from_slice(values);
    }

    pub fn allocate_text(&mut self, ptr_word: usize, text: &str) {
        let bytes = text.as_bytes();
        let total_bytes = bytes.len() + 1;
        let word_count = total_bytes.div_ceil(8);
        let start = self.alloc_words(word_count);
        self.words[ptr_word] = Self::encode_list_ptr(ptr_word, start, 2, total_bytes);
        let full_chunks = bytes.len() / 8;
        for c in 0..full_chunks {
            let off = c * 8;
            self.words[start + c] = read_u64_le(bytes, off);
        }
        let rem_start = full_chunks * 8;
        if rem_start < bytes.len() {
            let mut tail = 0u64;
            for (k, &b) in bytes[rem_start..].iter().enumerate() {
                tail |= (b as u64) << (k * 8);
            }
            self.words[start + full_chunks] = tail;
        }
    }

    pub fn allocate_text_list(&mut self, ptr_word: usize, texts: &[String]) {
        let list_start = self.alloc_words(texts.len());
        self.words[ptr_word] = Self::encode_list_ptr(ptr_word, list_start, 6, texts.len());
        for (i, s) in texts.iter().enumerate() {
            self.allocate_text(list_start + i, s);
        }
    }

    pub fn set_bool(&mut self, st: StructHandle, bit_offset: usize, val: bool) {
        if !val {
            return;
        }
        let word_idx = bit_offset / 64;
        if word_idx < st.data_words {
            self.words[st.data_word_offset + word_idx] |= 1u64 << (bit_offset & 63);
        }
    }

    pub fn set_u16(&mut self, st: StructHandle, byte_offset: usize, val: u16) {
        if byte_offset + 2 > st.data_words * 8 {
            return;
        }
        let word_idx = byte_offset / 8;
        let shift = (byte_offset % 8) * 8;
        let mask = 0xFFFFu64 << shift;
        let slot = &mut self.words[st.data_word_offset + word_idx];
        *slot = (*slot & !mask) | ((val as u64) << shift);
    }

    pub fn set_u32(&mut self, st: StructHandle, byte_offset: usize, val: u32) {
        if byte_offset + 4 > st.data_words * 8 {
            return;
        }
        let word_idx = byte_offset / 8;
        let shift = (byte_offset % 8) * 8;
        let mask = 0xFFFF_FFFFu64 << shift;
        let slot = &mut self.words[st.data_word_offset + word_idx];
        *slot = (*slot & !mask) | ((val as u64) << shift);
    }

    pub fn set_u64(&mut self, st: StructHandle, byte_offset: usize, val: u64) {
        if byte_offset + 8 > st.data_words * 8 {
            return;
        }
        let word_idx = byte_offset / 8;
        self.words[st.data_word_offset + word_idx] = val;
    }

    pub fn set_i64(&mut self, st: StructHandle, byte_offset: usize, val: i64) {
        self.set_u64(st, byte_offset, val as u64);
    }

    pub fn to_unpacked_bytes(&self) -> Vec<u8> {
        let mut out = Vec::with_capacity((1 + self.words.len()) * 8);
        // Segment table: 1 segment (count - 1 = 0), length in words
        out.extend_from_slice(&0u32.to_le_bytes());
        out.extend_from_slice(&(self.words.len() as u32).to_le_bytes());
        for &w in &self.words {
            out.extend_from_slice(&w.to_le_bytes());
        }
        out
    }

    pub fn to_packed_bytes(&self) -> Vec<u8> {
        CapnpPackedStream::pack_single_segment_words(&self.words)
    }
}

impl Default for CapnpMessageWriter {
    fn default() -> Self {
        Self::new()
    }
}
