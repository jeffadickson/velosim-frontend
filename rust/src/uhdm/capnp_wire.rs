//! Zero-dependency Cap'n Proto wire codec (packed stream, multi-segment reader,
//! single-segment writer) wire-compatible with UHDM `.uhdm` archives.

use std::collections::HashMap;

pub struct CapnpPackedStream;

impl CapnpPackedStream {
    pub fn unpack(packed: &[u8]) -> Result<Vec<u8>, String> {
        let mut out = Vec::with_capacity(packed.len().saturating_mul(2).max(256));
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
                out.resize(out.len() + count * 8, 0);
            } else if tag == 0xFF {
                if pos + 8 > packed.len() {
                    return Err("truncated Cap'n Proto literal word".into());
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
                out.extend_from_slice(&packed[pos..pos + byte_count]);
                pos += byte_count;
            } else {
                let mut word = [0u8; 8];
                for bit in 0..8 {
                    if (tag & (1 << bit)) != 0 {
                        if pos >= packed.len() {
                            return Err("truncated Cap'n Proto packed word".into());
                        }
                        word[bit] = packed[pos];
                        pos += 1;
                    }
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
            let word = &unpacked[w * 8..w * 8 + 8];
            let mut tag = 0u8;
            for bit in 0..8 {
                if word[bit] != 0 {
                    tag |= 1u8 << bit;
                }
            }
            if tag == 0x00 {
                let mut run = 1usize;
                while w + run < word_count && run < 256 {
                    let nw = &unpacked[(w + run) * 8..(w + run) * 8 + 8];
                    if nw.iter().all(|&b| b == 0) {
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
                out.extend_from_slice(word);
                w += 1;
                let mut lit_words = 0usize;
                while w + lit_words < word_count && lit_words < 255 {
                    let nw = &unpacked[(w + lit_words) * 8..(w + lit_words) * 8 + 8];
                    let zeros = nw.iter().filter(|&&b| b == 0).count();
                    if zeros < 2 {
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
                for bit in 0..8 {
                    if (tag & (1 << bit)) != 0 {
                        out.push(word[bit]);
                    }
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
}

#[derive(Debug, Clone, Copy)]
pub struct CapnpStruct<'a> {
    reader: &'a CapnpMessageReader,
    segment_index: usize,
    data_word_offset: usize,
    data_words: usize,
    pointer_count: usize,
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
}

#[derive(Debug, Clone, Copy)]
struct ResolvedPointer {
    segment_index: usize,
    target_word_offset: usize,
    raw_pointer: u64,
}

fn read_u16_le(buf: &[u8], off: usize) -> u16 {
    u16::from_le_bytes([buf[off], buf[off + 1]])
}

fn read_u32_le(buf: &[u8], off: usize) -> u32 {
    u32::from_le_bytes([buf[off], buf[off + 1], buf[off + 2], buf[off + 3]])
}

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
        let seg_count = read_u32_le(&data, 0) as usize + 1;
        let header_words = (seg_count + 2) / 2;
        let header_bytes = header_words * 8;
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
            if cur_byte + byte_len > data.len() {
                return Err("truncated Cap'n Proto segment body".into());
            }
            segments.push(SegmentSlice {
                byte_offset: cur_byte,
                word_count,
            });
            cur_byte += byte_len;
        }
        Ok(Self { data, segments })
    }

    fn read_word(&self, seg: usize, word_offset: usize) -> Option<u64> {
        let s = self.segments.get(seg)?;
        if word_offset >= s.word_count {
            return None;
        }
        Some(read_u64_le(&self.data, s.byte_offset + word_offset * 8))
    }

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
                let landing = self.read_word(target_seg, pad_words)?;
                if landing == 0 {
                    return None;
                }
                let kind = landing & 0x3;
                if kind == 0 || kind == 1 {
                    let rel = ((landing as i64) << 32) >> 34;
                    let target = (pad_words as isize + 1 + rel as isize) as usize;
                    return Some(ResolvedPointer {
                        segment_index: target_seg,
                        target_word_offset: target,
                        raw_pointer: landing,
                    });
                }
                seg = target_seg;
                ptr_word = pad_words;
                raw = landing;
            } else {
                let far2 = self.read_word(target_seg, pad_words)?;
                let tag = self.read_word(target_seg, pad_words + 1)?;
                if (far2 & 0x3) != 2 {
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
        let target = (ptr_word as isize + 1 + rel as isize) as usize;
        Some(ResolvedPointer {
            segment_index: seg,
            target_word_offset: target,
            raw_pointer: raw,
        })
    }

    pub fn root_struct(&self) -> Option<CapnpStruct<'_>> {
        self.read_struct_from_pointer(0, 0)
    }

    fn read_struct_from_pointer(&self, seg: usize, ptr_word: usize) -> Option<CapnpStruct<'_>> {
        let r = self.resolve_pointer(seg, ptr_word)?;
        if (r.raw_pointer & 0x3) != 0 {
            return None;
        }
        let data_words = ((r.raw_pointer >> 32) & 0xFFFF) as usize;
        let ptr_count = ((r.raw_pointer >> 48) & 0xFFFF) as usize;
        let s = self.segments.get(r.segment_index)?;
        if r.target_word_offset + data_words + ptr_count > s.word_count {
            return None;
        }
        Some(CapnpStruct {
            reader: self,
            segment_index: r.segment_index,
            data_word_offset: r.target_word_offset,
            data_words,
            pointer_count: ptr_count,
        })
    }

    fn read_list_from_pointer(&self, seg: usize, ptr_word: usize) -> Option<CapnpList<'_>> {
        let r = self.resolve_pointer(seg, ptr_word)?;
        if (r.raw_pointer & 0x3) != 1 {
            return None;
        }
        let elem_size = ((r.raw_pointer >> 32) & 0x7) as u8;
        let count_or_words = (r.raw_pointer >> 35) as usize;
        if elem_size == 7 {
            let tag = self.read_word(r.segment_index, r.target_word_offset)?;
            if (tag & 0x3) != 0 {
                return None;
            }
            let count = ((tag >> 2) & 0x3FFF_FFFF) as usize;
            let elem_dw = ((tag >> 32) & 0xFFFF) as usize;
            let elem_pc = ((tag >> 48) & 0xFFFF) as usize;
            let s = self.segments.get(r.segment_index)?;
            let body_word = r.target_word_offset + 1;
            if body_word + count * (elem_dw + elem_pc) > s.word_count {
                return None;
            }
            Some(CapnpList {
                reader: self,
                segment_index: r.segment_index,
                data_word_offset: body_word,
                element_size: 7,
                count,
                elem_data_words: elem_dw,
                elem_pointer_count: elem_pc,
            })
        } else {
            Some(CapnpList {
                reader: self,
                segment_index: r.segment_index,
                data_word_offset: r.target_word_offset,
                element_size: elem_size,
                count: count_or_words,
                elem_data_words: 0,
                elem_pointer_count: 0,
            })
        }
    }

    fn read_text_from_pointer(&self, seg: usize, ptr_word: usize) -> Option<String> {
        let list = self.read_list_from_pointer(seg, ptr_word)?;
        if list.element_size != 2 || list.count == 0 {
            return Some(String::new());
        }
        let bytes = self.segment_bytes(list.segment_index)?;
        let start = list.data_word_offset * 8;
        let len = list.count.saturating_sub(1);
        if start + len > bytes.len() {
            return None;
        }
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
        )
    }

    pub fn get_list(&self, ptr_index: usize) -> Option<CapnpList<'a>> {
        if ptr_index >= self.pointer_count {
            return None;
        }
        self.reader.read_list_from_pointer(
            self.segment_index,
            self.data_word_offset + self.data_words + ptr_index,
        )
    }

    pub fn get_text(&self, ptr_index: usize) -> Option<String> {
        if ptr_index >= self.pointer_count {
            return None;
        }
        self.reader.read_text_from_pointer(
            self.segment_index,
            self.data_word_offset + self.data_words + ptr_index,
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
            })
        } else if self.element_size == 6 {
            self.reader
                .read_struct_from_pointer(self.segment_index, self.data_word_offset + index)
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
        read_u32_le(seg, self.data_word_offset * 8 + index * 4)
    }

    pub fn get_text(&self, index: usize) -> Option<String> {
        if index >= self.count || self.element_size != 6 {
            return None;
        }
        self.reader
            .read_text_from_pointer(self.segment_index, self.data_word_offset + index)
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
    _dedup: HashMap<String, usize>,
}

impl CapnpMessageWriter {
    pub fn new() -> Self {
        Self {
            words: vec![0u64], // word 0 is the root struct pointer
            _dedup: HashMap::new(),
        }
    }

    fn alloc_words(&mut self, count: usize) -> usize {
        let start = self.words.len();
        self.words.resize(start + count, 0);
        start
    }

    fn encode_struct_ptr(ptr_word: usize, target_word: usize, data_words: usize, ptr_count: usize) -> u64 {
        let rel = (target_word as i64) - (ptr_word as i64) - 1;
        (((rel as u64) & 0x3FFF_FFFF) << 2)
            | ((data_words as u64 & 0xFFFF) << 32)
            | ((ptr_count as u64 & 0xFFFF) << 48)
    }

    fn encode_list_ptr(ptr_word: usize, target_word: usize, elem_size: u8, count_or_words: usize) -> u64 {
        let rel = (target_word as i64) - (ptr_word as i64) - 1;
        1u64
            | (((rel as u64) & 0x3FFF_FFFF) << 2)
            | ((elem_size as u64 & 0x7) << 32)
            | ((count_or_words as u64) << 35)
    }

    pub fn allocate_root(&mut self, data_words: usize, ptr_count: usize) -> StructHandle {
        self.allocate_struct(0, data_words, ptr_count)
    }

    pub fn allocate_struct(&mut self, ptr_word: usize, data_words: usize, ptr_count: usize) -> StructHandle {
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
        for (i, &v) in values.iter().enumerate() {
            self.words[start + i] = v;
        }
    }

    pub fn allocate_text(&mut self, ptr_word: usize, text: &str) {
        let bytes = text.as_bytes();
        let total_bytes = bytes.len() + 1;
        let word_count = (total_bytes + 7) / 8;
        let start = self.alloc_words(word_count);
        self.words[ptr_word] = Self::encode_list_ptr(ptr_word, start, 2, total_bytes);
        for (i, &b) in bytes.iter().enumerate() {
            let w = start + i / 8;
            let shift = (i % 8) * 8;
            self.words[w] |= (b as u64) << shift;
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
        CapnpPackedStream::pack(&self.to_unpacked_bytes())
    }
}

impl Default for CapnpMessageWriter {
    fn default() -> Self {
        Self::new()
    }
}
