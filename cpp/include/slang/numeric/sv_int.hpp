#pragma once

#include <cstdint>
#include <optional>
#include <span>
#include <string>
#include <utility>
#include <vector>

#include "slang/util/arena.hpp"
#include "slang/util/contracts.hpp"

namespace slang::numeric {

/// Single 4-state SystemVerilog logic bit.
enum class Logic : uint8_t {
    Zero = 0,
    One = 1,
    X = 2,
    Z = 3,
};

inline constexpr char to_char(Logic bit) noexcept {
    switch (bit) {
        case Logic::Zero: return '0';
        case Logic::One: return '1';
        case Logic::X: return 'x';
        case Logic::Z: return 'z';
    }
    std::unreachable();
}

inline constexpr bool is_unknown(Logic bit) noexcept {
    return bit == Logic::X || bit == Logic::Z;
}

/// Trivially-copyable, arena-backed 4-state integer representation embedded directly in Token.
/// For <= 64-bit values (99.9%+ of literals), stores value/unknown inline with zero allocation.
/// For > 64-bit values, `val_words` / `unk_words` point into the SyntaxTree's Arena.
struct SVIntStorage {
    uint32_t bit_width = 1;
    bool is_signed = false;
    bool has_unknown = false;
    bool is_single_word = true;
    union {
        struct {
            uint64_t val;
            uint64_t unk;
        } inline_;
        struct {
            const uint64_t* val_words;
            const uint64_t* unk_words;
        } heap_;
    };

    constexpr SVIntStorage() noexcept
        : bit_width(1), is_signed(false), has_unknown(false), is_single_word(true),
          inline_{0, 0} {}
};

/// Arbitrary-width 4-state SystemVerilog integer with inline <= 64-bit fast storage.
class SVInt {
public:
    static constexpr uint32_t MaxBits = (1u << 24) - 1;

    SVInt() noexcept = default;

    static SVInt from_u64(uint32_t bit_width, uint64_t value, bool is_signed = false);
    static SVInt from_i64(uint32_t bit_width, int64_t value, bool is_signed = true);
    static SVInt from_logic(uint32_t bit_width, Logic bit, bool is_signed = false);
    static SVInt from_words(uint32_t bit_width, std::span<const uint64_t> val,
                            std::span<const uint64_t> unk, bool is_signed);
    static SVInt from_storage(const SVIntStorage& s);

    SVIntStorage to_storage(util::Arena& arena) const;

    uint32_t bit_width() const noexcept { return bit_width_; }
    bool is_signed() const noexcept { return is_signed_; }
    bool is_single_word() const noexcept { return val_.empty(); }
    bool has_unknown() const noexcept;

    std::optional<uint64_t> as_u64() const noexcept;
    std::optional<int64_t> as_i64() const noexcept;

    Logic get_bit(uint32_t idx) const noexcept;
    void set_bit(uint32_t idx, Logic logic);

    bool operator==(const SVInt& other) const noexcept;
    std::string to_string() const;

private:
    SVInt(uint32_t bw, bool is_signed, uint64_t inline_val, uint64_t inline_unk) noexcept;
    SVInt(uint32_t bw, bool is_signed, std::vector<uint64_t> val, std::vector<uint64_t> unk);

    void clear_unused_bits();

    uint32_t bit_width_ = 1;
    bool is_signed_ = false;
    uint64_t inline_val_ = 0;
    uint64_t inline_unk_ = 0;
    std::vector<uint64_t> val_;
    std::vector<uint64_t> unk_;
};

} // namespace slang::numeric
