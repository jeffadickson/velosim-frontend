#include "vfe/uhdm/capnp_wire.hpp"

#include <algorithm>
#include <bit>
#include <cstring>
#include <limits>
#include <stdexcept>

#include "vfe/util/contracts.hpp"
#include "vfe/util/simd.hpp"

namespace vfe::uhdm {

namespace {

inline uint16_t read_le16(const uint8_t* p) noexcept
    VFE_PRE(p != nullptr)
{
    return static_cast<uint16_t>(p[0]) | (static_cast<uint16_t>(p[1]) << 8);
}

inline uint32_t read_le32(const uint8_t* p) noexcept
    VFE_PRE(p != nullptr)
{
    return static_cast<uint32_t>(p[0]) |
           (static_cast<uint32_t>(p[1]) << 8) |
           (static_cast<uint32_t>(p[2]) << 16) |
           (static_cast<uint32_t>(p[3]) << 24);
}

inline uint64_t read_le64(const uint8_t* p) noexcept
    VFE_PRE(p != nullptr)
{
    return static_cast<uint64_t>(read_le32(p)) |
           (static_cast<uint64_t>(read_le32(p + 4)) << 32);
}

inline void write_le32(uint8_t* p, [[maybe_unused]] uint32_t v) noexcept
    VFE_PRE(p != nullptr)
{
    p[0] = static_cast<uint8_t>(v & 0xFFu);
    p[1] = static_cast<uint8_t>((v >> 8) & 0xFFu);
    p[2] = static_cast<uint8_t>((v >> 16) & 0xFFu);
    p[3] = static_cast<uint8_t>((v >> 24) & 0xFFu);
}

inline void write_le64(uint8_t* p, [[maybe_unused]] uint64_t v) noexcept
    VFE_PRE(p != nullptr)
{
    write_le32(p, static_cast<uint32_t>(v & 0xFFFFFFFFu));
    write_le32(p + 4, static_cast<uint32_t>(v >> 32));
}

inline uint8_t compute_tag(const uint8_t* word) noexcept
    VFE_PRE(word != nullptr)
{
    return util::simd_compute_capnp_tag(word);
}

inline uint8_t compute_tag_word(uint64_t w) noexcept {
    if (w == 0ULL) return 0;
    alignas(8) uint8_t bytes[8];
    std::memcpy(bytes, &w, 8);
    return util::simd_compute_capnp_tag(bytes);
}

} // namespace

// ============================================================================
// CapnpPackedStream
// ============================================================================

std::vector<uint8_t> CapnpPackedStream::unpack(std::span<const uint8_t> packed, std::optional<uint64_t> max_unpacked_bytes) {
    const uint64_t limit = max_unpacked_bytes.value_or(max_unpacked_bytes_for(packed.size()));
    if (limit == 0 || limit > MaxUnpackedBytes)
        throw std::out_of_range("max_unpacked_bytes out of range");
    if (packed.empty())
        throw std::runtime_error("Empty Cap'n Proto packed stream.");

    // Measure and check first. The second pass can then trust the stream, and the buffer has its final size at once.
    uint64_t words = 0;
    for (size_t i = 0; i < packed.size();) {
        const uint8_t tag = packed[i++];
        if (tag == 0x00) {
            if (i >= packed.size())
                throw std::runtime_error("Truncated Cap'n Proto zero-word run count.");
            words += static_cast<uint64_t>(packed[i++]) + 1;
        } else if (tag == 0xFF) {
            if (packed.size() - i < 9)
                throw std::runtime_error("Truncated Cap'n Proto verbatim word or count.");
            const size_t extra_words = packed[i + 8];
            i += 9;
            if (packed.size() - i < extra_words * 8)
                throw std::runtime_error("Truncated Cap'n Proto verbatim run payload.");
            i += extra_words * 8;
            words += 1 + extra_words;
        } else {
            const auto pop = static_cast<size_t>(std::popcount(tag));
            if (packed.size() - i < pop)
                throw std::runtime_error("Truncated Cap'n Proto packed word.");
            i += pop;
            ++words;
        }
        if (words * 8 > limit)
            throw std::runtime_error("Cap'n Proto unpacked stream exceeds size limit.");
    }

    std::vector<uint8_t> out(static_cast<size_t>(words) * 8); // All zeros, so only the other bytes are written.
    size_t at = 0;
    for (size_t i = 0; i < packed.size();) {
        const uint8_t tag = packed[i++];
        if (tag == 0x00) {
            at += (static_cast<size_t>(packed[i++]) + 1) * 8;
        } else if (tag == 0xFF) {
            std::memcpy(out.data() + at, packed.data() + i, 8);
            const size_t extra_bytes = static_cast<size_t>(packed[i + 8]) * 8;
            i += 9;
            std::memcpy(out.data() + at + 8, packed.data() + i, extra_bytes);
            i += extra_bytes;
            at += 8 + extra_bytes;
        } else {
            for (unsigned m = tag; m != 0; m &= m - 1)
                out[at + static_cast<size_t>(std::countr_zero(m))] = packed[i++];
            at += 8;
        }
    }
    VFE_CONTRACT_ASSERT(at == out.size());
    return out;
}

std::vector<uint8_t> CapnpPackedStream::pack(std::span<const uint8_t> unpacked) {
    if (unpacked.empty() || (unpacked.size() & 7u) != 0)
        throw std::invalid_argument("Unpacked Cap'n Proto message must be a non-empty multiple of 8 bytes.");

    std::vector<uint8_t> out;
    out.reserve(unpacked.size() / 2 + 64);
    size_t word_count = unpacked.size() / 8;
    size_t w = 0;

    while (w < word_count) {
        const uint8_t* slice = unpacked.data() + w * 8;
        uint8_t tag = compute_tag(slice);
        out.push_back(tag);

        if (tag == 0x00) {
            ++w;
            size_t max_run = std::min<size_t>(255, word_count - w);
            size_t run = util::simd_count_zero_words(unpacked.data() + w * 8, max_run);
            w += run;
            out.push_back(static_cast<uint8_t>(run));
        } else if (tag == 0xFF) {
            out.insert(out.end(), slice, slice + 8);
            ++w;
            size_t start = w;
            uint8_t run = 0;
            while (w < word_count && run < 255 && std::popcount(compute_tag(unpacked.data() + w * 8)) >= 6) {
                ++run;
                ++w;
            }
            out.push_back(run);
            if (run > 0) {
                const uint8_t* run_ptr = unpacked.data() + start * 8;
                out.insert(out.end(), run_ptr, run_ptr + static_cast<size_t>(run) * 8);
            }
        } else {
            unsigned m = tag;
            while (m != 0) {
                int b = std::countr_zero(m);
                out.push_back(slice[b]);
                m &= m - 1;
            }
            ++w;
        }
    }
    return out;
}

// ============================================================================
// CapnpMessageReader
// ============================================================================

CapnpMessageReader CapnpMessageReader::from_packed(std::span<const uint8_t> packed,
                                                   std::optional<uint64_t> max_unpacked_bytes,
                                                   std::optional<int64_t> traversal_limit_words,
                                                   int32_t nesting_limit) {
    return from_unpacked(CapnpPackedStream::unpack(packed, max_unpacked_bytes),
                         traversal_limit_words, nesting_limit);
}

CapnpMessageReader CapnpMessageReader::from_unpacked(std::vector<uint8_t> unpacked,
                                                     std::optional<int64_t> traversal_limit_words,
                                                     int32_t nesting_limit) {
    const int64_t traversal_limit = traversal_limit_words.value_or(
        std::max(DefaultTraversalLimitWords, static_cast<int64_t>(unpacked.size() / 8 * 2)));
    if (traversal_limit <= 0)
        throw std::out_of_range("traversal_limit_words must be positive");
    if (nesting_limit <= 0 || nesting_limit > 1024)
        throw std::out_of_range("nesting_limit out of range");
    if (unpacked.size() < 8 || (unpacked.size() & 7u) != 0)
        throw std::runtime_error("Cap'n Proto message must be at least 8 bytes and word-aligned.");

    uint32_t seg_count_minus_one = read_le32(unpacked.data());
    if (seg_count_minus_one >= 4096)
        throw std::runtime_error("Cap'n Proto segment count exceeds limit.");
    int32_t seg_count = static_cast<int32_t>(seg_count_minus_one) + 1;

    size_t header_u32_count = 1u + static_cast<size_t>(seg_count);
    size_t header_bytes = ((header_u32_count + 1u) / 2u) * 8u;
    if (header_bytes > unpacked.size())
        throw std::runtime_error("Truncated Cap'n Proto segment table.");

    std::vector<size_t> offsets(static_cast<size_t>(seg_count));
    std::vector<int32_t> word_lengths(static_cast<size_t>(seg_count));
    size_t cursor = header_bytes;
    for (int32_t s = 0; s < seg_count; ++s) {
        uint32_t words = read_le32(unpacked.data() + 4 + static_cast<size_t>(s) * 4);
        size_t byte_len = static_cast<size_t>(words) * 8u;
        if (words > static_cast<uint32_t>(std::numeric_limits<int32_t>::max()) || cursor + byte_len > unpacked.size())
            throw std::runtime_error("Cap'n Proto segment exceeds message bounds.");
        offsets[static_cast<size_t>(s)] = cursor;
        word_lengths[static_cast<size_t>(s)] = static_cast<int32_t>(words);
        cursor += byte_len;
    }

    if (seg_count == 0 || word_lengths[0] < 1)
        throw std::runtime_error("Cap'n Proto root segment is empty.");

    return CapnpMessageReader(std::move(unpacked), std::move(offsets), std::move(word_lengths),
                              traversal_limit, nesting_limit);
}

CapnpStruct CapnpMessageReader::get_root_struct() const {
    return read_struct_at_pointer(0, 0, 0);
}

uint64_t CapnpMessageReader::read_word(int32_t segment, int32_t word_index) const {
    if (segment < 0 || static_cast<size_t>(segment) >= segment_offsets_.size())
        throw std::runtime_error("Cap'n Proto segment index out of range.");
    if (word_index < 0 || word_index >= segment_word_lengths_[static_cast<size_t>(segment)])
        throw std::runtime_error("Cap'n Proto word index out of range.");
    size_t byte_off = segment_offsets_[static_cast<size_t>(segment)] +
                      static_cast<size_t>(word_index) * 8u;
    return read_le64(buffer_.data() + byte_off);
}

std::span<const uint8_t> CapnpMessageReader::slice_bytes(int32_t segment, int32_t start_word, int32_t byte_length) const {
    if (segment < 0 || static_cast<size_t>(segment) >= segment_offsets_.size())
        throw std::runtime_error("Cap'n Proto segment index out of range.");
    if (start_word < 0 || byte_length < 0)
        throw std::runtime_error("Cap'n Proto negative slice offset or length.");
    size_t seg_bytes = static_cast<size_t>(segment_word_lengths_[static_cast<size_t>(segment)]) * 8u;
    size_t start_byte = static_cast<size_t>(start_word) * 8u;
    if (start_byte + static_cast<size_t>(byte_length) > seg_bytes)
        throw std::runtime_error("Cap'n Proto slice exceeds segment bounds.");
    return std::span<const uint8_t>(
        buffer_.data() + segment_offsets_[static_cast<size_t>(segment)] + start_byte,
        static_cast<size_t>(byte_length));
}

void CapnpMessageReader::account_words(int64_t words) const {
    if (words < 0) throw std::runtime_error("Negative Cap'n Proto word count.");
    remaining_words_ -= std::max<int64_t>(1, words);
    if (remaining_words_ < 0)
        throw std::runtime_error("Cap'n Proto traversal word budget exceeded.");
}

CapnpMessageReader::ResolvedPointer CapnpMessageReader::resolve_far(int32_t segment, int32_t pointer_word_index) const {
    uint64_t raw = read_word(segment, pointer_word_index);
    uint32_t kind = static_cast<uint32_t>(raw & 0x3ULL);
    if (kind != 2u) return {segment, pointer_word_index, raw};

    bool is_double_far = ((raw >> 2) & 1ULL) != 0;
    int32_t pad_offset = static_cast<int32_t>((raw >> 3) & 0x1FFFFFFFULL);
    uint32_t target_seg_u = static_cast<uint32_t>(raw >> 32);
    if (target_seg_u >= segment_offsets_.size())
        throw std::runtime_error("Cap'n Proto far pointer segment index out of range.");
    int32_t target_segment = static_cast<int32_t>(target_seg_u);

    if (!is_double_far) {
        account_words(1);
        uint64_t landing = read_word(target_segment, pad_offset);
        if ((landing & 0x3ULL) == 2ULL)
            throw std::runtime_error("Nested Cap'n Proto far pointer is invalid.");
        return {target_segment, pad_offset, landing};
    }

    account_words(2);
    uint64_t far_to_content = read_word(target_segment, pad_offset);
    uint64_t tag_word = read_word(target_segment, pad_offset + 1);
    if ((far_to_content & 0x3ULL) != 2ULL || ((far_to_content >> 2) & 1ULL) != 0)
        throw std::runtime_error("Invalid Cap'n Proto double-far landing pad.");
    if ((tag_word & 0x3ULL) > 1ULL || (tag_word & 0xFFFFFFFCULL) != 0ULL)
        throw std::runtime_error("Invalid Cap'n Proto double-far tag word.");
    int32_t content_word = static_cast<int32_t>((far_to_content >> 3) & 0x1FFFFFFFULL);
    uint32_t content_seg_u = static_cast<uint32_t>(far_to_content >> 32);
    if (content_seg_u >= segment_offsets_.size())
        throw std::runtime_error("Cap'n Proto double-far content segment out of range.");
    return {static_cast<int32_t>(content_seg_u), content_word - 1, tag_word};
}

CapnpStruct CapnpMessageReader::read_struct_at_pointer(int32_t segment, int32_t pointer_word_index, int32_t depth) const {
    if (depth >= nesting_limit_)
        throw std::runtime_error("Cap'n Proto nesting limit exceeded.");
    auto [seg, ptr_word_idx, raw] = resolve_far(segment, pointer_word_index);
    if (raw == 0)
        return CapnpStruct{this, 0, -1, 0, 0, depth + 1};
    if ((raw & 0x3ULL) != 0ULL)
        throw std::runtime_error("Expected Cap'n Proto struct pointer.");

    int32_t offset = static_cast<int32_t>(static_cast<uint32_t>(raw)) >> 2;
    int32_t data_words = static_cast<uint16_t>(raw >> 32);
    int32_t pointer_count = static_cast<uint16_t>(raw >> 48);
    int64_t target_word = static_cast<int64_t>(ptr_word_idx) + 1 + offset;
    int64_t total_words = static_cast<int64_t>(data_words) + pointer_count;
    if (target_word < 0 || target_word + total_words > segment_word_lengths_[static_cast<size_t>(seg)])
        throw std::runtime_error("Cap'n Proto struct extends outside segment bounds.");
    account_words(total_words);
    return CapnpStruct{this, seg, static_cast<int32_t>(target_word), data_words, pointer_count, depth + 1};
}

CapnpList CapnpMessageReader::read_list_at_pointer(int32_t segment, int32_t pointer_word_index, int32_t depth) const {
    if (depth >= nesting_limit_)
        throw std::runtime_error("Cap'n Proto nesting limit exceeded.");
    auto [seg, ptr_word_idx, raw] = resolve_far(segment, pointer_word_index);
    if (raw == 0)
        return CapnpList{this, 0, 0, 0, 0, 0, 0, depth + 1};
    if ((raw & 0x3ULL) != 1ULL)
        throw std::runtime_error("Expected Cap'n Proto list pointer.");

    int32_t offset = static_cast<int32_t>(static_cast<uint32_t>(raw)) >> 2;
    int32_t element_size = static_cast<int32_t>((raw >> 32) & 0x7ULL);
    int32_t element_count = static_cast<int32_t>((raw >> 35) & 0x1FFFFFFFULL);
    int64_t target_word = static_cast<int64_t>(ptr_word_idx) + 1 + offset;

    if (element_size == 7) {
        uint64_t tag = read_word(seg, static_cast<int32_t>(target_word));
        if ((tag & 0x3ULL) != 0ULL)
            throw std::runtime_error("Invalid Cap'n Proto composite list tag word.");
        int32_t count = static_cast<int32_t>((tag >> 2) & 0x3FFFFFFFULL);
        int32_t data_words = static_cast<uint16_t>(tag >> 32);
        int32_t pointer_count = static_cast<uint16_t>(tag >> 48);
        int64_t words_required = static_cast<int64_t>(count) * (data_words + pointer_count);
        if (words_required != element_count)
            throw std::runtime_error("Cap'n Proto composite list word count mismatch.");
        int64_t first_elem = target_word + 1;
        if (first_elem < 0 || first_elem + words_required > segment_word_lengths_[static_cast<size_t>(seg)])
            throw std::runtime_error("Cap'n Proto composite list exceeds segment bounds.");
        // Elements without words cost nothing to store, so they are charged by number.
        account_words(1 + std::max<int64_t>(words_required, count));
        return CapnpList{this, seg, static_cast<int32_t>(first_elem), element_size, count, data_words, pointer_count, depth + 1};
    }

    int64_t list_words = 0;
    switch (element_size) {
        case 0: list_words = 0; break;
        case 1: list_words = (static_cast<int64_t>(element_count) + 63) / 64; break;
        case 2: list_words = (static_cast<int64_t>(element_count) + 7) / 8; break;
        case 3: list_words = (static_cast<int64_t>(element_count) + 3) / 4; break;
        case 4: list_words = (static_cast<int64_t>(element_count) + 1) / 2; break;
        case 5:
        case 6: list_words = element_count; break;
        default: throw std::runtime_error("Unknown Cap'n Proto list element size.");
    }
    if (target_word < 0 || target_word + list_words > segment_word_lengths_[static_cast<size_t>(seg)])
        throw std::runtime_error("Cap'n Proto list exceeds segment bounds.");
    account_words(element_size == 0 ? element_count : list_words);
    return CapnpList{this, seg, static_cast<int32_t>(target_word), element_size, element_count, 0, 0, depth + 1};
}

// ============================================================================
// CapnpStruct & CapnpList
// ============================================================================

bool CapnpStruct::read_bool(int32_t bit_offset) const {
    if (!reader || bit_offset < 0) return false;
    int32_t word = bit_offset >> 6;
    if (word >= data_words) return false;
    uint64_t w = reader->read_word(segment, data_word_start + word);
    return ((w >> (bit_offset & 63)) & 1ULL) != 0;
}

uint16_t CapnpStruct::read_u16(int32_t byte_offset) const {
    if (!reader || byte_offset < 0 || byte_offset + 2 > data_words * 8) return 0;
    auto span = reader->slice_bytes(segment, data_word_start, data_words * 8);
    return read_le16(span.data() + byte_offset);
}

uint32_t CapnpStruct::read_u32(int32_t byte_offset) const {
    if (!reader || byte_offset < 0 || byte_offset + 4 > data_words * 8) return 0;
    auto span = reader->slice_bytes(segment, data_word_start, data_words * 8);
    return read_le32(span.data() + byte_offset);
}

uint64_t CapnpStruct::read_u64(int32_t byte_offset) const {
    if (!reader || byte_offset < 0 || byte_offset + 8 > data_words * 8) return 0;
    auto span = reader->slice_bytes(segment, data_word_start, data_words * 8);
    return read_le64(span.data() + byte_offset);
}

CapnpStruct CapnpStruct::read_struct(int32_t pointer_index) const {
    if (!reader || pointer_index < 0 || pointer_index >= pointer_count)
        return CapnpStruct{reader, 0, -1, 0, 0, depth + 1};
    return reader->read_struct_at_pointer(segment, data_word_start + data_words + pointer_index, depth);
}

CapnpList CapnpStruct::read_list(int32_t pointer_index) const {
    if (!reader || pointer_index < 0 || pointer_index >= pointer_count)
        return CapnpList{reader, 0, 0, 0, 0, 0, 0, depth + 1};
    return reader->read_list_at_pointer(segment, data_word_start + data_words + pointer_index, depth);
}

std::string CapnpStruct::read_text(int32_t pointer_index) const {
    return read_list(pointer_index).as_text();
}

std::string CapnpList::as_text() const {
    if (!reader || count == 0) return {};
    if (element_size != 2)
        throw std::runtime_error("Expected byte list for Cap'n Proto Text.");
    auto bytes = reader->slice_bytes(segment, first_word, count);
    size_t len = !bytes.empty() && bytes.back() == 0 ? bytes.size() - 1 : bytes.size();
    return std::string(reinterpret_cast<const char*>(bytes.data()), len);
}

uint64_t CapnpList::read_u64(int32_t index) const {
    if (!reader || index < 0 || index >= count)
        throw std::out_of_range("CapnpList::read_u64 index out of range");
    if (element_size != 5)
        throw std::runtime_error("Expected 8-byte Cap'n Proto list.");
    return reader->read_word(segment, first_word + index);
}

std::string CapnpList::read_text(int32_t index) const {
    if (!reader || index < 0 || index >= count)
        throw std::out_of_range("CapnpList::read_text index out of range");
    if (element_size != 6)
        throw std::runtime_error("Expected pointer list for List(Text).");
    return reader->read_list_at_pointer(segment, first_word + index, depth).as_text();
}

CapnpStruct CapnpList::read_struct(int32_t index) const {
    if (!reader || index < 0 || index >= count)
        throw std::out_of_range("CapnpList::read_struct index out of range");
    if (element_size == 7) {
        int32_t stride = struct_data_words + struct_pointer_count;
        return CapnpStruct{reader, segment, first_word + index * stride, struct_data_words, struct_pointer_count, depth};
    }
    if (element_size == 6)
        return reader->read_struct_at_pointer(segment, first_word + index, depth);
    if (element_size == 0)
        return CapnpStruct{reader, 0, -1, 0, 0, depth};
    if (element_size == 5)
        return CapnpStruct{reader, segment, first_word + index, 1, 0, depth};
    throw std::runtime_error("Unsupported Cap'n Proto struct list element size.");
}

// ============================================================================
// CapnpMessageWriter
// ============================================================================

int32_t CapnpMessageWriter::allocate_struct(int32_t pointer_word_index, int32_t data_words, int32_t pointer_count) {
    int32_t start_word = static_cast<int32_t>(words_.size());
    words_.resize(words_.size() + static_cast<size_t>(data_words + pointer_count), 0ULL);
    write_struct_pointer(pointer_word_index, start_word, data_words, pointer_count);
    return start_word;
}

int32_t CapnpMessageWriter::allocate_composite_struct_list(int32_t pointer_word_index, int32_t count,
                                                           int32_t data_words, int32_t pointer_count) {
    if (count == 0) {
        words_[static_cast<size_t>(pointer_word_index)] = 0ULL;
        return -1;
    }
    int32_t tag_word_index = static_cast<int32_t>(words_.size());
    int32_t total_elem_words = count * (data_words + pointer_count);
    uint64_t tag = (static_cast<uint64_t>(static_cast<uint32_t>(count)) << 2) |
                   (static_cast<uint64_t>(static_cast<uint16_t>(data_words)) << 32) |
                   (static_cast<uint64_t>(static_cast<uint16_t>(pointer_count)) << 48);
    words_.push_back(tag);
    words_.resize(words_.size() + static_cast<size_t>(total_elem_words), 0ULL);
    write_list_pointer(pointer_word_index, tag_word_index, 7, total_elem_words);
    return tag_word_index + 1;
}

int32_t CapnpMessageWriter::allocate_u64_list(int32_t pointer_word_index, std::span<const uint64_t> values) {
    if (values.empty()) {
        words_[static_cast<size_t>(pointer_word_index)] = 0ULL;
        return -1;
    }
    int32_t start_word = static_cast<int32_t>(words_.size());
    words_.insert(words_.end(), values.begin(), values.end());
    write_list_pointer(pointer_word_index, start_word, 5, static_cast<int32_t>(values.size()));
    return start_word;
}

int32_t CapnpMessageWriter::allocate_pointer_list(int32_t pointer_word_index, int32_t count) {
    if (count == 0) {
        words_[static_cast<size_t>(pointer_word_index)] = 0ULL;
        return -1;
    }
    int32_t start_word = static_cast<int32_t>(words_.size());
    words_.resize(words_.size() + static_cast<size_t>(count), 0ULL);
    write_list_pointer(pointer_word_index, start_word, 6, count);
    return start_word;
}

void CapnpMessageWriter::write_text(int32_t pointer_word_index, std::string_view text) {
    size_t byte_count = text.size() + 1; // Trailing NUL required by Cap'n Proto Text.
    size_t word_count = (byte_count + 7) / 8;
    int32_t start_word = static_cast<int32_t>(words_.size());
    for (size_t w = 0; w < word_count; ++w) {
        uint8_t buf[8] = {0};
        size_t src_off = w * 8;
        if (src_off < text.size()) {
            size_t copy = std::min<size_t>(8, text.size() - src_off);
            std::memcpy(buf, text.data() + src_off, copy);
        }
        words_.push_back(read_le64(buf));
    }
    write_list_pointer(pointer_word_index, start_word, 2, static_cast<int32_t>(byte_count));
}

void CapnpMessageWriter::set_bool(int32_t struct_data_word_start, int32_t bit_offset, bool value) {
    if (!value) return;
    size_t word_idx = static_cast<size_t>(struct_data_word_start + (bit_offset >> 6));
    words_[word_idx] |= (1ULL << (bit_offset & 63));
}

void CapnpMessageWriter::set_u16(int32_t struct_data_word_start, int32_t byte_offset, uint16_t value) {
    size_t word_idx = static_cast<size_t>(struct_data_word_start + (byte_offset >> 3));
    int shift = (byte_offset & 7) * 8;
    words_[word_idx] = (words_[word_idx] & ~(0xFFFFULL << shift)) | (static_cast<uint64_t>(value) << shift);
}

void CapnpMessageWriter::set_u32(int32_t struct_data_word_start, int32_t byte_offset, uint32_t value) {
    size_t word_idx = static_cast<size_t>(struct_data_word_start + (byte_offset >> 3));
    int shift = (byte_offset & 7) * 8;
    words_[word_idx] = (words_[word_idx] & ~(0xFFFFFFFFULL << shift)) | (static_cast<uint64_t>(value) << shift);
}

void CapnpMessageWriter::set_u64(int32_t struct_data_word_start, int32_t byte_offset, uint64_t value) {
    size_t word_idx = static_cast<size_t>(struct_data_word_start + (byte_offset >> 3));
    words_[word_idx] = value;
}

void CapnpMessageWriter::write_struct_pointer(int32_t pointer_word_index, int32_t target_word,
                                              int32_t data_words, int32_t pointer_count) {
    int64_t offset = static_cast<int64_t>(target_word) - (static_cast<int64_t>(pointer_word_index) + 1);
    if (offset < -(1LL << 29) || offset >= (1LL << 29))
        throw std::overflow_error("Cap'n Proto struct pointer offset exceeds 30-bit signed range.");
    uint64_t low = static_cast<uint32_t>(static_cast<int32_t>(offset)) << 2;
    words_[static_cast<size_t>(pointer_word_index)] =
        low |
        (static_cast<uint64_t>(static_cast<uint16_t>(data_words)) << 32) |
        (static_cast<uint64_t>(static_cast<uint16_t>(pointer_count)) << 48);
}

void CapnpMessageWriter::write_list_pointer(int32_t pointer_word_index, int32_t target_word,
                                            int32_t element_size, int32_t element_count) {
    int64_t offset = static_cast<int64_t>(target_word) - (static_cast<int64_t>(pointer_word_index) + 1);
    if (offset < -(1LL << 29) || offset >= (1LL << 29))
        throw std::overflow_error("Cap'n Proto list pointer offset exceeds 30-bit signed range.");
    if (element_count < 0 || static_cast<uint32_t>(element_count) >= (1u << 29))
        throw std::overflow_error("Cap'n Proto list element count exceeds 29-bit limit.");
    uint64_t low = 1ULL | (static_cast<uint32_t>(static_cast<int32_t>(offset)) << 2);
    words_[static_cast<size_t>(pointer_word_index)] =
        low |
        (static_cast<uint64_t>(static_cast<uint32_t>(element_size)) << 32) |
        (static_cast<uint64_t>(static_cast<uint32_t>(element_count)) << 35);
}

std::vector<uint8_t> CapnpMessageWriter::to_unpacked_bytes() const {
    std::vector<uint8_t> out((1 + words_.size()) * 8);
    write_le32(out.data(), 0u);
    write_le32(out.data() + 4, static_cast<uint32_t>(words_.size()));
    for (size_t i = 0; i < words_.size(); ++i)
        write_le64(out.data() + (1 + i) * 8, words_[i]);
    return out;
}

std::vector<uint8_t> CapnpMessageWriter::to_packed_bytes() const {
    const size_t total_words = 1 + words_.size();
    const uint64_t header_word = static_cast<uint64_t>(static_cast<uint32_t>(words_.size())) << 32;
    auto get_word = [&](size_t idx) noexcept -> uint64_t {
        return idx == 0 ? header_word : words_[idx - 1];
    };

    std::vector<uint8_t> out;
    out.reserve(total_words * 4 + 64);
    uint8_t buf[8];
    size_t w = 0;
    while (w < total_words) {
        uint64_t cur = get_word(w);
        uint8_t tag = compute_tag_word(cur);
        out.push_back(tag);
        if (tag == 0x00) {
            uint8_t run = 0;
            ++w;
            while (w < total_words && run < 255 && get_word(w) == 0ULL) {
                ++run;
                ++w;
            }
            out.push_back(run);
        } else if (tag == 0xFF) {
            write_le64(buf, cur);
            out.insert(out.end(), buf, buf + 8);
            ++w;
            size_t start = w;
            uint8_t run = 0;
            while (w < total_words && run < 255 && std::popcount(compute_tag_word(get_word(w))) >= 6) {
                ++run;
                ++w;
            }
            out.push_back(run);
            for (size_t k = 0; k < run; ++k) {
                write_le64(buf, get_word(start + k));
                out.insert(out.end(), buf, buf + 8);
            }
        } else {
            write_le64(buf, cur);
            unsigned m = tag;
            while (m != 0) {
                int b = std::countr_zero(m);
                out.push_back(buf[b]);
                m &= m - 1;
            }
            ++w;
        }
    }
    return out;
}

} // namespace vfe::uhdm
