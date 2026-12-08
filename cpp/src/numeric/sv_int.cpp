#include "vfe/numeric/sv_int.hpp"

#include <algorithm>
#include <cstring>

#include "vfe/util/simd.hpp"

namespace vfe::numeric {

SVInt::SVInt(uint32_t bw, bool is_signed, uint64_t inline_val, uint64_t inline_unk) noexcept
    : bit_width_(bw == 0 ? 1 : bw), is_signed_(is_signed) {
    VFE_CONTRACT_ASSERT(bit_width_ >= 1 && bit_width_ <= MaxBits);
    uint64_t mask = bit_width_ >= 64 ? ~uint64_t(0) : ((uint64_t(1) << bit_width_) - 1);
    inline_val_ = inline_val & mask;
    inline_unk_ = inline_unk & mask;
}

SVInt::SVInt(uint32_t bw, bool is_signed, std::vector<uint64_t> val, std::vector<uint64_t> unk)
    : bit_width_(bw == 0 ? 1 : bw), is_signed_(is_signed),
      val_(std::move(val)), unk_(std::move(unk)) {
    VFE_CONTRACT_ASSERT(bit_width_ >= 1 && bit_width_ <= MaxBits);
    clear_unused_bits();
}

SVInt SVInt::from_u64(uint32_t bit_width, uint64_t value, bool is_signed) {
    VFE_CONTRACT_ASSERT(bit_width <= MaxBits);
    uint32_t bw = bit_width == 0 ? 1 : bit_width;
    if (bw <= 64)
        return SVInt(bw, is_signed, value, 0);
    size_t words = (bw + 63) / 64;
    std::vector<uint64_t> v(words, 0);
    v[0] = value;
    return SVInt(bw, is_signed, std::move(v), {});
}

SVInt SVInt::from_i64(uint32_t bit_width, int64_t value, bool is_signed) {
    VFE_CONTRACT_ASSERT(bit_width <= MaxBits);
    uint32_t bw = bit_width == 0 ? 1 : bit_width;
    if (bw <= 64)
        return SVInt(bw, is_signed, static_cast<uint64_t>(value), 0);
    size_t words = (bw + 63) / 64;
    std::vector<uint64_t> v(words, value < 0 ? ~uint64_t(0) : uint64_t(0));
    v[0] = static_cast<uint64_t>(value);
    return SVInt(bw, is_signed, std::move(v), {});
}

SVInt SVInt::from_logic(uint32_t bit_width, Logic bit, bool is_signed) {
    VFE_CONTRACT_ASSERT(bit_width <= MaxBits);
    uint32_t bw = bit_width == 0 ? 1 : bit_width;
    if (bw <= 64) {
        switch (bit) {
            case Logic::Zero: return SVInt(bw, is_signed, 0, 0);
            case Logic::One:  return SVInt(bw, is_signed, ~uint64_t(0), 0);
            case Logic::X:    return SVInt(bw, is_signed, 0, ~uint64_t(0));
            case Logic::Z:    return SVInt(bw, is_signed, ~uint64_t(0), ~uint64_t(0));
        }
    }
    size_t words = (bw + 63) / 64;
    std::vector<uint64_t> v(words, 0);
    std::vector<uint64_t> u;
    switch (bit) {
        case Logic::Zero: break;
        case Logic::One:  std::fill(v.begin(), v.end(), ~uint64_t(0)); break;
        case Logic::X:    u.assign(words, ~uint64_t(0)); break;
        case Logic::Z:
            std::fill(v.begin(), v.end(), ~uint64_t(0));
            u.assign(words, ~uint64_t(0));
            break;
    }
    return SVInt(bw, is_signed, std::move(v), std::move(u));
}

SVInt SVInt::from_words(uint32_t bit_width, std::span<const uint64_t> val,
                        std::span<const uint64_t> unk, bool is_signed) {
    VFE_CONTRACT_ASSERT(bit_width <= MaxBits);
    uint32_t bw = bit_width == 0 ? 1 : bit_width;
    if (bw <= 64) {
        uint64_t v0 = val.empty() ? 0 : val[0];
        uint64_t u0 = unk.empty() ? 0 : unk[0];
        return SVInt(bw, is_signed, v0, u0);
    }
    size_t words = (bw + 63) / 64;
    std::vector<uint64_t> v(words, 0);
    if (!val.empty())
        std::memcpy(v.data(), val.data(), std::min(val.size(), words) * sizeof(uint64_t));
    std::vector<uint64_t> u;
    if (!unk.empty()) {
        std::vector<uint64_t> tmp(words, 0);
        std::memcpy(tmp.data(), unk.data(), std::min(unk.size(), words) * sizeof(uint64_t));
        if (util::simd_any_nonzero_u64(tmp))
            u = std::move(tmp);
    }
    return SVInt(bw, is_signed, std::move(v), std::move(u));
}

SVInt SVInt::from_storage(const SVIntStorage& s) {
    if (s.is_single_word)
        return SVInt(s.bit_width, s.is_signed, s.inline_.val, s.inline_.unk);
    size_t words = (s.bit_width + 63) / 64;
    std::span<const uint64_t> v{s.heap_.val_words, words};
    std::span<const uint64_t> u = s.heap_.unk_words
        ? std::span<const uint64_t>{s.heap_.unk_words, words}
        : std::span<const uint64_t>{};
    return from_words(s.bit_width, v, u, s.is_signed);
}

SVIntStorage SVInt::to_storage(util::Arena& arena) const {
    SVIntStorage out;
    out.bit_width = bit_width_;
    out.is_signed = is_signed_;
    out.has_unknown = has_unknown();
    if (is_single_word()) {
        out.is_single_word = true;
        out.inline_.val = inline_val_;
        out.inline_.unk = inline_unk_;
    } else {
        out.is_single_word = false;
        auto vspan = arena.copy_span(std::span<const uint64_t>(val_.data(), val_.size()));
        out.heap_.val_words = vspan.data();
        if (!unk_.empty()) {
            auto uspan = arena.copy_span(std::span<const uint64_t>(unk_.data(), unk_.size()));
            out.heap_.unk_words = uspan.data();
        } else {
            out.heap_.unk_words = nullptr;
        }
    }
    return out;
}

bool SVInt::has_unknown() const noexcept {
    if (is_single_word())
        return inline_unk_ != 0;
    return util::simd_any_nonzero_u64(unk_);
}

std::optional<uint64_t> SVInt::as_u64() const noexcept {
    if (is_single_word())
        return inline_unk_ == 0 ? std::optional<uint64_t>(inline_val_) : std::nullopt;
    if (has_unknown())
        return std::nullopt;
    for (size_t i = 1; i < val_.size(); i++) {
        if (val_[i] != 0)
            return std::nullopt;
    }
    return val_[0];
}

std::optional<int64_t> SVInt::as_i64() const noexcept {
    if (has_unknown())
        return std::nullopt;
    if (!is_signed_) {
        auto u = as_u64();
        if (u && *u <= static_cast<uint64_t>(INT64_MAX))
            return static_cast<int64_t>(*u);
        return std::nullopt;
    }
    if (bit_width_ <= 64) {
        uint64_t raw = is_single_word() ? inline_val_ : val_[0];
        if (bit_width_ == 64)
            return static_cast<int64_t>(raw);
        uint32_t shift = 64 - bit_width_;
        return static_cast<int64_t>(raw << shift) >> shift;
    }
    uint64_t sign_word = (val_[0] >> 63) ? ~uint64_t(0) : 0;
    uint32_t rem = bit_width_ % 64;
    uint64_t top_expected = (sign_word != 0 && rem != 0) ? ((uint64_t(1) << rem) - 1) : sign_word;
    for (size_t i = 1; i + 1 < val_.size(); i++) {
        if (val_[i] != sign_word)
            return std::nullopt;
    }
    if (val_.back() != top_expected)
        return std::nullopt;
    return static_cast<int64_t>(val_[0]);
}

Logic SVInt::get_bit(uint32_t idx) const noexcept {
    if (idx >= bit_width_)
        return Logic::Zero;
    uint64_t v = 0, u = 0;
    if (is_single_word()) {
        v = (inline_val_ >> idx) & 1u;
        u = (inline_unk_ >> idx) & 1u;
    } else {
        size_t w = idx / 64;
        uint32_t b = idx % 64;
        v = (val_[w] >> b) & 1u;
        u = !unk_.empty() ? ((unk_[w] >> b) & 1u) : 0;
    }
    if (u == 0) return v ? Logic::One : Logic::Zero;
    return v ? Logic::Z : Logic::X;
}

void SVInt::set_bit(uint32_t idx, Logic logic) {
    if (idx >= bit_width_)
        return;
    if (is_single_word()) {
        uint64_t mask = uint64_t(1) << idx;
        switch (logic) {
            case Logic::Zero: inline_val_ &= ~mask; inline_unk_ &= ~mask; break;
            case Logic::One:  inline_val_ |= mask;  inline_unk_ &= ~mask; break;
            case Logic::X:    inline_val_ &= ~mask; inline_unk_ |= mask;  break;
            case Logic::Z:    inline_val_ |= mask;  inline_unk_ |= mask;  break;
        }
        return;
    }
    size_t w = idx / 64;
    uint32_t b = idx % 64;
    uint64_t mask = uint64_t(1) << b;
    switch (logic) {
        case Logic::Zero:
            val_[w] &= ~mask;
            if (!unk_.empty()) unk_[w] &= ~mask;
            break;
        case Logic::One:
            val_[w] |= mask;
            if (!unk_.empty()) unk_[w] &= ~mask;
            break;
        case Logic::X:
            val_[w] &= ~mask;
            if (unk_.empty()) unk_.assign(val_.size(), 0);
            unk_[w] |= mask;
            break;
        case Logic::Z:
            val_[w] |= mask;
            if (unk_.empty()) unk_.assign(val_.size(), 0);
            unk_[w] |= mask;
            break;
    }
}

void SVInt::clear_unused_bits() {
    uint32_t rem = bit_width_ % 64;
    if (rem != 0 && !val_.empty()) {
        uint64_t mask = (uint64_t(1) << rem) - 1;
        val_.back() &= mask;
        if (!unk_.empty()) {
            unk_.back() &= mask;
            if (std::all_of(unk_.begin(), unk_.end(), [](uint64_t w) { return w == 0; }))
                unk_.clear();
        }
    }
}

bool SVInt::operator==(const SVInt& other) const noexcept {
    if (bit_width_ != other.bit_width_ || is_signed_ != other.is_signed_)
        return false;
    if (is_single_word() && other.is_single_word())
        return inline_val_ == other.inline_val_ && inline_unk_ == other.inline_unk_;
    if (is_single_word() != other.is_single_word())
        return false;
    return val_ == other.val_ && unk_ == other.unk_;
}

std::string SVInt::to_string() const {
    if (!is_signed_) {
        if (auto u = as_u64())
            return std::to_string(bit_width_) + "'d" + std::to_string(*u);
    } else {
        if (auto s = as_i64())
            return std::to_string(bit_width_) + "'sd" + std::to_string(*s);
    }
    std::string out = std::to_string(bit_width_) + (is_signed_ ? "'sb" : "'b");
    out.reserve(out.size() + bit_width_);
    for (uint32_t i = bit_width_; i-- > 0;)
        out.push_back(to_char(get_bit(i)));
    return out;
}

} // namespace vfe::numeric
