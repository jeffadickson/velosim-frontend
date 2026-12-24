#pragma once

#include <cstddef>
#include <cstdint>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace vfe::uhdm {

/// Zero-dependency Cap'n Proto packed stream codec matching UHDM Serializer::Save/Restore.
struct CapnpPackedStream {
    /// Size that every message may unpack to, however small it is packed.
    static constexpr uint64_t DefaultMaxUnpackedBytes = 128u * 1024u * 1024u;
    /// Pointers reach 2^29 words, so no single-segment message is longer.
    static constexpr uint64_t MaxUnpackedBytes = 4096ull * 1024u * 1024u + 8u;

    /// The limit used when the caller names none. Two packed bytes can stand for 2 KB of zeros, so a small damaged file
    /// could ask for any amount of memory. A real graph unpacks to between 2 and 8 times its packed size.
    static constexpr uint64_t max_unpacked_bytes_for(uint64_t packed_bytes) {
        return packed_bytes >= MaxUnpackedBytes / 32 ? MaxUnpackedBytes
             : packed_bytes * 32 > DefaultMaxUnpackedBytes ? packed_bytes * 32 : DefaultMaxUnpackedBytes;
    }

    /// Checks the whole stream and its size before it allocates anything.
    static std::vector<uint8_t> unpack(std::span<const uint8_t> packed,
                                       std::optional<uint64_t> max_unpacked_bytes = {});
    static std::vector<uint8_t> pack(std::span<const uint8_t> unpacked);
};

class CapnpMessageReader;
struct CapnpList;

struct CapnpStruct {
    const CapnpMessageReader* reader = nullptr;
    int32_t segment = 0;
    int32_t data_word_start = -1;
    int32_t data_words = 0;
    int32_t pointer_count = 0;
    int32_t depth = 0;

    bool is_null() const noexcept {
        return reader == nullptr || (data_words == 0 && pointer_count == 0 && data_word_start < 0);
    }

    bool read_bool(int32_t bit_offset) const;
    uint16_t read_u16(int32_t byte_offset) const;
    uint32_t read_u32(int32_t byte_offset) const;
    uint64_t read_u64(int32_t byte_offset) const;
    int64_t read_i64(int32_t byte_offset) const { return static_cast<int64_t>(read_u64(byte_offset)); }
    CapnpStruct read_struct(int32_t pointer_index) const;
    CapnpList read_list(int32_t pointer_index) const;
    std::string read_text(int32_t pointer_index) const;
};

struct CapnpList {
    const CapnpMessageReader* reader = nullptr;
    int32_t segment = 0;
    int32_t first_word = 0;
    int32_t element_size = 0;
    int32_t count = 0;
    int32_t struct_data_words = 0;
    int32_t struct_pointer_count = 0;
    int32_t depth = 0;

    std::string as_text() const;
    uint64_t read_u64(int32_t index) const;
    std::string read_text(int32_t index) const;
    CapnpStruct read_struct(int32_t index) const;
};

/// Multi-segment Cap'n Proto binary message reader with far-pointer resolution and strict limits.
class CapnpMessageReader {
public:
    /// Words that may be read from any message. A larger message may be read twice over.
    static constexpr int64_t DefaultTraversalLimitWords = 64LL * 1024LL * 1024LL;
    static constexpr int32_t DefaultNestingLimit = 128;

    static CapnpMessageReader from_packed(std::span<const uint8_t> packed,
                                          std::optional<uint64_t> max_unpacked_bytes = {},
                                          std::optional<int64_t> traversal_limit_words = {},
                                          int32_t nesting_limit = DefaultNestingLimit);

    static CapnpMessageReader from_unpacked(std::vector<uint8_t> unpacked,
                                            std::optional<int64_t> traversal_limit_words = {},
                                            int32_t nesting_limit = DefaultNestingLimit);

    CapnpStruct get_root_struct() const;

    uint64_t read_word(int32_t segment, int32_t word_index) const;
    std::span<const uint8_t> slice_bytes(int32_t segment, int32_t start_word, int32_t byte_length) const;
    CapnpStruct read_struct_at_pointer(int32_t segment, int32_t pointer_word_index, int32_t depth) const;
    CapnpList read_list_at_pointer(int32_t segment, int32_t pointer_word_index, int32_t depth) const;

private:
    CapnpMessageReader(std::vector<uint8_t> buf, std::vector<size_t> seg_offsets,
                       std::vector<int32_t> seg_word_lengths, int64_t traversal_limit,
                       int32_t nesting_limit)
        : buffer_(std::move(buf)), segment_offsets_(std::move(seg_offsets)),
          segment_word_lengths_(std::move(seg_word_lengths)),
          remaining_words_(traversal_limit), nesting_limit_(nesting_limit) {}

    void account_words(int64_t words) const;
    struct ResolvedPointer {
        int32_t segment;
        int32_t target_word;
        uint64_t raw;
    };
    ResolvedPointer resolve_far(int32_t segment, int32_t pointer_word_index) const;

    std::vector<uint8_t> buffer_;
    std::vector<size_t> segment_offsets_;
    std::vector<int32_t> segment_word_lengths_;
    mutable int64_t remaining_words_ = 0;
    int32_t nesting_limit_ = DefaultNestingLimit;
};

/// Single-segment Cap'n Proto binary message writer for serializing UHDM databases.
class CapnpMessageWriter {
public:
    CapnpMessageWriter() : words_(1, 0ULL) {} // Word 0 is root struct pointer.

    int32_t allocate_struct(int32_t pointer_word_index, int32_t data_words, int32_t pointer_count);
    int32_t allocate_composite_struct_list(int32_t pointer_word_index, int32_t count,
                                           int32_t data_words, int32_t pointer_count);
    int32_t allocate_u64_list(int32_t pointer_word_index, std::span<const uint64_t> values);
    int32_t allocate_pointer_list(int32_t pointer_word_index, int32_t count);
    void write_text(int32_t pointer_word_index, std::string_view text);

    void set_bool(int32_t struct_data_word_start, int32_t bit_offset, bool value);
    void set_u16(int32_t struct_data_word_start, int32_t byte_offset, uint16_t value);
    void set_u32(int32_t struct_data_word_start, int32_t byte_offset, uint32_t value);
    void set_u64(int32_t struct_data_word_start, int32_t byte_offset, uint64_t value);
    void set_i64(int32_t struct_data_word_start, int32_t byte_offset, int64_t value) {
        set_u64(struct_data_word_start, byte_offset, static_cast<uint64_t>(value));
    }

    std::vector<uint8_t> to_unpacked_bytes() const;
    std::vector<uint8_t> to_packed_bytes() const;

private:
    void write_struct_pointer(int32_t pointer_word_index, int32_t target_word,
                              int32_t data_words, int32_t pointer_count);
    void write_list_pointer(int32_t pointer_word_index, int32_t target_word,
                            int32_t element_size, int32_t element_count);

    std::vector<uint64_t> words_;
};

} // namespace vfe::uhdm
