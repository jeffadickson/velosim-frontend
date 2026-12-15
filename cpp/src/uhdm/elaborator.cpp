#include "vfe/uhdm/elaborator.hpp"

#include <algorithm>
#include <bit>
#include <cctype>
#include <cmath>
#include <cstdio>
#include <functional>
#include <cstring>
#include <limits>
#include <map>
#include <optional>
#include <set>
#include <sstream>
#include <tuple>
#include <unordered_map>
#include <unordered_set>

#include "vfe/parsing/token_kind.g.hpp"
#include "vfe/syntax/all_syntax.g.hpp"
#include "vfe/syntax/syntax_facts.hpp"
#include "vfe/syntax/syntax_printer.hpp"

namespace vfe::uhdm {

using namespace vfe::syntax;
using namespace vfe::parsing;

namespace {

struct TypeInfo {
    UhdmNode* typespec = nullptr; // underlying typespec (e.g. logic_typespec, struct_typespec, ...)
    int64_t width = 1;
    bool is_signed = false;
    bool is_two_state = false;
    bool has_explicit_range = false;
    // Unresolved names may also carry a one-bit logic placeholder.
    // Only a declared scalar may participate in scalar type matching.
    bool declared_scalar = false;
    int64_t left = 0;
    int64_t right = 0;
    UhdmObjectType var_kind = UhdmObjectType::LogicVar;
    std::vector<std::pair<int64_t, int64_t>> packed_dims; // populated when >= 2 packed dimensions
    std::vector<const VariableDimensionSyntax*> typedef_udims; // unpacked dims of `typedef T name[dims]` (applied to every variable of the type)
    UhdmNode* elem_struct_ts = nullptr;                   // underlying struct typespec for packed arrays of structs
    size_t type_instance = 0; // one-based index for specialized class aliases
    UhdmNode* identity_only = nullptr; // canonical argument key without runtime storage support
};

struct EnumConstInfo {
    std::string name;
    int64_t value = 0;
    int64_t width = 32;
    bool is_signed = false;
    UhdmNode* node = nullptr;
};

struct ArrayDimInfo {
    struct Dim {
        int64_t left = 0;
        int64_t right = 0;
        int64_t low = 0;
        int64_t length = 1;
        int64_t stride = 1;
    };
    std::vector<Dim> dims;
    int64_t total_depth = 1;
};

thread_local std::vector<std::vector<uint64_t>>* g_wide_pool = nullptr;

struct WidePoolScope {
    std::vector<std::vector<uint64_t>> pool;
    std::vector<std::vector<uint64_t>>* prev;
    WidePoolScope() : prev(g_wide_pool) {
        pool.reserve(64);
        g_wide_pool = &pool;
    }
    ~WidePoolScope() { g_wide_pool = prev; }
    WidePoolScope(const WidePoolScope&) = delete;
    WidePoolScope& operator=(const WidePoolScope&) = delete;
};

struct SvHash {
    using is_transparent = void;
    [[gnu::always_inline]] static uint64_t hash_sv(std::string_view sv) noexcept {
        constexpr uint64_t kMul = 0x517cc1b727220a95ULL;
        const char* p = sv.data();
        size_t n = sv.size();
        uint64_t h = n;
        while (n >= 8) {
            uint64_t w;
            std::memcpy(&w, p, 8);
            h = (std::rotl(h, 5) ^ w) * kMul;
            p += 8;
            n -= 8;
        }
        if (n >= 4) {
            uint32_t w;
            std::memcpy(&w, p, 4);
            h = (std::rotl(h, 5) ^ w) * kMul;
            p += 4;
            n -= 4;
        }
        while (n-- > 0) {
            h = (std::rotl(h, 5) ^ static_cast<unsigned char>(*p++)) * kMul;
        }
        return h;
    }
    size_t operator()(std::string_view sv) const noexcept { return static_cast<size_t>(hash_sv(sv)); }
};

template <typename V>
class SvMap {
public:
    struct Slot {
        std::string_view key;
        uint64_t hash = 0;
        V value{};
        bool used = false;
    };

    explicit SvMap(size_t init_cap = 32) { slots_.resize(init_cap); }

    [[gnu::always_inline]] V* find(std::string_view k) noexcept {
        uint64_t h = SvHash::hash_sv(k);
        size_t mask = slots_.size() - 1;
        size_t idx = static_cast<size_t>(h) & mask;
        while (slots_[idx].used) {
            if (slots_[idx].hash == h && slots_[idx].key == k) return &slots_[idx].value;
            idx = (idx + 1) & mask;
        }
        return nullptr;
    }

    [[gnu::always_inline]] const V* find(std::string_view k) const noexcept {
        uint64_t h = SvHash::hash_sv(k);
        size_t mask = slots_.size() - 1;
        size_t idx = static_cast<size_t>(h) & mask;
        while (slots_[idx].used) {
            if (slots_[idx].hash == h && slots_[idx].key == k) return &slots_[idx].value;
            idx = (idx + 1) & mask;
        }
        return nullptr;
    }

    V& operator[](std::string_view k) {
        if ((count_ + 1) * 2 >= slots_.size()) rehash(slots_.size() * 2);
        uint64_t h = SvHash::hash_sv(k);
        size_t mask = slots_.size() - 1;
        size_t idx = static_cast<size_t>(h) & mask;
        while (slots_[idx].used) {
            if (slots_[idx].hash == h && slots_[idx].key == k) return slots_[idx].value;
            idx = (idx + 1) & mask;
        }
        slots_[idx].key = k;
        slots_[idx].hash = h;
        slots_[idx].value = V{};
        slots_[idx].used = true;
        ++count_;
        return slots_[idx].value;
    }

    void insert_or_assign(std::string_view k, V v) { (*this)[k] = std::move(v); }

    void clear() noexcept {
        if (count_ == 0) return;
        for (auto& s : slots_) s.used = false;
        count_ = 0;
    }

private:
    void rehash(size_t new_cap) {
        std::vector<Slot> next(new_cap);
        size_t mask = new_cap - 1;
        for (auto& s : slots_) {
            if (!s.used) continue;
            size_t idx = static_cast<size_t>(s.hash) & mask;
            while (next[idx].used) idx = (idx + 1) & mask;
            next[idx] = std::move(s);
        }
        slots_ = std::move(next);
    }

    std::vector<Slot> slots_;
    size_t count_ = 0;
};

/// 16-byte trivially-copyable arbitrary-width bit vector (fits in 2 CPU registers RAX:RDX).
/// Values <= 64 bits live completely inline in `lo` (`wide_idx == 0`).
/// Values > 64 bits store an immutable/COW word vector in `g_wide_pool[wide_idx - 1]`.
struct ConstBits {
    uint64_t lo = 0;
    uint32_t width : 31 = 32;
    uint32_t is_signed : 1 = 0;
    uint32_t wide_idx = 0;

    static constexpr uint32_t num_words(uint32_t w) noexcept { return w == 0 ? 0u : ((w + 63u) >> 6); }
    static constexpr uint64_t top_mask(uint32_t w) noexcept {
        uint32_t rem = w & 63u;
        return rem == 0 ? ~uint64_t{0} : ((uint64_t{1} << rem) - 1);
    }

    static uint32_t alloc_wide(std::vector<uint64_t>&& words) {
        g_wide_pool->push_back(std::move(words));
        return static_cast<uint32_t>(g_wide_pool->size());
    }

    static ConstBits from_words(std::vector<uint64_t>&& words, uint32_t w, bool s) {
        uint32_t rem = w & 63u;
        if (rem != 0 && !words.empty()) words.back() &= ((uint64_t{1} << rem) - 1);
        ConstBits r;
        r.width = w;
        r.is_signed = s ? 1u : 0u;
        if (words.size() <= 1) {
            r.lo = words.empty() ? 0u : words[0];
            r.wide_idx = 0;
        } else {
            r.lo = words[0];
            r.wide_idx = alloc_wide(std::move(words));
        }
        return r;
    }

    uint64_t get_word(uint32_t i) const noexcept {
        if (i == 0) return lo;
        if (wide_idx == 0) return 0;
        const auto& w = (*g_wide_pool)[wide_idx - 1];
        return i < w.size() ? w[i] : 0;
    }

    void mask_top() {
        uint32_t w = width;
        if (w == 0) { lo = 0; wide_idx = 0; return; }
        if (wide_idx == 0) { lo &= top_mask(w); return; }
        mask_top_wide(w);
    }

    [[gnu::noinline]] void mask_top_wide(uint32_t w) {
        uint32_t need = num_words(w);
        const auto& src = (*g_wide_pool)[wide_idx - 1];
        std::vector<uint64_t> dst(need, 0);
        uint32_t cp = std::min<uint32_t>(static_cast<uint32_t>(src.size()), need);
        for (uint32_t i = 0; i < cp; ++i) dst[i] = src[i];
        *this = from_words(std::move(dst), w, is_signed != 0);
    }

    [[gnu::always_inline]] static ConstBits zero(uint32_t w, bool s = false) {
        if (w <= 64) [[likely]] {
            ConstBits r;
            r.lo = 0; r.width = w; r.is_signed = s ? 1u : 0u; r.wide_idx = 0;
            return r;
        }
        return zero_slow(w, s);
    }

    [[gnu::noinline]] static ConstBits zero_slow(uint32_t w, bool s) {
        ConstBits r;
        r.lo = 0; r.width = w; r.is_signed = s ? 1u : 0u;
        r.wide_idx = alloc_wide(std::vector<uint64_t>(num_words(w), 0));
        return r;
    }

    static ConstBits ones(uint32_t w, bool s = false) {
        if (w <= 64) {
            ConstBits r;
            r.lo = w == 0 ? 0u : top_mask(w); r.width = w; r.is_signed = s ? 1u : 0u; r.wide_idx = 0;
            return r;
        }
        return from_words(std::vector<uint64_t>(num_words(w), ~uint64_t{0}), w, s);
    }

    [[gnu::always_inline]] static ConstBits from_u64(uint64_t v, uint32_t w = 32, bool s = false) {
        if (w <= 64) [[likely]] {
            ConstBits r;
            r.lo = w == 0 ? 0u : (v & top_mask(w)); r.width = w; r.is_signed = s ? 1u : 0u; r.wide_idx = 0;
            return r;
        }
        return from_u64_slow(v, w, s);
    }

    [[gnu::noinline]] static ConstBits from_u64_slow(uint64_t v, uint32_t w, bool s) {
        std::vector<uint64_t> words(num_words(w), 0);
        words[0] = v;
        ConstBits r;
        r.lo = v; r.width = w; r.is_signed = s ? 1u : 0u; r.wide_idx = alloc_wide(std::move(words));
        return r;
    }

    [[gnu::always_inline]] static ConstBits from_i64(int64_t v, uint32_t w = 32, bool s = true) {
        if (w <= 64) [[likely]] {
            ConstBits r;
            r.lo = w == 0 ? 0u : (static_cast<uint64_t>(v) & top_mask(w)); r.width = w; r.is_signed = s ? 1u : 0u; r.wide_idx = 0;
            return r;
        }
        return from_i64_slow(v, w, s);
    }

    [[gnu::noinline]] static ConstBits from_i64_slow(int64_t v, uint32_t w, bool s) {
        std::vector<uint64_t> words(num_words(w), v < 0 ? ~uint64_t{0} : uint64_t{0});
        words[0] = static_cast<uint64_t>(v);
        return from_words(std::move(words), w, s);
    }

    bool get_bit(uint32_t idx) const noexcept {
        if (idx >= width) return false;
        if (wide_idx == 0) return ((lo >> idx) & 1u) != 0;
        return ((get_word(idx >> 6) >> (idx & 63u)) & 1u) != 0;
    }

    void set_bit(uint32_t idx, bool val) {
        if (idx >= width) return;
        if (wide_idx == 0) {
            if (val) lo |= (uint64_t{1} << idx);
            else lo &= ~(uint64_t{1} << idx);
            return;
        }
        set_bit_wide(idx, val);
    }

    [[gnu::noinline]] void set_bit_wide(uint32_t idx, bool val) {
        std::vector<uint64_t> dst = (*g_wide_pool)[wide_idx - 1];
        uint32_t wi = idx >> 6;
        if (wi < dst.size()) {
            if (val) dst[wi] |= (uint64_t{1} << (idx & 63u));
            else dst[wi] &= ~(uint64_t{1} << (idx & 63u));
        }
        lo = dst[0];
        wide_idx = alloc_wide(std::move(dst));
    }

    bool sign_bit() const noexcept { return is_signed && width > 0 && get_bit(width - 1); }

    bool is_nonzero() const noexcept {
        if (wide_idx == 0) return lo != 0;
        const auto& w = (*g_wide_pool)[wide_idx - 1];
        for (uint64_t v : w) if (v != 0) return true;
        return false;
    }

    uint64_t to_u64() const noexcept { return lo; }

    [[gnu::always_inline]] uint64_t extend_u64(bool sign_extend) const noexcept {
        uint64_t v = lo;
        uint32_t w = width;
        if (sign_extend && w > 0 && w < 64 && ((v >> (w - 1)) & 1u))
            v |= (~uint64_t{0} << w);
        return v;
    }

    [[gnu::always_inline]] uint64_t to_extended_u64() const noexcept {
        return extend_u64(is_signed != 0);
    }

    [[gnu::always_inline]] int64_t to_i64() const noexcept { return static_cast<int64_t>(to_extended_u64()); }

    [[gnu::always_inline]] ConstBits resize(uint32_t new_w, bool new_signed = false) const {
        return resize_with_ext(new_w, is_signed != 0, new_signed);
    }

    [[gnu::always_inline]] ConstBits resize_with_ext(uint32_t new_w, bool sign_extend, bool new_signed) const {
        if (new_w == width && new_signed == (is_signed != 0)) return *this;
        if (new_w <= 64 && wide_idx == 0) [[likely]] {
            uint64_t v = width == 0 ? 0u : extend_u64(sign_extend);
            ConstBits r;
            r.lo = new_w == 0 ? 0u : (v & top_mask(new_w));
            r.width = new_w; r.is_signed = new_signed ? 1u : 0u; r.wide_idx = 0;
            return r;
        }
        return resize_slow(new_w, sign_extend, new_signed);
    }

    [[gnu::noinline]] ConstBits resize_slow(uint32_t new_w, bool sign_extend, bool new_signed) const {
        uint32_t need = num_words(new_w);
        if (need == 0) return zero(0, new_signed);
        bool neg = sign_extend && width > 0 && get_bit(width - 1);
        if (need == 1) {
            uint64_t v = lo;
            if (neg && width > 0 && width < 64) v |= (~uint64_t{0} << width);
            return from_u64(v, new_w, new_signed);
        }
        std::vector<uint64_t> dst(need, neg ? ~uint64_t{0} : uint64_t{0});
        uint32_t old_nw = num_words(width);
        uint32_t cp = std::min(old_nw, need);
        for (uint32_t i = 0; i < cp; ++i) dst[i] = get_word(i);
        if (neg && width > 0 && width < new_w) {
            uint32_t top_i = (width - 1) >> 6;
            uint32_t rem = width & 63u;
            if (rem != 0 && top_i < need) dst[top_i] |= (~uint64_t{0} << rem);
        }
        return from_words(std::move(dst), new_w, new_signed);
    }

    ConstBits slice(uint32_t hi, uint32_t lo_bit) const {
        if (hi < lo_bit) return zero(0, false);
        uint32_t sw = hi - lo_bit + 1;
        if (wide_idx == 0 && sw <= 64) {
            uint64_t v = lo_bit < 64 ? (lo >> lo_bit) : 0;
            return from_u64(v, sw, false);
        }
        if (sw <= 64) {
            uint64_t v = 0;
            for (uint32_t i = 0; i < sw; ++i) if (get_bit(lo_bit + i)) v |= (uint64_t{1} << i);
            return from_u64(v, sw, false);
        }
        std::vector<uint64_t> dst(num_words(sw), 0);
        for (uint32_t i = 0; i < sw; ++i)
            if (get_bit(lo_bit + i)) dst[i >> 6] |= (uint64_t{1} << (i & 63u));
        return from_words(std::move(dst), sw, false);
    }

    void set_slice(uint32_t hi, uint32_t lo_bit, const ConstBits& val) {
        if (hi < lo_bit) return;
        uint32_t sw = hi - lo_bit + 1;
        if (wide_idx == 0) {
            uint32_t w = width;
            for (uint32_t i = 0; i < sw; ++i) {
                uint32_t idx = lo_bit + i;
                if (idx >= w) break;
                if (val.get_bit(i)) lo |= (uint64_t{1} << idx);
                else lo &= ~(uint64_t{1} << idx);
            }
            lo &= top_mask(w);
            return;
        }
        set_slice_wide(lo_bit, sw, val);
    }

    [[gnu::noinline]] void set_slice_wide(uint32_t lo_bit, uint32_t sw, const ConstBits& val) {
        uint32_t w = width;
        std::vector<uint64_t> dst = (*g_wide_pool)[wide_idx - 1];
        for (uint32_t i = 0; i < sw; ++i) {
            uint32_t idx = lo_bit + i;
            if (idx >= w) break;
            uint32_t wi = idx >> 6;
            if (val.get_bit(i)) dst[wi] |= (uint64_t{1} << (idx & 63u));
            else dst[wi] &= ~(uint64_t{1} << (idx & 63u));
        }
        *this = from_words(std::move(dst), w, is_signed != 0);
    }

    static ConstBits concat(std::span<const ConstBits> parts) {
        uint32_t total = 0;
        for (const auto& p : parts) {
            if (p.width > 65536u || total > 65536u - p.width) return zero(0, false);
            total += p.width;
        }
        if (total == 0) return zero(0, false);
        if (total <= 64) {
            uint64_t acc = 0;
            uint32_t pos = 0;
            for (size_t i = parts.size(); i-- > 0;) {
                const auto& p = parts[i];
                if (p.width > 0) {
                    acc |= (p.lo & top_mask(p.width)) << pos;
                    pos += p.width;
                }
            }
            return from_u64(acc, total, false);
        }
        std::vector<uint64_t> dst(num_words(total), 0);
        uint32_t pos = 0;
        for (size_t i = parts.size(); i-- > 0;) {
            const auto& p = parts[i];
            uint32_t pw = p.width;
            if (p.wide_idx == 0 && pw > 0) {
                uint64_t pv = p.lo & top_mask(pw);
                uint32_t wi = pos >> 6;
                uint32_t sh = pos & 63u;
                dst[wi] |= pv << sh;
                if (sh != 0 && wi + 1 < dst.size()) dst[wi + 1] |= pv >> (64 - sh);
            } else {
                for (uint32_t b = 0; b < pw; ++b)
                    if (p.get_bit(b)) dst[(pos + b) >> 6] |= (uint64_t{1} << ((pos + b) & 63u));
            }
            pos += pw;
        }
        return from_words(std::move(dst), total, false);
    }

    static ConstBits replicate(uint32_t count, const ConstBits& item) {
        if (count == 0 || item.width == 0) return zero(0, false);
        uint64_t total64 = static_cast<uint64_t>(count) * item.width;
        if (total64 > 65536) return zero(0, false);
        uint32_t total = static_cast<uint32_t>(total64);
        if (!item.is_nonzero()) return zero(total, false);
        if (total <= 64) {
            uint64_t acc = 0;
            uint64_t iv = item.lo & top_mask(item.width);
            for (uint32_t c = 0; c < count; ++c) acc |= iv << (c * item.width);
            return from_u64(acc, total, false);
        }
        std::vector<uint64_t> dst(num_words(total), 0);
        for (uint32_t c = 0; c < count; ++c) {
            uint32_t base = c * item.width;
            for (uint32_t b = 0; b < item.width; ++b)
                if (item.get_bit(b)) dst[(base + b) >> 6] |= (uint64_t{1} << ((base + b) & 63u));
        }
        return from_words(std::move(dst), total, false);
    }

    ConstBits bit_not() const {
        if (wide_idx == 0) {
            ConstBits r = *this;
            r.lo = width == 0 ? 0u : ((~lo) & top_mask(width));
            return r;
        }
        return bit_not_slow();
    }

    [[gnu::noinline]] ConstBits bit_not_slow() const {
        const auto& src = (*g_wide_pool)[wide_idx - 1];
        std::vector<uint64_t> dst(src.size());
        for (size_t i = 0; i < src.size(); ++i) dst[i] = ~src[i];
        return from_words(std::move(dst), width, is_signed != 0);
    }

    [[gnu::always_inline]] static ConstBits bit_and(const ConstBits& a, const ConstBits& b) {
        uint32_t w = std::max(a.width, b.width);
        bool s = a.is_signed && b.is_signed;
        if (w <= 64 && (a.wide_idx | b.wide_idx) == 0) [[likely]]
            return from_u64(a.extend_u64(s) & b.extend_u64(s), w, s);
        return bit_and_slow(a, b, w, s);
    }

    [[gnu::noinline]] static ConstBits bit_and_slow(const ConstBits& a, const ConstBits& b, uint32_t w, bool s) {
        ConstBits aa = a.resize_with_ext(w, s, s), bb = b.resize_with_ext(w, s, s);
        uint32_t nw = num_words(w);
        std::vector<uint64_t> dst(nw);
        for (uint32_t i = 0; i < nw; ++i) dst[i] = aa.get_word(i) & bb.get_word(i);
        return from_words(std::move(dst), w, s);
    }

    [[gnu::always_inline]] static ConstBits bit_or(const ConstBits& a, const ConstBits& b) {
        uint32_t w = std::max(a.width, b.width);
        bool s = a.is_signed && b.is_signed;
        if (w <= 64 && (a.wide_idx | b.wide_idx) == 0) [[likely]]
            return from_u64(a.extend_u64(s) | b.extend_u64(s), w, s);
        return bit_or_slow(a, b, w, s);
    }

    [[gnu::noinline]] static ConstBits bit_or_slow(const ConstBits& a, const ConstBits& b, uint32_t w, bool s) {
        ConstBits aa = a.resize_with_ext(w, s, s), bb = b.resize_with_ext(w, s, s);
        uint32_t nw = num_words(w);
        std::vector<uint64_t> dst(nw);
        for (uint32_t i = 0; i < nw; ++i) dst[i] = aa.get_word(i) | bb.get_word(i);
        return from_words(std::move(dst), w, s);
    }

    [[gnu::always_inline]] static ConstBits bit_xor(const ConstBits& a, const ConstBits& b) {
        uint32_t w = std::max(a.width, b.width);
        bool s = a.is_signed && b.is_signed;
        if (w <= 64 && (a.wide_idx | b.wide_idx) == 0) [[likely]]
            return from_u64(a.extend_u64(s) ^ b.extend_u64(s), w, s);
        return bit_xor_slow(a, b, w, s);
    }

    [[gnu::noinline]] static ConstBits bit_xor_slow(const ConstBits& a, const ConstBits& b, uint32_t w, bool s) {
        ConstBits aa = a.resize_with_ext(w, s, s), bb = b.resize_with_ext(w, s, s);
        uint32_t nw = num_words(w);
        std::vector<uint64_t> dst(nw);
        for (uint32_t i = 0; i < nw; ++i) dst[i] = aa.get_word(i) ^ bb.get_word(i);
        return from_words(std::move(dst), w, s);
    }

    [[gnu::always_inline]] ConstBits shl(uint64_t sh) const {
        if (sh == 0) return *this;
        if (wide_idx == 0) [[likely]] {
            ConstBits r = *this;
            r.lo = sh < width ? ((lo << sh) & top_mask(width)) : 0u;
            return r;
        }
        return shl_slow(sh);
    }

    [[gnu::noinline]] ConstBits shl_slow(uint64_t sh) const {
        if (sh == 0) return *this;
        if (sh >= width) return zero(width, is_signed != 0);
        uint32_t nw = num_words(width);
        std::vector<uint64_t> dst(nw, 0);
        uint32_t word_sh = static_cast<uint32_t>(sh >> 6);
        uint32_t bit_sh = static_cast<uint32_t>(sh & 63u);
        for (uint32_t i = word_sh; i < nw; ++i) {
            uint64_t v = get_word(i - word_sh) << bit_sh;
            if (bit_sh != 0 && i > word_sh) v |= get_word(i - word_sh - 1) >> (64 - bit_sh);
            dst[i] = v;
        }
        return from_words(std::move(dst), width, is_signed != 0);
    }

    [[gnu::always_inline]] ConstBits shr(uint64_t sh, bool arith = false) const {
        if (sh == 0) return *this;
        bool fill = arith && sign_bit();
        if (wide_idx == 0) [[likely]] {
            if (sh >= width) return fill ? ones(width, is_signed != 0) : zero(width, is_signed != 0);
            uint64_t v = lo >> sh;
            if (fill) v |= (~uint64_t{0} << (width - static_cast<uint32_t>(sh)));
            ConstBits r = *this;
            r.lo = v & top_mask(width);
            return r;
        }
        return shr_slow(sh, fill);
    }

    [[gnu::noinline]] ConstBits shr_slow(uint64_t sh, bool fill) const {
        if (sh == 0) return *this;
        if (sh >= width) return fill ? ones(width, is_signed != 0) : zero(width, is_signed != 0);
        uint32_t nw = num_words(width);
        std::vector<uint64_t> dst(nw, fill ? ~uint64_t{0} : uint64_t{0});
        uint32_t word_sh = static_cast<uint32_t>(sh >> 6);
        uint32_t bit_sh = static_cast<uint32_t>(sh & 63u);
        for (uint32_t i = 0; i + word_sh < nw; ++i) {
            uint64_t v = get_word(i + word_sh) >> bit_sh;
            if (bit_sh != 0) {
                uint64_t hi = (i + word_sh + 1 < nw) ? get_word(i + word_sh + 1) : (fill ? ~uint64_t{0} : uint64_t{0});
                v |= hi << (64 - bit_sh);
            }
            dst[i] = v;
        }
        if (fill) {
            uint32_t top_keep = width - static_cast<uint32_t>(sh);
            for (uint32_t b = top_keep; b < width; ++b) dst[b >> 6] |= (uint64_t{1} << (b & 63u));
        }
        return from_words(std::move(dst), width, is_signed != 0);
    }

    [[gnu::always_inline]] static ConstBits add(const ConstBits& a, const ConstBits& b) {
        uint32_t w = std::max(a.width, b.width);
        bool s = a.is_signed && b.is_signed;
        if (w <= 64 && (a.wide_idx | b.wide_idx) == 0) [[likely]]
            return from_u64(a.extend_u64(s) + b.extend_u64(s), w, s);
        return add_slow(a, b, w, s);
    }

    [[gnu::noinline]] static ConstBits add_slow(const ConstBits& a, const ConstBits& b, uint32_t w, bool s) {
        ConstBits aa = a.resize_with_ext(w, s, s), bb = b.resize_with_ext(w, s, s);
        uint32_t nw = num_words(w);
        std::vector<uint64_t> dst(nw);
        uint64_t carry = 0;
        for (uint32_t i = 0; i < nw; ++i) {
            uint64_t av = aa.get_word(i), bv = bb.get_word(i);
            uint64_t s1 = av + bv;
            uint64_t c1 = s1 < av ? 1u : 0u;
            uint64_t s2 = s1 + carry;
            uint64_t c2 = s2 < s1 ? 1u : 0u;
            dst[i] = s2;
            carry = c1 + c2;
        }
        return from_words(std::move(dst), w, s);
    }

    [[gnu::always_inline]] static ConstBits sub(const ConstBits& a, const ConstBits& b) {
        uint32_t w = std::max(a.width, b.width);
        bool s = a.is_signed && b.is_signed;
        if (w <= 64 && (a.wide_idx | b.wide_idx) == 0) [[likely]]
            return from_u64(a.extend_u64(s) - b.extend_u64(s), w, s);
        return sub_slow(a, b, w, s);
    }

    [[gnu::noinline]] static ConstBits sub_slow(const ConstBits& a, const ConstBits& b, uint32_t w, bool s) {
        ConstBits aa = a.resize_with_ext(w, s, s), bb = b.resize_with_ext(w, s, s);
        uint32_t nw = num_words(w);
        std::vector<uint64_t> dst(nw);
        uint64_t borrow = 0;
        for (uint32_t i = 0; i < nw; ++i) {
            uint64_t av = aa.get_word(i), bv = bb.get_word(i);
            uint64_t d1 = av - bv;
            uint64_t b1 = av < bv ? 1u : 0u;
            uint64_t d2 = d1 - borrow;
            uint64_t b2 = d1 < borrow ? 1u : 0u;
            dst[i] = d2;
            borrow = b1 + b2;
        }
        return from_words(std::move(dst), w, s);
    }

    ConstBits neg() const {
        if (wide_idx == 0) return from_u64(0ULL - lo, width, is_signed != 0);
        return sub(zero(width, is_signed != 0), *this);
    }

    [[gnu::always_inline]] static ConstBits mul(const ConstBits& a, const ConstBits& b) {
        uint32_t w = std::max(a.width, b.width);
        bool s = a.is_signed && b.is_signed;
        if (w <= 64 && (a.wide_idx | b.wide_idx) == 0) [[likely]]
            return from_u64(a.extend_u64(s) * b.extend_u64(s), w, s);
        return mul_slow(a, b, w, s);
    }

    [[gnu::noinline]] static ConstBits mul_slow(const ConstBits& a, const ConstBits& b, uint32_t w, bool s) {
        ConstBits aa = a.resize_with_ext(w, s, s), bb = b.resize_with_ext(w, s, s);
        uint32_t nw = num_words(w);
        if (nw <= 1) return from_u64(aa.lo * bb.lo, w, s);
        size_t nw32 = static_cast<size_t>(nw) * 2;
        uint32_t al_stk[32], bl_stk[32], rl_stk[32];
        std::vector<uint32_t> al_vec, bl_vec, rl_vec;
        uint32_t *al = al_stk, *bl = bl_stk, *rl = rl_stk;
        if (nw32 > 32) {
            al_vec.resize(nw32); bl_vec.resize(nw32); rl_vec.assign(nw32, 0);
            al = al_vec.data(); bl = bl_vec.data(); rl = rl_vec.data();
        } else {
            for (size_t i = 0; i < nw32; ++i) rl[i] = 0;
        }
        for (uint32_t i = 0; i < nw; ++i) {
            uint64_t aw = aa.get_word(i), bw = bb.get_word(i);
            al[2 * i] = static_cast<uint32_t>(aw);
            al[2 * i + 1] = static_cast<uint32_t>(aw >> 32);
            bl[2 * i] = static_cast<uint32_t>(bw);
            bl[2 * i + 1] = static_cast<uint32_t>(bw >> 32);
        }
        for (size_t i = 0; i < nw32; ++i) {
            uint64_t carry = 0;
            uint64_t ai = al[i];
            for (size_t j = 0; i + j < nw32; ++j) {
                uint64_t prod = ai * bl[j] + rl[i + j] + carry;
                rl[i + j] = static_cast<uint32_t>(prod);
                carry = prod >> 32;
            }
        }
        std::vector<uint64_t> dst(nw);
        for (uint32_t i = 0; i < nw; ++i)
            dst[i] = static_cast<uint64_t>(rl[2 * i]) | (static_cast<uint64_t>(rl[2 * i + 1]) << 32);
        return from_words(std::move(dst), w, s);
    }

    [[gnu::always_inline]] static int cmp(const ConstBits& a, const ConstBits& b) {
        if ((a.wide_idx | b.wide_idx) == 0) [[likely]] {
            if (a.width == 32 && b.width == 32 && a.is_signed && b.is_signed) [[likely]] {
                int32_t ia = static_cast<int32_t>(static_cast<uint32_t>(a.lo));
                int32_t ib = static_cast<int32_t>(static_cast<uint32_t>(b.lo));
                return ia < ib ? -1 : (ia > ib ? 1 : 0);
            }
            uint32_t w = std::max(a.width, b.width);
            bool s = a.is_signed && b.is_signed;
            uint64_t mask = top_mask(w);
            uint64_t ua = a.extend_u64(s) & mask;
            uint64_t ub = b.extend_u64(s) & mask;
            if (s && w > 0) {
                uint64_t sbit = uint64_t{1} << (w - 1);
                bool sa = (ua & sbit) != 0, sb = (ub & sbit) != 0;
                if (sa != sb) return sa ? -1 : 1;
            }
            return ua < ub ? -1 : (ua > ub ? 1 : 0);
        }
        uint32_t w = std::max(a.width, b.width);
        bool s = a.is_signed && b.is_signed;
        return cmp_slow(a, b, w, s);
    }

    [[gnu::noinline]] static int cmp_slow(const ConstBits& a, const ConstBits& b, uint32_t w, bool s) {
        ConstBits aa = a.resize_with_ext(w, s, s), bb = b.resize_with_ext(w, s, s);
        if (s && w > 0) {
            bool sa = aa.get_bit(w - 1), sb = bb.get_bit(w - 1);
            if (sa != sb) return sa ? -1 : 1;
        }
        uint32_t nw = num_words(w);
        for (uint32_t i = nw; i-- > 0;) {
            uint64_t aw = aa.get_word(i), bw = bb.get_word(i);
            if (aw != bw) return aw < bw ? -1 : 1;
        }
        return 0;
    }

    uint32_t popcount() const noexcept {
        if (wide_idx == 0) return static_cast<uint32_t>(std::popcount(lo));
        uint32_t cnt = 0;
        for (uint64_t v : (*g_wide_pool)[wide_idx - 1]) cnt += static_cast<uint32_t>(std::popcount(v));
        return cnt;
    }

    std::string to_hex_string() const {
        if (width == 0 || !is_nonzero()) return "0";
        static constexpr char kHex[] = "0123456789abcdef";
        uint32_t nw = num_words(width);
        uint32_t n_nibbles = (width + 3) / 4;
        if (n_nibbles <= 64) {
            char buf[64];
            size_t len = 0;
            bool started = false;
            for (uint32_t ni = n_nibbles; ni-- > 0;) {
                uint32_t bit = ni * 4;
                uint32_t wi = bit >> 6;
                uint32_t nib = wi < nw ? static_cast<uint32_t>((get_word(wi) >> (bit & 63u)) & 0xFu) : 0u;
                if (nib != 0 || started || ni == 0) {
                    buf[len++] = kHex[nib];
                    started = true;
                }
            }
            return std::string(buf, len);
        }
        std::string out;
        out.reserve(n_nibbles);
        bool started = false;
        for (uint32_t ni = n_nibbles; ni-- > 0;) {
            uint32_t bit = ni * 4;
            uint32_t wi = bit >> 6;
            uint32_t nib = wi < nw ? static_cast<uint32_t>((get_word(wi) >> (bit & 63u)) & 0xFu) : 0u;
            if (nib != 0 || started || ni == 0) {
                out.push_back(kHex[nib]);
                started = true;
            }
        }
        return out;
    }

    static ConstBits from_string_bytes(std::string_view sv) {
        uint32_t w = static_cast<uint32_t>(std::max<size_t>(1, sv.size() * 8));
        if (w <= 64) {
            uint64_t acc = 0;
            for (unsigned char b : sv) acc = (acc << 8) | static_cast<uint64_t>(b);
            return from_u64(acc, w, false);
        }
        std::vector<uint64_t> words(num_words(w), 0);
        size_t n = sv.size();
        for (size_t i = 0; i < n; ++i) {
            size_t byte_pos = (n - 1) - i;
            uint32_t bit_pos = static_cast<uint32_t>(byte_pos * 8);
            uint32_t wi = bit_pos >> 6;
            uint32_t sh = bit_pos & 63u;
            if (wi < words.size()) {
                words[wi] |= static_cast<uint64_t>(static_cast<unsigned char>(sv[i])) << sh;
            }
        }
        return from_words(std::move(words), w, false);
    }
};
static_assert(sizeof(ConstBits) == 16 && std::is_trivially_copyable_v<ConstBits>);

struct LocalConstArray {
    uint32_t elem_width = 32;
    bool is_signed = false;
    UhdmNode* elem_struct_ts = nullptr;
    int64_t dim0_left = 0;
    int64_t dim0_right = -1;
    int64_t dim0_lo = 0;
    int64_t dim0_hi = -1;
    std::vector<ArrayDimInfo::Dim> dims;
    std::vector<ConstBits> elems;

    void init_dim0_bounds() noexcept {
        if (dims.size() == 1) {
            dim0_left = dims[0].left;
            dim0_right = dims[0].right;
            dim0_lo = std::min(dims[0].left, dims[0].right);
            dim0_hi = std::max(dims[0].left, dims[0].right);
        }
    }

    [[gnu::always_inline]] std::optional<size_t> linear_index_1d(int64_t idx) const noexcept {
        if (idx < dim0_lo || idx > dim0_hi) return std::nullopt;
        size_t off = static_cast<size_t>(dim0_left <= dim0_right ? (idx - dim0_left) : (dim0_left - idx));
        return off < elems.size() ? std::optional<size_t>(off) : std::nullopt;
    }

    std::optional<size_t> linear_index(std::span<const int64_t> idxs) const noexcept {
        if (idxs.size() != dims.size()) return std::nullopt;
        if (dims.size() == 1) return linear_index_1d(idxs[0]);
        int64_t flat = 0;
        for (size_t i = 0; i < dims.size(); ++i) {
            int64_t l = dims[i].left;
            int64_t r = dims[i].right;
            int64_t d_lo = std::min(l, r);
            int64_t d_hi = std::max(l, r);
            if (idxs[i] < d_lo || idxs[i] > d_hi) return std::nullopt;
            int64_t off = (l <= r) ? (idxs[i] - l) : (l - idxs[i]);
            flat += off * dims[i].stride;
        }
        if (flat < 0 || static_cast<size_t>(flat) >= elems.size()) return std::nullopt;
        return static_cast<size_t>(flat);
    }
};

using InterfaceMethods = std::unordered_map<std::string, UhdmNode*>;
using InterfaceBindings = std::unordered_map<std::string, InterfaceMethods>;

struct ScopeContext {
    InterfaceBindings iface_methods;
    const InterfaceMethods* lookup_iface_methods(const std::string& name) const {
        if (decls.contains(name)) return nullptr;
        if (auto it = iface_methods.find(name); it != iface_methods.end()) return &it->second;
        return parent ? parent->lookup_iface_methods(name) : nullptr;
    }
    UhdmNode* scope_node = nullptr; // module_inst, gen_scope, function, task, etc.
    ScopeContext* parent = nullptr;
    std::string hier_path;
    std::unordered_map<std::string, int64_t, SvHash, std::equal_to<>> params;
    std::unordered_map<std::string, ConstBits, SvHash, std::equal_to<>> wide_params;
    std::unordered_map<std::string, std::string, SvHash, std::equal_to<>> string_params;
    std::unordered_map<std::string, double, SvHash, std::equal_to<>> real_params;
    std::unordered_map<std::string, LocalConstArray, SvHash, std::equal_to<>> const_arrays;
    std::unordered_map<std::string, std::vector<std::pair<int64_t, int64_t>>, SvHash, std::equal_to<>> param_packed_dims;
    std::unordered_map<std::string, UhdmNode*> decls;      // signal/var/net/param/func decls
    std::unordered_map<std::string, TypeInfo> decl_types;  // resolved TypeInfo per decl name
    std::unordered_map<std::string, TypeInfo> typedefs;    // typedef name -> TypeInfo
    std::unordered_map<std::string, EnumConstInfo, SvHash, std::equal_to<>> enums;  // enum literal name -> info
    std::unordered_map<std::string, UhdmNode*> functions;  // function/task name -> UhdmNode*
    std::unordered_map<std::string, const FunctionDeclarationSyntax*> func_decls; // for IEEE 1800 §13.4 const func eval
    std::unordered_map<std::string, UhdmNode*> struct_members; // "struct_ptr_key::member" -> typespec_member
    std::unordered_map<std::string, ArrayDimInfo> array_dims;  // flattened multi-dim unpacked arrays
    std::unordered_set<std::string> checkers;
    std::unordered_map<std::string, std::pair<std::string, std::vector<int64_t>>> iface_arrays;
    std::unordered_set<std::string> gen_arrays; // loop-generate block names (`gblk` in `gblk[i].x`)
    std::unordered_map<std::string, std::string> iface_inst_types; // interface instance name -> interface type
    const std::string* lookup_iface_inst_type(const std::string& name) const {
        if (auto it = iface_inst_types.find(name); it != iface_inst_types.end()) return &it->second;
        return parent ? parent->lookup_iface_inst_type(name) : nullptr;
    }
    bool is_gen_array(const std::string& name) const {
        if (gen_arrays.count(name)) return true;
        return parent ? parent->is_gen_array(name) : false;
    }
    std::unordered_map<std::string, std::unordered_set<std::string>> iface_port_mp_members;
    // Public labels are local to a view. Equal labels on different views
    // need not denote the same backing signal or the same slice.
    std::unordered_map<std::string, std::pair<std::string, bool>> iface_port_views;
    // `defparam inst.P = v;` in this scope: instance name -> (param name -> value expression), IEEE 1800 23.10.1
    std::unordered_map<std::string, std::vector<std::pair<std::string, const ExpressionSyntax*>>> defparams;
    // A type parameter can require an actual interface before behavior lowering.
    // Track the declaration per enclosing instance, never globally by syntax.
    std::unordered_set<const HierarchyInstantiationSyntax*> early_interfaces;
    std::unordered_map<std::string, std::unordered_map<std::string, std::pair<int64_t, std::optional<ConstBits>>>> iface_inst_params;
    const SyntaxNode* default_clocking_event = nullptr;
    const ExpressionSyntax* default_disable_expr = nullptr;

    const SyntaxNode* lookup_default_clocking_event() const noexcept {
        if (default_clocking_event) return default_clocking_event;
        return parent ? parent->lookup_default_clocking_event() : nullptr;
    }

    const ExpressionSyntax* lookup_default_disable_expr() const noexcept {
        if (default_disable_expr) return default_disable_expr;
        return parent ? parent->lookup_default_disable_expr() : nullptr;
    }

    const LocalConstArray* lookup_const_array(std::string_view name) const noexcept {
        if (!const_arrays.empty()) {
            if (auto it = const_arrays.find(name); it != const_arrays.end()) return &it->second;
        }
        return parent ? parent->lookup_const_array(name) : nullptr;
    }

    const std::vector<std::pair<int64_t, int64_t>>* lookup_param_packed_dims(std::string_view name) const noexcept {
        if (!param_packed_dims.empty()) {
            if (auto it = param_packed_dims.find(name); it != param_packed_dims.end()) return &it->second;
        }
        return parent ? parent->lookup_param_packed_dims(name) : nullptr;
    }

    std::optional<int64_t> lookup_param(std::string_view name) const {
        if (auto it = params.find(name); it != params.end()) return it->second;
        if (auto it = enums.find(name); it != enums.end()) return it->second.value;
        return parent ? parent->lookup_param(name) : std::nullopt;
    }

    bool try_lookup_wide_param(std::string_view name, ConstBits& out) const noexcept {
        if (!wide_params.empty()) {
            if (auto it = wide_params.find(name); it != wide_params.end()) { out = it->second; return true; }
        }
        if (!params.empty()) {
            if (auto it = params.find(name); it != params.end()) { out = ConstBits::from_i64(it->second, 32, true); return true; }
        }
        if (!enums.empty()) {
            if (auto it = enums.find(name); it != enums.end()) {
                out = ConstBits::from_i64(it->second.value, static_cast<uint32_t>(std::max<int64_t>(1, it->second.width)), it->second.is_signed);
                return true;
            }
        }
        return parent ? parent->try_lookup_wide_param(name, out) : false;
    }

    std::optional<ConstBits> lookup_wide_param(std::string_view name) const {
        ConstBits v;
        if (try_lookup_wide_param(name, v)) return v;
        return std::nullopt;
    }

    std::optional<double> lookup_real_param(std::string_view name) const {
        if (auto it = real_params.find(name); it != real_params.end()) return it->second;
        if (params.count(name) || string_params.count(name)) return std::nullopt;
        return parent ? parent->lookup_real_param(name) : std::nullopt;
    }

    std::optional<std::string> lookup_string_param(std::string_view name) const {
        if (auto it = string_params.find(name); it != string_params.end()) return it->second;
        return parent ? parent->lookup_string_param(name) : std::nullopt;
    }

    UhdmNode* lookup_decl(const std::string& name) const {
        if (auto it = decls.find(name); it != decls.end()) return it->second;
        return parent ? parent->lookup_decl(name) : nullptr;
    }

    const TypeInfo* lookup_decl_type(const std::string& name) const {
        if (auto it = decl_types.find(name); it != decl_types.end()) return &it->second;
        return parent ? parent->lookup_decl_type(name) : nullptr;
    }

    const TypeInfo* lookup_typedef(const std::string& name) const {
        if (auto it = typedefs.find(name); it != typedefs.end()) return &it->second;
        return parent ? parent->lookup_typedef(name) : nullptr;
    }

    const EnumConstInfo* lookup_enum(const std::string& name) const {
        if (auto it = enums.find(name); it != enums.end()) return &it->second;
        return parent ? parent->lookup_enum(name) : nullptr;
    }

    UhdmNode* lookup_function(const std::string& name) const {
        if (auto it = functions.find(name); it != functions.end()) return it->second;
        return parent ? parent->lookup_function(name) : nullptr;
    }

    const FunctionDeclarationSyntax* lookup_func_decl(const std::string& name) const {
        if (auto it = func_decls.find(name); it != func_decls.end()) return it->second;
        return parent ? parent->lookup_func_decl(name) : nullptr;
    }

    const ArrayDimInfo* lookup_array_dims(const std::string& name) const {
        if (auto it = array_dims.find(name); it != array_dims.end()) return &it->second;
        return parent ? parent->lookup_array_dims(name) : nullptr;
    }

    bool has_checker(const std::string& name) const noexcept {
        if (checkers.find(name) != checkers.end()) return true;
        return parent ? parent->has_checker(name) : false;
    }

    std::optional<std::pair<std::string, std::vector<int64_t>>> lookup_iface_array(const std::string& name) const {
        if (auto it = iface_arrays.find(name); it != iface_arrays.end()) return it->second;
        return parent ? parent->lookup_iface_array(name) : std::nullopt;
    }

    const std::unordered_set<std::string>* lookup_iface_port_mp_members(const std::string& name) const noexcept {
        if (auto it = iface_port_mp_members.find(name); it != iface_port_mp_members.end()) return &it->second;
        return parent ? parent->lookup_iface_port_mp_members(name) : nullptr;
    }

    const std::unordered_map<std::string, std::pair<int64_t, std::optional<ConstBits>>>*
    lookup_iface_inst_params(const std::string& name) const noexcept {
        if (auto it = iface_inst_params.find(name); it != iface_inst_params.end()) return &it->second;
        return parent ? parent->lookup_iface_inst_params(name) : nullptr;
    }
};

struct IfacePortInfo {
    std::string iface_name;
    std::string view;
    bool has_aliases = false;
    std::optional<std::vector<int64_t>> indices;
    struct MemberPort {
        std::optional<int64_t> idx;
        std::string mname; // Name visible through the formal view.
        std::string backing; // Path relative to the concrete interface instance.
        std::optional<int64_t> input_shift; // Slice only at the concrete boundary.
        UhdmNode* port = nullptr;
    };
    std::vector<MemberPort> expanded;
};

struct LogicalPort {
    bool is_interface = false;
    UhdmNode* scalar_port = nullptr;
    std::string iface_port_name;
};

struct ExplicitParamType {
    uint32_t width = 32;
    bool is_signed = false;
    std::vector<std::pair<int64_t, int64_t>> packed_dims;
};

struct ModuleDef {
    const ModuleDeclarationSyntax* syntax = nullptr;
    const text::SourceManager* sm = nullptr;
};

struct PackageDef {
    const ModuleDeclarationSyntax* syntax = nullptr;
    const text::SourceManager* sm = nullptr;
};

struct BindEntry {
    std::string target_module;
    std::string raw_target;
    const HierarchyInstantiationSyntax* instantiation = nullptr;
    const text::SourceManager* sm = nullptr;
};

class ElaboratorImpl {
public:
    ElaboratorImpl(std::span<const SyntaxTree* const> trees, const ElaborationOptions& options)
        : trees_(trees), options_(options) {}

    ElaborationResult run() {
        // 1. Collect all module/package/interface definitions and top-level bind directives.
        for (const auto* tree : trees_) {
            if (!tree) continue;
            const auto& root = tree->root();
            if (root.kind != SyntaxKind::CompilationUnit) continue;
            const auto& cu = static_cast<const CompilationUnitSyntax&>(root);
            const auto* sm = &tree->source_manager();
            for (const auto* member : cu.members) {
                if (member->kind == SyntaxKind::ModuleDeclaration) {
                    const auto* mod = static_cast<const ModuleDeclarationSyntax*>(member);
                    std::string name(mod->header->name.value_text());
                    if (!name.empty()) {
                        if (modules_.find(name) == modules_.end())
                            module_order_.push_back(name);
                        modules_[name] = ModuleDef{mod, sm};
                    }
                } else if (member->kind == SyntaxKind::PackageDeclaration) {
                    const auto* pkg = static_cast<const ModuleDeclarationSyntax*>(member);
                    std::string name(pkg->header->name.value_text());
                    if (!name.empty())
                        packages_[name] = PackageDef{pkg, sm};
                } else if (member->kind == SyntaxKind::InterfaceDeclaration) {
                    const auto* iface = static_cast<const ModuleDeclarationSyntax*>(member);
                    std::string name(iface->header->name.value_text());
                    if (!name.empty())
                        interfaces_[name] = ModuleDef{iface, sm};
                } else if (member->kind == SyntaxKind::ProgramDeclaration) {
                    const auto* prog = static_cast<const ModuleDeclarationSyntax*>(member);
                    std::string name(prog->header->name.value_text());
                    if (!name.empty()) {
                        // A program elaborates like a module (its initial blocks run in the reactive region; modelled as module scheduling).
                        if (modules_.find(name) == modules_.end()) module_order_.push_back(name);
                        modules_[name] = ModuleDef{prog, sm};
                    }
                } else if (member->kind == SyntaxKind::UdpDeclaration) {
                    const auto* udp = static_cast<const UdpDeclarationSyntax*>(member);
                    std::string name(udp->name.value_text());
                    if (!name.empty()) known_non_modules_.insert(std::move(name));
                } else if (member->kind == SyntaxKind::CheckerDeclaration) {
                    const auto* chk = static_cast<const CheckerDeclarationSyntax*>(member);
                    std::string name(chk->name.value_text());
                    if (!name.empty()) known_non_modules_.insert(std::move(name));
                } else if (member->kind == SyntaxKind::LetDeclaration) {
                    const auto* ld = static_cast<const LetDeclarationSyntax*>(member);
                    std::string name(ld->identifier.value_text());
                    if (!name.empty()) top_let_decls_[std::move(name)] = ld;
                } else if (member->kind == SyntaxKind::BindDirective) {
                    collect_bind_directive(static_cast<const BindDirectiveSyntax*>(member), sm);
                }
            }
        }

        // 2. Create root UHDM design object.
        UhdmNode* design = db_.create(UhdmObjectType::Design);
        design_ = design;
        design->set_string("VpiName", "design");
        design->set_bool("VpiElaborated", true);

        // Emit VeloSim capability marker for packed union tag provenance.
        UhdmNode* union_cap = db_.create(UhdmObjectType::VoidTypespec);
        union_cap->set_string("VpiName", "velosim frontend capability: union tags v1");
        union_cap->parent = design;
        design->add_list_ref("Typespecs", union_cap);

        // Collect compilation-unit typedefs, parameters, and $unit functions into root_scope_.
        root_scope_.scope_node = design;
        std::vector<std::pair<const FunctionDeclarationSyntax*, const text::SourceManager*>> cu_funcs;
        for (const auto* tree : trees_) {
            if (!tree) continue;
            const auto& root = tree->root();
            if (root.kind != SyntaxKind::CompilationUnit) continue;
            const auto& cu = static_cast<const CompilationUnitSyntax&>(root);
            const auto* sm = &tree->source_manager();
            for (const auto* member : cu.members) {
                if (member->kind == SyntaxKind::FunctionDeclaration ||
                    member->kind == SyntaxKind::TaskDeclaration) {
                    const auto* fd = static_cast<const FunctionDeclarationSyntax*>(member);
                    std::string fname = fd->prototype ? extract_name_text(fd->prototype->name) : std::string();
                    if (!fname.empty() && fname.find("::") != std::string::npos) {
                        bind_extern_body(fd, fname, root_scope_, sm);
                    } else if (!fname.empty()) {
                        bool is_task = (fd->kind == SyntaxKind::TaskDeclaration);
                        UhdmNode* tf = db_.create(is_task ? UhdmObjectType::Task : UhdmObjectType::Function);
                        tf->parent = design;
                        set_loc(tf, fd, sm);
                        tf->set_string("VpiName", fname);
                        tf->set_string("VpiFullName", fname);
                        design->add_list_ref("Task_funcs", tf);
                        root_scope_.functions[fname] = tf;
                        root_scope_.func_decls[fname] = fd;
                        cu_funcs.emplace_back(fd, sm);
                    }
                } else if (member->kind == SyntaxKind::ForwardTypedefDeclaration) {
                    const auto* ftd = static_cast<const ForwardTypedefDeclarationSyntax*>(member);
                    std::string cname(ftd->name.value_text());
                    if (!cname.empty() && !root_scope_.typedefs.count(cname)) {
                        UhdmNode* cd = db_.create(UhdmObjectType::ClassDefn);
                        cd->parent = design;
                        cd->set_string("VpiName", cname);
                        cd->set_string("VpiFullName", cname);
                        design->add_list_ref("AllClasses", cd);
                        UhdmNode* cts = db_.create(UhdmObjectType::ClassTypespec);
                        cts->parent = cd;
                        cts->set_string("VpiName", cname);
                        cts->set_ref("Class_defn", cd);
                        cd->add_list_ref("Class_typespecs", cts);
                        TypeInfo cti; cti.typespec = cts; cti.width = 64; cti.is_two_state = true; cti.var_kind = UhdmObjectType::ClassVar;
                        root_scope_.typedefs[cname] = cti;
                    }
                } else if (member->kind == SyntaxKind::ClassDeclaration) {
                    elaborate_class_decl(static_cast<const ClassDeclarationSyntax*>(member), root_scope_, design, sm);
                } else if (member->kind == SyntaxKind::TypedefDeclaration) {
                    const auto* td = static_cast<const TypedefDeclarationSyntax*>(member);
                    std::string tname(td->name.value_text());
                    TypeInfo ti = resolve_data_type(td->type, root_scope_, design, sm);
                    for (const auto* d : td->dimensions) ti.typedef_udims.push_back(d);
                    if (ti.typespec) {
                        ti.typespec->set_string("VpiName", tname);
                        design->add_list_ref("Typespecs", ti.typespec);
                    }
                    root_scope_.typedefs[tname] = ti;
                } else if (member->kind == SyntaxKind::ParameterDeclarationStatement) {
                    const auto* pds = static_cast<const ParameterDeclarationStatementSyntax*>(member);
                    if (pds->parameter && pds->parameter->kind == SyntaxKind::ParameterDeclaration) {
                        const auto* pd = static_cast<const ParameterDeclarationSyntax*>(pds->parameter);
                        auto explicit_info = resolve_explicit_param_type(pd->type, root_scope_);
                        std::optional<std::pair<uint32_t, bool>> explicit_ws;
                        if (explicit_info) explicit_ws = {explicit_info->width, explicit_info->is_signed};
                        for (const auto* decl : pd->declarators) {
                            std::string pname(decl->name.value_text());
                            if (explicit_info && explicit_info->packed_dims.size() >= 2)
                                root_scope_.param_packed_dims[pname] = explicit_info->packed_dims;
                            if (auto carr = eval_const_array_param(pd, decl, root_scope_)) {
                                root_scope_.const_arrays[pname] = std::move(*carr);
                                continue;
                            }
                            if (decl->initializer && decl->initializer->expr) {
                                if (auto sv = eval_const_string(decl->initializer->expr, root_scope_)) {
                                    root_scope_.string_params[pname] = *sv;
                                    continue;
                                }
                                if (auto st = eval_const_struct_param(pd->type, decl->initializer->expr, root_scope_)) {
                                    root_scope_.params[pname] = st->first.to_i64();
                                    root_scope_.wide_params[pname] = st->first;
                                    for (const auto& [fname, fb] : st->second) {
                                        std::string fk = pname + "." + fname;
                                        root_scope_.params[fk] = fb.to_i64();
                                        root_scope_.wide_params[fk] = fb;
                                    }
                                    continue;
                                }
                                if (auto bv = eval_const_bits(decl->initializer->expr, root_scope_, nullptr, 0)) {
                                    ConstBits cb = coerce_param_bits(decl->initializer->expr, *bv, explicit_ws);
                                    root_scope_.params[pname] = cb.to_i64();
                                    root_scope_.wide_params[pname] = cb;
                                    continue;
                                }
                            }
                            int64_t val = 0;
                            if (decl->initializer && decl->initializer->expr)
                                if (auto v = eval_const(decl->initializer->expr, root_scope_)) val = *v;
                            root_scope_.params[pname] = val;
                            if (explicit_ws)
                                root_scope_.wide_params[pname] = ConstBits::from_i64(val, explicit_ws->first, explicit_ws->second);
                        }
                    }
                }
            }
        }
        for (const auto& [cu_fd, cu_sm] : cu_funcs) {
            elaborate_function_body(cu_fd, root_scope_, cu_sm);
        }

        // 3. Collect bind directives from all modules and identify portless bind-wrapper modules.
        std::vector<std::string> tops;
        std::vector<std::string> bind_wrappers;
        for (const auto& name : module_order_) {
            const auto& def = modules_[name];
            collect_binds_in_members(def.syntax->members, def.sm);
            if (options_.auto_elaborate_bind_wrappers && is_portless_bind_wrapper(name, def.syntax)) {
                bind_wrappers.push_back(name);
            }
        }

        if (!options_.top_module.empty()) {
            if (modules_.find(options_.top_module) == modules_.end()) {
                add_error("top module '" + options_.top_module + "' not found");
                return ElaborationResult{std::move(db_), std::move(errors_)};
            }
            tops.push_back(options_.top_module);
        } else {
            std::set<std::string> instantiated;
            for (const auto& [name, def] : modules_)
                collect_instantiated_modules(def.syntax->members, instantiated);
            for (const auto& be : bind_entries_) {
                if (be.instantiation)
                    instantiated.insert(std::string(be.instantiation->type.value_text()));
            }
            std::vector<std::string> uninst;
            for (const auto& name : module_order_) {
                if (instantiated.find(name) == instantiated.end() &&
                    std::find(bind_wrappers.begin(), bind_wrappers.end(), name) == bind_wrappers.end())
                    uninst.push_back(name);
            }
            for (const auto& name : uninst) {
                if (!has_required_param(modules_[name].syntax))
                    tops.push_back(name);
            }
            if (tops.empty()) tops = std::move(uninst);
            if (tops.empty() && !module_order_.empty())
                tops.push_back(module_order_.back());
        }

        // 4. Elaborate top module(s).
        for (const auto& top_name : tops) {
            const auto& def = modules_[top_name];
            UhdmNode* top_inst = elaborate_module(def, top_name, top_name, /*is_top=*/true,
                                                  design, options_.param_overrides, {}, 0);
            if (top_inst) {
                design->add_list_ref("TopModules", top_inst);
                design->add_list_ref("AllModules", top_inst);
            }
        }

        // 5. Auto-elaborate portless bind-wrapper modules alongside --top.
        for (const auto& bw_name : bind_wrappers) {
            if (std::find(tops.begin(), tops.end(), bw_name) != tops.end()) continue;
            const auto& def = modules_[bw_name];
            UhdmNode* bw_inst = elaborate_module(def, bw_name, bw_name, /*is_top=*/false,
                                                 design, {}, {}, 0);
            if (bw_inst) {
                design->add_list_ref("AllModules", bw_inst);
            }
        }

        // Check both continuous and procedural direct writes after binding.
        // Reads through the same RefObj remain legal.
        if (!modport_inputs_.empty()) {
            for (auto kind : {UhdmObjectType::Assignment, UhdmObjectType::ContAssign}) {
                for (auto* assignment : db_.get_factory(kind)) {
                    auto* lhs = assignment->get_field_ref("Lhs");
                    if (lhs && lhs->object_type() == UhdmObjectType::RefObj &&
                        modport_inputs_.contains(lhs->get_field_ref("Actual_group"))) {
                        add_error("VFE_MODPORT_INPUT_WRITE " + lhs->file + ":" +
                                  std::to_string(lhs->line_no) + " cannot assign to " + lhs->name());
                    }
                }
            }
        }

        return ElaborationResult{std::move(db_), std::move(errors_)};
    }

    static bool is_portless_module(const ModuleDeclarationSyntax* mod) {
        if (!mod || !mod->header) return false;
        const auto* ports = mod->header->ports;
        if (!ports) return true;
        if (ports->kind == SyntaxKind::AnsiPortList)
            return static_cast<const AnsiPortListSyntax*>(ports)->ports.first_node() == nullptr;
        if (ports->kind == SyntaxKind::NonAnsiPortList)
            return static_cast<const NonAnsiPortListSyntax*>(ports)->ports.first_node() == nullptr;
        return false;
    }

    static bool has_bind_directive(SyntaxList<MemberSyntax> members) {
        for (const auto* m : members) {
            if (!m) continue;
            if (m->kind == SyntaxKind::BindDirective) return true;
            if (m->kind == SyntaxKind::GenerateRegion &&
                has_bind_directive(static_cast<const GenerateRegionSyntax*>(m)->members)) return true;
            if (m->kind == SyntaxKind::GenerateBlock &&
                has_bind_directive(static_cast<const GenerateBlockSyntax*>(m)->members)) return true;
        }
        return false;
    }

    static bool has_hierarchy_inst(SyntaxList<MemberSyntax> members) {
        for (const auto* m : members) {
            if (!m) continue;
            if (m->kind == SyntaxKind::HierarchyInstantiation) return true;
            if (m->kind == SyntaxKind::GenerateRegion &&
                has_hierarchy_inst(static_cast<const GenerateRegionSyntax*>(m)->members)) return true;
            if (m->kind == SyntaxKind::GenerateBlock &&
                has_hierarchy_inst(static_cast<const GenerateBlockSyntax*>(m)->members)) return true;
        }
        return false;
    }

    static bool is_portless_bind_wrapper(const std::string& name, const ModuleDeclarationSyntax* mod) {
        if (!is_portless_module(mod)) return false;
        if (name.ends_with("_bind_fpv") || name.ends_with("_bind")) return true;
        return has_bind_directive(mod->members) && !has_hierarchy_inst(mod->members);
    }

    static bool has_required_param(const ModuleDeclarationSyntax* mod) {
        if (!mod || !mod->header || !mod->header->parameters) return false;
        for (const auto* pnode : mod->header->parameters->declarations) {
            if (!pnode) continue;
            if (pnode->kind == SyntaxKind::ParameterDeclaration) {
                const auto* pd = static_cast<const ParameterDeclarationSyntax*>(pnode);
                if (pd->keyword.kind == TokenKind::LocalParamKeyword) continue;
                for (const auto* d : pd->declarators) {
                    if (d && !d->initializer) return true;
                }
            } else if (pnode->kind == SyntaxKind::TypeParameterDeclaration) {
                const auto* tpd = static_cast<const TypeParameterDeclarationSyntax*>(pnode);
                if (tpd->keyword.kind == TokenKind::LocalParamKeyword) continue;
                for (const auto* d : tpd->declarators) {
                    if (d && !d->assignment) return true;
                }
            }
        }
        return false;
    }

    void collect_bind_directive(const BindDirectiveSyntax* bd, const text::SourceManager* sm) {
        if (!bd || !bd->target || !bd->instantiation) return;
        if (bd->instantiation->kind != SyntaxKind::HierarchyInstantiation) return;
        std::string raw = extract_name_text(bd->target);
        std::string tgt = raw;
        if (auto dot = raw.rfind('.'); dot != std::string::npos) tgt = raw.substr(dot + 1);
        if (tgt.empty()) return;
        bind_entries_.push_back(BindEntry{
            std::move(tgt),
            std::move(raw),
            static_cast<const HierarchyInstantiationSyntax*>(bd->instantiation),
            sm,
        });
    }

    void collect_binds_in_members(SyntaxList<MemberSyntax> members, const text::SourceManager* sm) {
        for (const auto* m : members) {
            if (!m) continue;
            if (m->kind == SyntaxKind::BindDirective)
                collect_bind_directive(static_cast<const BindDirectiveSyntax*>(m), sm);
            else if (m->kind == SyntaxKind::GenerateRegion)
                collect_binds_in_members(static_cast<const GenerateRegionSyntax*>(m)->members, sm);
            else if (m->kind == SyntaxKind::GenerateBlock)
                collect_binds_in_members(static_cast<const GenerateBlockSyntax*>(m)->members, sm);
        }
    }

private:
    static void collect_instantiated_modules(SyntaxList<MemberSyntax> members, std::set<std::string>& out) {
        for (const auto* m : members) {
            if (!m) continue;
            switch (m->kind) {
                case SyntaxKind::HierarchyInstantiation: {
                    const auto* hi = static_cast<const HierarchyInstantiationSyntax*>(m);
                    out.emplace(hi->type.value_text());
                    break;
                }
                case SyntaxKind::GenerateRegion: {
                    const auto* gr = static_cast<const GenerateRegionSyntax*>(m);
                    collect_instantiated_modules(gr->members, out);
                    break;
                }
                case SyntaxKind::GenerateBlock: {
                    const auto* gb = static_cast<const GenerateBlockSyntax*>(m);
                    collect_instantiated_modules(gb->members, out);
                    break;
                }
                case SyntaxKind::LoopGenerate: {
                    const auto* lg = static_cast<const LoopGenerateSyntax*>(m);
                    if (lg->block) {
                        MemberSyntax* arr[1] = {lg->block};
                        collect_instantiated_modules(SyntaxList<MemberSyntax>(arr), out);
                    }
                    break;
                }
                case SyntaxKind::IfGenerate: {
                    const auto* ig = static_cast<const IfGenerateSyntax*>(m);
                    if (ig->block) {
                        MemberSyntax* arr[1] = {ig->block};
                        collect_instantiated_modules(SyntaxList<MemberSyntax>(arr), out);
                    }
                    if (ig->elseClause && ig->elseClause->clause) {
                        auto* ec = static_cast<MemberSyntax*>(ig->elseClause->clause);
                        MemberSyntax* arr[1] = {ec};
                        collect_instantiated_modules(SyntaxList<MemberSyntax>(arr), out);
                    }
                    break;
                }
                case SyntaxKind::CaseGenerate: {
                    const auto* cg = static_cast<const CaseGenerateSyntax*>(m);
                    for (const auto* item : cg->items) {
                        SyntaxNode* clause = nullptr;
                        if (item->kind == SyntaxKind::StandardCaseItem)
                            clause = static_cast<const StandardCaseItemSyntax*>(item)->clause;
                        else if (item->kind == SyntaxKind::DefaultCaseItem)
                            clause = static_cast<const DefaultCaseItemSyntax*>(item)->clause;
                        if (clause) {
                            auto* cm = static_cast<MemberSyntax*>(clause);
                            MemberSyntax* arr[1] = {cm};
                            collect_instantiated_modules(SyntaxList<MemberSyntax>(arr), out);
                        }
                    }
                    break;
                }
                default:
                    break;
            }
        }
    }

    void set_loc(UhdmNode* node, const SyntaxNode* syn, const text::SourceManager* sm) {
        if (!node || !syn || !sm) return;
        if (auto first = first_token_of(*syn)) {
            if (first->location.valid()) {
                node->file = std::string(sm->get_file_name(first->location));
                node->line_no = sm->get_line_number(first->location);
                node->column_no = static_cast<uint16_t>(sm->get_column_number(first->location));
            }
        }
        if (auto last = last_token_of(*syn)) {
            if (last->location.valid()) {
                node->end_line_no = sm->get_line_number(last->location);
                node->end_column_no = static_cast<uint16_t>(
                    sm->get_column_number(last->location) + last->raw_text.size());
            }
        }
    }

    void set_loc(UhdmNode* node, const Token& tok, const text::SourceManager* sm) {
        if (!node || !sm || !tok.location.valid()) return;
        node->file = std::string(sm->get_file_name(tok.location));
        node->line_no = sm->get_line_number(tok.location);
        node->column_no = static_cast<uint16_t>(sm->get_column_number(tok.location));
        node->end_line_no = node->line_no;
        node->end_column_no = static_cast<uint16_t>(node->column_no + tok.raw_text.size());
    }

    static std::optional<int64_t> eval_power(int64_t base, int64_t exp) {
        if (exp == 0) return int64_t{1};
        if (exp < 0) {
            if (base == 1) return int64_t{1};
            if (base == -1) return (exp % 2 == 0) ? int64_t{1} : int64_t{-1};
            return int64_t{0};
        }
        if (exp > 63 && base != 0 && base != 1 && base != -1) return std::nullopt;
        uint64_t result = 1;
        uint64_t b = static_cast<uint64_t>(base);
        uint64_t e = static_cast<uint64_t>(exp);
        while (e > 0) {
            if (e & 1u) result *= b;
            e >>= 1u;
            if (e > 0) b *= b;
        }
        return static_cast<int64_t>(result);
    }

    void attach_attributes(UhdmNode* node, SyntaxList<AttributeInstanceSyntax> attrs,
                           const ScopeContext& scope, const text::SourceManager* sm,
                           bool* saw_full_case = nullptr, bool* saw_parallel_case = nullptr) {
        if (!node || attrs.empty()) return;
        for (const auto* inst : attrs) {
            if (!inst) continue;
            for (const auto* spec : inst->specs) {
                if (!spec) continue;
                std::string aname(spec->name.value_text());
                if (aname.empty()) continue;
                if (saw_full_case && aname == "full_case") *saw_full_case = true;
                if (saw_parallel_case && aname == "parallel_case") *saw_parallel_case = true;
                UhdmNode* attr = db_.create(UhdmObjectType::Attribute);
                attr->parent = node;
                set_loc(attr, spec, sm);
                attr->set_string("VpiName", aname);
                if (spec->value && spec->value->expr) {
                    if (auto v = eval_const(spec->value->expr, scope))
                        attr->set_string("VpiValue", "INT:" + std::to_string(*v));
                    else
                        attr->set_string("VpiValue", SyntaxPrinter{}.print(*spec->value->expr).str());
                }
                node->add_list_ref("Attributes", attr);
            }
        }
    }

    // ------------------------------------------------------------------------
    // Constant expression evaluator
    // ------------------------------------------------------------------------

    static int64_t eval_clog2(int64_t v) noexcept {
        if (v <= 1) return 0;
        return static_cast<int64_t>(std::bit_width(static_cast<uint64_t>(v - 1)));
    }

    static const ExpressionSyntax* unwrap_prop_expr(const PropertyExprSyntax* p) noexcept {
        if (!p) return nullptr;
        if (p->kind == SyntaxKind::SimplePropertyExpr) {
            const auto* seq = static_cast<const SimplePropertyExprSyntax*>(p)->expr;
            if (seq && seq->kind == SyntaxKind::SimpleSequenceExpr)
                return static_cast<const SimpleSequenceExprSyntax*>(seq)->expr;
        }
        return nullptr;
    }

    static std::optional<int64_t> safe_sdiv(int64_t a, int64_t b) noexcept {
        if (b == 0) return std::nullopt;
        if (a == std::numeric_limits<int64_t>::min() && b == -1) return a;
        return a / b;
    }

    static std::optional<int64_t> safe_smod(int64_t a, int64_t b) noexcept {
        if (b == 0) return std::nullopt;
        if (a == std::numeric_limits<int64_t>::min() && b == -1) return int64_t{0};
        return a % b;
    }

    std::optional<int64_t> eval_const(const ExpressionSyntax* expr, const ScopeContext& scope) {
        if (!expr || eval_const_depth_ > 32) return std::nullopt;
        struct DepthGuard {
            int& d;
            DepthGuard(int& v) : d(v) { ++d; }
            ~DepthGuard() { --d; }
        } dg(eval_const_depth_);
        switch (expr->kind) {
            case SyntaxKind::ParenthesizedExpression:
                return eval_const(static_cast<const ParenthesizedExpressionSyntax*>(expr)->expression, scope);
            case SyntaxKind::IntegerLiteralExpression: {
                const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
                if (auto iv = lit->literal.int_value())
                    if (auto u = iv->as_u64()) return static_cast<int64_t>(*u);
                return parse_int_text(lit->literal.raw_text);
            }
            case SyntaxKind::UnbasedUnsizedLiteralExpression: {
                const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
                if (lit->literal.raw_text == "'0") return 0;
                if (lit->literal.raw_text == "'1") return 1;
                return std::nullopt;
            }
            case SyntaxKind::IntegerVectorExpression: {
                const auto* vec = static_cast<const IntegerVectorExpressionSyntax*>(expr);
                return parse_vector_literal_i64(vec);
            }
            case SyntaxKind::IdentifierName: {
                const auto* id = static_cast<const IdentifierNameSyntax*>(expr);
                std::string_view nm = id->identifier.value_text();
                if (auto subst = lookup_let_arg_pop(nm)) {
                    ++let_depth_;
                    auto out = eval_const(static_cast<const ExpressionSyntax*>(subst->first), scope);
                    --let_depth_;
                    restore_let_arg_frames(std::move(subst->second));
                    return out;
                }
                if (const UhdmNode* did = scope.lookup_decl(std::string(nm))) {
                    if (did->object_type() != UhdmObjectType::Parameter)
                        return std::nullopt;
                }
                return scope.lookup_param(nm);
            }
            case SyntaxKind::ElementSelectExpression:
            case SyntaxKind::IdentifierSelectName:
            case SyntaxKind::MemberAccessExpression: {
                if (auto bv = eval_const_bits(expr, scope, nullptr, 0))
                    return bv->to_i64();
                return std::nullopt;
            }
            case SyntaxKind::ScopedName: {
                const auto* sc = static_cast<const ScopedNameSyntax*>(expr);
                if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                    sc->right && sc->right->kind == SyntaxKind::IdentifierSelectName) {
                    if (auto bv = eval_const_bits(expr, scope, nullptr, 0))
                        return bv->to_i64();
                    return std::nullopt;
                }
                if (sc->left && sc->left->kind == SyntaxKind::SystemName &&
                    sc->right && sc->right->kind == SyntaxKind::IdentifierName &&
                    static_cast<const SystemNameSyntax*>(sc->left)->systemIdentifier.value_text() == "$unit") {
                    std::string sym_name(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                    return root_scope_.lookup_param(sym_name);
                }
                if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                    sc->right && sc->right->kind == SyntaxKind::IdentifierName) {
                    std::string pkg_name(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                    std::string sym_name(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                    if (auto it = pkg_params_.find(pkg_name); it != pkg_params_.end()) {
                        if (auto pit = it->second.find(sym_name); pit != it->second.end())
                            return pit->second;
                    }
                    if (auto it = packages_.find(pkg_name); it != packages_.end()) {
                        ScopeContext tmp;
                        import_package_into(pkg_name, "*", tmp);
                        return tmp.lookup_param(sym_name);
                    }
                }
                return std::nullopt;
            }
            case SyntaxKind::UnaryPlusExpression:
                return eval_const(static_cast<const PrefixUnaryExpressionSyntax*>(expr)->operand, scope);
            case SyntaxKind::UnaryMinusExpression:
                if (auto v = eval_const(static_cast<const PrefixUnaryExpressionSyntax*>(expr)->operand, scope))
                    return static_cast<int64_t>(uint64_t{0} - static_cast<uint64_t>(*v));
                return std::nullopt;
            case SyntaxKind::UnaryLogicalNotExpression:
                if (auto v = eval_const(static_cast<const PrefixUnaryExpressionSyntax*>(expr)->operand, scope))
                    return *v == 0 ? 1 : 0;
                return std::nullopt;
            case SyntaxKind::UnaryBitwiseNotExpression:
                if (auto v = eval_const(static_cast<const PrefixUnaryExpressionSyntax*>(expr)->operand, scope))
                    return ~*v;
                return std::nullopt;
            case SyntaxKind::EqualityExpression:
            case SyntaxKind::InequalityExpression:
            case SyntaxKind::CaseEqualityExpression:
            case SyntaxKind::CaseInequalityExpression: {
                const auto* bin = static_cast<const BinaryExpressionSyntax*>(expr);
                if (auto ls = eval_const_string(bin->left, scope)) {
                    if (auto rs = eval_const_string(bin->right, scope)) {
                        bool eq = (*ls == *rs);
                        bool is_eq = (expr->kind == SyntaxKind::EqualityExpression || expr->kind == SyntaxKind::CaseEqualityExpression);
                        return (is_eq ? eq : !eq) ? 1 : 0;
                    }
                }
                auto l = eval_const(bin->left, scope);
                auto r = eval_const(bin->right, scope);
                if (!l || !r) return std::nullopt;
                bool eq = (*l == *r);
                bool is_eq = (expr->kind == SyntaxKind::EqualityExpression || expr->kind == SyntaxKind::CaseEqualityExpression);
                return (is_eq ? eq : !eq) ? 1 : 0;
            }
            case SyntaxKind::LogicalAndExpression:
            case SyntaxKind::LogicalOrExpression: {
                const auto* bin = static_cast<const BinaryExpressionSyntax*>(expr);
                auto l = eval_const(bin->left, scope);
                if (!l) return std::nullopt;
                if (expr->kind == SyntaxKind::LogicalAndExpression && *l == 0) return int64_t{0};
                if (expr->kind == SyntaxKind::LogicalOrExpression && *l != 0) return int64_t{1};
                auto r = eval_const(bin->right, scope);
                if (!r) return std::nullopt;
                return *r != 0 ? int64_t{1} : int64_t{0};
            }
            case SyntaxKind::LogicalImplicationExpression:
            case SyntaxKind::LogicalEquivalenceExpression:
            case SyntaxKind::AddExpression:
            case SyntaxKind::SubtractExpression:
            case SyntaxKind::MultiplyExpression:
            case SyntaxKind::DivideExpression:
            case SyntaxKind::ModExpression:
            case SyntaxKind::PowerExpression:
            case SyntaxKind::BinaryAndExpression:
            case SyntaxKind::BinaryOrExpression:
            case SyntaxKind::BinaryXorExpression:
            case SyntaxKind::BinaryXnorExpression:
            case SyntaxKind::LessThanExpression:
            case SyntaxKind::LessThanEqualExpression:
            case SyntaxKind::GreaterThanExpression:
            case SyntaxKind::GreaterThanEqualExpression:
            case SyntaxKind::LogicalShiftLeftExpression:
            case SyntaxKind::LogicalShiftRightExpression:
            case SyntaxKind::ArithmeticShiftLeftExpression:
            case SyntaxKind::ArithmeticShiftRightExpression: {
                const auto* bin = static_cast<const BinaryExpressionSyntax*>(expr);
                auto l = eval_const(bin->left, scope);
                auto r = eval_const(bin->right, scope);
                if (!l || !r) return std::nullopt;
                switch (expr->kind) {
                    case SyntaxKind::LogicalImplicationExpression: return (*l == 0 || *r != 0) ? 1 : 0;
                    case SyntaxKind::LogicalEquivalenceExpression: return ((*l != 0) == (*r != 0)) ? 1 : 0;
                    case SyntaxKind::AddExpression: return static_cast<int64_t>(static_cast<uint64_t>(*l) + static_cast<uint64_t>(*r));
                    case SyntaxKind::SubtractExpression: return static_cast<int64_t>(static_cast<uint64_t>(*l) - static_cast<uint64_t>(*r));
                    case SyntaxKind::MultiplyExpression: return static_cast<int64_t>(static_cast<uint64_t>(*l) * static_cast<uint64_t>(*r));
                    case SyntaxKind::DivideExpression: return safe_sdiv(*l, *r);
                    case SyntaxKind::ModExpression: return safe_smod(*l, *r);
                    case SyntaxKind::PowerExpression: {
                        return eval_power(*l, *r);
                    }
                    case SyntaxKind::BinaryAndExpression: return *l & *r;
                    case SyntaxKind::BinaryOrExpression: return *l | *r;
                    case SyntaxKind::BinaryXorExpression: return *l ^ *r;
                    case SyntaxKind::BinaryXnorExpression: return ~(*l ^ *r);
                    case SyntaxKind::LessThanExpression: return *l < *r ? 1 : 0;
                    case SyntaxKind::LessThanEqualExpression: return *l <= *r ? 1 : 0;
                    case SyntaxKind::GreaterThanExpression: return *l > *r ? 1 : 0;
                    case SyntaxKind::GreaterThanEqualExpression: return *l >= *r ? 1 : 0;
                    case SyntaxKind::LogicalShiftLeftExpression:
                    case SyntaxKind::ArithmeticShiftLeftExpression:
                        return (*r >= 0 && *r < 64) ? std::optional<int64_t>(static_cast<int64_t>(static_cast<uint64_t>(*l) << *r)) : std::nullopt;
                    case SyntaxKind::LogicalShiftRightExpression:
                        return (*r >= 0 && *r < 64) ? std::optional<int64_t>(static_cast<int64_t>(static_cast<uint64_t>(*l) >> *r)) : std::nullopt;
                    case SyntaxKind::ArithmeticShiftRightExpression:
                        return (*r >= 0 && *r < 64) ? std::optional<int64_t>(*l >> *r) : std::nullopt;
                    default: break;
                }
                return std::nullopt;
            }
            case SyntaxKind::ConditionalExpression: {
                const auto* cond = static_cast<const ConditionalExpressionSyntax*>(expr);
                auto* c0 = cond->predicate ? cond->predicate->conditions.first_node() : nullptr;
                if (!c0) return std::nullopt;
                auto c = eval_const(c0->expr, scope);
                if (!c) return std::nullopt;
                return *c != 0 ? eval_const(cond->left, scope) : eval_const(cond->right, scope);
            }
            case SyntaxKind::CastExpression:
                return eval_const(static_cast<const CastExpressionSyntax*>(expr)->right
                                      ? static_cast<const CastExpressionSyntax*>(expr)->right->expression
                                      : nullptr, scope);
            case SyntaxKind::SignedCastExpression:
                return eval_const(static_cast<const SignedCastExpressionSyntax*>(expr)->inner
                                      ? static_cast<const SignedCastExpressionSyntax*>(expr)->inner->expression
                                      : nullptr, scope);
            case SyntaxKind::InvocationExpression: {
                const auto* inv = static_cast<const InvocationExpressionSyntax*>(expr);
                std::string fn;
                if (inv->left && inv->left->kind == SyntaxKind::SystemName)
                    fn = std::string(static_cast<const SystemNameSyntax*>(inv->left)->systemIdentifier.value_text());
                else if (inv->left && inv->left->kind == SyntaxKind::IdentifierName)
                    fn = std::string(static_cast<const IdentifierNameSyntax*>(inv->left)->identifier.value_text());
                else if (inv->left && inv->left->kind == SyntaxKind::ScopedName) {
                    const auto* sc = static_cast<const ScopedNameSyntax*>(inv->left);
                    if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                        sc->right && sc->right->kind == SyntaxKind::IdentifierName) {
                        std::string pkg_name(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                        std::string fn_name(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                        ScopeContext tmp;
                        import_package_into(pkg_name, "*", tmp);
                        if (const auto* fdecl = tmp.lookup_func_decl(fn_name)) {
                            std::vector<int64_t> args;
                            if (inv->arguments) {
                                for (const auto* a : inv->arguments->parameters) {
                                    if (a->kind == SyntaxKind::OrderedArgument) {
                                        auto v = eval_const(unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr), scope);
                                        if (!v) return std::nullopt;
                                        args.push_back(*v);
                                    }
                                }
                            }
                            return eval_const_func(fdecl, args, tmp, 0);
                        }
                    }
                }
                auto* arg0 = inv->arguments ? inv->arguments->parameters.first_node() : nullptr;
                const ExpressionSyntax* inner0 = (arg0 && arg0->kind == SyntaxKind::OrderedArgument)
                    ? unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(arg0)->expr)
                    : nullptr;
                if (fn == "$clog2" && inner0) {
                    if (auto v = eval_const(inner0, scope))
                        return eval_clog2(*v);
                } else if (fn == "$bits" && inner0) {
                    if (auto bw = eval_bits_of_expr(inner0, scope))
                        return bw;
                } else if ((fn == "$left" || fn == "$right" || fn == "$high" || fn == "$low" ||
                            fn == "$size" || fn == "$increment" || fn == "$dimensions" ||
                            fn == "$unpacked_dimensions") && inner0) {
                    if (inner0->kind == SyntaxKind::IdentifierName) {
                        std::string nm(static_cast<const IdentifierNameSyntax*>(inner0)->identifier.value_text());
                        int64_t dim_idx = 1;
                        if (inv->arguments) {
                            int arg_i = 0;
                            for (const auto* a : inv->arguments->parameters) {
                                if (arg_i++ == 1 && a && a->kind == SyntaxKind::OrderedArgument) {
                                    if (auto dv = eval_const(unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr), scope);
                                        dv && *dv >= 1)
                                        dim_idx = *dv;
                                    break;
                                }
                            }
                        }
                        // Dynamic extents are runtime values, but the rank
                        // is known from the nested declaration nodes.
                        if (auto* axis = scope.lookup_decl(nm); axis &&
                            axis->object_type() == UhdmObjectType::ArrayVar &&
                            (axis->get_field_int("VpiArrayType") == UhdmVpi::VpiDynamicArray ||
                             axis->get_field_int("VpiArrayType") == UhdmVpi::VpiQueueArray)) {
                            if (fn != "$dimensions" && fn != "$unpacked_dimensions") return std::nullopt;
                            int64_t rank = 0;
                            while (axis->object_type() == UhdmObjectType::ArrayVar) {
                                ++rank;
                                auto children = axis->get_field_list("Variables");
                                if (children.size() != 1) return std::nullopt;
                                axis = children.front();
                            }
                            if (fn == "$dimensions") {
                                const auto* type = scope.lookup_decl_type(nm);
                                if (!type) return std::nullopt;
                                rank += type->packed_dims.empty() ? (type->width > 1 || type->has_explicit_range ? 1 : 0)
                                                                 : static_cast<int64_t>(type->packed_dims.size());
                            }
                            return rank;
                        }
                        if (const auto* adi = scope.lookup_array_dims(nm)) {
                            if (fn == "$unpacked_dimensions") return static_cast<int64_t>(adi->dims.size());
                            if (fn == "$dimensions") {
                                int64_t pcnt = 0;
                                if (auto* dt = scope.lookup_decl_type(nm))
                                    pcnt = dt->packed_dims.size() >= 2 ? static_cast<int64_t>(dt->packed_dims.size()) : (dt->width > 1 || dt->has_explicit_range ? 1 : 0);
                                return static_cast<int64_t>(adi->dims.size()) + pcnt;
                            }
                            if (dim_idx >= 1 && static_cast<size_t>(dim_idx) <= adi->dims.size()) {
                                const auto& d = adi->dims[static_cast<size_t>(dim_idx - 1)];
                                if (fn == "$left") return d.left;
                                if (fn == "$right") return d.right;
                                if (fn == "$high") return std::max(d.left, d.right);
                                if (fn == "$low") return std::min(d.left, d.right);
                                if (fn == "$size") return d.length;
                                if (fn == "$increment") return d.left >= d.right ? 1 : -1;
                            }
                        }
                        if (const auto* carr = scope.lookup_const_array(nm)) {
                            if (fn == "$unpacked_dimensions") return static_cast<int64_t>(carr->dims.size());
                            if (fn == "$dimensions") return static_cast<int64_t>(carr->dims.size()) + (carr->elem_width > 1 ? 1 : 0);
                            if (dim_idx >= 1 && static_cast<size_t>(dim_idx) <= carr->dims.size()) {
                                const auto& d = carr->dims[static_cast<size_t>(dim_idx - 1)];
                                if (fn == "$left") return d.left;
                                if (fn == "$right") return d.right;
                                if (fn == "$high") return std::max(d.left, d.right);
                                if (fn == "$low") return std::min(d.left, d.right);
                                if (fn == "$size") return d.length;
                                if (fn == "$increment") return d.left >= d.right ? 1 : -1;
                            }
                        }
                        if (const auto* pdims = scope.lookup_param_packed_dims(nm); pdims && !pdims->empty()) {
                            if (fn == "$unpacked_dimensions") return 0;
                            if (fn == "$dimensions") return static_cast<int64_t>(pdims->size());
                            if (dim_idx >= 1 && static_cast<size_t>(dim_idx) <= pdims->size()) {
                                auto [l, r] = (*pdims)[static_cast<size_t>(dim_idx - 1)];
                                if (fn == "$left") return l;
                                if (fn == "$right") return r;
                                if (fn == "$high") return std::max(l, r);
                                if (fn == "$low") return std::min(l, r);
                                if (fn == "$size") return std::abs(l - r) + 1;
                                if (fn == "$increment") return l >= r ? 1 : -1;
                            }
                        }
                        const TypeInfo* ti = scope.lookup_decl_type(nm);
                        if (!ti) ti = scope.lookup_typedef(nm);
                        if (ti) {
                            if (fn == "$unpacked_dimensions") return 0;
                            if (fn == "$dimensions") {
                                if (ti->packed_dims.size() >= 2) return static_cast<int64_t>(ti->packed_dims.size());
                                return (ti->width > 1 || ti->has_explicit_range) ? 1 : 0;
                            }
                            int64_t l = ti->has_explicit_range ? ti->left : std::max<int64_t>(0, ti->width - 1);
                            int64_t r = ti->has_explicit_range ? ti->right : 0;
                            if (ti->packed_dims.size() >= 2 && dim_idx >= 1 && static_cast<size_t>(dim_idx) <= ti->packed_dims.size()) {
                                l = ti->packed_dims[static_cast<size_t>(dim_idx - 1)].first;
                                r = ti->packed_dims[static_cast<size_t>(dim_idx - 1)].second;
                            }
                            if (fn == "$left") return l;
                            if (fn == "$right") return r;
                            if (fn == "$high") return std::max(l, r);
                            if (fn == "$low") return std::min(l, r);
                            if (fn == "$size") return std::abs(l - r) + 1;
                            if (fn == "$increment") return l >= r ? 1 : -1;
                        }
                        if (auto wb = scope.lookup_wide_param(nm)) {
                            int64_t w = std::max<int64_t>(1, wb->width);
                            if (fn == "$unpacked_dimensions") return 0;
                            if (fn == "$dimensions") return w > 1 ? 1 : 0;
                            if (fn == "$left" || fn == "$high") return w - 1;
                            if (fn == "$right" || fn == "$low") return 0;
                            if (fn == "$size") return w;
                            if (fn == "$increment") return 1;
                        }
                    }
                } else if ((fn == "$signed" || fn == "$unsigned") && inner0) {
                    return eval_const(inner0, scope);
                } else if (fn == "$countones" && inner0) {
                    if (auto v = eval_const(inner0, scope))
                        return static_cast<int64_t>(std::popcount(static_cast<uint64_t>(*v)));
                } else if (fn == "$onehot" && inner0) {
                    if (auto v = eval_const(inner0, scope))
                        return std::popcount(static_cast<uint64_t>(*v)) == 1 ? 1 : 0;
                } else if (fn == "$onehot0" && inner0) {
                    if (auto v = eval_const(inner0, scope))
                        return std::popcount(static_cast<uint64_t>(*v)) <= 1 ? 1 : 0;
                } else if (!fn.empty() && fn[0] != '$') {
                    if (const auto* fdecl = scope.lookup_func_decl(fn)) {
                        std::vector<int64_t> args;
                        if (inv->arguments) {
                            for (const auto* a : inv->arguments->parameters) {
                                if (a->kind == SyntaxKind::OrderedArgument) {
                                    auto v = eval_const(unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr), scope);
                                    if (!v) return std::nullopt;
                                    args.push_back(*v);
                                } else {
                                    return std::nullopt;
                                }
                            }
                        }
                        return eval_const_func(fdecl, args, scope, 0);
                    }
                }
                return std::nullopt;
            }
            default:
                return std::nullopt;
        }
    }

    static bool is_data_type_kind(SyntaxKind k) noexcept {
        switch (k) {
            case SyntaxKind::ImplicitType:
            case SyntaxKind::LogicType:
            case SyntaxKind::RegType:
            case SyntaxKind::BitType:
            case SyntaxKind::ByteType:
            case SyntaxKind::ShortIntType:
            case SyntaxKind::IntType:
            case SyntaxKind::LongIntType:
            case SyntaxKind::IntegerType:
            case SyntaxKind::TimeType:
            case SyntaxKind::StructType:
            case SyntaxKind::UnionType:
            case SyntaxKind::EnumType:
            case SyntaxKind::NamedType:
            case SyntaxKind::RealType:
            case SyntaxKind::ShortRealType:
            case SyntaxKind::RealTimeType:
                return true;
            default:
                return false;
        }
    }

    // $bits inspects the declared handle type even when its value is null.
    // Walk derived-to-base so a hidden property wins. Do not use a generic
    // class's default layout for a potentially specialized handle.
    std::optional<int64_t> class_property_bits(const TypeInfo& handle, const std::string& receiver,
                                               const std::string& member, const ScopeContext& scope) {
        auto* decl = scope.lookup_decl(receiver);
        const auto reject = [&](const char* reason) -> std::optional<int64_t> {
            // Constant folding may visit the same query through several paths.
            std::string msg = "VFE_CLASS_BITS ";
            if (decl) msg += decl->file + ":" + std::to_string(decl->line_no) + ":" +
                             std::to_string(decl->column_no) + " handle declaration ";
            msg += receiver + "." + member + " " + reason;
            if (std::find(errors_.begin(), errors_.end(), msg) == errors_.end()) add_error(msg);
            return std::nullopt;
        };
        auto* ts = unwrap_ref_typespec(handle.typespec);
        std::unordered_set<UhdmNode*> seen;
        while (ts) {
            auto* def = ts->get_field_ref("Class_defn");
            if (!def || !seen.insert(def).second) break;
            if (parameterized_classes_.contains(def)) return reject("requires specialized class layout");
            for (auto* var : def->many(UhdmVpi::VpiVariables)) {
                if (!var || var->name() != member) continue;
                switch (var->object_type()) {
                    case UhdmObjectType::LogicVar: case UhdmObjectType::BitVar:
                    case UhdmObjectType::ByteVar: case UhdmObjectType::ShortIntVar:
                    case UhdmObjectType::IntVar: case UhdmObjectType::LongIntVar:
                    case UhdmObjectType::IntegerVar: case UhdmObjectType::TimeVar:
                        if (auto width = var->get_field_int("VpiSize"); width > 0) return width;
                        break;
                    default: break;
                }
                return reject("requires fixed integral property");
            }
            auto* ext = def->get_field_ref("Extends");
            ts = ext ? unwrap_ref_typespec(ext->get_field_ref("Class_typespec")) : nullptr;
        }
        return reject("unresolved property");
    }

    std::optional<int64_t> eval_bits_of_expr(const ExpressionSyntax* expr, const ScopeContext& scope) {
        if (!expr) return std::nullopt;
        if (expr->kind == SyntaxKind::IdentifierName) {
            std::string nm(static_cast<const IdentifierNameSyntax*>(expr)->identifier.value_text());
            if (auto* ad = scope.lookup_array_dims(nm)) {
                int64_t elem_w = 1;
                if (auto* dt = scope.lookup_decl_type(nm)) elem_w = dt->width;
                return elem_w * ad->total_depth;
            }
            if (auto* carr = scope.lookup_const_array(nm)) {
                return static_cast<int64_t>(carr->elem_width) * static_cast<int64_t>(carr->elems.size());
            }
            if (auto* dt = scope.lookup_decl_type(nm)) return dt->width;
            if (auto* td = scope.lookup_typedef(nm)) return td->width;
            if (auto wb = scope.lookup_wide_param(nm)) return static_cast<int64_t>(wb->width);
            if (scope.lookup_param(nm)) return int64_t{32};
            return std::nullopt;
        }
        if (expr->kind == SyntaxKind::ScopedName) {
            const auto* sc = static_cast<const ScopedNameSyntax*>(expr);
            if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                sc->right && sc->right->kind == SyntaxKind::IdentifierName) {
                std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                std::string tn(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                ScopeContext tmp;
                import_package_into(pn, "*", tmp);
                if (auto* td = tmp.lookup_typedef(tn)) return td->width;
                if (auto* ca = tmp.lookup_const_array(tn))
                    return static_cast<int64_t>(ca->elem_width) * static_cast<int64_t>(ca->elems.size());
                if (auto wb = tmp.lookup_wide_param(tn)) return static_cast<int64_t>(wb->width);
                if (tmp.lookup_param(tn)) return int64_t{32};
            }
            ConstBits sb;
            if (try_eval_const_bits(expr, scope, nullptr, 0, sb))
                return static_cast<int64_t>(sb.width);
            return std::nullopt;
        }
        if (is_data_type_kind(expr->kind)) {
            ScopeContext tmp = scope;
            TypeInfo ti = resolve_data_type(static_cast<const DataTypeSyntax*>(expr), tmp, nullptr, nullptr);
            return ti.width;
        }
        if (expr->kind == SyntaxKind::ParenthesizedExpression) {
            return eval_bits_of_expr(static_cast<const ParenthesizedExpressionSyntax*>(expr)->expression, scope);
        }
        if (expr->kind == SyntaxKind::CastExpression) {
            const auto* ce = static_cast<const CastExpressionSyntax*>(expr);
            if (auto w = eval_const(ce->left, scope); w && *w > 0) return w;
            return eval_bits_of_expr(ce->left, scope);
        }
        if (expr->kind == SyntaxKind::MemberAccessExpression) {
            std::vector<std::string> parts;
            if (collect_dotted_parts_eval(expr, scope, parts) && parts.size() >= 2) {
                std::string dotted = join_dotted(parts);
                if (const auto* dt = scope.lookup_decl_type(dotted)) return dt->width;
                if (parts.size() == 2) {
                    if (const auto* handle = scope.lookup_decl_type(parts.front());
                        handle && handle->var_kind == UhdmObjectType::ClassVar)
                        return class_property_bits(*handle, parts.front(), parts.back(), scope);
                }
                if (auto wb = scope.lookup_wide_param(dotted)) return static_cast<int64_t>(wb->width);
            }
            const auto* ma = static_cast<const MemberAccessExpressionSyntax*>(expr);
            if (UhdmNode* ts = resolve_expr_struct_typespec(ma->left, scope)) {
                if (auto rng = find_struct_member_range(ts, ma->name.value_text())) {
                    auto [hi, lo, _mts] = *rng;
                    return static_cast<int64_t>(hi - lo + 1);
                }
            }
            return std::nullopt;
        }
        ConstBits cb;
        if (try_eval_const_bits(expr, scope, nullptr, 0, cb))
            return static_cast<int64_t>(cb.width);
        return std::nullopt;
    }

    // IEEE 1800 6.12: constant real expressions (real literals, real parameters, + - * / **, unary +/-, ?:).
    // Returns a value only when the expression is real-typed (contains a real literal or real parameter);
    // purely integral expressions are left to eval_const / eval_const_bits.
    std::optional<double> eval_const_real(const ExpressionSyntax* expr, const ScopeContext& scope, bool need_real = true) {
        if (!expr) return std::nullopt;
        switch (expr->kind) {
            case SyntaxKind::ParenthesizedExpression:
                return eval_const_real(static_cast<const ParenthesizedExpressionSyntax*>(expr)->expression, scope, need_real);
            case SyntaxKind::RealLiteralExpression: {
                const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
                return lit->literal.real_value().value_or(0.0);
            }
            case SyntaxKind::IdentifierName: {
                std::string_view nm = static_cast<const IdentifierNameSyntax*>(expr)->identifier.value_text();
                if (auto r = scope.lookup_real_param(nm)) return r;
                if (need_real) return std::nullopt;
                if (auto v = eval_const(expr, scope)) return static_cast<double>(*v);
                return std::nullopt;
            }
            case SyntaxKind::UnaryPlusExpression:
                return eval_const_real(static_cast<const PrefixUnaryExpressionSyntax*>(expr)->operand, scope, need_real);
            case SyntaxKind::UnaryMinusExpression:
                if (auto v = eval_const_real(static_cast<const PrefixUnaryExpressionSyntax*>(expr)->operand, scope, need_real)) return -*v;
                return std::nullopt;
            case SyntaxKind::AddExpression:
            case SyntaxKind::SubtractExpression:
            case SyntaxKind::MultiplyExpression:
            case SyntaxKind::DivideExpression:
            case SyntaxKind::PowerExpression: {
                const auto* bin = static_cast<const BinaryExpressionSyntax*>(expr);
                const bool lr = static_cast<bool>(eval_const_real(bin->left, scope, true));
                const bool rr = static_cast<bool>(eval_const_real(bin->right, scope, true));
                if (need_real && !lr && !rr) return std::nullopt;
                auto a = eval_const_real(bin->left, scope, false);
                auto b = eval_const_real(bin->right, scope, false);
                if (!a || !b) return std::nullopt;
                switch (expr->kind) {
                    case SyntaxKind::AddExpression: return *a + *b;
                    case SyntaxKind::SubtractExpression: return *a - *b;
                    case SyntaxKind::MultiplyExpression: return *a * *b;
                    case SyntaxKind::DivideExpression: return *a / *b;
                    default: return std::pow(*a, *b);
                }
            }
            case SyntaxKind::CastExpression: {
                // real'(x) / shortreal'(x): convert x by value
                const auto* ce = static_cast<const CastExpressionSyntax*>(expr);
                if (ce->left && (ce->left->kind == SyntaxKind::RealType || ce->left->kind == SyntaxKind::ShortRealType ||
                                 ce->left->kind == SyntaxKind::RealTimeType) && ce->right)
                    return eval_const_real(ce->right->expression, scope, false);
                return std::nullopt;
            }
            case SyntaxKind::InvocationExpression: {
                // IEEE 1800 20.8.2 real math functions on constant arguments
                const auto* inv = static_cast<const InvocationExpressionSyntax*>(expr);
                if (!inv->left || inv->left->kind != SyntaxKind::SystemName || !inv->arguments) return std::nullopt;
                const std::string fn(static_cast<const SystemNameSyntax*>(inv->left)->systemIdentifier.value_text());
                std::vector<double> av;
                for (const auto* a : inv->arguments->parameters) {
                    if (a->kind != SyntaxKind::OrderedArgument) return std::nullopt;
                    auto v = eval_const_real(unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr), scope, false);
                    if (!v) return std::nullopt;
                    av.push_back(*v);
                }
                auto f1 = [&](double (*g)(double)) -> std::optional<double> { if (av.size() != 1) return std::nullopt; return g(av[0]); };
                auto f2 = [&](double (*g)(double, double)) -> std::optional<double> { if (av.size() != 2) return std::nullopt; return g(av[0], av[1]); };
                if (fn == "$itor") return av.size() == 1 ? std::optional<double>(av[0]) : std::nullopt;
                if (fn == "$ceil") return f1(static_cast<double (*)(double)>(std::ceil));
                if (fn == "$floor") return f1(static_cast<double (*)(double)>(std::floor));
                if (fn == "$sqrt") return f1(static_cast<double (*)(double)>(std::sqrt));
                if (fn == "$ln") return f1(static_cast<double (*)(double)>(std::log));
                if (fn == "$log10") return f1(static_cast<double (*)(double)>(std::log10));
                if (fn == "$exp") return f1(static_cast<double (*)(double)>(std::exp));
                if (fn == "$sin") return f1(static_cast<double (*)(double)>(std::sin));
                if (fn == "$cos") return f1(static_cast<double (*)(double)>(std::cos));
                if (fn == "$tan") return f1(static_cast<double (*)(double)>(std::tan));
                if (fn == "$asin") return f1(static_cast<double (*)(double)>(std::asin));
                if (fn == "$acos") return f1(static_cast<double (*)(double)>(std::acos));
                if (fn == "$atan") return f1(static_cast<double (*)(double)>(std::atan));
                if (fn == "$sinh") return f1(static_cast<double (*)(double)>(std::sinh));
                if (fn == "$cosh") return f1(static_cast<double (*)(double)>(std::cosh));
                if (fn == "$tanh") return f1(static_cast<double (*)(double)>(std::tanh));
                if (fn == "$asinh") return f1(static_cast<double (*)(double)>(std::asinh));
                if (fn == "$acosh") return f1(static_cast<double (*)(double)>(std::acosh));
                if (fn == "$atanh") return f1(static_cast<double (*)(double)>(std::atanh));
                if (fn == "$pow") return f2(static_cast<double (*)(double, double)>(std::pow));
                if (fn == "$atan2") return f2(static_cast<double (*)(double, double)>(std::atan2));
                if (fn == "$hypot") return f2(static_cast<double (*)(double, double)>(std::hypot));
                return std::nullopt;
            }            case SyntaxKind::ConditionalExpression: {
                const auto* ce = static_cast<const ConditionalExpressionSyntax*>(expr);
                if (ce->predicate && ce->predicate->conditions.size() == 1) {
                    auto c = eval_const(ce->predicate->conditions.first_node()->expr, scope);
                    if (!c) return std::nullopt;
                    return eval_const_real(*c ? ce->left : ce->right, scope, need_real);
                }
                return std::nullopt;
            }
            default:
                if (need_real) return std::nullopt;
                if (auto v = eval_const(expr, scope)) return static_cast<double>(*v);
                return std::nullopt;
        }
    }

    // `parameter real R = <real const>` (or an untyped parameter with a real initializer): emits a Parameter whose
    // value is the REAL constant (IEEE 754 bits are produced by the back end).
    void emit_real_parameter(ScopeContext& scope, UhdmNode* owner, const DeclaratorSyntax* decl, const std::string& pname,
                             double v, bool is_local, bool overridden, const text::SourceManager* sm) {
        scope.real_params[pname] = v;
        scope.params[pname] = static_cast<int64_t>(std::llround(v));
        char buf[64];
        std::snprintf(buf, sizeof buf, "%.17g", v);
        UhdmNode* p = db_.create(UhdmObjectType::Parameter);
        p->parent = owner;
        set_loc(p, decl, sm);
        p->set_string("VpiName", pname);
        p->set_string("VpiFullName", scope.hier_path + "." + pname);
        p->set_bool("VpiLocalParam", is_local);
        p->set_bool("VpiSigned", true);
        p->set_int("VpiSize", 64);
        p->set_string("VpiValue", std::string("REAL:") + buf);
        UhdmNode* rhs = db_.create(UhdmObjectType::Constant);
        rhs->parent = p;
        rhs->set_int("VpiConstType", UhdmVpi::VpiRealConst);
        rhs->set_int("VpiSize", 64);
        rhs->set_string("VpiValue", std::string("REAL:") + buf);
        rhs->set_string("VpiDecompile", buf);
        p->set_ref("Expr", rhs);
        UhdmNode* pa = db_.create(UhdmObjectType::ParamAssign);
        pa->parent = owner;
        set_loc(pa, decl, sm);
        pa->set_bool("VpiOverriden", overridden);
        pa->set_ref("Lhs", p);
        pa->set_ref("Rhs", rhs);
        owner->add_list_ref("Param_assigns", pa);
        owner->add_list_ref("Parameters", p);
        scope.decls[pname] = p;
        TypeInfo ti;
        ti.width = 64;
        ti.is_signed = true;
        scope.decl_types[pname] = ti;
    }

    // Handles one parameter declarator when it is real-valued (`parameter real P = ...`, or an untyped parameter whose
    // default or override is a real constant). Advances `param_pos` for value parameters like the integral path.
    bool real_param_decl(const ParameterDeclarationSyntax* pd, const DeclaratorSyntax* decl, const std::string& pname, bool is_local,
                         size_t& param_pos, const std::unordered_map<std::string, double>& named_ov,
                         const std::vector<std::optional<double>>& ordered_ov, std::optional<int64_t> int_ov, ScopeContext& scope, UhdmNode* inst,
                         const text::SourceManager* sm) {
        const bool real_t = pd->type && (pd->type->kind == SyntaxKind::RealType || pd->type->kind == SyntaxKind::ShortRealType ||
                                         pd->type->kind == SyntaxKind::RealTimeType);
        const bool implicit_t = !pd->type || pd->type->kind == SyntaxKind::ImplicitType;
        if (!real_t && !implicit_t) return false;
        std::optional<double> ov;
        if (!is_local) {
            if (auto it = named_ov.find(pname); it != named_ov.end()) ov = it->second;
            else if (param_pos < ordered_ov.size() && ordered_ov[param_pos]) ov = ordered_ov[param_pos];
        }
        // An untyped parameter with an integral override stays integral even if its default is real.
        if (!ov && int_ov && implicit_t) return false;
        std::optional<double> dv;
        if (!ov && int_ov) dv = static_cast<double>(*int_ov); // real-typed, integral override: convert by value
        if (!ov && !dv && decl->initializer && decl->initializer->expr) dv = eval_const_real(decl->initializer->expr, scope, !real_t);
        if (!ov && !dv) {
            if (!real_t) return false;
            std::optional<int64_t> iv;
            if (decl->initializer && decl->initializer->expr) iv = eval_const(decl->initializer->expr, scope);
            dv = static_cast<double>(iv.value_or(0));
        }
        if (!is_local) ++param_pos;
        emit_real_parameter(scope, inst, decl, pname, ov ? *ov : *dv, is_local, static_cast<bool>(ov), sm);
        return true;
    }

    struct ConstEvalFrame;
    std::optional<std::string> eval_const_string(const ExpressionSyntax* expr, const ScopeContext& scope,
                                                 ConstEvalFrame* frame = nullptr, int depth = 0) {
        if (!expr || depth > 16) return std::nullopt;
        if (expr->kind == SyntaxKind::InvocationExpression)
            return fold_string_call(static_cast<const InvocationExpressionSyntax*>(expr), scope, frame, depth);
        switch (expr->kind) {
            case SyntaxKind::ParenthesizedExpression:
                return eval_const_string(static_cast<const ParenthesizedExpressionSyntax*>(expr)->expression, scope, frame, depth + 1);
            case SyntaxKind::StringLiteralExpression: {
                const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
                return std::string(lit->literal.value_text());
            }
            case SyntaxKind::IdentifierName: {
                std::string nm(static_cast<const IdentifierNameSyntax*>(expr)->identifier.value_text());
                return scope.lookup_string_param(nm);
            }
            case SyntaxKind::ConditionalExpression: {
                const auto* cond = static_cast<const ConditionalExpressionSyntax*>(expr);
                auto* c0 = cond->predicate ? cond->predicate->conditions.first_node() : nullptr;
                if (!c0) return std::nullopt;
                auto c = eval_const(c0->expr, scope);
                if (!c) return std::nullopt;
                return eval_const_string(*c != 0 ? cond->left : cond->right, scope, frame, depth + 1);
            }
            default:
                return std::nullopt;
        }
    }

    static std::optional<ConstBits> parse_vector_literal_bits(const IntegerVectorExpressionSyntax* vec) {
        if (!vec) return std::nullopt;
        uint32_t width = 32;
        if (!vec->size.is_empty()) {
            if (auto sv = parse_int_text(vec->size.raw_text); sv && *sv > 0)
                width = static_cast<uint32_t>(*sv);
        }
        bool is_signed = false;
        int radix = 10;
        for (char c : vec->base.raw_text) {
            char lc = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
            if (lc == 's') is_signed = true;
            else if (lc == 'b') radix = 2;
            else if (lc == 'o') radix = 8;
            else if (lc == 'd') radix = 10;
            else if (lc == 'h') radix = 16;
        }
        ConstBits acc = ConstBits::zero(width, is_signed);
        ConstBits rad = ConstBits::from_u64(static_cast<uint64_t>(radix), width, false);
        for (char c : vec->value.raw_text) {
            if (c == '_') continue;
            char lc = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
            int d = -1;
            if (lc >= '0' && lc <= '9') d = lc - '0';
            else if (lc >= 'a' && lc <= 'f') d = lc - 'a' + 10;
            else return std::nullopt;
            if (d >= radix) return std::nullopt;
            if (radix == 2) {
                acc = acc.shl(1);
                if (d != 0) acc.set_bit(0, true);
            } else if (radix == 8) {
                acc = acc.shl(3);
                if (acc.width > 0) acc = ConstBits::bit_or(acc, ConstBits::from_u64(static_cast<uint64_t>(d), width, is_signed));
            } else if (radix == 16) {
                acc = acc.shl(4);
                if (acc.width > 0) acc = ConstBits::bit_or(acc, ConstBits::from_u64(static_cast<uint64_t>(d), width, is_signed));
            } else {
                acc = ConstBits::add(ConstBits::mul(acc, rad), ConstBits::from_u64(static_cast<uint64_t>(d), width, false));
            }
        }
        acc.is_signed = is_signed ? 1u : 0u;
        acc.mask_top();
        return acc;
    }

    struct ConstEvalFrame {
        SvMap<ConstBits> vars{32};
        SvMap<LocalConstArray> arrays{16};
        mutable SvMap<ConstBits> param_cache{16};
    };

    // String results share the bounded constant-function interpreter. Keep
    // bytes apart from ConstBits so a string never becomes integer zero.
    std::optional<std::string> fold_string_call(const InvocationExpressionSyntax* call,
                                                const ScopeContext& scope, ConstEvalFrame* frame, int depth) {
        if (!call->left || depth > 16) return std::nullopt;
        std::vector<const ExpressionSyntax*> operands;
        if (call->arguments) for (auto* a : call->arguments->parameters) {
            if (a->kind != SyntaxKind::OrderedArgument) return std::nullopt;
            auto* expr = unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr);
            if (!expr) return std::nullopt;
            operands.push_back(expr);
        }
        if (call->left->kind == SyntaxKind::IdentifierName) {
            auto* fn = scope.lookup_func_decl(std::string(static_cast<const IdentifierNameSyntax*>(call->left)->identifier.value_text()));
            if (!fn || !fn->prototype || !fn->prototype->returnType ||
                fn->prototype->returnType->kind != SyntaxKind::StringType) return std::nullopt;
            std::vector<ConstBits> values;
            for (auto* e : operands) {
                auto v = eval_const_bits(e, scope, frame, depth + 1);
                if (!v) return std::nullopt;
                values.push_back(*v);
            }
            std::string out;
            if (!eval_const_func_bits(fn, values, scope, depth + 1, &out)) return std::nullopt;
            return out;
        }
        if (call->left->kind != SyntaxKind::SystemName ||
            static_cast<const SystemNameSyntax*>(call->left)->systemIdentifier.value_text() != "$sformatf" ||
            operands.empty()) return std::nullopt;
        auto format = eval_const_string(operands[0], scope, frame, depth + 1);
        if (!format) return std::nullopt;
        size_t next = 1;
        std::string out;
        for (size_t i = 0; i < format->size(); ++i) {
            if ((*format)[i] != '%') { out += (*format)[i]; continue; }
            if (++i >= format->size()) return std::nullopt;
            if ((*format)[i] == '%') { out += '%'; continue; }
            const bool minimal = (*format)[i] == '0';
            if (minimal && ++i >= format->size()) return std::nullopt;
            if (next >= operands.size()) return std::nullopt;
            auto* arg = operands[next++];
            if ((*format)[i] == 's') {
                auto s = eval_const_string(arg, scope, frame, depth + 1);
                if (!s) return std::nullopt;
                out += *s;
            } else if ((*format)[i] == 'd') {
                auto v = eval_const_bits(arg, scope, frame, depth + 1);
                if (!v || !v->width || v->width > 64) return std::nullopt;
                const auto dec = v->is_signed ? std::to_string(v->to_i64()) : std::to_string(v->to_u64());
                // Signed fields reserve a sign and the digits of the most negative magnitude.
                const auto limit = v->is_signed ? (uint64_t{1} << (v->width - 1)) : ConstBits::top_mask(v->width);
                const auto columns = std::to_string(limit).size() + v->is_signed;
                if (!minimal && columns > dec.size()) out.append(columns - dec.size(), ' ');
                out += dec;
            } else return std::nullopt;
            if (out.size() > (1u << 20)) return std::nullopt;
        }
        if (next != operands.size()) return std::nullopt;
        return out;
    }

    std::pair<uint32_t, bool> resolve_type_width_const(const DataTypeSyntax* dt, const ScopeContext& scope) {
        if (!dt) return {1u, false};
        auto resolve_signing = [](const IntegerTypeSyntax* ivt, bool default_signed) -> bool {
            if (ivt->signing.kind == TokenKind::SignedKeyword) return true;
            if (ivt->signing.kind == TokenKind::UnsignedKeyword) return false;
            return default_signed;
        };
        switch (dt->kind) {
            case SyntaxKind::IntegerType:
            case SyntaxKind::IntType:
                return {32u, resolve_signing(static_cast<const IntegerTypeSyntax*>(dt), true)};
            case SyntaxKind::ByteType:
                return {8u, resolve_signing(static_cast<const IntegerTypeSyntax*>(dt), true)};
            case SyntaxKind::ShortIntType:
                return {16u, resolve_signing(static_cast<const IntegerTypeSyntax*>(dt), true)};
            case SyntaxKind::LongIntType:
                return {64u, resolve_signing(static_cast<const IntegerTypeSyntax*>(dt), true)};
            case SyntaxKind::TimeType:
                return {64u, resolve_signing(static_cast<const IntegerTypeSyntax*>(dt), false)};
            case SyntaxKind::LogicType:
            case SyntaxKind::RegType:
            case SyntaxKind::BitType: {
                const auto* ivt = static_cast<const IntegerTypeSyntax*>(dt);
                bool is_s = ivt->signing.kind == TokenKind::SignedKeyword;
                int64_t w = 1;
                for (const auto* dim : ivt->dimensions) {
                    if (auto rng = eval_dim_range(dim, scope))
                        w *= (std::abs(rng->first - rng->second) + 1);
                }
                return {static_cast<uint32_t>(std::max<int64_t>(1, w)), is_s};
            }
            case SyntaxKind::ImplicitType: {
                const auto* imp = static_cast<const ImplicitTypeSyntax*>(dt);
                bool is_s = imp->signing.kind == TokenKind::SignedKeyword;
                if (imp->dimensions.empty()) return {1u, is_s};
                int64_t w = 1;
                for (const auto* dim : imp->dimensions) {
                    if (auto rng = eval_dim_range(dim, scope))
                        w *= (std::abs(rng->first - rng->second) + 1);
                }
                return {static_cast<uint32_t>(std::max<int64_t>(1, w)), is_s};
            }
            case SyntaxKind::NamedType: {
                const auto* nt = static_cast<const NamedTypeSyntax*>(dt);
                std::string nm = extract_name_text(nt->name);
                if (auto* td = scope.lookup_typedef(nm))
                    return {static_cast<uint32_t>(std::max<int64_t>(1, td->width)), td->is_signed};
                if (nt->name && nt->name->kind == SyntaxKind::ScopedName) {
                    const auto* sc = static_cast<const ScopedNameSyntax*>(nt->name);
                    if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                        sc->right && sc->right->kind == SyntaxKind::IdentifierName) {
                        std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                        std::string tn(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                        ensure_package_elaborated(pn);
                        if (auto pit = pkg_typedefs_.find(pn); pit != pkg_typedefs_.end()) {
                            if (auto tit = pit->second.find(tn); tit != pit->second.end())
                                return {static_cast<uint32_t>(std::max<int64_t>(1, tit->second.width)), tit->second.is_signed};
                        }
                    }
                }
                return {32u, false};
            }
            default:
                return {32u, false};
        }
    }

    enum class ConstFlow { Normal, Return, Break, Continue, Abort };

    std::optional<ConstBits> eval_const_bits(const ExpressionSyntax* expr,
                                             const ScopeContext& scope,
                                             const ConstEvalFrame* frame,
                                             int depth = 0) {
        ConstBits out;
        if (try_eval_const_bits(expr, scope, frame, depth, out)) return out;
        return std::nullopt;
    }

    bool try_eval_const_bits(const ExpressionSyntax* expr,
                             const ScopeContext& scope,
                             const ConstEvalFrame* frame,
                             int depth,
                             ConstBits& out) {
        while (expr && expr->kind == SyntaxKind::ParenthesizedExpression)
            expr = static_cast<const ParenthesizedExpressionSyntax*>(expr)->expression;
        if (!expr || depth > 64) return false;
        switch (expr->kind) {
            case SyntaxKind::IdentifierName: {
                std::string_view nm = static_cast<const IdentifierNameSyntax*>(expr)->identifier.value_text();
                if (auto subst = lookup_let_arg_pop(nm)) {
                    ++let_depth_;
                    bool ok = try_eval_const_bits(static_cast<const ExpressionSyntax*>(subst->first), scope, frame, depth + 1, out);
                    --let_depth_;
                    restore_let_arg_frames(std::move(subst->second));
                    return ok;
                }
                if (frame) {
                    if (const ConstBits* v = frame->vars.find(nm)) { out = *v; return true; }
                    if (const ConstBits* p = frame->param_cache.find(nm)) { out = *p; return true; }
                    if (scope.try_lookup_wide_param(nm, out)) {
                        frame->param_cache[nm] = out;
                        return true;
                    }
                    if (auto sv = scope.lookup_string_param(nm)) {
                        out = ConstBits::from_string_bytes(*sv);
                        return true;
                    }
                    return false;
                }
                if (const UhdmNode* did = scope.lookup_decl(std::string(nm))) {
                    if (did->object_type() != UhdmObjectType::Parameter)
                        return false;
                }
                if (scope.try_lookup_wide_param(nm, out)) return true;
                if (auto sv = scope.lookup_string_param(nm)) {
                    out = ConstBits::from_string_bytes(*sv);
                    return true;
                }
                return false;
            }
            case SyntaxKind::IntegerLiteralExpression: {
                const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
                std::string_view raw = lit->literal.raw_text;
                if (raw.size() == 1) {
                    unsigned d = static_cast<unsigned>(static_cast<unsigned char>(raw[0]) - '0');
                    if (d <= 9u) { out = ConstBits::from_i64(static_cast<int64_t>(d), 32, true); return true; }
                }
                if (auto iv = lit->literal.int_value())
                    if (auto u = iv->as_u64()) { out = ConstBits::from_i64(static_cast<int64_t>(*u), 32, true); return true; }
                if (auto v = parse_int_text(raw)) { out = ConstBits::from_i64(*v, 32, true); return true; }
                return false;
            }
            case SyntaxKind::ElementSelectExpression: {
                const auto* ese0 = static_cast<const ElementSelectExpressionSyntax*>(expr);
                if (frame && ese0->left && ese0->left->kind == SyntaxKind::IdentifierName &&
                    ese0->select && ese0->select->selector && ese0->select->selector->kind == SyntaxKind::BitSelect) {
                    std::string_view bname = static_cast<const IdentifierNameSyntax*>(ese0->left)->identifier.value_text();
                    if (const LocalConstArray* arr = frame->arrays.find(bname); arr && arr->dims.size() == 1) {
                        ConstBits iv;
                        if (!try_eval_const_bits(static_cast<const BitSelectSyntax*>(ese0->select->selector)->expr, scope, frame, depth + 1, iv))
                            return false;
                        auto lin = arr->linear_index_1d(iv.to_i64());
                        out = lin ? arr->elems[*lin] : ConstBits::zero(arr->elem_width, arr->is_signed);
                        return true;
                    }
                }
                return try_eval_select_bits(expr, scope, frame, depth, out);
            }
            case SyntaxKind::IdentifierSelectName: {
                const auto* isn0 = static_cast<const IdentifierSelectNameSyntax*>(expr);
                if (frame && isn0->selectors.size() == 1 && isn0->selectors[0] &&
                    isn0->selectors[0]->selector && isn0->selectors[0]->selector->kind == SyntaxKind::BitSelect) {
                    std::string_view bname = isn0->identifier.value_text();
                    if (const LocalConstArray* arr = frame->arrays.find(bname); arr && arr->dims.size() == 1) {
                        ConstBits iv;
                        if (!try_eval_const_bits(static_cast<const BitSelectSyntax*>(isn0->selectors[0]->selector)->expr, scope, frame, depth + 1, iv))
                            return false;
                        auto lin = arr->linear_index_1d(iv.to_i64());
                        out = lin ? arr->elems[*lin] : ConstBits::zero(arr->elem_width, arr->is_signed);
                        return true;
                    }
                }
                return try_eval_select_bits(expr, scope, frame, depth, out);
            }
            case SyntaxKind::AddExpression:
            case SyntaxKind::SubtractExpression:
            case SyntaxKind::MultiplyExpression:
            case SyntaxKind::DivideExpression:
            case SyntaxKind::ModExpression:
            case SyntaxKind::PowerExpression:
            case SyntaxKind::BinaryAndExpression:
            case SyntaxKind::BinaryOrExpression:
            case SyntaxKind::BinaryXorExpression:
            case SyntaxKind::BinaryXnorExpression:
            case SyntaxKind::LessThanExpression:
            case SyntaxKind::LessThanEqualExpression:
            case SyntaxKind::GreaterThanExpression:
            case SyntaxKind::GreaterThanEqualExpression:
            case SyntaxKind::LogicalShiftLeftExpression:
            case SyntaxKind::LogicalShiftRightExpression:
            case SyntaxKind::ArithmeticShiftLeftExpression:
            case SyntaxKind::ArithmeticShiftRightExpression: {
                const auto* bin = static_cast<const BinaryExpressionSyntax*>(expr);
                ConstBits l, r;
                if (!try_eval_const_bits(bin->left, scope, frame, depth + 1, l) ||
                    !try_eval_const_bits(bin->right, scope, frame, depth + 1, r)) return false;
                switch (expr->kind) {
                    case SyntaxKind::AddExpression: out = ConstBits::add(l, r); return true;
                    case SyntaxKind::SubtractExpression: out = ConstBits::sub(l, r); return true;
                    case SyntaxKind::MultiplyExpression: out = ConstBits::mul(l, r); return true;
                    case SyntaxKind::BinaryAndExpression: out = ConstBits::bit_and(l, r); return true;
                    case SyntaxKind::BinaryOrExpression: out = ConstBits::bit_or(l, r); return true;
                    case SyntaxKind::BinaryXorExpression: out = ConstBits::bit_xor(l, r); return true;
                    case SyntaxKind::BinaryXnorExpression: out = ConstBits::bit_xor(l, r).bit_not(); return true;
                    case SyntaxKind::LessThanExpression: out = ConstBits::from_u64(ConstBits::cmp(l, r) < 0 ? 1u : 0u, 1, false); return true;
                    case SyntaxKind::LessThanEqualExpression: out = ConstBits::from_u64(ConstBits::cmp(l, r) <= 0 ? 1u : 0u, 1, false); return true;
                    case SyntaxKind::GreaterThanExpression: out = ConstBits::from_u64(ConstBits::cmp(l, r) > 0 ? 1u : 0u, 1, false); return true;
                    case SyntaxKind::GreaterThanEqualExpression: out = ConstBits::from_u64(ConstBits::cmp(l, r) >= 0 ? 1u : 0u, 1, false); return true;
                    case SyntaxKind::LogicalShiftLeftExpression:
                    case SyntaxKind::ArithmeticShiftLeftExpression:
                        out = l.shl(r.to_u64()); return true;
                    case SyntaxKind::LogicalShiftRightExpression:
                        out = l.shr(r.to_u64(), false); return true;
                    case SyntaxKind::ArithmeticShiftRightExpression:
                        out = l.shr(r.to_u64(), true); return true;
                    case SyntaxKind::DivideExpression: {
                        uint32_t w = std::max(l.width, r.width);
                        bool s = l.is_signed && r.is_signed;
                        if (s) {
                            auto q = safe_sdiv(l.to_i64(), r.to_i64());
                            if (!q) return false;
                            out = ConstBits::from_i64(*q, w, true);
                            return true;
                        }
                        uint64_t urv = r.to_u64();
                        if (urv == 0) return false;
                        out = ConstBits::from_u64(l.to_u64() / urv, w, false);
                        return true;
                    }
                    case SyntaxKind::ModExpression: {
                        uint32_t w = std::max(l.width, r.width);
                        bool s = l.is_signed && r.is_signed;
                        if (s) {
                            auto rem = safe_smod(l.to_i64(), r.to_i64());
                            if (!rem) return false;
                            out = ConstBits::from_i64(*rem, w, true);
                            return true;
                        }
                        uint64_t urv = r.to_u64();
                        if (urv == 0) return false;
                        out = ConstBits::from_u64(l.to_u64() % urv, w, false);
                        return true;
                    }
                    case SyntaxKind::PowerExpression: {
                        if (auto pv = eval_power(l.to_i64(), r.to_i64())) {
                            out = ConstBits::from_i64(*pv, l.width, l.is_signed != 0);
                            return true;
                        }
                        return false;
                    }
                    default: return false;
                }
            }
            default:
                return try_eval_const_bits_slow(expr, scope, frame, depth, out);
        }
    }

    [[gnu::noinline]] bool eval_select_chain_bits(std::string_view bname,
                                                  const ExpressionSyntax* cur,
                                                  std::span<const ElementSelectSyntax* const> sels,
                                                  const ScopeContext& scope,
                                                  const ConstEvalFrame* frame,
                                                  int depth,
                                                  ConstBits& out) {
        size_t sel_count = sels.size();
        ConstBits val;
        size_t sel_idx = 0;
        std::optional<std::vector<std::pair<int64_t, int64_t>>> packed_dims_for_base;

        auto eval_arr_lookup = [&](const LocalConstArray& arr) -> bool {
            size_t nd = arr.dims.size();
            if (sel_count < nd) return false;
            int64_t idx_stk[8];
            std::vector<int64_t> idx_vec;
            int64_t* idxs = idx_stk;
            if (nd > 8) { idx_vec.resize(nd); idxs = idx_vec.data(); }
            for (size_t i = 0; i < nd; ++i) {
                if (!sels[i] || !sels[i]->selector || sels[i]->selector->kind != SyntaxKind::BitSelect)
                    return false;
                ConstBits iv;
                if (!try_eval_const_bits(static_cast<const BitSelectSyntax*>(sels[i]->selector)->expr, scope, frame, depth + 1, iv))
                    return false;
                idxs[i] = iv.to_i64();
            }
            auto lin = arr.linear_index(std::span<const int64_t>(idxs, nd));
            val = lin ? arr.elems[*lin] : ConstBits::zero(arr.elem_width, arr.is_signed);
            sel_idx = nd;
            return true;
        };

        if (!bname.empty()) {
            if (frame && frame->arrays.find(bname)) {
                if (!eval_arr_lookup(*frame->arrays.find(bname))) return false;
            } else if (const LocalConstArray* carr = scope.lookup_const_array(bname)) {
                if (!eval_arr_lookup(*carr)) return false;
            } else if (frame && frame->vars.find(bname)) {
                val = *frame->vars.find(bname);
            } else if (scope.try_lookup_wide_param(bname, val)) {
                if (const auto* pd = scope.lookup_param_packed_dims(bname); pd && pd->size() >= 2)
                    packed_dims_for_base = *pd;
            } else {
                return false;
            }
        } else {
            if (cur && cur->kind == SyntaxKind::ScopedName) {
                const auto* sn = static_cast<const ScopedNameSyntax*>(cur);
                if (sn->left && sn->left->kind == SyntaxKind::IdentifierName &&
                    sn->right && sn->right->kind == SyntaxKind::IdentifierName) {
                    std::string pn(static_cast<const IdentifierNameSyntax*>(sn->left)->identifier.value_text());
                    std::string snm(static_cast<const IdentifierNameSyntax*>(sn->right)->identifier.value_text());
                    ensure_package_elaborated(pn);
                    if (auto pit = pkg_param_packed_dims_.find(pn); pit != pkg_param_packed_dims_.end()) {
                        if (auto sit = pit->second.find(snm); sit != pit->second.end() && sit->second.size() >= 2)
                            packed_dims_for_base = sit->second;
                    }
                }
            }
            if (!packed_dims_for_base) {
                if (auto rpd = resolve_expr_packed_dims(cur, scope); rpd && rpd->size() >= 2)
                    packed_dims_for_base = std::move(rpd);
            }
            if (!try_eval_const_bits(cur, scope, frame, depth + 1, val)) return false;
        }

        // Slice multi-dimensional packed parameters (e.g. `localparam logic [1:0][7:0] P; P[k]`)
        if (packed_dims_for_base) {
            const auto& pdims = *packed_dims_for_base;
            size_t dim_i = 0;
            while (dim_i + 1 < pdims.size() && sel_idx < sel_count) {
                if (!sels[sel_idx] || !sels[sel_idx]->selector || sels[sel_idx]->selector->kind != SyntaxKind::BitSelect)
                    break;
                ConstBits iv;
                if (!try_eval_const_bits(static_cast<const BitSelectSyntax*>(sels[sel_idx]->selector)->expr, scope, frame, depth + 1, iv))
                    return false;
                int64_t idx = iv.to_i64();
                int64_t elem_w = 1;
                for (size_t d = dim_i + 1; d < pdims.size(); ++d)
                    elem_w *= std::abs(pdims[d].first - pdims[d].second) + 1;
                auto [dl, dr] = pdims[dim_i];
                int64_t off = (dl >= dr) ? (idx - dr) : (dr - idx);
                int64_t lo = off * elem_w;
                int64_t hi = lo + elem_w - 1;
                if (lo < 0) return false;
                val = val.slice(static_cast<uint32_t>(hi), static_cast<uint32_t>(lo));
                ++sel_idx;
                ++dim_i;
            }
        }

        for (; sel_idx < sel_count; ++sel_idx) {
            const auto* s = sels[sel_idx] ? sels[sel_idx]->selector : nullptr;
            if (!s) return false;
            if (s->kind == SyntaxKind::BitSelect) {
                ConstBits iv;
                if (!try_eval_const_bits(static_cast<const BitSelectSyntax*>(s)->expr, scope, frame, depth + 1, iv))
                    return false;
                int64_t idx = iv.to_i64();
                bool bit = (idx >= 0 && static_cast<uint32_t>(idx) < val.width) ? val.get_bit(static_cast<uint32_t>(idx)) : false;
                val = ConstBits::from_u64(bit ? 1u : 0u, 1, false);
            } else if (s->kind == SyntaxKind::SimpleRangeSelect) {
                const auto* rs = static_cast<const RangeSelectSyntax*>(s);
                ConstBits lv, rv;
                if (!try_eval_const_bits(rs->left, scope, frame, depth + 1, lv) ||
                    !try_eval_const_bits(rs->right, scope, frame, depth + 1, rv)) return false;
                int64_t hi = std::max(lv.to_i64(), rv.to_i64());
                int64_t lo = std::min(lv.to_i64(), rv.to_i64());
                if (lo < 0) return false;
                val = val.slice(static_cast<uint32_t>(hi), static_cast<uint32_t>(lo));
            } else if (s->kind == SyntaxKind::AscendingRangeSelect || s->kind == SyntaxKind::DescendingRangeSelect) {
                const auto* rs = static_cast<const RangeSelectSyntax*>(s);
                ConstBits bv, wv;
                if (!try_eval_const_bits(rs->left, scope, frame, depth + 1, bv) ||
                    !try_eval_const_bits(rs->right, scope, frame, depth + 1, wv) || wv.to_i64() <= 0) return false;
                int64_t base = bv.to_i64(), sw = wv.to_i64();
                int64_t lo = (s->kind == SyntaxKind::AscendingRangeSelect) ? base : (base - sw + 1);
                int64_t hi = lo + sw - 1;
                if (lo < 0) return false;
                val = val.slice(static_cast<uint32_t>(hi), static_cast<uint32_t>(lo));
            } else {
                return false;
            }
        }
        out = val;
        return true;
    }

    [[gnu::noinline]] bool try_eval_select_bits(const ExpressionSyntax* expr,
                                                const ScopeContext& scope,
                                                const ConstEvalFrame* frame,
                                                int depth,
                                                ConstBits& out) {
        const ElementSelectSyntax* sel_stk[8];
        std::vector<const ElementSelectSyntax*> sel_vec;
        const ElementSelectSyntax** sels = sel_stk;
        size_t sel_count = 0;
        auto push_sel = [&](const ElementSelectSyntax* s) {
            if (sel_vec.empty()) {
                if (sel_count < 8) { sel_stk[sel_count++] = s; return; }
                sel_vec.assign(sel_stk, sel_stk + sel_count);
            }
            sel_vec.push_back(s);
            sels = sel_vec.data();
            sel_count = sel_vec.size();
        };

        std::string_view bname;
        const ExpressionSyntax* cur = expr;
        if (expr->kind == SyntaxKind::IdentifierSelectName) {
            const auto* isn = static_cast<const IdentifierSelectNameSyntax*>(expr);
            bname = isn->identifier.value_text();
            for (const auto* s : isn->selectors) push_sel(s);
            cur = nullptr;
        } else {
            while (cur && cur->kind == SyntaxKind::ElementSelectExpression) {
                const auto* ese = static_cast<const ElementSelectExpressionSyntax*>(cur);
                push_sel(ese->select);
                cur = ese->left;
            }
            std::reverse(sels, sels + sel_count);
            if (cur && cur->kind == SyntaxKind::IdentifierName)
                bname = static_cast<const IdentifierNameSyntax*>(cur)->identifier.value_text();
        }
        return eval_select_chain_bits(bname, cur, std::span<const ElementSelectSyntax* const>(sels, sel_count), scope, frame, depth, out);
    }

    [[gnu::noinline]] bool try_eval_const_bits_slow(const ExpressionSyntax* expr,
                                                    const ScopeContext& scope,
                                                    const ConstEvalFrame* frame,
                                                    int depth,
                                                    ConstBits& out) {
        switch (expr->kind) {
            case SyntaxKind::IntegerVectorExpression:
                if (auto v = parse_vector_literal_bits(static_cast<const IntegerVectorExpressionSyntax*>(expr))) { out = *v; return true; }
                return false;
            case SyntaxKind::UnbasedUnsizedLiteralExpression: {
                const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
                if (lit->literal.raw_text == "'0") { out = ConstBits::zero(1, false); return true; }
                if (lit->literal.raw_text == "'1") { out = ConstBits::ones(1, false); return true; }
                return false;
            }
            case SyntaxKind::StringLiteralExpression: {
                const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
                out = ConstBits::from_string_bytes(lit->literal.value_text());
                return true;
            }
            case SyntaxKind::MemberAccessExpression: {
                std::vector<std::string> parts;
                if (collect_dotted_parts_eval(expr, scope, parts) && parts.size() >= 2) {
                    std::string dotted = join_dotted(parts);
                    if (scope.try_lookup_wide_param(dotted, out)) return true;
                }
                const auto* ma = static_cast<const MemberAccessExpressionSyntax*>(expr);
                ConstBits base_bits;
                if (!try_eval_const_bits(ma->left, scope, frame, depth + 1, base_bits)) return false;
                UhdmNode* ts = resolve_expr_struct_typespec(ma->left, scope);
                if (!ts) return false;
                auto rng = find_struct_member_range(ts, ma->name.value_text());
                if (!rng) return false;
                auto [hi, lo, mts] = *rng;
                if (hi < lo) return false;
                uint32_t mw = hi - lo + 1;
                bool msg = mts ? typespec_is_signed(mts) : false;
                ConstBits mb = ConstBits::zero(mw, msg);
                for (uint32_t b = 0; b < mw; ++b) {
                    if (base_bits.get_bit(lo + b)) mb.set_bit(b, true);
                }
                out = mb;
                return true;
            }
            case SyntaxKind::ScopedName: {
                const auto* sn = static_cast<const ScopedNameSyntax*>(expr);
                if (sn->left && sn->left->kind == SyntaxKind::IdentifierName &&
                    sn->right && sn->right->kind == SyntaxKind::IdentifierSelectName) {
                    std::string pn(static_cast<const IdentifierNameSyntax*>(sn->left)->identifier.value_text());
                    const auto* isn = static_cast<const IdentifierSelectNameSyntax*>(sn->right);
                    std::string sname(isn->identifier.value_text());
                    ensure_package_elaborated(pn);
                    ScopeContext tmp;
                    tmp.parent = const_cast<ScopeContext*>(&scope);
                    if (auto it = pkg_wide_params_.find(pn); it != pkg_wide_params_.end()) {
                        if (auto wit = it->second.find(sname); wit != it->second.end())
                            tmp.wide_params[sname] = wit->second;
                    }
                    if (auto it = pkg_params_.find(pn); it != pkg_params_.end()) {
                        if (auto pit = it->second.find(sname); pit != it->second.end())
                            tmp.params[sname] = pit->second;
                    }
                    if (auto it = pkg_param_packed_dims_.find(pn); it != pkg_param_packed_dims_.end()) {
                        if (auto dit = it->second.find(sname); dit != it->second.end())
                            tmp.param_packed_dims[sname] = dit->second;
                    }
                    if (auto it = pkg_const_arrays_.find(pn); it != pkg_const_arrays_.end()) {
                        if (auto ait = it->second.find(sname); ait != it->second.end())
                            tmp.const_arrays[sname] = ait->second;
                    }
                    std::vector<const ElementSelectSyntax*> sels;
                    for (const auto* s : isn->selectors) sels.push_back(s);
                    return eval_select_chain_bits(sname, nullptr, sels, tmp, frame, depth + 1, out);
                }
                if (sn->left && sn->left->kind == SyntaxKind::IdentifierName &&
                    sn->right && sn->right->kind == SyntaxKind::IdentifierName) {
                    std::string pn(static_cast<const IdentifierNameSyntax*>(sn->left)->identifier.value_text());
                    std::string sname(static_cast<const IdentifierNameSyntax*>(sn->right)->identifier.value_text());
                    ensure_package_elaborated(pn);
                    if (auto it = pkg_wide_params_.find(pn); it != pkg_wide_params_.end()) {
                        if (auto wit = it->second.find(sname); wit != it->second.end()) {
                            out = wit->second;
                            return true;
                        }
                    }
                    if (auto it = pkg_params_.find(pn); it != pkg_params_.end()) {
                        if (auto pit = it->second.find(sname); pit != it->second.end()) {
                            out = ConstBits::from_i64(pit->second, 32, true);
                            return true;
                        }
                    }
                }
                if (auto v = eval_const(expr, scope)) { out = ConstBits::from_i64(*v, 32, true); return true; }
                return false;
            }
            case SyntaxKind::ConcatenationExpression: {
                const auto* ce = static_cast<const ConcatenationExpressionSyntax*>(expr);
                std::vector<ConstBits> parts;
                parts.reserve(4);
                for (const auto* e : ce->expressions) {
                    ConstBits pv;
                    if (!try_eval_const_bits(e, scope, frame, depth + 1, pv)) return false;
                    if (pv.width > 0) parts.push_back(pv);
                }
                out = ConstBits::concat(parts);
                return true;
            }
            case SyntaxKind::MultipleConcatenationExpression: {
                const auto* mce = static_cast<const MultipleConcatenationExpressionSyntax*>(expr);
                ConstBits cnt;
                if (!try_eval_const_bits(mce->expression, scope, frame, depth + 1, cnt)) return false;
                int64_t c = cnt.to_i64();
                if (c < 0 || c > 65536) return false;
                if (c == 0) { out = ConstBits::zero(0, false); return true; }
                if (!mce->concatenation) return false;
                ConstBits body;
                if (!try_eval_const_bits(mce->concatenation, scope, frame, depth + 1, body)) return false;
                out = ConstBits::replicate(static_cast<uint32_t>(c), body);
                return true;
            }
            case SyntaxKind::UnaryPlusExpression:
                return try_eval_const_bits(static_cast<const PrefixUnaryExpressionSyntax*>(expr)->operand, scope, frame, depth + 1, out);
            case SyntaxKind::UnaryMinusExpression: {
                ConstBits v;
                if (!try_eval_const_bits(static_cast<const PrefixUnaryExpressionSyntax*>(expr)->operand, scope, frame, depth + 1, v)) return false;
                out = v.neg(); return true;
            }
            case SyntaxKind::UnaryLogicalNotExpression: {
                ConstBits v;
                if (!try_eval_const_bits(static_cast<const PrefixUnaryExpressionSyntax*>(expr)->operand, scope, frame, depth + 1, v)) return false;
                out = ConstBits::from_u64(v.is_nonzero() ? 0u : 1u, 1, false); return true;
            }
            case SyntaxKind::UnaryBitwiseNotExpression: {
                ConstBits v;
                if (!try_eval_const_bits(static_cast<const PrefixUnaryExpressionSyntax*>(expr)->operand, scope, frame, depth + 1, v)) return false;
                out = v.bit_not(); return true;
            }
            case SyntaxKind::UnaryBitwiseAndExpression:
            case SyntaxKind::UnaryBitwiseNandExpression:
            case SyntaxKind::UnaryBitwiseOrExpression:
            case SyntaxKind::UnaryBitwiseNorExpression:
            case SyntaxKind::UnaryBitwiseXorExpression:
            case SyntaxKind::UnaryBitwiseXnorExpression: {
                ConstBits v;
                if (!try_eval_const_bits(static_cast<const PrefixUnaryExpressionSyntax*>(expr)->operand, scope, frame, depth + 1, v)) return false;
                uint32_t pc = v.popcount();
                bool bit = false;
                switch (expr->kind) {
                    case SyntaxKind::UnaryBitwiseAndExpression: bit = (pc == v.width); break;
                    case SyntaxKind::UnaryBitwiseNandExpression: bit = (pc != v.width); break;
                    case SyntaxKind::UnaryBitwiseOrExpression: bit = (pc != 0); break;
                    case SyntaxKind::UnaryBitwiseNorExpression: bit = (pc == 0); break;
                    case SyntaxKind::UnaryBitwiseXorExpression: bit = ((pc & 1u) != 0); break;
                    case SyntaxKind::UnaryBitwiseXnorExpression: bit = ((pc & 1u) == 0); break;
                    default: break;
                }
                out = ConstBits::from_u64(bit ? 1u : 0u, 1, false);
                return true;
            }
            case SyntaxKind::EqualityExpression:
            case SyntaxKind::InequalityExpression:
            case SyntaxKind::CaseEqualityExpression:
            case SyntaxKind::CaseInequalityExpression:
            case SyntaxKind::WildcardEqualityExpression:
            case SyntaxKind::WildcardInequalityExpression: {
                const auto* bin = static_cast<const BinaryExpressionSyntax*>(expr);
                bool is_eq = (expr->kind == SyntaxKind::EqualityExpression ||
                              expr->kind == SyntaxKind::CaseEqualityExpression ||
                              expr->kind == SyntaxKind::WildcardEqualityExpression);
                if (bin->left && bin->right &&
                    bin->left->kind != SyntaxKind::IntegerLiteralExpression &&
                    bin->right->kind != SyntaxKind::IntegerLiteralExpression) {
                    if (auto ls = eval_const_string(bin->left, scope)) {
                        if (auto rs = eval_const_string(bin->right, scope)) {
                            bool eq = (*ls == *rs);
                            out = ConstBits::from_u64((is_eq ? eq : !eq) ? 1u : 0u, 1, false);
                            return true;
                        }
                    }
                }
                ConstBits l, r;
                if (!try_eval_const_bits(bin->left, scope, frame, depth + 1, l) ||
                    !try_eval_const_bits(bin->right, scope, frame, depth + 1, r)) return false;
                bool eq = (ConstBits::cmp(l, r) == 0);
                out = ConstBits::from_u64((is_eq ? eq : !eq) ? 1u : 0u, 1, false);
                return true;
            }
            case SyntaxKind::LogicalAndExpression:
            case SyntaxKind::LogicalOrExpression: {
                const auto* bin = static_cast<const BinaryExpressionSyntax*>(expr);
                ConstBits l;
                if (!try_eval_const_bits(bin->left, scope, frame, depth + 1, l)) return false;
                if (expr->kind == SyntaxKind::LogicalAndExpression && !l.is_nonzero()) { out = ConstBits::from_u64(0u, 1, false); return true; }
                if (expr->kind == SyntaxKind::LogicalOrExpression && l.is_nonzero()) { out = ConstBits::from_u64(1u, 1, false); return true; }
                ConstBits r;
                if (!try_eval_const_bits(bin->right, scope, frame, depth + 1, r)) return false;
                out = ConstBits::from_u64(r.is_nonzero() ? 1u : 0u, 1, false);
                return true;
            }
            case SyntaxKind::LogicalImplicationExpression:
            case SyntaxKind::LogicalEquivalenceExpression: {
                const auto* bin = static_cast<const BinaryExpressionSyntax*>(expr);
                ConstBits l, r;
                if (!try_eval_const_bits(bin->left, scope, frame, depth + 1, l) ||
                    !try_eval_const_bits(bin->right, scope, frame, depth + 1, r)) return false;
                bool res = (expr->kind == SyntaxKind::LogicalImplicationExpression)
                    ? (!l.is_nonzero() || r.is_nonzero())
                    : (l.is_nonzero() == r.is_nonzero());
                out = ConstBits::from_u64(res ? 1u : 0u, 1, false);
                return true;
            }
            case SyntaxKind::ConditionalExpression: {
                const auto* cond = static_cast<const ConditionalExpressionSyntax*>(expr);
                auto* c0 = cond->predicate ? cond->predicate->conditions.first_node() : nullptr;
                if (!c0) return false;
                ConstBits c;
                if (!try_eval_const_bits(c0->expr, scope, frame, depth + 1, c)) return false;
                return c.is_nonzero()
                    ? try_eval_const_bits(cond->left, scope, frame, depth + 1, out)
                    : try_eval_const_bits(cond->right, scope, frame, depth + 1, out);
            }
            case SyntaxKind::CastExpression: {
                const auto* ce = static_cast<const CastExpressionSyntax*>(expr);
                ConstBits inner;
                if (!try_eval_const_bits(ce->right ? ce->right->expression : nullptr, scope, frame, depth + 1, inner)) return false;
                if (ce->left) {
                    ConstBits wv;
                    if (try_eval_const_bits(ce->left, scope, frame, depth + 1, wv) && wv.to_i64() > 0) {
                        out = inner.resize(static_cast<uint32_t>(wv.to_i64()), inner.is_signed != 0);
                        return true;
                    }
                    if (is_data_type_kind(ce->left->kind) && ce->left->kind != SyntaxKind::RealType && ce->left->kind != SyntaxKind::ShortRealType && ce->left->kind != SyntaxKind::RealTimeType) {
                        auto [w, s] = resolve_type_width_const(static_cast<const DataTypeSyntax*>(ce->left), scope);
                        out = inner.resize(w, s);
                        return true;
                    }
                    if (ce->left->kind == SyntaxKind::IdentifierName) {
                        std::string nm(static_cast<const IdentifierNameSyntax*>(ce->left)->identifier.value_text());
                        if (const auto* td = scope.lookup_typedef(nm)) {
                            out = inner.resize(static_cast<uint32_t>(std::max<int64_t>(1, td->width)), td->is_signed);
                            return true;
                        }
                    } else if (ce->left->kind == SyntaxKind::ScopedName) {
                        const auto* sc = static_cast<const ScopedNameSyntax*>(ce->left);
                        if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                            sc->right && sc->right->kind == SyntaxKind::IdentifierName) {
                            std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                            std::string tn(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                            ensure_package_elaborated(pn);
                            if (auto pit = pkg_typedefs_.find(pn); pit != pkg_typedefs_.end()) {
                                if (auto tit = pit->second.find(tn); tit != pit->second.end()) {
                                    out = inner.resize(static_cast<uint32_t>(std::max<int64_t>(1, tit->second.width)), tit->second.is_signed);
                                    return true;
                                }
                            }
                        }
                    }
                }
                out = inner;
                return true;
            }
            case SyntaxKind::SignedCastExpression: {
                const auto* sce = static_cast<const SignedCastExpressionSyntax*>(expr);
                ConstBits inner;
                if (!try_eval_const_bits(sce->inner ? sce->inner->expression : nullptr, scope, frame, depth + 1, inner)) return false;
                inner.is_signed = (sce->signing.kind == TokenKind::SignedKeyword) ? 1u : 0u;
                out = inner;
                return true;
            }
            case SyntaxKind::InvocationExpression: {
                const auto* inv = static_cast<const InvocationExpressionSyntax*>(expr);
                if (inv->left && inv->left->kind == SyntaxKind::SystemName) {
                    std::string_view sfn = static_cast<const SystemNameSyntax*>(inv->left)->systemIdentifier.value_text();
                    auto* arg0 = inv->arguments ? inv->arguments->parameters.first_node() : nullptr;
                    const ExpressionSyntax* inner0 = (arg0 && arg0->kind == SyntaxKind::OrderedArgument)
                        ? unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(arg0)->expr)
                        : nullptr;
                    if (inner0) {
                        if (sfn == "$signed" || sfn == "$unsigned") {
                            ConstBits sv;
                            if (try_eval_const_bits(inner0, scope, frame, depth + 1, sv)) {
                                sv.is_signed = (sfn == "$signed") ? 1 : 0;
                                out = sv;
                                return true;
                            }
                        } else if (sfn == "$clog2") {
                            ConstBits cv;
                            if (try_eval_const_bits(inner0, scope, frame, depth + 1, cv)) {
                                out = ConstBits::from_i64(eval_clog2(cv.to_i64()), 32, true);
                                return true;
                            }
                        } else if (sfn == "$countones") {
                            ConstBits cov;
                            if (try_eval_const_bits(inner0, scope, frame, depth + 1, cov)) {
                                out = ConstBits::from_i64(static_cast<int64_t>(cov.popcount()), 32, true);
                                return true;
                            }
                        } else if (sfn == "$onehot") {
                            ConstBits ohv;
                            if (try_eval_const_bits(inner0, scope, frame, depth + 1, ohv)) {
                                out = ConstBits::from_u64(ohv.popcount() == 1 ? 1ULL : 0ULL, 1, false);
                                return true;
                            }
                        } else if (sfn == "$onehot0") {
                            ConstBits oh0v;
                            if (try_eval_const_bits(inner0, scope, frame, depth + 1, oh0v)) {
                                out = ConstBits::from_u64(oh0v.popcount() <= 1 ? 1ULL : 0ULL, 1, false);
                                return true;
                            }
                        } else if (sfn == "$bits") {
                            if (auto bw = eval_bits_of_expr(inner0, scope)) {
                                out = ConstBits::from_i64(*bw, 32, true);
                                return true;
                            }
                            ConstBits iv;
                            if (try_eval_const_bits(inner0, scope, frame, depth + 1, iv)) {
                                out = ConstBits::from_i64(static_cast<int64_t>(iv.width), 32, true);
                                return true;
                            }
                        }
                    }
                    if (sfn == "$bits" || sfn == "$clog2" || sfn == "$countones" ||
                        sfn == "$onehot" || sfn == "$onehot0") {
                        return false;
                    }
                }
                if (auto folded = try_fold_const_call(inv, scope, frame, depth + 1)) { out = *folded; return true; }
                if (depth == 0 && !frame && eval_const_depth_ == 0) {
                    if (auto v = eval_const(expr, scope)) { out = ConstBits::from_i64(*v, 32, true); return true; }
                }
                return false;
            }
            default:
                return false;
        }
    }

    std::optional<ConstBits> try_fold_const_call(const InvocationExpressionSyntax* inv,
                                                 const ScopeContext& scope,
                                                 const ConstEvalFrame* frame,
                                                 int depth) {
        if (!inv || !inv->left || depth > 16) return std::nullopt;
        if (inv->left->kind == SyntaxKind::SystemName) return std::nullopt; // !call.isSystemCall()
        const FunctionDeclarationSyntax* fdecl = nullptr;
        const ScopeContext* fn_outer = &scope;
        ScopeContext pkg_tmp;
        if (inv->left->kind == SyntaxKind::IdentifierName) {
            std::string fn(static_cast<const IdentifierNameSyntax*>(inv->left)->identifier.value_text());
            fdecl = scope.lookup_func_decl(fn);
        } else if (inv->left->kind == SyntaxKind::ScopedName) {
            const auto* sc = static_cast<const ScopedNameSyntax*>(inv->left);
            if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                sc->right && sc->right->kind == SyntaxKind::IdentifierName) {
                std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                std::string fn(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                import_package_into(pn, "*", pkg_tmp);
                fdecl = pkg_tmp.lookup_func_decl(fn);
                fn_outer = &pkg_tmp;
            }
        }
        if (!fdecl || fdecl->kind != SyntaxKind::FunctionDeclaration) return std::nullopt;
        // string/real/class-returning functions are not representable as integer ConstBits: leave them as runtime calls.
        if (fdecl->prototype && fdecl->prototype->returnType) {
            const auto rk = fdecl->prototype->returnType->kind;
            if (rk == SyntaxKind::StringType || rk == SyntaxKind::RealType || rk == SyntaxKind::ShortRealType ||
                rk == SyntaxKind::RealTimeType)
                return std::nullopt;
        }
        std::vector<ConstBits> args;
        if (inv->arguments) {
            for (const auto* a : inv->arguments->parameters) {
                const ExpressionSyntax* ae = nullptr;
                // Named / empty arguments need parameter-order and default handling this folder does not do.
                if (a->kind == SyntaxKind::NamedArgument || a->kind == SyntaxKind::EmptyArgument) return std::nullopt;
                if (a->kind == SyntaxKind::OrderedArgument)
                    ae = unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr);
                if (!ae) return std::nullopt;
                auto av = eval_const_bits(ae, scope, frame, depth + 1);
                if (!av) return std::nullopt;
                args.push_back(std::move(*av));
            }
        }
        return eval_const_func_bits(fdecl, args, *fn_outer, depth + 1);
    }

    static bool is_non_input_port_dir(TokenKind k) noexcept {
        return k == TokenKind::OutputKeyword || k == TokenKind::InOutKeyword || k == TokenKind::RefKeyword;
    }

    static bool is_empty_implicit_type(const DataTypeSyntax* dt) noexcept {
        if (!dt) return true;
        if (dt->kind != SyntaxKind::ImplicitType) return false;
        const auto* imp = static_cast<const ImplicitTypeSyntax*>(dt);
        return imp->signing.is_empty() && imp->dimensions.empty();
    }

    std::optional<ConstBits> eval_const_func_bits(const FunctionDeclarationSyntax* fd,
                                                  const std::vector<ConstBits>& args,
                                                  const ScopeContext& outer_scope,
                                                  int depth, std::string* string_result = nullptr) {
        if (!fd || !fd->prototype || depth > 16) return std::nullopt;
        if (fd->prototype->returnType) {
            const auto rk = fd->prototype->returnType->kind;
            // ConstBits cannot retain the entries, shape or default of an unpacked return.
            if (rk == SyntaxKind::NamedType) {
                const auto* named = static_cast<const NamedTypeSyntax*>(fd->prototype->returnType);
                const auto* ti = outer_scope.lookup_typedef(extract_name_text(named->name));
                if (ti && !ti->typedef_udims.empty()) return std::nullopt;
            }
            if ((rk == SyntaxKind::StringType) != (string_result != nullptr) ||
                rk == SyntaxKind::RealType || rk == SyntaxKind::ShortRealType || rk == SyntaxKind::RealTimeType)
                return std::nullopt;
        }
        std::string fname = extract_name_text(fd->prototype->name);
        std::optional<ScopeContext> local_scope;
        auto active_scope = [&]() -> const ScopeContext& {
            return local_scope ? *local_scope : outer_scope;
        };
        auto ensure_local_scope = [&]() -> ScopeContext& {
            if (!local_scope) {
                local_scope.emplace();
                local_scope->parent = const_cast<ScopeContext*>(&outer_scope);
            }
            return *local_scope;
        };
        ConstEvalFrame frame;

        auto bind_struct_type = [&](std::string_view nm, const DataTypeSyntax* dt) {
            if (!dt) return;
            if (UhdmNode* ts = resolve_struct_typespec_id(dt, active_scope())) {
                TypeInfo ti{};
                ti.typespec = ts;
                ensure_local_scope().decl_types[std::string(nm)] = ti;
            }
        };

        auto [ret_w, ret_s] = resolve_type_width_const(fd->prototype->returnType, active_scope());
        bind_struct_type(fname, fd->prototype->returnType);
        frame.vars[fname] = ConstBits::zero(ret_w, ret_s);
        if (string_result) ensure_local_scope().string_params[fname] = {};
        auto assign_result = [&](const ExpressionSyntax* expr) {
            auto v = eval_const_string(expr, active_scope(), &frame, depth + 1);
            if (!v) return false;
            ensure_local_scope().string_params[fname] = std::move(*v);
            return true;
        };

        size_t arg_idx = 0;
        if (fd->prototype->portList) {
            const DataTypeSyntax* prev_type = nullptr;
            for (const auto* fp_base : fd->prototype->portList->ports) {
                if (fp_base->kind == SyntaxKind::FunctionPort) {
                    const auto* fp = static_cast<const FunctionPortSyntax*>(fp_base);
                    if (is_non_input_port_dir(fp->direction.kind)) return std::nullopt;
                    const DataTypeSyntax* eff_type = fp->dataType;
                    if (is_empty_implicit_type(eff_type) && fp->direction.is_empty() && prev_type != nullptr) {
                        eff_type = prev_type;
                    } else if (eff_type && !is_empty_implicit_type(eff_type)) {
                        prev_type = eff_type;
                    }
                    if (fp->declarator) {
                        std::string_view pname = fp->declarator->name.value_text();
                        bind_struct_type(pname, eff_type);
                        auto [pw, ps] = resolve_type_width_const(eff_type, active_scope());
                        ConstBits val = ConstBits::zero(pw, ps);
                        if (string_result && arg_idx >= args.size()) return std::nullopt;
                        if (arg_idx < args.size()) {
                            val = args[arg_idx].resize(pw, ps);
                        } else if (fp->declarator->initializer && fp->declarator->initializer->expr) {
                            ConstBits dv;
                            if (try_eval_const_bits(fp->declarator->initializer->expr, active_scope(), &frame, depth + 1, dv))
                                val = dv.resize(pw, ps);
                        }
                        frame.vars[pname] = val;
                        ++arg_idx;
                    }
                }
            }
        }

        int steps = 0;
        static constexpr int kMaxSteps = 500000;
        std::optional<ConstBits> ret_val;
        bool aborted = false;

        auto apply_compound = [&](SyntaxKind k, const ConstBits& lv, const ConstBits& rv) -> ConstBits {
            switch (k) {
                case SyntaxKind::AddAssignmentExpression: return ConstBits::add(lv, rv);
                case SyntaxKind::SubtractAssignmentExpression: return ConstBits::sub(lv, rv);
                case SyntaxKind::MultiplyAssignmentExpression: return ConstBits::mul(lv, rv);
                case SyntaxKind::DivideAssignmentExpression: {
                    if (lv.is_signed && rv.is_signed) {
                        auto q = safe_sdiv(lv.to_i64(), rv.to_i64());
                        return q ? ConstBits::from_i64(*q, lv.width, true) : ConstBits::zero(lv.width, true);
                    }
                    uint64_t ud = rv.to_u64();
                    return ud != 0 ? ConstBits::from_u64(lv.to_u64() / ud, lv.width, lv.is_signed != 0)
                                   : ConstBits::zero(lv.width, lv.is_signed != 0);
                }
                case SyntaxKind::ModAssignmentExpression: {
                    if (lv.is_signed && rv.is_signed) {
                        auto rem = safe_smod(lv.to_i64(), rv.to_i64());
                        return rem ? ConstBits::from_i64(*rem, lv.width, true) : ConstBits::zero(lv.width, true);
                    }
                    uint64_t ud = rv.to_u64();
                    return ud != 0 ? ConstBits::from_u64(lv.to_u64() % ud, lv.width, lv.is_signed != 0)
                                   : ConstBits::zero(lv.width, lv.is_signed != 0);
                }
                case SyntaxKind::AndAssignmentExpression: return ConstBits::bit_and(lv, rv);
                case SyntaxKind::OrAssignmentExpression: return ConstBits::bit_or(lv, rv);
                case SyntaxKind::XorAssignmentExpression: return ConstBits::bit_xor(lv, rv);
                case SyntaxKind::LogicalLeftShiftAssignmentExpression:
                case SyntaxKind::ArithmeticLeftShiftAssignmentExpression: return lv.shl(rv.to_u64());
                case SyntaxKind::LogicalRightShiftAssignmentExpression: return lv.shr(rv.to_u64(), false);
                case SyntaxKind::ArithmeticRightShiftAssignmentExpression: return lv.shr(rv.to_u64(), true);
                default: return rv;
            }
        };

        struct ConstStructLhs {
            std::string base;
            uint32_t lo = 0;
            uint32_t width = 1;
            bool is_signed = false;
            UhdmNode* ts = nullptr;
        };
        auto resolve_struct_lhs = [&](auto&& self_lhs, const ExpressionSyntax* expr) -> std::optional<ConstStructLhs> {
            if (!expr) return std::nullopt;
            if (expr->kind == SyntaxKind::ParenthesizedExpression)
                return self_lhs(self_lhs, static_cast<const ParenthesizedExpressionSyntax*>(expr)->expression);
            if (expr->kind == SyntaxKind::IdentifierName) {
                std::string_view nm = static_cast<const IdentifierNameSyntax*>(expr)->identifier.value_text();
                ConstBits* slot = frame.vars.find(nm);
                if (!slot) return std::nullopt;
                UhdmNode* ts = nullptr;
                std::string key(nm);
                if (const auto* dt = active_scope().lookup_decl_type(key)) ts = dt->typespec;
                return ConstStructLhs{std::move(key), 0u, slot->width, slot->is_signed != 0, ts};
            }
            if (expr->kind == SyntaxKind::MemberAccessExpression) {
                const auto* ma = static_cast<const MemberAccessExpressionSyntax*>(expr);
                auto base = self_lhs(self_lhs, ma->left);
                if (!base) return std::nullopt;
                UhdmNode* ts_id = unwrap_to_struct_typespec(base->ts);
                if (!ts_id && base->ts) {
                    if (auto eit = elem_struct_ts_by_ts_.find(base->ts); eit != elem_struct_ts_by_ts_.end())
                        ts_id = eit->second;
                }
                if (!ts_id) return std::nullopt;
                auto rng = find_struct_member_range(ts_id, ma->name.value_text());
                if (!rng) return std::nullopt;
                auto [hi, lo, mts] = *rng;
                uint32_t mw = hi >= lo ? (hi - lo + 1) : 1u;
                bool ms = mts && mts->get_field_bool("VpiSigned");
                return ConstStructLhs{std::move(base->base), base->lo + lo, mw, ms, mts};
            }
            if (expr->kind == SyntaxKind::ElementSelectExpression) {
                const auto* ese = static_cast<const ElementSelectExpressionSyntax*>(expr);
                auto base = self_lhs(self_lhs, ese->left);
                if (!base || !ese->select || !ese->select->selector) return std::nullopt;
                const SyntaxNode* sel = ese->select->selector;
                if (sel->kind == SyntaxKind::BitSelect) {
                    ConstBits iv;
                    if (!try_eval_const_bits(static_cast<const BitSelectSyntax*>(sel)->expr, active_scope(), &frame, depth + 1, iv))
                        return std::nullopt;
                    int64_t idx = iv.to_i64();
                    if (base->ts) {
                        if (auto pit = packed_dims_by_ts_.find(base->ts); pit != packed_dims_by_ts_.end() && !pit->second.empty()) {
                            const auto& pdims = pit->second;
                            auto [dl, dr] = pdims[0];
                            uint32_t elem_w = 1;
                            UhdmNode* next_ts = nullptr;
                            if (auto eit = elem_struct_ts_by_ts_.find(base->ts); eit != elem_struct_ts_by_ts_.end())
                                next_ts = eit->second;
                            if (pdims.size() > 1) {
                                int64_t w = 1;
                                for (size_t di = 1; di < pdims.size(); ++di) w *= std::abs(pdims[di].first - pdims[di].second) + 1;
                                elem_w = static_cast<uint32_t>(std::max<int64_t>(1, w));
                            } else if (next_ts) {
                                elem_w = static_cast<uint32_t>(std::max<int64_t>(1, typespec_width(next_ts)));
                            }
                            int64_t off = (dl >= dr) ? (idx - dr) : (dr - idx);
                            int64_t cnt = std::max<int64_t>(1, std::abs(dl - dr) + 1);
                            if (off < 0 || off >= cnt) return std::nullopt;
                            return ConstStructLhs{std::move(base->base), base->lo + static_cast<uint32_t>(off) * elem_w, elem_w, false, next_ts};
                        }
                    }
                    if (idx < 0 || static_cast<uint32_t>(idx) >= base->width) return std::nullopt;
                    return ConstStructLhs{std::move(base->base), base->lo + static_cast<uint32_t>(idx), 1u, false, nullptr};
                }
                if (sel->kind == SyntaxKind::SimpleRangeSelect || sel->kind == SyntaxKind::AscendingRangeSelect || sel->kind == SyntaxKind::DescendingRangeSelect) {
                    const auto* rs = static_cast<const RangeSelectSyntax*>(sel);
                    ConstBits lv, rrv;
                    if (!try_eval_const_bits(rs->left, active_scope(), &frame, depth + 1, lv) ||
                        !try_eval_const_bits(rs->right, active_scope(), &frame, depth + 1, rrv)) return std::nullopt;
                    int64_t l = lv.to_i64(), r = rrv.to_i64();
                    int64_t hi, lo;
                    if (sel->kind == SyntaxKind::SimpleRangeSelect) { hi = std::max(l, r); lo = std::min(l, r); }
                    else if (sel->kind == SyntaxKind::AscendingRangeSelect) { lo = l; hi = l + r - 1; }
                    else { hi = l; lo = l - r + 1; }
                    if (lo < 0 || hi < lo || static_cast<uint32_t>(hi) >= base->width) return std::nullopt;
                    return ConstStructLhs{std::move(base->base), base->lo + static_cast<uint32_t>(lo), static_cast<uint32_t>(hi - lo + 1), false, nullptr};
                }
            }
            return std::nullopt;
        };
        auto exec_struct_assign = [&](const ExpressionSyntax* lhs, SyntaxKind ek, const ConstBits& rv) -> bool {
            auto info = resolve_struct_lhs(resolve_struct_lhs, lhs);
            if (!info) return false;
            ConstBits* target = frame.vars.find(info->base);
            if (!target) return false;
            uint32_t hi = info->lo + (info->width > 0 ? info->width - 1 : 0);
            ConstBits cur_slice = target->slice(hi, info->lo).resize(info->width, info->is_signed);
            ConstBits nv = (ek == SyntaxKind::AssignmentExpression) ? rv : apply_compound(ek, cur_slice, rv);
            target->set_slice(hi, info->lo, nv.resize(info->width, info->is_signed));
            return true;
        };

        auto exec_assign_expr = [&](const ExpressionSyntax* e) -> bool {
            if (!e) return true;
            SyntaxKind ek = e->kind;
            if (ek == SyntaxKind::AssignmentExpression || compound_assign_op(ek) != 0) {
                const auto* bin = static_cast<const BinaryExpressionSyntax*>(e);
                if (string_result && bin->left && bin->left->kind == SyntaxKind::IdentifierName &&
                    static_cast<const IdentifierNameSyntax*>(bin->left)->identifier.value_text() == fname)
                    return ek == SyntaxKind::AssignmentExpression && assign_result(bin->right);
                ConstBits rv;
                if (!try_eval_const_bits(bin->right, active_scope(), &frame, depth + 1, rv)) return false;
                if (!bin->left) return false;
                SyntaxKind lk = bin->left->kind;
                if (lk == SyntaxKind::IdentifierName) {
                    std::string_view nm = static_cast<const IdentifierNameSyntax*>(bin->left)->identifier.value_text();
                    if (ConstBits* slot = frame.vars.find(nm)) {
                        ConstBits nv = (ek == SyntaxKind::AssignmentExpression)
                            ? rv : apply_compound(ek, *slot, rv);
                        *slot = nv.resize(slot->width, slot->is_signed != 0);
                    } else {
                        return false;  // write to a non-local variable: not a constant function
                    }
                    return true;
                }
                if (lk == SyntaxKind::ElementSelectExpression) {
                    const auto* ese0 = static_cast<const ElementSelectExpressionSyntax*>(bin->left);
                    if (ek == SyntaxKind::AssignmentExpression && ese0->left && ese0->left->kind == SyntaxKind::IdentifierName &&
                        ese0->select && ese0->select->selector && ese0->select->selector->kind == SyntaxKind::BitSelect) {
                        std::string_view bname = static_cast<const IdentifierNameSyntax*>(ese0->left)->identifier.value_text();
                        if (LocalConstArray* arr = frame.arrays.find(bname); arr && arr->dims.size() == 1) {
                            ConstBits iv;
                            if (!try_eval_const_bits(static_cast<const BitSelectSyntax*>(ese0->select->selector)->expr, active_scope(), &frame, depth + 1, iv))
                                return false;
                            if (auto lin = arr->linear_index_1d(iv.to_i64()))
                                arr->elems[*lin] = rv.resize(arr->elem_width, arr->is_signed);
                            return true;
                        }
                    }
                } else if (lk == SyntaxKind::IdentifierSelectName) {
                    const auto* isn0 = static_cast<const IdentifierSelectNameSyntax*>(bin->left);
                    if (ek == SyntaxKind::AssignmentExpression && isn0->selectors.size() == 1 && isn0->selectors[0] &&
                        isn0->selectors[0]->selector && isn0->selectors[0]->selector->kind == SyntaxKind::BitSelect) {
                        std::string_view bname = isn0->identifier.value_text();
                        if (LocalConstArray* arr = frame.arrays.find(bname); arr && arr->dims.size() == 1) {
                            ConstBits iv;
                            if (!try_eval_const_bits(static_cast<const BitSelectSyntax*>(isn0->selectors[0]->selector)->expr, active_scope(), &frame, depth + 1, iv))
                                return false;
                            if (auto lin = arr->linear_index_1d(iv.to_i64()))
                                arr->elems[*lin] = rv.resize(arr->elem_width, arr->is_signed);
                            return true;
                        }
                    }
                }
                if (lk == SyntaxKind::MemberAccessExpression) {
                    return exec_struct_assign(bin->left, ek, rv);
                }
                if (lk == SyntaxKind::IdentifierSelectName || lk == SyntaxKind::ElementSelectExpression) {
                    const ElementSelectSyntax* sel_stk[8];
                    std::vector<const ElementSelectSyntax*> sel_vec;
                    const ElementSelectSyntax** sels = sel_stk;
                    size_t sel_count = 0;
                    auto push_sel = [&](const ElementSelectSyntax* s) {
                        if (sel_vec.empty()) {
                            if (sel_count < 8) { sel_stk[sel_count++] = s; return; }
                            sel_vec.assign(sel_stk, sel_stk + sel_count);
                        }
                        sel_vec.push_back(s);
                        sels = sel_vec.data();
                        sel_count = sel_vec.size();
                    };

                    std::string_view bname;
                    if (lk == SyntaxKind::IdentifierSelectName) {
                        const auto* isn = static_cast<const IdentifierSelectNameSyntax*>(bin->left);
                        bname = isn->identifier.value_text();
                        for (const auto* s : isn->selectors) push_sel(s);
                    } else {
                        const ExpressionSyntax* cur = bin->left;
                        while (cur && cur->kind == SyntaxKind::ElementSelectExpression) {
                            const auto* ese = static_cast<const ElementSelectExpressionSyntax*>(cur);
                            push_sel(ese->select);
                            cur = ese->left;
                        }
                        std::reverse(sels, sels + sel_count);
                        if (!cur || cur->kind != SyntaxKind::IdentifierName)
                            return exec_struct_assign(bin->left, ek, rv);
                        bname = static_cast<const IdentifierNameSyntax*>(cur)->identifier.value_text();
                    }
                    ConstBits* target = nullptr;
                    size_t sel_idx = 0;
                    if (LocalConstArray* arr = frame.arrays.find(bname)) {
                        size_t nd = arr->dims.size();
                        if (sel_count < nd) return false;
                        int64_t idx_stk[8];
                        std::vector<int64_t> idx_vec;
                        int64_t* idxs = idx_stk;
                        if (nd > 8) { idx_vec.resize(nd); idxs = idx_vec.data(); }
                        for (size_t i = 0; i < nd; ++i) {
                            if (!sels[i] || !sels[i]->selector || sels[i]->selector->kind != SyntaxKind::BitSelect)
                                return false;
                            ConstBits iv;
                            if (!try_eval_const_bits(static_cast<const BitSelectSyntax*>(sels[i]->selector)->expr, active_scope(), &frame, depth + 1, iv))
                                return false;
                            idxs[i] = iv.to_i64();
                        }
                        auto lin = arr->linear_index(std::span<const int64_t>(idxs, nd));
                        if (!lin) return true; // OOB write is no-op per IEEE 1800
                        target = &arr->elems[*lin];
                        sel_idx = nd;
                    } else if (ConstBits* v = frame.vars.find(bname)) {
                        target = v;
                    } else {
                        return false;
                    }
                    if (sel_idx == sel_count) {
                        ConstBits nv = (ek == SyntaxKind::AssignmentExpression)
                            ? rv : apply_compound(ek, *target, rv);
                        *target = nv.resize(target->width, target->is_signed != 0);
                        return true;
                    }
                    if (sel_idx + 1 == sel_count) {
                        const auto* s = sels[sel_idx] ? sels[sel_idx]->selector : nullptr;
                        if (!s) return false;
                        if (s->kind == SyntaxKind::BitSelect) {
                            ConstBits iv;
                            if (!try_eval_const_bits(static_cast<const BitSelectSyntax*>(s)->expr, active_scope(), &frame, depth + 1, iv))
                                return false;
                            int64_t idx = iv.to_i64();
                            if (idx >= 0 && static_cast<uint32_t>(idx) < target->width) {
                                bool cur_b = target->get_bit(static_cast<uint32_t>(idx));
                                ConstBits cur_v = ConstBits::from_u64(cur_b ? 1u : 0u, 1, false);
                                ConstBits nv = (ek == SyntaxKind::AssignmentExpression)
                                    ? rv : apply_compound(ek, cur_v, rv);
                                target->set_bit(static_cast<uint32_t>(idx), nv.get_bit(0));
                            }
                            return true;
                        }
                        if (s->kind == SyntaxKind::SimpleRangeSelect) {
                            const auto* rs = static_cast<const RangeSelectSyntax*>(s);
                            ConstBits lv, rrv;
                            if (!try_eval_const_bits(rs->left, active_scope(), &frame, depth + 1, lv) ||
                                !try_eval_const_bits(rs->right, active_scope(), &frame, depth + 1, rrv)) return false;
                            int64_t hi = std::max(lv.to_i64(), rrv.to_i64());
                            int64_t lo = std::min(lv.to_i64(), rrv.to_i64());
                            if (lo >= 0) target->set_slice(static_cast<uint32_t>(hi), static_cast<uint32_t>(lo), rv);
                            return true;
                        }
                        if (s->kind == SyntaxKind::AscendingRangeSelect || s->kind == SyntaxKind::DescendingRangeSelect) {
                            const auto* rs = static_cast<const RangeSelectSyntax*>(s);
                            ConstBits bv, wv;
                            if (!try_eval_const_bits(rs->left, active_scope(), &frame, depth + 1, bv) ||
                                !try_eval_const_bits(rs->right, active_scope(), &frame, depth + 1, wv) || wv.to_i64() <= 0) return false;
                            int64_t base = bv.to_i64(), sw = wv.to_i64();
                            int64_t lo = (s->kind == SyntaxKind::AscendingRangeSelect) ? base : (base - sw + 1);
                            int64_t hi = lo + sw - 1;
                            if (lo >= 0) target->set_slice(static_cast<uint32_t>(hi), static_cast<uint32_t>(lo), rv);
                            return true;
                        }
                    }
                    return false;
                }
            }
            if (ek == SyntaxKind::PostincrementExpression || ek == SyntaxKind::UnaryPreincrementExpression ||
                ek == SyntaxKind::PostdecrementExpression || ek == SyntaxKind::UnaryPredecrementExpression) {
                const ExpressionSyntax* opnd = (ek == SyntaxKind::PostincrementExpression || ek == SyntaxKind::PostdecrementExpression)
                    ? static_cast<const PostfixUnaryExpressionSyntax*>(e)->operand
                    : static_cast<const PrefixUnaryExpressionSyntax*>(e)->operand;
                if (opnd && opnd->kind == SyntaxKind::IdentifierName) {
                    std::string_view nm = static_cast<const IdentifierNameSyntax*>(opnd)->identifier.value_text();
                    bool inc = (ek == SyntaxKind::PostincrementExpression || ek == SyntaxKind::UnaryPreincrementExpression);
                    if (ConstBits* slot = frame.vars.find(nm)) {
                        ConstBits one = ConstBits::from_u64(1, slot->width, slot->is_signed != 0);
                        *slot = inc ? ConstBits::add(*slot, one) : ConstBits::sub(*slot, one);
                    } else {
                        return false;  // ++/-- on a non-local variable: not a constant function
                    }
                    return true;
                }
                // A member or select update needs lvalue writeback into the frame.
                return false;
            }
            // Standalone calls may perform I/O or modify state. Preserve the
            // runtime call whenever this interpreter did not execute the effect.
            return false;
        };

        auto exec_stmt = [&](auto&& self, const SyntaxNode* item) -> ConstFlow {
            if (!item) return ConstFlow::Normal;
            if (++steps > kMaxSteps) { aborted = true; return ConstFlow::Abort; }
            switch (item->kind) {
                case SyntaxKind::EmptyStatement:
                    return ConstFlow::Normal;
                case SyntaxKind::PortDeclaration: {
                    const auto* pd = static_cast<const PortDeclarationSyntax*>(item);
                    const DataTypeSyntax* dt = nullptr;
                    if (pd->header && pd->header->kind == SyntaxKind::VariablePortHeader) {
                        const auto* vh = static_cast<const VariablePortHeaderSyntax*>(pd->header);
                        if (is_non_input_port_dir(vh->direction.kind)) { aborted = true; return ConstFlow::Abort; }
                        dt = vh->dataType;
                    } else if (pd->header && pd->header->kind == SyntaxKind::NetPortHeader) {
                        const auto* nh = static_cast<const NetPortHeaderSyntax*>(pd->header);
                        if (is_non_input_port_dir(nh->direction.kind)) { aborted = true; return ConstFlow::Abort; }
                        dt = nh->dataType;
                    }
                    auto [pw, ps] = resolve_type_width_const(dt, active_scope());
                    for (const auto* d : pd->declarators) {
                        std::string_view pname = d->name.value_text();
                        bind_struct_type(pname, dt);
                        ConstBits val = ConstBits::zero(pw, ps);
                        if (arg_idx < args.size()) val = args[arg_idx].resize(pw, ps);
                        frame.vars[pname] = val;
                        ++arg_idx;
                    }
                    return ConstFlow::Normal;
                }
                case SyntaxKind::DataDeclaration: {
                    const auto* dd = static_cast<const DataDeclarationSyntax*>(item);
                    // A fresh constant frame cannot represent state shared by calls.
                    for (const auto& modifier : dd->modifiers)
                        if (modifier.kind == TokenKind::StaticKeyword) { aborted = true; return ConstFlow::Abort; }
                    auto [vw, vs] = resolve_type_width_const(dd->type, active_scope());
                    for (const auto* d : dd->declarators) {
                        std::string_view vname = d->name.value_text();
                        if (!d->dimensions.empty()) {
                            LocalConstArray arr;
                            arr.elem_width = vw;
                            arr.is_signed = vs;
                            std::vector<std::pair<int64_t, int64_t>> rngs;
                            for (const auto* dim : d->dimensions) {
                                if (auto rng = eval_dim_range(dim, active_scope())) rngs.push_back(*rng);
                                else { aborted = true; return ConstFlow::Abort; }
                            }
                            arr.dims.resize(rngs.size());
                            int64_t stride = 1;
                            for (size_t i = rngs.size(); i-- > 0;) {
                                int64_t l = rngs[i].first, r = rngs[i].second;
                                int64_t len = std::abs(l - r) + 1;
                                arr.dims[i] = ArrayDimInfo::Dim{l, r, std::min(l, r), len, stride};
                                stride *= len;
                                if (stride > 65536) { aborted = true; return ConstFlow::Abort; }
                            }
                            arr.init_dim0_bounds();
                            arr.elems.assign(static_cast<size_t>(stride), ConstBits::zero(vw, vs));
                            frame.arrays[vname] = std::move(arr);
                        } else {
                            bind_struct_type(vname, dd->type);
                            ConstBits init_v = ConstBits::zero(vw, vs);
                            if (d->initializer && d->initializer->expr) {
                                ConstBits iv;
                                if (try_eval_const_bits(d->initializer->expr, active_scope(), &frame, depth + 1, iv))
                                    init_v = iv.resize(vw, vs);
                            }
                            frame.vars[vname] = init_v;
                        }
                    }
                    return ConstFlow::Normal;
                }
                case SyntaxKind::ParameterDeclarationStatement: {
                    const auto* pds = static_cast<const ParameterDeclarationStatementSyntax*>(item);
                    if (pds->parameter && pds->parameter->kind == SyntaxKind::ParameterDeclaration) {
                        const auto* pd = static_cast<const ParameterDeclarationSyntax*>(pds->parameter);
                        auto& ls = ensure_local_scope();
                        for (const auto* d : pd->declarators) {
                            std::string pn(d->name.value_text());
                            if (d->initializer && d->initializer->expr) {
                                if (auto sv = eval_const_string(d->initializer->expr, ls)) {
                                    ls.string_params[pn] = *sv;
                                } else {
                                    ConstBits v;
                                    if (try_eval_const_bits(d->initializer->expr, ls, &frame, depth + 1, v)) {
                                        ls.params[pn] = v.to_i64();
                                        ls.wide_params[pn] = v;
                                        frame.param_cache.clear();
                                    }
                                }
                            }
                        }
                    }
                    return ConstFlow::Normal;
                }
                case SyntaxKind::SequentialBlockStatement: {
                    const auto* blk = static_cast<const BlockStatementSyntax*>(item);
                    for (const auto* sub : blk->items) {
                        ConstFlow fl = self(self, sub);
                        if (fl != ConstFlow::Normal) return fl;
                    }
                    return ConstFlow::Normal;
                }
                case SyntaxKind::ReturnStatement: {
                    const auto* rs = static_cast<const ReturnStatementSyntax*>(item);
                    if (string_result) {
                        if (rs->returnValue && !assign_result(rs->returnValue)) { aborted = true; return ConstFlow::Abort; }
                        return ConstFlow::Return;
                    }
                    if (rs->returnValue) {
                        ConstBits rv;
                        if (!try_eval_const_bits(rs->returnValue, active_scope(), &frame, depth + 1, rv)) { aborted = true; return ConstFlow::Abort; }
                        ret_val = rv.resize(ret_w, ret_s);
                    } else {
                        ret_val = frame.vars[fname];
                    }
                    return ConstFlow::Return;
                }
                case SyntaxKind::JumpStatement: {
                    const auto* js = static_cast<const JumpStatementSyntax*>(item);
                    return js->breakOrContinue.kind == TokenKind::BreakKeyword ? ConstFlow::Break : ConstFlow::Continue;
                }
                    case SyntaxKind::ExpressionStatement: {
                    const auto* es = static_cast<const ExpressionStatementSyntax*>(item);
                    if (!exec_assign_expr(es->expr)) { aborted = true; return ConstFlow::Abort; }
                    return ConstFlow::Normal;
                }
                case SyntaxKind::ConditionalStatement: {
                    const auto* cs = static_cast<const ConditionalStatementSyntax*>(item);
                    auto* c0 = cs->predicate ? cs->predicate->conditions.first_node() : nullptr;
                    ConstBits cv;
                    if (!c0 || !try_eval_const_bits(c0->expr, active_scope(), &frame, depth + 1, cv)) { aborted = true; return ConstFlow::Abort; }
                    if (cv.is_nonzero()) return self(self, cs->statement);
                    if (cs->elseClause && cs->elseClause->clause) return self(self, cs->elseClause->clause);
                    return ConstFlow::Normal;
                }
                case SyntaxKind::CaseStatement: {
                    const auto* cs = static_cast<const CaseStatementSyntax*>(item);
                    ConstBits sel;
                    if (!try_eval_const_bits(cs->expr, active_scope(), &frame, depth + 1, sel)) { aborted = true; return ConstFlow::Abort; }
                    const SyntaxNode* def_stmt = nullptr;
                    for (const auto* ci : cs->items) {
                        if (ci->kind == SyntaxKind::DefaultCaseItem) {
                            def_stmt = static_cast<const DefaultCaseItemSyntax*>(ci)->clause;
                        } else if (ci->kind == SyntaxKind::StandardCaseItem) {
                            const auto* sci = static_cast<const StandardCaseItemSyntax*>(ci);
                            bool hit = false;
                            for (const auto* e : sci->expressions) {
                                if (e->kind == SyntaxKind::ValueRangeExpression) {
                                    const auto* vre = static_cast<const ValueRangeExpressionSyntax*>(e);
                                    ConstBits lv, rv;
                                    if (try_eval_const_bits(vre->left, active_scope(), &frame, depth + 1, lv) &&
                                        try_eval_const_bits(vre->right, active_scope(), &frame, depth + 1, rv) &&
                                        ConstBits::cmp(sel, lv) >= 0 && ConstBits::cmp(sel, rv) <= 0) {
                                        hit = true; break;
                                    }
                                } else {
                                    ConstBits ev;
                                    if (try_eval_const_bits(e, active_scope(), &frame, depth + 1, ev) && ConstBits::cmp(sel, ev) == 0) {
                                        hit = true; break;
                                    }
                                }
                            }
                            if (hit) return self(self, sci->clause);
                        }
                    }
                    if (def_stmt) return self(self, def_stmt);
                    return ConstFlow::Normal;
                }
                case SyntaxKind::ForLoopStatement: {
                    const auto* fl = static_cast<const ForLoopStatementSyntax*>(item);
                    for (const auto* init_n : fl->initializers) {
                        if (init_n->kind == SyntaxKind::ForVariableDeclaration) {
                            const auto* fvd = static_cast<const ForVariableDeclarationSyntax*>(init_n);
                            auto [vw, vs] = resolve_type_width_const(fvd->type, active_scope());
                            ConstBits v = ConstBits::zero(vw, vs);
                            if (fvd->declarator && fvd->declarator->initializer && fvd->declarator->initializer->expr) {
                                ConstBits iv;
                                if (try_eval_const_bits(fvd->declarator->initializer->expr, active_scope(), &frame, depth + 1, iv))
                                    v = iv.resize(vw, vs);
                            }
                            if (fvd->declarator) frame.vars[fvd->declarator->name.value_text()] = v;
                        } else {
                            if (!exec_assign_expr(static_cast<const ExpressionSyntax*>(init_n))) {
                                aborted = true; return ConstFlow::Abort;
                            }
                        }
                    }
                    while (steps < kMaxSteps) {
                        if (fl->stopExpr) {
                            ConstBits c;
                            if (!try_eval_const_bits(fl->stopExpr, active_scope(), &frame, depth + 1, c)) { aborted = true; return ConstFlow::Abort; }
                            if (!c.is_nonzero()) break;
                        }
                        ConstFlow bf = self(self, fl->statement);
                        if (bf == ConstFlow::Abort) return ConstFlow::Abort;
                        if (bf == ConstFlow::Return) return ConstFlow::Return;
                        if (bf == ConstFlow::Break) break;
                        for (const auto* st : fl->steps) {
                            if (!exec_assign_expr(st)) { aborted = true; return ConstFlow::Abort; }
                        }
                    }
                    return aborted ? ConstFlow::Abort : ConstFlow::Normal;
                }
                case SyntaxKind::ForeachLoopStatement: {
                    const auto* fe = static_cast<const ForeachLoopStatementSyntax*>(item);
                    if (!fe->loopList || !fe->loopList->arrayName ||
                        fe->loopList->arrayName->kind != SyntaxKind::IdentifierName) { aborted = true; return ConstFlow::Abort; }
                    const std::string an(static_cast<const IdentifierNameSyntax*>(fe->loopList->arrayName)->identifier.value_text());
                    std::vector<std::pair<int64_t, int64_t>> dims;
                    if (const auto* ad = active_scope().lookup_array_dims(an))
                        for (const auto& d : ad->dims) dims.emplace_back(d.left, d.right);
                    if (const auto* dt = active_scope().lookup_decl_type(an)) {
                        if (!dt->packed_dims.empty()) for (const auto& d : dt->packed_dims) dims.push_back(d);
                        else dims.emplace_back(dt->has_explicit_range ? dt->left : dt->width - 1, dt->has_explicit_range ? dt->right : 0);
                    } else if (dims.empty()) { aborted = true; return ConstFlow::Abort; }
                    std::vector<std::string> vars;
                    for (const auto* lv : fe->loopList->loopVariables) vars.push_back(lv ? extract_name_text(lv) : std::string());
                    ConstFlow result = ConstFlow::Normal;
                    std::function<bool(size_t)> run = [&](size_t lvl) -> bool {
                        if (lvl >= vars.size() || lvl >= dims.size()) {
                            ConstFlow bf = self(self, fe->statement);
                            if (bf == ConstFlow::Abort || bf == ConstFlow::Return) { result = bf; return false; }
                            return bf != ConstFlow::Break;
                        }
                        if (vars[lvl].empty()) return run(lvl + 1);  // skipped dimension: not iterated
                        const auto [l, r] = dims[lvl];
                        const int64_t stp = l <= r ? 1 : -1;
                        for (int64_t i = l;; i += stp) {
                            if (!vars[lvl].empty()) frame.vars[vars[lvl]] = ConstBits::from_i64(i, 32, true);
                            if (!run(lvl + 1)) return false;
                            if (i == r) break;
                        }
                        return true;
                    };
                    run(0);
                    return aborted ? ConstFlow::Abort : result;
                }
                case SyntaxKind::LoopStatement: {
                    const auto* lp = static_cast<const LoopStatementSyntax*>(item);
                    if (lp->repeatOrWhile.kind == TokenKind::WhileKeyword) {
                        while (steps < kMaxSteps) {
                            auto c = eval_const_bits(lp->expr, active_scope(), &frame, depth + 1);
                            if (!c) { aborted = true; return ConstFlow::Abort; }
                            if (!c->is_nonzero()) break;
                            ConstFlow bf = self(self, lp->statement);
                            if (bf == ConstFlow::Abort) return ConstFlow::Abort;
                            if (bf == ConstFlow::Return) return ConstFlow::Return;
                            if (bf == ConstFlow::Break) break;
                        }
                    } else if (auto cnt = eval_const_bits(lp->expr, active_scope(), &frame, depth + 1)) {
                        int64_t n = cnt->to_i64();
                        for (int64_t k = 0; k < n && steps < kMaxSteps; ++k) {
                            ConstFlow bf = self(self, lp->statement);
                            if (bf == ConstFlow::Abort) return ConstFlow::Abort;
                            if (bf == ConstFlow::Return) return ConstFlow::Return;
                            if (bf == ConstFlow::Break) break;
                        }
                    }
                    return aborted ? ConstFlow::Abort : ConstFlow::Normal;
                }
                case SyntaxKind::DoWhileStatement: {
                    const auto* dw = static_cast<const DoWhileStatementSyntax*>(item);
                    while (steps < kMaxSteps) {
                        ConstFlow bf = self(self, dw->statement);
                        if (bf == ConstFlow::Abort) return ConstFlow::Abort;
                        if (bf == ConstFlow::Return) return ConstFlow::Return;
                        if (bf == ConstFlow::Break) break;
                        auto c = eval_const_bits(dw->expr, active_scope(), &frame, depth + 1);
                        if (!c || !c->is_nonzero()) break;
                    }
                    return aborted ? ConstFlow::Abort : ConstFlow::Normal;
                }
                default:
                    // An unexecuted statement (including randcase) can
                    // change both the result and observable runtime state.
                    aborted = true;
                    return ConstFlow::Abort;
            }
        };
        for (const auto* item : fd->items) {
            ConstFlow fl = exec_stmt(exec_stmt, item);
            if (fl == ConstFlow::Abort || fl == ConstFlow::Return) break;
        }
        if (aborted) return std::nullopt;
        if (string_result) {
            if (arg_idx != args.size()) return std::nullopt;
            *string_result = ensure_local_scope().string_params.at(fname);
        }
        return ret_val.has_value() ? ret_val : std::optional<ConstBits>(frame.vars[fname].resize(ret_w, ret_s));
    }

    std::optional<int64_t> eval_const_func(const FunctionDeclarationSyntax* fd,
                                           const std::vector<int64_t>& args,
                                           const ScopeContext& outer_scope,
                                           int depth) {
        if (depth > 16 || eval_const_depth_ > 16) return std::nullopt;
        std::vector<ConstBits> bargs;
        bargs.reserve(args.size());
        for (int64_t a : args) bargs.push_back(ConstBits::from_i64(a, 32, true));
        if (auto r = eval_const_func_bits(fd, bargs, outer_scope, depth))
            return r->to_i64();
        return std::nullopt;
    }

    void add_error(std::string msg) {
        db_.add_elaboration_error(msg);
        errors_.push_back(std::move(msg));
    }

    UhdmNode* get_signed_const_ts() {
        if (signed_const_ts_) return signed_const_ts_;
        UhdmNode* ts = db_.create(UhdmObjectType::LogicTypespec);
        ts->parent = design_;
        ts->set_bool("VpiSigned", true);
        signed_const_ts_ = ts;
        return ts;
    }

    UhdmNode* get_unsigned_const_ts() {
        if (unsigned_const_ts_) return unsigned_const_ts_;
        UhdmNode* ts = db_.create(UhdmObjectType::LogicTypespec);
        ts->parent = design_;
        ts->set_bool("VpiSigned", false);
        unsigned_const_ts_ = ts;
        return ts;
    }

    UhdmNode* make_bits_const(const ConstBits& bv) {
        UhdmNode* c = db_.create(UhdmObjectType::Constant);
        c->set_int("VpiSize", static_cast<int64_t>(bv.width));
        if (bv.is_signed) {
            c->set_ref("Typespec", get_signed_const_ts());
        }
        if (bv.width <= 32 && bv.is_signed) {
            int64_t v = bv.to_i64();
            c->set_int("VpiConstType", UhdmVpi::VpiIntConst);
            c->set_string("VpiValue", "INT:" + std::to_string(v));
            c->set_string("VpiDecompile", std::to_string(v));
        } else {
            std::string hx = bv.to_hex_string();
            c->set_int("VpiConstType", UhdmVpi::VpiHexConst);
            c->set_string("VpiValue", "HEX:" + hx);
            c->set_string("VpiDecompile", std::to_string(bv.width) + "'h" + hx);
        }
        return c;
    }

    static UhdmNode* unwrap_ref_typespec(UhdmNode* ts) noexcept {
        for (int i = 0; i < 8 && ts; ++i) {
            if (ts->object_type() == UhdmObjectType::RefTypespec) {
                ts = ts->get_field_ref("Actual_typespec");
            } else {
                break;
            }
        }
        return ts;
    }

    static std::optional<int64_t> parse_const_node_i64(const UhdmNode* c) {
        if (!c) return std::nullopt;
        std::string v = c->get_field_string("VpiValue");
        auto colon = v.find(':');
        if (colon == std::string::npos) return std::nullopt;
        std::string_view prefix(v.data(), colon);
        std::string_view rest(v.data() + colon + 1, v.size() - colon - 1);
        if (prefix == "INT" || prefix == "UINT" || prefix == "DEC") {
            bool neg = !rest.empty() && rest[0] == '-';
            if (neg) rest.remove_prefix(1);
            if (auto u = parse_int_text(rest)) return neg ? -(*u) : *u;
        } else if (prefix == "HEX") {
            uint64_t acc = 0;
            for (char ch : rest) {
                if (ch == '_') continue;
                char lc = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
                if (lc >= '0' && lc <= '9') acc = (acc << 4) | static_cast<uint64_t>(lc - '0');
                else if (lc >= 'a' && lc <= 'f') acc = (acc << 4) | static_cast<uint64_t>(lc - 'a' + 10);
                else return std::nullopt;
            }
            return static_cast<int64_t>(acc);
        }
        return std::nullopt;
    }

    static int64_t typespec_width(UhdmNode* ts, int depth = 0) {
        ts = unwrap_ref_typespec(ts);
        if (!ts || depth > 12) return 1;
        switch (ts->object_type()) {
            case UhdmObjectType::ByteTypespec: return 8;
            case UhdmObjectType::ShortIntTypespec: return 16;
            case UhdmObjectType::IntTypespec:
            case UhdmObjectType::IntegerTypespec: return 32;
            case UhdmObjectType::LongIntTypespec:
            case UhdmObjectType::TimeTypespec: return 64;
            case UhdmObjectType::EnumTypespec: {
                if (UhdmNode* bts = ts->get_field_ref("Base_typespec"))
                    return typespec_width(bts, depth + 1);
                return 32;
            }
            case UhdmObjectType::StructTypespec: {
                int64_t total = 0;
                for (UhdmNode* m : ts->get_field_list("Members")) {
                    total += typespec_width(m->get_field_ref("Typespec"), depth + 1);
                }
                return std::max<int64_t>(1, total);
            }
            case UhdmObjectType::UnionTypespec: {
                int64_t best = 1;
                for (UhdmNode* m : ts->get_field_list("Members")) {
                    best = std::max(best, typespec_width(m->get_field_ref("Typespec"), depth + 1));
                }
                return best;
            }
            case UhdmObjectType::ArrayTypespec: {
                int64_t ew = typespec_width(ts->get_field_ref("Elem_typespec"), depth + 1);
                for (UhdmNode* r : ts->get_field_list("Ranges")) {
                    auto lv = parse_const_node_i64(r->get_field_ref("Left_expr"));
                    auto rv = parse_const_node_i64(r->get_field_ref("Right_expr"));
                    if (lv && rv) ew *= (std::abs(*lv - *rv) + 1);
                }
                return std::max<int64_t>(1, ew);
            }
            default: {
                auto ranges = ts->get_field_list("Ranges");
                if (ranges.empty()) return 1;
                int64_t total = 1;
                for (UhdmNode* r : ranges) {
                    auto lv = parse_const_node_i64(r->get_field_ref("Left_expr"));
                    auto rv = parse_const_node_i64(r->get_field_ref("Right_expr"));
                    if (lv && rv) total *= (std::abs(*lv - *rv) + 1);
                }
                return std::max<int64_t>(1, total);
            }
        }
    }

    static bool typespec_is_signed(UhdmNode* ts, int depth = 0) {
        ts = unwrap_ref_typespec(ts);
        if (!ts || depth > 8) return false;
        if (ts->object_type() == UhdmObjectType::EnumTypespec) {
            if (UhdmNode* bts = ts->get_field_ref("Base_typespec"))
                return typespec_is_signed(bts, depth + 1);
        }
        return ts->get_field_bool("VpiSigned");
    }

    bool collect_dotted_parts_eval(const ExpressionSyntax* expr, const ScopeContext& scope, std::vector<std::string>& out) {
        if (!expr) return false;
        if (expr->kind == SyntaxKind::RootScope) {
            out.emplace_back("$root");
            return true;
        }
        if (expr->kind == SyntaxKind::SystemName &&
            static_cast<const SystemNameSyntax*>(expr)->systemIdentifier.value_text() == "$root") {
            out.emplace_back("$root");
            return true;
        }
        if (expr->kind == SyntaxKind::IdentifierName) {
            out.emplace_back(static_cast<const IdentifierNameSyntax*>(expr)->identifier.value_text());
            return true;
        }
        if (expr->kind == SyntaxKind::IdentifierSelectName) {
            const auto* isn = static_cast<const IdentifierSelectNameSyntax*>(expr);
            std::string name(isn->identifier.value_text());
            // Interface arrays and generate/instance arrays (a scope name, not a declared variable) keep a
            // constant index in the path element (`gblk[1]`), so codegen can pick the indexed child scope.
            if (!scope.lookup_iface_array(name) && !scope.is_gen_array(name)) return false;
            for (const auto* sel : isn->selectors) {
                if (sel && sel->selector && sel->selector->kind == SyntaxKind::BitSelect) {
                    if (auto iv = eval_const(static_cast<const BitSelectSyntax*>(sel->selector)->expr, scope)) {
                        name += "[" + std::to_string(*iv) + "]";
                        continue;
                    }
                }
                return false;
            }
            out.push_back(std::move(name));
            return true;
        }
        if (expr->kind == SyntaxKind::ElementSelectExpression) {
            const auto* es = static_cast<const ElementSelectExpressionSyntax*>(expr);
            if (!collect_dotted_parts_eval(es->left, scope, out) || out.empty()) return false;
            if (!scope.lookup_iface_array(out.back()) && !scope.is_gen_array(out.back())) return false;
            if (es->select && es->select->selector && es->select->selector->kind == SyntaxKind::BitSelect) {
                if (auto iv = eval_const(static_cast<const BitSelectSyntax*>(es->select->selector)->expr, scope)) {
                    out.back() += "[" + std::to_string(*iv) + "]";
                    return true;
                }
            }
            return false;
        }
        if (expr->kind == SyntaxKind::MemberAccessExpression) {
            const auto* ma = static_cast<const MemberAccessExpressionSyntax*>(expr);
            if (!collect_dotted_parts_eval(ma->left, scope, out)) return false;
            out.emplace_back(ma->name.value_text());
            return true;
        }
        if (expr->kind == SyntaxKind::ScopedName) {
            const auto* sn = static_cast<const ScopedNameSyntax*>(expr);
            if (sn->separator.kind != TokenKind::Dot) return false;
            if (!collect_dotted_parts_eval(sn->left, scope, out)) return false;
            return collect_dotted_parts_eval(sn->right, scope, out);
        }
        return false;
    }

    static bool collect_dotted_parts(const ExpressionSyntax* expr, std::vector<std::string>& out) {
        if (!expr) return false;
        if (expr->kind == SyntaxKind::RootScope) {
            out.emplace_back("$root");
            return true;
        }
        if (expr->kind == SyntaxKind::SystemName &&
            static_cast<const SystemNameSyntax*>(expr)->systemIdentifier.value_text() == "$root") {
            out.emplace_back("$root");
            return true;
        }
        if (expr->kind == SyntaxKind::IdentifierName) {
            out.emplace_back(static_cast<const IdentifierNameSyntax*>(expr)->identifier.value_text());
            return true;
        }
        if (expr->kind == SyntaxKind::MemberAccessExpression) {
            const auto* ma = static_cast<const MemberAccessExpressionSyntax*>(expr);
            if (!collect_dotted_parts(ma->left, out)) return false;
            out.emplace_back(ma->name.value_text());
            return true;
        }
        if (expr->kind == SyntaxKind::ScopedName) {
            const auto* sn = static_cast<const ScopedNameSyntax*>(expr);
            if (sn->separator.kind != TokenKind::Dot) return false;
            if (!collect_dotted_parts(sn->left, out)) return false;
            return collect_dotted_parts(sn->right, out);
        }
        return false;
    }

    static std::string join_dotted(const std::vector<std::string>& parts) {
        std::string full;
        for (size_t i = 0; i < parts.size(); ++i) {
            if (i > 0) full.push_back('.');
            full.append(parts[i]);
        }
        return full;
    }

    bool fill_const_array_pattern(
        const ExpressionSyntax* expr,
        uint32_t elem_w,
        bool elem_s,
        UhdmNode* elem_struct_ts,
        const std::vector<ArrayDimInfo::Dim>& dims,
        size_t dim_idx,
        size_t base_off,
        std::vector<ConstBits>& elems,
        const ScopeContext& scope) {
        if (!expr) return false;
        while (expr->kind == SyntaxKind::ParenthesizedExpression) {
            expr = static_cast<const ParenthesizedExpressionSyntax*>(expr)->expression;
            if (!expr) return false;
        }
        if (dim_idx >= dims.size()) {
            if (elem_struct_ts) {
                if (auto st = eval_const_struct_by_ts(elem_struct_ts, expr, scope, 0)) {
                    if (base_off < elems.size())
                        elems[base_off] = st->first.resize(elem_w, elem_s);
                    return true;
                }
            }
            if (auto bv = eval_const_bits(expr, scope, nullptr, 0)) {
                if (base_off < elems.size())
                    elems[base_off] = bv->resize(elem_w, elem_s);
                return true;
            }
            return false;
        }
        size_t dim_len = static_cast<size_t>(std::max<int64_t>(1, dims[dim_idx].length));
        size_t stride = static_cast<size_t>(std::max<int64_t>(1, dims[dim_idx].stride));
        if (expr->kind != SyntaxKind::AssignmentPatternExpression) return false;
        const auto* ap = static_cast<const AssignmentPatternExpressionSyntax*>(expr);
        if (!ap->pattern) return false;
        if (ap->pattern->kind == SyntaxKind::SimpleAssignmentPattern) {
            const auto* sap = static_cast<const SimpleAssignmentPatternSyntax*>(ap->pattern);
            bool ok = true;
            size_t i = 0;
            for (const auto* item : sap->items) {
                if (i >= dim_len) break;
                if (!fill_const_array_pattern(item, elem_w, elem_s, elem_struct_ts, dims, dim_idx + 1, base_off + i * stride, elems, scope))
                    ok = false;
                ++i;
            }
            return ok;
        }
        if (ap->pattern->kind == SyntaxKind::ReplicatedAssignmentPattern) {
            const auto* rap = static_cast<const ReplicatedAssignmentPatternSyntax*>(ap->pattern);
            int64_t cnt = std::max<int64_t>(0, eval_const(rap->countExpr, scope).value_or(0));
            std::vector<const ExpressionSyntax*> items;
            for (const auto* item : rap->items) items.push_back(item);
            if (items.empty()) return false;
            size_t idx = 0;
            bool ok = true;
            for (int64_t r = 0; r < cnt && idx < dim_len; ++r) {
                for (const auto* item : items) {
                    if (idx >= dim_len) break;
                    if (!fill_const_array_pattern(item, elem_w, elem_s, elem_struct_ts, dims, dim_idx + 1, base_off + idx * stride, elems, scope))
                        ok = false;
                    ++idx;
                }
            }
            return ok;
        }
        return false;
    }

    bool resolve_packed_struct_array_info(
        const DataTypeSyntax* dt,
        const ScopeContext& scope,
        UhdmNode*& out_sts,
        uint32_t& out_ew,
        bool& out_es,
        std::vector<std::pair<int64_t, int64_t>>& out_dims) {
        if (!dt || dt->kind != SyntaxKind::NamedType) return false;
        const auto* nt = static_cast<const NamedTypeSyntax*>(dt);
        if (!nt->name) return false;
        UhdmNode* base_ts = nullptr;
        const SyntaxList<ElementSelectSyntax>* sels = nullptr;
        if (nt->name->kind == SyntaxKind::IdentifierSelectName) {
            const auto* isn = static_cast<const IdentifierSelectNameSyntax*>(nt->name);
            std::string nm(isn->identifier.value_text());
            if (const auto* td = scope.lookup_typedef(nm)) {
                base_ts = td->typespec;
                sels = &isn->selectors;
            }
        } else if (nt->name->kind == SyntaxKind::ScopedName) {
            const auto* sc = static_cast<const ScopedNameSyntax*>(nt->name);
            if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                sc->right && sc->right->kind == SyntaxKind::IdentifierSelectName) {
                std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                const auto* isn = static_cast<const IdentifierSelectNameSyntax*>(sc->right);
                std::string snm(isn->identifier.value_text());
                ensure_package_elaborated(pn);
                if (auto pit = pkg_typedefs_.find(pn); pit != pkg_typedefs_.end()) {
                    if (auto tit = pit->second.find(snm); tit != pit->second.end()) {
                        base_ts = tit->second.typespec;
                        sels = &isn->selectors;
                    }
                }
            }
        }
        if (!base_ts || !sels || sels->empty()) return false;
        out_sts = unwrap_to_struct_typespec(base_ts);
        if (!out_sts) return false;
        out_ew = static_cast<uint32_t>(std::clamp<int64_t>(typespec_width(out_sts), 1, 65536));
        out_es = typespec_is_signed(out_sts);
        out_dims.clear();
        for (const auto* sel : *sels) {
            if (!sel || !sel->selector) return false;
            if (sel->selector->kind == SyntaxKind::SimpleRangeSelect ||
                sel->selector->kind == SyntaxKind::AscendingRangeSelect ||
                sel->selector->kind == SyntaxKind::DescendingRangeSelect) {
                const auto* rs = static_cast<const RangeSelectSyntax*>(sel->selector);
                auto l = eval_const(rs->left, scope);
                auto r = eval_const(rs->right, scope);
                if (!l || !r) return false;
                out_dims.emplace_back(*l, *r);
            } else if (sel->selector->kind == SyntaxKind::BitSelect) {
                const auto* bs = static_cast<const BitSelectSyntax*>(sel->selector);
                auto sz = eval_const(bs->expr, scope);
                if (!sz) return false;
                out_dims.emplace_back(0, std::max<int64_t>(0, *sz - 1));
            } else {
                return false;
            }
        }
        return !out_dims.empty();
    }

    std::optional<LocalConstArray> eval_const_array_param(
        const ParameterDeclarationSyntax* pd,
        const DeclaratorSyntax* decl,
        const ScopeContext& scope) {
        if (!pd || !decl || !decl->initializer || !decl->initializer->expr)
            return std::nullopt;
        uint32_t ew = 32;
        bool es = false;
        UhdmNode* elem_struct_ts = nullptr;
        std::vector<std::pair<int64_t, int64_t>> raw_dims;
        if (!decl->dimensions.empty()) {
            auto ws = resolve_type_width_const(pd->type, scope);
            ew = ws.first;
            es = ws.second;
            elem_struct_ts = resolve_struct_typespec_id(pd->type, scope);
            for (const auto* dim : decl->dimensions) {
                if (auto rng = eval_dim_range(dim, scope))
                    raw_dims.push_back(*rng);
                else
                    raw_dims.emplace_back(0, 0);
            }
        } else {
            if (!resolve_packed_struct_array_info(pd->type, scope, elem_struct_ts, ew, es, raw_dims))
                return std::nullopt;
        }
        LocalConstArray arr;
        arr.elem_width = ew;
        arr.is_signed = es;
        arr.elem_struct_ts = elem_struct_ts;
        arr.dims.resize(raw_dims.size());
        int64_t stride = 1;
        for (size_t i = raw_dims.size(); i-- > 0;) {
            int64_t l = raw_dims[i].first;
            int64_t r = raw_dims[i].second;
            int64_t len = std::max<int64_t>(1, std::abs(l - r) + 1);
            arr.dims[i] = ArrayDimInfo::Dim{l, r, std::min(l, r), len, stride};
            stride = std::min<int64_t>(131072, stride * len);
        }
        arr.init_dim0_bounds();
        arr.elems.assign(static_cast<size_t>(stride), ConstBits::zero(ew, es));
        if (fill_const_array_pattern(decl->initializer->expr, ew, es, elem_struct_ts, arr.dims, 0, 0, arr.elems, scope))
            return arr;
        return std::nullopt;
    }

    std::optional<ExplicitParamType> resolve_explicit_param_type(const DataTypeSyntax* dt, const ScopeContext& scope) {
        if (!dt) return std::nullopt;
        if (dt->kind == SyntaxKind::ImplicitType) {
            const auto* imp = static_cast<const ImplicitTypeSyntax*>(dt);
            if (imp->dimensions.empty()) return std::nullopt;
            auto [w, sg] = resolve_type_width_const(dt, scope);
            ExplicitParamType res{w, sg, {}};
            for (const auto* d : imp->dimensions) {
                if (auto rng = eval_dim_range(d, scope)) res.packed_dims.push_back(*rng);
            }
            return res;
        }
        switch (dt->kind) {
            case SyntaxKind::LogicType:
            case SyntaxKind::RegType:
            case SyntaxKind::BitType:
            case SyntaxKind::ByteType:
            case SyntaxKind::ShortIntType:
            case SyntaxKind::IntType:
            case SyntaxKind::LongIntType:
            case SyntaxKind::IntegerType:
            case SyntaxKind::TimeType: {
                const auto* it = static_cast<const IntegerTypeSyntax*>(dt);
                auto [w, sg] = resolve_type_width_const(dt, scope);
                ExplicitParamType res{w, sg, {}};
                for (const auto* d : it->dimensions) {
                    if (auto rng = eval_dim_range(d, scope)) res.packed_dims.push_back(*rng);
                }
                return res;
            }
            case SyntaxKind::NamedType: {
                const auto* nt = static_cast<const NamedTypeSyntax*>(dt);
                const TypeInfo* td = nullptr;
                std::string nm = extract_name_text(nt->name);
                td = scope.lookup_typedef(nm);
                if (!td && nt->name && nt->name->kind == SyntaxKind::ScopedName) {
                    const auto* sc = static_cast<const ScopedNameSyntax*>(nt->name);
                    if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                        sc->right && sc->right->kind == SyntaxKind::IdentifierName) {
                        std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                        std::string tn(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                        ensure_package_elaborated(pn);
                        if (auto pit = pkg_typedefs_.find(pn); pit != pkg_typedefs_.end()) {
                            if (auto tit = pit->second.find(tn); tit != pit->second.end())
                                td = &tit->second;
                        }
                    }
                }
                if (!td) return std::nullopt;
                ExplicitParamType res;
                res.width = static_cast<uint32_t>(std::clamp<int64_t>(td->width, 1, 65536));
                res.is_signed = td->is_signed;
                res.packed_dims = td->packed_dims;
                return res;
            }
            default:
                return std::nullopt;
        }
    }

    UhdmNode* resolve_struct_typespec_id(const DataTypeSyntax* dt, const ScopeContext& scope) {
        if (!dt || dt->kind != SyntaxKind::NamedType) return nullptr;
        const auto* nt = static_cast<const NamedTypeSyntax*>(dt);
        if (!nt->name) return nullptr;
        UhdmNode* ts = nullptr;
        if (nt->name->kind == SyntaxKind::IdentifierName) {
            std::string nm(static_cast<const IdentifierNameSyntax*>(nt->name)->identifier.value_text());
            if (const auto* td = scope.lookup_typedef(nm)) ts = td->typespec;
        } else if (nt->name->kind == SyntaxKind::ScopedName) {
            const auto* sc = static_cast<const ScopedNameSyntax*>(nt->name);
            if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                sc->right && sc->right->kind == SyntaxKind::IdentifierName) {
                std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                std::string snm(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                ensure_package_elaborated(pn);
                if (auto pit = pkg_typedefs_.find(pn); pit != pkg_typedefs_.end()) {
                    if (auto tit = pit->second.find(snm); tit != pit->second.end())
                        ts = tit->second.typespec;
                }
            }
        }
        return unwrap_to_struct_typespec(ts);
    }

    static ConstBits coerce_param_bits(const ExpressionSyntax* expr,
                                       ConstBits bv,
                                       std::optional<std::pair<uint32_t, bool>> explicit_ws) {
        if (!explicit_ws) return bv;
        auto [tw, ts] = *explicit_ws;
        if (expr && expr->kind == SyntaxKind::UnbasedUnsizedLiteralExpression) {
            const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
            if (lit->literal.raw_text == "'1") {
                return ConstBits::ones(tw, ts);
            }
        }
        return bv.resize(tw, ts);
    }

    std::optional<std::pair<ConstBits, std::vector<std::pair<std::string, ConstBits>>>>
    eval_const_struct_by_ts(UhdmNode* ts_node,
                            const ExpressionSyntax* init_expr,
                            const ScopeContext& scope,
                            int depth) {
        if (!ts_node || !init_expr || depth > 8) return std::nullopt;
        const ExpressionSyntax* cur_expr = init_expr;
        while (cur_expr && cur_expr->kind == SyntaxKind::ParenthesizedExpression)
            cur_expr = static_cast<const ParenthesizedExpressionSyntax*>(cur_expr)->expression;
        if (!cur_expr) return std::nullopt;

        bool is_union = (ts_node->object_type() == UhdmObjectType::UnionTypespec);
        auto members = ts_node->get_field_list("Members");
        if (members.empty()) return std::nullopt;

        struct MemInfo { std::string name; uint32_t width; bool is_signed; UhdmNode* ts; };
        std::vector<MemInfo> mem_info;
        uint32_t total_w = 0;
        for (UhdmNode* mid : members) {
            std::string mname = mid->get_field_string("VpiName");
            UhdmNode* mts = unwrap_ref_typespec(mid->get_field_ref("Typespec"));
            uint32_t mw = mts ? static_cast<uint32_t>(std::clamp<int64_t>(typespec_width(mts), 1, 65536)) : 1u;
            bool msg = mts ? typespec_is_signed(mts) : false;
            if (is_union) total_w = std::max(total_w, mw);
            else total_w += mw;
            mem_info.push_back({std::move(mname), mw, msg, mts});
        }
        if (total_w == 0 || total_w > 65536) return std::nullopt;

        std::vector<std::pair<std::string, ConstBits>> fields;
        if (cur_expr->kind == SyntaxKind::AssignmentPatternExpression) {
            const auto* ap = static_cast<const AssignmentPatternExpressionSyntax*>(cur_expr);
            if (!ap->pattern) return std::nullopt;
            std::unordered_map<std::string, const ExpressionSyntax*> named_map;
            std::vector<const ExpressionSyntax*> pos_list;
            const ExpressionSyntax* default_expr = nullptr;
            if (ap->pattern->kind == SyntaxKind::StructuredAssignmentPattern) {
                const auto* sap = static_cast<const StructuredAssignmentPatternSyntax*>(ap->pattern);
                for (const auto* item : sap->items) {
                    if (!item || !item->expr) continue;
                    if (item->key && item->key->kind == SyntaxKind::IdentifierName) {
                        named_map[std::string(static_cast<const IdentifierNameSyntax*>(item->key)->identifier.value_text())] = item->expr;
                    } else {
                        default_expr = item->expr;
                    }
                }
            } else if (ap->pattern->kind == SyntaxKind::SimpleAssignmentPattern) {
                const auto* sap = static_cast<const SimpleAssignmentPatternSyntax*>(ap->pattern);
                for (const auto* item : sap->items) pos_list.push_back(item);
            } else {
                return std::nullopt;
            }
            ConstBits full = ConstBits::zero(total_w, false);
            if (is_union) {
                const MemInfo* chosen_mi = nullptr;
                const ExpressionSyntax* chosen_expr = nullptr;
                for (const auto& mi : mem_info) {
                    if (auto it = named_map.find(mi.name); it != named_map.end()) {
                        chosen_mi = &mi;
                        chosen_expr = it->second;
                        break;
                    }
                }
                if (!chosen_mi && !mem_info.empty()) {
                    const ExpressionSyntax* e = !pos_list.empty() ? pos_list[0] : default_expr;
                    if (e) { chosen_mi = &mem_info[0]; chosen_expr = e; }
                }
                if (chosen_mi && chosen_expr) {
                    UhdmNode* sub_ts = unwrap_to_struct_typespec(chosen_mi->ts);
                    ConstBits mbits = ConstBits::zero(chosen_mi->width, chosen_mi->is_signed);
                    if (sub_ts) {
                        if (auto sub = eval_const_struct_by_ts(sub_ts, chosen_expr, scope, depth + 1)) {
                            mbits = sub->first.resize(chosen_mi->width, chosen_mi->is_signed);
                        } else {
                            auto bv = eval_const_bits(chosen_expr, scope, nullptr, 0).value_or(ConstBits::zero(chosen_mi->width, chosen_mi->is_signed));
                            mbits = coerce_param_bits(chosen_expr, bv, std::make_pair(chosen_mi->width, chosen_mi->is_signed));
                        }
                    } else {
                        auto bv = eval_const_bits(chosen_expr, scope, nullptr, 0).value_or(ConstBits::zero(chosen_mi->width, chosen_mi->is_signed));
                        mbits = coerce_param_bits(chosen_expr, bv, std::make_pair(chosen_mi->width, chosen_mi->is_signed));
                    }
                    for (uint32_t b = 0; b < chosen_mi->width; ++b) {
                        if (mbits.get_bit(b)) full.set_bit(b, true);
                    }
                }
                for (const auto& mi : mem_info) {
                    ConstBits mbits = ConstBits::zero(mi.width, mi.is_signed);
                    for (uint32_t b = 0; b < mi.width; ++b) {
                        if (full.get_bit(b)) mbits.set_bit(b, true);
                    }
                    if (!mi.name.empty()) {
                        if (UhdmNode* sub_ts = unwrap_to_struct_typespec(mi.ts)) {
                            collect_struct_subfields(sub_ts, mbits, mi.name, fields, depth + 1);
                        }
                        fields.emplace_back(mi.name, mbits);
                    }
                }
                return std::make_pair(full, std::move(fields));
            }
            uint32_t hi = total_w;
            for (size_t idx = 0; idx < mem_info.size(); ++idx) {
                const auto& mi = mem_info[idx];
                uint32_t lo = hi - mi.width;
                const ExpressionSyntax* expr_opt = nullptr;
                if (auto it = named_map.find(mi.name); it != named_map.end()) expr_opt = it->second;
                else if (idx < pos_list.size()) expr_opt = pos_list[idx];
                else expr_opt = default_expr;

                UhdmNode* sub_ts = unwrap_to_struct_typespec(mi.ts);
                ConstBits mbits = ConstBits::zero(mi.width, mi.is_signed);
                if (sub_ts && expr_opt) {
                    if (auto sub = eval_const_struct_by_ts(sub_ts, expr_opt, scope, depth + 1)) {
                        for (const auto& [sf, sfb] : sub->second) {
                            if (!mi.name.empty()) fields.emplace_back(mi.name + "." + sf, sfb);
                        }
                        mbits = sub->first.resize(mi.width, mi.is_signed);
                    } else {
                        auto bv = eval_const_bits(expr_opt, scope, nullptr, 0).value_or(ConstBits::zero(mi.width, mi.is_signed));
                        mbits = coerce_param_bits(expr_opt, bv, std::make_pair(mi.width, mi.is_signed));
                    }
                } else if (expr_opt) {
                    auto bv = eval_const_bits(expr_opt, scope, nullptr, 0).value_or(ConstBits::zero(mi.width, mi.is_signed));
                    mbits = coerce_param_bits(expr_opt, bv, std::make_pair(mi.width, mi.is_signed));
                }
                for (uint32_t b = 0; b < mi.width; ++b) {
                    if (mbits.get_bit(b)) full.set_bit(lo + b, true);
                }
                if (!mi.name.empty()) fields.emplace_back(mi.name, mbits);
                hi = lo;
            }
            return std::make_pair(full, std::move(fields));
        }

        // Scalar / concat initializer for a packed struct or union parameter: slice out fields
        auto raw = eval_const_bits(cur_expr, scope, nullptr, 0);
        if (!raw) return std::nullopt;
        ConstBits full = coerce_param_bits(cur_expr, *raw, std::make_pair(total_w, false));
        uint32_t hi = total_w;
        for (const auto& mi : mem_info) {
            uint32_t lo = is_union ? 0u : (hi - mi.width);
            ConstBits mbits = ConstBits::zero(mi.width, mi.is_signed);
            for (uint32_t b = 0; b < mi.width; ++b) {
                if (full.get_bit(lo + b)) mbits.set_bit(b, true);
            }
            if (!mi.name.empty()) {
                if (UhdmNode* sub_ts = unwrap_to_struct_typespec(mi.ts)) {
                    collect_struct_subfields(sub_ts, mbits, mi.name, fields, depth + 1);
                }
                fields.emplace_back(mi.name, mbits);
            }
            if (!is_union) hi = lo;
        }
        return std::make_pair(full, std::move(fields));
    }

    void collect_struct_subfields(UhdmNode* ts_node,
                                  const ConstBits& val,
                                  const std::string& prefix,
                                  std::vector<std::pair<std::string, ConstBits>>& out,
                                  int depth) {
        if (!ts_node || depth > 8) return;
        bool is_union = (ts_node->object_type() == UhdmObjectType::UnionTypespec);
        auto members = ts_node->get_field_list("Members");
        struct Info { std::string name; uint32_t w; bool s; UhdmNode* mts; };
        std::vector<Info> infos;
        infos.reserve(members.size());
        uint32_t total_w = 0;
        for (UhdmNode* mid : members) {
            std::string mname = mid->get_field_string("VpiName");
            UhdmNode* mts = unwrap_ref_typespec(mid->get_field_ref("Typespec"));
            uint32_t mw = mts ? static_cast<uint32_t>(std::clamp<int64_t>(typespec_width(mts), 1, 65536)) : 1u;
            bool msg = mts ? typespec_is_signed(mts) : false;
            if (is_union) total_w = std::max(total_w, mw);
            else total_w += mw;
            infos.push_back({std::move(mname), mw, msg, mts});
        }
        uint32_t hi = total_w;
        for (const auto& mi : infos) {
            if (!is_union && hi < mi.w) break;
            uint32_t lo = is_union ? 0u : (hi - mi.w);
            ConstBits mb = ConstBits::zero(mi.w, mi.s);
            for (uint32_t b = 0; b < mi.w; ++b) {
                if (val.get_bit(lo + b)) mb.set_bit(b, true);
            }
            if (!mi.name.empty()) {
                std::string full_name = prefix + "." + mi.name;
                if (UhdmNode* sub_ts = unwrap_to_struct_typespec(mi.mts)) {
                    collect_struct_subfields(sub_ts, mb, full_name, out, depth + 1);
                }
                out.emplace_back(std::move(full_name), mb);
            }
            if (!is_union) hi = lo;
        }
    }

    std::optional<std::pair<ConstBits, std::vector<std::pair<std::string, ConstBits>>>>
    eval_const_struct_param(const DataTypeSyntax* dt, const ExpressionSyntax* init_expr, const ScopeContext& scope) {
        UhdmNode* ts = resolve_struct_typespec_id(dt, scope);
        if (!ts) return std::nullopt;
        return eval_const_struct_by_ts(ts, init_expr, scope, 0);
    }

    UhdmNode* unwrap_to_struct_typespec(UhdmNode* ts) const {
        for (int i = 0; i < 8 && ts; ++i) {
            ts = unwrap_ref_typespec(ts);
            if (!ts) return nullptr;
            if (ts->object_type() == UhdmObjectType::StructTypespec ||
                ts->object_type() == UhdmObjectType::UnionTypespec) {
                return ts;
            }
            if (ts->object_type() == UhdmObjectType::ArrayTypespec) {
                if (UhdmNode* et = ts->get_field_ref("Elem_typespec")) {
                    ts = et;
                    continue;
                }
                if (auto it = elem_struct_ts_by_ts_.find(ts); it != elem_struct_ts_by_ts_.end())
                    return it->second;
                return nullptr;
            }
            if (UhdmNode* bt = ts->get_field_ref("Base_typespec")) {
                ts = bt;
                continue;
            }
            if (auto it = elem_struct_ts_by_ts_.find(ts); it != elem_struct_ts_by_ts_.end())
                return it->second;
            return nullptr;
        }
        return nullptr;
    }

    static std::optional<std::tuple<uint32_t, uint32_t, UhdmNode*>>
    find_struct_member_range(UhdmNode* ts, std::string_view field) {
        if (!ts) return std::nullopt;
        bool is_union = (ts->object_type() == UhdmObjectType::UnionTypespec);
        auto members = ts->get_field_list("Members");
        struct Info { std::string name; uint32_t w; UhdmNode* mts; };
        std::vector<Info> infos;
        uint32_t total = 0;
        for (UhdmNode* mid : members) {
            std::string mname = mid->get_field_string("VpiName");
            UhdmNode* mts = unwrap_ref_typespec(mid->get_field_ref("Typespec"));
            uint32_t mw = mts ? static_cast<uint32_t>(std::clamp<int64_t>(typespec_width(mts), 1, 65536)) : 1u;
            total += mw;
            infos.push_back({std::move(mname), mw, mts});
        }
        if (is_union) {
            for (const auto& mi : infos) {
                if (mi.name == field)
                    return std::make_tuple(mi.w > 0 ? mi.w - 1 : 0u, 0u, mi.mts);
            }
            return std::nullopt;
        }
        uint32_t hi = total;
        for (const auto& mi : infos) {
            uint32_t lo = hi - mi.w;
            if (mi.name == field) return std::make_tuple(hi - 1, lo, mi.mts);
            hi = lo;
        }
        return std::nullopt;
    }

    std::optional<std::vector<std::pair<int64_t, int64_t>>>
    resolve_expr_packed_dims(const ExpressionSyntax* expr, const ScopeContext& scope) {
        if (!expr) return std::nullopt;
        if (expr->kind == SyntaxKind::ParenthesizedExpression) {
            return resolve_expr_packed_dims(
                static_cast<const ParenthesizedExpressionSyntax*>(expr)->expression, scope);
        }
        if (expr->kind == SyntaxKind::MemberAccessExpression) {
            const auto* ma = static_cast<const MemberAccessExpressionSyntax*>(expr);
            UhdmNode* parent_ts = resolve_expr_struct_typespec(ma->left, scope);
            if (!parent_ts) return std::nullopt;
            auto rng = find_struct_member_range(parent_ts, ma->name.value_text());
            if (!rng || !std::get<2>(*rng)) return std::nullopt;
            if (auto it = packed_dims_by_ts_.find(std::get<2>(*rng)); it != packed_dims_by_ts_.end())
                return it->second;
        }
        return std::nullopt;
    }

    UhdmNode* resolve_expr_struct_typespec(const ExpressionSyntax* expr, const ScopeContext& scope) {
        if (!expr) return nullptr;
        switch (expr->kind) {
            case SyntaxKind::ParenthesizedExpression:
                return resolve_expr_struct_typespec(static_cast<const ParenthesizedExpressionSyntax*>(expr)->expression, scope);
            case SyntaxKind::IdentifierName: {
                std::string nm(static_cast<const IdentifierNameSyntax*>(expr)->identifier.value_text());
                if (const auto* dt = scope.lookup_decl_type(nm)) {
                    if (UhdmNode* sts = unwrap_to_struct_typespec(dt->typespec)) return sts;
                    return unwrap_to_struct_typespec(dt->elem_struct_ts);
                }
                if (const auto* carr = scope.lookup_const_array(nm))
                    return carr->elem_struct_ts;
                return nullptr;
            }
            case SyntaxKind::IdentifierSelectName: {
                std::string nm(static_cast<const IdentifierSelectNameSyntax*>(expr)->identifier.value_text());
                if (const auto* dt = scope.lookup_decl_type(nm)) {
                    if (UhdmNode* sts = unwrap_to_struct_typespec(dt->typespec)) return sts;
                    return unwrap_to_struct_typespec(dt->elem_struct_ts);
                }
                if (const auto* carr = scope.lookup_const_array(nm))
                    return carr->elem_struct_ts;
                return nullptr;
            }
            case SyntaxKind::ScopedName: {
                const auto* sc = static_cast<const ScopedNameSyntax*>(expr);
                if (sc->left && sc->left->kind == SyntaxKind::IdentifierName) {
                    std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                    std::string sname;
                    if (sc->right && sc->right->kind == SyntaxKind::IdentifierName)
                        sname = std::string(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                    else if (sc->right && sc->right->kind == SyntaxKind::IdentifierSelectName)
                        sname = std::string(static_cast<const IdentifierSelectNameSyntax*>(sc->right)->identifier.value_text());
                    if (!sname.empty()) {
                        ensure_package_elaborated(pn);
                        if (auto cit = pkg_const_arrays_.find(pn); cit != pkg_const_arrays_.end()) {
                            if (auto ait = cit->second.find(sname); ait != cit->second.end())
                                return ait->second.elem_struct_ts;
                        }
                    }
                }
                return nullptr;
            }
            case SyntaxKind::ElementSelectExpression:
                return resolve_expr_struct_typespec(static_cast<const ElementSelectExpressionSyntax*>(expr)->left, scope);
            case SyntaxKind::MemberAccessExpression: {
                const auto* ma = static_cast<const MemberAccessExpressionSyntax*>(expr);
                UhdmNode* parent_ts = resolve_expr_struct_typespec(ma->left, scope);
                if (!parent_ts) return nullptr;
                auto rng = find_struct_member_range(parent_ts, ma->name.value_text());
                if (!rng) return nullptr;
                return unwrap_to_struct_typespec(std::get<2>(*rng));
            }
            default:
                return nullptr;
        }
    }

    const LetDeclarationSyntax* lookup_let_decl(const std::string& name) const {
        if (current_module_) {
            if (auto mit = mod_let_decls_.find(current_module_); mit != mod_let_decls_.end()) {
                if (auto it = mit->second.find(name); it != mit->second.end()) return it->second;
            }
        }
        if (auto it = top_let_decls_.find(name); it != top_let_decls_.end()) return it->second;
        return nullptr;
    }

    std::pair<const PropertyDeclarationSyntax*, const SequenceDeclarationSyntax*>
    lookup_module_prop_seq(const std::string& mod_name, const std::string& name) {
        auto it = modules_.find(mod_name);
        if (it == modules_.end() || !it->second.syntax) return {nullptr, nullptr};
        for (const auto* m : it->second.syntax->members) {
            if (!m) continue;
            if (m->kind == SyntaxKind::PropertyDeclaration) {
                const auto* pd = static_cast<const PropertyDeclarationSyntax*>(m);
                if (pd->name.value_text() == name) return {pd, nullptr};
            } else if (m->kind == SyntaxKind::SequenceDeclaration) {
                const auto* sd = static_cast<const SequenceDeclarationSyntax*>(m);
                if (sd->name.value_text() == name) return {nullptr, sd};
            }
        }
        return {nullptr, nullptr};
    }

    const PropertyDeclarationSyntax* lookup_prop_decl(const std::optional<std::string>& pkg_name, const std::string& name) {
        if (pkg_name) {
            ensure_package_elaborated(*pkg_name);
            if (auto pit = pkg_prop_decls_.find(*pkg_name); pit != pkg_prop_decls_.end()) {
                if (auto it = pit->second.find(name); it != pit->second.end()) return it->second;
            }
            return nullptr;
        }
        if (current_module_) {
            if (auto mit = mod_prop_decls_.find(current_module_); mit != mod_prop_decls_.end()) {
                if (auto it = mit->second.find(name); it != mit->second.end()) return it->second;
            }
        }
        return nullptr;
    }

    const SequenceDeclarationSyntax* lookup_seq_decl(const std::optional<std::string>& pkg_name, const std::string& name) {
        if (pkg_name) {
            ensure_package_elaborated(*pkg_name);
            if (auto pit = pkg_seq_decls_.find(*pkg_name); pit != pkg_seq_decls_.end()) {
                if (auto it = pit->second.find(name); it != pit->second.end()) return it->second;
            }
            return nullptr;
        }
        if (current_module_) {
            if (auto mit = mod_seq_decls_.find(current_module_); mit != mod_seq_decls_.end()) {
                if (auto it = mit->second.find(name); it != mit->second.end()) return it->second;
            }
        }
        return nullptr;
    }

    void push_assertion_args(const AssertionItemPortListSyntax* port_list, const ArgumentListSyntax* args) {
        std::unordered_map<std::string, const SyntaxNode*> frame;
        if (port_list) {
            std::vector<const SyntaxNode*> positional;
            std::unordered_map<std::string, const SyntaxNode*> named;
            if (args) {
                for (const auto* arg : args->parameters) {
                    if (arg->kind == SyntaxKind::OrderedArgument) {
                        const auto* oa = static_cast<const OrderedArgumentSyntax*>(arg);
                        if (const auto* inner = unwrap_prop_expr(oa->expr))
                            positional.push_back(inner);
                        else if (oa->expr)
                            positional.push_back(oa->expr);
                    } else if (arg->kind == SyntaxKind::NamedArgument) {
                        const auto* na = static_cast<const NamedArgumentSyntax*>(arg);
                        if (na->expr) {
                            if (const auto* inner = unwrap_prop_expr(na->expr))
                                named[std::string(na->name.value_text())] = inner;
                            else
                                named[std::string(na->name.value_text())] = na->expr;
                        }
                    }
                }
            }
            size_t idx = 0;
            for (const auto* fp : port_list->ports) {
                std::string fname(fp->name.value_text());
                const SyntaxNode* val = nullptr;
                if (auto nit = named.find(fname); nit != named.end()) {
                    val = nit->second;
                    named.erase(nit);
                } else if (idx < positional.size()) {
                    val = positional[idx];
                } else if (fp->defaultValue && fp->defaultValue->expr) {
                    if (const auto* inner = unwrap_prop_expr(fp->defaultValue->expr))
                        val = inner;
                    else
                        val = fp->defaultValue->expr;
                }
                if (val) frame[fname] = val;
                ++idx;
            }
        }
        let_arg_frames_.push_back(std::move(frame));
    }

    void pop_assertion_args() {
        if (!let_arg_frames_.empty()) let_arg_frames_.pop_back();
    }

    std::optional<std::pair<const SyntaxNode*, std::vector<std::unordered_map<std::string, const SyntaxNode*>>>>
    lookup_let_arg_pop(std::string_view name) {
        if (let_depth_ >= 16 || let_arg_frames_.empty()) return std::nullopt;
        std::string key(name);
        for (size_t idx = let_arg_frames_.size(); idx-- > 0;) {
            if (auto it = let_arg_frames_[idx].find(key); it != let_arg_frames_[idx].end()) {
                const SyntaxNode* val = it->second;
                std::vector<std::unordered_map<std::string, const SyntaxNode*>> tail;
                tail.reserve(let_arg_frames_.size() - idx);
                for (size_t j = idx; j < let_arg_frames_.size(); ++j)
                    tail.push_back(std::move(let_arg_frames_[j]));
                let_arg_frames_.resize(idx);
                return std::make_pair(val, std::move(tail));
            }
        }
        return std::nullopt;
    }

    void restore_let_arg_frames(std::vector<std::unordered_map<std::string, const SyntaxNode*>> tail) {
        for (auto& f : tail) let_arg_frames_.push_back(std::move(f));
    }

    static void restrict_methods(InterfaceMethods& methods, const ModuleDef& iface_def,
                                 std::string_view modport_name) {
        // A modport exports only its imported method names. Empty
        // import sets must not mean unrestricted visibility.
        std::unordered_set<std::string> imported;
        for (const auto* mem : iface_def.syntax->members) {
            if (!mem || mem->kind != SyntaxKind::ModportDeclaration) continue;
            for (auto* item : static_cast<const ModportDeclarationSyntax*>(mem)->items) {
                if (!item || item->name.value_text() != modport_name || !item->ports) continue;
                for (auto* p : item->ports->ports) {
                    if (!p || p->kind != SyntaxKind::ModportSubroutinePortList) continue;
                    auto* list = static_cast<const ModportSubroutinePortListSyntax*>(p);
                    if (list->importExport.kind != TokenKind::ImportKeyword) continue;
                    for (auto* entry : list->ports) {
                        if (entry && entry->kind == SyntaxKind::ModportNamedPort)
                            imported.emplace(static_cast<const ModportNamedPortSyntax*>(entry)->name.value_text());
                    }
                }
            }
        }
        std::erase_if(methods, [&](const auto& method) {
            return !imported.contains(method.first);
        });
    }

    static bool interface_has_modport(const ModuleDef& idef, std::string_view mp_name) {
        if (!idef.syntax) return false;
        for (const auto* mem : idef.syntax->members) {
            if (mem && mem->kind == SyntaxKind::ModportDeclaration) {
                const auto* mpd = static_cast<const ModportDeclarationSyntax*>(mem);
                for (const auto* item : mpd->items) {
                    if (item && item->name.value_text() == mp_name) return true;
                }
            }
        }
        return false;
    }

    struct ModportAlias {
        std::string visible, backing;
        std::optional<std::pair<int64_t, int64_t>> range;
    };
    using ModportAliases = std::vector<ModportAlias>;

    // A static input projection is an unsigned packed value. Writable
    // selections require a distinct lvalue lowering and are rejected.
    std::optional<ModportAlias> input_alias_range(const ExpressionSyntax* expr, TokenKind dir,
                                                 const std::string& visible, const ScopeContext& scope) {
        if (dir != TokenKind::InputKeyword || !expr || expr->kind != SyntaxKind::IdentifierSelectName)
            return std::nullopt;
        const auto* name = static_cast<const IdentifierSelectNameSyntax*>(expr);
        if (name->selectors.size() != 1 || !name->selectors[0]) return std::nullopt;
        const auto* sel = name->selectors[0]->selector;
        if (!sel || sel->kind != SyntaxKind::SimpleRangeSelect) return std::nullopt;
        const auto* range = static_cast<const RangeSelectSyntax*>(sel);
        auto l = eval_const(range->left, scope);
        auto r = eval_const(range->right, scope);
        if (!l || !r) return std::nullopt;
        return ModportAlias{visible, std::string(name->identifier.value_text()), std::pair{*l, *r}};
    }

    std::unordered_map<std::string, TokenKind>
    extract_modport_dirs(const ModuleDef& idef, const std::optional<std::string>& modport_name,
                         const ScopeContext& iface_scope, ModportAliases& aliases) {
        std::unordered_map<std::string, TokenKind> dirs;
        if (!idef.syntax || !modport_name) return dirs;
        for (const auto* mem : idef.syntax->members) {
            if (mem && mem->kind == SyntaxKind::ModportDeclaration) {
                const auto* mpd = static_cast<const ModportDeclarationSyntax*>(mem);
                for (const auto* item : mpd->items) {
                    if (!item || item->name.value_text() != *modport_name || !item->ports) continue;
                    for (const auto* p : item->ports->ports) {
                        if (p && p->kind == SyntaxKind::ModportSimplePortList) {
                            const auto* spl = static_cast<const ModportSimplePortListSyntax*>(p);
                            TokenKind dir = spl->direction.kind;
                            for (const auto* mp : spl->ports) {
                                if (!mp) continue;
                                if (mp->kind == SyntaxKind::ModportNamedPort) {
                                    const auto* named = static_cast<const ModportNamedPortSyntax*>(mp);
                                    const std::string visible(named->name.value_text());
                                    if (!dirs.emplace(visible, dir).second)
                                        add_error("VFE_MODPORT_EXPRESSION duplicate member " + visible);
                                } else if (mp->kind == SyntaxKind::ModportExplicitPort) {
                                    const auto* ep = static_cast<const ModportExplicitPortSyntax*>(mp);
                                    const std::string visible(ep->name.value_text());
                                    const auto loc = ep->name.location;
                                    const auto where = idef.sm && loc.valid()
                                        ? std::string(idef.sm->get_file_name(loc)) + ":" +
                                          std::to_string(idef.sm->get_line_number(loc)) + " "
                                        : std::string{};
                                    std::vector<std::string> parts;
                                    if (collect_dotted_parts_eval(ep->expr, iface_scope, parts) && !parts.empty()) {
                                        aliases.push_back({visible, join_dotted(parts), std::nullopt});
                                    } else if (auto slice = input_alias_range(ep->expr, dir, visible, iface_scope)) {
                                        aliases.push_back(*slice);
                                    } else {
                                        add_error("VFE_MODPORT_EXPRESSION " + where + *modport_name + "." + visible +
                                                  " requires a direct member path or constant input range");
                                        continue;
                                    }
                                    if (!dirs.emplace(visible, dir).second)
                                        add_error("VFE_MODPORT_EXPRESSION " + where + "duplicate " + visible);
                                }
                            }
                        }
                    }
                }
            }
        }
        return dirs;
    }

    std::optional<std::string> extract_iface_from_data_type(const DataTypeSyntax* dt) const {
        if (dt && dt->kind == SyntaxKind::NamedType) {
            const auto* nt = static_cast<const NamedTypeSyntax*>(dt);
            if (nt->name && nt->name->kind == SyntaxKind::IdentifierName) {
                std::string nm(static_cast<const IdentifierNameSyntax*>(nt->name)->identifier.value_text());
                if (interfaces_.contains(nm)) return nm;
            }
        }
        return std::nullopt;
    }

    std::optional<std::vector<int64_t>> eval_unpacked_dim_indices(
        SyntaxList<VariableDimensionSyntax> dims, const ScopeContext& scope) {
        if (dims.empty()) return std::nullopt;
        const VariableDimensionSyntax* first = dims[0];
        if (!first || !first->specifier) return std::nullopt;
        const SyntaxNode* inner = first->specifier;
        if (inner->kind == SyntaxKind::RangeDimensionSpecifier)
            inner = static_cast<const RangeDimensionSpecifierSyntax*>(inner)->selector;
        if (!inner) return std::nullopt;
        std::vector<int64_t> indices;
        if (inner->kind == SyntaxKind::SimpleRangeSelect) {
            const auto* rs = static_cast<const RangeSelectSyntax*>(inner);
            auto lv = eval_const(rs->left, scope);
            auto rv = eval_const(rs->right, scope);
            if (!lv || !rv) return std::nullopt;
            int64_t count = std::abs(*lv - *rv) + 1;
            if (count <= 0 || count > 4096) return std::nullopt;
            int64_t step = (*lv <= *rv) ? 1 : -1;
            int64_t cur = *lv;
            for (int64_t k = 0; k < count; ++k, cur += step) indices.push_back(cur);
        } else if (inner->kind == SyntaxKind::BitSelect) {
            auto sz = eval_const(static_cast<const BitSelectSyntax*>(inner)->expr, scope);
            if (!sz || *sz <= 0 || *sz > 4096) return std::nullopt;
            for (int64_t k = 0; k < *sz; ++k) indices.push_back(k);
        } else {
            return std::nullopt;
        }
        return indices;
    }

    ScopeContext eval_iface_scope_params(
        const ModuleDef& iface_def,
        const std::unordered_map<std::string, std::pair<int64_t, std::optional<ConstBits>>>* port_param_ov = nullptr) {
        ScopeContext iface_scope;
        iface_scope.parent = &root_scope_;
        auto process_param_decl = [&](const ParameterDeclarationSyntax* pd) {
            bool is_local = (pd->keyword.kind == TokenKind::LocalParamKeyword);
            for (const auto* decl : pd->declarators) {
                std::string k(decl->name.value_text());
                if (!is_local && port_param_ov) {
                    if (auto it = port_param_ov->find(k); it != port_param_ov->end()) {
                        iface_scope.params[k] = it->second.first;
                        iface_scope.wide_params[k] = it->second.second
                            ? *it->second.second : ConstBits::from_i64(it->second.first, 32, true);
                        continue;
                    }
                }
                if (decl->initializer && decl->initializer->expr) {
                    if (auto wb = eval_const_bits(decl->initializer->expr, iface_scope, nullptr, 0)) {
                        iface_scope.params[k] = wb->to_i64();
                        iface_scope.wide_params[k] = *wb;
                    } else if (auto v = eval_const(decl->initializer->expr, iface_scope)) {
                        iface_scope.params[k] = *v;
                        iface_scope.wide_params[k] = ConstBits::from_i64(*v, 32, true);
                    }
                }
            }
        };
        if (iface_def.syntax->header && iface_def.syntax->header->parameters) {
            for (const auto* pnode : iface_def.syntax->header->parameters->declarations) {
                if (pnode && pnode->kind == SyntaxKind::ParameterDeclaration)
                    process_param_decl(static_cast<const ParameterDeclarationSyntax*>(pnode));
            }
        }
        for (const auto* mem : iface_def.syntax->members) {
            if (mem && mem->kind == SyntaxKind::ParameterDeclarationStatement) {
                const auto* pds = static_cast<const ParameterDeclarationStatementSyntax*>(mem);
                if (pds->parameter && pds->parameter->kind == SyntaxKind::ParameterDeclaration)
                    process_param_decl(static_cast<const ParameterDeclarationSyntax*>(pds->parameter));
            }
        }
        return iface_scope;
    }

    IfacePortInfo elaborate_interface_ansi_port(
        const std::string& iface_name,
        const ModuleDef& iface_def,
        const std::optional<std::string>& modport_name,
        const std::string& pname,
        SyntaxList<VariableDimensionSyntax> port_dims,
        const SyntaxNode* loc_syn,
        ScopeContext& scope,
        UhdmNode* mod_id,
        int64_t& port_idx,
        const text::SourceManager* sm,
        const std::unordered_map<std::string, std::pair<int64_t, std::optional<ConstBits>>>* port_param_ov = nullptr) {
        ScopeContext iface_scope = eval_iface_scope_params(iface_def, port_param_ov);
        // The elaborated actual includes localparams, nested paths and
        // struct fields that cannot be reconstructed from scalar defaults.
        if (port_param_ov) {
            scope.iface_inst_types[pname] = iface_name;
            scope.iface_inst_params[pname] = *port_param_ov; // forwarded interface ports
            for (const auto& [key, value] : *port_param_ov) {
                iface_scope.params[key] = value.first;
                if (value.second) iface_scope.wide_params[key] = *value.second;
            }
        }
        iface_scope.scope_node = mod_id;
        for (const auto& [k, v] : iface_scope.params) scope.params[pname + "." + k] = v;
        for (const auto& [k, wb] : iface_scope.wide_params) scope.wide_params[pname + "." + k] = wb;

        ModportAliases aliases;
        auto mp_dirs = extract_modport_dirs(iface_def, modport_name, iface_scope, aliases);
        if (modport_name && scope.iface_methods.contains(pname))
            restrict_methods(scope.iface_methods.at(pname), iface_def, *modport_name);
        bool filter_by_mp = modport_name.has_value() && !mp_dirs.empty();
        if (filter_by_mp) {
            scope.iface_port_views[pname] = {*modport_name, !aliases.empty()};
            auto& mp_set = scope.iface_port_mp_members[pname];
            for (const auto& [mk, _] : mp_dirs) mp_set.insert(mk);
        }
        auto indices = eval_unpacked_dim_indices(port_dims, scope);
        if (indices) {
            scope.iface_arrays[pname] = {iface_name, *indices};
            // Snapshot before insertion since typedefs can rehash.
            std::vector<std::pair<std::string, TypeInfo>> members;
            for (const auto& [key, ti] : scope.typedefs)
                if (key.starts_with(pname + ".")) members.emplace_back(key.substr(pname.size() + 1), ti);
            // `port[i].PARAM` folds like `port.PARAM` (every element shares the port's parameterization).
            for (int64_t ix : *indices) {
                const std::string ep = pname + "[" + std::to_string(ix) + "].";
                for (const auto& [k, ti] : members) scope.typedefs[ep + k] = ti;
                for (const auto& [k, v] : iface_scope.params) scope.params[ep + k] = v;
                for (const auto& [k, wb] : iface_scope.wide_params) scope.wide_params[ep + k] = wb;
            }
        }

        IfacePortInfo info;
        info.iface_name = iface_name;
        info.view = modport_name.value_or("");
        info.has_aliases = !aliases.empty();
        info.indices = indices;

        std::vector<std::pair<std::optional<int64_t>, std::string>> prefixes;
        if (indices) {
            for (int64_t idx : *indices)
                prefixes.emplace_back(idx, pname + "[" + std::to_string(idx) + "]");
        } else {
            prefixes.emplace_back(std::nullopt, pname);
        }

        for (const auto& [opt_idx, pfx] : prefixes) {
            auto expose = [&](const std::string& mname, const std::string& backing,
                              const TypeInfo& ti, bool is_net, const DeclaratorSyntax* decl,
                              std::optional<int64_t> shift = std::nullopt) {
                TokenKind dir_tok = TokenKind::InOutKeyword;
                if (auto it = mp_dirs.find(mname); it != mp_dirs.end()) dir_tok = it->second;
                std::string flat_name = pfx + "." + mname;
                UhdmNode* sig = emit_signal_decl(scope, mod_id, flat_name, ti, is_net, decl, /*is_port=*/true, sm);
                UhdmNode* port = create_port(mod_id, flat_name, token_to_vpi_dir(dir_tok), sig, ti, port_idx++, loc_syn, sm);
                if (sig && dir_tok == TokenKind::InputKeyword) modport_inputs_.insert(sig);
                info.expanded.push_back(IfacePortInfo::MemberPort{opt_idx, mname, backing, shift, port});
            };
            // A declaration can supply multiple aliases, including separate
            // read and write views. An alias can also shadow a raw member.
            std::unordered_set<std::string> bound;
            auto add_member_port = [&](const std::string& raw, const TypeInfo& ti, bool is_net, const DeclaratorSyntax* decl) {
                bool shadowed = false;
                for (const auto& [visible, backing, range] : aliases) {
                    if (visible == raw) shadowed = true;
                    if (backing != raw) continue;
                    if (!range) {
                        expose(visible, backing, ti, is_net, decl);
                    } else {
                        const auto [l, r] = *range;
                        const auto in_bounds = [&](int64_t i) {
                            return i >= std::min(ti.left, ti.right) && i <= std::max(ti.left, ti.right);
                        };
                        if (!ti.has_explicit_range || !ti.packed_dims.empty() || !ti.typedef_udims.empty() ||
                            (decl && !decl->dimensions.empty()) || !in_bounds(l) || !in_bounds(r) ||
                            (l != r && (l < r) != (ti.left < ti.right)) ||
                            (ti.var_kind != UhdmObjectType::LogicVar && ti.var_kind != UhdmObjectType::BitVar))
                            continue; // Report the unbound alias below.
                        TypeInfo projected;
                        projected.width = std::abs(l - r) + 1;
                        projected.left = projected.width - 1;
                        projected.has_explicit_range = true;
                        projected.is_two_state = ti.is_two_state;
                        projected.var_kind = ti.var_kind;
                        projected.typespec = db_.create(ti.is_two_state ? UhdmObjectType::BitTypespec
                                                                        : UhdmObjectType::LogicTypespec);
                        projected.typespec->parent = mod_id;
                        projected.typespec->add_list_ref("Ranges", make_range(projected.left, 0, projected.typespec));
                        expose(visible, backing, projected, is_net, decl, std::abs(r - ti.right));
                    }
                    bound.insert(visible);
                }
                if (!shadowed && (!filter_by_mp || mp_dirs.contains(raw)))
                    expose(raw, raw, ti, is_net, decl);
            };
            // Interface header ports (`interface i(input logic clk)`) are members too: `port.clk` (Phase 1d).
            // A modport rarely lists them, so they are exposed regardless of the modport filter.
            if (iface_def.syntax->header && iface_def.syntax->header->ports &&
                iface_def.syntax->header->ports->kind == SyntaxKind::AnsiPortList) {
                const bool saved_filter = filter_by_mp;
                filter_by_mp = false;
                TypeInfo hti;
                hti.width = 1;
                bool h_is_net = true;
                for (const auto* pm : static_cast<const AnsiPortListSyntax*>(iface_def.syntax->header->ports)->ports) {
                    if (!pm || pm->kind != SyntaxKind::ImplicitAnsiPort) continue;
                    const auto* iap = static_cast<const ImplicitAnsiPortSyntax*>(pm);
                    if (!iap->declarator) continue;
                    const DataTypeSyntax* dt = nullptr;
                    if (iap->header && iap->header->kind == SyntaxKind::VariablePortHeader) {
                        dt = static_cast<const VariablePortHeaderSyntax*>(iap->header)->dataType;
                        h_is_net = false;
                    } else if (iap->header && iap->header->kind == SyntaxKind::NetPortHeader) {
                        dt = static_cast<const NetPortHeaderSyntax*>(iap->header)->dataType;
                        h_is_net = true;
                    }
                    if (dt) hti = resolve_data_type(dt, iface_scope, mod_id, iface_def.sm);
                    add_member_port(std::string(iap->declarator->name.value_text()), hti, h_is_net, iap->declarator);
                }
                filter_by_mp = saved_filter;
            }
            // Data/net members, including those inside a bare `generate ... endgenerate` region.
            // `pre` prefixes member names of nested interface instances (`if1 i1 ();` inside the interface ->
            // members `i1.var1`), so `port.i1.var1` exists and wires to `actual.i1.var1` (Phase 1d).
            auto add_members = [&](auto&& self, const SyntaxList<MemberSyntax>& members, const ModuleDef& def,
                                   ScopeContext& dscope, const std::string& pre, int depth) -> void {
                if (depth > 4) return;
                for (const auto* mem : members) {
                    if (!mem) continue;
                    if (mem->kind == SyntaxKind::DataDeclaration) {
                        const auto* dd = static_cast<const DataDeclarationSyntax*>(mem);
                        TypeInfo ti = resolve_data_type(dd->type, dscope, mod_id, def.sm);
                        for (const auto* decl : dd->declarators)
                            add_member_port(pre + std::string(decl->name.value_text()), ti, false, decl);
                    } else if (mem->kind == SyntaxKind::NetDeclaration) {
                        const auto* nd = static_cast<const NetDeclarationSyntax*>(mem);
                        TypeInfo ti = resolve_data_type(nd->type, dscope, mod_id, def.sm);
                        for (const auto* decl : nd->declarators)
                            add_member_port(pre + std::string(decl->name.value_text()), ti, true, decl);
                    } else if (mem->kind == SyntaxKind::GenerateRegion) {
                        self(self, static_cast<const GenerateRegionSyntax*>(mem)->members, def, dscope, pre, depth);
                    } else if (mem->kind == SyntaxKind::HierarchyInstantiation) {
                        const auto* hi = static_cast<const HierarchyInstantiationSyntax*>(mem);
                        auto nit = interfaces_.find(std::string(hi->type.value_text()));
                        if (nit == interfaces_.end() || !nit->second.syntax) continue;
                        ScopeContext nscope = eval_iface_scope_params(nit->second, nullptr);
                        const bool saved = filter_by_mp;
                        filter_by_mp = false;
                        for (const auto* inst : hi->instances) {
                            if (!inst || !inst->decl || !inst->decl->dimensions.empty()) continue;
                            self(self, nit->second.syntax->members, nit->second, nscope,
                                 pre + std::string(inst->decl->name.value_text()) + ".", depth + 1);
                        }
                        filter_by_mp = saved;
                    }
                }
            };
            add_members(add_members, iface_def.syntax->members, iface_def, iface_scope, std::string(), 0);
            for (const auto& alias : aliases)
                if (!bound.contains(alias.visible))
                    add_error("VFE_MODPORT_EXPRESSION " + mod_id->file + ":" + std::to_string(mod_id->line_no) +
                              " unresolved or invalid range " + pfx + "." + alias.visible + " -> " + alias.backing);
        }
        return info;
    }

    void wire_interface_port_conn(
        const IfacePortInfo& ifinfo,
        const PropertyExprSyntax* actual_prop,
        const std::string& fallback_name,
        const ScopeContext& scope,
        const text::SourceManager* sm, size_t arr_n = 1, size_t arr_ek = 0) {
        std::vector<std::string> base_parts;
        const ExpressionSyntax* actual_expr = unwrap_prop_expr(actual_prop);
        std::optional<std::pair<std::string, int64_t>> arr_elem;
        if (actual_expr && !ifinfo.indices) arr_elem = array_actual_elem(actual_expr, scope, arr_n, arr_ek);
        if (arr_elem && scope.lookup_iface_array(arr_elem->first)) {
            // instance array element k takes element k of an interface-array actual (`sub s[2] (.i(ifa[0:1]))`)
            base_parts.push_back(arr_elem->first + "[" + std::to_string(arr_elem->second) + "]");
        } else if (actual_expr) {
            if (!collect_dotted_parts_eval(actual_expr, scope, base_parts)) {
                std::string s = SyntaxPrinter{}.print(*actual_expr).str();
                size_t pos = 0;
                while (pos < s.size()) {
                    size_t dot = s.find('.', pos);
                    std::string part = (dot == std::string::npos) ? s.substr(pos) : s.substr(pos, dot - pos);
                    size_t b = part.find_first_not_of(" \t\r\n");
                    size_t e = part.find_last_not_of(" \t\r\n");
                    if (b != std::string::npos) base_parts.push_back(part.substr(b, e - b + 1));
                    if (dot == std::string::npos) break;
                    pos = dot + 1;
                }
            }
        } else if (!fallback_name.empty()) {
            base_parts.push_back(fallback_name);
        }
        if (base_parts.empty()) return;
        if (base_parts.size() >= 2) {
            if (auto it = interfaces_.find(ifinfo.iface_name); it != interfaces_.end()) {
                if (interface_has_modport(it->second, base_parts.back()))
                    base_parts.pop_back();
            }
        }
        std::optional<std::vector<int64_t>> actual_array_idxs;
        if (ifinfo.indices && base_parts.size() == 1) {
            if (auto arr = scope.lookup_iface_array(base_parts[0]))
                actual_array_idxs = std::move(arr->second);
        }
        const std::unordered_set<std::string>* allowed_mp_members = nullptr;
        if (base_parts.size() == 1) {
            size_t br = base_parts[0].find('[');
            std::string base_root = (br == std::string::npos) ? base_parts[0] : base_parts[0].substr(0, br);
            allowed_mp_members = scope.lookup_iface_port_mp_members(base_root);
            for (const auto* context = &scope; context && allowed_mp_members; context = context->parent) {
                const auto view = context->iface_port_views.find(base_root);
                if (view == context->iface_port_views.end()) continue;
                if ((ifinfo.has_aliases || view->second.second) && view->second.first != ifinfo.view) {
                    add_error("VFE_MODPORT_EXPRESSION " + (scope.scope_node ? scope.scope_node->file : std::string{}) + ":" +
                              std::to_string(scope.scope_node ? scope.scope_node->line_no : 0) + " cannot rebind " + base_root +
                              " from " + view->second.first + " to " + ifinfo.view);
                    return;
                }
                break;
            }
        }
        for (const auto& mp : ifinfo.expanded) {
            if (allowed_mp_members && allowed_mp_members->find(mp.mname) == allowed_mp_members->end())
                continue;
            std::vector<std::string> full_parts = base_parts;
            if (mp.idx && ifinfo.indices && actual_array_idxs) {
                for (size_t pos = 0; pos < ifinfo.indices->size(); ++pos) {
                    if ((*ifinfo.indices)[pos] == *mp.idx && pos < actual_array_idxs->size()) {
                        full_parts.back() += "[" + std::to_string((*actual_array_idxs)[pos]) + "]";
                        break;
                    }
                }
            }
            // Only a concrete instance uses the backing path. When a
            // restricted port is forwarded, its public name is already bound.
            const auto& member = allowed_mp_members ? mp.mname : mp.backing;
            for (size_t p0 = 0;;) {
                size_t d = member.find('.', p0);
                full_parts.push_back(member.substr(p0, d == std::string::npos ? std::string::npos : d - p0));
                if (d == std::string::npos) break;
                p0 = d + 1;
            }
            UhdmNode* hp = db_.create(UhdmObjectType::HierPath);
            hp->parent = mp.port;
            if (actual_expr) set_loc(hp, actual_expr, sm);
            hp->set_string("VpiFullName", join_dotted(full_parts));
            for (size_t i = 0; i < full_parts.size(); ++i) {
                UhdmNode* ro = db_.create(UhdmObjectType::RefObj);
                ro->parent = hp;
                ro->set_string("VpiName", full_parts[i]);
                if (i == 0) {
                    if (UhdmNode* decl_id = scope.lookup_decl(full_parts[i]))
                        ro->set_ref("Actual_group", decl_id);
                }
                hp->add_list_ref("Path_elems", ro);
            }
            if (mp.input_shift && !allowed_mp_members) {
                // Match slice_array_conn's hierarchical rvalue convention.
                // The fixed-width formal truncates the logical shift result.
                auto* op = db_.create(UhdmObjectType::Operation);
                op->parent = mp.port;
                op->set_int("VpiOpType", UhdmVpi::VpiRShiftOp);
                hp->parent = op;
                op->add_list_ref("Operands", hp);
                op->add_list_ref("Operands", make_uint_const(*mp.input_shift));
                mp.port->set_ref("High_conn", op);
            } else {
                mp.port->set_ref("High_conn", hp);
            }
        }
    }

    static std::optional<int64_t> parse_int_text(std::string_view sv) {
        int64_t acc = 0;
        bool any = false;
        for (char c : sv) {
            if (c == '_') continue;
            if (c >= '0' && c <= '9') { acc = acc * 10 + (c - '0'); any = true; }
            else return std::nullopt;
        }
        return any ? std::optional<int64_t>(acc) : std::nullopt;
    }

    static std::optional<int64_t> parse_vector_literal_i64(const IntegerVectorExpressionSyntax* vec) {
        if (!vec) return std::nullopt;
        std::string_view base = vec->base.raw_text;
        std::string_view digits = vec->value.raw_text;
        int radix = 10;
        for (char c : base) {
            char lc = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
            if (lc == 'b') radix = 2;
            else if (lc == 'o') radix = 8;
            else if (lc == 'd') radix = 10;
            else if (lc == 'h') radix = 16;
        }
        uint64_t acc = 0;
        for (char c : digits) {
            if (c == '_') continue;
            char lc = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
            int d = -1;
            if (lc >= '0' && lc <= '9') d = lc - '0';
            else if (lc >= 'a' && lc <= 'f') d = lc - 'a' + 10;
            else return std::nullopt; // x / z
            if (d >= radix) return std::nullopt;
            acc = acc * static_cast<uint64_t>(radix) + static_cast<uint64_t>(d);
        }
        return static_cast<int64_t>(acc);
    }

    // ------------------------------------------------------------------------
    // Constants & Typespecs
    // ------------------------------------------------------------------------

    UhdmNode* make_uint_const(int64_t value, int64_t size_bits = 32, bool is_signed = false) {
        UhdmNode* c = db_.create(UhdmObjectType::Constant);
        c->set_int("VpiSize", size_bits);
        c->set_int("VpiConstType", is_signed ? UhdmVpi::VpiIntConst : 9 /* vpiUIntConst */);
        c->set_string("VpiValue", (is_signed ? "INT:" : "UINT:") + std::to_string(value));
        c->set_string("VpiDecompile", std::to_string(value));
        return c;
    }

    UhdmNode* make_range(int64_t left, int64_t right, UhdmNode* parent) {
        UhdmNode* r = db_.create(UhdmObjectType::Range);
        r->parent = parent;
        int64_t sz = std::abs(left - right) + 1;
        r->set_int("VpiSize", sz);
        UhdmNode* l = make_uint_const(left, 32, left < 0);
        UhdmNode* ri = make_uint_const(right, 32, right < 0);
        l->parent = r;
        ri->parent = r;
        r->set_ref("Left_expr", l);
        r->set_ref("Right_expr", ri);
        return r;
    }

    UhdmNode* wrap_ref_typespec(UhdmNode* actual_ts, UhdmNode* parent) {
        UhdmNode* rt = db_.create(UhdmObjectType::RefTypespec);
        rt->parent = parent;
        if (actual_ts) {
            if (!actual_ts->name().empty())
                rt->set_string("VpiName", actual_ts->name());
            rt->set_ref("Actual_typespec", actual_ts);
        }
        return rt;
    }

    std::optional<std::pair<int64_t, int64_t>> eval_dim_range(const VariableDimensionSyntax* dim, const ScopeContext& scope) {
        if (!dim || !dim->specifier || dim->specifier->kind != SyntaxKind::RangeDimensionSpecifier)
            return std::nullopt;
        const auto* rds = static_cast<const RangeDimensionSpecifierSyntax*>(dim->specifier);
        if (!rds->selector) return std::nullopt;
        if (rds->selector->kind == SyntaxKind::SimpleRangeSelect) {
            const auto* rs = static_cast<const RangeSelectSyntax*>(rds->selector);
            auto l = eval_const(rs->left, scope);
            auto r = eval_const(rs->right, scope);
            if (l && r) return std::make_pair(*l, *r);
        } else if (rds->selector->kind == SyntaxKind::BitSelect) {
            const auto* bs = static_cast<const BitSelectSyntax*>(rds->selector);
            if (auto sz = eval_const(bs->expr, scope); sz && *sz >= 0)
                return std::make_pair(int64_t{0}, std::max<int64_t>(0, *sz - 1));
        }
        return std::nullopt;
    }

    // Typedef-only classes need no new runtime ClassDefn. Bind actuals
    // in the caller, then evaluate dependent defaults in declaration order.
    // Keep one immutable member table per alias, separate from the template.
    std::unordered_map<UhdmNode*, const ClassDeclarationSyntax*> type_templates_;
    std::unordered_set<UhdmNode*> parameterized_classes_;
    std::vector<std::unordered_map<std::string, TypeInfo>> type_instances_;
    std::unordered_set<UhdmNode*> resolving_types_;

    std::optional<TypeInfo> specialize_types(const ClassNameSyntax* name, ScopeContext& caller,
                                             UhdmNode* owner, const text::SourceManager* sm) {
        const auto* base = caller.lookup_typedef(std::string(name->identifier.value_text()));
        if (!base || base->var_kind != UhdmObjectType::ClassVar || !base->typespec || !name->parameters)
            return std::nullopt;
        auto* cd = base->typespec->get_field_ref("Class_defn");
        auto found = type_templates_.find(cd);
        if (found == type_templates_.end()) return std::nullopt;
        const auto* cls = found->second;
        auto invalid = [&](const char* reason) -> std::optional<TypeInfo> {
            add_error("VFE_CLASS_TYPE " + cd->file + ":" + std::to_string(cd->line_no) +
                      " " + cd->name() + ": " + reason);
            return std::nullopt;
        };
        if (!resolving_types_.insert(cd).second) return invalid("recursive specialization");
        struct Guard {
            std::unordered_set<UhdmNode*>& active;
            UhdmNode* key;
            ~Guard() { active.erase(key); }
        } guard{resolving_types_, cd};

        std::vector<const ExpressionSyntax*> ordered;
        std::unordered_map<std::string, const ExpressionSyntax*> named;
        for (auto* arg : name->parameters->parameters) {
            if (arg->kind == SyntaxKind::OrderedParamAssignment)
                ordered.push_back(static_cast<const OrderedParamAssignmentSyntax*>(arg)->expr);
            else if (arg->kind == SyntaxKind::NamedParamAssignment) {
                auto* n = static_cast<const NamedParamAssignmentSyntax*>(arg);
                if (!named.emplace(std::string(n->name.value_text()), n->expr).second)
                    return invalid("duplicate named parameter");
            } else return invalid("unsupported argument");
        }
        if (!ordered.empty() && !named.empty()) return invalid("mixed parameter styles");
        size_t pos = 0;
        auto take = [&](const std::string& key, bool local) -> const ExpressionSyntax* {
            if (local) return nullptr;
            if (pos < ordered.size()) return ordered[pos++];
            auto arg = named.extract(key);
            return arg.empty() ? nullptr : arg.mapped();
        };
        ScopeContext instance;
        instance.parent = &root_scope_;
        instance.scope_node = cd;
        instance.hier_path = cd->full_name();
        for (auto* formal : cls->parameters->declarations) {
            if (formal->kind == SyntaxKind::ParameterDeclaration) {
                auto* pd = static_cast<const ParameterDeclarationSyntax*>(formal);
                for (auto* d : pd->declarators) {
                    std::string key(d->name.value_text());
                    auto* arg = take(key, pd->keyword.kind == TokenKind::LocalParamKeyword);
                    auto val = arg ? eval_const(arg, caller) :
                        d->initializer ? eval_const(d->initializer->expr, instance) : std::nullopt;
                    if (!val) return invalid("unresolved constant parameter");
                    if (*val < INT32_MIN || *val > INT32_MAX) return invalid("parameter outside signed 32-bit range");
                    instance.params[key] = *val;
                    instance.wide_params[key] = ConstBits::from_i64(*val, 32, true);
                }
            } else if (formal->kind == SyntaxKind::TypeParameterDeclaration) {
                auto* pd = static_cast<const TypeParameterDeclarationSyntax*>(formal);
                for (auto* d : pd->declarators) {
                    std::string key(d->name.value_text());
                    auto* arg = take(key, pd->keyword.kind == TokenKind::LocalParamKeyword);
                    if (arg) {
                        auto ti = try_resolve_type_expr(arg, caller, owner, sm);
                        if (!ti) return invalid("unresolved type argument");
                        instance.typedefs[key] = *ti;
                    } else if (d->assignment && d->assignment->type)
                        instance.typedefs[key] = resolve_data_type(d->assignment->type, instance, cd, sm);
                    else return invalid("missing type argument");
                }
            } else return invalid("unsupported formal parameter");
        }
        if (pos != ordered.size() || !named.empty()) return invalid("unknown or extra parameter");
        for (auto* item : cls->items) {
            const SyntaxNode* decl = item;
            if (item->kind == SyntaxKind::ClassPropertyDeclaration)
                decl = static_cast<const ClassPropertyDeclarationSyntax*>(item)->declaration;
            if (!decl || decl->kind != SyntaxKind::TypedefDeclaration) return std::nullopt;
            auto* td = static_cast<const TypedefDeclarationSyntax*>(decl);
            TypeInfo ti = resolve_data_type(td->type, instance, cd, sm);
            for (auto* dim : td->dimensions) ti.typedef_udims.push_back(dim);
            instance.typedefs[std::string(td->name.value_text())] = ti;
        }
        TypeInfo specialized = *base;
        type_instances_.push_back(std::move(instance.typedefs));
        specialized.type_instance = type_instances_.size();
        return specialized;
    }

    std::optional<TypeInfo> class_member_type(const ScopedNameSyntax* sc, ScopeContext& scope,
                                              UhdmNode* owner, const text::SourceManager* sm) {
        if (!sc->left || !sc->right || sc->right->kind != SyntaxKind::IdentifierName) return std::nullopt;
        std::optional<TypeInfo> actual;
        if (sc->left->kind == SyntaxKind::ClassName)
            actual = specialize_types(static_cast<const ClassNameSyntax*>(sc->left), scope, owner, sm);
        else if (sc->left->kind == SyntaxKind::IdentifierName) {
            if (auto* alias = scope.lookup_typedef(extract_name_text(sc->left))) actual = *alias;
        }
        if (!actual || !actual->type_instance) return std::nullopt;
        const auto& members = type_instances_.at(actual->type_instance - 1);
        if (auto it = members.find(extract_name_text(sc->right)); it != members.end()) return it->second;
        // An expression may be a value member, not a type. Leave it to
        // ordinary expression resolution rather than inventing a type.
        return std::nullopt;
    }

    TypeInfo resolve_data_type(const DataTypeSyntax* dt, ScopeContext& scope, UhdmNode* owner, const text::SourceManager* sm) {
        TypeInfo info;
        if (!dt) {
            UhdmNode* ts = db_.create(UhdmObjectType::LogicTypespec);
            ts->parent = owner;
            info.typespec = ts;
            return info;
        }

        switch (dt->kind) {
            case SyntaxKind::ImplicitType: {
                const auto* imp = static_cast<const ImplicitTypeSyntax*>(dt);
                info.is_signed = (imp->signing.kind == TokenKind::SignedKeyword);
                UhdmNode* ts = db_.create(UhdmObjectType::LogicTypespec);
                ts->parent = owner;
                ts->set_bool("VpiSigned", info.is_signed);
                apply_packed_dims(imp->dimensions, scope, ts, info);
                info.typespec = ts;
                info.var_kind = UhdmObjectType::LogicVar;
                return info;
            }
            case SyntaxKind::LogicType:
            case SyntaxKind::RegType:
            case SyntaxKind::BitType: {
                const auto* it = static_cast<const IntegerTypeSyntax*>(dt);
                bool is_bit = (dt->kind == SyntaxKind::BitType);
                info.is_signed = (it->signing.kind == TokenKind::SignedKeyword);
                info.is_two_state = is_bit;
                info.declared_scalar = it->dimensions.empty();
                UhdmNode* ts = db_.create(is_bit ? UhdmObjectType::BitTypespec : UhdmObjectType::LogicTypespec);
                ts->parent = owner;
                set_loc(ts, dt, sm);
                ts->set_bool("VpiSigned", info.is_signed);
                apply_packed_dims(it->dimensions, scope, ts, info);
                info.typespec = ts;
                info.var_kind = is_bit ? UhdmObjectType::BitVar : UhdmObjectType::LogicVar;
                return info;
            }
            case SyntaxKind::ByteType:
            case SyntaxKind::ShortIntType:
            case SyntaxKind::IntType:
            case SyntaxKind::LongIntType:
            case SyntaxKind::IntegerType:
            case SyntaxKind::TimeType: {
                const auto* it = static_cast<const IntegerTypeSyntax*>(dt);
                bool is_unsigned = (it->signing.kind == TokenKind::UnsignedKeyword);
                UhdmObjectType ts_kind = UhdmObjectType::IntTypespec;
                switch (dt->kind) {
                    case SyntaxKind::ByteType:     info.width = 8;  info.is_two_state = true;  info.is_signed = !is_unsigned; ts_kind = UhdmObjectType::ByteTypespec; info.var_kind = UhdmObjectType::ByteVar; break;
                    case SyntaxKind::ShortIntType: info.width = 16; info.is_two_state = true;  info.is_signed = !is_unsigned; ts_kind = UhdmObjectType::ShortIntTypespec; info.var_kind = UhdmObjectType::ShortIntVar; break;
                    case SyntaxKind::IntType:      info.width = 32; info.is_two_state = true;  info.is_signed = !is_unsigned; ts_kind = UhdmObjectType::IntTypespec; info.var_kind = UhdmObjectType::IntVar; break;
                    case SyntaxKind::LongIntType:  info.width = 64; info.is_two_state = true;  info.is_signed = !is_unsigned; ts_kind = UhdmObjectType::LongIntTypespec; info.var_kind = UhdmObjectType::LongIntVar; break;
                    case SyntaxKind::IntegerType:  info.width = 32; info.is_two_state = false; info.is_signed = !is_unsigned; ts_kind = UhdmObjectType::IntegerTypespec; info.var_kind = UhdmObjectType::IntegerVar; break;
                    case SyntaxKind::TimeType:     info.width = 64; info.is_two_state = false; info.is_signed = false; ts_kind = UhdmObjectType::TimeTypespec; info.var_kind = UhdmObjectType::TimeVar; break;
                    default: break;
                }
                UhdmNode* ts = db_.create(ts_kind);
                ts->parent = owner;
                set_loc(ts, dt, sm);
                if (ts_kind != UhdmObjectType::TimeTypespec)
                    ts->set_bool("VpiSigned", info.is_signed);
                info.typespec = ts;
                return info;
            }
            case SyntaxKind::RealType:
            case SyntaxKind::ShortRealType:
            case SyntaxKind::RealTimeType: {
                UhdmNode* ts = db_.create(UhdmObjectType::RealTypespec);
                ts->parent = owner;
                set_loc(ts, dt, sm);
                info.width = 64;
                info.is_signed = true;
                info.is_two_state = true;
                info.typespec = ts;
                info.var_kind = UhdmObjectType::RealVar;
                return info;
            }
            case SyntaxKind::StringType: {
                UhdmNode* ts = db_.create(UhdmObjectType::StringTypespec);
                ts->parent = owner;
                set_loc(ts, dt, sm);
                info.width = 64;
                info.is_signed = false;
                info.is_two_state = true;
                info.typespec = ts;
                info.var_kind = UhdmObjectType::StringVar;
                return info;
            }
            case SyntaxKind::StructType:
            case SyntaxKind::UnionType: {
                const auto* su = static_cast<const StructUnionTypeSyntax*>(dt);
                bool is_union = (dt->kind == SyntaxKind::UnionType);
                UhdmNode* ts = db_.create(is_union ? UhdmObjectType::UnionTypespec : UhdmObjectType::StructTypespec);
                ts->parent = owner;
                set_loc(ts, dt, sm);
                bool packed = !su->packed.is_empty();
                ts->set_bool("VpiPacked", packed);
                if (is_union && su->taggedOrSoft.kind == TokenKind::TaggedKeyword)
                    ts->set_bool("VpiTagged", true);
                int64_t total_width = 0;
                bool any_four_state = false;
                for (const auto* mem : su->members) {
                    TypeInfo mti = resolve_data_type(mem->type, scope, ts, sm);
                    if (!mti.is_two_state) any_four_state = true;
                    for (const auto* decl : mem->declarators) {
                        UhdmNode* tm = db_.create(UhdmObjectType::TypespecMember);
                        tm->parent = ts;
                        set_loc(tm, decl, sm);
                        tm->set_string("VpiName", std::string(decl->name.value_text()));
                        tm->set_ref("Typespec", wrap_ref_typespec(mti.typespec, tm));
                        if (!packed && decl->initializer && decl->initializer->expr)
                            tm->set_ref("Default_value", lower_expr(decl->initializer->expr, scope, tm, sm));
                        ts->add_list_ref("Members", tm);
                        if (is_union) total_width = std::max(total_width, mti.width);
                        else total_width += mti.width;
                    }
                }
                info.typespec = ts;
                info.width = std::max<int64_t>(1, total_width);
                info.is_signed = (su->signing.kind == TokenKind::SignedKeyword);
                info.is_two_state = !any_four_state;
                info.var_kind = is_union ? UhdmObjectType::UnionVar : UhdmObjectType::StructVar;
                return info;
            }
            case SyntaxKind::EnumType: {
                const auto* en = static_cast<const EnumTypeSyntax*>(dt);
                UhdmNode* ts = db_.create(UhdmObjectType::EnumTypespec);
                ts->parent = owner;
                set_loc(ts, dt, sm);
                TypeInfo base_ti = en->baseType
                    ? resolve_data_type(en->baseType, scope, ts, sm)
                    : resolve_data_type(nullptr, scope, ts, sm);
                if (!en->baseType) {
                    base_ti.width = 32;
                    base_ti.is_signed = true;
                    base_ti.is_two_state = true;
                    base_ti.typespec = db_.create(UhdmObjectType::IntTypespec);
                    base_ti.typespec->parent = ts;
                    base_ti.typespec->set_bool("VpiSigned", true);
                }
                ts->set_ref("Base_typespec", wrap_ref_typespec(base_ti.typespec, ts));
                int64_t next_val = 0;
                auto add_enum_const = [&](const std::string& ename, const DeclaratorSyntax* decl) {
                    UhdmNode* ec = db_.create(UhdmObjectType::EnumConst);
                    ec->parent = ts;
                    set_loc(ec, decl, sm);
                    ec->set_string("VpiName", ename);
                    ec->set_int("VpiSize", base_ti.width);
                    ec->set_string("VpiValue", "UINT:" + std::to_string(next_val));
                    ec->set_string("VpiDecompile", std::to_string(next_val));
                    ts->add_list_ref("Enum_consts", ec);
                    scope.enums[ename] = EnumConstInfo{ename, next_val, base_ti.width, base_ti.is_signed, ec};
                    scope.wide_params[ename] = ConstBits::from_i64(next_val, static_cast<uint32_t>(std::max<int64_t>(1, base_ti.width)), base_ti.is_signed);
                    if (next_val == std::numeric_limits<int64_t>::max())
                        unresolved_enum_types_.insert(ts);
                    else ++next_val;
                };
                for (const auto* decl : en->members) {
                    if (decl->initializer && decl->initializer->expr) {
                        if (auto v = eval_const(decl->initializer->expr, scope))
                            next_val = *v;
                        else unresolved_enum_types_.insert(ts);
                    }
                    std::string base_name(decl->name.value_text());
                    if (!decl->dimensions.empty()) {
                        if (auto rng = eval_dim_range(decl->dimensions[0], scope)) {
                            if (decl->dimensions.size()!=1 || rng->first<0 || rng->second<0)
                                unresolved_enum_types_.insert(ts);
                            int64_t start_i = rng->first;
                            int64_t end_i = rng->second;
                            int64_t step = (start_i <= end_i) ? 1 : -1;
                            int64_t count = 0;
                            for (int64_t idx = start_i; count < 1024; idx += step, ++count) {
                                add_enum_const(base_name + std::to_string(idx), decl);
                                if (idx == end_i) break;
                            }
                            // A truncated set of labels would bias every random draw.
                            if (count == 1024) unresolved_enum_types_.insert(ts);
                            continue;
                        }
                        unresolved_enum_types_.insert(ts);
                    }
                    add_enum_const(base_name, decl);
                }
                info.typespec = ts;
                info.width = base_ti.width;
                info.is_signed = base_ti.is_signed;
                info.is_two_state = base_ti.is_two_state;
                info.var_kind = UhdmObjectType::EnumVar;
                return info;
            }
            case SyntaxKind::NamedType: {
                const auto* nt = static_cast<const NamedTypeSyntax*>(dt);
                // An identity-only actual can distinguish static pools, but
                // it cannot be lowered as an ordinary runtime variable.
                if (nt->name && nt->name->kind == SyntaxKind::IdentifierName) {
                    const auto* bound = scope.lookup_typedef(extract_name_text(nt->name));
                    if (bound && bound->identity_only) {
                        auto* where = scope.scope_node ? scope.scope_node : bound->identity_only;
                        add_error("VFE_STATIC_TYPE " + where->file + ":" + std::to_string(where->line_no) +
                                  " unsupported class type argument in storage declaration");
                        return *bound;
                    }
                }
                const IdentifierSelectNameSyntax* sel_name = nullptr;
                const TypeInfo* btd_sel = nullptr;
                ScopeContext pkg_tmp;
                if (nt->name && nt->name->kind == SyntaxKind::IdentifierSelectName) {
                    sel_name = static_cast<const IdentifierSelectNameSyntax*>(nt->name);
                    btd_sel = scope.lookup_typedef(std::string(sel_name->identifier.value_text()));
                } else if (nt->name && nt->name->kind == SyntaxKind::ScopedName) {
                    const auto* sc = static_cast<const ScopedNameSyntax*>(nt->name);
                    if (sc->separator.kind == TokenKind::Dot && sc->right &&
                        sc->right->kind == SyntaxKind::IdentifierSelectName) {
                        sel_name = static_cast<const IdentifierSelectNameSyntax*>(sc->right);
                        std::vector<std::string> parts;
                        if (collect_dotted_parts_eval(sc->left, scope, parts)) {
                            parts.emplace_back(sel_name->identifier.value_text());
                            btd_sel = scope.lookup_typedef(join_dotted(parts));
                        }
                    } else if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                        sc->right && sc->right->kind == SyntaxKind::IdentifierSelectName) {
                        sel_name = static_cast<const IdentifierSelectNameSyntax*>(sc->right);
                        std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                        std::string tn(sel_name->identifier.value_text());
                        import_package_into(pn, "*", pkg_tmp);
                        btd_sel = pkg_tmp.lookup_typedef(tn);
                    }
                }
                if (sel_name && btd_sel) {
                    int64_t base_w = std::max<int64_t>(1, btd_sel->width);
                    std::vector<std::pair<int64_t, int64_t>> all_dims;
                    for (const auto* sel : sel_name->selectors) {
                        if (sel->selector && sel->selector->kind == SyntaxKind::SimpleRangeSelect) {
                            const auto* rs = static_cast<const RangeSelectSyntax*>(sel->selector);
                            int64_t l = eval_const(rs->left, scope).value_or(0);
                            int64_t r = eval_const(rs->right, scope).value_or(0);
                            all_dims.emplace_back(l, r);
                        } else if (sel->selector && sel->selector->kind == SyntaxKind::BitSelect) {
                            const auto* bs = static_cast<const BitSelectSyntax*>(sel->selector);
                            int64_t sz = eval_const(bs->expr, scope).value_or(1);
                            all_dims.emplace_back(0, std::max<int64_t>(0, sz - 1));
                        }
                    }
                    if (!btd_sel->packed_dims.empty()) {
                        all_dims.insert(all_dims.end(), btd_sel->packed_dims.begin(), btd_sel->packed_dims.end());
                    } else if (btd_sel->has_explicit_range) {
                        all_dims.emplace_back(btd_sel->left, btd_sel->right);
                    } else if (base_w > 1) {
                        all_dims.emplace_back(base_w - 1, 0);
                    }
                    int64_t tw = 1;
                    for (const auto& [l, r] : all_dims) tw *= std::abs(l - r) + 1;
                    UhdmNode* pts = db_.create(UhdmObjectType::LogicTypespec);
                    pts->parent = owner;
                    for (auto [left, right] : all_dims)
                        pts->add_list_ref("Ranges", make_range(left, right, pts));
                    info.typespec = pts;
                    info.width = tw;
                    info.is_signed = btd_sel->is_signed;
                    info.is_two_state = btd_sel->is_two_state;
                    info.packed_dims = std::move(all_dims);
                    info.elem_struct_ts = unwrap_to_struct_typespec(btd_sel->typespec);
                    if (!info.elem_struct_ts) info.elem_struct_ts = btd_sel->elem_struct_ts;
                    if (info.elem_struct_ts) elem_struct_ts_by_ts_[pts] = info.elem_struct_ts;
                    if (info.packed_dims.size() >= 2) packed_dims_by_ts_[pts] = info.packed_dims;
                    return info;
                }
                if (nt->name && nt->name->kind == SyntaxKind::ClassName) {
                    if (auto ti = specialize_types(static_cast<const ClassNameSyntax*>(nt->name), scope, owner, sm)) return *ti;
                    if (auto ti = replay_type(nt->name, scope)) return *ti;
                } else if (nt->name && nt->name->kind == SyntaxKind::ScopedName) {
                    std::vector<std::string> path;
                    if (collect_dotted_parts_eval(nt->name, scope, path)) {
                        if (const auto* member = scope.lookup_typedef(join_dotted(path))) return *member;
                    }
                    if (auto ti = class_member_type(static_cast<const ScopedNameSyntax*>(nt->name), scope, owner, sm)) return *ti;
                }
                std::string tname = extract_name_text(nt->name);
                if (const auto* td = scope.lookup_typedef(tname)) return *td;
                // Check package::type
                if (nt->name && nt->name->kind == SyntaxKind::ScopedName) {
                    const auto* sc = static_cast<const ScopedNameSyntax*>(nt->name);
                    if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                        sc->right && sc->right->kind == SyntaxKind::IdentifierName) {
                        std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                        std::string tn(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                        // While P is being elaborated its export table is incomplete.
                        // A self-qualified type must bind locally, never to a $unit homonym.
                        if (owner && owner == scope.scope_node && owner->object_type() == UhdmObjectType::Package &&
                            owner->name() == pn) {
                            if (auto it = scope.typedefs.find(tn); it != scope.typedefs.end()) return it->second;
                            add_error("VFE_PACKAGE_TYPE " + owner->file + ":" + std::to_string(owner->line_no) +
                                      " unknown package type " + pn + "::" + tn);
                            return info;
                        }
                        ScopeContext tmp;
                        import_package_into(pn, "*", tmp);
                        if (const auto* td = tmp.lookup_typedef(tn)) return *td;
                    }
                    // `P::Cls #(args)`: parameterized class named through a package; resolve the class by its base name
                    if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                        sc->right && sc->right->kind == SyntaxKind::ClassName) {
                        std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                        std::string tn(static_cast<const ClassNameSyntax*>(sc->right)->identifier.value_text());
                        ScopeContext tmp;
                        import_package_into(pn, "*", tmp);
                        if (const auto* td = tmp.lookup_typedef(tn)) return *td;
                    }
                }
                UhdmNode* ts = db_.create(UhdmObjectType::LogicTypespec);
                ts->parent = owner;
                ts->set_string("VpiName", tname);
                info.typespec = ts;
                return info;
            }
            case SyntaxKind::VirtualInterfaceType: {
                const auto* vit = static_cast<const VirtualInterfaceTypeSyntax*>(dt);
                UhdmNode* ts = db_.create(UhdmObjectType::InterfaceTypespec);
                ts->parent = owner;
                set_loc(ts, dt, sm);
                ts->set_string("VpiName", std::string(vit->name.value_text()));
                // Only unparameterized definitions have an unambiguous
                // identity without a parameter binding record. Preserve
                // modport restrictions across packed database transport.
                ts->set_bool("VpiIsModPort", vit->modport != nullptr);
                if (auto it = interfaces_.find(ts->name()); !vit->parameters && it != interfaces_.end() &&
                    it->second.syntax && it->second.syntax->header && !it->second.syntax->header->parameters)
                    ts->set_string("VpiDefName", "work@" + ts->name());
                info.typespec = ts;
                info.width = 1;
                info.var_kind = UhdmObjectType::LogicVar;
                return info;
            }
            default: {
                UhdmNode* ts = db_.create(UhdmObjectType::LogicTypespec);
                ts->parent = owner;
                info.typespec = ts;
                return info;
            }
        }
    }

    void apply_packed_dims(SyntaxList<VariableDimensionSyntax> dimensions, const ScopeContext& scope,
                           UhdmNode* ts, TypeInfo& info) {
        if (dimensions.empty()) return;
        std::vector<std::pair<int64_t, int64_t>> dims;
        for (const auto* dim : dimensions) {
            if (auto rng = eval_dim_range(dim, scope))
                dims.push_back(*rng);
        }
        if (dims.empty()) return;
        if (dims.size() == 1) {
            info.has_explicit_range = true;
            info.left = dims[0].first;
            info.right = dims[0].second;
            info.width = std::abs(dims[0].first - dims[0].second) + 1;
            ts->set_bool("VpiVector", true);
            ts->add_list_ref("Ranges", make_range(dims[0].first, dims[0].second, ts));
        } else {
            int64_t total_width = 1;
            for (const auto& [l, r] : dims) total_width *= (std::abs(l - r) + 1);
            info.has_explicit_range = true;
            info.left = total_width - 1;
            info.right = 0;
            info.width = total_width;
            info.packed_dims = std::move(dims);
            packed_dims_by_ts_[ts] = info.packed_dims;
            ts->set_bool("VpiVector", true);
            // Storage is flat, but the public typespec must preserve
            // each packed axis, including its origin and direction.
            for (auto [left, right] : info.packed_dims)
                ts->add_list_ref("Ranges", make_range(left, right, ts));
        }
    }

    std::optional<TypeInfo> try_resolve_type_expr(const ExpressionSyntax* expr, ScopeContext& scope,
                                                  UhdmNode* owner, const text::SourceManager* sm) {
        if (!expr) return std::nullopt;
        if (expr->kind == SyntaxKind::IdentifierName) {
            std::string nm(static_cast<const IdentifierNameSyntax*>(expr)->identifier.value_text());
            if (const auto* td = scope.lookup_typedef(nm)) return *td;
            return std::nullopt;
        }
        if (expr->kind == SyntaxKind::ScopedName) {
            const auto* sc = static_cast<const ScopedNameSyntax*>(expr);
            if (auto ti = class_member_type(sc, scope, owner, sm)) return ti;
            if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                sc->right && sc->right->kind == SyntaxKind::IdentifierName) {
                std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                std::string tn(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                ScopeContext tmp;
                import_package_into(pn, "*", tmp);
                if (const auto* td = tmp.lookup_typedef(tn)) return *td;
            }
            return std::nullopt;
        }
        if (expr->kind == SyntaxKind::ClassName)
            return replay_type(static_cast<const ClassNameSyntax*>(expr), scope);
        if (expr->kind == SyntaxKind::StringType || is_data_type_kind(expr->kind)) {
            return resolve_data_type(static_cast<const DataTypeSyntax*>(expr), scope, owner, sm);
        }
        return std::nullopt;
    }

    static std::string extract_name_text(const NameSyntax* name) {
        if (!name) return {};
        if (name->kind == SyntaxKind::IdentifierName)
            return std::string(static_cast<const IdentifierNameSyntax*>(name)->identifier.value_text());
        if (name->kind == SyntaxKind::ConstructorName)
            return "new";
        if (name->kind == SyntaxKind::ClassName)
            return std::string(static_cast<const ClassNameSyntax*>(name)->identifier.value_text());
        if (name->kind == SyntaxKind::ThisHandle)
            return "this";
        if (name->kind == SyntaxKind::SuperHandle)
            return "super";
        if (name->kind == SyntaxKind::ScopedName) {
            const auto* sc = static_cast<const ScopedNameSyntax*>(name);
            return extract_name_text(sc->left) + "::" + extract_name_text(sc->right);
        }
        return {};
    }

    // Variables, base types and scoped properties use one specialization table.
    std::optional<TypeInfo> replay_type(const NameSyntax* name, ScopeContext& caller) {
        const auto* base = caller.lookup_typedef(extract_name_text(name));
        if (!base || base->var_kind != UhdmObjectType::ClassVar || !base->typespec) return std::nullopt;
        auto* cd = base->typespec->get_field_ref("Class_defn");
        if (!static_templates_.count(cd) && !type_replays_.count(cd)) return std::nullopt;
        TypeInfo result = *base;
        auto* actual = static_owner(name, caller);
        if (!actual || actual->get_field_list("Class_typespecs").empty()) return std::nullopt;
        result.typespec = actual->get_field_list("Class_typespecs").front();
        return result;
    }

    // Each distinct integral argument needs its own class graph. Keep
    // declaration identity in the key so shadowed names cannot share state.
    struct StaticTemplate {
        const ClassDeclarationSyntax* syntax;
        const text::SourceManager* sm;
        std::string formal;
        std::map<int64_t, UhdmNode*> instances;
        bool inferred;
        uint32_t width;
        bool signed_value;
        std::unordered_map<std::string, TypeInfo> visible;
    };
    std::unordered_map<UhdmNode*, StaticTemplate> static_templates_;
    std::unordered_set<UhdmNode*> building_static_;
    // A type template can refer to another binding of itself. Bound the
    // active replay chain separately from value-parameter recursion.
    size_t type_replay_depth_ = 0;

    // Retain the original source manager for out-of-line definitions.
    // Resolve the declaration in the lexical scope containing the
    // definition. Package methods must update their existing prototype.
    void bind_extern_body(const FunctionDeclarationSyntax* fd, const std::string& fname,
                          ScopeContext& enclosing, const text::SourceManager* sm) {
        const bool package = enclosing.scope_node &&
            enclosing.scope_node->object_type() == UhdmObjectType::Package;
        auto missing = [&] {
            auto* node = enclosing.scope_node;
            add_error("VFE_EXTERN " + node->file + ":" + std::to_string(node->line_no) +
                      " missing class prototype for " + fname);
        };
        auto pos = fname.rfind("::");
        std::string cname = fname.substr(0, pos);
        std::string mname = fname.substr(pos + 2);
        const TypeInfo* cti = enclosing.lookup_typedef(cname);
        if (!cti && !package) {
            if (auto p2 = cname.rfind("::"); p2 != std::string::npos)
                cti = enclosing.lookup_typedef(cname.substr(p2 + 2));
        }
        if (cti && cti->typespec && cti->typespec->object_type() == UhdmObjectType::ClassTypespec) {
            if (UhdmNode* cd = cti->typespec->get_field_ref("Class_defn")) {
                ScopeContext cscope;
                cscope.parent = &enclosing;
                cscope.scope_node = cd;
                cscope.hier_path = cname;
                for (UhdmNode* v : cd->many(UhdmVpi::VpiVariables))
                    if (v && !v->name().empty()) cscope.decls[v->name()] = v;
                for (UhdmNode* tf : cd->many(UhdmVpi::VpiTaskFunc))
                    if (tf && !tf->name().empty()) cscope.functions[tf->name()] = tf;
                for (UhdmNode* tf : cd->get_field_list("Task_funcs"))
                    if (tf && !tf->name().empty()) cscope.functions[tf->name()] = tf;
                if (!cscope.functions.count(mname)) {
                    if (package) { missing(); return; }
                    bool is_task = (fd->kind == SyntaxKind::TaskDeclaration);
                    UhdmNode* tf = db_.create(is_task ? UhdmObjectType::Task : UhdmObjectType::Function);
                    tf->parent = cd;
                    set_loc(tf, fd, sm);
                    tf->set_string("VpiName", mname);
                    tf->set_string("VpiFullName", cname + "::" + mname);
                    // Out-of-line definitions of members declared only here default to instance methods.
                    tf->set_bool("VpiAutomatic", true);
                    cd->add_list_ref("Task_funcs", tf);
                    cscope.functions[mname] = tf;
                }
                // An extern body belongs to every specialization. Keep
                // its syntax, never reuse already-bound formal nodes.
                extern_bodies_[cd].push_back({fd, sm, mname});
                if (auto aliases = cls_typedefs_.find(cd); aliases != cls_typedefs_.end())
                    cscope.typedefs = aliases->second;
                // Temporarily look up by mname in elaborate_function_body via alias
                cscope.functions[fname] = cscope.functions[mname];
                elaborate_function_body(fd, cscope, sm);
                return;
            }
        }
        if (package) missing();
    }

    struct ExternBody {
        const FunctionDeclarationSyntax* syntax;
        const text::SourceManager* sm;
        std::string name;
    };
    std::unordered_map<UhdmNode*, std::vector<ExternBody>> extern_bodies_;

    // Class arguments use their declaration, integral defaults their
    // typespec, and the unique scalar string type a reserved null key.
    // Class parameters require matching types. Distinct typedef nodes
    // with the same integral kind, sign and ordered bounds share storage.
    using PackedKey = std::pair<std::pair<bool, bool>, std::vector<std::pair<int64_t, int64_t>>>;
    std::map<PackedKey, UhdmNode*> packed_argument_keys_;
    // Signed and unsigned int each have a unique matching type even
    // when the class default is a handle or a different integral type.
    UhdmNode* int_argument_keys_[2] = {};

    std::optional<UhdmNode*> type_identity(const TypeInfo& ti) {
        if (!ti.typespec || !ti.typedef_udims.empty()) return std::nullopt;
        if (ti.identity_only) return ti.identity_only;
        if (ti.var_kind == UhdmObjectType::StringVar) return static_cast<UhdmNode*>(nullptr);
        if (ti.var_kind == UhdmObjectType::ClassVar) {
            if (auto* cls = ti.typespec->get_field_ref("Class_defn")) return cls;
        }
        if (ti.typespec->object_type() == UhdmObjectType::IntTypespec) {
            auto& key = int_argument_keys_[ti.is_signed];
            if (!key) key = ti.typespec;
            return key;
        }
        const auto kind = ti.typespec->object_type();
        if (!ti.elem_struct_ts && (kind == UhdmObjectType::LogicTypespec ||
                                   kind == UhdmObjectType::BitTypespec)) {
            PackedKey key{{ti.is_two_state, ti.is_signed}, ti.packed_dims};
            if (key.second.empty() && ti.has_explicit_range)
                key.second.emplace_back(ti.left, ti.right);
            // Synthetic flattened representations do not establish identity.
            // Unresolved named types also use scalar logic placeholders.
            // An empty axis list for a declared scalar differs from [0:0].
            if (key.second.empty() && !ti.declared_scalar) return std::nullopt;
            return packed_argument_keys_.try_emplace(std::move(key), ti.typespec).first->second;
        }
        return std::nullopt;
    }

    // Use one canonical key per scalar real or interface specialization.
    // The underlying typespec still belongs to its original declaration.
    std::map<std::pair<std::string, int64_t>, UhdmNode*> argument_keys_;

    std::optional<TypeInfo> class_argument(const ExpressionSyntax* expr, ScopeContext& caller,
                                           UhdmNode* cd, const text::SourceManager* sm) {
        if (!expr) return std::nullopt;
        std::string name;
        int64_t value = 0;
        if (expr->kind == SyntaxKind::VirtualInterfaceType) {
            const auto* vit = static_cast<const VirtualInterfaceTypeSyntax*>(expr);
            name = std::string(vit->name.value_text());
            auto it = interfaces_.find(name);
            if (it == interfaces_.end() || vit->modport) return std::nullopt;
            auto* params = it->second.syntax->header->parameters;
            const auto count = vit->parameters ? vit->parameters->parameters.size() : 0;
            if (!params) {
                if (count) return std::nullopt;
            } else {
                if (params->declarations.size() != 1 || count > 1) return std::nullopt;
                auto* decl = *params->declarations.begin();
                if (!decl || decl->kind != SyntaxKind::ParameterDeclaration) return std::nullopt;
                const auto* pd = static_cast<const ParameterDeclarationSyntax*>(decl);
                if (!pd->type || pd->type->kind != SyntaxKind::IntType || pd->declarators.size() != 1)
                    return std::nullopt;
                auto* d = *pd->declarators.begin();
                const ExpressionSyntax* arg = d && d->initializer ? d->initializer->expr : nullptr;
                if (count) {
                    auto* assignment = *vit->parameters->parameters.begin();
                    if (!assignment || assignment->kind != SyntaxKind::OrderedParamAssignment) return std::nullopt;
                    arg = static_cast<const OrderedParamAssignmentSyntax*>(assignment)->expr;
                }
                if (!arg) return std::nullopt;
                auto v = eval_const(arg, count ? caller : root_scope_);
                if (!v) return std::nullopt;
                value = static_cast<uint32_t>(*v);
            }
        } else if (expr->kind != SyntaxKind::RealType) {
            return try_resolve_type_expr(expr, caller, cd, sm);
        }
        auto actual = resolve_data_type(static_cast<const DataTypeSyntax*>(expr), caller, cd, sm);
        auto& key = argument_keys_[{name, value}];
        if (!key) key = actual.typespec;
        actual.identity_only = key;
        return actual;
    }

    struct TypeReplay {
        const ClassDeclarationSyntax* syntax;
        const text::SourceManager* sm;
        std::vector<std::string> formals;
        std::unordered_map<std::string, TypeInfo> visible;
        std::map<std::vector<UhdmNode*>, UhdmNode*> instances;
        std::vector<const DataTypeSyntax*> defaults;
    };
    std::unordered_map<UhdmNode*, TypeReplay> type_replays_;

    UhdmNode* static_owner(const NameSyntax* name, ScopeContext& caller) {
        const auto* ti = caller.lookup_typedef(extract_name_text(name));
        if (!ti || !ti->typespec || ti->typespec->object_type() != UhdmObjectType::ClassTypespec) return nullptr;
        auto* cd = ti->typespec->get_field_ref("Class_defn");
        if (!cd || name->kind != SyntaxKind::ClassName) return cd;
        const auto* ref = static_cast<const ClassNameSyntax*>(name);
        if (!ref->parameters || ref->parameters->parameters.empty()) return cd;
        auto fail = [&](const char* reason) -> UhdmNode* {
            add_error("VFE_STATIC_TYPE " + cd->file + ":" + std::to_string(cd->line_no) + " " + reason);
            return nullptr;
        };
        if (auto types = type_replays_.find(cd); types != type_replays_.end()) {
            auto& spec = types->second;
            std::vector<UhdmNode*> key;
            std::unordered_map<std::string, TypeInfo> bindings;
            for (auto* arg : ref->parameters->parameters) {
                if (arg->kind != SyntaxKind::OrderedParamAssignment || key.size() >= spec.formals.size())
                    return fail("expected positional class type arguments");
                const auto* expr = static_cast<const OrderedParamAssignmentSyntax*>(arg)->expr;
                auto actual = class_argument(expr, caller, cd, spec.sm);
                auto identity = actual ? type_identity(*actual) : std::nullopt;
                if (!identity) return fail("unsupported class type argument");
                bindings.emplace(spec.formals[key.size()], *actual);
                key.push_back(*identity);
            }
            // Evaluate omitted defaults in declaration order. A default
            // may refer to a prior actual, including inside a class type.
            if (key.size() < spec.formals.size()) {
                ScopeContext defaults;
                defaults.parent = &root_scope_;
                defaults.scope_node = cd->parent;
                defaults.typedefs = spec.visible;
                for (const auto& [formal, ti] : bindings) defaults.typedefs[formal] = ti;
                while (key.size() < spec.formals.size()) {
                    const size_t i = key.size();
                    // A plain alias propagates the key without requesting
                    // storage, including for identity-only arguments.
                    const auto* dt = spec.defaults[i];
                    const auto* named = dt->kind == SyntaxKind::NamedType
                        ? static_cast<const NamedTypeSyntax*>(dt)->name : nullptr;
                    const auto* prior = named && named->kind == SyntaxKind::IdentifierName
                        ? defaults.lookup_typedef(extract_name_text(named)) : nullptr;
                    auto ti = prior ? *prior : resolve_data_type(dt, defaults, cd, spec.sm);
                    auto identity = type_identity(ti);
                    if (!identity) return fail("unsupported dependent class default");
                    defaults.typedefs[spec.formals[i]] = ti;
                    bindings.emplace(spec.formals[i], ti);
                    key.push_back(*identity);
                }
            }
            // The instance table is keyed by the complete tuple of type
            // identities. Only an unpublished matching tuple is a cycle.
            if (auto hit = spec.instances.find(key); hit != spec.instances.end())
                return hit->second ? hit->second : fail("recursive use before class specialization publication");
            if (type_replay_depth_ >= 32) return fail("class type specialization depth exceeds 32");
            ++type_replay_depth_;
            ScopeContext instance;
            instance.parent = &root_scope_;
            instance.scope_node = cd->parent;
            instance.typedefs = spec.visible;
            if (cd->parent != design_) instance.hier_path = cd->parent->name();
            // Publish the declaration before lowering its own methods. A
            // self reference resolves to this node, without another replay.
            auto& slot = spec.instances[key];
            elaborate_class_decl(spec.syntax, instance, cd->parent, spec.sm, std::nullopt,
                                 &bindings, &slot, spec.instances.size(), cd);
            --type_replay_depth_;
            return slot;
        }
        auto it = static_templates_.find(cd);
        if (it == static_templates_.end()) return fail("unsupported explicit static class specialization");
        auto& spec = it->second;
        const ExpressionSyntax* expr = nullptr;
        for (auto* arg : ref->parameters->parameters) {
            if (expr) return fail("extra static class argument");
            if (arg->kind == SyntaxKind::OrderedParamAssignment)
                expr = static_cast<const OrderedParamAssignmentSyntax*>(arg)->expr;
            else if (arg->kind == SyntaxKind::NamedParamAssignment) {
                const auto* named = static_cast<const NamedParamAssignmentSyntax*>(arg);
                if (named->name.value_text() != spec.formal) return fail("unknown static class parameter");
                expr = named->expr;
            }
            if (!expr) return fail("missing static class argument");
        }
        auto value = expr ? eval_const(expr, caller) : std::nullopt;
        if (!value || ((spec.inferred || (spec.width == 32 && spec.signed_value)) &&
                       (*value < INT32_MIN || *value > INT32_MAX)))
            return fail("expected signed int constant for static class argument");
        // Untyped parameters inherit the actual's type. A value-only
        // cache is sound here only within the same signed 32-bit domain.
        if (spec.inferred) {
            auto bits = eval_const_bits(expr, caller, nullptr, 0);
            if (!bits || bits->width != 32 || !bits->is_signed)
                return fail("expected signed 32-bit inferred class argument");
        }
        // Conversion precedes instance lookup. For a byte formal, -1 and
        // 255 must name exactly the same static storage.
        *value = ConstBits::from_i64(*value, spec.width, spec.signed_value).to_i64();
        if (auto hit = spec.instances.find(*value); hit != spec.instances.end()) return hit->second;
        if (!building_static_.insert(cd).second) return fail("recursive static specialization");
        // Replay in the declaration environment, never the calling module.
        ScopeContext instance;
        instance.parent = &root_scope_;
        instance.scope_node = cd->parent;
        instance.typedefs = spec.visible;
        if (cd->parent != design_) instance.hier_path = cd->parent->name();
        auto& slot = spec.instances[*value];
        elaborate_class_decl(spec.syntax, instance, cd->parent, spec.sm, *value, nullptr, &slot, 0, cd);
        building_static_.erase(cd);
        return slot;
    }

    // Class and call-local hard constraints have identical operand semantics.
    // Collect the complete conjunction before publishing any operations.
    // Retain the original ranges for independent candidate validation.
    // Reject the entire block before publishing a partial conjunction.
    // Scalar dist is a separate versioned contract. Validate the whole
    // declaration before attaching any terms, including unknown weights.
    bool lower_distribution(const ConstraintBlockSyntax* block, UhdmNode* constraint,
                            const text::SourceManager* sm, bool& extended, bool& conditional, bool& guarded) {
        if (block->items.size() != 1) return false;
        const auto* part = *block->items.begin();
        auto id = [](const ExpressionSyntax* e) -> std::string {
            if (!e || e->kind!=SyntaxKind::IdentifierName) return {};
            return std::string(static_cast<const IdentifierNameSyntax*>(e)->identifier.value_text());
        };
        // A common support means the selector can be drawn independently.
        // Keep both masses in one typed term, never publish a partial branch.
        std::string guard;
        const ExpressionOrDistSyntax* alternate = nullptr;
        if (part && part->kind==SyntaxKind::ConditionalConstraint) {
            auto* branch = static_cast<const ConditionalConstraintSyntax*>(part);
            guard = id(branch->condition);
            if (guard.empty() || !branch->elseClause) return false;
            auto single = [](const ConstraintItemSyntax* arm) -> const ExpressionConstraintSyntax* {
                if (arm && arm->kind==SyntaxKind::ConstraintBlock) {
                    auto& body = static_cast<const ConstraintBlockSyntax*>(arm)->items;
                    if (body.size()!=1) return nullptr;
                    arm = *body.begin();
                }
                return arm && arm->kind==SyntaxKind::ExpressionConstraint
                    ? static_cast<const ExpressionConstraintSyntax*>(arm) : nullptr;
            };
            part = single(branch->constraints);
            auto* other = single(branch->elseClause->constraints);
            if (!other || !other->soft.is_empty() || !other->expr ||
                other->expr->kind!=SyntaxKind::ExpressionOrDist) return false;
            alternate = static_cast<const ExpressionOrDistSyntax*>(other->expr);
            if (!alternate->distribution) return false;
        }
        std::string array, iterator;
        if (part && part->kind == SyntaxKind::LoopConstraint) {
            auto* clause = static_cast<const LoopConstraintSyntax*>(part);
            auto* list = clause->loopList;
            if (!list || list->loopVariables.size()!=1) return false;
            array = id(list->arrayName);
            for (auto* v : list->loopVariables) iterator = id(v);
            if (array.empty() || iterator.empty() || array==iterator) return false;
            part = clause->constraints;
            if (part && part->kind == SyntaxKind::ConstraintBlock) {
                const auto& body = static_cast<const ConstraintBlockSyntax*>(part)->items;
                if (body.size()!=1) return false;
                part = *body.begin();
            }
            extended = true;
        }
        // Outside parentheses an implication is a constraint item. Inside
        // parentheses it is a binary expression. Both forms guard the same
        // distribution and all antecedents must hold simultaneously.
        std::vector<std::string> gates;
        auto add_gate = [&](const ExpressionSyntax* predicate) {
            if (!predicate || array.empty() || gates.size()>=32) return false;
            if (predicate->kind==SyntaxKind::EqualityExpression) {
                auto* eq = static_cast<const BinaryExpressionSyntax*>(predicate);
                if (!eq->right || eq->right->kind!=SyntaxKind::IntegerVectorExpression) return false;
                auto* one = static_cast<const IntegerVectorExpressionSyntax*>(eq->right);
                if (one->size.raw_text!="1" || one->base.raw_text!="'b" || one->value.raw_text!="1") return false;
                predicate = eq->left;
            }
            const auto name = id(predicate);
            if (name.empty() || name==iterator || name==array) return false;
            gates.push_back(name);
            return true;
        };
        while (part && !array.empty()) {
            if (part->kind==SyntaxKind::ImplicationConstraint) {
                auto* arrow = static_cast<const ImplicationConstraintSyntax*>(part);
                if (!add_gate(arrow->left)) return false;
                part = arrow->constraints;
            } else if (part->kind==SyntaxKind::ConditionalConstraint) {
                auto* branch = static_cast<const ConditionalConstraintSyntax*>(part);
                if (branch->elseClause || !add_gate(branch->condition)) return false;
                part = branch->constraints;
            } else if (part->kind==SyntaxKind::ConstraintBlock) {
                auto& body = static_cast<const ConstraintBlockSyntax*>(part)->items;
                if (body.size()!=1) return false;
                part = *body.begin();
            } else break;
        }
        if (!part || part->kind != SyntaxKind::ExpressionConstraint) return false;
        auto* expr = static_cast<const ExpressionConstraintSyntax*>(part);
        if (!expr->soft.is_empty()) return false;
        const ExpressionSyntax* leaf = expr->expr;
        while (leaf && !array.empty()) {
            if (leaf->kind==SyntaxKind::ParenthesizedExpression)
                leaf = static_cast<const ParenthesizedExpressionSyntax*>(leaf)->expression;
            else if (leaf->kind==SyntaxKind::LogicalImplicationExpression) {
                auto* arrow = static_cast<const BinaryExpressionSyntax*>(leaf);
                if (!add_gate(arrow->left)) return false;
                leaf = arrow->right;
            } else break;
        }
        if (!leaf || leaf->kind!=SyntaxKind::ExpressionOrDist) return false;
        auto* dist = static_cast<const ExpressionOrDistSyntax*>(leaf);
        if (!dist->expr || !dist->distribution) return false;
        std::string field = id(dist->expr);
        if (!array.empty()) {
            // Only the binder from this exact loop may select the target.
            if (dist->expr->kind != SyntaxKind::IdentifierSelectName) return false;
            auto* sel = static_cast<const IdentifierSelectNameSyntax*>(dist->expr);
            if (sel->identifier.value_text()!=array || sel->selectors.size()!=1 || !sel->selectors[0]) return false;
            auto* index = sel->selectors[0]->selector;
            if (!index || index->kind!=SyntaxKind::BitSelect ||
                id(static_cast<const BitSelectSyntax*>(index)->expr)!=iterator) return false;
            field = array;
        }
        // Exact nonnegative decimal literals only. Do not erase truncation,
        // unknown digits or signed reinterpretations during normalization.
        auto number = [](const ExpressionSyntax* e) -> std::optional<int64_t> {
            if (!e) return {};
            std::string_view digits;
            int64_t width = 31;
            if (e->kind == SyntaxKind::IntegerLiteralExpression)
                digits = static_cast<const LiteralExpressionSyntax*>(e)->literal.raw_text;
            else if (e->kind == SyntaxKind::IntegerVectorExpression) {
                auto* v = static_cast<const IntegerVectorExpressionSyntax*>(e);
                if (v->base.raw_text != "'d" && v->base.raw_text != "'D") return {};
                auto w = parse_int_text(v->size.raw_text);
                if (!w || *w < 1 || *w > 32) return {};
                width = *w;
                digits = v->value.raw_text;
            } else return {};
            if (digits.empty() || digits.size()>10 || digits.find_first_not_of("0123456789")!=std::string_view::npos) return {};
            int64_t value = 0;
            for (char ch : digits) value = 10*value + ch-'0';
            if (value >= (int64_t{1}<<width) || value > 2147483647) return {};
            return value;
        };
        struct Item {
            const DistItemSyntax* syntax;
            int64_t lo, hi, weight;
            bool shared;
            std::string variable, low_field, high_field;
        };
        auto endpoint = [&](const ExpressionSyntax* e, int64_t& value, std::string& ref) {
            if (auto n = number(e)) { value = *n; return true; }
            extended = true;
            if (e && e->kind==SyntaxKind::UnaryMinusExpression) {
                auto* arg = static_cast<const PrefixUnaryExpressionSyntax*>(e)->operand;
                if (!arg || arg->kind!=SyntaxKind::IntegerLiteralExpression) return false;
                if (auto n = number(arg)) { value = -*n; return true; }
                return false;
            }
            ref = id(e);
            return !ref.empty() && ref!=iterator;
        };
        std::vector<Item> entries;
        for (auto* element : dist->distribution->items) {
            if (!element || element->kind != SyntaxKind::DistItem) return false;
            auto* entry = static_cast<const DistItemSyntax*>(element);
            const auto* left = entry->range;
            const auto* right = left;
            if (left && left->kind == SyntaxKind::ValueRangeExpression) {
                auto* r = static_cast<const ValueRangeExpressionSyntax*>(left);
                if (r->op.raw_text != ":") return false;
                left = r->left;
                right = r->right;
            }
            Item item{entry,0,0,1,false,{},{},{}};
            if (!endpoint(left,item.lo,item.low_field) || !endpoint(right,item.hi,item.high_field) ||
                (item.low_field.empty() && item.high_field.empty() && item.hi < item.lo)) return false;
            if (auto* weight = entry->weight) {
                item.shared = weight->op.raw_text == ":/";
                if (!item.shared && weight->op.raw_text != ":=") return false;
                if (auto w = number(weight->expr)) item.weight = *w;
                else if (weight->expr && weight->expr->kind == SyntaxKind::IdentifierName) {
                    item.variable = static_cast<const IdentifierNameSyntax*>(weight->expr)->identifier.value_text();
                    if (item.variable.empty() || item.variable==iterator) return false;
                } else return false;
            }
            entries.push_back(std::move(item));
        }
        if (entries.empty() || field.empty()) return false;
        std::vector<int64_t> other_weights;
        if (alternate) {
            if (field==guard || id(alternate->expr)!=field) return false;
            // SeparatedSyntaxList counts commas in size(), iteration skips them.
            for (auto* elem : alternate->distribution->items) {
                if (other_weights.size()>=entries.size()) return false;
                const auto& item = entries[other_weights.size()];
                if (!elem || elem->kind!=SyntaxKind::DistItem || item.lo!=item.hi ||
                    !item.low_field.empty() || !item.high_field.empty() ||
                    !item.variable.empty() || item.weight<=0) return false;
                auto* other = static_cast<const DistItemSyntax*>(elem);
                if (number(other->range)!=item.lo) return false;
                auto mass = other->weight ? number(other->weight->expr) : std::optional<int64_t>{1};
                if (!mass || *mass<=0) return false;
                other_weights.push_back(*mass);
            }
            if (other_weights.size()!=entries.size()) return false;
            conditional = true;
        }
        guarded = !gates.empty();
        size_t index = 0;
        for (const auto& item : entries) {
            auto* term = db_.create(UhdmObjectType::SysFuncCall);
            term->parent = constraint;
            set_loc(term, item.syntax, sm);
            term->set_string("VpiName", !array.empty() ?
                (item.shared ? "vfe.dist.foreach.range" : "vfe.dist.foreach.each") :
                (item.shared ? "vfe.dist.range" : "vfe.dist.each"));
            auto add = [&](UhdmNode* arg) {
                arg->parent = term;
                term->add_list_ref("Tf_call_args", arg);
            };
            add(make_ref_obj(field, nullptr, term));
            add(item.low_field.empty() ? make_uint_const(item.lo,32,true) : make_ref_obj(item.low_field,nullptr,term));
            add(item.high_field.empty() ? make_uint_const(item.hi,32,true) : make_ref_obj(item.high_field,nullptr,term));
            add(item.variable.empty() ? make_uint_const(item.weight, 32, true) :
                                        make_ref_obj(item.variable, nullptr, term));
            for (const auto& gate : gates) add(make_ref_obj(gate,nullptr,term));
            if (alternate) {
                add(make_ref_obj(guard,nullptr,term));
                add(make_uint_const(other_weights[index++],32,true));
            }
            constraint->add_list_ref("Constraint_items", term);
        }
        return true;
    }

    // Keep field identity unresolved until specialization and inheritance
    // have selected the dynamic receiver. A caller local may have the
    // same spelling. Never bind it to one of these operands.
    bool lower_field_order(const ConstraintBlockSyntax* body, UhdmNode* block,
                           const text::SourceManager* sm) {
        if (!body || body->items.empty()) return false;
        std::vector<const BinaryExpressionSyntax*> edges;
        auto gather=[&](auto&& self,const ExpressionSyntax* expr) -> bool {
            if (!expr || (expr->kind!=SyntaxKind::LogicalAndExpression &&
                expr->kind!=SyntaxKind::LessThanExpression && expr->kind!=SyntaxKind::GreaterThanExpression))
                return false;
            auto* b=static_cast<const BinaryExpressionSyntax*>(expr);
            if (!b->attributes.empty() || !b->left || !b->right) return false;
            if (b->kind==SyntaxKind::LogicalAndExpression)
                return self(self,b->left) && self(self,b->right);
            if (b->left->kind!=SyntaxKind::IdentifierName || b->right->kind!=SyntaxKind::IdentifierName)
                return false;
            edges.push_back(b);
            return true;
        };
        for (auto* item:body->items) {
            if (!item || item->kind!=SyntaxKind::ExpressionConstraint) return false;
            auto* e=static_cast<const ExpressionConstraintSyntax*>(item);
            if (!e->soft.is_empty() || !gather(gather,e->expr)) return false;
        }
        for (auto* b:edges) {
            auto* op=db_.create(UhdmObjectType::Operation);
            op->parent=block;
            set_loc(op,b,sm);
            op->set_int("VpiOpType",binary_vpi_op(b->kind));
            for (auto* operand:{b->left,b->right}) {
                auto* id=static_cast<const IdentifierNameSyntax*>(operand);
                auto* field=make_ref_obj(std::string(id->identifier.value_text()),nullptr,op);
                set_loc(field,id,sm);
                op->add_list_ref("Operands",field);
            }
            block->add_list_ref("Constraint_items",op);
        }
        return !edges.empty();
    }

    bool lower_hard_intervals(const ConstraintBlockSyntax* block, UhdmNode* constraint,
                              const text::SourceManager* sm, bool& has_sets, bool& has_arrays,
                              bool& typed, const ScopeContext& scope, bool& enum_refs,
                              bool* captured = nullptr, UhdmNode* scope_target = nullptr,
                              bool implicit_inputs = false, std::string_view signed_parameter = {}) {
        const auto decimal = [](const ExpressionSyntax* e) -> std::optional<int64_t> {
            if (!e || e->kind != SyntaxKind::IntegerLiteralExpression) return std::nullopt;
            const auto raw = static_cast<const LiteralExpressionSyntax*>(e)->literal.raw_text;
            if (raw.empty() || raw.size() > 10 || raw.find_first_not_of("0123456789") != std::string_view::npos ||
                (raw.size() == 10 && raw > "2147483647")) return std::nullopt;
            int64_t value = 0;
            for (char digit : raw) value = value * 10 + (digit - '0');
            return value;
        };
        // Record the target separately from the predicate. A loop binder
        // is only visible while collecting its own body.
        struct Target {
            std::string name, kind;
            int64_t index = 0;
        };
        struct Term {
            const ExpressionSyntax* source;
            Target field;
            std::vector<std::pair<int64_t, int64_t>> ranges;
            Target other{};
            int64_t offset = 0;
            int hex_width = 0;
            UhdmNode* projection = nullptr;
            UhdmNode* rhs_projection = nullptr;
            bool negative_limit = false;
            std::optional<ConstBits> literal{}; // Sized scalar RHS retains its own signedness.
            UhdmNode* reference = nullptr; // Bound enum label or caller input, never resolved by spelling.
        };
        auto id = [](const ExpressionSyntax* e) -> std::string {
            if (!e || e->kind != SyntaxKind::IdentifierName) return {};
            return std::string(static_cast<const IdentifierNameSyntax*>(e)->identifier.value_text());
        };
        auto method_base = [&](const ExpressionSyntax* e, std::string_view method) -> std::string {
            if (e && e->kind == SyntaxKind::InvocationExpression) {
                auto* call = static_cast<const InvocationExpressionSyntax*>(e);
                if (!call->arguments || !call->arguments->parameters.empty() || !call->attributes.empty()) return {};
                e = call->left;
            }
            if (e && e->kind == SyntaxKind::ScopedName) {
                auto* n = static_cast<const ScopedNameSyntax*>(e);
                if (n->separator.raw_text == "." && id(n->right) == method) return id(n->left);
            }
            if (e && e->kind == SyntaxKind::MemberAccessExpression) {
                auto* n = static_cast<const MemberAccessExpressionSyntax*>(e);
                if (n->name.value_text() == method) return id(n->left);
            }
            return {};
        };
        // Keep the index selector distinct from plain reductions so older
        // consumers cannot accidentally drop a with expression. Admit only
        // side-effect-free operations whose widths the solver can verify.
        auto iterator_expr = [&](auto&& self, const ExpressionSyntax* e, bool& index, int depth) -> UhdmNode* {
            if (!e || depth>48) return nullptr;
            if (e->kind == SyntaxKind::ParenthesizedExpression)
                return self(self, static_cast<const ParenthesizedExpressionSyntax*>(e)->expression, index, depth+1);
            if (auto n = decimal(e)) return make_uint_const(*n, 32, true);
            if (id(e)=="item") return make_ref_obj("item", nullptr, nullptr);
            if (e->kind!=SyntaxKind::InvocationExpression && method_base(e, "index")=="item") {
                index = true;
                return make_ref_obj("item.index", nullptr, nullptr);
            }
            // Unary negation in this signed 32-bit subset is modular
            // subtraction. Reuse the ordinary binary expression evaluator.
            if (e->kind==SyntaxKind::UnaryMinusExpression) {
                auto* child = self(self, static_cast<const PrefixUnaryExpressionSyntax*>(e)->operand, index, depth+1);
                if (!child) return nullptr;
                auto* op = db_.create(UhdmObjectType::Operation);
                set_loc(op, e, sm);
                op->set_int("VpiOpType", UhdmVpi::VpiSubOp);
                auto* zero = make_uint_const(0, 32, true);
                zero->parent = child->parent = op;
                op->add_list_ref("Operands", zero);
                op->add_list_ref("Operands", child);
                return op;
            }
            std::vector<const ExpressionSyntax*> children;
            auto code = binary_vpi_op(e->kind);
            switch (e->kind) {
                case SyntaxKind::CastExpression: {
                    const auto* c = static_cast<const CastExpressionSyntax*>(e);
                    if (!c->left || c->left->kind!=SyntaxKind::IntType || !c->right ||
                        id(c->right->expression)!="item") return nullptr;
                    const auto* type = static_cast<const IntegerTypeSyntax*>(c->left);
                    if (!type->dimensions.empty() || !type->signing.raw_text.empty()) return nullptr;
                    code = UhdmVpi::VpiCastOp;
                    children = {c->right->expression};
                    break;
                }
                case SyntaxKind::ConditionalExpression: {
                    const auto* c = static_cast<const ConditionalExpressionSyntax*>(e);
                    if (!c->predicate || c->predicate->conditions.size()!=1 || !c->attributes.empty()) return nullptr;
                    const auto* p = c->predicate->conditions.first_node();
                    if (!p || p->matchesClause) return nullptr;
                    code = UhdmVpi::VpiConditionOp;
                    children = {p->expr, c->left, c->right};
                    break;
                }
                case SyntaxKind::AddExpression: case SyntaxKind::SubtractExpression:
                case SyntaxKind::MultiplyExpression: case SyntaxKind::ModExpression:
                case SyntaxKind::BinaryXorExpression: case SyntaxKind::BinaryAndExpression:
                case SyntaxKind::LogicalAndExpression: case SyntaxKind::LogicalOrExpression:
                case SyntaxKind::BinaryOrExpression: case SyntaxKind::LessThanExpression:
                case SyntaxKind::GreaterThanExpression: case SyntaxKind::EqualityExpression:
                case SyntaxKind::InequalityExpression: case SyntaxKind::LessThanEqualExpression:
                case SyntaxKind::GreaterThanEqualExpression: {
                    const auto* b = static_cast<const BinaryExpressionSyntax*>(e);
                    if (!b->attributes.empty()) return nullptr;
                    children = {b->left, b->right};
                    break;
                }
                default: return nullptr;
            }
            auto* op = db_.create(UhdmObjectType::Operation);
            set_loc(op, e, sm);
            op->set_int("VpiOpType", code);
            for (auto* child : children) {
                auto* arg = self(self, child, index, depth+1);
                if (!arg) return nullptr;
                arg->parent = op;
                op->add_list_ref("Operands", arg);
            }
            return op;
        };
        std::string loop, iterator;
        auto target = [&](const ExpressionSyntax* e) -> Target {
            if (!e) return {};
            if (loop.empty()) {
                if (auto name = id(e); !name.empty()) return {name, {}};
                // Inside randomize-with, this names the randomized object,
                // including when the call appears inside another class.
                if (!scope_target && e->kind==SyntaxKind::ScopedName) {
                    auto* p=static_cast<const ScopedNameSyntax*>(e);
                    if (p->left && p->left->kind==SyntaxKind::ThisHandle && p->separator.raw_text==".")
                        return {id(p->right), {}};
                }
                if (!scope_target && e->kind==SyntaxKind::MemberAccessExpression) {
                    auto* p=static_cast<const MemberAccessExpressionSyntax*>(e);
                    if (p->left && p->left->kind==SyntaxKind::ThisHandle)
                        return {std::string(p->name.value_text()), {}};
                }
                if (auto name = method_base(e, "size"); !name.empty()) return {name, "size"};
            }
            if (e->kind != SyntaxKind::IdentifierSelectName) return {};
            auto* sel = static_cast<const IdentifierSelectNameSyntax*>(e);
            if (sel->selectors.size()!=1 || !sel->selectors[0]) return {};
            const auto* index = sel->selectors[0]->selector;
            if (!index || index->kind != SyntaxKind::BitSelect) return {};
            std::string name(sel->identifier.value_text());
            auto* sub = static_cast<const BitSelectSyntax*>(index)->expr;
            if (!loop.empty()) {
                if (name == loop && id(sub) == iterator) return {name, "each"};
                return {};
            }
            if (auto value = decimal(sub)) return {name, "at", *value};
            if (sub && sub->kind == SyntaxKind::SubtractExpression) {
                auto* diff = static_cast<const BinaryExpressionSyntax*>(sub);
                if (method_base(diff->left, "size") == name && decimal(diff->right) == 1) return {name, "last"};
            }
            return {};
        };
        std::vector<Term> terms;
        // Preserve aggregate predicates as typed selectors. Only a bound
        // foreach variable can stand for the value at the current index.
        auto unparen = [](const ExpressionSyntax* e) {
            while (e && e->kind==SyntaxKind::ParenthesizedExpression)
                e = static_cast<const ParenthesizedExpressionSyntax*>(e)->expression;
            return e;
        };
        auto as_int = [&](const ExpressionSyntax* e) -> const ExpressionSyntax* {
            if (!e || e->kind!=SyntaxKind::CastExpression) return nullptr;
            const auto* c = static_cast<const CastExpressionSyntax*>(e);
            if (!c->left || c->left->kind!=SyntaxKind::IntType || !c->right) return nullptr;
            const auto* type = static_cast<const IntegerTypeSyntax*>(c->left);
            if (!type->dimensions.empty() || !type->signing.raw_text.empty()) return nullptr;
            return unparen(c->right->expression);
        };
        auto binary = [&](const ExpressionSyntax* e, SyntaxKind kind) -> const BinaryExpressionSyntax* {
            e = unparen(e);
            if (!e || e->kind!=kind) return nullptr;
            auto* op = static_cast<const BinaryExpressionSyntax*>(e);
            return op->attributes.empty() ? op : nullptr;
        };
        auto aggregate_body = [&](const ExpressionSyntax* e, const char* method, std::string& name)
                -> const ExpressionSyntax* {
            e = unparen(e);
            if (!e || e->kind!=SyntaxKind::ArrayOrRandomizeMethodExpression) return nullptr;
            const auto* aw = static_cast<const ArrayOrRandomizeMethodExpressionSyntax*>(e);
            if (aw->constraints || !aw->method || aw->method->kind!=SyntaxKind::InvocationExpression ||
                !aw->args || aw->args->expressions.size()!=1) return nullptr;
            name = method_base(aw->method, method);
            return name.empty() ? nullptr : unparen(aw->args->expressions.first_node());
        };
        // Reject unknown bits and values needing truncation. Accepted
        // patterns fit in a positive signed UHDM integer.
        auto hex = [&](const ExpressionSyntax* e, int& width) -> std::optional<int64_t> {
            if (!e || e->kind!=SyntaxKind::IntegerVectorExpression) return {};
            const auto* lit = static_cast<const IntegerVectorExpressionSyntax*>(e);
            auto w = parse_int_text(lit->size.raw_text);
            if (!w || *w<1 || *w>31 || (width && width!=*w) ||
                (lit->base.raw_text!="'h" && lit->base.raw_text!="'H") ||
                lit->value.raw_text.size()>8 ||
                lit->value.raw_text.find_first_not_of("0123456789abcdefABCDEF")!=std::string_view::npos) return {};
            auto value = parse_vector_literal_i64(lit);
            if (!value || *value<0 || *value>=(int64_t{1}<<*w)) return {};
            width = static_cast<int>(*w);
            return value;
        };
        auto mask = [&](const ExpressionSyntax* e, int& width) -> std::optional<int64_t> {
            auto* op = binary(e, SyntaxKind::BinaryAndExpression);
            if (!op || id(op->left)!="item") return {};
            return hex(op->right,width);
        };
        auto special_fold = [&](const BinaryExpressionSyntax* bin) -> bool {
            if (!bin->attributes.empty()) return false;
            auto limit = decimal(bin->right);
            std::string name;
            Term term{bin, {}, {}};
            auto* sum = as_int(aggregate_body(bin->left,"sum",name));
            if (auto* eq = binary(sum,SyntaxKind::EqualityExpression)) {
                auto field = id(eq->right);
                if (id(eq->left)!="item" || field.empty() || field=="item" ||
                    !limit || bin->kind!=SyntaxKind::EqualityExpression) return false;
                term.field = {name,"count"};
                term.projection = make_ref_obj(field,nullptr,nullptr);
            } else if (auto* ne = binary(sum,SyntaxKind::InequalityExpression)) {
                if (!limit || decimal(ne->right)!=0) return false;
                term.field = {name,"nonzero"};
                if (id(ne->left)!="item") {
                    auto bits = mask(ne->left,term.hex_width);
                    if (!bits) return false;
                    term.projection = make_uint_const(*bits,32,true);
                }
            } else if (auto* product = aggregate_body(bin->left,"product",name)) {
                if (!limit || product->kind!=SyntaxKind::ConditionalExpression) return false;
                auto* cond = static_cast<const ConditionalExpressionSyntax*>(product);
                if (!cond->predicate || cond->predicate->conditions.size()!=1 || !cond->attributes.empty()) return false;
                auto* p = cond->predicate->conditions.first_node();
                if (!p || p->matchesClause) return false;
                auto* ne = binary(p->expr,SyntaxKind::InequalityExpression);
                if (!ne || id(ne->left)!="item" || decimal(ne->right)!=0 ||
                    id(as_int(cond->left))!="item" || decimal(cond->right)!=1) return false;
                term.field = {name,"nonzero_product"};
            } else {
                for (auto method : {"and","or"}) {
                    auto bits = mask(aggregate_body(bin->left,method,name),term.hex_width);
                    if (!bits) continue;
                    limit = hex(bin->right,term.hex_width);
                    if (!limit || bin->kind!=SyntaxKind::EqualityExpression) return false;
                    term.field = {name,std::string("mask.")+method};
                    term.projection = make_uint_const(*bits,32,true);
                    break;
                }
                if (term.field.name.empty()) return false;
            }
            term.ranges.emplace_back(*limit,*limit);
            terms.push_back(std::move(term));
            return true;
        };
        auto collect = [&](auto&& self, const ExpressionSyntax* e) -> bool {
            if (!e) return false;
            switch (e->kind) {
                case SyntaxKind::LogicalAndExpression: {
                    auto* pair = static_cast<const BinaryExpressionSyntax*>(e);
                    return self(self, pair->left) && self(self, pair->right);
                }
                case SyntaxKind::InsideExpression: {
                    const auto* in = static_cast<const InsideExpressionSyntax*>(e);
                    Term term{e, target(in->expr), {}};
                    if (term.field.name.empty() || !in->ranges) return false;
                    // A list used as a set is read at each call. Keep its identity
                    // rather than folding its current contents into the graph.
                    if (scope_target && loop.empty() && in->ranges->valueRanges.size()==1) {
                        auto* arg=in->ranges->valueRanges.first_node();
                        if (auto* seq=scope.lookup_decl(id(arg)); seq && seq->object_type()==UhdmObjectType::ArrayVar) {
                            term.reference=seq;
                            terms.push_back(std::move(term));
                            return true;
                        }
                    }
                    for (const auto* item : in->ranges->valueRanges) {
                        if (!item) return false;
                        if (item->kind == SyntaxKind::IntegerVectorExpression && term.field.kind == "each") {
                            // Only same-width unsigned hex singletons. The
                            // consumer checks width against the element type.
                            auto* lit = static_cast<const IntegerVectorExpressionSyntax*>(item);
                            if (lit->base.raw_text != "'h" && lit->base.raw_text != "'H") return false;
                            auto width = parse_int_text(lit->size.raw_text);
                            auto value = parse_vector_literal_i64(lit);
                            if (!width || *width < 1 || *width > 32 || !value ||
                                lit->value.raw_text.find_first_not_of("0123456789abcdefABCDEF") != std::string_view::npos ||
                                (!term.ranges.empty() && term.hex_width != *width)) return false;
                            term.hex_width = static_cast<int>(*width);
                            term.ranges.emplace_back(*value, *value);
                        } else if (term.hex_width) return false;
                        else if (item->kind == SyntaxKind::ValueRangeExpression) {
                            auto* r = static_cast<const ValueRangeExpressionSyntax*>(item);
                            if (r->op.raw_text != ":") return false;
                            auto lo = decimal(r->left), hi = decimal(r->right);
                            if (!lo && !hi && (term.field.kind=="each" || (!scope_target && term.field.kind.empty())) &&
                                in->ranges->valueRanges.size()==1) {
                                // Retain exact-width unsigned bounds. A different
                                // width or mixed base requires expression sizing.
                                auto sized = [&](const ExpressionSyntax* x) -> std::optional<int64_t> {
                                    if (!x || x->kind!=SyntaxKind::IntegerVectorExpression) return {};
                                    auto* lit = static_cast<const IntegerVectorExpressionSyntax*>(x);
                                    auto w = parse_int_text(lit->size.raw_text);
                                    auto digits = lit->value.raw_text;
                                    if (!w || *w<1 || *w>31 || (term.hex_width && term.hex_width!=*w) ||
                                        (lit->base.raw_text!="'d" && lit->base.raw_text!="'D") ||
                                        digits.empty() || digits.size()>10 ||
                                        digits.find_first_not_of("0123456789")!=std::string_view::npos) return {};
                                    int64_t value = 0;
                                    for (char digit : digits) value = value*10+digit-'0';
                                    if (value>=(int64_t{1}<<*w)) return {};
                                    term.hex_width = static_cast<int>(*w);
                                    return value;
                                };
                                lo = sized(r->left);
                                hi = sized(r->right);
                                if (term.field.kind.empty()) typed = true;
                            }
                            // Preserve [0 : iterator * scale] as a separate
                            // selector. A union with other ranges is not this domain.
                            if (term.field.kind=="each" && lo==0 && r->right &&
                                r->right->kind==SyntaxKind::MultiplyExpression &&
                                in->ranges->valueRanges.size()==1) {
                                const auto* mul = static_cast<const BinaryExpressionSyntax*>(r->right);
                                if (id(mul->left)!=iterator || !mul->attributes.empty()) return false;
                                hi = decimal(mul->right);
                                term.field.kind = "each_scaled";
                            }
                            if (!lo || !hi || *lo > *hi) return false;
                            term.ranges.emplace_back(*lo, *hi);
                        } else {
                            auto value = decimal(item);
                            if (!value) return false;
                            term.ranges.emplace_back(*value, *value);
                        }
                    }
                    if (term.ranges.empty()) return false;
                    terms.push_back(std::move(term));
                    has_sets = true;
                    return true;
                }
                case SyntaxKind::InequalityExpression:
                case SyntaxKind::EqualityExpression:
                case SyntaxKind::LessThanExpression:
                case SyntaxKind::GreaterThanExpression:
                case SyntaxKind::LessThanEqualExpression:
                case SyntaxKind::GreaterThanEqualExpression: break;
                default: return false;
            }
            auto* bin = static_cast<const BinaryExpressionSyntax*>(e);
            // Normalize both orientations of a single symbolic subscript.
            // Leave expressions with side effects and nested selects opaque.
            if (loop.empty() && e->kind==SyntaxKind::EqualityExpression && bin->attributes.empty()) {
                for (auto* side : {bin->left,bin->right}) {
                    if (!side || side->kind!=SyntaxKind::IdentifierSelectName) continue;
                    auto* sel = static_cast<const IdentifierSelectNameSyntax*>(side);
                    if (sel->selectors.size()!=1 || !sel->selectors[0]) continue;
                    auto* sub = sel->selectors[0]->selector;
                    if (!sub || sub->kind!=SyntaxKind::BitSelect) continue;
                    auto index = id(static_cast<const BitSelectSyntax*>(sub)->expr);
                    if (index.empty()) continue;
                    auto* rhs = side==bin->left ? bin->right : bin->left;
                    Term t{e,{std::string(sel->identifier.value_text()),"select"},{}};
                    t.projection = make_ref_obj(index,nullptr,nullptr);
                    if (auto* add = binary(rhs,SyntaxKind::AddExpression)) {
                        auto offset = decimal(add->right);
                        if (!offset || !*offset || id(add->left)!=index) return false;
                        t.offset = *offset;
                        t.other.name = index;
                    } else t.other.name = id(rhs);
                    if (t.other.name.empty()) return false;
                    terms.push_back(std::move(t));
                    return true;
                }
            }
            if (loop.empty() && special_fold(bin)) return true;
            if (loop.empty() && bin->left && bin->left->kind==SyntaxKind::ArrayOrRandomizeMethodExpression) {
                auto fold = [&](const ExpressionSyntax* expr, Target& out) -> UhdmNode* {
                    if (!expr || expr->kind!=SyntaxKind::ArrayOrRandomizeMethodExpression) return nullptr;
                    const auto* aw = static_cast<const ArrayOrRandomizeMethodExpressionSyntax*>(expr);
                    if (aw->constraints || !aw->method || aw->method->kind!=SyntaxKind::InvocationExpression ||
                        !aw->args || aw->args->expressions.size()!=1) return nullptr;
                    for (const char* method : {"sum", "product", "and", "or", "xor"}) {
                        auto name = method_base(aw->method, method);
                        if (name.empty()) continue;
                        bool uses_index = false;
                        auto* body = aw->args->expressions.first_node();
                        auto* result = iterator_expr(iterator_expr, body, uses_index, 0);
                        if (!result || (!uses_index && id(body)!="item")) return nullptr;
                        out = {name, std::string("index.") + method};
                        return result;
                    }
                    return nullptr;
                };
                Term t{e, {}, {}};
                t.projection = fold(bin->left, t.field);
                if (!t.projection || !bin->right) return false;
                if (bin->right->kind==SyntaxKind::ArrayOrRandomizeMethodExpression) {
                    t.rhs_projection = fold(bin->right, t.other);
                    if (!t.rhs_projection || t.field.name!=t.other.name) return false;
                } else {
                    const auto* rhs = bin->right;
                    t.negative_limit = rhs->kind==SyntaxKind::UnaryMinusExpression;
                    if (t.negative_limit) rhs = static_cast<const PrefixUnaryExpressionSyntax*>(rhs)->operand;
                    auto limit = decimal(rhs);
                    if (!limit) return false;
                    t.ranges.emplace_back(*limit,*limit);
                }
                terms.push_back(std::move(t));
                return true;
            }
            // Normalize both orientations to reduction(array) == result.
            // Never strip a with-clause or resolve a side-effecting method.
            if (loop.empty() && (e->kind == SyntaxKind::EqualityExpression ||
                                 e->kind == SyntaxKind::InequalityExpression)) {
                for (auto* expression : {bin->left, bin->right}) {
                    if (!expression || expression->kind != SyntaxKind::InvocationExpression) continue;
                    for (const char* method : {"sum", "product", "and", "or", "xor"}) {
                        auto name = method_base(expression, method);
                        if (name.empty()) continue;
                        const auto* rhs = expression == bin->left ? bin->right : bin->left;
                        Term reduction{e, {name, method}, {}};
                        if (auto value = decimal(rhs)) reduction.ranges.emplace_back(*value, *value);
                        else {
                            reduction.other.name = id(rhs);
                            if (reduction.other.name.empty()) return false;
                        }
                        terms.push_back(std::move(reduction));
                        return true;
                    }
                }
            }
            Term term{e, target(bin->left), {}};
            if (term.field.name.empty()) return false;
            if (captured && term.field.kind.empty() && loop.empty() && bin->right &&
                e->kind == SyntaxKind::EqualityExpression &&
                (implicit_inputs ? bin->right->kind==SyntaxKind::IdentifierName :
                                   bin->right->kind==SyntaxKind::ScopedName)) {
                // Bare formals additionally require a receiver shadow check
                // in the consumer. local:: bypasses that lookup.
                auto key=id(bin->right);
                if (!implicit_inputs) {
                    auto* name=static_cast<const ScopedNameSyntax*>(bin->right);
                    if (!name->left || name->left->kind!=SyntaxKind::LocalScope ||
                        name->separator.kind!=TokenKind::DoubleColon) return false;
                    key=id(name->right);
                }
                auto* input = key.empty() ? nullptr : scope.lookup_decl(key);
                if (!input || input->object_type()!=UhdmObjectType::IoDecl ||
                    input->get_field_int("VpiDirection")!=UhdmVpi::VpiInput ||
                    input->get_field_int("VpiSize")<1 || input->get_field_int("VpiSize")>32 ||
                    unpacked_formals_.contains(input)) return false;
                auto* ts = unwrap_ref_typespec(input->get_field_ref("Typespec"));
                if (!ts) return false;
                switch (ts->object_type()) {
                    case UhdmObjectType::ByteTypespec: case UhdmObjectType::ShortIntTypespec:
                    case UhdmObjectType::IntTypespec: case UhdmObjectType::IntegerTypespec:
                    case UhdmObjectType::LogicTypespec: case UhdmObjectType::BitTypespec: break;
                    default: return false;
                }
                term.reference = input;
                *captured = true;
            } else if (((term.field.kind.empty() && loop.empty()) ||
                        (scope_target && term.field.kind=="each")) && bin->right &&
                       bin->right->kind==SyntaxKind::IntegerVectorExpression) {
                // Bound the width before invoking the normal bit-vector parser.
                // Unknown digits must keep the entire block unsupported.
                auto* vector = static_cast<const IntegerVectorExpressionSyntax*>(bin->right);
                if (vector->size.raw_text.size()>10) return false;
                auto width = parse_int_text(vector->size.raw_text);
                if (!width || *width<1 || *width>32 || vector->value.raw_text.empty()) return false;
                term.literal = parse_vector_literal_bits(vector);
                if (!term.literal || term.literal->width!=*width) return false;
                typed = true;
            } else if (!signed_parameter.empty() && term.field.kind.empty() && loop.empty() &&
                       id(bin->right)==signed_parameter) {
                // Use the declaration environment after specialization. A
                // signed int parameter carries its 32-bit two's complement
                // pattern through the same contract as a sized literal.
                auto bound=scope.wide_params.find(signed_parameter);
                if (bound==scope.wide_params.end() || !bound->second.is_signed ||
                    bound->second.width!=32 || scope.decls.contains(std::string(signed_parameter))) return false;
                term.literal=bound->second;
                typed=true;
            } else if (term.field.kind.empty() && loop.empty() && !id(bin->right).empty()) {
                const auto name = id(bin->right);
                // A caller variable must never be folded to an outer label.
                // The consumer also checks for receiver shadowing and verifies
                // identity in the target's own Enum_typespec.
                for (auto* s = &scope; s; s = s->parent) {
                    if (s->params.contains(name)) return false;
                    if (s->enums.contains(name)) break;
                }
                const auto* label = scope.lookup_enum(name);
                if (!label || !label->node || scope.lookup_decl(name) ||
                    label->width < 1 || label->width > 32 ||
                    (e->kind != SyntaxKind::EqualityExpression && e->kind != SyntaxKind::InequalityExpression))
                    return false;
                term.reference = label->node;
                enum_refs = true;
            } else if (auto value = decimal(bin->right)) {
                if (e->kind == SyntaxKind::InequalityExpression) {
                    // Exclusion needs the typed comparison consumer. Only
                    // enable it for scalar receiver predicates.
                    if (!captured || scope_target || !term.field.kind.empty() || !loop.empty()) return false;
                    term.literal=ConstBits::from_i64(*value,32,true);
                    typed=true;
                } else term.ranges.emplace_back(*value, *value);
            } else {
                if (term.field.kind.empty() || !loop.empty()) return false;
                auto* rhs = bin->right;
                if (rhs && rhs->kind == SyntaxKind::AddExpression) {
                    auto* sum = static_cast<const BinaryExpressionSyntax*>(rhs);
                    auto offset = decimal(sum->right);
                    if (!offset || !*offset) return false;
                    term.offset = *offset;
                    rhs = sum->left;
                }
                term.other = target(rhs);
                if (term.other.name.empty()) return false;
                if (term.field.kind == "size") {
                    if (!term.other.kind.empty() || term.offset || e->kind != SyntaxKind::EqualityExpression) return false;
                } else if (term.other.name != term.field.name ||
                           (term.other.kind != "at" && term.other.kind != "last") ||
                           (e->kind != SyntaxKind::EqualityExpression && e->kind != SyntaxKind::InequalityExpression)) return false;
            }
            terms.push_back(std::move(term));
            return true;
        };
        if (!block) return false;
        auto item = [&](auto&& self, const ConstraintItemSyntax* part) -> bool {
            if (!part) return false;
            if (part->kind == SyntaxKind::LoopConstraint && loop.empty()) {
                auto* clause = static_cast<const LoopConstraintSyntax*>(part);
                auto* list = clause->loopList;
                if (!list || list->loopVariables.size()!=1) return false;
                loop = id(list->arrayName);
                for (auto* var : list->loopVariables) iterator = id(var);
                if (loop.empty() || iterator.empty() || iterator == loop || !self(self, clause->constraints)) return false;
                loop.clear();
                iterator.clear();
                return true;
            }
            if (loop.empty() && part->kind==SyntaxKind::SolveBeforeConstraint) {
                auto* order = static_cast<const SolveBeforeConstraintSyntax*>(part);
                if (order->beforeExpr.size()!=1 || order->afterExpr.size()!=1) return false;
                auto* first = order->beforeExpr.first_node();
                auto a = id(first), b = id(order->afterExpr.first_node());
                if (a.empty() || b.empty() || a==b) return false;
                Term t{first,{a,"before"},{}};
                t.other.name = b;
                terms.push_back(std::move(t));
                return true;
            }
            if (!loop.empty() && part->kind==SyntaxKind::ImplicationConstraint) {
                auto* imp = static_cast<const ImplicationConstraintSyntax*>(part);
                auto* guard = binary(imp->left,SyntaxKind::InequalityExpression);
                if (!guard || target(guard->left).kind!="each" || !imp->constraints ||
                    imp->constraints->kind!=SyntaxKind::ExpressionConstraint) return false;
                auto field = id(guard->right);
                if (field.empty() || field==iterator || field==loop || iterator=="item") return false;
                auto* consequence = static_cast<const ExpressionConstraintSyntax*>(imp->constraints);
                auto* eq = binary(consequence->expr,SyntaxKind::EqualityExpression);
                if (!consequence->soft.is_empty() || !eq || decimal(eq->right)!=1) return false;
                std::string name;
                auto* cmp = binary(as_int(aggregate_body(eq->left,"sum",name)),SyntaxKind::EqualityExpression);
                if (!cmp || name!=loop || id(cmp->left)!="item" || target(cmp->right).kind!="each") return false;
                Term unique{eq,{name,"unique_except"},{{1,1}}};
                unique.projection = make_ref_obj(field,nullptr,nullptr);
                terms.push_back(std::move(unique));
                return true;
            }
            if (part->kind == SyntaxKind::ConstraintBlock) {
                for (auto* sub : static_cast<const ConstraintBlockSyntax*>(part)->items)
                    if (!self(self, sub)) return false;
                return true;
            }
            if (part->kind != SyntaxKind::ExpressionConstraint) return false;
            auto* expr = static_cast<const ExpressionConstraintSyntax*>(part);
            return expr->soft.is_empty() && collect(collect, expr->expr);
        };
        for (auto* part : block->items) if (!item(item, part)) return false;
        // Version 3 uses internal select nodes. No parsing of source
        // strings is required when the graph is read back from disk.
        auto operand = [&](UhdmNode* parent, const Target& t, int width) {
            if (t.kind.empty()) return make_ref_obj(t.name, nullptr, parent);
            has_arrays = true;
            auto* call = db_.create(UhdmObjectType::SysFuncCall);
            call->parent = parent;
            call->set_string("VpiName", "vfe.array." + t.kind);
            call->add_list_ref("Tf_call_args", make_ref_obj(t.name, nullptr, call));
            if (t.kind == "at" || width) {
                auto* arg = make_uint_const(width ? width : t.index, 32, true);
                arg->parent = call;
                call->add_list_ref("Tf_call_args", arg);
            }
            return call;
        };

        for (const auto& term : terms) {
            if (scope_target && (term.field.name!=scope_target->name() ||
                term.field.kind!=(scope_target->object_type()==UhdmObjectType::ArrayVar ? "each" : "") ||
                !term.other.name.empty() || term.projection || term.rhs_projection ||
                (term.reference && term.source->kind!=SyntaxKind::InsideExpression))) return false;
            auto* op = db_.create(UhdmObjectType::Operation);
            op->parent = constraint;
            set_loc(op, term.source, sm);
            const bool inside = term.source->kind == SyntaxKind::InsideExpression;
            op->set_int("VpiOpType", inside ? UhdmVpi::VpiInsideOp : binary_vpi_op(term.source->kind));
            auto* selector = operand(op, term.field, term.hex_width);
            if (scope_target) {
                auto* variable = term.field.kind.empty() ? selector : selector->get_field_list("Tf_call_args").front();
                variable->set_ref("Actual_group",scope_target);
            }
            if (term.projection) {
                term.projection->parent = selector;
                selector->add_list_ref("Tf_call_args", term.projection);
            }
            op->add_list_ref("Operands", selector);
            if (!term.other.name.empty()) {
                if (term.offset) {
                    auto* sum = db_.create(UhdmObjectType::Operation);
                    sum->parent = op;
                    sum->set_int("VpiOpType", UhdmVpi::VpiAddOp);
                    sum->add_list_ref("Operands", operand(sum, term.other, 0));
                    auto* arg = make_uint_const(term.offset, 32, true);
                    arg->parent = sum;
                    sum->add_list_ref("Operands", arg);
                    op->add_list_ref("Operands", sum);
                } else {
                    auto* rhs = operand(op, term.other, 0);
                    if (term.rhs_projection) {
                        term.rhs_projection->parent = rhs;
                        rhs->add_list_ref("Tf_call_args", term.rhs_projection);
                    }
                    op->add_list_ref("Operands", rhs);
                }
            }
            if (term.reference) {
                auto* rhs = make_ref_obj(term.reference->name(), term.reference, op);
                if (inside) set_loc(rhs,term.source,sm);
                else set_loc(rhs,static_cast<const BinaryExpressionSyntax*>(term.source)->right,sm);
                op->add_list_ref("Operands", rhs);
            } else if (term.literal) {
                const auto& bits = *term.literal;
                auto* bound = make_uint_const(static_cast<int64_t>(bits.lo), bits.width, bits.is_signed);
                bound->parent = op;
                set_loc(bound, static_cast<const BinaryExpressionSyntax*>(term.source)->right, sm);
                op->add_list_ref("Operands", bound);
            }
            for (const auto& [lo, hi] : term.ranges) {
                // Scalar ranges carry the unsigned width on both endpoints.
                // Array ranges already encode width in their selector.
                const int width=inside && term.field.kind.empty() ? term.hex_width : 0;
                auto* bound = make_uint_const(lo, width ? width : 32, !width);
                if (term.negative_limit) {
                    auto* neg = db_.create(UhdmObjectType::Operation);
                    neg->set_int("VpiOpType", UhdmVpi::VpiSubOp);
                    auto* zero = make_uint_const(0, 32, true);
                    zero->parent = bound->parent = neg;
                    neg->add_list_ref("Operands", zero);
                    neg->add_list_ref("Operands", bound);
                    bound = neg;
                }
                if (inside) {
                    auto* range = db_.create(UhdmObjectType::Range);
                    range->parent = op;
                    bound->parent = range;
                    range->set_ref("Left_expr", bound);
                    auto* right = make_uint_const(hi, width ? width : 32, !width);
                    right->parent = range;
                    range->set_ref("Right_expr", right);
                    op->add_list_ref("Operands", range);
                } else {
                    bound->parent = op;
                    op->add_list_ref("Operands", bound);
                }
            }
            constraint->add_list_ref("Constraint_items", op);
        }
        return true;
    }

    UhdmNode* elaborate_class_decl(const ClassDeclarationSyntax* cls, ScopeContext& scope,
                                   UhdmNode* owner, const text::SourceManager* sm,
                                   std::optional<int64_t> static_value = std::nullopt,
                                   const std::unordered_map<std::string, TypeInfo>* bound_types = nullptr,
                                   UhdmNode** slot = nullptr, size_t serial = 0, UhdmNode* origin = nullptr) {
        if (!cls) return nullptr;
        std::string cname(cls->name.value_text());
        if (cname.empty()) return nullptr;
        if (static_value) cname += "#(" + std::to_string(*static_value) + ")";
        if (bound_types) cname += "#(type" + std::to_string(serial) + ")";
        std::string full_name = scope.hier_path.empty() ? cname : (scope.hier_path + "::" + cname);

        UhdmNode* cd = nullptr;
        UhdmNode* cts = nullptr;
        if (const TypeInfo* existing = scope.lookup_typedef(cname);
            existing && existing->var_kind == UhdmObjectType::ClassVar && existing->typespec &&
            existing->typespec->object_type() == UhdmObjectType::ClassTypespec) {
            cts = existing->typespec;
            cd = cts->get_field_ref("Class_defn");
            // An inherited nested type can be visible under the same local
            // name. Only a declaration owned by this scope may be completed.
            if (cd && (cd->parent != (owner ? owner : design_) || cd->name() != cname))
                cd = nullptr;
        }
        if (!cd) {
            cd = db_.create(UhdmObjectType::ClassDefn);
            cd->parent = owner ? owner : design_;
            cd->set_string("VpiName", cname);
            cd->set_string("VpiFullName", full_name);
            if (design_) design_->add_list_ref("AllClasses", cd);

            cts = db_.create(UhdmObjectType::ClassTypespec);
            cts->parent = cd;
            set_loc(cts, cls, sm);
            cts->set_string("VpiName", cname);
            cts->set_ref("Class_defn", cd);
            cd->add_list_ref("Class_typespecs", cts);
        }
        // Forward placeholders acquire the definition's location here too.
        set_loc(cd, cls, sm);
        if (cls->virtualOrInterface.kind == TokenKind::VirtualKeyword)
            cd->set_bool("VpiVirtual", true);

        TypeInfo cti;
        cti.typespec = cts;
        cti.width = 64;
        cti.is_signed = false;
        cti.is_two_state = true;
        cti.var_kind = UhdmObjectType::ClassVar;
        scope.typedefs[cname] = cti;
        if (slot) *slot = cd;
        if (cls->parameters) parameterized_classes_.insert(cd);
        // Only replay the declarations for which this scope is complete.
        // Methods, inheritance and class-body constants need full elaboration.
        if (&scope == &root_scope_ && cls->parameters && !cls->extendsClause &&
            !cls->implementsClause && !cls->items.empty()) {
            bool types_only = true;
            for (const auto* item : cls->items) {
                const SyntaxNode* decl = item;
                if (item && item->kind == SyntaxKind::ClassPropertyDeclaration)
                    decl = static_cast<const ClassPropertyDeclarationSyntax*>(item)->declaration;
                if (!decl || decl->kind != SyntaxKind::TypedefDeclaration) types_only = false;
            }
            if (types_only) type_templates_[cd] = cls;
        }

        ScopeContext cscope;
        cscope.parent = &scope;
        cscope.scope_node = cd;
        cscope.hier_path = full_name;

        auto add_cls_param = [&](const std::string& pname, int64_t val, uint32_t width = 32, bool sign = true) {
            cscope.params[pname] = val;
            cscope.wide_params[pname] = ConstBits::from_i64(val, width, sign);
            cls_params_[cd][pname] = val;
            UhdmNode* pn = db_.create(UhdmObjectType::Parameter);
            pn->parent = cd;
            pn->set_string("VpiName", pname);
            pn->set_string("VpiValue", "INT:" + std::to_string(val));
            pn->set_int("VpiSize", width);
            pn->set_bool("VpiSigned", sign);
            cd->add_list_ref("Parameters", pn);
        };

        // Evaluate class parameter defaults (`class C #(int W = 8, type T = int);`)
        if (cls->parameters) {
            for (const auto* pd_base : cls->parameters->declarations) {
                if (!pd_base) continue;
                if (pd_base->kind == SyntaxKind::ParameterDeclaration) {
                    const auto* pd = static_cast<const ParameterDeclarationSyntax*>(pd_base);
                    for (const auto* d : pd->declarators) {
                        std::string pname(d->name.value_text());
                        int64_t val = 0;
                        if (d->initializer && d->initializer->expr) {
                            if (auto v = eval_const(d->initializer->expr, cscope)) val = *v;
                        }
                        const bool inferred = is_empty_implicit_type(pd->type);
                        uint32_t width = 32;
                        bool sign = true;
                        bool integral = inferred;
                        if (!inferred && pd->type) {
                            switch (pd->type->kind) {
                                case SyntaxKind::IntType: case SyntaxKind::IntegerType:
                                case SyntaxKind::BitType: case SyntaxKind::LogicType:
                                case SyntaxKind::ByteType: case SyntaxKind::ShortIntType: {
                                    auto ti = resolve_data_type(pd->type, cscope, cd, sm);
                                    integral = ti.width > 0 && ti.width <= 32;
                                    if (integral) {
                                        width = static_cast<uint32_t>(ti.width);
                                        sign = ti.is_signed;
                                        val = ConstBits::from_i64(val, width, sign).to_i64();
                                    }
                                    break;
                                }
                                default: break;
                            }
                        }
                        if (!origin && (&scope == &root_scope_ || (owner && owner->object_type() == UhdmObjectType::ModuleInst)) &&
                            !cls->extendsClause && !cls->implementsClause && integral &&
                            cls->parameters->declarations.size() == 1 && pd->declarators.size() == 1 &&
                            pd->keyword.kind != TokenKind::LocalParamKeyword &&
                            d->initializer && d->initializer->expr && eval_const(d->initializer->expr, cscope)) {
                            auto bits = eval_const_bits(d->initializer->expr, cscope, nullptr, 0);
                            if (!inferred || (bits && bits->width == 32 && bits->is_signed))
                                static_templates_.emplace(cd, StaticTemplate{cls, sm, pname, {{val, cd}}, inferred,
                                                                             width, sign, scope.typedefs});
                        }
                        add_cls_param(pname, static_value.value_or(val), width, sign);
                    }
                } else if (pd_base->kind == SyntaxKind::TypeParameterDeclaration) {
                    const auto* tpd = static_cast<const TypeParameterDeclarationSyntax*>(pd_base);
                    for (const auto* d : tpd->declarators) {
                        std::string pname(d->name.value_text());
                        if (d->assignment && d->assignment->type) {
                            TypeInfo tti = bound_types ? bound_types->at(pname)
                                                       : resolve_data_type(d->assignment->type, cscope, cd, sm);
                            cscope.typedefs[pname] = tti;
                            cls_typedefs_[cd][pname] = tti;
                        }
                    }
                }
            }
        }

        // Require a canonical default for each type formal before replay.
        if (!bound_types && !static_value && cls->parameters && !cls->implementsClause &&
            owner && (owner == design_ || owner->object_type() == UhdmObjectType::Package ||
                      owner->object_type() == UhdmObjectType::ModuleInst)) {
            std::vector<std::string> formals;
            std::vector<UhdmNode*> defaults;
            std::vector<const DataTypeSyntax*> default_syntax;
            bool eligible = true;
            for (auto* formal : cls->parameters->declarations) {
                if (formal->kind != SyntaxKind::TypeParameterDeclaration) { eligible = false; break; }
                auto* pd = static_cast<const TypeParameterDeclarationSyntax*>(formal);
                if (pd->keyword.kind == TokenKind::LocalParamKeyword) { eligible = false; break; }
                for (auto* d : pd->declarators) {
                    std::string key(d->name.value_text());
                    auto it = cscope.typedefs.find(key);
                    auto identity = it == cscope.typedefs.end() ? std::nullopt : type_identity(it->second);
                    if (!identity) {
                        eligible = false;
                        break;
                    }
                    if (!d->assignment || !d->assignment->type) { eligible = false; break; }
                    default_syntax.push_back(d->assignment->type);
                    formals.push_back(key);
                    defaults.push_back(*identity);
                }
            }
            if (eligible && !defaults.empty())
                type_replays_.emplace(cd, TypeReplay{cls, sm, std::move(formals), scope.typedefs,
                                                    {{defaults, cd}}, std::move(default_syntax)});
        }

        // VFE-M10-CLASS-003. Class_typespecs starts with the canonical
        // self type. Additional references preserve declared interface
        // identities without using the concrete Extends slot or reparenting.
        // Packed consumers must distinguish older graphs that silently
        // omitted constraints from a genuinely unconstrained class.
        auto* rand_tag = db_.create(UhdmObjectType::Attribute);
        rand_tag->parent = cd;
        rand_tag->set_string("VpiName", "vfe.random_fields");
        rand_tag->set_string("VpiValue", "1");
        cd->add_list_ref("Attributes", rand_tag);
        const bool interface_class = cls->virtualOrInterface.kind == TokenKind::InterfaceKeyword;
        if (interface_class) {
            cd->set_bool("VpiVirtual", true);
            auto* tag = db_.create(UhdmObjectType::Attribute);
            tag->parent = cd;
            tag->set_string("VpiName", "vfe.interface_class");
            tag->set_string("VpiValue", "1");
            cd->add_list_ref("Attributes", tag);
        }
        if (cls->implementsClause) {
            std::unordered_set<UhdmNode*> direct;
            for (const NameSyntax* nm : cls->implementsClause->interfaces) {
                const std::string name = extract_name_text(nm);
                const TypeInfo* ti = cscope.lookup_typedef(name);
                ScopeContext imported;
                const auto sep = name.find("::");
                if (!ti && sep != std::string::npos) {
                    import_package_into(name.substr(0, sep), "*", imported);
                    ti = imported.lookup_typedef(name.substr(sep + 2));
                }
                auto* ts = ti ? ti->typespec : nullptr;
                auto* def = ts && ts->object_type() == UhdmObjectType::ClassTypespec
                                ? ts->get_field_ref("Class_defn") : nullptr;
                bool valid = false;
                if (def && def != cd) {
                    for (auto* tag : def->get_field_list("Attributes"))
                        if (tag->name() == "vfe.interface_class") valid = true;
                }
                if (!valid || !direct.insert(def).second) {
                    add_error("VFE_INVALID_INTERFACE " + cd->file + ":" + std::to_string(cd->line_no) +
                              " expected a distinct, defined interface class for " + name);
                    return cd;
                }
                cd->add_list_ref("Class_typespecs", ts);
            }
        }

        // Handle inheritance (`extends Base`)
        UhdmNode* base_cd = nullptr;
        // `interface class B extends A` is parsed with the base list in `implementsClause` (keyword `extends`);
        // retain the first Extends link for existing single-base UHDM readers.
        const NameSyntax* iface_base = nullptr;
        if (!cls->extendsClause && cls->implementsClause && cls->implementsClause->keyword.kind == TokenKind::ExtendsKeyword) {
            for (const NameSyntax* nm : cls->implementsClause->interfaces) { iface_base = nm; break; }
        }
        if ((cls->extendsClause && cls->extendsClause->baseName) || iface_base) {
            const NameSyntax* base_name_syn = iface_base ? iface_base : cls->extendsClause->baseName;
            std::string bname = extract_name_text(base_name_syn);
            // `class Bar #(type T = Foo) extends T`: the base may be one of the class's own type parameters
            const TypeInfo* bti = cscope.typedefs.count(bname) ? &cscope.typedefs[bname] : scope.lookup_typedef(bname);
            std::optional<TypeInfo> specialized_base;
            if (base_name_syn->kind == SyntaxKind::ClassName)
                specialized_base = replay_type(base_name_syn, cscope);
            if (specialized_base) bti = &*specialized_base;
            // Keep package lookup storage alive through Extends construction.
            ScopeContext imported_base;
            if (!bti && bname.find("::") != std::string::npos) {
                auto pos = bname.find("::");
                std::string pn = bname.substr(0, pos);
                std::string bn = bname.substr(pos + 2);
                import_package_into(pn, "*", imported_base);
                bti = imported_base.lookup_typedef(bn);
            }
            if (bti && bti->typespec && bti->typespec->object_type() == UhdmObjectType::ClassTypespec) {
                UhdmNode* ext = db_.create(UhdmObjectType::Extends);
                ext->parent = cd;
                set_loc(ext, iface_base ? static_cast<const SyntaxNode*>(cls->implementsClause) : static_cast<const SyntaxNode*>(cls->extendsClause), sm);
                ext->set_ref("Class_typespec", wrap_ref_typespec(bti->typespec, ext));
                if (cls->extendsClause && cls->extendsClause->arguments) {
                    for (const auto* a : cls->extendsClause->arguments->parameters) {
                        const ExpressionSyntax* e = nullptr;
                        if (a->kind == SyntaxKind::OrderedArgument)
                            e = unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr);
                        // Ordered UHDM lists cannot encode holes or formal names.
                        if (!e) {
                            add_error("VFE_UNSUPPORTED_CTOR_ARGUMENT " + ext->file + ":" +
                                      std::to_string(ext->line_no) + ":" + std::to_string(ext->column_no) +
                                      " use positional base constructor arguments without holes");
                            break;
                        }
                        ext->add_list_ref("Arguments", lower_expr(e, scope, ext, sm));
                    }
                }
                cd->set_ref("Extends", ext);
                base_cd = bti->typespec->get_field_ref("Class_defn");
            }
        }
        // Inherit base class properties and methods into cscope so derived methods can reference them directly
        std::vector<UhdmNode*> base_chain;
        std::unordered_set<UhdmNode*> visited{cd};
        for (UhdmNode* cur = base_cd; cur; ) {
            if (!visited.insert(cur).second) {
                add_error("VFE_INHERITANCE_CYCLE " + cd->file + ":" + std::to_string(cd->line_no) +
                          " cyclic base class for " + full_name);
                return cd;
            }
            base_chain.push_back(cur);
            UhdmNode* next = nullptr;
            if (UhdmNode* bext = cur->get_field_ref("Extends")) {
                if (UhdmNode* bts = bext->get_field_ref("Class_typespec")) {
                    if (bts->object_type() == UhdmObjectType::RefTypespec) bts = bts->get_field_ref("Actual_typespec");
                    if (bts) next = bts->get_field_ref("Class_defn");
                }
            }
            cur = next;
        }
        for (auto it = base_chain.rbegin(); it != base_chain.rend(); ++it) {
            if (auto pit = cls_params_.find(*it); pit != cls_params_.end()) {
                for (const auto& [k, v] : pit->second) {
                    if (!cscope.params.count(k)) {
                        cscope.params[k] = v;
                        cscope.wide_params[k] = ConstBits::from_i64(v, 32, true);
                        cls_params_[cd][k] = v;
                    }
                }
            }
            if (auto tit = cls_typedefs_.find(*it); tit != cls_typedefs_.end()) {
                for (const auto& [k, v] : tit->second) {
                    if (!cscope.typedefs.count(k)) {
                        cscope.typedefs[k] = v;
                        cls_typedefs_[cd][k] = v;
                        // `Derived::Inner` also names the inherited nested type (IEEE 1800 §8.13)
                        scope.typedefs[full_name + "::" + k] = v;
                    }
                }
            }
            for (UhdmNode* v : (*it)->many(UhdmVpi::VpiVariables)) {
                if (v && !v->name().empty()) cscope.decls[v->name()] = v;
            }
            for (UhdmNode* tf : (*it)->many(UhdmVpi::VpiTaskFunc)) {
                if (tf && !tf->name().empty() && tf->name() != "new") cscope.functions[tf->name()] = tf;
            }
        }

        auto register_cls_typedef = [&](const TypedefDeclarationSyntax* td) {
            std::string tname(td->name.value_text());
            TypeInfo ti = resolve_data_type(td->type, cscope, cd, sm);
            for (const auto* d : td->dimensions) ti.typedef_udims.push_back(d);
            cscope.typedefs[tname] = ti;
            cls_typedefs_[cd][tname] = ti;
            if (ti.typespec && ti.typespec->object_type() == UhdmObjectType::EnumTypespec) {
                for (UhdmNode* ec : ti.typespec->many(UhdmVpi::VpiEnumConst)) {
                    if (ec && !ec->name().empty()) {
                        int64_t ev = 0;
                        std::string vs = ec->get_field_string("VpiValue");
                        if (vs.rfind("INT:", 0) == 0) {
                            try { ev = std::stoll(vs.substr(4)); } catch (...) {}
                        }
                        add_cls_param(ec->name(), ev);
                    }
                }
            }
        };

        // Pass 1: properties, typedefs, parameters, and method declarations
        std::vector<const FunctionDeclarationSyntax*> methods;
        for (const auto* item : cls->items) {
            if (!item) continue;
            if (item->kind == SyntaxKind::ConstraintDeclaration || item->kind == SyntaxKind::ConstraintPrototype) {
                // A prototype may have an out-of-class definition. Never
                // treat its missing local body as an unconstrained class.
                // Preserve source for both supported and opaque blocks.
                const auto* name = item->kind == SyntaxKind::ConstraintPrototype
                    ? static_cast<const ConstraintPrototypeSyntax*>(item)->name
                    : static_cast<const ConstraintDeclarationSyntax*>(item)->name;
                auto* constraint = db_.create(UhdmObjectType::Constraint);
                constraint->parent = cd;
                set_loc(constraint, item, sm);
                constraint->set_string("VpiName", extract_name_text(name));
                constraint->set_bool("VpiIsConstraintEnabled", true);
                auto* source = db_.create(UhdmObjectType::Attribute);
                source->parent = constraint;
                auto* decl = item->kind == SyntaxKind::ConstraintDeclaration
                    ? static_cast<const ConstraintDeclarationSyntax*>(item) : nullptr;
                bool has_sets = false, has_arrays = false, typed = false, enum_refs = false;
                const bool eligible = decl && decl->block && decl->qualifiers.empty() && decl->specifiers.empty();
                bool extended = false, conditional = false, guarded = false;
                const bool dist = eligible && lower_distribution(decl->block, constraint, sm, extended, conditional, guarded);
                // Only the checked single-value specialization path can
                // supply an identity here. Never use an unresolved default.
                std::string formal;
                if (auto it=static_templates_.find(origin ? origin : cd);
                    it!=static_templates_.end() && it->second.width==32 && it->second.signed_value)
                    formal=it->second.formal;
                const bool complete = eligible && !dist &&
                    lower_hard_intervals(decl->block, constraint, sm, has_sets, has_arrays, typed, cscope,
                                         enum_refs,nullptr,nullptr,false,formal);
                const bool order = eligible && !dist && !complete && constraint->get_field_list("Constraint_items").empty() &&
                    lower_field_order(decl->block,constraint,sm);
                source->set_string("VpiName", order ? "vfe.field_order.1" : guarded ? "vfe.dist.4" : conditional ? "vfe.dist.3" : dist ? (extended ? "vfe.dist.2" : "vfe.dist.1") : !complete ? "vfe.unsolved_constraint" :
                                   enum_refs ? "vfe.hard_intervals.5" : typed ? "vfe.hard_intervals.4" : has_arrays ? "vfe.hard_intervals.3" : has_sets ? "vfe.hard_intervals.2" : "vfe.hard_intervals.1");
                source->set_string("VpiValue", SyntaxPrinter::print_node(*item, sm));
                constraint->add_list_ref("Attributes", source);
                cd->add_list_ref("Constraints", constraint);
                continue;
            }
            if (item->kind == SyntaxKind::ClassPropertyDeclaration) {
                const auto* prop = static_cast<const ClassPropertyDeclarationSyntax*>(item);
                // sv_vpi_user.h vpiNotRand, vpiRand and vpiRandC.
                int rand_type = 1;
                bool is_static = false, immutable = false;
                for (const auto& q : prop->qualifiers) {
                    if (q.kind == TokenKind::ConstKeyword) immutable = true;
                    if (q.kind == TokenKind::RandKeyword) rand_type = 2;
                    if (q.kind == TokenKind::RandCKeyword) rand_type = 3;
                    if (q.kind == TokenKind::StaticKeyword) is_static = true;
                }
                if (prop->declaration && prop->declaration->kind == SyntaxKind::DataDeclaration) {
                    const auto* dd = static_cast<const DataDeclarationSyntax*>(prop->declaration);
                    TypeInfo vti = resolve_data_type(dd->type, cscope, cd, sm);
                    for (const auto* d : dd->declarators) {
                        std::string vname(d->name.value_text());
                        if (UhdmNode* v = emit_signal_decl(cscope, cd, vname, vti, false, d, false, sm)) {
                            record_draw_target(v,dd,d,vti,immutable);
                            // Never admit a guessed successor after an unresolved enum initializer.
                            if (rand_type != 1 && unresolved_enum_types_.contains(vti.typespec))
                                add_error("VFE_UNSUPPORTED_RAND_ENUM " + v->file + ":" + std::to_string(v->line_no) +
                                          " incomplete enum initializer or label range");
                            v->set_bool("VpiAutomatic", !is_static);
                            v->set_int("VpiRandType", rand_type);
                            v->set_bool("VpiIsRandomized", rand_type != 1);
                        }
                    }
                } else if (prop->declaration && prop->declaration->kind == SyntaxKind::TypedefDeclaration) {
                    register_cls_typedef(static_cast<const TypedefDeclarationSyntax*>(prop->declaration));
                } else if (prop->declaration && prop->declaration->kind == SyntaxKind::ParameterDeclarationStatement) {
                    const auto* ps = static_cast<const ParameterDeclarationStatementSyntax*>(prop->declaration);
                    if (ps->parameter && ps->parameter->kind == SyntaxKind::ParameterDeclaration) {
                        const auto* pd = static_cast<const ParameterDeclarationSyntax*>(ps->parameter);
                        for (const auto* d : pd->declarators) {
                            std::string pname(d->name.value_text());
                            int64_t val = 0;
                            if (d->initializer && d->initializer->expr) {
                                if (auto v = eval_const(d->initializer->expr, cscope)) val = *v;
                            }
                            add_cls_param(pname, val);
                        }
                    }
                }
            } else if (item->kind == SyntaxKind::TypedefDeclaration) {
                register_cls_typedef(static_cast<const TypedefDeclarationSyntax*>(item));
            } else if (item->kind == SyntaxKind::ParameterDeclarationStatement) {
                const auto* ps = static_cast<const ParameterDeclarationStatementSyntax*>(item);
                if (ps->parameter && ps->parameter->kind == SyntaxKind::ParameterDeclaration) {
                    const auto* pd = static_cast<const ParameterDeclarationSyntax*>(ps->parameter);
                    for (const auto* d : pd->declarators) {
                        std::string pname(d->name.value_text());
                        int64_t val = 0;
                        if (d->initializer && d->initializer->expr) {
                            if (auto v = eval_const(d->initializer->expr, cscope)) val = *v;
                        }
                        add_cls_param(pname, val);
                    }
                }
            } else if (item->kind == SyntaxKind::DataDeclaration) {
                const auto* dd = static_cast<const DataDeclarationSyntax*>(item);
                TypeInfo vti = resolve_data_type(dd->type, cscope, cd, sm);
                for (const auto* d : dd->declarators) {
                    std::string vname(d->name.value_text());
                    emit_signal_decl(cscope, cd, vname, vti, false, d, false, sm);
                }
            } else if (item->kind == SyntaxKind::ClassMethodDeclaration) {
                const auto* cm = static_cast<const ClassMethodDeclarationSyntax*>(item);
                bool is_virtual = false;
                bool is_static = false;
                for (const auto& q : cm->qualifiers) {
                    if (q.kind == TokenKind::VirtualKeyword) is_virtual = true;
                    if (q.kind == TokenKind::StaticKeyword) is_static = true;
                }
                if (const auto* fd = cm->declaration) {
                    std::string mname = fd->prototype ? extract_name_text(fd->prototype->name) : std::string();
                    if (!mname.empty()) {
                        bool is_task = (fd->kind == SyntaxKind::TaskDeclaration);
                        UhdmNode* tf = db_.create(is_task ? UhdmObjectType::Task : UhdmObjectType::Function);
                        tf->parent = cd;
                        set_loc(tf, fd, sm);
                        tf->set_string("VpiName", mname);
                        tf->set_string("VpiFullName", full_name + "::" + mname);
                        if (is_virtual) tf->set_bool("VpiVirtual", true);
                        tf->set_bool("VpiAutomatic", !is_static);
                        cd->add_list_ref("Task_funcs", tf);
                        cscope.functions[mname] = tf;
                        methods.push_back(fd);
                    }
                }
            } else if (item->kind == SyntaxKind::ClassDeclaration) {
                if (UhdmNode* sub_cd = elaborate_class_decl(static_cast<const ClassDeclarationSyntax*>(item), cscope, cd, sm)) {
                    std::string sub_full = full_name + "::" + sub_cd->name();
                    if (auto* sub_ti = cscope.lookup_typedef(sub_cd->name())) {
                        scope.typedefs[sub_full] = *sub_ti;
                        cls_typedefs_[cd][sub_cd->name()] = *sub_ti;
                    }
                }
            } else if (item->kind == SyntaxKind::ClassMethodPrototype) {
                const auto* cmp = static_cast<const ClassMethodPrototypeSyntax*>(item);
                if (const auto* proto = cmp->prototype) {
                    std::string mname = extract_name_text(proto->name);
                    if (!mname.empty()) {
                        bool is_task = (proto->keyword.kind == TokenKind::TaskKeyword);
                        bool is_static = false;
                        for (const auto& q : cmp->qualifiers)
                            if (q.kind == TokenKind::StaticKeyword) is_static = true;
                        UhdmNode* tf = db_.create(is_task ? UhdmObjectType::Task : UhdmObjectType::Function);
                        tf->parent = cd;
                        set_loc(tf, cmp, sm);
                        tf->set_string("VpiName", mname);
                        tf->set_string("VpiFullName", full_name + "::" + mname);
                        tf->set_bool("VpiVirtual", true);
                        tf->set_bool("VpiAutomatic", !is_static);
                        if (!is_task && proto->returnType) {
                            TypeInfo rti = resolve_data_type(proto->returnType, cscope, tf, sm);
                            tf->set_int("VpiSize", rti.width);
                            tf->set_bool("VpiSigned", rti.is_signed);
                            UhdmNode* rv = create_var_node(rti, mname, tf, sm);
                            tag_container_return(rti, rv, cscope, sm);
                            tf->set_ref("Return", rv);
                        }
                        if (proto->portList) {
                            for (const auto* p : proto->portList->ports) {
                                if (!p || p->kind != SyntaxKind::FunctionPort) continue;
                                const auto* fp = static_cast<const FunctionPortSyntax*>(p);
                                TypeInfo pti = resolve_data_type(fp->dataType, cscope, tf, sm);
                                std::string pname = fp->declarator ? std::string(fp->declarator->name.value_text()) : std::string();
                                UhdmNode* io = db_.create(UhdmObjectType::IoDecl);
                                io->parent = tf;
                                io->set_string("VpiName", pname);
                                io->set_int("VpiDirection", token_to_vpi_dir(fp->direction.kind));
                                if ((fp->declarator && !fp->declarator->dimensions.empty()) ||
                                    !pti.typedef_udims.empty()) unpacked_formals_.insert(io);
                                io->set_int("VpiSize", pti.width);
                                io->set_bool("VpiSigned", pti.is_signed);
                                if (pti.typespec) io->set_ref("Typespec", wrap_ref_typespec(pti.typespec, io));
                                tf->add_list_ref("Io_decls", io);
                            }
                        }
                        cd->add_list_ref("Task_funcs", tf);
                        cscope.functions[mname] = tf;
                    }
                }
            } else if (item->kind == SyntaxKind::FunctionDeclaration || item->kind == SyntaxKind::TaskDeclaration) {
                const auto* fd = static_cast<const FunctionDeclarationSyntax*>(item);
                std::string mname = fd->prototype ? extract_name_text(fd->prototype->name) : std::string();
                if (!mname.empty()) {
                    bool is_task = (fd->kind == SyntaxKind::TaskDeclaration);
                    UhdmNode* tf = db_.create(is_task ? UhdmObjectType::Task : UhdmObjectType::Function);
                    tf->parent = cd;
                    set_loc(tf, fd, sm);
                    tf->set_string("VpiName", mname);
                    tf->set_string("VpiFullName", full_name + "::" + mname);
                    cd->add_list_ref("Task_funcs", tf);
                    cscope.functions[mname] = tf;
                    methods.push_back(fd);
                }
            }
        }

        // Pass 2: elaborate method bodies
        for (const auto* fd : methods) {
            elaborate_function_body(fd, cscope, sm);
        }
        if (auto defs = extern_bodies_.find(origin); defs != extern_bodies_.end()) {
            for (const auto& body : defs->second) {
                auto method = cscope.functions.find(body.name);
                if (method == cscope.functions.end()) {
                    add_error("VFE_STATIC_TYPE " + cd->file + ":" + std::to_string(cd->line_no) +
                              " missing specialized extern prototype " + body.name);
                    continue;
                }
                cscope.functions[extract_name_text(body.syntax->prototype->name)] = method->second;
                elaborate_function_body(body.syntax, cscope, body.sm);
            }
        }
        return cd;
    }

    // ------------------------------------------------------------------------
    // Package Import
    // ------------------------------------------------------------------------

    void ensure_package_elaborated(const std::string& pkg_name) {
        if (pkg_elaborated_.find(pkg_name) != pkg_elaborated_.end()) return;
        auto it = packages_.find(pkg_name);
        if (it == packages_.end()) return;
        pkg_elaborated_.insert(pkg_name);
        const auto& def = it->second;

        UhdmNode* pnode = db_.create(UhdmObjectType::Package);
        pnode->parent = design_;
        set_loc(pnode, def.syntax, def.sm);
        pnode->set_string("VpiName", pkg_name);
        pnode->set_string("VpiFullName", pkg_name);

        ScopeContext pkg_scope;
        pkg_scope.scope_node = pnode;
        pkg_scope.parent = &root_scope_;
        pkg_scope.hier_path = pkg_name;

        std::unordered_map<std::string, const PropertyDeclarationSyntax*> pprops;
        std::unordered_map<std::string, const SequenceDeclarationSyntax*> pseqs;
        std::unordered_map<std::string, const LetDeclarationSyntax*> plets;
        std::unordered_set<std::string> pcheckers;

        for (const auto* m : def.syntax->members) {
            if (!m) continue;
            if (m->kind == SyntaxKind::PackageImportDeclaration) {
                const auto* imp = static_cast<const PackageImportDeclarationSyntax*>(m);
                for (const auto* item : imp->items)
                    import_package_into(std::string(item->package.value_text()),
                                        std::string(item->item.value_text()), pkg_scope);
            } else if (m->kind == SyntaxKind::ParameterDeclarationStatement) {
                const auto* pds = static_cast<const ParameterDeclarationStatementSyntax*>(m);
                if (pds->parameter && pds->parameter->kind == SyntaxKind::ParameterDeclaration) {
                    const auto* pd = static_cast<const ParameterDeclarationSyntax*>(pds->parameter);
                    bool is_local = (pd->keyword.kind == TokenKind::LocalParamKeyword);
                    auto explicit_info = resolve_explicit_param_type(pd->type, pkg_scope);
                    std::optional<std::pair<uint32_t, bool>> explicit_ws;
                    if (explicit_info) explicit_ws = {explicit_info->width, explicit_info->is_signed};
                    for (const auto* d : pd->declarators) {
                        std::string pname(d->name.value_text());
                        if (explicit_info && explicit_info->packed_dims.size() >= 2)
                            pkg_scope.param_packed_dims[pname] = explicit_info->packed_dims;
                        if (auto carr = eval_const_array_param(pd, d, pkg_scope)) {
                            pkg_scope.const_arrays[pname] = std::move(*carr);
                            continue;
                        }
                        if (d->initializer && d->initializer->expr) {
                            if (auto sv = eval_const_string(d->initializer->expr, pkg_scope)) {
                                pkg_scope.string_params[pname] = *sv;
                                continue;
                            }
                            if (auto st = eval_const_struct_param(pd->type, d->initializer->expr, pkg_scope)) {
                                emit_parameter(pkg_scope, pnode, pd->type, d, pname,
                                               st->first.to_i64(), is_local, false, def.sm, &st->first);
                                for (const auto& [fname, fb] : st->second) {
                                    std::string fk = pname + "." + fname;
                                    pkg_scope.params[fk] = fb.to_i64();
                                    pkg_scope.wide_params[fk] = fb;
                                }
                                continue;
                            }
                            if (auto bv = eval_const_bits(d->initializer->expr, pkg_scope, nullptr, 0)) {
                                ConstBits cb = coerce_param_bits(d->initializer->expr, *bv, explicit_ws);
                                emit_parameter(pkg_scope, pnode, pd->type, d, pname,
                                               cb.to_i64(), is_local, false, def.sm, &cb);
                                continue;
                            }
                        }
                        int64_t val = 0;
                        if (d->initializer && d->initializer->expr)
                            if (auto v = eval_const(d->initializer->expr, pkg_scope)) val = *v;
                        std::optional<ConstBits> cb_opt;
                        if (explicit_ws)
                            cb_opt = ConstBits::from_i64(val, explicit_ws->first, explicit_ws->second);
                        emit_parameter(pkg_scope, pnode, pd->type, d, pname, val,
                                       is_local, false, def.sm, cb_opt ? &*cb_opt : nullptr);
                    }
                }
            } else if (m->kind == SyntaxKind::DataDeclaration) {
                // Package-level variables (e.g. `integer marker = 37;`) become Variables of the package.
                const auto* dd = static_cast<const DataDeclarationSyntax*>(m);
                TypeInfo vti = resolve_data_type(dd->type, pkg_scope, pnode, def.sm);
                for (const auto* d : dd->declarators) {
                    std::string vname(d->name.value_text());
                    if (UhdmNode* vn = emit_signal_decl(pkg_scope, pnode, vname, vti, false, d, false, def.sm))
                        pkg_vars_[pkg_name][vname] = vn;
                }
            } else if (m->kind == SyntaxKind::ForwardTypedefDeclaration) {
                declare_forward_class(static_cast<const ForwardTypedefDeclarationSyntax*>(m), pkg_scope, pnode);
            } else if (m->kind == SyntaxKind::ClassDeclaration) {
                elaborate_class_decl(static_cast<const ClassDeclarationSyntax*>(m), pkg_scope, pnode, def.sm);
            } else if (m->kind == SyntaxKind::TypedefDeclaration) {
                const auto* td = static_cast<const TypedefDeclarationSyntax*>(m);
                std::string tname(td->name.value_text());
                TypeInfo ti = resolve_data_type(td->type, pkg_scope, pnode, def.sm);
                for (const auto* d : td->dimensions) ti.typedef_udims.push_back(d);
                if (ti.typespec) {
                    // A typedef can share its declarations' typespec. Keep the
                    // original identity when adding a second name to the scope.
                    if (ti.typespec->name().empty()) ti.typespec->set_string("VpiName", tname);
                    pnode->add_list_ref("Typespecs", ti.typespec);
                }
                pkg_scope.typedefs[tname] = ti;
            } else if (m->kind == SyntaxKind::FunctionDeclaration || m->kind == SyntaxKind::TaskDeclaration) {
                const auto* fd = static_cast<const FunctionDeclarationSyntax*>(m);
                std::string fname = extract_name_text(fd->prototype->name);
                if (fname.find("::") != std::string::npos) {
                    bind_extern_body(fd, fname, pkg_scope, def.sm);
                } else if (!fname.empty()) {
                    bool is_task = (m->kind == SyntaxKind::TaskDeclaration);
                    UhdmNode* tf = db_.create(is_task ? UhdmObjectType::Task : UhdmObjectType::Function);
                    tf->parent = pnode;
                    set_loc(tf, fd, def.sm);
                    tf->set_string("VpiName", fname);
                    tf->set_string("VpiFullName", pkg_name + "::" + fname);
                    pnode->add_list_ref("Task_funcs", tf);
                    pkg_scope.functions[fname] = tf;
                    if (!is_task) pkg_scope.func_decls[fname] = fd;
                    elaborate_function_body(fd, pkg_scope, def.sm);
                }
            } else if (m->kind == SyntaxKind::PropertyDeclaration) {
                const auto* pd = static_cast<const PropertyDeclarationSyntax*>(m);
                std::string pname(pd->name.value_text());
                if (!pname.empty()) pprops[pname] = pd;
            } else if (m->kind == SyntaxKind::SequenceDeclaration) {
                const auto* sd = static_cast<const SequenceDeclarationSyntax*>(m);
                std::string sname(sd->name.value_text());
                if (!sname.empty()) pseqs[sname] = sd;
            } else if (m->kind == SyntaxKind::LetDeclaration) {
                const auto* ld = static_cast<const LetDeclarationSyntax*>(m);
                std::string lname(ld->identifier.value_text());
                if (!lname.empty()) plets[lname] = ld;
            } else if (m->kind == SyntaxKind::CheckerDeclaration) {
                const auto* chk = static_cast<const CheckerDeclarationSyntax*>(m);
                std::string cname(chk->name.value_text());
                if (!cname.empty()) pcheckers.insert(std::move(cname));
            }
        }

        for (const auto& [ename, einfo] : pkg_scope.enums) {
            pkg_scope.params[ename] = einfo.value;
            pkg_scope.wide_params[ename] = ConstBits::from_i64(
                einfo.value, static_cast<uint32_t>(std::max<int64_t>(1, einfo.width)), einfo.is_signed);
        }

        pkg_params_[pkg_name].clear();
        for (const auto& [k, v] : pkg_scope.params) pkg_params_[pkg_name][k] = v;
        pkg_wide_params_[pkg_name].clear();
        for (const auto& [k, v] : pkg_scope.wide_params) pkg_wide_params_[pkg_name][k] = v;
        pkg_string_params_[pkg_name].clear();
        for (const auto& [k, v] : pkg_scope.string_params) pkg_string_params_[pkg_name][k] = v;
        pkg_param_packed_dims_[pkg_name].clear();
        for (const auto& [k, v] : pkg_scope.param_packed_dims) pkg_param_packed_dims_[pkg_name][k] = v;
        pkg_const_arrays_[pkg_name].clear();
        for (const auto& [k, v] : pkg_scope.const_arrays) pkg_const_arrays_[pkg_name][k] = v;
        pkg_typedefs_[pkg_name] = std::move(pkg_scope.typedefs);
        pkg_enums_[pkg_name].clear();
        for (const auto& [k, v] : pkg_scope.enums) pkg_enums_[pkg_name][k] = v;
        pkg_func_decls_[pkg_name] = std::move(pkg_scope.func_decls);
        pkg_functions_[pkg_name] = std::move(pkg_scope.functions);
        pkg_prop_decls_[pkg_name] = std::move(pprops);
        pkg_seq_decls_[pkg_name] = std::move(pseqs);
        pkg_let_decls_[pkg_name] = std::move(plets);
        pkg_checkers_[pkg_name] = std::move(pcheckers);

        if (design_) design_->add_list_ref("AllPackages", pnode);
    }

    void import_package_into(const std::string& pkg_name, const std::string& item_name, ScopeContext& target) {
        ensure_package_elaborated(pkg_name);
        if (pkg_elaborated_.find(pkg_name) == pkg_elaborated_.end()) return;
        bool all = item_name.empty() || item_name == "*";

        if (auto it = pkg_params_.find(pkg_name); it != pkg_params_.end()) {
            for (const auto& [k, v] : it->second)
                if (all || item_name == k) target.params[k] = v;
        }
        if (auto it = pkg_wide_params_.find(pkg_name); it != pkg_wide_params_.end()) {
            for (const auto& [k, v] : it->second)
                if (all || item_name == k) target.wide_params[k] = v;
        }
        if (auto it = pkg_string_params_.find(pkg_name); it != pkg_string_params_.end()) {
            for (const auto& [k, v] : it->second)
                if (all || item_name == k) target.string_params[k] = v;
        }
        if (auto it = pkg_param_packed_dims_.find(pkg_name); it != pkg_param_packed_dims_.end()) {
            for (const auto& [k, v] : it->second)
                if (all || item_name == k) target.param_packed_dims[k] = v;
        }
        if (auto it = pkg_const_arrays_.find(pkg_name); it != pkg_const_arrays_.end()) {
            for (const auto& [k, v] : it->second)
                if (all || item_name == k) target.const_arrays[k] = v;
        }
        if (auto it = pkg_typedefs_.find(pkg_name); it != pkg_typedefs_.end()) {
            for (const auto& [k, v] : it->second)
                if (all || item_name == k) target.typedefs[k] = v;
        }
        if (auto it = pkg_enums_.find(pkg_name); it != pkg_enums_.end()) {
            for (const auto& [k, v] : it->second)
                if (all || item_name == k) target.enums[k] = v;
        }
        if (auto it = pkg_func_decls_.find(pkg_name); it != pkg_func_decls_.end()) {
            for (const auto& [k, v] : it->second)
                if (all || item_name == k) target.func_decls[k] = v;
        }
        if (auto it = pkg_functions_.find(pkg_name); it != pkg_functions_.end()) {
            for (const auto& [k, v] : it->second)
                if (all || item_name == k) target.functions[k] = v;
        }
        if (auto it = pkg_checkers_.find(pkg_name); it != pkg_checkers_.end()) {
            for (const auto& c : it->second)
                if (all || item_name == c) target.checkers.insert(c);
        }
        if (current_module_) {
            if (auto it = pkg_prop_decls_.find(pkg_name); it != pkg_prop_decls_.end()) {
                auto& dst = mod_prop_decls_[current_module_];
                for (const auto& [k, v] : it->second)
                    if (all || item_name == k) dst[k] = v;
            }
            if (auto it = pkg_seq_decls_.find(pkg_name); it != pkg_seq_decls_.end()) {
                auto& dst = mod_seq_decls_[current_module_];
                for (const auto& [k, v] : it->second)
                    if (all || item_name == k) dst[k] = v;
            }
            if (auto it = pkg_let_decls_.find(pkg_name); it != pkg_let_decls_.end()) {
                auto& dst = mod_let_decls_[current_module_];
                for (const auto& [k, v] : it->second)
                    if (all || item_name == k) dst[k] = v;
            }
        }
    }

    // ------------------------------------------------------------------------
    // Module Elaboration
    // ------------------------------------------------------------------------

    void emit_type_parameter(ScopeContext& scope, UhdmNode* owner, const TypeAssignmentSyntax* decl,
                             const std::string& pname, const TypeInfo& ti, bool is_local,
                             const text::SourceManager* sm) {
        scope.typedefs[pname] = ti;
        UhdmNode* tp = db_.create(UhdmObjectType::TypeParameter);
        tp->parent = owner;
        set_loc(tp, decl, sm);
        tp->set_string("VpiName", pname);
        tp->set_string("VpiFullName", scope.hier_path + "." + pname);
        tp->set_bool("VpiLocalParam", is_local);
        if (ti.typespec) tp->set_ref("Typespec", wrap_ref_typespec(ti.typespec, tp));
        owner->add_list_ref("Parameters", tp);
    }

    UhdmNode* elaborate_module(
        const ModuleDef& def,
        const std::string& inst_name,
        const std::string& hier_path,
        bool is_top,
        UhdmNode* parent_node,
        const std::unordered_map<std::string, int64_t>& named_overrides,
        const std::vector<int64_t>& ordered_overrides,
        int32_t depth,
        const std::unordered_map<std::string, TypeInfo>& named_type_overrides = {},
        const std::vector<std::optional<TypeInfo>>& ordered_type_overrides = {},
        const std::unordered_map<std::string, std::string>& named_str_overrides = {},
        const std::vector<std::optional<std::string>>& ordered_str_overrides = {},
        const std::unordered_map<std::string, ConstBits>& named_bits_overrides = {},
        const std::vector<std::optional<ConstBits>>& ordered_bits_overrides = {},
        const std::unordered_map<std::string, std::unordered_map<std::string, std::pair<int64_t, std::optional<ConstBits>>>>* iface_param_overrides = nullptr,
        ScopeContext* caller_scope = nullptr,
        const std::unordered_map<std::string, TypeInfo>* bound_iface_types = nullptr,
        const std::unordered_map<std::string, std::string>* generic_bindings = nullptr,
        InterfaceBindings bound_methods = {})
    {
        if (depth > options_.max_depth) {
            add_error("module instantiation depth exceeded at " + hier_path);
            return nullptr;
        }

        const auto* mod = def.syntax;
        const auto* sm = def.sm;
        std::string def_name(mod->header->name.value_text());

        const auto real_named_ov = std::move(pending_named_real_ov_);
        const auto real_ordered_ov = std::move(pending_ordered_real_ov_);
        pending_named_real_ov_.clear();
        pending_ordered_real_ov_.clear();
        UhdmNode* inst = db_.create(UhdmObjectType::ModuleInst);
        inst->parent = parent_node;
        set_loc(inst, mod, sm);
        inst->set_string("VpiDefName", "work@" + def_name);
        inst->set_string("VpiName", inst_name);
        inst->set_string("VpiFullName", hier_path);
        inst->set_bool("VpiTopModule", is_top);

        UhdmNode* prev_mod = current_module_;
        current_module_ = inst;

        ScopeContext scope;
        scope.scope_node = inst;
        scope.parent = &root_scope_;
        scope.hier_path = hier_path;

        // Body typedefs are predeclared before ANSI ports. Install the
        // actual interface's type environment before that first pass.
        if (bound_iface_types) scope.typedefs = *bound_iface_types;
        scope.iface_methods = std::move(bound_methods);

        // 1. Package imports in module header
        for (const auto* imp : mod->header->imports) {
            for (const auto* item : imp->items)
                import_package_into(std::string(item->package.value_text()),
                                    std::string(item->item.value_text()), scope);
        }

        // 2. Header parameter port list (value + type parameters)
        size_t param_pos = 0;
        if (mod->header->parameters) {
            for (const auto* pbase : mod->header->parameters->declarations) {
                if (pbase->kind == SyntaxKind::ParameterDeclaration) {
                    const auto* pd = static_cast<const ParameterDeclarationSyntax*>(pbase);
                    bool is_local = (pd->keyword.kind == TokenKind::LocalParamKeyword);
                    auto explicit_info = resolve_explicit_param_type(pd->type, scope);
                    std::optional<std::pair<uint32_t, bool>> explicit_ws;
                    if (explicit_info) explicit_ws = {explicit_info->width, explicit_info->is_signed};
                    for (const auto* decl : pd->declarators) {
                        std::string pname(decl->name.value_text());
                        if (explicit_info && explicit_info->packed_dims.size() >= 2)
                            scope.param_packed_dims[pname] = explicit_info->packed_dims;
                        int64_t val = 0;
                        std::optional<ConstBits> wide_val;
                        bool overridden = false;
                        bool skip_emit = false;
                        if (real_param_decl(pd, decl, pname, is_local, param_pos, real_named_ov, real_ordered_ov, (!is_local && named_overrides.count(pname)) ? std::optional<int64_t>(named_overrides.at(pname)) : (!is_local && param_pos < ordered_overrides.size()) ? std::optional<int64_t>(ordered_overrides[param_pos]) : std::nullopt, scope, inst, sm)) continue;
                        if (!is_local) {
                            if (auto sit = named_str_overrides.find(pname); sit != named_str_overrides.end()) {
                                scope.string_params[pname] = sit->second;
                                overridden = true;
                                skip_emit = true;
                            } else if (auto pit = pending_pattern_overrides_.find(pname); pit != pending_pattern_overrides_.end() && pd->type && eval_const_struct_param(pd->type, pit->second.expr, *pit->second.scope)) {
                                auto st = eval_const_struct_param(pd->type, pit->second.expr, *pit->second.scope);
                                emit_parameter(scope, inst, pd->type, decl, pname, st->first.to_i64(), is_local, true, sm, &st->first);
                                for (const auto& [fname, fb] : st->second) {
                                    std::string fk = pname + "." + fname;
                                    scope.params[fk] = fb.to_i64();
                                    scope.wide_params[fk] = fb;
                                }
                                continue;
                            } else if (auto bit = named_bits_overrides.find(pname); bit != named_bits_overrides.end()) {
                                ConstBits cb = coerce_param_bits(nullptr, bit->second, explicit_ws);
                                wide_val = cb;
                                val = cb.to_i64();
                                overridden = true;
                            } else if (auto it = named_overrides.find(pname); it != named_overrides.end()) {
                                val = it->second;
                                if (explicit_ws) wide_val = ConstBits::from_i64(val, explicit_ws->first, explicit_ws->second);
                                overridden = true;
                            } else if (param_pos < ordered_str_overrides.size() && ordered_str_overrides[param_pos]) {
                                scope.string_params[pname] = *ordered_str_overrides[param_pos];
                                overridden = true;
                                skip_emit = true;
                            } else if (param_pos < ordered_bits_overrides.size() && ordered_bits_overrides[param_pos]) {
                                ConstBits cb = coerce_param_bits(nullptr, *ordered_bits_overrides[param_pos], explicit_ws);
                                wide_val = cb;
                                val = cb.to_i64();
                                overridden = true;
                            } else if (param_pos < ordered_overrides.size()) {
                                val = ordered_overrides[param_pos];
                                if (explicit_ws) wide_val = ConstBits::from_i64(val, explicit_ws->first, explicit_ws->second);
                                overridden = true;
                            }
                            ++param_pos;
                        }
                        if (skip_emit) continue;
                        if (!overridden) {
                            if (auto carr = eval_const_array_param(pd, decl, scope)) {
                                scope.const_arrays[pname] = std::move(*carr);
                                continue;
                            }
                        }
                        if (!overridden && decl->initializer && decl->initializer->expr) {
                            if (auto sv = eval_const_string(decl->initializer->expr, scope)) {
                                scope.string_params[pname] = *sv;
                                continue;
                            } else if (auto st = eval_const_struct_param(pd->type, decl->initializer->expr, scope)) {
                                emit_parameter(scope, inst, pd->type, decl, pname, st->first.to_i64(),
                                               is_local, overridden, sm, &st->first);
                                for (const auto& [fname, fb] : st->second) {
                                    std::string fk = pname + "." + fname;
                                    scope.params[fk] = fb.to_i64();
                                    scope.wide_params[fk] = fb;
                                }
                                continue;
                            } else if (auto bv = eval_const_bits(decl->initializer->expr, scope, nullptr, 0)) {
                                ConstBits cb = coerce_param_bits(decl->initializer->expr, *bv, explicit_ws);
                                wide_val = cb;
                                val = cb.to_i64();
                            } else if (auto ev = eval_const(decl->initializer->expr, scope)) {
                                val = *ev;
                                if (explicit_ws) wide_val = ConstBits::from_i64(val, explicit_ws->first, explicit_ws->second);
                            }
                        } else if (!overridden && explicit_ws) {
                            wide_val = ConstBits::from_i64(val, explicit_ws->first, explicit_ws->second);
                        }
                        emit_parameter(scope, inst, pd->type, decl, pname, val, is_local, overridden, sm,
                                       wide_val ? &*wide_val : nullptr);
                    }
                } else if (pbase->kind == SyntaxKind::TypeParameterDeclaration) {
                    const auto* tpd = static_cast<const TypeParameterDeclarationSyntax*>(pbase);
                    bool is_local = (tpd->keyword.kind == TokenKind::LocalParamKeyword);
                    for (const auto* decl : tpd->declarators) {
                        std::string pname(decl->name.value_text());
                        TypeInfo ti;
                        bool overridden = false;
                        if (!is_local) {
                            if (auto it = named_type_overrides.find(pname); it != named_type_overrides.end()) {
                                ti = it->second;
                                overridden = true;
                            } else if (param_pos < ordered_type_overrides.size() && ordered_type_overrides[param_pos]) {
                                ti = *ordered_type_overrides[param_pos];
                                overridden = true;
                            }
                            ++param_pos;
                        }
                        if (!overridden && decl->assignment && decl->assignment->type) {
                            // Header defaults precede interface port binding.
                            const auto* dt = decl->assignment->type;
                            const auto* name = dt->kind == SyntaxKind::NamedType
                                ? static_cast<const NamedTypeSyntax*>(dt)->name : nullptr;
                            if (name && name->kind == SyntaxKind::ScopedName &&
                                static_cast<const ScopedNameSyntax*>(name)->separator.kind == TokenKind::Dot) {
                                auto* loc = db_.create(UhdmObjectType::UnsupportedExpr);
                                set_loc(loc, dt, sm);
                                add_error("VFE_INTERFACE_TYPE " + loc->file + ":" + std::to_string(loc->line_no) +
                                          " interface unavailable in parameter header");
                                continue;
                            }
                            ti = resolve_data_type(decl->assignment->type, scope, inst, sm);
                        }
                        emit_type_parameter(scope, inst, decl, pname, ti, is_local, sm);
                    }
                }
            }
        }

        std::vector<const MemberSyntax*> flat_members;
        flat_members.reserve(mod->members.size());
        auto flatten_gen_regions = [](auto& self, SyntaxList<MemberSyntax> mems,
                                      std::vector<const MemberSyntax*>& out) -> void {
            for (const auto* m : mems) {
                if (!m) continue;
                if (m->kind == SyntaxKind::GenerateRegion) {
                    self(self, static_cast<const GenerateRegionSyntax*>(m)->members, out);
                } else {
                    out.push_back(m);
                }
            }
        };
        flatten_gen_regions(flatten_gen_regions, mod->members, flat_members);

        // Only types that depend on local interface instances need a
        // second phase. Leave ordinary typedefs visible to ANSI ports.
        using InterfaceDecl = const HierarchyInstantiationSyntax*;
        std::unordered_map<std::string, InterfaceDecl> local_interfaces;
        std::unordered_set<InterfaceDecl> type_sources;
        std::unordered_set<std::string> delayed_aliases;
        for (auto* m : flat_members) {
            if (m->kind != SyntaxKind::HierarchyInstantiation) continue;
            auto* hi = static_cast<InterfaceDecl>(m);
            if (!interfaces_.contains(std::string(hi->type.value_text()))) continue;
            for (auto* actual : hi->instances)
                if (actual->decl) local_interfaces.emplace(actual->decl->name.value_text(), hi);
        }
        auto depends_on_interface = [&](auto&& visit, const DataTypeSyntax* type) -> bool {
            if (!type) return false;
            if (type->kind == SyntaxKind::StructType || type->kind == SyntaxKind::UnionType) {
                bool found = false;
                for (auto* member : static_cast<const StructUnionTypeSyntax*>(type)->members)
                    found |= visit(visit, member->type);
                return found;
            }
            if (type->kind != SyntaxKind::NamedType) return false;
            auto* root = static_cast<const NamedTypeSyntax*>(type)->name;
            bool dotted = false;
            while (root && root->kind == SyntaxKind::ScopedName) {
                const auto* path = static_cast<const ScopedNameSyntax*>(root);
                if (path->separator.kind != TokenKind::Dot) return false;
                dotted = true;
                root = path->left;
            }
            if (!root) return false;
            const std::string key = root->kind == SyntaxKind::IdentifierSelectName
                ? std::string(static_cast<const IdentifierSelectNameSyntax*>(root)->identifier.value_text())
                : extract_name_text(root);
            if (!dotted) return delayed_aliases.contains(key);
            auto it = local_interfaces.find(key);
            if (it == local_interfaces.end()) return false;
            type_sources.insert(it->second);
            return true;
        };
        auto register_alias = [&](const TypedefDeclarationSyntax* td) {
            const std::string name(td->name.value_text());
            auto ti = resolve_data_type(td->type, scope, inst, sm);
            for (auto* d : td->dimensions) ti.typedef_udims.push_back(d);
            // A qualified member borrows the original typespec. Renaming it
            // would change the declaration for every other consumer.
            const bool borrowed = ti.typespec && bound_iface_types &&
                std::any_of(bound_iface_types->begin(), bound_iface_types->end(),
                            [&](const auto& member) { return member.second.typespec == ti.typespec; });
            if (ti.typespec && !borrowed && ti.typespec->parent == inst) {
                ti.typespec->set_string("VpiName", name);
                inst->add_list_ref("Typespecs", ti.typespec);
            }
            scope.typedefs[name] = ti;
        };
        // 3a. Pre-register body imports, typedefs, function ASTs, and let declarations
        for (const auto* m : flat_members) {
            if (m->kind == SyntaxKind::PackageImportDeclaration) {
                const auto* imp = static_cast<const PackageImportDeclarationSyntax*>(m);
                for (const auto* item : imp->items)
                    import_package_into(std::string(item->package.value_text()),
                                        std::string(item->item.value_text()), scope);
            } else if (m->kind == SyntaxKind::ForwardTypedefDeclaration) {
                declare_forward_class(static_cast<const ForwardTypedefDeclarationSyntax*>(m), scope, inst);
            } else if (m->kind == SyntaxKind::ClassDeclaration) {
                elaborate_class_decl(static_cast<const ClassDeclarationSyntax*>(m), scope, inst, sm);
            } else if (m->kind == SyntaxKind::TypedefDeclaration) {
                const auto* td = static_cast<const TypedefDeclarationSyntax*>(m);
                if (!local_interfaces.empty() && depends_on_interface(depends_on_interface, td->type))
                    delayed_aliases.emplace(td->name.value_text());
                else register_alias(td);
            } else if (m->kind == SyntaxKind::FunctionDeclaration) {
                const auto* fd = static_cast<const FunctionDeclarationSyntax*>(m);
                std::string fname = extract_name_text(fd->prototype->name);
                if (!fname.empty()) scope.func_decls[fname] = fd;
            } else if (m->kind == SyntaxKind::LetDeclaration) {
                const auto* ld = static_cast<const LetDeclarationSyntax*>(m);
                std::string lname(ld->identifier.value_text());
                if (!lname.empty()) mod_let_decls_[inst][lname] = ld;
            }
        }

        // 3b. Header Ports (ANSI ports elaborated BEFORE body localparams so $bits/$left/$size(port) work)
        std::vector<UhdmNode*> ordered_ports;
        std::unordered_map<std::string, UhdmNode*> port_map;
        std::vector<LogicalPort> mod_logical_ports;
        std::vector<std::string> non_ansi_port_names;
        std::unordered_set<std::string> non_ansi_port_set;
        int64_t non_ansi_port_idx = 0;
        if (mod->header->ports) {
            if (mod->header->ports->kind == SyntaxKind::AnsiPortList) {
                const auto* apl = static_cast<const AnsiPortListSyntax*>(mod->header->ports);
                int64_t cur_dir = UhdmVpi::VpiInput;
                bool cur_is_net = false;
                TypeInfo cur_ti;
                int64_t port_idx = 0;
                // IEEE 1800 23.2.2.3: a port with no header after an interface port inherits that interface/modport.
                const InterfacePortHeaderSyntax* prev_iph = nullptr;
                for (const auto* pm : apl->ports) {
                    if (pm->kind != SyntaxKind::ImplicitAnsiPort) continue;
                    const auto* iap = static_cast<const ImplicitAnsiPortSyntax*>(pm);
                    const InterfacePortHeaderSyntax* iph_eff = nullptr;
                    if (iap->header && iap->header->kind == SyntaxKind::InterfacePortHeader) {
                        iph_eff = static_cast<const InterfacePortHeaderSyntax*>(iap->header);
                    } else if (prev_iph && iap->header && iap->header->kind == SyntaxKind::VariablePortHeader) {
                        const auto* vph0 = static_cast<const VariablePortHeaderSyntax*>(iap->header);
                        const bool empty_hdr = vph0->direction.is_empty() && vph0->varKeyword.is_empty() &&
                            (!vph0->dataType || (vph0->dataType->kind == SyntaxKind::ImplicitType &&
                             static_cast<const ImplicitTypeSyntax*>(vph0->dataType)->signing.is_empty() &&
                             static_cast<const ImplicitTypeSyntax*>(vph0->dataType)->dimensions.empty()));
                        if (empty_hdr) iph_eff = prev_iph;
                    }
                    if (!iph_eff) prev_iph = nullptr;
                    if (iph_eff) {
                        const auto* iph = iph_eff;
                        prev_iph = iph;
                        std::string iface_name(iph->nameOrKeyword.value_text());
                        std::optional<std::string> modport_name;
                        if (iph->modport) modport_name = std::string(iph->modport->member.value_text());
                        std::string pname(iap->declarator->name.value_text());
                        // A generic formal acquires its interface definition
                        // from this instance's actual, never from a sibling.
                        if (iface_name == "interface") {
                            if (!generic_bindings || !generic_bindings->contains(pname)) {
                                add_error("VFE_GENERIC_INTERFACE " + inst->file + ":" + std::to_string(inst->line_no) +
                                          " unresolved interface actual for " + pname);
                                continue;
                            }
                            iface_name = generic_bindings->at(pname);
                            if (modport_name && !interface_has_modport(interfaces_.at(iface_name), *modport_name)) {
                                add_error("VFE_GENERIC_INTERFACE " + inst->file + ":" + std::to_string(inst->line_no) +
                                          " unknown modport " + *modport_name + " for " + iface_name);
                                continue;
                            }
                        }
                        if (auto iit = interfaces_.find(iface_name); iit != interfaces_.end()) {
                            const auto* pov = (iface_param_overrides && iface_param_overrides->count(pname))
                                ? &iface_param_overrides->at(pname) : nullptr;
                            auto info = elaborate_interface_ansi_port(
                                iface_name, iit->second, modport_name, pname,
                                iap->declarator->dimensions, iap, scope, inst, port_idx, sm, pov);
                            iface_ports_[inst][pname] = std::move(info);
                            mod_logical_ports.push_back(LogicalPort{true, nullptr, pname});
                            continue;
                        }
                    } else if (iap->header && iap->header->kind == SyntaxKind::VariablePortHeader) {
                        const auto* vph = static_cast<const VariablePortHeaderSyntax*>(iap->header);
                        if (vph->direction.is_empty() && vph->varKeyword.is_empty()) {
                            if (auto iface_name = extract_iface_from_data_type(vph->dataType)) {
                                if (auto iit = interfaces_.find(*iface_name); iit != interfaces_.end()) {
                                    std::string pname(iap->declarator->name.value_text());
                                    const auto* pov = (iface_param_overrides && iface_param_overrides->count(pname))
                                        ? &iface_param_overrides->at(pname) : nullptr;
                                    auto info = elaborate_interface_ansi_port(
                                        *iface_name, iit->second, std::nullopt, pname,
                                        iap->declarator->dimensions, iap, scope, inst, port_idx, sm, pov);
                                    iface_ports_[inst][pname] = std::move(info);
                                    mod_logical_ports.push_back(LogicalPort{true, nullptr, pname});
                                    continue;
                                }
                            }
                        }
                    }
                    const DataTypeSyntax* dt = nullptr;
                    if (iap->header) {
                        if (iap->header->kind == SyntaxKind::VariablePortHeader) {
                            const auto* vph = static_cast<const VariablePortHeaderSyntax*>(iap->header);
                            bool is_empty_implicit = vph->dataType &&
                                vph->dataType->kind == SyntaxKind::ImplicitType &&
                                static_cast<const ImplicitTypeSyntax*>(vph->dataType)->signing.is_empty() &&
                                static_cast<const ImplicitTypeSyntax*>(vph->dataType)->dimensions.empty();
                            if (!(vph->direction.is_empty() && vph->varKeyword.is_empty() && is_empty_implicit)) {
                                if (!vph->direction.is_empty()) cur_dir = token_to_vpi_dir(vph->direction.kind);
                                cur_is_net = false;
                                dt = vph->dataType;
                            }
                        } else if (iap->header->kind == SyntaxKind::NetPortHeader) {
                            const auto* nph = static_cast<const NetPortHeaderSyntax*>(iap->header);
                            if (!nph->direction.is_empty()) cur_dir = token_to_vpi_dir(nph->direction.kind);
                            cur_is_net = true;
                            dt = nph->dataType;
                        }
                    }
                    if (dt) cur_ti = resolve_data_type(dt, scope, inst, sm);
                    std::string pname(iap->declarator->name.value_text());
                    UhdmNode* sig = emit_signal_decl(scope, inst, pname, cur_ti, cur_is_net,
                                                     iap->declarator, /*is_port=*/true, sm);
                    attach_attributes(sig, iap->attributes, scope, sm);
                    UhdmNode* port = create_port(inst, pname, cur_dir, sig, cur_ti, port_idx++, iap, sm);
                    attach_attributes(port, iap->attributes, scope, sm);
                    if (iap->declarator->initializer && iap->declarator->initializer->expr) {
                        port_defaults_[port] = {iap->declarator->initializer->expr, sm};
                    }
                    ordered_ports.push_back(port);
                    port_map[pname] = port;
                    mod_logical_ports.push_back(LogicalPort{false, port, {}});
                }
                if (!mod_logical_ports.empty())
                    logical_ports_[inst] = std::move(mod_logical_ports);
            } else if (mod->header->ports->kind == SyntaxKind::NonAnsiPortList) {
                const auto* napl = static_cast<const NonAnsiPortListSyntax*>(mod->header->ports);
                for (const auto* np : napl->ports) {
                    std::string pname;
                    const SyntaxNode* loc_np = np;
                    if (np->kind == SyntaxKind::ImplicitNonAnsiPort) {
                        const auto* inp = static_cast<const ImplicitNonAnsiPortSyntax*>(np);
                        if (inp->expr && inp->expr->kind == SyntaxKind::PortReference) {
                            pname = std::string(static_cast<const PortReferenceSyntax*>(inp->expr)->name.value_text());
                            loc_np = inp->expr;
                        }
                    } else if (np->kind == SyntaxKind::ExplicitNonAnsiPort) {
                        pname = std::string(static_cast<const ExplicitNonAnsiPortSyntax*>(np)->name.value_text());
                    }
                    if (pname.empty()) continue;
                    non_ansi_port_names.push_back(pname);
                    non_ansi_port_set.insert(pname);
                    UhdmNode* port = db_.create(UhdmObjectType::Port);
                    port->parent = inst;
                    set_loc(port, loc_np, sm);
                    port->set_string("VpiName", pname);
                    ordered_ports.push_back(port);
                    port_map[pname] = port;
                }
            }
        }

        std::unordered_set<std::string> non_ansi_iface_ports;
        int64_t& iface_port_idx_ref = non_ansi_port_idx;

        // 4b. Body `localparam`s may reference ones declared later (`localparam A = B - 1; localparam B = P + 2;`).
        // Reorder the parameter statements so each is evaluated after the parameters its initializer names (value
        // parameters keep their relative order, which positional `#(...)` overrides depend on).
        {
            std::vector<size_t> slots;
            std::unordered_map<std::string, size_t> decl_of; // localparam name -> index into slots
            auto is_lp = [](const MemberSyntax* m) {
                if (m->kind != SyntaxKind::ParameterDeclarationStatement) return false;
                const auto* p = static_cast<const ParameterDeclarationStatementSyntax*>(m);
                return p->parameter && p->parameter->kind == SyntaxKind::ParameterDeclaration;
            };
            std::vector<bool> local;
            for (size_t i = 0; i < flat_members.size(); ++i)
                if (is_lp(flat_members[i])) {
                    const auto* pd = static_cast<const ParameterDeclarationSyntax*>(
                        static_cast<const ParameterDeclarationStatementSyntax*>(flat_members[i])->parameter);
                    for (const auto* d : pd->declarators) decl_of.emplace(std::string(d->name.value_text()), slots.size());
                    local.push_back(pd->keyword.kind == TokenKind::LocalParamKeyword);
                    slots.push_back(i);
                }
            if (slots.size() > 1) {
                std::vector<std::vector<size_t>> deps(slots.size());
                bool fwd = false;
                for (size_t k = 0; k < slots.size(); ++k) {
                    const std::string txt = SyntaxPrinter::print_node(*flat_members[slots[k]]);
                    for (size_t p = 0; p < txt.size();) {
                        if (std::isalpha(static_cast<unsigned char>(txt[p])) || txt[p] == '_') {
                            size_t q = p;
                            while (q < txt.size() && (std::isalnum(static_cast<unsigned char>(txt[q])) || txt[q] == '_' || txt[q] == '$')) ++q;
                            if (auto it = decl_of.find(txt.substr(p, q - p)); it != decl_of.end() && it->second != k && (local[k] || local[it->second])) {
                                deps[k].push_back(it->second);
                                if (it->second > k) fwd = true;
                            }
                            p = q;
                        } else if (txt[p] == '\'' || std::isdigit(static_cast<unsigned char>(txt[p]))) {
                            ++p;
                            while (p < txt.size() && (std::isalnum(static_cast<unsigned char>(txt[p])) || txt[p] == '_')) ++p;
                        } else ++p;
                    }
                }
                if (fwd) {
                    std::vector<int> state(slots.size(), 0);
                    std::vector<size_t> order;
                    std::function<void(size_t)> visit = [&](size_t k) {
                        if (state[k]) return;
                        state[k] = 1;
                        for (size_t d : deps[k]) visit(d);
                        state[k] = 2;
                        order.push_back(k);
                    };
                    for (size_t k = 0; k < slots.size(); ++k) visit(k);
                    std::vector<const MemberSyntax*> reordered;
                    for (size_t k : order) reordered.push_back(flat_members[slots[k]]);
                    for (size_t k = 0; k < slots.size(); ++k) flat_members[slots[k]] = reordered[k];
                }
            }
        }

        // 5. Pass 2 on body members in source order: body parameters/localparams, port declarations, nets, variables, functions/tasks
        bool has_task_funcs = false;
        for (const auto* m : flat_members) {
            switch (m->kind) {
                case SyntaxKind::HierarchyInstantiation: {
                    auto* hi = static_cast<InterfaceDecl>(m);
                    if (type_sources.contains(hi) && scope.early_interfaces.insert(hi).second)
                        elaborate_instantiation(hi, scope, inst, sm, depth);
                    break;
                }
                case SyntaxKind::TypedefDeclaration: {
                    auto* td = static_cast<const TypedefDeclarationSyntax*>(m);
                    if (delayed_aliases.contains(std::string(td->name.value_text())))
                        register_alias(td);
                    break;
                }
                case SyntaxKind::ParameterDeclarationStatement: {
                    const auto* pds = static_cast<const ParameterDeclarationStatementSyntax*>(m);
                    if (pds->parameter && pds->parameter->kind == SyntaxKind::ParameterDeclaration) {
                        const auto* pd = static_cast<const ParameterDeclarationSyntax*>(pds->parameter);
                        bool is_local = (pd->keyword.kind == TokenKind::LocalParamKeyword);
                        auto explicit_info = resolve_explicit_param_type(pd->type, scope);
                        std::optional<std::pair<uint32_t, bool>> explicit_ws;
                        if (explicit_info) explicit_ws = {explicit_info->width, explicit_info->is_signed};
                        for (const auto* decl : pd->declarators) {
                            std::string pname(decl->name.value_text());
                            if (explicit_info && explicit_info->packed_dims.size() >= 2)
                                scope.param_packed_dims[pname] = explicit_info->packed_dims;
                            int64_t val = 0;
                            std::optional<ConstBits> wide_val;
                            bool overridden = false;
                            bool skip_emit = false;
                            if (real_param_decl(pd, decl, pname, is_local, param_pos, real_named_ov, real_ordered_ov, (!is_local && named_overrides.count(pname)) ? std::optional<int64_t>(named_overrides.at(pname)) : (!is_local && param_pos < ordered_overrides.size()) ? std::optional<int64_t>(ordered_overrides[param_pos]) : std::nullopt, scope, inst, sm)) continue;
                            if (!is_local) {
                                if (auto sit = named_str_overrides.find(pname); sit != named_str_overrides.end()) {
                                    scope.string_params[pname] = sit->second;
                                    overridden = true;
                                    skip_emit = true;
                                } else if (auto bit = named_bits_overrides.find(pname); bit != named_bits_overrides.end()) {
                                    ConstBits cb = coerce_param_bits(nullptr, bit->second, explicit_ws);
                                    wide_val = cb;
                                    val = cb.to_i64();
                                    overridden = true;
                                } else if (auto it = named_overrides.find(pname); it != named_overrides.end()) {
                                    val = it->second;
                                    if (explicit_ws) wide_val = ConstBits::from_i64(val, explicit_ws->first, explicit_ws->second);
                                    overridden = true;
                                } else if (param_pos < ordered_str_overrides.size() && ordered_str_overrides[param_pos]) {
                                    scope.string_params[pname] = *ordered_str_overrides[param_pos];
                                    overridden = true;
                                    skip_emit = true;
                                } else if (param_pos < ordered_bits_overrides.size() && ordered_bits_overrides[param_pos]) {
                                    ConstBits cb = coerce_param_bits(nullptr, *ordered_bits_overrides[param_pos], explicit_ws);
                                    wide_val = cb;
                                    val = cb.to_i64();
                                    overridden = true;
                                } else if (param_pos < ordered_overrides.size()) {
                                    val = ordered_overrides[param_pos];
                                    if (explicit_ws) wide_val = ConstBits::from_i64(val, explicit_ws->first, explicit_ws->second);
                                    overridden = true;
                                }
                                ++param_pos;
                            }
                            if (skip_emit) continue;
                            if (!overridden) {
                                if (auto carr = eval_const_array_param(pd, decl, scope)) {
                                    scope.const_arrays[pname] = std::move(*carr);
                                    continue;
                                }
                            }
                            if (!overridden && decl->initializer && decl->initializer->expr) {
                                if (auto sv = eval_const_string(decl->initializer->expr, scope)) {
                                    scope.string_params[pname] = *sv;
                                    continue;
                                } else if (pd->type && pd->type->kind == SyntaxKind::StringType &&
                                           decl->initializer->expr->kind == SyntaxKind::InvocationExpression) {
                                    auto* bad = db_.create(UhdmObjectType::UnsupportedExpr);
                                    bad->parent = inst;
                                    set_loc(bad, decl, sm);
                                    add_error("VFE_UNSUPPORTED_STRING_PARAMETER " + bad->file + ":" +
                                              std::to_string(bad->line_no) + " cannot evaluate " + pname);
                                    continue;
                                } else if (auto st = eval_const_struct_param(pd->type, decl->initializer->expr, scope)) {
                                    emit_parameter(scope, inst, pd->type, decl, pname, st->first.to_i64(),
                                                   is_local, overridden, sm, &st->first);
                                    for (const auto& [fname, fb] : st->second) {
                                        std::string fk = pname + "." + fname;
                                        scope.params[fk] = fb.to_i64();
                                        scope.wide_params[fk] = fb;
                                    }
                                    continue;
                                } else if (auto bv = eval_const_bits(decl->initializer->expr, scope, nullptr, 0)) {
                                    ConstBits cb = coerce_param_bits(decl->initializer->expr, *bv, explicit_ws);
                                    wide_val = cb;
                                    val = cb.to_i64();
                                } else if (auto ev = eval_const(decl->initializer->expr, scope)) {
                                    val = *ev;
                                    if (explicit_ws) wide_val = ConstBits::from_i64(val, explicit_ws->first, explicit_ws->second);
                                }
                            } else if (!overridden && explicit_ws) {
                                wide_val = ConstBits::from_i64(val, explicit_ws->first, explicit_ws->second);
                            }
                            emit_parameter(scope, inst, pd->type, decl, pname, val, is_local, overridden, sm,
                                           wide_val ? &*wide_val : nullptr);
                        }
                    } else if (pds->parameter && pds->parameter->kind == SyntaxKind::TypeParameterDeclaration) {
                        const auto* tpd = static_cast<const TypeParameterDeclarationSyntax*>(pds->parameter);
                        bool is_local = (tpd->keyword.kind == TokenKind::LocalParamKeyword);
                        for (const auto* decl : tpd->declarators) {
                            std::string pname(decl->name.value_text());
                            TypeInfo ti;
                            bool overridden = false;
                            if (!is_local) {
                                if (auto it = named_type_overrides.find(pname); it != named_type_overrides.end()) {
                                    ti = it->second;
                                    overridden = true;
                                } else if (param_pos < ordered_type_overrides.size() && ordered_type_overrides[param_pos]) {
                                    ti = *ordered_type_overrides[param_pos];
                                    overridden = true;
                                }
                                ++param_pos;
                            }
                            if (!overridden && decl->assignment && decl->assignment->type) {
                                const auto* dt = decl->assignment->type;
                                const auto* name = dt->kind == SyntaxKind::NamedType
                                    ? static_cast<const NamedTypeSyntax*>(dt)->name : nullptr;
                                const auto* path = name && name->kind == SyntaxKind::ScopedName
                                    ? static_cast<const ScopedNameSyntax*>(name) : nullptr;
                                if (path && path->separator.kind == TokenKind::Dot) {
                                    // Resolve the actual with its parameter overrides before
                                    // declaring any variables that consume its member type.
                                    const NameSyntax* root = path->left;
                                    while (root && root->kind == SyntaxKind::ScopedName)
                                        root = static_cast<const ScopedNameSyntax*>(root)->left;
                                    const std::string base = root && root->kind == SyntaxKind::IdentifierSelectName
                                        ? std::string(static_cast<const IdentifierSelectNameSyntax*>(root)->identifier.value_text())
                                        : extract_name_text(root);
                                    for (auto* member : mod->members) {
                                        if (member->kind != SyntaxKind::HierarchyInstantiation) continue;
                                        auto* hi = static_cast<const HierarchyInstantiationSyntax*>(member);
                                        if (!interfaces_.contains(std::string(hi->type.value_text()))) continue;
                                        for (auto* actual : hi->instances) {
                                            if (!actual->decl || actual->decl->name.value_text() != base) continue;
                                            if (scope.early_interfaces.insert(hi).second)
                                                elaborate_instantiation(hi, scope, inst, sm, depth);
                                        }
                                    }
                                    std::vector<std::string> parts;
                                    if (!collect_dotted_parts_eval(path->left, scope, parts)) parts.clear();
                                    else parts.push_back(extract_name_text(path->right));
                                    if (path->right->kind == SyntaxKind::IdentifierSelectName && !parts.empty())
                                        parts.back() = std::string(static_cast<const IdentifierSelectNameSyntax*>(path->right)->identifier.value_text());
                                    const auto* bound = parts.size() >= 2 ? scope.lookup_typedef(join_dotted(parts)) : nullptr;
                                    if (!bound) {
                                        auto* loc = db_.create(UhdmObjectType::UnsupportedExpr);
                                        set_loc(loc, dt, sm);
                                        add_error("VFE_INTERFACE_TYPE " + loc->file + ":" + std::to_string(loc->line_no) +
                                                  " cannot resolve " + SyntaxPrinter::print_node(*dt, sm));
                                        continue;
                                    }
                                    ti = *bound;
                                    if (path->right->kind == SyntaxKind::IdentifierSelectName)
                                        ti = resolve_data_type(dt, scope, inst, sm);
                                } else ti = resolve_data_type(dt, scope, inst, sm);
                            }
                            emit_type_parameter(scope, inst, decl, pname, ti, is_local, sm);
                        }
                    }
                    break;
                }
                case SyntaxKind::PortDeclaration: {
                    const auto* pd = static_cast<const PortDeclarationSyntax*>(m);
                    if (pd->header && pd->header->kind == SyntaxKind::InterfacePortHeader) {
                        const auto* iph = static_cast<const InterfacePortHeaderSyntax*>(pd->header);
                        std::string iface_name(iph->nameOrKeyword.value_text());
                        std::optional<std::string> modport_name;
                        if (iph->modport) modport_name = std::string(iph->modport->member.value_text());
                        if (auto iit = interfaces_.find(iface_name); iit != interfaces_.end()) {
                            for (const auto* decl : pd->declarators) {
                                std::string pname(decl->name.value_text());
                                const auto* pov = (iface_param_overrides && iface_param_overrides->count(pname))
                                    ? &iface_param_overrides->at(pname) : nullptr;
                                auto info = elaborate_interface_ansi_port(
                                    iface_name, iit->second, modport_name, pname,
                                    decl->dimensions, pd, scope, inst, iface_port_idx_ref, sm, pov);
                                iface_ports_[inst][pname] = std::move(info);
                                non_ansi_iface_ports.insert(pname);
                            }
                            break;
                        }
                    }
                    int64_t dir = UhdmVpi::VpiInput;
                    bool is_net = true;
                    const DataTypeSyntax* dt = nullptr;
                    if (pd->header->kind == SyntaxKind::VariablePortHeader) {
                        const auto* vph = static_cast<const VariablePortHeaderSyntax*>(pd->header);
                        dir = token_to_vpi_dir(vph->direction.kind);
                        is_net = (vph->varKeyword.is_empty() && vph->dataType &&
                                  vph->dataType->kind == SyntaxKind::ImplicitType);
                        dt = vph->dataType;
                    } else if (pd->header->kind == SyntaxKind::NetPortHeader) {
                        const auto* nph = static_cast<const NetPortHeaderSyntax*>(pd->header);
                        dir = token_to_vpi_dir(nph->direction.kind);
                        is_net = true;
                        dt = nph->dataType;
                    }
                    TypeInfo ti = resolve_data_type(dt, scope, inst, sm);
                    for (const auto* decl : pd->declarators) {
                        std::string pname(decl->name.value_text());
                        UhdmNode* sig = emit_signal_decl(scope, inst, pname, ti, is_net, decl, true, sm);
                        attach_attributes(sig, pd->attributes, scope, sm);
                        if (auto it = port_map.find(pname); it != port_map.end()) {
                            UhdmNode* port = it->second;
                            port->set_int("VpiDirection", dir);
                            port->set_int("VpiSize", ti.width);
                            UhdmNode* low = make_ref_obj(pname, sig, port);
                            port->set_ref("Low_conn", low);
                            attach_attributes(port, pd->attributes, scope, sm);
                        }
                    }
                    break;
                }
                case SyntaxKind::NetDeclaration: {
                    const auto* nd = static_cast<const NetDeclarationSyntax*>(m);
                    TypeInfo ti = resolve_data_type(nd->type, scope, inst, sm);
                    for (const auto* decl : nd->declarators) {
                        std::string name(decl->name.value_text());
                        UhdmNode* net = emit_signal_decl(scope, inst, name, ti, /*is_net=*/true, decl, false, sm);
                        attach_attributes(net, nd->attributes, scope, sm);
                        attach_driver_delay(net, nd->delay, scope, sm);
                        if (decl->initializer && decl->initializer->expr) {
                            pending_net_inits_.push_back({inst, net, name, decl->initializer->expr, sm});
                        }
                    }
                    break;
                }
                case SyntaxKind::DataDeclaration: {
                    const auto* dd = static_cast<const DataDeclarationSyntax*>(m);
                    if (!non_ansi_port_set.empty()) {
                        if (auto iface_name = extract_iface_from_data_type(dd->type)) {
                            if (auto iit = interfaces_.find(*iface_name); iit != interfaces_.end()) {
                                bool any_port = false;
                                for (const auto* decl : dd->declarators) {
                                    if (non_ansi_port_set.contains(std::string(decl->name.value_text()))) {
                                        any_port = true;
                                        break;
                                    }
                                }
                                if (any_port) {
                                    for (const auto* decl : dd->declarators) {
                                        std::string pname(decl->name.value_text());
                                        if (non_ansi_port_set.contains(pname)) {
                                            const auto* pov = (iface_param_overrides && iface_param_overrides->count(pname))
                                                ? &iface_param_overrides->at(pname) : nullptr;
                                            auto info = elaborate_interface_ansi_port(
                                                *iface_name, iit->second, std::nullopt, pname,
                                                decl->dimensions, dd, scope, inst, iface_port_idx_ref, sm, pov);
                                            iface_ports_[inst][pname] = std::move(info);
                                            non_ansi_iface_ports.insert(pname);
                                        }
                                    }
                                    break;
                                }
                            }
                        }
                    }
                    TypeInfo ti = resolve_data_type(dd->type, scope, inst, sm);
                    for (const auto* decl : dd->declarators) {
                        std::string name(decl->name.value_text());
                        UhdmNode* v = emit_signal_decl(scope, inst, name, ti, /*is_net=*/false, decl, false, sm);
                        record_draw_target(v,dd,decl,ti);
                        attach_attributes(v, dd->attributes, scope, sm);
                    }
                    break;
                }
                case SyntaxKind::FunctionDeclaration:
                case SyntaxKind::TaskDeclaration: {
                    const auto* fd = static_cast<const FunctionDeclarationSyntax*>(m);
                    std::string fname = extract_name_text(fd->prototype->name);
                    bool is_task = (m->kind == SyntaxKind::TaskDeclaration);
                    UhdmNode* tf = db_.create(is_task ? UhdmObjectType::Task : UhdmObjectType::Function);
                    tf->parent = inst;
                    set_loc(tf, fd, sm);
                    tf->set_string("VpiName", fname);
                    tf->set_string("VpiFullName", hier_path + "." + fname);
                    inst->add_list_ref("Task_funcs", tf);
                    scope.functions[fname] = tf;
                    has_task_funcs = true;
                    break;
                }
                default:
                    break;
            }
        }

        if (!non_ansi_port_names.empty()) {
            std::vector<LogicalPort> na_lports;
            int64_t sidx = 0;
            for (const auto& pname : non_ansi_port_names) {
                if (non_ansi_iface_ports.contains(pname)) {
                    na_lports.push_back(LogicalPort{true, nullptr, pname});
                } else if (auto it = port_map.find(pname); it != port_map.end()) {
                    UhdmNode* port = it->second;
                    port->set_int("VpiPortIndex", sidx++);
                    inst->add_list_ref("Ports", port);
                    na_lports.push_back(LogicalPort{false, port, {}});
                }
            }
            if (!na_lports.empty())
                logical_ports_[inst] = std::move(na_lports);
        }

        if (has_task_funcs) {
            UhdmNode* attr = db_.create(UhdmObjectType::Attribute);
            attr->parent = inst;
            attr->set_string("VpiName", "velosim frontend argument slots v4");
            inst->add_list_ref("Attributes", attr);
        }

        // 6. Pass 3 on body members: processes, continuous assigns, net initializers,
        //    function bodies, generates, and sub-module instantiations
        elaborate_scope_behavior(mod->members, scope, inst, sm, depth);

        // Emit any pending net declaration initializers as cont_assign
        for (const auto& pni : pending_net_inits_) {
            if (pni.scope_node != inst) continue;
            UhdmNode* ca = db_.create(UhdmObjectType::ContAssign);
            ca->parent = inst;
            ca->set_bool("VpiNetDeclAssign", true);
            set_loc(ca, pni.rhs_expr, pni.sm);
            UhdmNode* lhs = make_ref_obj(pni.name, pni.net_node, ca);
            UhdmNode* rhs = lower_expr(pni.rhs_expr, scope, ca, pni.sm);
            ca->set_ref("Lhs", lhs);
            ca->set_ref("Rhs", rhs);
            inst->add_list_ref("Cont_assigns", ca);
        }
        std::erase_if(pending_net_inits_, [&](const PendingNetInit& p) { return p.scope_node == inst; });

        // Apply IEEE 1800 bind directives targeting this module definition or instance path.
        for (const auto& be : bind_entries_) {
            if ((be.target_module == def_name || be.raw_target == hier_path) && be.instantiation) {
                const text::SourceManager* bsm = be.sm ? be.sm : sm;
                std::unordered_set<std::string> empty;
                predeclare_implicit_port_nets_hi(be.instantiation, scope, inst, bsm, empty);
                elaborate_instantiation(be.instantiation, scope, inst, bsm, depth + 1);
            }
        }
        attach_attributes(inst, mod->attributes, scope, sm);

        if (mod->kind == SyntaxKind::InterfaceDeclaration) {
            std::unordered_map<std::string, std::pair<int64_t, std::optional<ConstBits>>> iparams;
            for (const auto& [k, v] : scope.params) {
                std::optional<ConstBits> wb;
                if (auto wit = scope.wide_params.find(k); wit != scope.wide_params.end()) wb = wit->second;
                iparams[k] = {v, wb};
            }
            if (caller_scope) {
                // Nested interfaces finish before their parent. Resolve
                // dependent aliases against completed children and local
                // constants, never against a sibling's default parameters.
                const std::string prefix = inst_name + ".";
                for (const auto* member : flat_members) {
                    if (member->kind != SyntaxKind::TypedefDeclaration) continue;
                    const auto* td = static_cast<const TypedefDeclarationSyntax*>(member);
                    auto ti = resolve_data_type(td->type, scope, inst, sm);
                    for (const auto* dim : td->dimensions) ti.typedef_udims.push_back(dim);
                    const std::string key(td->name.value_text());
                    scope.typedefs[key] = ti;
                    caller_scope->typedefs[prefix + key] = ti;
                }
                for (const auto& [key, type] : scope.typedefs)
                    if (key.find('.') != std::string::npos) caller_scope->typedefs[prefix + key] = type;
                for (const auto& [key, value] : iparams) {
                    caller_scope->params[prefix + key] = value.first;
                    if (value.second) caller_scope->wide_params[prefix + key] = *value.second;
                }
                caller_scope->iface_inst_params[inst_name] = iparams;
                caller_scope->iface_inst_types[inst_name] = std::string(mod->header ? mod->header->name.value_text() : std::string_view{});
            }
            iface_inst_params_by_hier_[hier_path] = std::move(iparams);
        }

        current_module_ = prev_mod;
        return inst;
    }

    bool is_known_in_scope(const std::string& name, const ScopeContext& scope) const {
        return scope.lookup_decl(name) != nullptr ||
               scope.lookup_param(name).has_value() ||
               scope.lookup_wide_param(name).has_value() ||
               scope.lookup_const_array(name) != nullptr ||
               scope.lookup_enum(name) != nullptr ||
               scope.lookup_func_decl(name) != nullptr ||
               scope.lookup_typedef(name) != nullptr ||
               scope.lookup_string_param(name).has_value() ||
               scope.lookup_iface_array(name).has_value() ||
               interfaces_.contains(name);
    }

    // Net has no dedicated Delay slot. Keep its control in Exprs so
    // a separate continuous driver's delay survives packed reload too.
    void attach_driver_delay(UhdmNode* owner, const TimingControlSyntax* delay,
                             ScopeContext& scope, const text::SourceManager* sm) {
        if (!delay) return;
        auto* control = db_.create(UhdmObjectType::DelayControl);
        control->parent = owner;
        set_loc(control, delay, sm);
        if (owner->object_type() != UhdmObjectType::ContAssign &&
            owner->object_type() != UhdmObjectType::LogicNet) {
            add_error("VFE_UNSUPPORTED_NET_DELAY " + control->file + ":" +
                      std::to_string(control->line_no) + " requires a packed logic net");
            return;
        }
        // Exclude leading trivia on the hash token from the delay literal.
        auto text = SyntaxPrinter::print_node(*delay, sm);
        if (auto first = text.find_first_not_of(" \t\r\n"); first != std::string::npos)
            text.erase(0, first);
        control->set_string("VpiDelay", text);
        if (delay->kind == SyntaxKind::DelayControl) {
            auto* value = static_cast<const DelaySyntax*>(delay)->delayValue;
            if (value) control->set_ref("Delay", lower_expr(value, scope, control, sm));
        }
        if (owner->object_type() == UhdmObjectType::ContAssign) owner->set_ref("Delay", control);
        else owner->add_list_ref("Exprs", control);
    }

    void ensure_implicit_net_expr(const ExpressionSyntax* expr, ScopeContext& scope,
                                  UhdmNode* scope_node, const text::SourceManager* sm) {
        if (expr && expr->kind == SyntaxKind::IdentifierName) {
            std::string nm(static_cast<const IdentifierNameSyntax*>(expr)->identifier.value_text());
            bool is_child_mod = false;
            if (scope_node) {
                for (auto* child : scope_node->many(UhdmVpi::VpiModule)) {
                    if (child && child->name() == nm) { is_child_mod = true; break; }
                }
            }
            // An interface instance of an enclosing scope (`intf my_intf (); for (...) begin m u(my_intf); end`)
            // is not an undeclared identifier: do not shadow it with an implicit net.
            if (!is_child_mod && (scope.lookup_iface_inst_type(nm) || scope.lookup_iface_array(nm))) is_child_mod = true;
            // ... nor an interface port of the enclosing module (`module l0(bus_if bus); l1 u (bus);`)
            if (!is_child_mod && current_module_) {
                if (auto ip = iface_ports_.find(current_module_); ip != iface_ports_.end() && ip->second.count(nm)) is_child_mod = true;
            }
            if (!nm.empty() && !is_child_mod && !is_known_in_scope(nm, scope)) {
                TypeInfo ti = resolve_data_type(nullptr, scope, scope_node, sm);
                UhdmNode* net = emit_signal_decl(scope, scope_node, nm, ti, /*is_net=*/true, nullptr, false, sm);
                set_loc(net, expr, sm);
            }
        }
    }

    static void collect_hier_inst_names(SyntaxList<MemberSyntax> members, std::unordered_set<std::string>& out) {
        for (const auto* m : members) {
            if (!m) continue;
            if (m->kind == SyntaxKind::GenerateRegion) {
                collect_hier_inst_names(static_cast<const GenerateRegionSyntax*>(m)->members, out);
            } else if (m->kind == SyntaxKind::HierarchyInstantiation) {
                for (const auto* inst_syn : static_cast<const HierarchyInstantiationSyntax*>(m)->instances) {
                    if (inst_syn && inst_syn->decl)
                        out.insert(std::string(inst_syn->decl->name.value_text()));
                }
            }
        }
    }

    void predeclare_implicit_port_nets_hi(const HierarchyInstantiationSyntax* hi, ScopeContext& scope,
                                          UhdmNode* scope_node, const text::SourceManager* sm,
                                          const std::unordered_set<std::string>& inst_names) {
        for (const auto* inst_syn : hi->instances) {
            if (!inst_syn) continue;
            for (const auto* conn : inst_syn->connections) {
                const ExpressionSyntax* port_expr = nullptr;
                if (conn->kind == SyntaxKind::NamedPortConnection) {
                    port_expr = unwrap_prop_expr(static_cast<const NamedPortConnectionSyntax*>(conn)->expr);
                } else if (conn->kind == SyntaxKind::OrderedPortConnection) {
                    port_expr = unwrap_prop_expr(static_cast<const OrderedPortConnectionSyntax*>(conn)->expr);
                }
                if (port_expr && port_expr->kind == SyntaxKind::IdentifierName) {
                    std::string nm(static_cast<const IdentifierNameSyntax*>(port_expr)->identifier.value_text());
                    if (inst_names.contains(nm)) continue;
                }
                ensure_implicit_net_expr(port_expr, scope, scope_node, sm);
            }
        }
    }

    void predeclare_implicit_port_nets_inner(SyntaxList<MemberSyntax> members, ScopeContext& scope,
                                             UhdmNode* scope_node, const text::SourceManager* sm,
                                             const std::unordered_set<std::string>& inst_names) {
        for (const auto* m : members) {
            if (!m) continue;
            if (m->kind == SyntaxKind::GenerateRegion) {
                predeclare_implicit_port_nets_inner(
                    static_cast<const GenerateRegionSyntax*>(m)->members, scope, scope_node, sm, inst_names);
            } else if (m->kind == SyntaxKind::HierarchyInstantiation) {
                predeclare_implicit_port_nets_hi(
                    static_cast<const HierarchyInstantiationSyntax*>(m), scope, scope_node, sm, inst_names);
            }
        }
    }

    void predeclare_implicit_port_nets(SyntaxList<MemberSyntax> members, ScopeContext& scope,
                                       UhdmNode* scope_node, const text::SourceManager* sm) {
        std::unordered_set<std::string> inst_names;
        collect_hier_inst_names(members, inst_names);
        predeclare_implicit_port_nets_inner(members, scope, scope_node, sm, inst_names);
    }

    void elaborate_scope_behavior(SyntaxList<MemberSyntax> members, ScopeContext& scope,
                                  UhdmNode* scope_node, const text::SourceManager* sm, int32_t depth) {
        predeclare_implicit_port_nets(members, scope, scope_node, sm);
        // defparams naming a direct child instance (`inst.P`); deeper paths are not supported
        for (const auto* m : members) {
            if (!m || m->kind != SyntaxKind::DefParam) continue;
            const auto* dp = static_cast<const DefParamSyntax*>(m);
            for (const auto* as : dp->assignments) {
                if (!as || !as->name || !as->setter || !as->setter->expr) continue;
                const std::string full = SyntaxPrinter::print_node(*as->name);
                std::string path;
                for (char c : full) if (!std::isspace(static_cast<unsigned char>(c))) path += c;
                const auto dot = path.rfind('.');
                if (dot == std::string::npos || path.find('.') != dot) continue;
                scope.defparams[path.substr(0, dot)].emplace_back(path.substr(dot + 1), as->setter->expr);
            }
        }
        for (const auto* m : members) {
            if (!m || m->kind != SyntaxKind::LetDeclaration) continue;
            const auto* ld = static_cast<const LetDeclarationSyntax*>(m);
            std::string name(ld->identifier.value_text());
            if (!name.empty() && current_module_) mod_let_decls_[current_module_][name] = ld;
        }
        for (const auto* m : members) {
            if (!m || m->kind != SyntaxKind::SequenceDeclaration) continue;
            const auto* sd = static_cast<const SequenceDeclarationSyntax*>(m);
            std::string name(sd->name.value_text());
            if (name.empty()) continue;
            if (current_module_) mod_seq_decls_[current_module_][name] = sd;
            if (sd->portList != nullptr) continue;
            UhdmNode* sdecl = db_.create(UhdmObjectType::SequenceDecl);
            sdecl->parent = scope_node;
            set_loc(sdecl, sd, sm);
            sdecl->set_string("VpiName", name);
            sdecl->set_string("VpiFullName", name);
            attach_attributes(sdecl, sd->attributes, scope, sm);
            if (sd->seqExpr)
                sdecl->set_ref("Sequence_expr_multiclock_group", lower_property_expr(sd->seqExpr, scope, sdecl, sm));
            scope_node->add_list_ref("Sequence_decls", sdecl);
            scope.decls[name] = sdecl;
        }
        for (const auto* m : members) {
            if (!m || m->kind != SyntaxKind::PropertyDeclaration) continue;
            const auto* pd = static_cast<const PropertyDeclarationSyntax*>(m);
            std::string name(pd->name.value_text());
            if (name.empty()) continue;
            if (current_module_) mod_prop_decls_[current_module_][name] = pd;
            if (pd->portList != nullptr) continue;
            UhdmNode* pdecl = db_.create(UhdmObjectType::PropertyDecl);
            pdecl->parent = scope_node;
            set_loc(pdecl, pd, sm);
            pdecl->set_string("VpiName", name);
            pdecl->set_string("VpiFullName", name);
            attach_attributes(pdecl, pd->attributes, scope, sm);
            if (pd->propertySpec)
                pdecl->set_ref("Property_spec", lower_property_spec(pd->propertySpec, scope, pdecl, sm));
            scope_node->add_list_ref("Property_decls", pdecl);
            scope.decls[name] = pdecl;
        }
        for (const auto* m : members) {
            if (!m) continue;
            switch (m->kind) {
                case SyntaxKind::CheckerDeclaration: {
                    std::string cname(static_cast<const CheckerDeclarationSyntax*>(m)->name.value_text());
                    if (!cname.empty()) scope.checkers.insert(std::move(cname));
                    break;
                }
                case SyntaxKind::SpecifyBlock: {
                    const auto* sb = static_cast<const SpecifyBlockSyntax*>(m);
                    for (const auto* item : sb->items) {
                        if (!item || item->kind != SyntaxKind::SystemTimingCheck) continue;
                        const auto* stc = static_cast<const SystemTimingCheckSyntax*>(item);
                        std::string_view tc_name = stc->name.value_text();
                        if (tc_name != "$setuphold" && tc_name != "$recrem") continue;
                        size_t ai = 0;
                        for (const auto* arg : stc->args) {
                            if (ai >= 7 && ai <= 8 && arg && arg->kind == SyntaxKind::ExpressionTimingCheckArg) {
                                const auto* ea = static_cast<const ExpressionTimingCheckArgSyntax*>(arg);
                                if (ea->expr && ea->expr->kind == SyntaxKind::IdentifierName)
                                    ensure_implicit_net_expr(ea->expr, scope, scope_node, sm);
                            }
                            ++ai;
                        }
                    }
                    break;
                }
                case SyntaxKind::ContinuousAssign: {
                    const auto* ca_syn = static_cast<const ContinuousAssignSyntax*>(m);
                    for (const auto* expr : ca_syn->assignments) {
                        if (expr->kind == SyntaxKind::AssignmentExpression) {
                            const auto* bin = static_cast<const BinaryExpressionSyntax*>(expr);
                            ensure_implicit_net_expr(bin->left, scope, scope_node, sm);
                            UhdmNode* ca = db_.create(UhdmObjectType::ContAssign);
                            ca->parent = scope_node;
                            set_loc(ca, ca_syn, sm);
                            attach_driver_delay(ca, ca_syn->delay, scope, sm);
                            UhdmNode* lhs = lower_expr(bin->left, scope, ca, sm);
                            UhdmNode* rhs = lower_expr(bin->right, scope, ca, sm);
                            ca->set_ref("Lhs", lhs);
                            ca->set_ref("Rhs", rhs);
                            scope_node->add_list_ref("Cont_assigns", ca);
                        }
                    }
                    break;
                }
                case SyntaxKind::NetAlias: {
                    // IEEE 1800 §10.11: `alias a = b = c;` -- lowered as ContAssign pairs tagged VpiValue="alias"
                    // (the back end makes the nets share storage).
                    const auto* na = static_cast<const NetAliasSyntax*>(m);
                    const ExpressionSyntax* first = nullptr;
                    for (const auto* e : na->nets) {
                        if (!first) { first = e; continue; }
                        UhdmNode* ca = db_.create(UhdmObjectType::ContAssign);
                        ca->parent = scope_node;
                        set_loc(ca, na, sm);
                        ca->set_string("VpiValue", "alias");
                        ca->set_ref("Lhs", lower_expr(first, scope, ca, sm));
                        ca->set_ref("Rhs", lower_expr(e, scope, ca, sm));
                        scope_node->add_list_ref("Cont_assigns", ca);
                    }
                    break;
                }
                case SyntaxKind::ConcurrentAssertionMember: {
                    const auto* cam = static_cast<const ConcurrentAssertionMemberSyntax*>(m);
                    if (cam->statement) {
                        UhdmNode* anode = lower_concurrent_assertion(
                            cam->statement, &cam->attributes, cam, scope, scope_node, sm);
                        scope_node->add_list_ref("Assertions", anode);
                    }
                    break;
                }
                case SyntaxKind::ClockingDeclaration: {
                    const auto* cd = static_cast<const ClockingDeclarationSyntax*>(m);
                    if (cd->event &&
                        (cd->globalOrDefault.kind == TokenKind::DefaultKeyword ||
                         (cd->globalOrDefault.kind == TokenKind::GlobalKeyword && !scope.default_clocking_event))) {
                        scope.default_clocking_event = cd->event;
                    }
                    break;
                }
                case SyntaxKind::TimeUnitsDeclaration: {
                    const auto* tu = static_cast<const TimeUnitsDeclarationSyntax*>(m);
                    // Decode a time literal such as "1ns"/"100ps" to a power of ten in seconds.
                    auto decode = [](std::string_view raw) -> int {
                        size_t i = 0;
                        while (i < raw.size() && (std::isdigit(static_cast<unsigned char>(raw[i])) || raw[i] == '.' || raw[i] == '_')) ++i;
                        const std::string mag(raw.substr(0, i));
                        const std::string_view u = raw.substr(i);
                        int e = u == "s" ? 0 : u == "ms" ? -3 : u == "us" ? -6 : u == "ns" ? -9 : u == "ps" ? -12 : u == "fs" ? -15 : 0;
                        const double v = mag.empty() ? 1.0 : std::atof(mag.c_str());
                        if (v >= 100.0) e += 2; else if (v >= 10.0) e += 1;
                        return e;
                    };
                    const int e = decode(tu->time.raw_text);
                    if (current_module_) {
                        if (tu->keyword.kind == TokenKind::TimeUnitKeyword) current_module_->set_int("VpiTimeUnit", e);
                        else if (tu->keyword.kind == TokenKind::TimePrecisionKeyword) current_module_->set_int("VpiTimePrecision", e);
                    }
                    break;
                }
                case SyntaxKind::DefaultDisableDeclaration: {
                    const auto* dd = static_cast<const DefaultDisableDeclarationSyntax*>(m);
                    if (dd->expr) {
                        scope.default_disable_expr = dd->expr;
                    }
                    break;
                }
                case SyntaxKind::AlwaysBlock:
                case SyntaxKind::AlwaysCombBlock:
                case SyntaxKind::AlwaysFFBlock:
                case SyntaxKind::AlwaysLatchBlock:
                case SyntaxKind::InitialBlock:
                case SyntaxKind::FinalBlock: {
                    const auto* pb = static_cast<const ProceduralBlockSyntax*>(m);
                    UhdmNode* proc = nullptr;
                    if (m->kind == SyntaxKind::InitialBlock) {
                        proc = db_.create(UhdmObjectType::Initial);
                    } else if (m->kind == SyntaxKind::FinalBlock) {
                        proc = db_.create(UhdmObjectType::FinalStmt);
                    } else {
                        proc = db_.create(UhdmObjectType::Always);
                        int64_t atype = UhdmVpi::VpiAlways;
                        if (m->kind == SyntaxKind::AlwaysCombBlock) atype = UhdmVpi::VpiAlwaysComb;
                        else if (m->kind == SyntaxKind::AlwaysFFBlock) atype = UhdmVpi::VpiAlwaysFF;
                        else if (m->kind == SyntaxKind::AlwaysLatchBlock) atype = UhdmVpi::VpiAlwaysLatch;
                        proc->set_int("VpiAlwaysType", atype);
                    }
                    proc->parent = scope_node;
                    set_loc(proc, pb, sm);
                    attach_attributes(proc, pb->attributes, scope, sm);
                    if (UhdmNode* stmt = lower_stmt(pb->statement, scope, proc, sm))
                        proc->set_ref("Stmt", stmt);
                    scope_node->add_list_ref("Process", proc);
                    break;
                }
                case SyntaxKind::FunctionDeclaration:
                case SyntaxKind::TaskDeclaration: {
                    const auto* fd = static_cast<const FunctionDeclarationSyntax*>(m);
                    elaborate_function_body(fd, scope, sm);
                    break;
                }
                case SyntaxKind::TypedefDeclaration: {
                    // A dotted alias of a local interface may precede its
                    // usable binding in the declaration pass. Refresh it
                    // when source-order traversal reaches the actual.
                    const auto* td = static_cast<const TypedefDeclarationSyntax*>(m);
                    if (!td->type || td->type->kind != SyntaxKind::NamedType) break;
                    auto* name = static_cast<const NamedTypeSyntax*>(td->type)->name;
                    std::vector<std::string> path;
                    if (!collect_dotted_parts_eval(name, scope, path) || path.size() < 2) break;
                    if (const auto* type = scope.lookup_typedef(join_dotted(path))) {
                        TypeInfo ti = *type;
                        for (auto* dim : td->dimensions) ti.typedef_udims.push_back(dim);
                        scope.typedefs[std::string(td->name.value_text())] = std::move(ti);
                    }
                    break;
                }
                case SyntaxKind::HierarchyInstantiation: {
                    const auto* hi = static_cast<const HierarchyInstantiationSyntax*>(m);
                    if (!scope.early_interfaces.contains(hi))
                        elaborate_instantiation(hi, scope, scope_node, sm, depth);
                    break;
                }
                case SyntaxKind::GenerateRegion: {
                    const auto* gr = static_cast<const GenerateRegionSyntax*>(m);
                    elaborate_scope_behavior(gr->members, scope, scope_node, sm, depth);
                    break;
                }
                case SyntaxKind::GenerateBlock: {
                    const auto* gb = static_cast<const GenerateBlockSyntax*>(m);
                    elaborate_generate_block(gb, scope, scope_node, "", std::nullopt, sm, depth);
                    break;
                }
                case SyntaxKind::LoopGenerate: {
                    const auto* lg = static_cast<const LoopGenerateSyntax*>(m);
                    elaborate_loop_generate(lg, scope, scope_node, sm, depth);
                    break;
                }
                case SyntaxKind::IfGenerate: {
                    const auto* ig = static_cast<const IfGenerateSyntax*>(m);
                    elaborate_if_generate(ig, scope, scope_node, sm, depth);
                    break;
                }
                case SyntaxKind::CaseGenerate: {
                    const auto* cg = static_cast<const CaseGenerateSyntax*>(m);
                    elaborate_case_generate(cg, scope, scope_node, sm, depth);
                    break;
                }
                default:
                    break;
            }
        }
    }

    void elaborate_function_body(const FunctionDeclarationSyntax* fd, ScopeContext& parent_scope, const text::SourceManager* sm) {
        std::string fname = extract_name_text(fd->prototype->name);
        UhdmNode* tf = parent_scope.lookup_function(fname);
        if (!tf) return;

        ScopeContext fn_scope;
        fn_scope.scope_node = tf;
        // Class methods use this field for the method qualifier.
        if (tf->parent && tf->parent->object_type() != UhdmObjectType::ClassDefn &&
            fd->prototype->lifetime.kind == TokenKind::AutomaticKeyword)
            tf->set_bool("VpiAutomatic", true);
        fn_scope.parent = &parent_scope;
        fn_scope.hier_path = parent_scope.hier_path + "." + fname;

        // Return variable for functions
        // An `extern` prototype inside the class already created the return variable and formals;
        // the out-of-line definition only supplies the body (its formals bind to the existing IoDecls).
        const bool has_proto = !tf->get_field_list("Io_decls").empty() || (tf->get_field_ref("Return") != nullptr);
        if (fd->kind == SyntaxKind::FunctionDeclaration) {
            if (has_proto && tf->get_field_ref("Return")) {
                UhdmNode* ret_var = tf->get_field_ref("Return");
                fn_scope.decls[fname] = ret_var;
            } else {
                TypeInfo rti = resolve_data_type(fd->prototype->returnType, fn_scope, tf, sm);
                tf->set_int("VpiSize", rti.width);
                tf->set_bool("VpiSigned", rti.is_signed);
                UhdmNode* ret_var = create_var_node(rti, fname, tf, sm);
                set_loc(ret_var, fd->prototype, sm);
                tag_container_return(rti, ret_var, fn_scope, sm);
                tf->set_ref("Return", ret_var);
                fn_scope.decls[fname] = ret_var;
                fn_scope.decl_types[fname] = rti;
            }
        }

        // Formal parameters
        if (has_proto && !tf->get_field_list("Io_decls").empty() && fd->prototype->portList) {
            // Bind this definition's formal names to the prototype's IoDecls by position.
            const auto ios = tf->get_field_list("Io_decls");
            size_t pi = 0;
            for (const auto* pb : fd->prototype->portList->ports) {
                if (pb->kind != SyntaxKind::FunctionPort || pi >= ios.size()) continue;
                const auto* fp = static_cast<const FunctionPortSyntax*>(pb);
                std::string pname(fp->declarator->name.value_text());
                UhdmNode* io = ios[pi++];
                io->set_string("VpiName", pname);
                fn_scope.decls[pname] = io;
                fn_scope.decl_types[pname] = resolve_data_type(fp->dataType, fn_scope, tf, sm);
                if (!fp->declarator->dimensions.empty() || !fn_scope.decl_types[pname].typedef_udims.empty())
                    unpacked_formals_.insert(io);
            }
        } else if (fd->prototype->portList) {
            // IEEE 1800 §13.3/§13.5: a port with neither direction nor type inherits both from the previous port
            // (`input integer a, b, c`); a port with only a direction omitted inherits the direction.
            int64_t last_dir = UhdmVpi::VpiInput;
            const DataTypeSyntax* last_dt = nullptr;
            for (const auto* pb : fd->prototype->portList->ports) {
                if (pb->kind != SyntaxKind::FunctionPort) continue;
                const auto* fp = static_cast<const FunctionPortSyntax*>(pb);
                const bool has_dir = !fp->direction.is_empty();
                int64_t dir = has_dir ? token_to_vpi_dir(fp->direction.kind) : last_dir;
                last_dir = dir;
                bool plain_implicit = !fp->dataType;
                if (fp->dataType && fp->dataType->kind == SyntaxKind::ImplicitType) {
                    const auto* imp = static_cast<const ImplicitTypeSyntax*>(fp->dataType);
                    plain_implicit = imp->dimensions.empty() && imp->signing.is_empty();
                }
                const DataTypeSyntax* eff_dt = (!has_dir && plain_implicit && last_dt) ? last_dt : fp->dataType;
                last_dt = eff_dt;
                TypeInfo pti = resolve_data_type(eff_dt, fn_scope, tf, sm);
                std::string pname(fp->declarator->name.value_text());
                UhdmNode* io = db_.create(UhdmObjectType::IoDecl);
                io->parent = tf;
                set_loc(io, fp, sm);
                io->set_string("VpiName", pname);
                io->set_int("VpiDirection", dir);
                io->set_int("VpiSize", pti.width);
                io->set_bool("VpiSigned", pti.is_signed);
                io->set_ref("Typespec", wrap_ref_typespec(pti.typespec, io));
                const VariableDimensionSyntax* fdim0 = (fp->declarator && !fp->declarator->dimensions.empty()) ? fp->declarator->dimensions[0] : (!pti.typedef_udims.empty() ? pti.typedef_udims[0] : nullptr);
                if (fdim0) {
                    unpacked_formals_.insert(io);
                    const auto* dim0 = fdim0;
                    int64_t at = 0; std::string key;
                    if (!dim0->specifier) at = UhdmVpi::VpiDynamicArray;
                    else if (dim0->specifier->kind == SyntaxKind::QueueDimensionSpecifier) at = UhdmVpi::VpiQueueArray;
                    else if (dim0->specifier->kind == SyntaxKind::WildcardDimensionSpecifier) { at = UhdmVpi::VpiAssocArray; key = "wildcard"; }
                    else if (dim0->specifier->kind == SyntaxKind::RangeDimensionSpecifier) {
                        const auto* rds = static_cast<const RangeDimensionSpecifierSyntax*>(dim0->specifier);
                        if (rds->selector && rds->selector->kind == SyntaxKind::BitSelect) {
                            const auto* bs = static_cast<const BitSelectSyntax*>(rds->selector);
                            if (bs->expr && bs->expr->kind == SyntaxKind::StringType) { at = UhdmVpi::VpiAssocArray; key = "string"; }
                            else if (bs->expr && (bs->expr->kind == SyntaxKind::IntType || bs->expr->kind == SyntaxKind::IntegerType ||
                                                  bs->expr->kind == SyntaxKind::LongIntType || bs->expr->kind == SyntaxKind::ShortIntType ||
                                                  bs->expr->kind == SyntaxKind::ByteType)) { at = UhdmVpi::VpiAssocArray; key = "int"; }
                        }
                    }
                    if (at) {
                        UhdmNode* ats = db_.create(UhdmObjectType::ArrayTypespec);
                        ats->set_int("VpiArrayType", at);
                        if (!key.empty()) ats->set_string("VpiName", "assoc_" + key);
                        if (pti.typespec) ats->set_ref("Elem_typespec", wrap_ref_typespec(pti.typespec, ats));
                        io->set_ref("Typespec", wrap_ref_typespec(ats, io));
                    }
                }
                // Keep defaults on the declaration for calls resolved after elaboration.
                if (auto* init = fp->declarator->initializer; init && init->expr)
                    io->set_ref("Expr", lower_expr(init->expr, fn_scope, io, sm));
                tf->add_list_ref("Io_decls", io);
                fn_scope.decls[pname] = io;
                fn_scope.decl_types[pname] = pti;
            }
        }

        // Function items: local declarations + statements
        UhdmNode* body_blk = db_.create(UhdmObjectType::Begin);
        body_blk->parent = tf;
        set_loc(body_blk, fd, sm);
        for (const auto* item : fd->items) {
            if (item->kind == SyntaxKind::DataDeclaration) {
                const auto* dd = static_cast<const DataDeclarationSyntax*>(item);
                TypeInfo ti = resolve_data_type(dd->type, fn_scope, tf, sm);
                for (const auto* decl : dd->declarators) {
                    std::string vname(decl->name.value_text());
                    // Non-ANSI `input num; real num;`: the data declaration types the existing argument
                    // (IEEE 1800 13.3) instead of declaring a second variable.
                    if (auto it = fn_scope.decls.find(vname); it != fn_scope.decls.end() && it->second &&
                        it->second->object_type() == UhdmObjectType::IoDecl && it->second->parent == tf && decl->dimensions.empty()) {
                        UhdmNode* io = it->second;
                        io->set_int("VpiSize", ti.width);
                        io->set_bool("VpiSigned", ti.is_signed);
                        io->set_ref("Typespec", wrap_ref_typespec(ti.typespec, io));
                        fn_scope.decl_types[vname] = ti;
                        continue;
                    }
                    auto* declared = emit_signal_decl(fn_scope, tf, vname, ti, false, decl, false, sm);
                    record_draw_target(declared,dd,decl,ti);
                    if (declared) {
                        // The declaration modifier overrides the function lifetime.
                        // Method staticness selects the receiver. Method data is
                        // automatic unless the declaration itself says static.
                        bool automatic = (tf->parent && tf->parent->object_type() == UhdmObjectType::ClassDefn) ||
                                         fd->prototype->lifetime.kind == TokenKind::AutomaticKeyword;
                        for (const auto& mod : dd->modifiers) {
                            if (mod.kind == TokenKind::StaticKeyword) automatic = false;
                            if (mod.kind == TokenKind::AutomaticKeyword) automatic = true;
                        }
                        declared->set_bool("VpiAutomatic", automatic);
                    }
                }
            } else if (item->kind == SyntaxKind::PortDeclaration) {
                const auto* pd = static_cast<const PortDeclarationSyntax*>(item);
                int64_t dir = UhdmVpi::VpiInput;
                const DataTypeSyntax* dt = nullptr;
                if (pd->header->kind == SyntaxKind::VariablePortHeader) {
                    const auto* vph = static_cast<const VariablePortHeaderSyntax*>(pd->header);
                    dir = token_to_vpi_dir(vph->direction.kind);
                    dt = vph->dataType;
                }
                TypeInfo pti = resolve_data_type(dt, fn_scope, tf, sm);
                for (const auto* decl : pd->declarators) {
                    std::string pname(decl->name.value_text());
                    UhdmNode* io = db_.create(UhdmObjectType::IoDecl);
                    io->parent = tf;
                    set_loc(io, decl, sm);
                    io->set_string("VpiName", pname);
                    io->set_int("VpiDirection", dir);
                    io->set_int("VpiSize", pti.width);
                    io->set_bool("VpiSigned", pti.is_signed);
                    io->set_ref("Typespec", wrap_ref_typespec(pti.typespec, io));
                    if (!decl->dimensions.empty() || !pti.typedef_udims.empty()) unpacked_formals_.insert(io);
                    tf->add_list_ref("Io_decls", io);
                    fn_scope.decls[pname] = io;
                    fn_scope.decl_types[pname] = pti;
                }
            } else {
                if (UhdmNode* st = lower_stmt(static_cast<const StatementSyntax*>(item), fn_scope, body_blk, sm))
                    body_blk->add_list_ref("Stmts", st);
            }
        }
        tf->set_ref("Stmt", body_blk);
    }

    // ------------------------------------------------------------------------
    // Generate Elaboration
    // ------------------------------------------------------------------------

    void elaborate_generate_member(const MemberSyntax* mem, ScopeContext& scope, UhdmNode* gs,
                                   const text::SourceManager* sm, int32_t depth) {
        if (!mem) return;
        auto handle_gen_decl = [&](const MemberSyntax* m) -> bool {
            if (m->kind == SyntaxKind::TypedefDeclaration) {
                const auto* td = static_cast<const TypedefDeclarationSyntax*>(m);
                std::string tname(td->name.value_text());
                TypeInfo ti = resolve_data_type(td->type, scope, gs, sm);
                for (const auto* d : td->dimensions) ti.typedef_udims.push_back(d);
                if (ti.typespec) {
                    ti.typespec->set_string("VpiName", tname);
                    gs->add_list_ref("Typespecs", ti.typespec);
                }
                scope.typedefs[tname] = ti;
                return true;
            }
            if (m->kind == SyntaxKind::LetDeclaration) {
                const auto* ld = static_cast<const LetDeclarationSyntax*>(m);
                std::string lname(ld->identifier.value_text());
                if (!lname.empty() && current_module_) mod_let_decls_[current_module_][lname] = ld;
                return true;
            }
            if (m->kind == SyntaxKind::ParameterDeclarationStatement) {
                const auto* pds = static_cast<const ParameterDeclarationStatementSyntax*>(m);
                if (pds->parameter && pds->parameter->kind == SyntaxKind::ParameterDeclaration) {
                    const auto* pd = static_cast<const ParameterDeclarationSyntax*>(pds->parameter);
                    bool is_local = (pd->keyword.kind == TokenKind::LocalParamKeyword);
                    auto explicit_info = resolve_explicit_param_type(pd->type, scope);
                    std::optional<std::pair<uint32_t, bool>> explicit_ws;
                    if (explicit_info) explicit_ws = {explicit_info->width, explicit_info->is_signed};
                    for (const auto* d : pd->declarators) {
                        std::string pname(d->name.value_text());
                        if (explicit_info && explicit_info->packed_dims.size() >= 2)
                            scope.param_packed_dims[pname] = explicit_info->packed_dims;
                        if (auto carr = eval_const_array_param(pd, d, scope)) {
                            scope.const_arrays[pname] = std::move(*carr);
                            continue;
                        }
                        if (d->initializer && d->initializer->expr) {
                            if (auto sv = eval_const_string(d->initializer->expr, scope)) {
                                scope.string_params[pname] = *sv;
                                continue;
                            }
                            if (auto st = eval_const_struct_param(pd->type, d->initializer->expr, scope)) {
                                emit_parameter(scope, gs, pd->type, d, pname, st->first.to_i64(),
                                               is_local, false, sm, &st->first);
                                for (const auto& [fname, fb] : st->second) {
                                    std::string fk = pname + "." + fname;
                                    scope.params[fk] = fb.to_i64();
                                    scope.wide_params[fk] = fb;
                                }
                                continue;
                            }
                            if (auto bv = eval_const_bits(d->initializer->expr, scope, nullptr, 0)) {
                                ConstBits cb = coerce_param_bits(d->initializer->expr, *bv, explicit_ws);
                                emit_parameter(scope, gs, pd->type, d, pname, cb.to_i64(), is_local, false, sm, &cb);
                                continue;
                            }
                        }
                        int64_t val = (d->initializer && d->initializer->expr)
                            ? eval_const(d->initializer->expr, scope).value_or(0) : 0;
                        std::optional<ConstBits> wide_val;
                        if (explicit_ws) wide_val = ConstBits::from_i64(val, explicit_ws->first, explicit_ws->second);
                        emit_parameter(scope, gs, pd->type, d, pname, val, is_local, false, sm,
                                       wide_val ? &*wide_val : nullptr);
                    }
                }
                return true;
            }
            if (m->kind == SyntaxKind::NetDeclaration) {
                const auto* nd = static_cast<const NetDeclarationSyntax*>(m);
                TypeInfo ti = resolve_data_type(nd->type, scope, gs, sm);
                for (const auto* d : nd->declarators) {
                    std::string n(d->name.value_text());
                    UhdmNode* net = emit_signal_decl(scope, gs, n, ti, true, d, false, sm);
                    attach_driver_delay(net, nd->delay, scope, sm);
                    if (d->initializer && d->initializer->expr) {
                        UhdmNode* ca = db_.create(UhdmObjectType::ContAssign);
                        ca->parent = gs;
                        ca->set_bool("VpiNetDeclAssign", true);
                        ca->set_ref("Lhs", make_ref_obj(n, net, ca));
                        ca->set_ref("Rhs", lower_expr(d->initializer->expr, scope, ca, sm));
                        gs->add_list_ref("Cont_assigns", ca);
                    }
                }
                return true;
            }
            if (m->kind == SyntaxKind::DataDeclaration) {
                const auto* dd = static_cast<const DataDeclarationSyntax*>(m);
                TypeInfo ti = resolve_data_type(dd->type, scope, gs, sm);
                for (const auto* d : dd->declarators)
                    emit_signal_decl(scope, gs, std::string(d->name.value_text()), ti, false, d, false, sm);
                return true;
            }
            return false;
        };

        if (mem->kind == SyntaxKind::GenerateBlock) {
            const auto* gb = static_cast<const GenerateBlockSyntax*>(mem);
            // Pass 1: decls in generate block
            for (const auto* m : gb->members) {
                if (m) handle_gen_decl(m);
            }
            elaborate_scope_behavior(gb->members, scope, gs, sm, depth);
        } else {
            if (!handle_gen_decl(mem)) {
                MemberSyntax* arr[1] = {const_cast<MemberSyntax*>(mem)};
                SyntaxList<MemberSyntax> single(arr);
                elaborate_scope_behavior(single, scope, gs, sm, depth);
            }
        }
    }

    std::string get_gen_block_name(const MemberSyntax* mem, const std::string& fallback) {
        if (mem && mem->kind == SyntaxKind::GenerateBlock) {
            const auto* gb = static_cast<const GenerateBlockSyntax*>(mem);
            if (gb->beginName && !gb->beginName->name.is_empty())
                return std::string(gb->beginName->name.value_text());
            if (gb->label && !gb->label->name.is_empty())
                return std::string(gb->label->name.value_text());
        }
        return fallback;
    }

    void elaborate_generate_block(const GenerateBlockSyntax* gb, ScopeContext& parent, UhdmNode* parent_node,
                                  const std::string& explicit_name, std::optional<int64_t> index,
                                  const text::SourceManager* sm, int32_t depth) {
        std::string bname = !explicit_name.empty() ? explicit_name
            : get_gen_block_name(gb, "genblk" + std::to_string(++gen_counter_));
        UhdmNode* gsa = db_.create(UhdmObjectType::GenScopeArray);
        gsa->parent = parent_node;
        set_loc(gsa, gb, sm);
        gsa->set_string("VpiName", bname);
        gsa->set_string("VpiFullName", parent.hier_path + "." + bname);
        parent_node->add_list_ref("Gen_scope_arrays", gsa);

        UhdmNode* gs = db_.create(UhdmObjectType::GenScope);
        gs->parent = gsa;
        set_loc(gs, gb, sm);
        gs->set_string("VpiName", bname);
        gs->set_string("VpiFullName", parent.hier_path + "." + bname);
        if (index) gs->set_ref("VpiIndex", make_uint_const(*index));
        gsa->add_list_ref("Gen_scopes", gs);

        ScopeContext child;
        child.scope_node = gs;
        child.parent = &parent;
        child.hier_path = parent.hier_path + "." + bname;
        elaborate_generate_member(gb, child, gs, sm, depth + 1);
    }

    void elaborate_loop_generate(const LoopGenerateSyntax* lg, ScopeContext& parent, UhdmNode* parent_node,
                                 const text::SourceManager* sm, int32_t depth) {
        std::string var_name(lg->identifier.value_text());
        auto init_v = eval_const(lg->initialExpr, parent);
        if (!init_v) return;

        std::string arr_name = get_gen_block_name(lg->block, "genblk" + std::to_string(++gen_counter_));
        parent.gen_arrays.insert(arr_name);
        UhdmNode* gsa = db_.create(UhdmObjectType::GenScopeArray);
        gsa->parent = parent_node;
        set_loc(gsa, lg, sm);
        gsa->set_string("VpiName", arr_name);
        gsa->set_string("VpiFullName", parent.hier_path + "." + arr_name);
        parent_node->add_list_ref("Gen_scope_arrays", gsa);

        int64_t cur = *init_v;
        for (int32_t iter = 0; iter < options_.max_generate_iterations; ++iter) {
            ScopeContext iter_scope;
            iter_scope.parent = &parent;
            iter_scope.params[var_name] = cur;

            auto cond = eval_const(lg->stopExpr, iter_scope);
            if (!cond || *cond == 0) break;

            std::string sc_name = arr_name + "[" + std::to_string(cur) + "]";
            UhdmNode* gs = db_.create(UhdmObjectType::GenScope);
            gs->parent = gsa;
            set_loc(gs, lg->block ? static_cast<const SyntaxNode*>(lg->block) : static_cast<const SyntaxNode*>(lg), sm);
            gs->set_string("VpiName", sc_name);
            gs->set_string("VpiFullName", parent.hier_path + "." + sc_name);
            gs->set_bool("VpiArrayMember", true);
            gs->set_ref("VpiIndex", make_uint_const(cur));
            gsa->add_list_ref("Gen_scopes", gs);

            iter_scope.scope_node = gs;
            iter_scope.hier_path = parent.hier_path + "." + sc_name;

            // Also materialize genvar loop constant as a localparam in the gen_scope
            UhdmNode* p = db_.create(UhdmObjectType::Parameter);
            p->parent = gs;
            set_loc(p, lg->identifier, sm);
            p->set_string("VpiName", var_name);
            p->set_bool("VpiLocalParam", true);
            UhdmNode* pa = db_.create(UhdmObjectType::ParamAssign);
            pa->parent = gs;
            set_loc(pa, lg->identifier, sm);
            pa->set_ref("Lhs", p);
            pa->set_ref("Rhs", make_uint_const(cur));
            gs->add_list_ref("Param_assigns", pa);
            iter_scope.decls[var_name] = p;

            elaborate_generate_member(lg->block, iter_scope, gs, sm, depth + 1);

            // Advance iteration expression
            auto next = eval_gen_step(lg->iterationExpr, var_name, cur, iter_scope);
            if (!next) break;
            cur = *next;
        }
    }

    std::optional<int64_t> eval_gen_step(const ExpressionSyntax* step, const std::string& var_name,
                                         int64_t cur, const ScopeContext& scope) {
        if (!step) return std::nullopt;
        if (step->kind == SyntaxKind::AssignmentExpression) {
            const auto* bin = static_cast<const BinaryExpressionSyntax*>(step);
            return eval_const(bin->right, scope);
        }
        if (step->kind == SyntaxKind::AddAssignmentExpression) {
            const auto* bin = static_cast<const BinaryExpressionSyntax*>(step);
            if (auto r = eval_const(bin->right, scope)) return cur + *r;
        }
        if (step->kind == SyntaxKind::SubtractAssignmentExpression) {
            const auto* bin = static_cast<const BinaryExpressionSyntax*>(step);
            if (auto r = eval_const(bin->right, scope)) return cur - *r;
        }
        if (step->kind == SyntaxKind::PostincrementExpression || step->kind == SyntaxKind::UnaryPreincrementExpression)
            return cur + 1;
        if (step->kind == SyntaxKind::PostdecrementExpression || step->kind == SyntaxKind::UnaryPredecrementExpression)
            return cur - 1;
        (void)var_name;
        return std::nullopt;
    }

    void elaborate_if_generate(const IfGenerateSyntax* ig, ScopeContext& parent, UhdmNode* parent_node,
                               const text::SourceManager* sm, int32_t depth) {
        auto cond = eval_const(ig->condition, parent);
        if (!cond) return;
        const MemberSyntax* branch = nullptr;
        if (*cond != 0) branch = ig->block;
        else if (ig->elseClause && ig->elseClause->clause)
            branch = static_cast<const MemberSyntax*>(ig->elseClause->clause);
        if (!branch) return;

        if (branch->kind == SyntaxKind::IfGenerate) {
            elaborate_if_generate(static_cast<const IfGenerateSyntax*>(branch), parent, parent_node, sm, depth);
            return;
        }

        std::string bname = get_gen_block_name(branch, "genblk" + std::to_string(++gen_counter_));
        UhdmNode* gsa = db_.create(UhdmObjectType::GenScopeArray);
        gsa->parent = parent_node;
        set_loc(gsa, ig, sm);
        gsa->set_string("VpiName", bname);
        gsa->set_string("VpiFullName", parent.hier_path + "." + bname);
        parent_node->add_list_ref("Gen_scope_arrays", gsa);

        UhdmNode* gs = db_.create(UhdmObjectType::GenScope);
        gs->parent = gsa;
        set_loc(gs, branch, sm);
        gs->set_string("VpiName", bname);
        gs->set_string("VpiFullName", parent.hier_path + "." + bname);
        gsa->add_list_ref("Gen_scopes", gs);

        ScopeContext child;
        child.scope_node = gs;
        child.parent = &parent;
        child.hier_path = parent.hier_path + "." + bname;
        elaborate_generate_member(branch, child, gs, sm, depth + 1);
    }

    void elaborate_case_generate(const CaseGenerateSyntax* cg, ScopeContext& parent, UhdmNode* parent_node,
                                 const text::SourceManager* sm, int32_t depth) {
        auto sel = eval_const(cg->condition, parent);
        if (!sel) return;
        const MemberSyntax* matched = nullptr;
        const MemberSyntax* def_branch = nullptr;
        for (const auto* item : cg->items) {
            if (item->kind == SyntaxKind::DefaultCaseItem) {
                def_branch = static_cast<const MemberSyntax*>(static_cast<const DefaultCaseItemSyntax*>(item)->clause);
            } else if (item->kind == SyntaxKind::StandardCaseItem) {
                const auto* sci = static_cast<const StandardCaseItemSyntax*>(item);
                for (const auto* e : sci->expressions) {
                    if (auto v = eval_const(e, parent); v && *v == *sel) {
                        matched = static_cast<const MemberSyntax*>(sci->clause);
                        break;
                    }
                }
                if (matched) break;
            }
        }
        const MemberSyntax* branch = matched ? matched : def_branch;
        if (!branch) return;

        std::string bname = get_gen_block_name(branch, "genblk" + std::to_string(++gen_counter_));
        UhdmNode* gsa = db_.create(UhdmObjectType::GenScopeArray);
        gsa->parent = parent_node;
        set_loc(gsa, cg, sm);
        gsa->set_string("VpiName", bname);
        gsa->set_string("VpiFullName", parent.hier_path + "." + bname);
        parent_node->add_list_ref("Gen_scope_arrays", gsa);

        UhdmNode* gs = db_.create(UhdmObjectType::GenScope);
        gs->parent = gsa;
        set_loc(gs, branch, sm);
        gs->set_string("VpiName", bname);
        gs->set_string("VpiFullName", parent.hier_path + "." + bname);
        gsa->add_list_ref("Gen_scopes", gs);

        ScopeContext child;
        child.scope_node = gs;
        child.parent = &parent;
        child.hier_path = parent.hier_path + "." + bname;
        elaborate_generate_member(branch, child, gs, sm, depth + 1);
    }

    // ------------------------------------------------------------------------
    // Hierarchy Instantiation
    // ------------------------------------------------------------------------

    static std::pair<const HierarchyInstantiationSyntax*, const HierarchicalInstanceSyntax*>
    find_hi_inst_in_members(SyntaxList<MemberSyntax> members, std::string_view target_name) {
        for (const auto* mem : members) {
            if (!mem) continue;
            if (mem->kind == SyntaxKind::HierarchyInstantiation) {
                const auto* hi = static_cast<const HierarchyInstantiationSyntax*>(mem);
                for (const auto* inst : hi->instances) {
                    if (inst && inst->decl && inst->decl->name.value_text() == target_name)
                        return {hi, inst};
                }
            } else if (mem->kind == SyntaxKind::GenerateRegion) {
                auto r = find_hi_inst_in_members(static_cast<const GenerateRegionSyntax*>(mem)->members, target_name);
                if (r.first) return r;
            } else if (mem->kind == SyntaxKind::GenerateBlock) {
                auto r = find_hi_inst_in_members(static_cast<const GenerateBlockSyntax*>(mem)->members, target_name);
                if (r.first) return r;
            }
        }
        return {nullptr, nullptr};
    }

    std::vector<std::pair<std::string, std::string>> collect_target_iface_ports(const ModuleDef& target_def) const {
        std::vector<std::pair<std::string, std::string>> res;
        if (!target_def.syntax || !target_def.syntax->header || !target_def.syntax->header->ports) return res;
        const auto* ports = target_def.syntax->header->ports;
        if (ports->kind == SyntaxKind::AnsiPortList) {
            const auto* apl = static_cast<const AnsiPortListSyntax*>(ports);
            // Ordered connections count ordinary ports too. Keep empty
            // positions rather than compressing the interface subset.
            for (const auto* pm : apl->ports) {
                res.emplace_back();
                if (!pm || pm->kind != SyntaxKind::ImplicitAnsiPort) continue;
                const auto* iap = static_cast<const ImplicitAnsiPortSyntax*>(pm);
                if (iap->header && iap->header->kind == SyntaxKind::InterfacePortHeader) {
                    std::string iname(static_cast<const InterfacePortHeaderSyntax*>(iap->header)->nameOrKeyword.value_text());
                    if (iname == "interface" || interfaces_.contains(iname))
                        res.back() = {std::string(iap->declarator->name.value_text()), std::move(iname)};
                } else if (iap->header && iap->header->kind == SyntaxKind::VariablePortHeader) {
                    const auto* vph = static_cast<const VariablePortHeaderSyntax*>(iap->header);
                    if (vph->direction.is_empty() && vph->varKeyword.is_empty()) {
                        if (auto iname = extract_iface_from_data_type(vph->dataType))
                            res.back() = {std::string(iap->declarator->name.value_text()), *iname};
                    }
                }
            }
        } else if (ports->kind == SyntaxKind::NonAnsiPortList) {
            std::unordered_map<std::string, std::string> port_ifaces;
            for (const auto* mem : target_def.syntax->members) {
                if (!mem) continue;
                if (mem->kind == SyntaxKind::PortDeclaration) {
                    const auto* pd = static_cast<const PortDeclarationSyntax*>(mem);
                    if (pd->header && pd->header->kind == SyntaxKind::InterfacePortHeader) {
                        std::string iname(static_cast<const InterfacePortHeaderSyntax*>(pd->header)->nameOrKeyword.value_text());
                        if (interfaces_.contains(iname)) {
                            for (const auto* d : pd->declarators)
                                port_ifaces[std::string(d->name.value_text())] = iname;
                        }
                    }
                } else if (mem->kind == SyntaxKind::DataDeclaration) {
                    const auto* dd = static_cast<const DataDeclarationSyntax*>(mem);
                    if (auto iname = extract_iface_from_data_type(dd->type)) {
                        for (const auto* d : dd->declarators)
                            port_ifaces[std::string(d->name.value_text())] = *iname;
                    }
                }
            }
            const auto* napl = static_cast<const NonAnsiPortListSyntax*>(ports);
            for (const auto* np : napl->ports) {
                std::string pname;
                if (np->kind == SyntaxKind::ImplicitNonAnsiPort) {
                    const auto* inp = static_cast<const ImplicitNonAnsiPortSyntax*>(np);
                    if (inp->expr && inp->expr->kind == SyntaxKind::PortReference)
                        pname = std::string(static_cast<const PortReferenceSyntax*>(inp->expr)->name.value_text());
                } else if (np->kind == SyntaxKind::ExplicitNonAnsiPort) {
                    pname = std::string(static_cast<const ExplicitNonAnsiPortSyntax*>(np)->name.value_text());
                }
                if (auto it = port_ifaces.find(pname); it != port_ifaces.end())
                    res.emplace_back(pname, it->second);
                else res.emplace_back();
            }
        }
        if (std::none_of(res.begin(), res.end(), [](const auto& p) { return !p.second.empty(); })) res.clear();
        return res;
    }

    std::unordered_map<std::string, std::pair<int64_t, std::optional<ConstBits>>>
    resolve_hi_param_map(const HierarchyInstantiationSyntax* hi, const ModuleDef& target_def, const ScopeContext& eval_scope) {
        std::vector<std::pair<int64_t, std::optional<ConstBits>>> pos_vals;
        std::unordered_map<std::string, std::pair<int64_t, std::optional<ConstBits>>> named_vals;
        if (hi->parameters) {
            for (const auto* pa : hi->parameters->parameters) {
                if (pa->kind == SyntaxKind::OrderedParamAssignment) {
                    const auto* oa = static_cast<const OrderedParamAssignmentSyntax*>(pa);
                    if (auto bv = eval_const_bits(oa->expr, eval_scope, nullptr, 0))
                        pos_vals.emplace_back(bv->to_i64(), bv);
                    else if (auto v = eval_const(oa->expr, eval_scope))
                        pos_vals.emplace_back(*v, std::nullopt);
                    else
                        pos_vals.emplace_back(0, std::nullopt);
                } else if (pa->kind == SyntaxKind::NamedParamAssignment) {
                    const auto* na = static_cast<const NamedParamAssignmentSyntax*>(pa);
                    if (na->expr) {
                        std::string pn(na->name.value_text());
                        if (auto bv = eval_const_bits(na->expr, eval_scope, nullptr, 0))
                            named_vals[pn] = {bv->to_i64(), bv};
                        else if (auto v = eval_const(na->expr, eval_scope))
                            named_vals[pn] = {*v, std::nullopt};
                    }
                }
            }
        }
        size_t pidx = 0;
        auto fill_pd = [&](const ParameterDeclarationSyntax* pd) {
            if (pd->keyword.kind == TokenKind::LocalParamKeyword) return;
            for (const auto* d : pd->declarators) {
                std::string pn(d->name.value_text());
                if (named_vals.find(pn) == named_vals.end() && pidx < pos_vals.size())
                    named_vals[pn] = pos_vals[pidx];
                ++pidx;
            }
        };
        if (target_def.syntax->header && target_def.syntax->header->parameters) {
            for (const auto* pn : target_def.syntax->header->parameters->declarations)
                if (pn && pn->kind == SyntaxKind::ParameterDeclaration)
                    fill_pd(static_cast<const ParameterDeclarationSyntax*>(pn));
        }
        for (const auto* mem : target_def.syntax->members) {
            if (mem && mem->kind == SyntaxKind::ParameterDeclarationStatement) {
                const auto* pds = static_cast<const ParameterDeclarationStatementSyntax*>(mem);
                if (pds->parameter && pds->parameter->kind == SyntaxKind::ParameterDeclaration)
                    fill_pd(static_cast<const ParameterDeclarationSyntax*>(pds->parameter));
            }
        }
        return named_vals;
    }

    std::optional<std::unordered_map<std::string, std::pair<int64_t, std::optional<ConstBits>>>>
    resolve_actual_iface_params(const ExpressionSyntax* actual_expr, const std::string& iface_name,
                                UhdmNode* parent_node, const std::string& hier_path, const ScopeContext& scope) {
        std::vector<std::string> parts;
        if (!collect_dotted_parts_eval(actual_expr, scope, parts) || parts.empty()) return std::nullopt;
        if (parts.size() >= 2) {
            if (auto it = interfaces_.find(iface_name); it != interfaces_.end()) {
                if (interface_has_modport(it->second, parts.back())) parts.pop_back();
            }
        }
        if (parts.size() == 1) {
            if (const auto* p = scope.lookup_iface_inst_params(parts[0])) return *p;
        }
        std::string full_hier = hier_path + "." + join_dotted(parts);
        if (auto it = iface_inst_params_by_hier_.find(full_hier); it != iface_inst_params_by_hier_.end())
            return it->second;

        std::string parent_def_name;
        if (parent_node) {
            std::string def_str = parent_node->get_field_string("VpiDefName");
            std::string_view sv = def_str;
            if (sv.starts_with("work@")) sv.remove_prefix(5);
            parent_def_name = std::string(sv);
        }
        auto mit = modules_.find(parent_def_name);
        if (mit == modules_.end()) return std::nullopt;
        const ModuleDef* cur_def = &mit->second;
        ScopeContext cur_scope = scope;
        for (size_t i = 0; i < parts.size(); ++i) {
            std::string_view psv = parts[i];
            if (auto br = psv.find('['); br != std::string_view::npos) psv = psv.substr(0, br);
            auto [hi, _] = find_hi_inst_in_members(cur_def->syntax->members, psv);
            if (!hi) return std::nullopt;
            std::string sub_type(hi->type.value_text());
            if (i + 1 == parts.size()) {
                auto iit = interfaces_.find(sub_type);
                if (iit == interfaces_.end()) return std::nullopt;
                auto ov = resolve_hi_param_map(hi, iit->second, cur_scope);
                ScopeContext iscope = eval_iface_scope_params(iit->second, &ov);
                std::unordered_map<std::string, std::pair<int64_t, std::optional<ConstBits>>> out;
                for (const auto& [k, v] : iscope.params) {
                    std::optional<ConstBits> wb;
                    if (auto wit = iscope.wide_params.find(k); wit != iscope.wide_params.end()) wb = wit->second;
                    out[k] = {v, wb};
                }
                return out;
            }
            auto next_it = modules_.find(sub_type);
            if (next_it == modules_.end()) return std::nullopt;
            auto ov = resolve_hi_param_map(hi, next_it->second, cur_scope);
            ScopeContext next_scope;
            next_scope.parent = &root_scope_;
            for (const auto& [k, pr] : ov) {
                next_scope.params[k] = pr.first;
                next_scope.wide_params[k] = pr.second ? *pr.second : ConstBits::from_i64(pr.first, 32, true);
            }
            cur_def = &next_it->second;
            cur_scope = std::move(next_scope);
        }
        return std::nullopt;
    }

    // IEEE 1800 23.3.3.5: element ek of an n-element instance array gets its slice of an actual whose width is
    // port width x n (the rightmost declared index takes the least-significant slice); otherwise it is broadcast.
    // Element ek of an n-element unpacked (or interface) array actual written as `a` or `a[l:r]`:
    // returns {name, index} when the actual has exactly n elements. Elements pair up by position, left to right
    // in declared order (IEEE 1800 23.3.3.5); a slice keeps the declared direction of its base array.
    std::optional<std::pair<std::string, int64_t>> array_actual_elem(const ExpressionSyntax* e, const ScopeContext& scope,
                                                                     size_t n, size_t ek) {
        if (!e || n < 2) return std::nullopt;
        std::string nm;
        std::optional<int64_t> lo;
        int64_t cnt = 0;
        if (e->kind == SyntaxKind::IdentifierSelectName) {
            const auto* isn = static_cast<const IdentifierSelectNameSyntax*>(e);
            if (isn->selectors.size() != 1 || !isn->selectors[0] || !isn->selectors[0]->selector ||
                isn->selectors[0]->selector->kind != SyntaxKind::SimpleRangeSelect) return std::nullopt;
            const auto* rs = static_cast<const RangeSelectSyntax*>(isn->selectors[0]->selector);
            auto l = eval_const(rs->left, scope), r = eval_const(rs->right, scope);
            if (!l || !r) return std::nullopt;
            nm = std::string(isn->identifier.value_text());
            lo = std::min(*l, *r);
            cnt = std::abs(*l - *r) + 1;
        } else if (e->kind == SyntaxKind::IdentifierName) {
            nm = std::string(static_cast<const IdentifierNameSyntax*>(e)->identifier.value_text());
            if (auto ia = scope.lookup_iface_array(nm)) {
                if (ia->second.size() != n) return std::nullopt;
                return std::make_pair(nm, ia->second[ek]);
            }
            const auto* ad = scope.lookup_array_dims(nm);
            if (!ad || ad->dims.size() != 1) return std::nullopt;
            lo = ad->dims[0].low;
            cnt = ad->dims[0].length;
        } else {
            return std::nullopt;
        }
        if (cnt != static_cast<int64_t>(n)) return std::nullopt;
        bool descending = false;
        if (auto ia = scope.lookup_iface_array(nm)) {
            descending = ia->second.size() >= 2 && ia->second.front() > ia->second.back();
        } else if (const auto* ad = scope.lookup_array_dims(nm); ad && ad->dims.size() == 1) {
            descending = ad->dims[0].left > ad->dims[0].right;
        } else {
            return std::nullopt;
        }
        const int64_t k = static_cast<int64_t>(ek);
        return std::make_pair(nm, descending ? *lo + cnt - 1 - k : *lo + k);
    }

    UhdmNode* slice_array_conn(UhdmNode* hc, const ExpressionSyntax* e, UhdmNode* port, ScopeContext& parent,
                               size_t n, size_t ek) {
        if (n < 2 || !hc || !port) return hc;
        if (auto ae = array_actual_elem(e, parent, n, ek); ae && !parent.lookup_iface_array(ae->first)) {
            UhdmNode* node = db_.create(UhdmObjectType::BitSelect);
            node->parent = port;
            node->set_string("VpiName", ae->first);
            if (UhdmNode* d = parent.lookup_decl(ae->first)) node->set_ref("Actual_group", d);
            node->set_ref("VpiIndex", make_uint_const(ae->second));
            return node;
        }
        const int64_t pw = port->get_field_int("VpiSize");
        if (pw <= 0) return hc;
        auto aw = eval_bits_of_expr(e, parent);
        if (!aw || *aw != pw * static_cast<int64_t>(n)) return hc;
        const int64_t lo = static_cast<int64_t>(n - 1 - ek) * pw;
        if (hc->object_type() == UhdmObjectType::RefObj) {
            UhdmNode* act = hc->get_field_ref("Actual_group");
            std::string bn = hc->name();
            int64_t base = 0;
            if (const auto* dt = parent.lookup_decl_type(bn)) {
                if (dt->has_explicit_range && dt->left < dt->right) return hc;
                base = dt->has_explicit_range ? dt->right : 0;
            }
            UhdmNode* node = db_.create(pw == 1 ? UhdmObjectType::BitSelect : UhdmObjectType::PartSelect);
            node->parent = port;
            node->set_string("VpiName", bn);
            if (act) node->set_ref("Actual_group", act);
            if (pw == 1) {
                node->set_ref("VpiIndex", make_uint_const(base + lo));
            } else {
                node->set_bool("VpiConstantSelect", true);
                node->set_ref("Left_range", make_uint_const(base + lo + pw - 1));
                node->set_ref("Right_range", make_uint_const(base + lo));
            }
            return node;
        }
        if (lo == 0) return hc;
        UhdmNode* op = db_.create(UhdmObjectType::Operation);
        op->parent = port;
        op->set_int("VpiOpType", UhdmVpi::VpiRShiftOp);
        op->add_list_ref("Operands", hc);
        op->add_list_ref("Operands", make_uint_const(lo));
        return op;
    }

    void elaborate_instantiation(const HierarchyInstantiationSyntax* hi, ScopeContext& parent,
                                 UhdmNode* parent_node, const text::SourceManager* sm, int32_t depth) {
        std::string mod_type(hi->type.value_text());
        const ModuleDef* target_def = nullptr;
        bool is_iface = false;
        if (auto it = modules_.find(mod_type); it != modules_.end()) {
            target_def = &it->second;
        } else if (auto iit = interfaces_.find(mod_type); iit != interfaces_.end()) {
            target_def = &iit->second;
            is_iface = true;
        } else {
            if (known_non_modules_.find(mod_type) == known_non_modules_.end() && !parent.has_checker(mod_type)) {
                add_error("unknown module '" + mod_type + "'");
            }
            return;
        }

        std::unordered_map<std::string, int64_t> named_overrides;
        std::vector<int64_t> ordered_overrides;
        std::unordered_map<std::string, TypeInfo> named_type_overrides;
        std::vector<std::optional<TypeInfo>> ordered_type_overrides;
        std::unordered_map<std::string, std::string> named_str_overrides;
        std::vector<std::optional<std::string>> ordered_str_overrides;
        std::unordered_map<std::string, ConstBits> named_bits_overrides;
        std::vector<std::optional<ConstBits>> ordered_bits_overrides;
        std::unordered_map<std::string, const ExpressionSyntax*> named_pattern_overrides;  // '{...} struct-pattern overrides
        std::unordered_map<std::string, double> named_real_overrides;
        std::vector<std::optional<double>> ordered_real_overrides;
        if (hi->parameters) {
            for (const auto* pa : hi->parameters->parameters) {
                if (pa->kind == SyntaxKind::NamedParamAssignment) {
                    const auto* npa = static_cast<const NamedParamAssignmentSyntax*>(pa);
                    std::string pname(npa->name.value_text());
                    if (npa->expr && npa->expr->kind == SyntaxKind::AssignmentPatternExpression) named_pattern_overrides[pname] = npa->expr;
                    if (auto rv = eval_const_real(npa->expr, parent)) named_real_overrides[pname] = *rv;
                    if (auto sv = eval_const_string(npa->expr, parent))
                        named_str_overrides[pname] = *sv;
                    else if (auto bv = eval_const_bits(npa->expr, parent, nullptr, 0)) {
                        named_bits_overrides[pname] = *bv;
                        named_overrides[pname] = bv->to_i64();
                    } else if (auto v = eval_const(npa->expr, parent))
                        named_overrides[pname] = *v;
                    else if (auto ti = try_resolve_type_expr(npa->expr, parent, parent_node, sm))
                        named_type_overrides[pname] = *ti;
                } else if (pa->kind == SyntaxKind::OrderedParamAssignment) {
                    const auto* opa = static_cast<const OrderedParamAssignmentSyntax*>(pa);
                    ordered_real_overrides.push_back(eval_const_real(opa->expr, parent));
                    if (auto sv = eval_const_string(opa->expr, parent)) {
                        ordered_overrides.push_back(0);
                        ordered_type_overrides.push_back(std::nullopt);
                        ordered_str_overrides.push_back(*sv);
                        ordered_bits_overrides.push_back(std::nullopt);
                    } else if (auto bv = eval_const_bits(opa->expr, parent, nullptr, 0)) {
                        ordered_overrides.push_back(bv->to_i64());
                        ordered_type_overrides.push_back(std::nullopt);
                        ordered_str_overrides.push_back(std::nullopt);
                        ordered_bits_overrides.push_back(*bv);
                    } else if (auto v = eval_const(opa->expr, parent)) {
                        ordered_overrides.push_back(*v);
                        ordered_type_overrides.push_back(std::nullopt);
                        ordered_str_overrides.push_back(std::nullopt);
                        ordered_bits_overrides.push_back(std::nullopt);
                    } else if (auto ti = try_resolve_type_expr(opa->expr, parent, parent_node, sm)) {
                        ordered_overrides.push_back(0);
                        ordered_type_overrides.push_back(*ti);
                        ordered_str_overrides.push_back(std::nullopt);
                        ordered_bits_overrides.push_back(std::nullopt);
                    }
                }
            }
        }

        auto target_iface_ports = !is_iface
            ? collect_target_iface_ports(*target_def)
            : std::vector<std::pair<std::string, std::string>>{};

        for (const auto* inst_syn : hi->instances) {
            std::string inst_name = inst_syn->decl ? std::string(inst_syn->decl->name.value_text()) : mod_type;
            if (is_iface && inst_syn->decl) {
                if (auto arr_indices = eval_unpacked_dim_indices(inst_syn->decl->dimensions, parent)) {
                    parent.iface_arrays[inst_name] = {mod_type, *arr_indices};
                    // This declaration passes one set of parameter overrides
                    // to every element. Publish it under the array name for
                    // whole-array connections as well as indexed connections.
                    for (size_t ek = 0; ek < arr_indices->size(); ++ek) {
                        const int64_t idx = (*arr_indices)[ek];
                        std::string elem_iname = inst_name + "[" + std::to_string(idx) + "]";
                        std::string child_path = parent.hier_path + "." + elem_iname;
                        UhdmNode* sub_mod = elaborate_module(
                            *target_def, elem_iname, child_path, /*is_top=*/false, parent_node,
                            named_overrides, ordered_overrides, depth + 1,
                            named_type_overrides, ordered_type_overrides,
                            named_str_overrides, ordered_str_overrides,
                            named_bits_overrides, ordered_bits_overrides, nullptr, &parent);
                        if (sub_mod) {
                            parent_node->add_list_ref("Modules", sub_mod);
                            if (ek == 0 && parent.iface_inst_params.contains(elem_iname)) {
                                parent.iface_inst_types[inst_name] = mod_type;
                                parent.iface_inst_params[inst_name] = parent.iface_inst_params.at(elem_iname);
                            }
                            // Interface-array header ports (`bus_if b[2] (clk)`): each element gets the same
                            // scalar connection (IEEE 1800 23.3.3.5 for a non-array actual).
                            auto cports = sub_mod->many(UhdmVpi::VpiPort);
                            size_t oi = 0;
                            for (const auto* conn : inst_syn->connections) {
                                UhdmNode* port = nullptr;
                                const PropertyExprSyntax* pe = nullptr;
                                if (conn->kind == SyntaxKind::NamedPortConnection) {
                                    const auto* npc = static_cast<const NamedPortConnectionSyntax*>(conn);
                                    for (auto* p : cports) if (p->name() == npc->name.value_text()) { port = p; break; }
                                    pe = npc->expr;
                                } else if (conn->kind == SyntaxKind::OrderedPortConnection) {
                                    if (oi < cports.size()) port = cports[oi];
                                    pe = static_cast<const OrderedPortConnectionSyntax*>(conn)->expr;
                                    ++oi;
                                }
                                if (!port) continue;
                                if (const auto* e = unwrap_prop_expr(pe))
                                    port->set_ref("High_conn", slice_array_conn(lower_expr(e, parent, port, sm), e, port, parent, arr_indices->size(), ek));
                            }
                        }
                    }
                    continue;
                }
            }

            // Module instance arrays (`sub subs[3] (.x(X))`, IEEE 1800 23.3.3.5): one instance per element,
            // named `subs[k]`; an actual whose width is element width x count is split across the elements
            // (the rightmost declared index takes the least-significant slice), otherwise it is broadcast.
            std::vector<int64_t> marr;
            if (!is_iface && inst_syn->decl) {
                if (auto ai = eval_unpacked_dim_indices(inst_syn->decl->dimensions, parent)) {
                    marr = *ai;
                    parent.gen_arrays.insert(inst_name);
                }
            }
            const size_t n_elems = marr.empty() ? size_t{1} : marr.size();
            for (size_t ek = 0; ek < n_elems; ++ek) {
            const std::string elem_name = marr.empty() ? inst_name : inst_name + "[" + std::to_string(marr[ek]) + "]";
            auto slice_hc = [&](UhdmNode* hc, const ExpressionSyntax* e, UhdmNode* port) { return slice_array_conn(hc, e, port, parent, marr.size(), ek); };
            std::unordered_map<std::string, std::unordered_map<std::string, std::pair<int64_t, std::optional<ConstBits>>>> iface_port_param_ov;
            std::unordered_map<std::string, TypeInfo> bound_types;
            std::unordered_map<std::string, std::string> generic_bindings;
            InterfaceBindings bound_methods;
            if (!target_iface_ports.empty()) {
                auto bind_actual = [&](const ExpressionSyntax* inner, std::string type, const std::string& port) {
                    std::vector<std::string> parts;
                    if (!collect_dotted_parts_eval(inner, parent, parts) || parts.empty()) return;
                    if (type == "interface") {
                        // Resolve before expanding the child ports so that
                        // widths, member names and forwarded parameters agree.
                        const auto* actual_type = parent.lookup_iface_inst_type(join_dotted(parts));
                        if (!actual_type || !interfaces_.contains(*actual_type)) return;
                        type = *actual_type;
                        generic_bindings[port] = type;
                    }
                    std::optional<std::string> actual_view;
                    if (auto it = interfaces_.find(type); parts.size() > 1 && it != interfaces_.end() &&
                        interface_has_modport(it->second, parts.back())) {
                        actual_view = parts.back();
                        parts.pop_back();
                    }
                    const auto actual = join_dotted(parts);
                    // Forward only the visible subset. Never widen a
                    // restricted formal by looking up the definition again.
                    if (const auto* forwarded = parent.lookup_iface_methods(actual)) {
                        bound_methods[port] = *forwarded;
                    } else if (parent.lookup_iface_inst_type(actual)) {
                        for (auto* instance : parent_node->get_field_list("Modules")) {
                            if (instance->name() != actual) continue;
                            auto& methods = bound_methods[port];
                            for (auto* tf : instance->get_field_list("Task_funcs")) methods[tf->name()] = tf;
                            break;
                        }
                    }
                    if (actual_view && bound_methods.contains(port))
                        restrict_methods(bound_methods.at(port), interfaces_.at(type), *actual_view);
                    if (auto* declared = parent.lookup_iface_inst_type(actual); declared && *declared != type) {
                        add_error("VFE_INTERFACE_TYPE " + parent_node->file + ":" +
                                  std::to_string(parent_node->line_no) + " port " + port +
                                  " expects " + type + ", received " + *declared);
                        return;
                    }
                    if (auto p = resolve_actual_iface_params(inner, type, parent_node, parent.hier_path, parent))
                        iface_port_param_ov[port] = std::move(*p);
                    // Array instances share their declaration's parameter set.
                    // Use one concrete element, then index in the formal's range.
                    auto prefix = actual + ".";
                    if (auto arr = parent.lookup_iface_array(actual); arr && !arr->second.empty())
                        prefix = actual + "[" + std::to_string(arr->second.front()) + "].";
                    for (const auto& [key, ti] : parent.typedefs)
                        if (key.starts_with(prefix)) bound_types[port + "." + key.substr(prefix.size())] = ti;
                };
                std::unordered_map<std::string, std::string> by_port;
                for (const auto& [pn, itype] : target_iface_ports)
                    if (!itype.empty()) by_port[pn] = itype;
                size_t ord_iface_idx = 0;
                for (const auto* conn : inst_syn->connections) {
                    if (conn->kind == SyntaxKind::NamedPortConnection) {
                        const auto* npc = static_cast<const NamedPortConnectionSyntax*>(conn);
                        std::string pn(npc->name.value_text());
                        if (auto bit = by_port.find(pn); bit != by_port.end()) {
                            if (const auto* inner = unwrap_prop_expr(npc->expr)) {
                                bind_actual(inner, bit->second, pn);
                            }
                        }
                    } else if (conn->kind == SyntaxKind::OrderedPortConnection) {
                        const auto* opc = static_cast<const OrderedPortConnectionSyntax*>(conn);
                        if (ord_iface_idx < target_iface_ports.size()) {
                            const auto& [pn, itype] = target_iface_ports[ord_iface_idx];
                            if (const auto* inner = unwrap_prop_expr(opc->expr); inner && !itype.empty()) {
                                bind_actual(inner, itype, pn);
                            }
                        }
                        ++ord_iface_idx;
                    }
                }
            }

            std::string child_path = parent.hier_path + "." + elem_name;
            // defparam overrides for this instance (from this scope or an enclosing generate scope's module)
            for (const ScopeContext* ds = &parent; ds; ds = ds->parent) {
                auto dit = ds->defparams.find(inst_name);
                if (dit == ds->defparams.end()) continue;
                for (const auto& [pn, pe] : dit->second) {
                    if (auto sv = eval_const_string(pe, parent)) named_str_overrides[pn] = *sv;
                    else if (auto rv = eval_const_real(pe, parent)) named_real_overrides[pn] = *rv;
                    else if (auto bv = eval_const_bits(pe, parent, nullptr, 0)) { named_bits_overrides[pn] = *bv; named_overrides[pn] = bv->to_i64(); }
                    else if (auto v = eval_const(pe, parent)) named_overrides[pn] = *v;
                }
                break;
            }
            pending_pattern_overrides_.clear();
            for (const auto& [pn, pe] : named_pattern_overrides) pending_pattern_overrides_[pn] = PatOv{pe, &parent};
            pending_named_real_ov_ = named_real_overrides;
            pending_ordered_real_ov_ = ordered_real_overrides;
            UhdmNode* child = elaborate_module(*target_def, elem_name, child_path, /*is_top=*/false,
                                               parent_node, named_overrides, ordered_overrides, depth + 1,
                                               named_type_overrides, ordered_type_overrides,
                                               named_str_overrides, ordered_str_overrides,
                                               named_bits_overrides, ordered_bits_overrides,
                                               iface_port_param_ov.empty() ? nullptr : &iface_port_param_ov, &parent,
                                               bound_types.empty() ? nullptr : &bound_types,
                                               generic_bindings.empty() ? nullptr : &generic_bindings,
                                               std::move(bound_methods));
            if (!child) continue;
            parent_node->add_list_ref("Modules", child);

            // Bind port high_conn expressions in parent scope
            auto child_ports = child->many(UhdmVpi::VpiPort);
            std::unordered_map<std::string, UhdmNode*> child_port_map;
            for (auto* p : child_ports) child_port_map[p->name()] = p;

            auto iface_it = iface_ports_.find(child);
            auto lports_it = logical_ports_.find(child);

            size_t ord_idx = 0;
            for (const auto* conn : inst_syn->connections) {
                if (conn->kind == SyntaxKind::NamedPortConnection) {
                    const auto* npc = static_cast<const NamedPortConnectionSyntax*>(conn);
                    std::string pname(npc->name.value_text());
                    if (iface_it != iface_ports_.end()) {
                        if (auto iport = iface_it->second.find(pname); iport != iface_it->second.end()) {
                            wire_interface_port_conn(iport->second, npc->expr, pname, parent, sm, marr.size(), ek);
                            continue;
                        }
                    }
                    auto pit = child_port_map.find(pname);
                    if (pit == child_port_map.end()) continue;
                    UhdmNode* port = pit->second;
                    port->set_bool("VpiConnByName", true);
                    if (const auto* e = unwrap_prop_expr(npc->expr)) {
                        UhdmNode* hc = slice_hc(lower_expr(e, parent, port, sm), e, port);
                        port->set_ref("High_conn", hc);
                    } else if (npc->openParen.is_empty()) {
                        // Implicit `.name` connection
                        if (auto* d = parent.lookup_decl(pname))
                            port->set_ref("High_conn", make_ref_obj(pname, d, port));
                    }
                } else if (conn->kind == SyntaxKind::OrderedPortConnection) {
                    const auto* opc = static_cast<const OrderedPortConnectionSyntax*>(conn);
                    if (lports_it != logical_ports_.end()) {
                        if (ord_idx < lports_it->second.size()) {
                            const auto& lp = lports_it->second[ord_idx];
                            if (lp.is_interface) {
                                if (iface_it != iface_ports_.end()) {
                                    if (auto iport = iface_it->second.find(lp.iface_port_name); iport != iface_it->second.end()) {
                                        wire_interface_port_conn(iport->second, opc->expr, lp.iface_port_name, parent, sm, marr.size(), ek);
                                    }
                                }
                            } else if (lp.scalar_port) {
                                if (const auto* e = unwrap_prop_expr(opc->expr)) {
                                    UhdmNode* hc = slice_hc(lower_expr(e, parent, lp.scalar_port, sm), e, lp.scalar_port);
                                    lp.scalar_port->set_ref("High_conn", hc);
                                }
                            }
                        }
                    } else if (ord_idx < child_ports.size()) {
                        if (const auto* e = unwrap_prop_expr(opc->expr)) {
                            UhdmNode* port = child_ports[ord_idx];
                            UhdmNode* hc = slice_hc(lower_expr(e, parent, port, sm), e, port);
                            port->set_ref("High_conn", hc);
                        }
                    }
                    ++ord_idx;
                } else if (conn->kind == SyntaxKind::WildcardPortConnection) {
                    if (iface_it != iface_ports_.end()) {
                        for (const auto& [pname, info] : iface_it->second) {
                            bool all_unconnected = true;
                            for (const auto& mp : info.expanded) {
                                if (mp.port->one(UhdmVpi::VpiHighConn) != nullptr) {
                                    all_unconnected = false;
                                    break;
                                }
                            }
                            if (all_unconnected) {
                                wire_interface_port_conn(info, nullptr, pname, parent, sm);
                            }
                        }
                    }
                    for (auto* port : child_ports) {
                        if (port->one(UhdmVpi::VpiHighConn) == nullptr) {
                            std::string pname = port->name();
                            if (auto* d = parent.lookup_decl(pname)) {
                                port->set_bool("VpiConnByName", true);
                                port->set_ref("High_conn", make_ref_obj(pname, d, port));
                            }
                        }
                    }
                }
            }

            // IEEE 1800 §23.2.2.2: bind ANSI default value on unconnected input ports
            for (auto* port : child_ports) {
                if (port->one(UhdmVpi::VpiHighConn) == nullptr) {
                    if (auto dit = port_defaults_.find(port); dit != port_defaults_.end()) {
                        UhdmNode* hc = lower_expr(dit->second.first, parent, port, dit->second.second);
                        port->set_ref("High_conn", hc);
                    }
                }
            }
            }  // per-element loop (module instance arrays)
        }
    }

    // ------------------------------------------------------------------------
    // Declarations & Ports Helpers
    // ------------------------------------------------------------------------

    static int64_t token_to_vpi_dir(TokenKind k) {
        switch (k) {
            case TokenKind::InputKeyword:  return UhdmVpi::VpiInput;
            case TokenKind::OutputKeyword: return UhdmVpi::VpiOutput;
            case TokenKind::InOutKeyword:  return UhdmVpi::VpiInout;
            case TokenKind::RefKeyword:    return UhdmVpi::VpiRef;
            default:                       return UhdmVpi::VpiNoDirection;
        }
    }

    void emit_parameter(ScopeContext& scope, UhdmNode* owner, const DataTypeSyntax* dt,
                        const DeclaratorSyntax* decl, const std::string& pname, int64_t val,
                        bool is_local, bool overridden, const text::SourceManager* sm,
                        const ConstBits* wide_val = nullptr) {
        scope.params[pname] = val;
        TypeInfo ti = dt ? resolve_data_type(dt, scope, owner, sm) : TypeInfo{};
        if (!dt || dt->kind == SyntaxKind::ImplicitType) {
            if (!ti.has_explicit_range) {
                ti.width = wide_val ? static_cast<int64_t>(wide_val->width) : 32;
                ti.is_signed = wide_val ? (wide_val->is_signed != 0) : true;
            }
        }
        ConstBits cb = wide_val
            ? *wide_val
            : ConstBits::from_i64(val, static_cast<uint32_t>(std::max<int64_t>(1, ti.width)), ti.is_signed);
        scope.wide_params[pname] = cb;
        int64_t psize = static_cast<int64_t>(cb.width);
        bool is_signed = (cb.is_signed != 0);
        ti.width = psize;
        ti.is_signed = is_signed;

        UhdmNode* p = db_.create(UhdmObjectType::Parameter);
        p->parent = owner;
        set_loc(p, decl, sm);
        p->set_string("VpiName", pname);
        p->set_string("VpiFullName", scope.hier_path + "." + pname);
        p->set_bool("VpiLocalParam", is_local);
        p->set_bool("VpiSigned", is_signed);
        p->set_int("VpiSize", psize);
        if (ti.typespec) p->set_ref("Typespec", wrap_ref_typespec(ti.typespec, p));

        UhdmNode* rhs = (cb.width != 32 || !is_signed)
            ? make_bits_const(cb)
            : make_uint_const(val, 32, true);
        if (auto rhs_val = rhs->get_field_string("VpiValue"); !rhs_val.empty()) {
            p->set_string("VpiValue", rhs_val);
        }
        rhs->parent = p;
        p->set_ref("Expr", rhs);

        UhdmNode* pa = db_.create(UhdmObjectType::ParamAssign);
        pa->parent = owner;
        set_loc(pa, decl, sm);
        pa->set_bool("VpiOverriden", overridden);
        pa->set_ref("Lhs", p);
        pa->set_ref("Rhs", rhs);
        owner->add_list_ref("Param_assigns", pa);
        owner->add_list_ref("Parameters", p);
        scope.decls[pname] = p;
        scope.decl_types[pname] = ti;
        if (cb.width > 0) {
            if (UhdmNode* sub_ts = unwrap_to_struct_typespec(ti.typespec)) {
                std::vector<std::pair<std::string, ConstBits>> subfields;
                collect_struct_subfields(sub_ts, cb, pname, subfields, 0);
                for (const auto& [fk, sfb] : subfields) {
                    if (scope.wide_params.find(fk) == scope.wide_params.end()) {
                        scope.params[fk] = sfb.to_i64();
                        scope.wide_params[fk] = sfb;
                    }
                }
            }
        }
    }

    // `typedef class C;` forward declaration: create a placeholder ClassDefn/ClassTypespec that the real class later reuses.
    void declare_forward_class(const ForwardTypedefDeclarationSyntax* ftd, ScopeContext& scope, UhdmNode* owner) {
        std::string cname(ftd->name.value_text());
        if (cname.empty() || scope.lookup_typedef(cname)) return;
        UhdmNode* cd = db_.create(UhdmObjectType::ClassDefn);
        cd->parent = owner ? owner : design_;
        cd->set_string("VpiName", cname);
        cd->set_string("VpiFullName", scope.hier_path.empty() ? cname : (scope.hier_path + "::" + cname));
        if (design_) design_->add_list_ref("AllClasses", cd);
        UhdmNode* cts = db_.create(UhdmObjectType::ClassTypespec);
        cts->parent = cd;
        cts->set_string("VpiName", cname);
        cts->set_ref("Class_defn", cd);
        cd->add_list_ref("Class_typespecs", cts);
        TypeInfo cti; cti.typespec = cts; cti.width = 64; cti.is_two_state = true; cti.var_kind = UhdmObjectType::ClassVar;
        scope.typedefs[cname] = cti;
    }

    // Share domain recognition between typedef returns and variable declarations.
    // The return node describes an element, so attach the domain to its typespec.
    int64_t tag_array_domain(const TypeInfo& ti, UhdmNode* arr, ScopeContext& scope,
                             const text::SourceManager* sm,
                             const std::vector<const VariableDimensionSyntax*>& all_dims,
                             bool returning) {
        // Detect dynamic (`[]`), queue (`[$]`), or associative (`[*]`, `[string]`, `[int]`) array dimensions
        int64_t arr_type = UhdmVpi::VpiStaticArray;
        std::string assoc_key_type;
        UhdmNode* index_type = nullptr;
        auto record_key = [&](const TypeInfo& key) {
            arr_type = UhdmVpi::VpiAssocArray;
            assoc_key_type = key.var_kind == UhdmObjectType::StringVar ? "string" : "int";
            index_type = key.typespec;
            // Retain the resolved key type for the implicit foreach cursor.
            // The array's declaration type describes its values instead.
            if (!returning && assoc_key_type == "int" && key.var_kind != UhdmObjectType::ClassVar)
                foreach_keys_[arr] = key;
            if (key.var_kind == UhdmObjectType::ClassVar) assoc_key_type = "class";
        };
        if (!all_dims.empty()) {
            const auto* dim0 = all_dims[0];
            if (!dim0->specifier) {
                arr_type = UhdmVpi::VpiDynamicArray;
            } else if (dim0->specifier->kind == SyntaxKind::QueueDimensionSpecifier) {
                arr_type = UhdmVpi::VpiQueueArray;
            } else if (dim0->specifier->kind == SyntaxKind::WildcardDimensionSpecifier) {
                arr_type = UhdmVpi::VpiAssocArray;
                assoc_key_type = "wildcard";
            } else if (dim0->specifier->kind == SyntaxKind::RangeDimensionSpecifier) {
                const auto* rds = static_cast<const RangeDimensionSpecifierSyntax*>(dim0->specifier);
                if (rds->selector && rds->selector->kind == SyntaxKind::BitSelect) {
                    const auto* bs = static_cast<const BitSelectSyntax*>(rds->selector);
                    if (bs->expr) {
                        if (bs->expr->kind == SyntaxKind::StringType) {
                            arr_type = UhdmVpi::VpiAssocArray;
                            assoc_key_type = "string";
                        } else if (bs->expr->kind == SyntaxKind::IntType ||
                                   bs->expr->kind == SyntaxKind::IntegerType ||
                                   bs->expr->kind == SyntaxKind::ShortIntType ||
                                   bs->expr->kind == SyntaxKind::LongIntType ||
                                   bs->expr->kind == SyntaxKind::ByteType ||
                                   bs->expr->kind == SyntaxKind::BitType ||
                                   bs->expr->kind == SyntaxKind::LogicType) {
                            record_key(resolve_data_type(static_cast<const DataTypeSyntax*>(bs->expr), scope, arr, sm));
                        } else if (bs->expr->kind == SyntaxKind::IdentifierName) {
                            // `[key_t]` where key_t is a typedef: an associative array (a parameter/constant would be a size)
                            const std::string kn(static_cast<const IdentifierNameSyntax*>(bs->expr)->identifier.value_text());
                            if (const TypeInfo* kti = scope.lookup_typedef(kn)) {
                                record_key(*kti);
                            }
                        } else if (bs->expr->kind == SyntaxKind::NamedType) {
                            const auto* nt = static_cast<const NamedTypeSyntax*>(bs->expr);
                            std::string kn = extract_name_text(nt->name);
                            if (const TypeInfo* kti = scope.lookup_typedef(kn)) {
                                record_key(*kti);
                            }
                        }
                    }
                }
            }
        }
        if (!returning) arr->set_int("VpiArrayType", arr_type);
        if (!returning && !assoc_key_type.empty()) arr->set_string("VpiDecompile", assoc_key_type);
        // Retain the key independently of the element. Packed bounds and
        // signedness control index conversion and iteration order.
        if (index_type || returning) {
            auto* ats = db_.create(UhdmObjectType::ArrayTypespec);
            ats->parent = arr;
            ats->set_int("VpiArrayType", arr_type);
            if (!assoc_key_type.empty()) ats->set_string("VpiName", "assoc_" + assoc_key_type);
            if (index_type) ats->set_ref("Index_typespec", wrap_ref_typespec(index_type, ats));
            if (ti.typespec) ats->set_ref("Elem_typespec", wrap_ref_typespec(ti.typespec, ats));
            arr->set_ref("Typespec", wrap_ref_typespec(ats, arr));
        }

        return arr_type;
    }

    void tag_container_return(const TypeInfo& ti, UhdmNode* rv, ScopeContext& scope,
                              const text::SourceManager* sm) {
        if (!ti.typedef_udims.empty())
            if (tag_array_domain(ti, rv, scope, sm, ti.typedef_udims, true) == UhdmVpi::VpiStaticArray) {
                auto* ts = rv->get_field_ref("Typespec")->get_field_ref("Actual_typespec");
                for (const auto* dim : ti.typedef_udims) {
                    if (auto range = eval_dim_range(dim, scope))
                        ts->add_list_ref("Ranges", make_range(range->first, range->second, ts));
                    else add_error("unresolved fixed array function result dimension");
                }
            }
    }

    UhdmNode* create_var_node(const TypeInfo& ti, const std::string& name, UhdmNode* owner, const text::SourceManager* sm) {
        (void)sm;
        UhdmNode* v = db_.create(ti.var_kind);
        v->parent = owner;
        v->set_string("VpiName", name);
        v->set_int("VpiSize", ti.width);
        v->set_bool("VpiSigned", ti.is_signed);
        if (ti.typespec) v->set_ref("Typespec", wrap_ref_typespec(ti.typespec, v));
        if (ti.has_explicit_range && (ti.var_kind == UhdmObjectType::LogicVar || ti.var_kind == UhdmObjectType::BitVar)) {
            v->set_bool("VpiVector", true);
        }
        if (ti.packed_dims.size() >= 2 && (ti.var_kind == UhdmObjectType::LogicVar || ti.var_kind == UhdmObjectType::BitVar)) {
            for (const auto& d : ti.packed_dims) v->add_list_ref("Ranges", make_range(d.first, d.second, v));
        }
        return v;
    }

    // Match the declaration graph rather than counting brackets in the
    // source. A selector consumes one axis, a push consumes one more.
    static size_t nested_rank(UhdmNode* target, ScopeContext& scope) {
        if (!target) return 0;
        const bool selected = target->object_type()==UhdmObjectType::BitSelect;
        if (!selected && target->object_type()!=UhdmObjectType::RefObj) return 0;
        auto* decl = target->get_field_ref("Actual_group");
        if (!decl) decl = scope.lookup_decl(target->name());
        size_t rank = 0;
        while (decl && decl->object_type()==UhdmObjectType::ArrayVar) {
            auto children = decl->get_field_list("Variables");
            if (children.size()!=1) return 0;
            ++rank;
            decl = children.front();
        }
        return rank>1 ? rank-size_t(selected) : 0;
    }

    // Unpacked sequence boundaries carry shape. Never simplify a one-item
    // row to its item or an empty row to a zero-width scalar concatenation.
    UhdmNode* lower_sequence_pattern(const ExpressionSyntax* expr, size_t rank, ScopeContext& scope,
                                     UhdmNode* parent, const text::SourceManager* sm) {
        if (rank && expr->kind == SyntaxKind::AssignmentPatternExpression) {
            auto* pattern = static_cast<const AssignmentPatternExpressionSyntax*>(expr)->pattern;
            if (pattern && pattern->kind == SyntaxKind::SimpleAssignmentPattern) {
                auto* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, expr, sm);
                op->set_int("VpiOpType", UhdmVpi::VpiAssignmentPatternOp);
                for (auto* item : static_cast<const SimpleAssignmentPatternSyntax*>(pattern)->items)
                    op->add_list_ref("Operands", lower_sequence_pattern(item, rank - 1, scope, op, sm));
                return op;
            }
        }
        if (rank && expr->kind==SyntaxKind::ConcatenationExpression) {
            auto* op = db_.create(UhdmObjectType::Operation);
            op->parent = parent;
            set_loc(op, expr, sm);
            op->set_int("VpiOpType", UhdmVpi::VpiConcatOp);
            for (auto* item : static_cast<const ConcatenationExpressionSyntax*>(expr)->expressions)
                op->add_list_ref("Operands", lower_sequence_pattern(item,rank-1,scope,op,sm));
            return op;
        }
        // At a leaf, a concatenation is packed again.
        const bool saved = pat_uarr_target_;
        pat_uarr_target_ = false;
        auto* result = lower_expr(expr, scope, parent, sm);
        pat_uarr_target_ = saved;
        return result;
    }

    UhdmNode* emit_signal_decl(ScopeContext& scope, UhdmNode* owner, const std::string& name,
                               const TypeInfo& ti, bool is_net, const DeclaratorSyntax* decl,
                               bool is_port, const text::SourceManager* sm) {
        // Check for unpacked dimensions -> array_var
        std::vector<const VariableDimensionSyntax*> all_dims;
        // Declarator dimensions enclose the dimensions inherited from the typedef.
        if (decl) for (const auto* d : decl->dimensions) all_dims.push_back(d);
        for (const auto* d : ti.typedef_udims) all_dims.push_back(d);
        if (decl && !all_dims.empty()) {
            UhdmNode* arr = db_.create(UhdmObjectType::ArrayVar);
            arr->parent = owner;
            set_loc(arr, decl, sm);
            arr->set_string("VpiName", name);
            arr->set_string("VpiFullName", scope.hier_path + "." + name);
            arr->set_int("VpiArrayType", UhdmVpi::VpiStaticArray);

            const auto arr_type = tag_array_domain(ti, arr, scope, sm, all_dims, false);
            // A flattened multidimensional array is not one fixed axis.
            // Require a resolved dimension before exposing it to draws.
            if (owner->object_type() == UhdmObjectType::ClassDefn && all_dims.size()==1 &&
                arr_type==UhdmVpi::VpiStaticArray && eval_dim_range(all_dims[0], scope)) {
                auto* shape = db_.create(UhdmObjectType::Attribute);
                shape->parent = arr;
                shape->set_string("VpiName", "vfe.fixed_sequence.1");
                arr->add_list_ref("Attributes", shape);
            }
            // Preserve boundedness across nested axes. Consumers which cannot
            // enforce a maximum must diagnose growth instead of overfilling.
            for (const auto* dim : all_dims) {
                if (dim && dim->specifier && dim->specifier->kind==SyntaxKind::QueueDimensionSpecifier &&
                    static_cast<const QueueDimensionSpecifierSyntax*>(dim->specifier)->maxSizeClause) {
                    auto* marker = db_.create(UhdmObjectType::Attribute);
                    marker->parent = arr;
                    marker->set_string("VpiName","vfe.bounded_queue.1");
                    arr->add_list_ref("Attributes",marker);
                    break;
                }
            }
            // VpiQueueArray alone loses the distinction between [$] and
            // [$:limit]. Permit resizing only for known unbounded axes.
            if (owner->object_type() == UhdmObjectType::ClassDefn && all_dims.size() == 1 &&
                (arr_type == UhdmVpi::VpiDynamicArray ||
                 (arr_type == UhdmVpi::VpiQueueArray && all_dims[0]->specifier &&
                  all_dims[0]->specifier->kind == SyntaxKind::QueueDimensionSpecifier &&
                  !static_cast<const QueueDimensionSpecifierSyntax*>(all_dims[0]->specifier)->maxSizeClause))) {
                auto* shape = db_.create(UhdmObjectType::Attribute);
                shape->parent = arr;
                shape->set_string("VpiName", "vfe.unbounded_sequence.1");
                arr->add_list_ref("Attributes", shape);
            }
            // A queue has no static stride. Preserve the outer domain and
            // attach a separate row instead of inventing a [0:0] dimension.
            const bool queue_rows = all_dims.size()==2 && all_dims[1]->specifier &&
                all_dims[1]->specifier->kind==SyntaxKind::QueueDimensionSpecifier;
            if (arr_type == UhdmVpi::VpiStaticArray) {
                std::vector<std::pair<int64_t, int64_t>> eval_ranges;
                bool fixed=true;
                for (const auto* dim : all_dims) {
                    if (queue_rows && dim==all_dims[1]) break;
                    auto range=eval_dim_range(dim,scope);
                    fixed &= range.has_value();
                    eval_ranges.push_back(range.value_or(std::pair<int64_t, int64_t>{0, 0}));
                }
                if (!eval_ranges.empty()) {
                    ArrayDimInfo adi;
                    adi.dims.resize(eval_ranges.size());
                    int64_t stride = 1;
                    for (size_t i = eval_ranges.size(); i-- > 0;) {
                        int64_t l = eval_ranges[i].first;
                        int64_t r = eval_ranges[i].second;
                        int64_t len = std::abs(l - r) + 1;
                        adi.dims[i] = ArrayDimInfo::Dim{l, r, std::min(l, r), len, stride};
                        stride *= len;
                    }
                    adi.total_depth = stride;
                    if (options_.flatten_multidim_arrays && eval_ranges.size() > 1) {
                        // Flat storage loses the original axes. Keep resolved bounds
                        // for member paths that cannot use the lexical dimension map.
                        if (fixed) for (auto [left,right] : eval_ranges) {
                            auto* axis=db_.create(UhdmObjectType::Attribute);
                            axis->parent=arr;
                            axis->set_string("VpiName","vfe.fixed_axis.1");
                            axis->set_string("VpiValue",std::to_string(left)+":"+std::to_string(right));
                            arr->add_list_ref("Attributes",axis);
                        }
                        arr->add_list_ref("Ranges", make_range(0, std::max<int64_t>(0, adi.total_depth - 1), arr));
                    } else {
                        for (const auto& rng : eval_ranges)
                            arr->add_list_ref("Ranges", make_range(rng.first, rng.second, arr));
                    }
                    scope.array_dims[name] = std::move(adi);
                }
            }
            // A dynamic outer axis cannot be represented by a fixed flat
            // stride. Describe each inner domain before the scalar leaf.
            const bool nested = queue_rows || (all_dims.size() > 1 &&
                (arr_type == UhdmVpi::VpiDynamicArray || arr_type == UhdmVpi::VpiQueueArray));
            UhdmNode* container = arr;
            if (nested) {
                for (size_t i = 1; i < all_dims.size(); ++i) {
                    auto* inner = db_.create(UhdmObjectType::ArrayVar);
                    inner->parent = container;
                    set_loc(inner, all_dims[i], sm);
                    auto domain = tag_array_domain(ti, inner, scope, sm, {all_dims[i]}, false);
                    if (domain == UhdmVpi::VpiStaticArray) {
                        if (auto bounds = eval_dim_range(all_dims[i], scope))
                            inner->add_list_ref("Ranges", make_range(bounds->first, bounds->second, inner));
                        else add_error("unresolved nested sequence dimension for " + name);
                    }
                    container->add_list_ref("Variables", inner);
                    container = inner;
                }
            }
            UhdmNode* elem = create_var_node(ti, name, container, sm);
            set_loc(elem, decl, sm);
            container->add_list_ref("Variables", elem);
            if (!is_port && decl && decl->initializer && decl->initializer->expr) {
                const bool saved_uarr = pat_uarr_target_;
                pat_uarr_target_ = (arr_type == UhdmVpi::VpiStaticArray || arr_type == UhdmVpi::VpiDynamicArray || arr_type == UhdmVpi::VpiQueueArray);
                // A declaration has the same pattern target as a later
                // assignment. Otherwise structured keys collapse to a scalar.
                const bool saved_assoc = pat_assoc_target_;
                pat_assoc_target_ = arr_type == UhdmVpi::VpiAssocArray;
                arr->set_ref("Expr", nested
                    ? lower_sequence_pattern(decl->initializer->expr, all_dims.size(), scope, arr, sm)
                    : lower_expr(decl->initializer->expr, scope, arr, sm));
                pat_assoc_target_ = saved_assoc;
                pat_uarr_target_ = saved_uarr;
            }
            owner->add_list_ref("Variables", arr);
            scope.decls[name] = arr;
            scope.decl_types[name] = ti;
            return arr;
        }

        UhdmNode* sig = nullptr;
        // `input string s` / `input real r` / `input MyClass c`: these types cannot be nets, so the port is a variable.
        if (is_net && (ti.var_kind == UhdmObjectType::StringVar || ti.var_kind == UhdmObjectType::ClassVar)) is_net = false;
        if (is_net) {
            sig = db_.create(UhdmObjectType::LogicNet);
            sig->parent = owner;
            if (decl) set_loc(sig, decl, sm);
            sig->set_string("VpiName", name);
            sig->set_string("VpiFullName", scope.hier_path + "." + name);
            sig->set_int("VpiNetType", UhdmVpi::VpiWire);
            sig->set_int("VpiSize", ti.width);
            sig->set_bool("VpiSigned", ti.is_signed);
            if (ti.typespec) sig->set_ref("Typespec", wrap_ref_typespec(ti.typespec, sig));
            if (ti.has_explicit_range) {
                sig->set_bool("VpiVector", true);
            }
            owner->add_list_ref("Nets", sig);
        } else {
            sig = create_var_node(ti, name, owner, sm);
            if (decl) set_loc(sig, decl, sm);
            sig->set_string("VpiFullName", scope.hier_path + "." + name);
            if (!is_port && decl && decl->initializer && decl->initializer->expr) {
                UhdmNode* init_expr = lower_expr(decl->initializer->expr, scope, sig, sm);
                sig->set_ref("Expr", init_expr);
            }
            owner->add_list_ref("Variables", sig);
        }
        scope.decls[name] = sig;
        scope.decl_types[name] = ti;
        return sig;
    }

    UhdmNode* create_port(UhdmNode* inst, const std::string& name, int64_t dir, UhdmNode* sig,
                          const TypeInfo& ti, int64_t index, const SyntaxNode* syn, const text::SourceManager* sm) {
        UhdmNode* port = db_.create(UhdmObjectType::Port);
        port->parent = inst;
        set_loc(port, syn, sm);
        port->set_string("VpiName", name);
        port->set_int("VpiDirection", dir);
        port->set_int("VpiSize", ti.width);
        port->set_int("VpiPortIndex", index);
        if (ti.typespec) port->set_ref("Typespec", wrap_ref_typespec(ti.typespec, port));
        UhdmNode* low = make_ref_obj(name, sig, port);
        port->set_ref("Low_conn", low);
        inst->add_list_ref("Ports", port);
        return port;
    }

    UhdmNode* make_ref_obj(const std::string& name, UhdmNode* actual, UhdmNode* parent) {
        UhdmNode* r = db_.create(UhdmObjectType::RefObj);
        r->parent = parent;
        r->set_string("VpiName", name);
        if (actual) {
            r->set_ref("Actual_group", actual);
            if (actual->object_type() == UhdmObjectType::Parameter) {
                int64_t sz = actual->get_field_int("VpiSize");
                if (sz > 0) r->set_int("VpiSize", sz);
            }
        }
        return r;
    }

    // ------------------------------------------------------------------------
    // Statement Lowering
    // ------------------------------------------------------------------------

    UhdmNode* lower_stmt(const StatementSyntax* stmt, ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        if (!stmt) return nullptr;
        switch (stmt->kind) {
            case SyntaxKind::BlockingEventTriggerStatement:
            case SyntaxKind::NonblockingEventTriggerStatement: {
                // An event occurrence has no persistent logic value. Until
                // the target has named-event storage and region-aware wakeup,
                // do not drop the trigger or substitute a bit assignment.
                auto* event = db_.create(UhdmObjectType::EventStmt);
                event->parent = parent;
                set_loc(event, stmt, sm);
                const bool blocking = stmt->kind == SyntaxKind::BlockingEventTriggerStatement;
                event->set_bool("VpiBlocking", blocking);
                add_error("VFE_UNSUPPORTED_EVENT_TRIGGER " + event->file + ":" +
                          std::to_string(event->line_no) + ":" + std::to_string(event->column_no) +
                          (blocking ? " ->" : " ->>") + " requires named-event scheduling");
                return event;
            }
            // Child synchronization and cancellation are observable even
            // though neither statement has an operand.
            case SyntaxKind::WaitForkStatement:
            case SyntaxKind::DisableForkStatement:
            case SyntaxKind::EmptyStatement: {
                UhdmNode* n = db_.create(stmt->kind == SyntaxKind::WaitForkStatement ? UhdmObjectType::WaitFork :
                    stmt->kind == SyntaxKind::DisableForkStatement ? UhdmObjectType::DisableFork : UhdmObjectType::NullStmt);
                n->parent = parent;
                set_loc(n, stmt, sm);
                return n;
            }
            case SyntaxKind::SequentialBlockStatement:
            case SyntaxKind::ParallelBlockStatement: {
                const auto* blk = static_cast<const BlockStatementSyntax*>(stmt);
                bool has_name = (blk->blockName && !blk->blockName->name.is_empty());
                bool is_fork = (stmt->kind == SyntaxKind::ParallelBlockStatement);
                UhdmObjectType kind = is_fork
                    ? (has_name ? UhdmObjectType::NamedFork : UhdmObjectType::ForkStmt)
                    : (has_name ? UhdmObjectType::NamedBegin : UhdmObjectType::Begin);
                UhdmNode* b = db_.create(kind);
                b->parent = parent;
                set_loc(b, blk, sm);
                // The terminator determines when the parent may resume.
                if (is_fork) {
                    const auto end = blk->end.kind;
                    b->set_int("VpiJoinType", end == TokenKind::JoinNoneKeyword ? UhdmVpi::VpiJoinNone :
                               end == TokenKind::JoinAnyKeyword ? UhdmVpi::VpiJoinAny : UhdmVpi::VpiJoin);
                }
                if (has_name)
                    b->set_string("VpiName", std::string(blk->blockName->name.value_text()));
                ScopeContext blk_scope;
                blk_scope.scope_node = b;
                blk_scope.parent = &scope;
                blk_scope.hier_path = has_name
                    ? (scope.hier_path + "." + std::string(blk->blockName->name.value_text()))
                    : scope.hier_path;
                for (const auto* item : blk->items) {
                    if (item->kind == SyntaxKind::DataDeclaration) {
                        const auto* dd = static_cast<const DataDeclarationSyntax*>(item);
                        TypeInfo ti = resolve_data_type(dd->type, blk_scope, b, sm);
                        bool dd_static = false;
                        bool explicit_auto = false;
                        for (const auto& q : dd->modifiers) {
                            if (q.kind == TokenKind::StaticKeyword) dd_static = true;
                            if (q.kind == TokenKind::AutomaticKeyword) explicit_auto = true;
                        }
                        for (const auto* d : dd->declarators) {
                            UhdmNode* dv = emit_signal_decl(blk_scope, b, std::string(d->name.value_text()), ti, false, d, false, sm);
                            record_draw_target(dv,dd,d,ti);
                            // Even an empty automatic map needs fresh storage at
                            // each block entry. An initializer is not required.
                            if (dv && !dd_static && (d->initializer ||
                                (explicit_auto && dv->object_type() == UhdmObjectType::ArrayVar &&
                                 dv->get_field_int("VpiArrayType") == UhdmVpi::VpiAssocArray)))
                                dv->set_bool("VpiAutomatic", true);
                        }
                    } else if (item->kind == SyntaxKind::TypedefDeclaration) {
                        const auto* btd = static_cast<const TypedefDeclarationSyntax*>(item);
                        TypeInfo bti = resolve_data_type(btd->type, blk_scope, b, sm);
                        for (const auto* d : btd->dimensions) bti.typedef_udims.push_back(d);
                        if (bti.typespec) bti.typespec->set_string("VpiName", std::string(btd->name.value_text()));
                        blk_scope.typedefs[std::string(btd->name.value_text())] = bti;
                    } else {
                        if (UhdmNode* sub = lower_stmt(static_cast<const StatementSyntax*>(item), blk_scope, b, sm))
                            b->add_list_ref("Stmts", sub);
                    }
                }
                return b;
            }
            case SyntaxKind::TimingControlStatement: {
                const auto* tcs = static_cast<const TimingControlStatementSyntax*>(stmt);
                if (!tcs->timingControl)
                    return lower_stmt(tcs->statement, scope, parent, sm);
                if (tcs->timingControl->kind == SyntaxKind::DelayControl) {
                    const auto* dc = static_cast<const DelaySyntax*>(tcs->timingControl);
                    UhdmNode* node = db_.create(UhdmObjectType::DelayControl);
                    node->parent = parent;
                    set_loc(node, tcs, sm);
                    if (dc->delayValue) {
                        // A delay is executable metadata. Source reproduction can
                        // omit operands originating inside a macro or included file.
                        SyntaxPrinter delay_text(sm, 32);
                        delay_text.expand_macros = delay_text.expand_includes = true;
                        delay_text.include_trivia = false;
                        delay_text.print(*dc->delayValue);
                        node->set_string("VpiDelay", "#" + delay_text.str());
                        node->set_ref("Delay", lower_expr(dc->delayValue, scope, node, sm));
                    }
                    if (UhdmNode* body = lower_stmt(tcs->statement, scope, node, sm))
                        node->set_ref("Stmt", body);
                    return node;
                }
                UhdmNode* ec = db_.create(UhdmObjectType::EventControl);
                ec->parent = parent;
                set_loc(ec, tcs, sm);
                if (tcs->timingControl->kind == SyntaxKind::EventControlWithExpression) {
                    const auto* ecwe = static_cast<const EventControlWithExpressionSyntax*>(tcs->timingControl);
                    if (UhdmNode* cond = lower_event_expr(ecwe->expr, scope, ec, sm))
                        ec->set_ref("VpiCondition", cond);
                } else if (tcs->timingControl->kind == SyntaxKind::EventControl) {
                    const auto* ecn = static_cast<const EventControlSyntax*>(tcs->timingControl);
                    if (ecn->eventName)
                        ec->set_ref("VpiCondition", lower_expr(ecn->eventName, scope, ec, sm));
                }
                if (UhdmNode* body = lower_stmt(tcs->statement, scope, ec, sm))
                    ec->set_ref("Stmt", body);
                return ec;
            }
            case SyntaxKind::ConditionalStatement: {
                const auto* cs = static_cast<const ConditionalStatementSyntax*>(stmt);
                bool has_else = (cs->elseClause && cs->elseClause->clause);
                // A direct constant string comparison needs no numeric sizing.
                // Keep all other compound predicates for runtime evaluation.
                auto string_test = [&](const ExpressionSyntax* e) {
                    if (e->kind != SyntaxKind::EqualityExpression && e->kind != SyntaxKind::InequalityExpression)
                        return false;
                    auto* b = static_cast<const BinaryExpressionSyntax*>(e);
                    auto known = [&](const ExpressionSyntax* v) {
                        return v && (v->kind == SyntaxKind::StringLiteralExpression || v->kind == SyntaxKind::IdentifierName)
                            && eval_const_string(v, scope).has_value();
                    };
                    return known(b->left) && known(b->right);
                };
                if (auto* c0 = cs->predicate ? cs->predicate->conditions.first_node() : nullptr;
                    c0 && c0->expr && (c0->expr->kind == SyntaxKind::IdentifierName || string_test(c0->expr))) {
                    if (auto cv = eval_const(c0->expr, scope)) {
                        if (*cv != 0)
                            return lower_stmt(cs->statement, scope, parent, sm);
                        if (has_else)
                            return lower_stmt(static_cast<const StatementSyntax*>(cs->elseClause->clause), scope, parent, sm);
                        return nullptr;
                    }
                }
                UhdmNode* node = db_.create(has_else ? UhdmObjectType::IfElse : UhdmObjectType::IfStmt);
                node->parent = parent;
                set_loc(node, cs, sm);
                if (cs->uniqueOrPriority.kind == TokenKind::UniqueKeyword ||
                    cs->uniqueOrPriority.kind == TokenKind::Unique0Keyword)
                    node->set_int("VpiQualifier", UhdmVpi::VpiUniqueQualifier);
                else if (cs->uniqueOrPriority.kind == TokenKind::PriorityKeyword)
                    node->set_int("VpiQualifier", UhdmVpi::VpiPriorityQualifier);
                attach_attributes(node, cs->attributes, scope, sm);
                if (auto* c0 = cs->predicate ? cs->predicate->conditions.first_node() : nullptr) {
                    UhdmNode* cond = lower_expr(c0->expr, scope, node, sm);
                    node->set_ref("VpiCondition", cond);
                }
                if (UhdmNode* then_s = lower_stmt(cs->statement, scope, node, sm))
                    node->set_ref("VpiStmt", then_s);
                if (has_else) {
                    if (UhdmNode* else_s = lower_stmt(static_cast<const StatementSyntax*>(cs->elseClause->clause), scope, node, sm))
                        node->set_ref("VpiElseStmt", else_s);
                }
                return node;
            }
            case SyntaxKind::RandSequenceStatement: {
                // Inline finite, parameterless production graphs. Preserve a
                // fresh action for every invocation and choose rules at run time.
                const auto* seq = static_cast<const RandSequenceStatementSyntax*>(stmt);
                std::unordered_map<std::string, const ProductionSyntax*> defs;
                std::string first(seq->firstProduction.value_text());
                bool valid = true;
                for (auto* def : seq->productions) {
                    std::string name(def->name.value_text());
                    if (first.empty()) first = name;
                    if (!defs.emplace(name, def).second) valid = false;
                }
                // Ordinary expression lowering may leave a late-bound RefObj.
                // A bare production guard must already name a visible value.
                auto bound = [&](const ExpressionSyntax* e) {
                    if (!e) return false;
                    if (e->kind != SyntaxKind::IdentifierName) return true;
                    std::string id(static_cast<const IdentifierNameSyntax*>(e)->identifier.value_text());
                    if (scope.lookup_decl(id) || eval_const(e, scope)) return true;
                    auto* loc = db_.create(UhdmObjectType::UnsupportedExpr);
                    set_loc(loc, e, sm);
                    add_error("VFE_RS_GUARD " + loc->file + ":" + std::to_string(loc->line_no) +
                              " unresolved production guard " + id);
                    return false;
                };
                size_t budget = 4096;
                std::unordered_set<std::string> active;
                auto expand = [&](auto&& self, std::string name, UhdmNode* owner) -> UhdmNode* {
                    auto it = defs.find(name);
                    if (it == defs.end() || active.size() >= 32 || !budget || !active.insert(name).second)
                        return nullptr;
                    --budget;
                    const auto* def = it->second;
                    if (def->dataType || def->portList || def->rules.empty()) return nullptr;
                    const bool choice = def->rules.size() > 1;
                    auto* root = db_.create(choice ? UhdmObjectType::CaseStmt : UhdmObjectType::Begin);
                    root->parent = owner;
                    set_loc(root, def, sm);
                    if (choice) root->set_int("VpiRandType", 2);
                    for (auto* rule : def->rules) {
                        auto* wc = rule->weightClause;
                        if (rule->randJoin || (wc && (!choice || wc->codeBlock))) return nullptr;
                        auto* body = root;
                        if (choice) {
                            auto* arm = db_.create(UhdmObjectType::CaseItem);
                            arm->parent = root;
                            set_loc(arm, rule, sm);
                            auto* weight = wc ? lower_expr(wc->weight, scope, arm, sm) : make_uint_const(1);
                            if (!weight) return nullptr;
                            weight->parent = arm;
                            arm->add_list_ref("VpiExprs", weight);
                            body = db_.create(UhdmObjectType::Begin);
                            body->parent = arm;
                            set_loc(body, rule, sm);
                            arm->set_ref("Stmt", body);
                            root->add_list_ref("Case_items", arm);
                        }
                        auto invoke = [&](const RsProdItemSyntax* call, UhdmNode* p) -> UhdmNode* {
                            if (!call || call->argList) return nullptr;
                            return self(self, std::string(call->name.value_text()), p);
                        };
                        for (auto* part : rule->prods) {
                            if (!budget) return nullptr;
                            --budget;
                            UhdmNode* n = nullptr;
                            if (part->kind == SyntaxKind::RsCodeBlock) {
                                for (auto* action : static_cast<const RsCodeBlockSyntax*>(part)->items) {
                                    // break and return require production-local control flow.
                                    if (!budget) return nullptr;
                                    if (action->kind == SyntaxKind::ConditionalStatement) {
                                        auto* cs = static_cast<const ConditionalStatementSyntax*>(action);
                                        auto* pred = cs->predicate->conditions.first_node();
                                        if (!pred || !bound(pred->expr) ||
                                            cs->statement->kind != SyntaxKind::ExpressionStatement ||
                                            (cs->elseClause && cs->elseClause->clause->kind != SyntaxKind::ExpressionStatement))
                                            return nullptr;
                                    } else if (action->kind != SyntaxKind::ExpressionStatement) return nullptr;
                                    --budget;
                                    auto* a = lower_stmt(static_cast<const StatementSyntax*>(action), scope, body, sm);
                                    if (!a) return nullptr;
                                    body->add_list_ref("Stmts", a);
                                }
                                continue;
                            } else if (part->kind == SyntaxKind::RsProdItem) {
                                n = invoke(static_cast<const RsProdItemSyntax*>(part), body);
                            } else if (part->kind == SyntaxKind::RsRepeat || part->kind == SyntaxKind::RsIfElse) {
                                auto* rep = part->kind == SyntaxKind::RsRepeat ? static_cast<const RsRepeatSyntax*>(part) : nullptr;
                                auto* cond = rep ? nullptr : static_cast<const RsIfElseSyntax*>(part);
                                auto* alt = cond ? cond->elseClause : nullptr;
                                n = db_.create(rep ? UhdmObjectType::Repeat : alt ? UhdmObjectType::IfElse : UhdmObjectType::IfStmt);
                                n->parent = body;
                                set_loc(n, part, sm);
                                auto* guard = rep ? rep->expr : cond->condition;
                                if (!bound(guard)) return nullptr;
                                n->set_ref("VpiCondition", lower_expr(guard, scope, n, sm));
                                auto* yes = invoke(rep ? rep->item : cond->ifItem, n);
                                if (!yes) return nullptr;
                                n->set_ref("VpiStmt", yes);
                                if (alt) {
                                    auto* no = invoke(alt->item, n);
                                    if (!no) return nullptr;
                                    n->set_ref("VpiElseStmt", no);
                                }
                            }
                            if (!n) return nullptr;
                            body->add_list_ref("Stmts", n);
                        }
                    }
                    active.erase(name);
                    return root;
                };
                if (valid) {
                    if (auto* result = expand(expand, first, parent)) return result;
                }
                auto* bad = db_.create(UhdmObjectType::UnsupportedStmt);
                bad->parent = parent;
                set_loc(bad, stmt, sm);
                add_error("VFE_UNSUPPORTED_RANDSEQUENCE " + bad->file + ":" + std::to_string(bad->line_no) +
                          " expected finite parameterless productions with expression actions (depth 32, budget 4096)");
                return bad;
            }
            case SyntaxKind::RandCaseStatement: {
                // UHDM represents a weighted choice by a random case with
                // one weight per item and no controlling expression.
                auto* rc = static_cast<const RandCaseStatementSyntax*>(stmt);
                auto* node = db_.create(UhdmObjectType::CaseStmt);
                node->parent = parent;
                set_loc(node, rc, sm);
                node->set_int("VpiRandType", 2);
                for (auto* item : rc->items) {
                    auto* branch = db_.create(UhdmObjectType::CaseItem);
                    branch->parent = node;
                    set_loc(branch, item, sm);
                    auto* weight = lower_expr(item->expr, scope, branch, sm);
                    auto* body = lower_stmt(item->statement, scope, branch, sm);
                    if (!weight || !body) {
                        add_error("VFE_UNSUPPORTED_RANDCASE " + branch->file + ":" +
                                  std::to_string(branch->line_no) + " incomplete weighted branch");
                        return node;
                    }
                    branch->add_list_ref("VpiExprs", weight);
                    branch->set_ref("Stmt", body);
                    node->add_list_ref("Case_items", branch);
                }
                return node;
            }
            case SyntaxKind::CaseStatement: {
                const auto* cs = static_cast<const CaseStatementSyntax*>(stmt);
                UhdmNode* node = db_.create(UhdmObjectType::CaseStmt);
                node->parent = parent;
                set_loc(node, cs, sm);
                int64_t ctype = UhdmVpi::VpiCaseExact;
                if (cs->matchesOrInside.kind == TokenKind::InsideKeyword) ctype = UhdmVpi::VpiCaseInside;
                else if (cs->caseKeyword.kind == TokenKind::CaseZKeyword) ctype = UhdmVpi::VpiCaseZ;
                else if (cs->caseKeyword.kind == TokenKind::CaseXKeyword) ctype = UhdmVpi::VpiCaseX;
                node->set_int("VpiCaseType", ctype);
                bool saw_full_case = false;
                bool saw_parallel_case = false;
                attach_attributes(node, cs->attributes, scope, sm, &saw_full_case, &saw_parallel_case);
                int64_t qual = UhdmVpi::VpiNoQualifier;
                if (cs->uniqueOrPriority.kind == TokenKind::UniqueKeyword ||
                    cs->uniqueOrPriority.kind == TokenKind::Unique0Keyword)
                    qual = UhdmVpi::VpiUniqueQualifier;
                else if (cs->uniqueOrPriority.kind == TokenKind::PriorityKeyword)
                    qual = UhdmVpi::VpiPriorityQualifier;
                else if (saw_full_case && saw_parallel_case)
                    qual = UhdmVpi::VpiUniqueQualifier;
                else if (saw_full_case)
                    qual = UhdmVpi::VpiPriorityQualifier;
                if (qual != UhdmVpi::VpiNoQualifier)
                    node->set_int("VpiQualifier", qual);
                node->set_ref("VpiCondition", lower_expr(cs->expr, scope, node, sm));
                for (const auto* item : cs->items) {
                    UhdmNode* ci = db_.create(UhdmObjectType::CaseItem);
                    ci->parent = node;
                    set_loc(ci, item, sm);
                    if (item->kind == SyntaxKind::StandardCaseItem) {
                        const auto* sci = static_cast<const StandardCaseItemSyntax*>(item);
                        for (const auto* e : sci->expressions) {
                            if (e->kind == SyntaxKind::ValueRangeExpression) {
                                const auto* vre = static_cast<const ValueRangeExpressionSyntax*>(e);
                                // An inside range is an ordered predicate, not a set of
                                // integers. Keep both expressions, including dynamic bounds.
                                auto* range = db_.create(UhdmObjectType::Range);
                                range->parent = ci;
                                set_loc(range, e, sm);
                                range->set_ref("Left_expr", lower_expr(vre->left, scope, range, sm));
                                range->set_ref("Right_expr", lower_expr(vre->right, scope, range, sm));
                                ci->add_list_ref("VpiExprs", range);
                            } else {
                                ci->add_list_ref("VpiExprs", lower_expr(e, scope, ci, sm));
                            }
                        }
                        if (UhdmNode* st = lower_stmt(static_cast<const StatementSyntax*>(sci->clause), scope, ci, sm))
                            ci->set_ref("Stmt", st);
                    } else if (item->kind == SyntaxKind::DefaultCaseItem) {
                        const auto* dci = static_cast<const DefaultCaseItemSyntax*>(item);
                        if (UhdmNode* st = lower_stmt(static_cast<const StatementSyntax*>(dci->clause), scope, ci, sm))
                            ci->set_ref("Stmt", st);
                    }
                    node->add_list_ref("Case_items", ci);
                }
                return node;
            }
            case SyntaxKind::ForLoopStatement: {
                const auto* fl = static_cast<const ForLoopStatementSyntax*>(stmt);
                UhdmNode* node = db_.create(UhdmObjectType::ForStmt);
                node->parent = parent;
                set_loc(node, fl, sm);
                ScopeContext loop_scope;
                loop_scope.scope_node = node;
                loop_scope.parent = &scope;
                loop_scope.hier_path = scope.hier_path;
                std::optional<TypeInfo> prev_for_ti;
                for (const auto* init_n : fl->initializers) {
                    if (init_n->kind == SyntaxKind::ForVariableDeclaration) {
                        const auto* fvd = static_cast<const ForVariableDeclarationSyntax*>(init_n);
                        TypeInfo ti = ((!fvd->type || fvd->type->kind == SyntaxKind::ImplicitType) && prev_for_ti) ? *prev_for_ti : resolve_data_type(fvd->type, loop_scope, node, sm);
                        prev_for_ti = ti;
                        std::string vname(fvd->declarator->name.value_text());
                        UhdmNode* v = emit_signal_decl(loop_scope, node, vname, ti, false, fvd->declarator, true, sm);
                        if (fvd->declarator->initializer && fvd->declarator->initializer->expr) {
                            UhdmNode* asgn = db_.create(UhdmObjectType::Assignment);
                            asgn->parent = node;
                            asgn->set_bool("VpiBlocking", true);
                            asgn->set_ref("Lhs", make_ref_obj(vname, v, asgn));
                            asgn->set_ref("Rhs", lower_expr(fvd->declarator->initializer->expr, loop_scope, asgn, sm));
                            node->add_list_ref("VpiForInitStmts", asgn);
                            node->set_ref("VpiForInitStmt", asgn);
                        }
                    } else {
                        if (UhdmNode* asgn = lower_expr_as_stmt(static_cast<const ExpressionSyntax*>(init_n), loop_scope, node, sm)) {
                            node->add_list_ref("VpiForInitStmts", asgn);
                            node->set_ref("VpiForInitStmt", asgn);
                        }
                    }
                }
                if (fl->stopExpr)
                    node->set_ref("VpiCondition", lower_expr(fl->stopExpr, loop_scope, node, sm));
                for (const auto* step_n : fl->steps) {
                    if (UhdmNode* asgn = lower_expr_as_stmt(static_cast<const ExpressionSyntax*>(step_n), loop_scope, node, sm)) {
                        node->add_list_ref("VpiForIncStmts", asgn);
                        node->set_ref("VpiForIncStmt", asgn);
                    }
                }
                if (UhdmNode* body = lower_stmt(fl->statement, loop_scope, node, sm))
                    node->set_ref("VpiStmt", body);
                return node;
            }
            case SyntaxKind::ForeachLoopStatement: {
                const auto* fe = static_cast<const ForeachLoopStatementSyntax*>(stmt);
                if (!fe->loopList || fe->loopList->loopVariables.empty())
                    return lower_stmt(fe->statement, scope, parent, sm);
                std::string arr_name;
                if (fe->loopList->arrayName && fe->loopList->arrayName->kind == SyntaxKind::IdentifierName)
                    arr_name = std::string(static_cast<const IdentifierNameSyntax*>(fe->loopList->arrayName)->identifier.value_text());
                int64_t left_b = 0, right_b = 0;
                UhdmNode* dyn_arr_decl = nullptr;
                if (UhdmNode* d = scope.lookup_decl(arr_name); d && d->object_type() == UhdmObjectType::ArrayVar) {
                    int64_t at = d->get_field_int("VpiArrayType");
                    if (at == UhdmVpi::VpiDynamicArray || at == UhdmVpi::VpiQueueArray) dyn_arr_decl = d;
                }
                if (!dyn_arr_decl) {
                    if (auto* ad = scope.lookup_array_dims(arr_name); ad && !ad->dims.empty()) {
                        left_b = ad->dims[0].left;
                        right_b = ad->dims[0].right;
                    } else if (auto* dt = scope.lookup_decl_type(arr_name)) {
                        left_b = dt->has_explicit_range ? dt->left : (dt->width - 1);
                        right_b = dt->has_explicit_range ? dt->right : 0;
                    }
                }
                // `foreach (obj.arr[i])` / `foreach (s.f[i])`: the array is not a local identifier, so its bounds are not
                // known here; iterate 0 .. arr.size()-1 like a dynamic array (codegen resolves the size).
                const bool expr_arr = !dyn_arr_decl && arr_name.empty() && fe->loopList->arrayName;
                std::string vname = extract_name_text(fe->loopList->loopVariables.first_node());
                if (vname.empty()) vname = "_fe_i";
                UhdmNode* node = db_.create(UhdmObjectType::ForStmt);
                node->parent = parent;
                set_loc(node, fe, sm);
                ScopeContext loop_scope;
                loop_scope.scope_node = node;
                loop_scope.parent = &scope;
                loop_scope.hier_path = scope.hier_path;
                UhdmNode* mod_owner = node;
                for (const ScopeContext* sc = &scope; sc; sc = sc->parent) {
                    if (sc->scope_node && sc->scope_node->object_type() == UhdmObjectType::ModuleInst) {
                        mod_owner = sc->scope_node;
                        break;
                    }
                }
                TypeInfo int_ti;
                int_ti.width = 32;
                int_ti.is_signed = true;
                int_ti.is_two_state = true;
                int_ti.var_kind = UhdmObjectType::IntVar;
                int_ti.typespec = db_.create(UhdmObjectType::IntTypespec);
                int_ti.typespec->parent = mod_owner;
                int_ti.typespec->set_bool("VpiSigned", true);
                // A sparse map has no contiguous bounds. Reuse the normal for-loop
                // increment so continue advances to the next real key. Bind the
                // cursor to this loop, even if a module variable shares its name.
                if (auto* map = scope.lookup_decl(arr_name);
                    map && map->object_type() == UhdmObjectType::ArrayVar &&
                    map->get_field_int("VpiArrayType") == UhdmVpi::VpiAssocArray &&
                    (map->get_field_string("VpiDecompile") == "string" || foreach_keys_.contains(map))) {
                    if (fe->loopList->loopVariables.size() != 1) {
                        add_error("VFE_UNSUPPORTED_FOREACH " + node->file + ":" +
                                  std::to_string(node->line_no) + " multidimensional associative iteration");
                        return node;
                    }
                    TypeInfo key_ti;
                    if (auto key = foreach_keys_.find(map); key != foreach_keys_.end()) {
                        key_ti = key->second;
                    } else {
                        key_ti.width = 64;
                        key_ti.is_two_state = true;
                        key_ti.var_kind = UhdmObjectType::StringVar;
                        key_ti.typespec = db_.create(UhdmObjectType::StringTypespec);
                        key_ti.typespec->parent = node;
                    }
                    auto* key = emit_signal_decl(loop_scope, node, vname, key_ti, false, nullptr, true, sm);
                    const std::string status_name = "$foreach_valid";
                    auto* valid = emit_signal_decl(loop_scope, node, status_name, int_ti, false, nullptr, true, sm);
                    auto step = [&](const char* method) {
                        auto* assign = db_.create(UhdmObjectType::Assignment);
                        assign->parent = node;
                        assign->set_bool("VpiBlocking", true);
                        assign->set_ref("Lhs", make_ref_obj(status_name, valid, assign));
                        auto* call = db_.create(UhdmObjectType::MethodFuncCall);
                        call->parent = assign;
                        set_loc(call, fe, sm);
                        call->set_string("VpiName", method);
                        call->set_ref("Prefix", make_ref_obj(arr_name, map, call));
                        call->add_list_ref("Tf_call_args", make_ref_obj(vname, key, call));
                        assign->set_ref("Rhs", call);
                        return assign;
                    };
                    auto* first = step("first");
                    auto* next = step("next");
                    node->add_list_ref("VpiForInitStmts", first);
                    node->set_ref("VpiForInitStmt", first);
                    node->set_ref("VpiCondition", make_ref_obj(status_name, valid, node));
                    node->add_list_ref("VpiForIncStmts", next);
                    node->set_ref("VpiForIncStmt", next);
                    if (auto* body = lower_stmt(fe->statement, loop_scope, node, sm))
                        node->set_ref("VpiStmt", body);
                    return node;
                }
                // Lower each declared axis separately. A jagged row has no
                // global extent. Its length must come from the current outer
                // selection, and both iterators must shadow enclosing names.
                auto* array = scope.lookup_decl(arr_name);
                if (array && array->object_type()==UhdmObjectType::ArrayVar &&
                    fe->loopList->loopVariables.size()>1) {
                    const auto children = array->get_field_list("Variables");
                    if (children.size()==1 && children[0]->object_type()==UhdmObjectType::ArrayVar) {
                        std::vector<std::string> names;
                        for (auto* var : fe->loopList->loopVariables)
                            names.push_back(var ? extract_name_text(var) : std::string());
                        auto reject = [&]() {
                            add_error("VFE_UNSUPPORTED_FOREACH "+node->file+":"+
                                      std::to_string(node->line_no)+" expected two explicit sequence indices");
                            return node;
                        };
                        if (names.size()!=2 || names[0].empty() || names[1].empty() ||
                            names[0]==names[1]) return reject();
                        auto* inner = db_.create(UhdmObjectType::ForStmt);
                        inner->parent = node;
                        set_loc(inner,fe,sm);
                        node->set_ref("VpiStmt",inner);
                        ScopeContext row_scope;
                        row_scope.scope_node = inner;
                        row_scope.parent = &loop_scope;
                        row_scope.hier_path = scope.hier_path;
                        UhdmNode* outer_index = nullptr;
                        for (unsigned axis=0; axis<2; ++axis) {
                            auto* dimension = axis ? children.front() : array;
                            auto kind = dimension->get_field_int("VpiArrayType");
                            auto* loop = axis ? inner : node;
                            const auto& name = names[axis];
                            auto* index = emit_signal_decl(axis ? row_scope : loop_scope,loop,name,int_ti,
                                                           false,nullptr,true,sm);
                            if (!axis) outer_index = index;
                            int64_t start = 0, end = 0;
                            const bool fixed = kind==UhdmVpi::VpiStaticArray;
                            if (fixed) {
                                auto ranges = dimension->get_field_list("Ranges");
                                if (ranges.size()!=1) return reject();
                                auto l = parse_const_node_i64(ranges.front()->get_field_ref("Left_expr"));
                                auto r = parse_const_node_i64(ranges.front()->get_field_ref("Right_expr"));
                                // Leave room for the terminal increment in a signed int.
                                if (!l || !r || std::min(*l,*r)<=INT32_MIN || std::max(*l,*r)>=INT32_MAX)
                                    return reject();
                                start=*l;
                                end=*r;
                            } else if (kind!=UhdmVpi::VpiQueueArray && kind!=UhdmVpi::VpiDynamicArray)
                                return reject();
                            const bool down = start>end;
                            auto assignment = [&](UhdmNode* rhs) {
                                auto* stmt = db_.create(UhdmObjectType::Assignment);
                                stmt->parent=loop;
                                stmt->set_bool("VpiBlocking",true);
                                stmt->set_ref("Lhs",make_ref_obj(name,index,stmt));
                                rhs->parent=stmt;
                                stmt->set_ref("Rhs",rhs);
                                return stmt;
                            };
                            auto* init=assignment(make_uint_const(start,32,true));
                            loop->set_ref("VpiForInitStmt",init);
                            loop->add_list_ref("VpiForInitStmts",init);
                            auto* test=db_.create(UhdmObjectType::Operation);
                            test->parent=loop;
                            test->set_int("VpiOpType",!fixed ? UhdmVpi::VpiLtOp :
                                          down ? UhdmVpi::VpiGeOp : UhdmVpi::VpiLeOp);
                            test->add_list_ref("Operands",make_ref_obj(name,index,test));
                            UhdmNode* limit=nullptr;
                            if (fixed) limit=make_uint_const(end,32,true);
                            else {
                                limit=db_.create(UhdmObjectType::MethodFuncCall);
                                limit->set_string("VpiName","size");
                                set_loc(limit,fe,sm);
                                if (!axis) limit->set_ref("Prefix",make_ref_obj(arr_name,array,limit));
                                else {
                                    auto* row=db_.create(UhdmObjectType::BitSelect);
                                    row->parent=limit;
                                    set_loc(row,fe,sm);
                                    row->set_string("VpiName",arr_name);
                                    row->set_ref("Actual_group",array);
                                    row->set_ref("VpiIndex",make_ref_obj(names[0],outer_index,row));
                                    limit->set_ref("Prefix",row);
                                }
                            }
                            limit->parent=test;
                            test->add_list_ref("Operands",limit);
                            loop->set_ref("VpiCondition",test);
                            auto* step=db_.create(UhdmObjectType::Operation);
                            step->set_int("VpiOpType",down ? UhdmVpi::VpiSubOp : UhdmVpi::VpiAddOp);
                            step->add_list_ref("Operands",make_ref_obj(name,index,step));
                            auto* one=make_uint_const(1,32,true);
                            one->parent=step;
                            step->add_list_ref("Operands",one);
                            auto* inc=assignment(step);
                            loop->set_ref("VpiForIncStmt",inc);
                            loop->add_list_ref("VpiForIncStmts",inc);
                        }
                        if (auto* body = lower_stmt(fe->statement,row_scope,inner,sm))
                            inner->set_ref("VpiStmt",body);
                        return node;
                    }
                }
                UhdmNode* v = emit_signal_decl(loop_scope, mod_owner, vname, int_ti, false, nullptr, true, sm);

                UhdmNode* init_a = db_.create(UhdmObjectType::Assignment);
                init_a->parent = node;
                init_a->set_bool("VpiBlocking", true);
                init_a->set_ref("Lhs", make_ref_obj(vname, v, init_a));
                UhdmNode* init_c = make_uint_const(left_b, 32, left_b < 0);
                init_c->parent = init_a;
                init_a->set_ref("Rhs", init_c);
                node->add_list_ref("VpiForInitStmts", init_a);
                node->set_ref("VpiForInitStmt", init_a);

                bool asc = (dyn_arr_decl || expr_arr) ? true : (left_b <= right_b);
                UhdmNode* cond = db_.create(UhdmObjectType::Operation);
                cond->parent = node;
                cond->set_int("VpiOpType", (dyn_arr_decl || expr_arr) ? UhdmVpi::VpiLtOp : (asc ? UhdmVpi::VpiLeOp : UhdmVpi::VpiGeOp));
                cond->add_list_ref("Operands", make_ref_obj(vname, v, cond));
                if (expr_arr) {
                    UhdmNode* szc = db_.create(UhdmObjectType::MethodFuncCall);
                    szc->parent = cond;
                    szc->set_string("VpiName", "size");
                    szc->set_ref("Prefix", lower_expr(static_cast<const ExpressionSyntax*>(fe->loopList->arrayName), scope, szc, sm));
                    cond->add_list_ref("Operands", szc);
                } else if (dyn_arr_decl) {
                    UhdmNode* szc = db_.create(UhdmObjectType::MethodFuncCall);
                    szc->parent = cond;
                    szc->set_string("VpiName", "size");
                    szc->set_ref("Prefix", make_ref_obj(arr_name, dyn_arr_decl, szc));
                    cond->add_list_ref("Operands", szc);
                } else {
                    UhdmNode* bound_c = make_uint_const(right_b, 32, right_b < 0);
                    bound_c->parent = cond;
                    cond->add_list_ref("Operands", bound_c);
                }
                node->set_ref("VpiCondition", cond);

                UhdmNode* inc_a = db_.create(UhdmObjectType::Assignment);
                inc_a->parent = node;
                inc_a->set_bool("VpiBlocking", true);
                inc_a->set_ref("Lhs", make_ref_obj(vname, v, inc_a));
                UhdmNode* step_op = db_.create(UhdmObjectType::Operation);
                step_op->parent = inc_a;
                step_op->set_int("VpiOpType", asc ? UhdmVpi::VpiAddOp : UhdmVpi::VpiSubOp);
                step_op->add_list_ref("Operands", make_ref_obj(vname, v, step_op));
                UhdmNode* one_c = make_uint_const(1, 32, false);
                one_c->parent = step_op;
                step_op->add_list_ref("Operands", one_c);
                inc_a->set_ref("Rhs", step_op);
                node->add_list_ref("VpiForIncStmts", inc_a);
                node->set_ref("VpiForIncStmt", inc_a);

                if (UhdmNode* body = lower_stmt(fe->statement, loop_scope, node, sm))
                    node->set_ref("VpiStmt", body);
                return node;
            }
            case SyntaxKind::LoopStatement: {
                const auto* lp = static_cast<const LoopStatementSyntax*>(stmt);
                UhdmNode* node = db_.create(lp->repeatOrWhile.kind == TokenKind::WhileKeyword
                                            ? UhdmObjectType::WhileStmt : UhdmObjectType::Repeat);
                node->parent = parent;
                set_loc(node, lp, sm);
                node->set_ref("VpiCondition", lower_expr(lp->expr, scope, node, sm));
                if (UhdmNode* body = lower_stmt(lp->statement, scope, node, sm))
                    node->set_ref("VpiStmt", body);
                return node;
            }
            case SyntaxKind::WaitStatement: {
                // The wait controls one statement, even when that body is empty.
                const auto* wait = static_cast<const WaitStatementSyntax*>(stmt);
                auto* node = db_.create(UhdmObjectType::WaitStmt);
                node->parent = parent;
                set_loc(node, wait, sm);
                node->set_ref("VpiCondition", lower_expr(wait->expr, scope, node, sm));
                if (auto* body = lower_stmt(wait->statement, scope, node, sm))
                    node->set_ref("VpiStmt", body);
                return node;
            }
            case SyntaxKind::DoWhileStatement: {
                const auto* dw = static_cast<const DoWhileStatementSyntax*>(stmt);
                UhdmNode* node = db_.create(UhdmObjectType::DoWhile);
                node->parent = parent;
                set_loc(node, dw, sm);
                node->set_ref("VpiCondition", lower_expr(dw->expr, scope, node, sm));
                if (UhdmNode* body = lower_stmt(dw->statement, scope, node, sm))
                    node->set_ref("VpiStmt", body);
                return node;
            }
            case SyntaxKind::ForeverStatement: {
                const auto* fs = static_cast<const ForeverStatementSyntax*>(stmt);
                UhdmNode* node = db_.create(UhdmObjectType::ForeverStmt);
                node->parent = parent;
                set_loc(node, fs, sm);
                if (UhdmNode* body = lower_stmt(fs->statement, scope, node, sm))
                    node->set_ref("VpiStmt", body);
                return node;
            }
            case SyntaxKind::JumpStatement: {
                const auto* js = static_cast<const JumpStatementSyntax*>(stmt);
                UhdmNode* node = db_.create(js->breakOrContinue.kind == TokenKind::BreakKeyword
                                            ? UhdmObjectType::BreakStmt : UhdmObjectType::ContinueStmt);
                node->parent = parent;
                set_loc(node, js, sm);
                return node;
            }
            case SyntaxKind::ImmediateAssertStatement:
            case SyntaxKind::ImmediateAssumeStatement:
            case SyntaxKind::ImmediateCoverStatement: {
                const auto* ia = static_cast<const ImmediateAssertionStatementSyntax*>(stmt);
                UhdmObjectType ot = stmt->kind == SyntaxKind::ImmediateAssertStatement
                    ? UhdmObjectType::ImmediateAssert
                    : (stmt->kind == SyntaxKind::ImmediateAssumeStatement
                        ? UhdmObjectType::ImmediateAssume
                        : UhdmObjectType::ImmediateCover);
                UhdmNode* node = db_.create(ot);
                node->parent = parent;
                set_loc(node, ia, sm);
                if (ia->label && !ia->label->name.is_empty())
                    node->set_string("VpiName", std::string(ia->label->name.value_text()));
                attach_attributes(node, ia->attributes, scope, sm);
                if (ia->expr && ia->expr->expression)
                    node->set_ref("Expr", lower_expr(ia->expr->expression, scope, node, sm));
                if (ia->action) {
                    if (ia->action->statement && ia->action->statement->kind != SyntaxKind::EmptyStatement)
                        if (UhdmNode* s = lower_stmt(ia->action->statement, scope, node, sm))
                            node->set_ref("Stmt", s);
                    if (ot != UhdmObjectType::ImmediateCover && ia->action->elseClause && ia->action->elseClause->clause)
                        if (UhdmNode* es = lower_stmt(static_cast<const StatementSyntax*>(ia->action->elseClause->clause), scope, node, sm))
                            node->set_ref("Else_stmt", es);
                }
                return node;
            }
            case SyntaxKind::AssertPropertyStatement:
            case SyntaxKind::AssumePropertyStatement:
            case SyntaxKind::CoverPropertyStatement:
            case SyntaxKind::CoverSequenceStatement:
            case SyntaxKind::RestrictPropertyStatement: {
                const auto* cas = static_cast<const ConcurrentAssertionStatementSyntax*>(stmt);
                return lower_concurrent_assertion(cas, nullptr, cas, scope, parent, sm);
            }
            case SyntaxKind::ReturnStatement: {
                const auto* rs = static_cast<const ReturnStatementSyntax*>(stmt);
                UhdmNode* node = db_.create(UhdmObjectType::ReturnStmt);
                node->parent = parent;
                set_loc(node, rs, sm);
                if (rs->returnValue)
                    node->set_ref("VpiCondition", lower_expr(rs->returnValue, scope, node, sm));
                return node;
            }
            case SyntaxKind::ProceduralForceStatement: {
                // `force lhs = rhs;` (IEEE 1800 10.6.2): Force{Lhs, Rhs}
                const auto* pa = static_cast<const ProceduralAssignStatementSyntax*>(stmt);
                if (!pa->expr || pa->expr->kind != SyntaxKind::AssignmentExpression) { UhdmNode* n0 = db_.create(UhdmObjectType::NullStmt); n0->parent = parent; return n0; }
                const auto* bin = static_cast<const BinaryExpressionSyntax*>(pa->expr);
                UhdmNode* fn = db_.create(UhdmObjectType::Force);
                fn->parent = parent;
                set_loc(fn, stmt, sm);
                fn->set_ref("Lhs", lower_expr(bin->left, scope, fn, sm));
                fn->set_ref("Rhs", lower_expr(bin->right, scope, fn, sm));
                return fn;
            }
            case SyntaxKind::ProceduralReleaseStatement: {
                const auto* pd = static_cast<const ProceduralDeassignStatementSyntax*>(stmt);
                UhdmNode* rn = db_.create(UhdmObjectType::Release);
                rn->parent = parent;
                set_loc(rn, stmt, sm);
                if (pd->variable) rn->set_ref("Lhs", lower_expr(pd->variable, scope, rn, sm));
                return rn;
            }
            case SyntaxKind::VoidCastedCallStatement: {
                const auto* vc = static_cast<const VoidCastedCallStatementSyntax*>(stmt);
                return lower_expr_as_stmt(vc->expr, scope, parent, sm);
            }
            case SyntaxKind::ExpressionStatement: {
                const auto* es = static_cast<const ExpressionStatementSyntax*>(stmt);
                return lower_expr_as_stmt(es->expr, scope, parent, sm);
            }
            default: {
                UhdmNode* n = db_.create(UhdmObjectType::NullStmt);
                n->parent = parent;
                set_loc(n, stmt, sm);
                return n;
            }
        }
    }

    bool uhdm_has_clocking(UhdmNode* n) const noexcept {
        if (!n) return false;
        switch (n->object_type()) {
            case UhdmObjectType::PropertySpec:
                if (n->get_field_ref("VpiClockingEvent")) return true;
                return uhdm_has_clocking(n->get_field_ref("VpiPropertyExpr"));
            case UhdmObjectType::ClockedProperty:
                if (n->get_field_ref("VpiClockingEvent")) return true;
                return uhdm_has_clocking(n->get_field_ref("VpiPropertyExpr"));
            case UhdmObjectType::PropertyInst:
                if (UhdmNode* pd = n->get_field_ref("Property_decl"))
                    return uhdm_has_clocking(pd->get_field_ref("Property_spec"));
                return false;
            case UhdmObjectType::Operation:
                for (UhdmNode* op : n->get_field_list("Operands"))
                    if (uhdm_has_clocking(op)) return true;
                return false;
            default:
                return false;
        }
    }

    bool uhdm_has_disable(UhdmNode* n) const noexcept {
        if (!n) return false;
        switch (n->object_type()) {
            case UhdmObjectType::PropertySpec:
                if (n->get_field_ref("VpiDisableCondition")) return true;
                return uhdm_has_disable(n->get_field_ref("VpiPropertyExpr"));
            case UhdmObjectType::ClockedProperty:
                return uhdm_has_disable(n->get_field_ref("VpiPropertyExpr"));
            case UhdmObjectType::PropertyInst:
                if (UhdmNode* pd = n->get_field_ref("Property_decl"))
                    return uhdm_has_disable(pd->get_field_ref("Property_spec"));
                return false;
            case UhdmObjectType::Operation:
                for (UhdmNode* op : n->get_field_list("Operands"))
                    if (uhdm_has_disable(op)) return true;
                return false;
            default:
                return false;
        }
    }

    UhdmNode* lower_concurrent_assertion(
        const ConcurrentAssertionStatementSyntax* cas,
        const SyntaxList<AttributeInstanceSyntax>* outer_attrs,
        const SyntaxNode* loc_syn,
        ScopeContext& scope,
        UhdmNode* parent,
        const text::SourceManager* sm) {
        UhdmObjectType ot = UhdmObjectType::Cover;
        if (cas->keyword.kind == TokenKind::AssertKeyword) ot = UhdmObjectType::AssertStmt;
        else if (cas->keyword.kind == TokenKind::AssumeKeyword) ot = UhdmObjectType::Assume;
        else if (cas->keyword.kind == TokenKind::RestrictKeyword) ot = UhdmObjectType::Restrict;
        UhdmNode* node = db_.create(ot);
        node->parent = parent;
        set_loc(node, loc_syn, sm);
        if (cas->label && !cas->label->name.is_empty())
            node->set_string("VpiName", std::string(cas->label->name.value_text()));
        if (outer_attrs)
            attach_attributes(node, *outer_attrs, scope, sm);
        attach_attributes(node, cas->attributes, scope, sm);
        if (cas->propertySpec) {
            UhdmNode* pspec = lower_property_spec(cas->propertySpec, scope, node, sm);
            if (!uhdm_has_disable(pspec)) {
                if (const auto* de = scope.lookup_default_disable_expr())
                    pspec->set_ref("VpiDisableCondition", lower_expr(de, scope, pspec, sm));
            }
            if (!uhdm_has_clocking(pspec)) {
                if (const auto* ev = scope.lookup_default_clocking_event())
                    pspec->set_ref("VpiClockingEvent", lower_clocking_event(ev, scope, pspec, sm));
            }
            node->set_ref("VpiProperty", pspec);
            if (UhdmNode* ce = pspec->get_field_ref("VpiClockingEvent"))
                node->set_ref("Clocking_event", ce);
        }
        if (cas->action && cas->action->statement && cas->action->statement->kind != SyntaxKind::EmptyStatement) {
            if (UhdmNode* s = lower_stmt(cas->action->statement, scope, node, sm))
                node->set_ref("Stmt", s);
        }
        if (cas->action && cas->action->elseClause && cas->action->elseClause->clause) {
            // Only assert_stmt has a failure slot in the pinned concurrent UHDM layout.
            if (ot != UhdmObjectType::AssertStmt)
                add_error("VFE_UNSUPPORTED_SVA_ELSE " + node->file + ":" + std::to_string(node->line_no) +
                          " concurrent failure action requires UHDM Else_stmt support");
            else if (UhdmNode* es = lower_stmt(static_cast<const StatementSyntax*>(cas->action->elseClause->clause), scope, node, sm))
                node->set_ref("Else_stmt", es);
        }
        return node;
    }

    UhdmNode* lower_clocking_event(const SyntaxNode* clk, ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        UhdmNode* ec = db_.create(UhdmObjectType::EventControl);
        ec->parent = parent;
        set_loc(ec, clk, sm);
        if (clk->kind == SyntaxKind::EventControlWithExpression) {
            const auto* ecwe = static_cast<const EventControlWithExpressionSyntax*>(clk);
            if (ecwe->expr) {
                if (UhdmNode* cond = lower_event_expr(ecwe->expr, scope, ec, sm))
                    ec->set_ref("VpiCondition", cond);
            }
        } else if (clk->kind == SyntaxKind::EventControl) {
            const auto* ecn = static_cast<const EventControlSyntax*>(clk);
            if (ecn->eventName)
                ec->set_ref("VpiCondition", lower_expr(ecn->eventName, scope, ec, sm));
        } else if (UhdmNode* cond = lower_event_expr(static_cast<const EventExpressionSyntax*>(clk), scope, ec, sm)) {
            ec->set_ref("VpiCondition", cond);
        }
        return ec;
    }

    UhdmNode* lower_property_spec(const PropertySpecSyntax* ps, ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        UhdmNode* node = db_.create(UhdmObjectType::PropertySpec);
        node->parent = parent;
        set_loc(node, ps, sm);
        if (ps->clocking)
            node->set_ref("VpiClockingEvent", lower_clocking_event(ps->clocking, scope, node, sm));
        if (ps->disable && ps->disable->expr)
            node->set_ref("VpiDisableCondition", lower_expr(ps->disable->expr, scope, node, sm));
        if (ps->expr)
            node->set_ref("VpiPropertyExpr", lower_property_expr(ps->expr, scope, node, sm));
        return node;
    }

    // Lowers an inlined property declaration body to a property_expr (a nested property_spec is not valid inside a property_expr_group).
    UhdmNode* lower_inlined_property_spec(const PropertySpecSyntax* ps, ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        if (ps->disable && ps->disable->expr)
            return lower_property_spec(ps, scope, parent, sm);
        if (ps->clocking) {
            UhdmNode* cp = db_.create(UhdmObjectType::ClockedProperty);
            cp->parent = parent;
            set_loc(cp, ps, sm);
            cp->set_ref("VpiClockingEvent", lower_clocking_event(ps->clocking, scope, cp, sm));
            if (ps->expr)
                cp->set_ref("VpiPropertyExpr", lower_property_expr(ps->expr, scope, cp, sm));
            return cp;
        }
        return ps->expr ? lower_property_expr(ps->expr, scope, parent, sm) : make_sva_int_const(1, 1, parent);
    }

    UhdmNode* make_sva_int_const(int64_t val, int32_t size, UhdmNode* parent) {
        UhdmNode* c = db_.create(UhdmObjectType::Constant);
        c->parent = parent;
        c->set_int("VpiConstType", UhdmVpi::VpiIntConst);
        c->set_int("VpiSize", size);
        c->set_string("VpiValue", "INT:" + std::to_string(val));
        c->set_string("VpiDecompile", std::to_string(val));
        return c;
    }

    UhdmNode* make_sva_inf_const(UhdmNode* parent) {
        UhdmNode* c = db_.create(UhdmObjectType::Constant);
        c->parent = parent;
        c->set_int("VpiConstType", UhdmVpi::VpiStringConst);
        c->set_string("VpiValue", "STRING:$");
        c->set_string("VpiDecompile", "$");
        return c;
    }

    UhdmNode* lower_sva_bound(const SyntaxNode* expr, ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        if (!expr) return make_sva_int_const(0, 32, parent);
        if (expr->kind == SyntaxKind::WildcardLiteralExpression) {
            UhdmNode* c = make_sva_inf_const(parent);
            set_loc(c, expr, sm);
            return c;
        }
        return lower_expr(static_cast<const ExpressionSyntax*>(expr), scope, parent, sm);
    }

    UhdmNode* lower_sva_range(const SyntaxNode* sel, TokenKind op_kind, const SyntaxNode* loc_syn,
                              ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        UhdmNode* rng = db_.create(UhdmObjectType::Range);
        rng->parent = parent;
        set_loc(rng, loc_syn, sm);
        if (!sel && op_kind == TokenKind::Star) {
            rng->set_ref("Left_expr", make_sva_int_const(0, 32, rng));
            rng->set_ref("Right_expr", make_sva_inf_const(rng));
            return rng;
        }
        if (!sel && op_kind == TokenKind::Plus) {
            rng->set_ref("Left_expr", make_sva_int_const(1, 32, rng));
            rng->set_ref("Right_expr", make_sva_inf_const(rng));
            return rng;
        }
        if (sel && (sel->kind == SyntaxKind::SimpleRangeSelect || sel->kind == SyntaxKind::AscendingRangeSelect || sel->kind == SyntaxKind::DescendingRangeSelect)) {
            const auto* rs = static_cast<const RangeSelectSyntax*>(sel);
            if (rs->left) rng->set_ref("Left_expr", lower_sva_bound(rs->left, scope, rng, sm));
            if (rs->right) rng->set_ref("Right_expr", lower_sva_bound(rs->right, scope, rng, sm));
        } else if (sel && sel->kind == SyntaxKind::BitSelect) {
            const auto* bs = static_cast<const BitSelectSyntax*>(sel);
            if (bs->expr) {
                rng->set_ref("Left_expr", lower_sva_bound(bs->expr, scope, rng, sm));
                rng->set_ref("Right_expr", lower_sva_bound(bs->expr, scope, rng, sm));
            }
        } else if (sel) {
            rng->set_ref("Left_expr", lower_sva_bound(sel, scope, rng, sm));
            rng->set_ref("Right_expr", lower_sva_bound(sel, scope, rng, sm));
        } else {
            rng->set_ref("Left_expr", make_sva_int_const(0, 32, rng));
            rng->set_ref("Right_expr", make_sva_int_const(0, 32, rng));
        }
        return rng;
    }

    UhdmNode* apply_sequence_repetition(UhdmNode* inner, const SequenceRepetitionSyntax* rep, const SyntaxNode* loc_syn,
                                        ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        int32_t op_type = UhdmVpi::VpiConsecRepeatOp;
        if (rep->op.kind == TokenKind::MinusArrow) op_type = UhdmVpi::VpiGotoRepeatOp;
        else if (rep->op.kind == TokenKind::Equals) op_type = UhdmVpi::VpiNonConsecRepeatOp;
        UhdmNode* op = db_.create(UhdmObjectType::Operation);
        op->parent = parent;
        set_loc(op, loc_syn, sm);
        op->set_int("VpiOpType", op_type);
        inner->parent = op;
        UhdmNode* rng = lower_sva_range(rep->selector, rep->op.kind, loc_syn, scope, op, sm);
        op->add_list_ref("Operands", inner);
        op->add_list_ref("Operands", rng);
        return op;
    }

    UhdmNode* lower_property_expr(const SyntaxNode* expr, ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        if (!expr) return make_sva_int_const(1, 1, parent);
        switch (expr->kind) {
            case SyntaxKind::SimplePropertyExpr: {
                const auto* sp = static_cast<const SimplePropertyExprSyntax*>(expr);
                return lower_property_expr(sp->expr, scope, parent, sm);
            }
            case SyntaxKind::SimpleSequenceExpr: {
                const auto* ss = static_cast<const SimpleSequenceExprSyntax*>(expr);
                UhdmNode* inner = lower_property_expr(ss->expr, scope, parent, sm);
                return ss->repetition
                    ? apply_sequence_repetition(inner, ss->repetition, expr, scope, parent, sm)
                    : inner;
            }
            case SyntaxKind::ParenthesizedPropertyExpr: {
                const auto* pp = static_cast<const ParenthesizedPropertyExprSyntax*>(expr);
                return lower_property_expr(pp->expr, scope, parent, sm);
            }
            case SyntaxKind::ParenthesizedSequenceExpr: {
                const auto* ps = static_cast<const ParenthesizedSequenceExprSyntax*>(expr);
                UhdmNode* inner = lower_property_expr(ps->expr, scope, parent, sm);
                return ps->repetition
                    ? apply_sequence_repetition(inner, ps->repetition, expr, scope, parent, sm)
                    : inner;
            }
            case SyntaxKind::ClockingPropertyExpr: {
                const auto* cp = static_cast<const ClockingPropertyExprSyntax*>(expr);
                UhdmNode* node = db_.create(UhdmObjectType::ClockedProperty);
                node->parent = parent;
                set_loc(node, expr, sm);
                if (cp->event) node->set_ref("VpiClockingEvent", lower_clocking_event(cp->event, scope, node, sm));
                if (cp->expr) node->set_ref("VpiPropertyExpr", lower_property_expr(cp->expr, scope, node, sm));
                return node;
            }
            case SyntaxKind::ClockingSequenceExpr: {
                const auto* cs = static_cast<const ClockingSequenceExprSyntax*>(expr);
                UhdmNode* node = db_.create(UhdmObjectType::ClockedProperty);
                node->parent = parent;
                set_loc(node, expr, sm);
                if (cs->event) node->set_ref("VpiClockingEvent", lower_clocking_event(cs->event, scope, node, sm));
                if (cs->expr) node->set_ref("VpiPropertyExpr", lower_property_expr(cs->expr, scope, node, sm));
                return node;
            }
            case SyntaxKind::ImplicationPropertyExpr:
            case SyntaxKind::FollowedByPropertyExpr:
            case SyntaxKind::AndPropertyExpr:
            case SyntaxKind::OrPropertyExpr:
            case SyntaxKind::IffPropertyExpr:
            case SyntaxKind::ImpliesPropertyExpr:
            case SyntaxKind::UntilPropertyExpr:
            case SyntaxKind::SUntilPropertyExpr:
            case SyntaxKind::UntilWithPropertyExpr:
            case SyntaxKind::SUntilWithPropertyExpr: {
                const auto* bp = static_cast<const BinaryPropertyExprSyntax*>(expr);
                int32_t op_type = UhdmVpi::VpiLogAndOp;
                switch (bp->op.kind) {
                    case TokenKind::OrMinusArrow: op_type = UhdmVpi::VpiOverlapImplyOp; break;
                    case TokenKind::OrEqualsArrow: op_type = UhdmVpi::VpiNonOverlapImplyOp; break;
                    case TokenKind::HashMinusHash: op_type = UhdmVpi::VpiOverlapFollowedByOp; break;
                    case TokenKind::HashEqualsHash: op_type = UhdmVpi::VpiNonOverlapFollowedByOp; break;
                    case TokenKind::AndKeyword: op_type = UhdmVpi::VpiLogAndOp; break;
                    case TokenKind::OrKeyword: op_type = UhdmVpi::VpiLogOrOp; break;
                    case TokenKind::IffKeyword: op_type = UhdmVpi::VpiIffOp; break;
                    case TokenKind::ImpliesKeyword: op_type = UhdmVpi::VpiImplyOp; break;
                    case TokenKind::UntilKeyword: op_type = UhdmVpi::VpiUntilOp; break;
                    case TokenKind::SUntilKeyword: op_type = UhdmVpi::VpiSUntilOp; break;
                    case TokenKind::UntilWithKeyword: op_type = UhdmVpi::VpiUntilWithOp; break;
                    case TokenKind::SUntilWithKeyword: op_type = UhdmVpi::VpiSUntilWithOp; break;
                    default: break;
                }
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, expr, sm);
                op->set_int("VpiOpType", op_type);
                if (bp->left) op->add_list_ref("Operands", lower_property_expr(bp->left, scope, op, sm));
                if (bp->right) op->add_list_ref("Operands", lower_property_expr(bp->right, scope, op, sm));
                return op;
            }
            case SyntaxKind::AndSequenceExpr:
            case SyntaxKind::OrSequenceExpr:
            case SyntaxKind::IntersectSequenceExpr:
            case SyntaxKind::ThroughoutSequenceExpr:
            case SyntaxKind::WithinSequenceExpr: {
                const auto* bs = static_cast<const BinarySequenceExprSyntax*>(expr);
                int32_t op_type = UhdmVpi::VpiLogAndOp;
                switch (bs->op.kind) {
                    case TokenKind::OrKeyword: op_type = UhdmVpi::VpiLogOrOp; break;
                    case TokenKind::ThroughoutKeyword: op_type = UhdmVpi::VpiThroughoutOp; break;
                    case TokenKind::IntersectKeyword: op_type = UhdmVpi::VpiIntersectOp; break;
                    case TokenKind::WithinKeyword: op_type = UhdmVpi::VpiWithinOp; break;
                    default: break;
                }
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, expr, sm);
                op->set_int("VpiOpType", op_type);
                if (bs->left) op->add_list_ref("Operands", lower_property_expr(bs->left, scope, op, sm));
                if (bs->right) op->add_list_ref("Operands", lower_property_expr(bs->right, scope, op, sm));
                return op;
            }
            case SyntaxKind::FirstMatchSequenceExpr: {
                const auto* fm = static_cast<const FirstMatchSequenceExprSyntax*>(expr);
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, expr, sm);
                op->set_int("VpiOpType", UhdmVpi::VpiFirstMatchOp);
                if (fm->expr) op->add_list_ref("Operands", lower_property_expr(fm->expr, scope, op, sm));
                return op;
            }
            case SyntaxKind::AcceptOnPropertyExpr: {
                const auto* ao = static_cast<const AcceptOnPropertyExprSyntax*>(expr);
                int32_t op_type = UhdmVpi::VpiAcceptOnOp;
                switch (ao->keyword.kind) {
                    case TokenKind::RejectOnKeyword: op_type = UhdmVpi::VpiRejectOnOp; break;
                    case TokenKind::SyncAcceptOnKeyword: op_type = UhdmVpi::VpiSyncAcceptOnOp; break;
                    case TokenKind::SyncRejectOnKeyword: op_type = UhdmVpi::VpiSyncRejectOnOp; break;
                    default: break;
                }
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, expr, sm);
                op->set_int("VpiOpType", op_type);
                if (ao->condition) op->add_list_ref("Operands", lower_expr(ao->condition, scope, op, sm));
                if (ao->expr) op->add_list_ref("Operands", lower_property_expr(ao->expr, scope, op, sm));
                return op;
            }
            case SyntaxKind::UnaryPropertyExpr: {
                const auto* up = static_cast<const UnaryPropertyExprSyntax*>(expr);
                int32_t op_type = UhdmVpi::VpiNotOp;
                switch (up->op.kind) {
                    case TokenKind::NotKeyword: op_type = UhdmVpi::VpiNotOp; break;
                    case TokenKind::NextTimeKeyword: op_type = UhdmVpi::VpiNexttimeOp; break;
                    case TokenKind::SNextTimeKeyword: op_type = UhdmVpi::VpiSNexttimeOp; break;
                    case TokenKind::AlwaysKeyword: op_type = UhdmVpi::VpiAlwaysOp; break;
                    case TokenKind::SAlwaysKeyword: op_type = UhdmVpi::VpiSAlwaysOp; break;
                    case TokenKind::EventuallyKeyword: op_type = UhdmVpi::VpiEventuallyOp; break;
                    case TokenKind::SEventuallyKeyword: op_type = UhdmVpi::VpiSEventuallyOp; break;
                    default: break;
                }
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, expr, sm);
                op->set_int("VpiOpType", op_type);
                if (up->expr) op->add_list_ref("Operands", lower_property_expr(up->expr, scope, op, sm));
                return op;
            }
            case SyntaxKind::UnarySelectPropertyExpr: {
                const auto* usp = static_cast<const UnarySelectPropertyExprSyntax*>(expr);
                int32_t op_type = UhdmVpi::VpiAlwaysOp;
                switch (usp->op.kind) {
                    case TokenKind::NextTimeKeyword: op_type = UhdmVpi::VpiNexttimeOp; break;
                    case TokenKind::SNextTimeKeyword: op_type = UhdmVpi::VpiSNexttimeOp; break;
                    case TokenKind::AlwaysKeyword: op_type = UhdmVpi::VpiAlwaysOp; break;
                    case TokenKind::SAlwaysKeyword: op_type = UhdmVpi::VpiSAlwaysOp; break;
                    case TokenKind::EventuallyKeyword: op_type = UhdmVpi::VpiEventuallyOp; break;
                    case TokenKind::SEventuallyKeyword: op_type = UhdmVpi::VpiSEventuallyOp; break;
                    default: break;
                }
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, expr, sm);
                op->set_int("VpiOpType", op_type);
                if (usp->expr) op->add_list_ref("Operands", lower_property_expr(usp->expr, scope, op, sm));
                if (usp->selector)
                    op->add_list_ref("Operands", lower_sva_range(usp->selector, TokenKind::Unknown, expr, scope, op, sm));
                return op;
            }
            case SyntaxKind::StrongWeakPropertyExpr: {
                const auto* sw = static_cast<const StrongWeakPropertyExprSyntax*>(expr);
                int32_t op_type = sw->keyword.kind == TokenKind::StrongKeyword
                    ? UhdmVpi::VpiStrongOp
                    : UhdmVpi::VpiWeakOp;
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, expr, sm);
                op->set_int("VpiOpType", op_type);
                if (sw->expr) op->add_list_ref("Operands", lower_property_expr(sw->expr, scope, op, sm));
                return op;
            }
            case SyntaxKind::ConditionalPropertyExpr: {
                const auto* cp = static_cast<const ConditionalPropertyExprSyntax*>(expr);
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, expr, sm);
                op->set_int("VpiOpType", cp->elseClause ? UhdmVpi::VpiIfElseOp : UhdmVpi::VpiIfOp);
                if (cp->condition) op->add_list_ref("Operands", lower_expr(cp->condition, scope, op, sm));
                if (cp->expr) op->add_list_ref("Operands", lower_property_expr(cp->expr, scope, op, sm));
                if (cp->elseClause && cp->elseClause->expr)
                    op->add_list_ref("Operands", lower_property_expr(cp->elseClause->expr, scope, op, sm));
                return op;
            }
            case SyntaxKind::DelayedSequenceExpr: {
                const auto* ds = static_cast<const DelayedSequenceExprSyntax*>(expr);
                UhdmNode* cur = ds->first ? lower_property_expr(ds->first, scope, parent, sm) : nullptr;
                for (const auto* elem : ds->elements) {
                    if (!elem) continue;
                    UhdmNode* op = db_.create(UhdmObjectType::Operation);
                    op->parent = parent;
                    set_loc(op, expr, sm);
                    op->set_int("VpiOpType", UhdmVpi::VpiCycleDelayOp);
                    UhdmNode* rng = nullptr;
                    if (elem->delayVal) {
                        rng = db_.create(UhdmObjectType::Range);
                        rng->parent = op;
                        set_loc(rng, elem->delayVal, sm);
                        rng->set_ref("Left_expr", lower_sva_bound(elem->delayVal, scope, rng, sm));
                        rng->set_ref("Right_expr", lower_sva_bound(elem->delayVal, scope, rng, sm));
                    } else {
                        rng = lower_sva_range(elem->range, elem->op.kind, expr, scope, op, sm);
                    }
                    if (cur) {
                        cur->parent = op;
                        op->add_list_ref("Operands", cur);
                    }
                    op->add_list_ref("Operands", rng);
                    if (elem->expr)
                        op->add_list_ref("Operands", lower_property_expr(elem->expr, scope, op, sm));
                    cur = op;
                }
                return cur ? cur : make_sva_int_const(1, 1, parent);
            }
            case SyntaxKind::InvocationExpression: {
                const auto* inv = static_cast<const InvocationExpressionSyntax*>(expr);
                std::optional<std::string> pkg_opt;
                std::string callee;
                if (inv->left && inv->left->kind == SyntaxKind::IdentifierName) {
                    callee = std::string(static_cast<const IdentifierNameSyntax*>(inv->left)->identifier.value_text());
                } else if (inv->left && inv->left->kind == SyntaxKind::ScopedName &&
                           static_cast<const ScopedNameSyntax*>(inv->left)->separator.kind != TokenKind::Dot) {
                    const auto* sn = static_cast<const ScopedNameSyntax*>(inv->left);
                    if (sn->left && sn->left->kind == SyntaxKind::IdentifierName &&
                        sn->right && sn->right->kind == SyntaxKind::IdentifierName) {
                        pkg_opt = std::string(static_cast<const IdentifierNameSyntax*>(sn->left)->identifier.value_text());
                        callee = std::string(static_cast<const IdentifierNameSyntax*>(sn->right)->identifier.value_text());
                    }
                }
                if (callee.empty() && let_depth_ < 16) {
                    std::vector<std::string> xparts;
                    if (collect_dotted_parts(inv->left, xparts) && xparts.size() >= 2) {
                        auto [xp, xs] = lookup_module_prop_seq(xparts[xparts.size() - 2], xparts.back());
                        if (xp) {
                            push_assertion_args(xp->portList, inv->arguments);
                            ++let_depth_;
                            UhdmNode* out = xp->propertySpec
                                ? lower_inlined_property_spec(xp->propertySpec, scope, parent, sm)
                                : make_sva_int_const(1, 1, parent);
                            --let_depth_;
                            pop_assertion_args();
                            return out;
                        }
                        if (xs) {
                            push_assertion_args(xs->portList, inv->arguments);
                            ++let_depth_;
                            UhdmNode* out = lower_property_expr(xs->seqExpr, scope, parent, sm);
                            --let_depth_;
                            pop_assertion_args();
                            return out;
                        }
                    }
                }
                if (!callee.empty() && let_depth_ < 16) {
                    if (const auto* pd = lookup_prop_decl(pkg_opt, callee)) {
                        push_assertion_args(pd->portList, inv->arguments);
                        ++let_depth_;
                        UhdmNode* out = pd->propertySpec
                            ? lower_inlined_property_spec(pd->propertySpec, scope, parent, sm)
                            : make_sva_int_const(1, 1, parent);
                        --let_depth_;
                        pop_assertion_args();
                        return out;
                    }
                    if (const auto* sd = lookup_seq_decl(pkg_opt, callee)) {
                        push_assertion_args(sd->portList, inv->arguments);
                        ++let_depth_;
                        UhdmNode* out = lower_property_expr(sd->seqExpr, scope, parent, sm);
                        --let_depth_;
                        pop_assertion_args();
                        return out;
                    }
                }
                return lower_expr(static_cast<const ExpressionSyntax*>(expr), scope, parent, sm);
            }
            case SyntaxKind::IdentifierName: {
                const auto* id = static_cast<const IdentifierNameSyntax*>(expr);
                std::string nm(id->identifier.value_text());
                if (auto subst = lookup_let_arg_pop(nm)) {
                    ++let_depth_;
                    UhdmNode* out = lower_property_expr(subst->first, scope, parent, sm);
                    --let_depth_;
                    restore_let_arg_frames(std::move(subst->second));
                    return out;
                }
                if (UhdmNode* decl = scope.lookup_decl(nm)) {
                    if (decl->object_type() == UhdmObjectType::PropertyDecl) {
                        UhdmNode* pinst = db_.create(UhdmObjectType::PropertyInst);
                        pinst->parent = parent;
                        set_loc(pinst, expr, sm);
                        pinst->set_string("VpiName", nm);
                        pinst->set_ref("Property_decl", decl);
                        return pinst;
                    }
                    if (decl->object_type() == UhdmObjectType::SequenceDecl) {
                        UhdmNode* sinst = db_.create(UhdmObjectType::SequenceInst);
                        sinst->parent = parent;
                        set_loc(sinst, expr, sm);
                        sinst->set_string("VpiName", nm);
                        sinst->set_ref("Sequence_decl", decl);
                        return sinst;
                    }
                }
                if (let_depth_ < 16) {
                    if (const auto* pd = lookup_prop_decl(std::nullopt, nm)) {
                        ++let_depth_;
                        UhdmNode* out = pd->propertySpec
                            ? lower_inlined_property_spec(pd->propertySpec, scope, parent, sm)
                            : make_sva_int_const(1, 1, parent);
                        --let_depth_;
                        return out;
                    }
                    if (const auto* sd = lookup_seq_decl(std::nullopt, nm)) {
                        ++let_depth_;
                        UhdmNode* out = lower_property_expr(sd->seqExpr, scope, parent, sm);
                        --let_depth_;
                        return out;
                    }
                }
                return lower_expr(static_cast<const ExpressionSyntax*>(expr), scope, parent, sm);
            }
            case SyntaxKind::MemberAccessExpression: {
                if (let_depth_ < 16) {
                    std::vector<std::string> mparts;
                    if (collect_dotted_parts(static_cast<const ExpressionSyntax*>(expr), mparts) && mparts.size() >= 2) {
                        auto [xp, xs] = lookup_module_prop_seq(mparts[mparts.size() - 2], mparts.back());
                        if (xp) {
                            push_assertion_args(xp->portList, nullptr);
                            ++let_depth_;
                            UhdmNode* out = xp->propertySpec
                                ? lower_inlined_property_spec(xp->propertySpec, scope, parent, sm)
                                : make_sva_int_const(1, 1, parent);
                            --let_depth_;
                            pop_assertion_args();
                            return out;
                        }
                        if (xs) {
                            push_assertion_args(xs->portList, nullptr);
                            ++let_depth_;
                            UhdmNode* out = lower_property_expr(xs->seqExpr, scope, parent, sm);
                            --let_depth_;
                            pop_assertion_args();
                            return out;
                        }
                    }
                }
                return lower_expr(static_cast<const ExpressionSyntax*>(expr), scope, parent, sm);
            }
            default:
                return lower_expr(static_cast<const ExpressionSyntax*>(expr), scope, parent, sm);
        }
    }

    // Scope randomization writes explicitly selected storage, independent of
    // class rand qualifiers. Record only declarations with known shape and
    // mutability, so module nets and const variables cannot become targets.
    static bool is_sequence_set(const IdentifierNameSyntax* id, const ScopeContext& scope) {
        auto* decl=scope.lookup_decl(std::string(id->identifier.value_text()));
        if (!decl || decl->object_type()!=UhdmObjectType::ArrayVar) return false;
        auto kind=decl->get_field_int("VpiArrayType");
        return kind==UhdmVpi::VpiQueueArray || kind==UhdmVpi::VpiDynamicArray;
    }

    std::unordered_set<UhdmNode*> scope_draw_targets_, scope_draw_elements_;
    void record_draw_target(UhdmNode* v, const DataDeclarationSyntax* dd, const DeclaratorSyntax* decl,
                            const TypeInfo& ti, bool immutable=false) {
        if (!v) return;
        for (const auto& mod : dd->modifiers) if (mod.kind==TokenKind::ConstKeyword) immutable=true;
        if (immutable) { v->set_bool("VpiConstantVariable",true); return; }
        if (ti.width<1 || ti.width>32) return;
        switch (ti.var_kind) {
            case UhdmObjectType::ByteVar: case UhdmObjectType::ShortIntVar:
            case UhdmObjectType::IntVar: case UhdmObjectType::IntegerVar:
            case UhdmObjectType::BitVar: case UhdmObjectType::LogicVar: break;
            case UhdmObjectType::EnumVar:
                if (v->object_type()==UhdmObjectType::ArrayVar || unresolved_enum_types_.contains(ti.typespec)) return;
                break;
            default: return;
        }
        if (v->object_type()==UhdmObjectType::ArrayVar) scope_draw_elements_.insert(v);
        if (decl->dimensions.size()+ti.typedef_udims.size()>1) return;
        if (v->object_type()==UhdmObjectType::ArrayVar &&
            v->get_field_int("VpiArrayType")!=UhdmVpi::VpiQueueArray &&
            v->get_field_int("VpiArrayType")!=UhdmVpi::VpiDynamicArray) return;
        scope_draw_targets_.insert(v);
    }

    // A selection is a declaration-rooted path plus terminal subscripts.
    // Only pure index expressions can be compared and sampled once.
    struct DrawPath {
        std::vector<std::string> names;
        std::vector<const ExpressionSyntax*> indices;
    };

    static bool draw_path(const ExpressionSyntax* e, DrawPath& p) {
        auto add_index=[&](const ElementSelectSyntax* s) {
            if (!s || !s->selector || s->selector->kind!=SyntaxKind::BitSelect) return false;
            auto* x=static_cast<const BitSelectSyntax*>(s->selector)->expr;
            if (!x || (x->kind!=SyntaxKind::IdentifierName && x->kind!=SyntaxKind::IntegerLiteralExpression))
                return false;
            p.indices.push_back(x);
            return true;
        };
        if (!e) return false;
        if (e->kind==SyntaxKind::ElementSelectExpression) {
            auto* s=static_cast<const ElementSelectExpressionSyntax*>(e);
            return draw_path(s->left,p) && add_index(s->select);
        }
        if (e->kind==SyntaxKind::ScopedName) {
            auto* n=static_cast<const ScopedNameSyntax*>(e);
            return n->separator.kind==TokenKind::Dot && collect_dotted_parts(n->left,p.names) &&
                   draw_path(n->right,p);
        }
        if (e->kind==SyntaxKind::IdentifierSelectName) {
            auto* n=static_cast<const IdentifierSelectNameSyntax*>(e);
            p.names.emplace_back(n->identifier.value_text());
            for (auto* s:n->selectors) if (!add_index(s)) return false;
            return true;
        }
        return collect_dotted_parts(e,p.names);
    }

    // Version 2 shares the target node between the call and the predicate.
    // Subscripts travel in Tf_call_args in source order, never in a name.
    UhdmNode* selected_draw(const ExpressionSyntax* value, const ConstraintBlockSyntax* body,
                            ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm,
                            const InvocationExpressionSyntax* inv, bool task,
                            const IdentifierNameSyntax* receiver=nullptr) {
        if (!body || body->items.size()!=1 || !body->items[0] ||
            body->items[0]->kind!=SyntaxKind::ExpressionConstraint) return nullptr;
        auto* term=static_cast<const ExpressionConstraintSyntax*>(body->items[0]);
        if (!term->soft.is_empty() || !term->expr || term->expr->kind!=SyntaxKind::InsideExpression) return nullptr;
        auto* in=static_cast<const InsideExpressionSyntax*>(term->expr);
        DrawPath target, predicate;
        if (receiver) {
            // An explicit object argument selects a field of the receiver,
            // even when a local has the same spelling. Keep it distinct from
            // a writable scope target until the class qualifiers are checked.
            if (!value || value->kind!=SyntaxKind::IdentifierName || !draw_path(in->expr,target) ||
                target.names.size()!=2 || target.names.front()!=static_cast<const IdentifierNameSyntax*>(value)->identifier.value_text() ||
                target.indices.empty()) return nullptr;
            for (auto* ix:target.indices) if (ix->kind!=SyntaxKind::IntegerLiteralExpression) return nullptr;
            target.names.insert(target.names.begin(),std::string(receiver->identifier.value_text()));
            if (!scope.lookup_decl(target.names.front()) || !in->ranges || in->ranges->valueRanges.size()!=1)
                return nullptr;
            predicate=target;
        } else if (!draw_path(value,target) || !draw_path(in->expr,predicate) ||
            target.names!=predicate.names || target.names.empty() ||
            target.indices.size()!=predicate.indices.size() || !scope.lookup_decl(target.names[0]) ||
            !in->ranges || in->ranges->valueRanges.size()!=1) return nullptr;
        for (size_t i=0;i<target.indices.size();++i) {
            auto* a=target.indices[i]; auto* b=predicate.indices[i];
            if (a->kind!=b->kind) return nullptr;
            if (a->kind==SyntaxKind::IdentifierName) {
                const std::string name(static_cast<const IdentifierNameSyntax*>(a)->identifier.value_text());
                if (!scope.lookup_decl(name) || name!=static_cast<const IdentifierNameSyntax*>(b)->identifier.value_text())
                    return nullptr;
            } else if (static_cast<const LiteralExpressionSyntax*>(a)->literal.raw_text!=
                       static_cast<const LiteralExpressionSyntax*>(b)->literal.raw_text) return nullptr;
        }
        auto* item=in->ranges->valueRanges.first_node();
        if (!item) return nullptr;
        DrawPath source;
        std::optional<int64_t> lo,hi;
        if (item->kind==SyntaxKind::ValueRangeExpression) {
            auto* r=static_cast<const ValueRangeExpressionSyntax*>(item);
            auto decimal=[](const ExpressionSyntax* e)->std::optional<int64_t> {
                if (!e || e->kind!=SyntaxKind::IntegerLiteralExpression) return {};
                auto text=static_cast<const LiteralExpressionSyntax*>(e)->literal.raw_text;
                if (text.empty() || text.size()>10 || text.find_first_not_of("0123456789")!=std::string_view::npos)
                    return {};
                int64_t v=0;
                for (char c:text) v=v*10+c-'0';
                return v<=2147483647 ? std::optional<int64_t>(v) : std::nullopt;
            };
            lo=decimal(r->left); hi=decimal(r->right);
            if (!lo || !hi || *hi<*lo || r->op.raw_text!=":") return nullptr;
        } else if (receiver || !collect_dotted_parts(item,source.names) || source.names.empty() ||
                   !scope.lookup_decl(source.names[0])) return nullptr;
        if (target.names.size()==1) {
            auto* decl=scope.lookup_decl(target.names[0]);
            if (target.indices.empty()) {
                if (source.names.size()<2 || !scope_draw_targets_.contains(decl) ||
                    decl->object_type()==UhdmObjectType::ArrayVar) return nullptr;
            } else if (!scope_draw_elements_.contains(decl)) return nullptr;
        }
        auto path=[&](const DrawPath& p,UhdmNode* owner,const ExpressionSyntax* loc) {
            auto* decl=scope.lookup_decl(p.names.front());
            auto* ref=p.names.size()==1 ? make_ref_obj(p.names[0],decl,owner) : db_.create(UhdmObjectType::HierPath);
            ref->parent=owner;
            set_loc(ref,loc,sm);
            if (p.names.size()>1) for (size_t i=0;i<p.names.size();++i)
                ref->add_list_ref("Path_elems",make_ref_obj(p.names[i],i?nullptr:decl,ref));
            return ref;
        };
        auto* call=db_.create(task?UhdmObjectType::MethodTaskCall:UhdmObjectType::MethodFuncCall);
        call->parent=parent;
        set_loc(call,inv,sm);
        call->set_string("VpiName",receiver?"vfe.object.selection.1":"vfe.std.randomize.2");
        auto* prefix=path(target,call,value);
        call->set_ref("Prefix",prefix);
        for (auto* ix:target.indices) call->add_list_ref("Tf_call_args",lower_expr(ix,scope,call,sm));
        auto* block=db_.create(UhdmObjectType::Constraint);
        block->parent=call;
        set_loc(block,body,sm);
        block->set_bool("VpiIsConstraintEnabled",true);
        call->set_ref("With",block);
        auto* op=db_.create(UhdmObjectType::Operation);
        op->parent=block;
        set_loc(op,in,sm);
        op->set_int("VpiOpType",UhdmVpi::VpiInsideOp);
        block->add_list_ref("Constraint_items",op);
        op->add_list_ref("Operands",prefix);
        if (lo) {
            auto* range=db_.create(UhdmObjectType::Range);
            range->parent=op;
            auto* l=make_uint_const(*lo,32,true); auto* h=make_uint_const(*hi,32,true);
            l->parent=h->parent=range;
            range->set_ref("Left_expr",l); range->set_ref("Right_expr",h);
            op->add_list_ref("Operands",range);
        } else op->add_list_ref("Operands",path(source,op,item));
        return call;
    }

    // Bind every joint target before lowering any relation. Paths use
    // individual names so a receiver cannot collide with a local field.
    UhdmNode* joint_draw(const InvocationExpressionSyntax* inv,const ConstraintBlockSyntax* body,
                         ScopeContext& scope,UhdmNode* owner,const text::SourceManager* sm,bool task) {
        if (!body || body->items.empty() || !inv->arguments || !inv->attributes.empty()) return nullptr;
        std::vector<const ExpressionSyntax*> targets;
        std::vector<std::vector<std::string>> paths;
        for (auto* arg:inv->arguments->parameters) {
            if (!arg || arg->kind!=SyntaxKind::OrderedArgument) return nullptr;
            auto* e=unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(arg)->expr);
            std::vector<std::string> path;
            if (!collect_dotted_parts(e,path) || path.empty() || !scope.lookup_decl(path.front()) ||
                std::find(paths.begin(),paths.end(),path)!=paths.end()) return nullptr;
            if (path.size()==1 && !scope_draw_targets_.contains(scope.lookup_decl(path.front()))) return nullptr;
            paths.push_back(std::move(path));
            targets.push_back(e);
        }
        if (paths.empty() || paths.size()>8) return nullptr;
        bool joint=paths.size()>1 || paths[0].size()>1;
        // A single conditional block has no fall-through constraint. Keep
        // its guard separate from the hard predicates for lazy evaluation.
        const ExpressionSyntax* guard=nullptr;
        if (body->items.size()==1 && (*body->items.begin())->kind==SyntaxKind::ConditionalConstraint) {
            auto* branch=static_cast<const ConditionalConstraintSyntax*>(*body->items.begin());
            if (joint || branch->elseClause || !branch->condition || !branch->constraints ||
                branch->constraints->kind!=SyntaxKind::ConstraintBlock) return nullptr;
            guard=branch->condition;
            body=static_cast<const ConstraintBlockSyntax*>(branch->constraints);
            if (body->items.empty()) return nullptr;
            joint=true;
        }
        auto operand=[&](const ExpressionSyntax* e)->int {
            if (!e) return -1;
            if (e->kind==SyntaxKind::IntegerLiteralExpression) {
                auto raw=static_cast<const LiteralExpressionSyntax*>(e)->literal.raw_text;
                return !raw.empty() && raw.size()<=10 && raw.find_first_not_of("0123456789")==std::string_view::npos &&
                       (raw.size()<10 || raw<="2147483647") ? 0 : -1;
            }
            std::vector<std::string> path;
            if (!collect_dotted_parts(e,path) || path.empty() || !scope.lookup_decl(path[0])) return -1;
            if (std::find(paths.begin(),paths.end(),path)!=paths.end()) return 1;
            joint=true;
            return path.size()==1 ? 0 : -1;
        };
        for (auto* item:body->items) {
            if (!item || item->kind!=SyntaxKind::ExpressionConstraint) return nullptr;
            auto* term=static_cast<const ExpressionConstraintSyntax*>(item);
            if (!term->soft.is_empty() || !term->expr) return nullptr;
            if (guard) continue;
            switch (term->expr->kind) {
                case SyntaxKind::EqualityExpression: case SyntaxKind::LessThanExpression:
                case SyntaxKind::GreaterThanExpression: case SyntaxKind::LessThanEqualExpression:
                case SyntaxKind::GreaterThanEqualExpression: break;
                default: return nullptr;
            }
            auto* bin=static_cast<const BinaryExpressionSyntax*>(term->expr);
            int l=operand(bin->left),r=operand(bin->right);
            if (bin->right && bin->right->kind==SyntaxKind::AddExpression) {
                auto* sum=static_cast<const BinaryExpressionSyntax*>(bin->right);
                if (operand(sum->left)!=1 || !sum->right || sum->right->kind!=SyntaxKind::IntegerLiteralExpression ||
                    operand(sum->right)!=0) return nullptr;
                r=1;
                joint=true;
            }
            if (l<0 || r<0 || (l!=1 && r!=1)) return nullptr;
        }
        if (!joint) return nullptr;
        auto* call=db_.create(task?UhdmObjectType::MethodTaskCall:UhdmObjectType::MethodFuncCall);
        call->parent=owner;
        call->set_string("VpiName",guard?"vfe.std.guarded.1":"vfe.std.joint.1");
        set_loc(call,inv,sm);
        call->set_ref("Prefix",lower_expr(targets[0],scope,call,sm));
        if (guard) call->add_list_ref("Tf_call_args",lower_expr(guard,scope,call,sm));
        for (size_t i=1;i<targets.size();++i) call->add_list_ref("Tf_call_args",lower_expr(targets[i],scope,call,sm));
        auto* block=db_.create(UhdmObjectType::Constraint);
        block->parent=call;
        block->set_bool("VpiIsConstraintEnabled",true);
        set_loc(block,body,sm);
        call->set_ref("With",block);
        for (auto* item:body->items)
            block->add_list_ref("Constraint_items",lower_expr(static_cast<const ExpressionConstraintSyntax*>(item)->expr,scope,block,sm));
        return call;
    }

    // Use a versioned method node with a declaration-bound prefix so old
    // readers cannot mistake std::randomize for a receiver's randomize().
    UhdmNode* lower_scope_draw(const InvocationExpressionSyntax* inv, const ConstraintBlockSyntax* body,
                               ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm, bool task) {
        if (!inv || !inv->left || inv->left->kind!=SyntaxKind::ScopedName) return nullptr;
        auto* sc=static_cast<const ScopedNameSyntax*>(inv->left);
        if (!sc->left || !sc->right || sc->separator.kind!=TokenKind::DoubleColon ||
            extract_name_text(sc->left)!="std" || extract_name_text(sc->right)!="randomize") return nullptr;
        auto reject=[&](const char* reason) {
            auto* bad=db_.create(task ? UhdmObjectType::UnsupportedStmt : UhdmObjectType::UnsupportedExpr);
            bad->parent=parent;
            set_loc(bad,inv,sm);
            add_error("VFE_UNSUPPORTED_SCOPE_RANDOMIZE "+bad->file+":"+std::to_string(bad->line_no)+" "+reason);
            return bad;
        };
        if (auto* joint=joint_draw(inv,body,scope,parent,sm,task)) return joint;
        if (!inv->arguments || inv->arguments->parameters.size()!=1 || !inv->attributes.empty())
            return reject("expected writable target or supported relational tuple");
        auto* arg=inv->arguments->parameters.first_node();
        auto* value=arg && arg->kind==SyntaxKind::OrderedArgument
            ? unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(arg)->expr) : nullptr;
        if (auto* call=selected_draw(value,body,scope,parent,sm,inv,task)) return call;
        if (!value || value->kind!=SyntaxKind::IdentifierName) return reject("invalid selected target or membership predicate");
        auto name=std::string(static_cast<const IdentifierNameSyntax*>(value)->identifier.value_text());
        auto* target=scope.lookup_decl(name);
        if (!target || !scope_draw_targets_.contains(target))
            return reject("expected writable 1-32 bit scalar, dynamic array or queue");
        auto* call=db_.create(task ? UhdmObjectType::MethodTaskCall : UhdmObjectType::MethodFuncCall);
        call->parent=parent;
        set_loc(call,inv,sm);
        call->set_string("VpiName","vfe.std.randomize.1");
        auto* prefix=make_ref_obj(name,target,call);
        set_loc(prefix,value,sm);
        call->set_ref("Prefix",prefix);
        if (body) {
            auto* block=db_.create(UhdmObjectType::Constraint);
            block->parent=call;
            set_loc(block,body,sm);
            bool sets=false, arrays=false, typed=false, labels=false;
            if (!lower_hard_intervals(body,block,sm,sets,arrays,typed,scope,labels,nullptr,target))
                return reject("unsupported scope predicate or unlisted target");
            block->set_bool("VpiIsConstraintEnabled",true);
            call->set_ref("With",block);
        }
        return call;
    }

    // A selected restriction follows object identity, unlike foreach.
    // Prove a repeated receiver has the same simple root and subscript,
    // then retain only the receiver-relative path in each comparison.
    bool lower_handle_slot(const ExpressionSyntax* receiver, const ConstraintBlockSyntax* body,
                           UhdmNode* block, ScopeContext& scope, const text::SourceManager* sm) {
        using Part=std::pair<std::string,const ExpressionSyntax*>;
        auto split=[](auto&& self,const ExpressionSyntax* e,std::vector<Part>& path)->bool {
            if (!e || path.size()>=3) return false;
            if (e->kind==SyntaxKind::ElementSelectExpression) {
                auto* s=static_cast<const ElementSelectExpressionSyntax*>(e);
                if (!self(self,s->left,path) || path.empty() || path.back().second ||
                    !s->select || !s->select->selector || s->select->selector->kind!=SyntaxKind::BitSelect) return false;
                auto* idx=static_cast<const BitSelectSyntax*>(s->select->selector)->expr;
                if (!idx || (idx->kind!=SyntaxKind::IdentifierName && idx->kind!=SyntaxKind::IntegerLiteralExpression)) return false;
                path.back().second=idx;
                return true;
            }
            if (e->kind==SyntaxKind::ScopedName) {
                auto* dot=static_cast<const ScopedNameSyntax*>(e);
                return dot->separator.kind==TokenKind::Dot && self(self,dot->left,path) && self(self,dot->right,path);
            }
            if (e->kind==SyntaxKind::MemberAccessExpression) {
                auto* dot=static_cast<const MemberAccessExpressionSyntax*>(e);
                if (!self(self,dot->left,path)) return false;
                path.emplace_back(dot->name.value_text(),nullptr);
                return true;
            }
            if (e->kind==SyntaxKind::IdentifierName) {
                path.emplace_back(static_cast<const IdentifierNameSyntax*>(e)->identifier.value_text(),nullptr);
                return true;
            }
            if (e->kind!=SyntaxKind::IdentifierSelectName) return false;
            auto* name=static_cast<const IdentifierSelectNameSyntax*>(e);
            if (name->selectors.size()!=1 || !name->selectors[0]) return false;
            auto* sel=name->selectors[0]->selector;
            if (!sel || sel->kind!=SyntaxKind::BitSelect) return false;
            auto* idx=static_cast<const BitSelectSyntax*>(sel)->expr;
            if (!idx || (idx->kind!=SyntaxKind::IdentifierName && idx->kind!=SyntaxKind::IntegerLiteralExpression)) return false;
            path.emplace_back(name->identifier.value_text(),idx);
            return true;
        };
        std::vector<Part> root;
        if (!body || body->items.empty() || !split(split,receiver,root) || root.size()!=1 ||
            !scope.lookup_decl(root[0].first)) return false;
        struct Term {const BinaryExpressionSyntax* expr; Part array; std::string member;};
        std::vector<Term> terms;
        for (auto* item:body->items) {
            if (!item || item->kind!=SyntaxKind::ExpressionConstraint) return false;
            auto* term=static_cast<const ExpressionConstraintSyntax*>(item);
            if (!term->soft.is_empty() || !term->expr) return false;
            switch (term->expr->kind) {
                case SyntaxKind::EqualityExpression: case SyntaxKind::LessThanExpression:
                case SyntaxKind::GreaterThanExpression: case SyntaxKind::LessThanEqualExpression:
                case SyntaxKind::GreaterThanEqualExpression: break;
                default: return false;
            }
            auto* b=static_cast<const BinaryExpressionSyntax*>(term->expr);
            std::vector<Part> path;
            if (!b->attributes.empty() || !split(split,b->left,path) || path.size()<2 ||
                path.size()>3 || path.back().second || !b->right) return false;
            if (path.size()==3) {
                auto* idx=path[0].second;
                auto* other=root[0].second;
                if (path[0].first!=root[0].first || bool(idx)!=bool(other) ||
                    (idx && (idx->kind!=other->kind ||
                    (idx->kind==SyntaxKind::IdentifierName ?
                       static_cast<const IdentifierNameSyntax*>(idx)->identifier.value_text()!=static_cast<const IdentifierNameSyntax*>(other)->identifier.value_text() :
                       static_cast<const LiteralExpressionSyntax*>(idx)->literal.raw_text!=static_cast<const LiteralExpressionSyntax*>(other)->literal.raw_text)))) return false;
            }
            auto array=path[path.size()-2];
            if (!array.second || array.second->kind!=SyntaxKind::IntegerLiteralExpression) return false;
            auto decimal=[](const ExpressionSyntax* x) {
                auto raw=static_cast<const LiteralExpressionSyntax*>(x)->literal.raw_text;
                return !raw.empty() && raw.size()<=10 && (raw.size()<10 || raw<="2147483647") &&
                       raw.find_first_not_of("0123456789")==std::string_view::npos;
            };
            if (!decimal(array.second)) return false;
            if (b->right->kind==SyntaxKind::IntegerLiteralExpression) {
                if (!decimal(b->right)) return false;
            } else if (b->right->kind==SyntaxKind::IntegerVectorExpression) {
                auto* v=static_cast<const IntegerVectorExpressionSyntax*>(b->right);
                if ((v->base.raw_text!="'d" && v->base.raw_text!="'D") || v->size.raw_text.empty() ||
                    v->value.raw_text.empty() || v->value.raw_text.find_first_not_of("0123456789")!=std::string_view::npos) return false;
            } else return false;
            terms.push_back({b,array,path.back().first});
        }
        for (const auto& t:terms) {
            auto* op=db_.create(UhdmObjectType::Operation);
            op->parent=block;
            set_loc(op,t.expr,sm);
            op->set_int("VpiOpType",binary_vpi_op(t.expr->kind));
            auto* path=db_.create(UhdmObjectType::HierPath);
            path->parent=op;
            set_loc(path,t.expr->left,sm);
            auto* slot=db_.create(UhdmObjectType::BitSelect);
            slot->parent=path;
            slot->set_string("VpiName",t.array.first);
            slot->set_ref("VpiIndex",lower_expr(t.array.second,scope,slot,sm));
            path->add_list_ref("Path_elems",slot);
            path->add_list_ref("Path_elems",make_ref_obj(t.member,nullptr,path));
            op->add_list_ref("Operands",path);
            op->add_list_ref("Operands",lower_expr(t.expr->right,scope,op,sm));
            block->add_list_ref("Constraint_items",op);
        }
        return true;
    }

    // A uniform projection over every existing element. The loop owns
    // the binder and each comparison names a field of that element.
    bool lower_handle_foreach(const ExpressionSyntax* receiver, const LoopConstraintSyntax* clause,
                              UhdmNode* block, ScopeContext& scope, const text::SourceManager* sm) {
        auto id=[](const ExpressionSyntax* e) -> std::string {
            if (!e || e->kind!=SyntaxKind::IdentifierName) return {};
            return std::string(static_cast<const IdentifierNameSyntax*>(e)->identifier.value_text());
        };
        auto* list=clause->loopList;
        if (id(receiver).empty() || !scope.lookup_decl(id(receiver)) || !list ||
            list->loopVariables.size()!=1 || !clause->constraints ||
            clause->constraints->kind!=SyntaxKind::ConstraintBlock) return false;
        auto array=id(list->arrayName), index=id(list->loopVariables.first_node());
        auto& terms=static_cast<const ConstraintBlockSyntax*>(clause->constraints)->items;
        if (array.empty() || index.empty() || array==index || terms.empty()) return false;
        auto* loop=db_.create(UhdmObjectType::ConstrForeach);
        loop->parent=block;
        set_loc(loop,clause,sm);
        loop->set_ref("Variable",make_ref_obj(array,nullptr,loop));
        auto* binder=db_.create(UhdmObjectType::IntVar);
        binder->parent=loop;
        binder->set_string("VpiName",index);
        loop->add_list_ref("VpiLoopVars",binder);
        for (auto* term:terms) {
            if (!term || term->kind!=SyntaxKind::ExpressionConstraint) return false;
            auto* part=static_cast<const ExpressionConstraintSyntax*>(term);
            if (!part->soft.is_empty() || !part->expr) return false;
            switch (part->expr->kind) {
                case SyntaxKind::EqualityExpression: case SyntaxKind::LessThanExpression:
                case SyntaxKind::GreaterThanExpression: case SyntaxKind::LessThanEqualExpression:
                case SyntaxKind::GreaterThanEqualExpression: break;
                default: return false;
            }
            auto* b=static_cast<const BinaryExpressionSyntax*>(part->expr);
            if (!b->attributes.empty() || !b->left || !b->right ||
                b->right->kind!=SyntaxKind::IntegerLiteralExpression) return false;
            auto raw=static_cast<const LiteralExpressionSyntax*>(b->right)->literal.raw_text;
            if (raw.empty() || raw.size()>10 || (raw.size()==10 && raw>"2147483647") ||
                raw.find_first_not_of("0123456789")!=std::string_view::npos) return false;
            const ExpressionSyntax* base=nullptr;
            std::string field;
            if (b->left->kind==SyntaxKind::ScopedName) {
                auto* dot=static_cast<const ScopedNameSyntax*>(b->left);
                if (dot->separator.kind!=TokenKind::Dot) return false;
                base=dot->left;
                field=id(dot->right);
            } else if (b->left->kind==SyntaxKind::MemberAccessExpression) {
                auto* dot=static_cast<const MemberAccessExpressionSyntax*>(b->left);
                base=dot->left;
                field=dot->name.value_text();
            }
            if (!base || field.empty() || base->kind!=SyntaxKind::IdentifierSelectName) return false;
            auto* path=static_cast<const IdentifierSelectNameSyntax*>(base);
            if (path->identifier.value_text()!=array || path->selectors.size()!=1 || !path->selectors[0]) return false;
            auto* sel=path->selectors[0]->selector;
            if (!sel || sel->kind!=SyntaxKind::BitSelect ||
                id(static_cast<const BitSelectSyntax*>(sel)->expr)!=index) return false;
            auto* op=db_.create(UhdmObjectType::Operation);
            op->parent=loop;
            set_loc(op,b,sm);
            op->set_int("VpiOpType",binary_vpi_op(b->kind));
            auto* lhs=make_ref_obj(field,nullptr,op);
            set_loc(lhs,b->left,sm);
            op->add_list_ref("Operands",lhs);
            op->add_list_ref("Operands",lower_expr(b->right,scope,op,sm));
            loop->add_list_ref("Constraint_exprs",op);
        }
        block->add_list_ref("Constraint_items",loop);
        return true;
    }

    // Preserve the complete receiver path. Unqualified field names are
    // deliberately unbound until the receiver's static class is known.
    // Only explicit local:: references bind to caller storage here.
    bool lower_object_relation(const ExpressionSyntax* receiver, const ConstraintBlockSyntax* body,
                               UhdmNode* block, ScopeContext& scope, const text::SourceManager* sm) {
        if (!body || body->items.size()!=1) return false;
        const ConstraintItemSyntax* item=*body->items.begin();
        if (item && item->kind==SyntaxKind::LoopConstraint)
            return lower_handle_foreach(receiver,static_cast<const LoopConstraintSyntax*>(item),block,scope,sm);
        // Contract .8 has two ordered equalities. An absent else arm
        // leaves the target unconstrained when the selector is false.
        const BinaryExpressionSyntax* guard=nullptr;
        if (item && item->kind==SyntaxKind::ConditionalConstraint) {
            auto* branch=static_cast<const ConditionalConstraintSyntax*>(item);
            if (branch->elseClause || !branch->condition ||
                branch->condition->kind!=SyntaxKind::EqualityExpression) return false;
            guard=static_cast<const BinaryExpressionSyntax*>(branch->condition);
            item=branch->constraints;
        }
        if (!item || item->kind!=SyntaxKind::ExpressionConstraint) return false;
        auto* term=static_cast<const ExpressionConstraintSyntax*>(item);
        if (!term->soft.is_empty() || !term->expr) return false;
        switch (term->expr->kind) {
            case SyntaxKind::EqualityExpression: case SyntaxKind::LessThanExpression:
            case SyntaxKind::GreaterThanExpression: case SyntaxKind::LessThanEqualExpression:
            case SyntaxKind::GreaterThanEqualExpression: break;
            default: return false;
        }
        auto* expr=static_cast<const BinaryExpressionSyntax*>(term->expr);
        std::vector<std::string> owner,path;
        if (!collect_dotted_parts(receiver,owner) || owner.empty() || !scope.lookup_decl(owner[0]) ||
            !expr->left || !expr->right || !collect_dotted_parts(expr->left,path) || path.empty()) return false;
        if (path.size()>1 && (path.size()!=owner.size()+1 ||
            !std::equal(owner.begin(),owner.end(),path.begin()))) return false;
        std::vector<std::string> selector;
        if (guard) {
            if (expr->kind!=SyntaxKind::EqualityExpression || !guard->left || !guard->right ||
                !collect_dotted_parts(guard->left,selector) || selector.empty() ||
                (selector.size()>1 && (selector.size()!=owner.size()+1 ||
                  !std::equal(owner.begin(),owner.end(),selector.begin()))) ||
                guard->right->kind!=SyntaxKind::IntegerLiteralExpression) return false;
            auto raw=static_cast<const LiteralExpressionSyntax*>(guard->right)->literal.raw_text;
            if (raw.empty() || raw.size()>10 || (raw.size()==10 && raw>"2147483647") ||
                raw.find_first_not_of("0123456789")!=std::string_view::npos) return false;
        }
        const auto* rhs=expr->right;
        UhdmNode* input=nullptr;
        if (rhs->kind==SyntaxKind::IntegerLiteralExpression) {
            auto raw=static_cast<const LiteralExpressionSyntax*>(rhs)->literal.raw_text;
            if ((!guard && path.size()==1) || raw.empty() || raw.size()>10 || (raw.size()==10 && raw>"2147483647") ||
                raw.find_first_not_of("0123456789")!=std::string_view::npos) return false;
        } else {
            if (expr->kind!=SyntaxKind::EqualityExpression) return false;
            if (rhs->kind==SyntaxKind::ScopedName) {
                auto* scoped=static_cast<const ScopedNameSyntax*>(rhs);
                if (!scoped->left || scoped->left->kind!=SyntaxKind::LocalScope ||
                    scoped->separator.kind!=TokenKind::DoubleColon || !scoped->right ||
                    scoped->right->kind!=SyntaxKind::IdentifierName) return false;
                rhs=scoped->right;
                input=scope.lookup_decl(std::string(static_cast<const IdentifierNameSyntax*>(rhs)->identifier.value_text()));
                if (!input || input->object_type()!=UhdmObjectType::IntVar ||
                    !input->parent || input->parent->object_type()!=UhdmObjectType::ModuleInst) return false;
            } else if (rhs->kind!=SyntaxKind::IdentifierName ||
                       scope.lookup_enum(std::string(static_cast<const IdentifierNameSyntax*>(rhs)->identifier.value_text())))
                return false;
        }
        if (guard) {
            auto* test=db_.create(UhdmObjectType::Operation);
            test->parent=block;
            set_loc(test,guard,sm);
            test->set_int("VpiOpType",binary_vpi_op(guard->kind));
            auto* key=selector.size()==1 ? make_ref_obj(selector.front(),nullptr,test) :
                lower_expr(guard->left,scope,test,sm);
            set_loc(key,guard->left,sm);
            test->add_list_ref("Operands",key);
            test->add_list_ref("Operands",lower_expr(guard->right,scope,test,sm));
            block->add_list_ref("Constraint_items",test);
        }
        auto* op=db_.create(UhdmObjectType::Operation);
        op->parent=block;
        set_loc(op,expr,sm);
        op->set_int("VpiOpType",binary_vpi_op(expr->kind));
        auto* left=path.size()==1 ? make_ref_obj(path.front(),nullptr,op) : lower_expr(expr->left,scope,op,sm);
        auto* right=rhs->kind==SyntaxKind::IntegerLiteralExpression ? lower_expr(rhs,scope,op,sm) :
            make_ref_obj(std::string(static_cast<const IdentifierNameSyntax*>(rhs)->identifier.value_text()),input,op);
        set_loc(left,expr->left,sm);
        set_loc(right,expr->right,sm);
        op->add_list_ref("Operands",left);
        op->add_list_ref("Operands",right);
        block->add_list_ref("Constraint_items",op);
        return true;
    }

    // `arr.m with (e)` / `arr.m(it) with (e)` (IEEE 1800 7.12): a MethodFuncCall on the array whose `With` field
    // is the lowered `e`. The iterator (default `item`) is a variable typed as the array element; its decl is the
    // parent is the call (it is not listed in any field); refs to it in `e` carry it as Actual_group, so codegen
    // finds it there and binds it per element. `it.index` is not modelled.
    // Dispatch constrained object calls before array iterators.
    UhdmNode* lower_array_with_call(const ArrayOrRandomizeMethodExpressionSyntax* aw, ScopeContext& scope,
                                    UhdmNode* parent, const text::SourceManager* sm, bool as_task) {
        if (!aw || !aw->method) return nullptr;
        if (aw->constraints) {
            // A with block is a property of this invocation only. It must
            // never be appended to the class or treated as an array filter.
            const auto* invoke = aw->method->kind == SyntaxKind::InvocationExpression
                ? static_cast<const InvocationExpressionSyntax*>(aw->method) : nullptr;
            if (!aw->args)
                if (auto* draw=lower_scope_draw(invoke,aw->constraints,scope,parent,sm,as_task)) return draw;
            const auto* target = invoke ? invoke->left : aw->method;
            if (!aw->args && invoke && invoke->attributes.empty() && invoke->arguments &&
                invoke->arguments->parameters.size()==1 && target && target->kind==SyntaxKind::MemberAccessExpression) {
                auto* member=static_cast<const MemberAccessExpressionSyntax*>(target);
                auto* arg=invoke->arguments->parameters.first_node();
                if (member->name.value_text()=="randomize" && member->left &&
                    member->left->kind==SyntaxKind::IdentifierName && arg && arg->kind==SyntaxKind::OrderedArgument) {
                    auto* value=unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(arg)->expr);
                    if (auto* result=selected_draw(value,aw->constraints,scope,parent,sm,invoke,as_task,
                            static_cast<const IdentifierNameSyntax*>(member->left))) return result;
                }
            }
            // A bare call inside a class method uses its current object.
            // Keep caller input identity and the original call line for
            // diagnostics after serialization. Never infer missing inputs.
            if (!aw->args && invoke && invoke->attributes.empty() && invoke->arguments &&
                invoke->arguments->parameters.empty() && target && target->kind==SyntaxKind::IdentifierName &&
                static_cast<const IdentifierNameSyntax*>(target)->identifier.value_text()=="randomize") {
                const auto* p=&scope;
                while (p && (!p->scope_node || p->scope_node->object_type()!=UhdmObjectType::ClassDefn))
                    p=p->parent;
                if (p) {
                    auto* block=db_.create(UhdmObjectType::Constraint);
                    bool sets=false,arrays=false,typed=false,labels=false,captured=false;
                    if (lower_hard_intervals(aw->constraints,block,sm,sets,arrays,typed,scope,labels,
                                             &captured,nullptr,true) && captured && !arrays && !sets && !labels) {
                        auto* call=db_.create(as_task ? UhdmObjectType::MethodTaskCall : UhdmObjectType::MethodFuncCall);
                        call->parent=parent;
                        set_loc(call,aw,sm);
                        call->set_string("VpiName","randomize");
                        call->set_ref("Prefix",make_ref_obj("this",nullptr,call));
                        block->parent=call;
                        set_loc(block,aw,sm);
                        block->set_bool("VpiIsConstraintEnabled",true);
                        auto* attr=db_.create(UhdmObjectType::Attribute);
                        attr->parent=block;
                        attr->set_string("VpiName","vfe.hard_intervals.9");
                        if (auto token=first_token_of(*aw); sm && token && token->location.valid())
                            if (auto line=sm->get_line_text(token->location))
                                attr->set_string("VpiValue",std::string(*line));
                        block->add_list_ref("Attributes",attr);
                        call->set_ref("With",block);
                        return call;
                    }
                }
            }
            // An explicit property list changes the active set for this call
            // only. Do not bind the argument against a same-named caller local.
            if (!aw->args && invoke && invoke->attributes.empty() && invoke->arguments &&
                invoke->arguments->parameters.size()==1 && target) {
                const ExpressionSyntax* receiver=nullptr;
                bool implicit=false;
                if (target->kind==SyntaxKind::MemberAccessExpression) {
                    auto* m=static_cast<const MemberAccessExpressionSyntax*>(target);
                    if (m->name.value_text()=="randomize") receiver=m->left;
                } else if (target->kind==SyntaxKind::IdentifierName &&
                           static_cast<const IdentifierNameSyntax*>(target)->identifier.value_text()=="randomize") {
                    for (auto* p=&scope; p; p=p->parent)
                        if (p->scope_node && p->scope_node->object_type()==UhdmObjectType::ClassDefn) {
                            implicit=true;
                            break;
                        }
                }
                auto* arg=invoke->arguments->parameters.first_node();
                auto* value=arg && arg->kind==SyntaxKind::OrderedArgument
                    ? unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(arg)->expr) : nullptr;
                if ((implicit || receiver) && value && value->kind==SyntaxKind::IdentifierName) {
                    std::string name(static_cast<const IdentifierNameSyntax*>(value)->identifier.value_text());
                    auto* block=db_.create(UhdmObjectType::Constraint);
                    bool sets=false, arrays=false, typed=false, labels=false;
                    if (lower_hard_intervals(aw->constraints,block,sm,sets,arrays,typed,scope,labels) &&
                        !sets && !arrays && !typed && !labels && !block->get_field_list("Constraint_items").empty()) {
                        auto* call=db_.create(as_task ? UhdmObjectType::MethodTaskCall : UhdmObjectType::MethodFuncCall);
                        call->parent=parent;
                        set_loc(call,aw,sm);
                        call->set_string("VpiName","randomize");
                        call->set_ref("Prefix",implicit ? make_ref_obj("this",nullptr,call) :
                                                        lower_expr(receiver,scope,call,sm));
                        auto* field=make_ref_obj(name,nullptr,call);
                        set_loc(field,value,sm);
                        call->add_list_ref("Tf_call_args",field);
                        block->parent=call;
                        set_loc(block,aw->constraints,sm);
                        block->set_bool("VpiIsConstraintEnabled",true);
                        auto* attr=db_.create(UhdmObjectType::Attribute);
                        attr->parent=block;
                        attr->set_string("VpiName","vfe.object.field.1");
                        block->add_list_ref("Attributes",attr);
                        call->set_ref("With",block);
                        return call;
                    }
                }
            }
            if (!aw->args && (!invoke || !invoke->arguments || invoke->arguments->parameters.empty()) &&
                target && target->kind == SyntaxKind::MemberAccessExpression) {
                const auto* member = static_cast<const MemberAccessExpressionSyntax*>(target);
                if (member->left && member->name.value_text() == "randomize") {
                    auto* block = db_.create(UhdmObjectType::Constraint);
                    set_loc(block, aw->constraints, sm);
                    bool has_sets = false, has_arrays = false, typed = false, enum_refs = false;
                    bool captured = false;
                    const bool ordinary=lower_hard_intervals(aw->constraints, block, sm, has_sets, has_arrays,
                                                             typed, scope, enum_refs, &captured);
                    const bool fallback=!ordinary && invoke && invoke->attributes.empty() &&
                        block->get_field_list("Constraint_items").empty();
                    const bool order=fallback && lower_field_order(aw->constraints,block,sm);
                    const bool slot=fallback && !order && lower_handle_slot(member->left,aw->constraints,block,scope,sm);
                    if (ordinary || order || slot || (fallback && lower_object_relation(member->left,aw->constraints,block,scope,sm))) {
                        auto* call = db_.create(as_task ? UhdmObjectType::MethodTaskCall : UhdmObjectType::MethodFuncCall);
                        call->parent = parent;
                        set_loc(call, aw, sm);
                        call->set_string("VpiName", "randomize");
                        call->set_ref("Prefix", lower_expr(member->left, scope, call, sm));
                        block->parent = call;
                        block->set_bool("VpiIsConstraintEnabled", true);
                        auto* source = db_.create(UhdmObjectType::Attribute);
                        source->parent = block;
                        const auto items=block->get_field_list("Constraint_items");
                        const bool projected=!ordinary && items.size()==1 &&
                            items.front()->object_type()==UhdmObjectType::ConstrForeach;
                        source->set_string("VpiName", order ? "vfe.field_order.1" : slot ? "vfe.handle_slot.1" : projected ? "vfe.handle_foreach.1" : !ordinary ?
                            (items.size()==2 ? "vfe.hard_intervals.8" : "vfe.hard_intervals.7") : captured ? "vfe.hard_intervals.6" : enum_refs ? "vfe.hard_intervals.5" : typed ? "vfe.hard_intervals.4" : has_arrays ? "vfe.hard_intervals.3" : has_sets ? "vfe.hard_intervals.2" : "vfe.hard_intervals.1");
                        source->set_string("VpiValue", SyntaxPrinter::print_node(*aw->constraints, sm));
                        block->add_list_ref("Attributes", source);
                        call->set_ref("With", block);
                        return call;
                    }
                }
            }
            auto* bad = db_.create(as_task ? UhdmObjectType::UnsupportedStmt : UhdmObjectType::UnsupportedExpr);
            bad->parent = parent;
            set_loc(bad, aw, sm);
            add_error("VFE_UNSUPPORTED_INLINE_CONSTRAINT " + bad->file + ":" + std::to_string(bad->line_no) +
                      " randomize with requires an object and supported hard comparisons or decimal inside sets");
            return bad;
        }
        if (!aw->args || aw->args->expressions.empty()) return nullptr;
        const ExpressionSyntax* m = aw->method;
        const InvocationExpressionSyntax* inv = nullptr;
        const MemberAccessExpressionSyntax* mae = nullptr;
        if (m->kind == SyntaxKind::InvocationExpression) {
            inv = static_cast<const InvocationExpressionSyntax*>(m);
            if (inv->left && inv->left->kind == SyntaxKind::MemberAccessExpression)
                mae = static_cast<const MemberAccessExpressionSyntax*>(inv->left);
        } else if (m->kind == SyntaxKind::MemberAccessExpression) {
            mae = static_cast<const MemberAccessExpressionSyntax*>(m);
        }
        if (!mae || !mae->left) return nullptr;
        const std::string mname(mae->name.value_text());
        if (mname == "randomize") return nullptr;
        // iterator name: `m(x) with` names it, otherwise `item`
        std::string it_name = "item";
        if (inv && inv->arguments && !inv->arguments->parameters.empty()) {
            const auto* a0 = inv->arguments->parameters.first_node();
            const ExpressionSyntax* e0 = a0->kind == SyntaxKind::OrderedArgument
                ? unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a0)->expr) : nullptr;
            if (e0 && e0->kind == SyntaxKind::IdentifierName)
                it_name = std::string(static_cast<const IdentifierNameSyntax*>(e0)->identifier.value_text());
        }
        // element type of the prefix array (falls back to int)
        TypeInfo eti;
        eti.width = 32; eti.is_signed = true; eti.is_two_state = true; eti.var_kind = UhdmObjectType::IntVar;
        if (mae->left->kind == SyntaxKind::IdentifierName) {
            const std::string an(static_cast<const IdentifierNameSyntax*>(mae->left)->identifier.value_text());
            if (const TypeInfo* ti = scope.lookup_decl_type(an)) eti = *ti;
        }
        UhdmNode* call = db_.create(as_task ? UhdmObjectType::MethodTaskCall : UhdmObjectType::MethodFuncCall);
        call->parent = parent;
        set_loc(call, aw, sm);
        call->set_string("VpiName", mname);
        call->set_ref("Prefix", lower_expr(mae->left, scope, call, sm));
        ScopeContext wscope;
        wscope.parent = &scope;
        wscope.scope_node = call;
        wscope.hier_path = scope.hier_path;
        UhdmNode* itv = create_var_node(eti, it_name, call, sm);
        itv->set_string("VpiFullName", scope.hier_path + "." + it_name);
        itv->set_bool("VpiAutomatic", true);
        wscope.decls[it_name] = itv;
        wscope.decl_types[it_name] = eti;
        // `it.index` (IEEE 1800 7.12.4): a second hidden variable `<it>.index` (parent = call) holding the position
        TypeInfo xti;
        xti.width = 32; xti.is_signed = true; xti.is_two_state = true; xti.var_kind = UhdmObjectType::IntVar;
        UhdmNode* ixv = create_var_node(xti, it_name + ".index", call, sm);
        ixv->set_bool("VpiAutomatic", true);
        wscope.decls[it_name + ".index"] = ixv;
        wscope.decl_types[it_name + ".index"] = xti;
        with_index_vars_[it_name] = ixv;
        call->set_ref("With", lower_expr(aw->args->expressions.first_node(), wscope, call, sm));
        with_index_vars_.erase(it_name);
        return call;
    }

    // Resolve explicit indices against the outer dimension, never the
    // physical storage order. Struct names and associative keys use
    // their own lowering. Only expand a complete bounded pattern.
    UhdmNode* lower_indexed_pattern(const BinaryExpressionSyntax* bin, ScopeContext& scope,
                                    UhdmNode* parent, const text::SourceManager* sm) {
        if (!bin->left || bin->left->kind != SyntaxKind::IdentifierName || !bin->right ||
            bin->right->kind != SyntaxKind::AssignmentPatternExpression || pat_assoc_target_) return nullptr;
        const auto* ap = static_cast<const AssignmentPatternExpressionSyntax*>(bin->right);
        if (ap->type || !ap->pattern || ap->pattern->kind != SyntaxKind::StructuredAssignmentPattern)
            return nullptr;
        const std::string name(static_cast<const IdentifierNameSyntax*>(bin->left)->identifier.value_text());
        const auto* ti = scope.lookup_decl_type(name);
        if (!ti) return nullptr;
        int64_t left, right;
        if (pat_uarr_target_) {
            const auto* domain = scope.lookup_array_dims(name);
            if (!domain || domain->dims.size() != 1) return nullptr;
            left = domain->dims.front().left;
            right = domain->dims.front().right;
        } else if (ti->packed_dims.size() >= 2) {
            left = ti->packed_dims.front().first;
            right = ti->packed_dims.front().second;
        } else return nullptr;

        const auto* pat = static_cast<const StructuredAssignmentPatternSyntax*>(ap->pattern);
        bool indexed = false;
        for (const auto* item : pat->items)
            if (item && item->key && item->key->kind != SyntaxKind::DefaultPatternKeyExpression)
                indexed = true;
        if (!indexed) return nullptr;
        auto* op = db_.create(UhdmObjectType::Operation);
        op->parent = parent;
        set_loc(op, ap, sm);
        op->set_int("VpiOpType", pat_uarr_target_ ? UhdmVpi::VpiAssignmentPatternOp : UhdmVpi::VpiConcatOp);
        auto reject = [&](const char* reason) {
            add_error("VFE_PATTERN_INDEX " + op->file + ":" + std::to_string(op->line_no) + " " + reason);
            return op;
        };
        const uint64_t span = static_cast<uint64_t>(std::max(left, right)) -
                              static_cast<uint64_t>(std::min(left, right));
        if (span >= 65536) return reject("unsupported indexed pattern size");
        const int64_t count = static_cast<int64_t>(span + 1);
        std::vector<const ExpressionSyntax*> values(static_cast<size_t>(count));
        const ExpressionSyntax* fallback = nullptr;
        for (const auto* item : pat->items) {
            if (!item || !item->key || !item->expr) return reject("missing key or expression");
            if (item->key->kind == SyntaxKind::DefaultPatternKeyExpression) {
                if (fallback) return reject("duplicate default");
                fallback = item->expr;
                continue;
            }
            auto index = eval_const(item->key, scope);
            if (!index || *index < std::min(left, right) || *index > std::max(left, right))
                return reject("expected a constant index within the declared bounds");
            auto& value = values[static_cast<size_t>(left <= right ? *index - left : left - *index)];
            if (value) return reject("duplicate index");
            value = item->expr;
        }
        for (auto* value : values)
            if (!value && !fallback) return reject("missing index without default");
        const bool unpacked = pat_uarr_target_;
        pat_uarr_target_ = false;
        for (auto* value : values) {
            const auto* element = value ? value : fallback;
            // Packed concatenation is self-sized. Apply the target element
            // width before joining the fields, including unsized literals.
            if (unpacked) op->add_list_ref("Operands", lower_expr(element, scope, op, sm));
            else {
                auto* cast = db_.create(UhdmObjectType::Operation);
                cast->parent = op;
                set_loc(cast, element, sm);
                cast->set_int("VpiOpType", UhdmVpi::VpiCastOp);
                cast->set_int("VpiSize", ti->width / count);
                cast->add_list_ref("Operands", lower_expr(element, scope, cast, sm));
                op->add_list_ref("Operands", cast);
            }
        }
        pat_uarr_target_ = unpacked;
        return op;
    }

    // A formal interface has flattened signal ports, but its subroutines
    // still belong to the concrete instance. Store the exact UHDM target
    // so code generation cannot pick a same-named task in another scope.
    UhdmNode* lower_interface_call(const MemberAccessExpressionSyntax* member,
                                    const ArgumentListSyntax* args, bool statement,
                                    ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        if (!member->left || member->left->kind != SyntaxKind::IdentifierName) return nullptr;
        const auto receiver = extract_name_text(static_cast<const IdentifierNameSyntax*>(member->left));
        const auto* methods = scope.lookup_iface_methods(receiver);
        if (!methods) return nullptr;
        const std::string name(member->name.value_text());
        const auto it = methods->find(name);
        auto* target = it == methods->end() ? nullptr : it->second;
        const bool function = target && target->object_type() == UhdmObjectType::Function;
        auto* call = db_.create(function ? UhdmObjectType::FuncCall : UhdmObjectType::TaskCall);
        call->parent = parent;
        set_loc(call, member, sm);
        call->set_string("VpiName", name);
        const auto reject = [&](const std::string& reason) {
            add_error("VFE_INTERFACE_CALL " + call->file + ":" + std::to_string(call->line_no) + ":" +
                      std::to_string(call->column_no) + " " + receiver + "." + name + " " + reason);
            return call;
        };
        if (!target) return reject("missing or not imported by modport");
        if (!statement && !function) return reject("task used as a value");
        call->set_ref(function ? "Function" : "Task", target);
        size_t count = 0;
        if (args) for (auto* arg : args->parameters) {
            if (!arg || arg->kind != SyntaxKind::OrderedArgument) return reject("requires positional arguments");
            const auto* expr = unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(arg)->expr);
            if (!expr) return reject("missing argument");
            call->add_list_ref("Tf_call_args", lower_expr(expr, scope, call, sm));
            ++count;
        }
        if (count != target->get_field_list("Io_decls").size()) return reject("requires all formal arguments");
        return call;
    }

    UhdmNode* lower_expr_as_stmt(const ExpressionSyntax* expr, ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        if (!expr) return nullptr;
        switch (expr->kind) {
            case SyntaxKind::AssignmentExpression:
            case SyntaxKind::NonblockingAssignmentExpression:
            case SyntaxKind::AddAssignmentExpression:
            case SyntaxKind::SubtractAssignmentExpression:
            case SyntaxKind::MultiplyAssignmentExpression:
            case SyntaxKind::DivideAssignmentExpression:
            case SyntaxKind::ModAssignmentExpression:
            case SyntaxKind::AndAssignmentExpression:
            case SyntaxKind::OrAssignmentExpression:
            case SyntaxKind::XorAssignmentExpression:
            case SyntaxKind::LogicalLeftShiftAssignmentExpression:
            case SyntaxKind::LogicalRightShiftAssignmentExpression:
            case SyntaxKind::ArithmeticLeftShiftAssignmentExpression:
            case SyntaxKind::ArithmeticRightShiftAssignmentExpression: {
                const auto* bin = static_cast<const BinaryExpressionSyntax*>(expr);
                UhdmNode* asgn = db_.create(UhdmObjectType::Assignment);
                asgn->parent = parent;
                set_loc(asgn, expr, sm);
                bool blocking = (expr->kind != SyntaxKind::NonblockingAssignmentExpression);
                asgn->set_bool("VpiBlocking", blocking);
                UhdmNode* lhs = lower_expr(bin->left, scope, asgn, sm);
                UhdmNode* saved_pat_ts = pat_target_ts_;
                const bool saved_pat_assoc = pat_assoc_target_;
                const bool saved_pat_uarr = pat_uarr_target_;
                pat_target_ts_ = nullptr;
                pat_assoc_target_ = false;
                pat_uarr_target_ = false;
                if (bin->left && bin->left->kind == SyntaxKind::IdentifierName) {
                    const std::string an(static_cast<const IdentifierNameSyntax*>(bin->left)->identifier.value_text());
                    if (UhdmNode* ad = scope.lookup_decl(an); ad && ad->object_type() == UhdmObjectType::ArrayVar && ad->get_field_int("VpiArrayType") == UhdmVpi::VpiAssocArray) pat_assoc_target_ = true;
                }
                if (bin->left && bin->left->kind == SyntaxKind::IdentifierName) {
                    const std::string ln(static_cast<const IdentifierNameSyntax*>(bin->left)->identifier.value_text());
                    if (const TypeInfo* lti = scope.lookup_decl_type(ln); lti && lti->typespec) pat_target_ts_ = lti->typespec;
                    if (UhdmNode* ad = scope.lookup_decl(ln); ad && ad->object_type() == UhdmObjectType::ArrayVar &&
                        ad->get_field_int("VpiArrayType") != UhdmVpi::VpiAssocArray) pat_uarr_target_ = true;
                }
                UhdmNode* rhs = lower_indexed_pattern(bin, scope, asgn, sm);
                if (!rhs) {
                    auto rank = nested_rank(lhs,scope);
                    rhs = rank && bin->right ? lower_sequence_pattern(bin->right,rank,scope,asgn,sm)
                                             : lower_expr(bin->right, scope, asgn, sm);
                }
                pat_target_ts_ = saved_pat_ts;
                pat_assoc_target_ = saved_pat_assoc;
                pat_uarr_target_ = saved_pat_uarr;
                if (int64_t comp_op = compound_assign_op(expr->kind); comp_op != 0) {
                    // Desugar `lhs op= rhs` into `lhs = lhs op rhs` for universal simulator compatibility
                    UhdmNode* op = db_.create(UhdmObjectType::Operation);
                    op->parent = asgn;
                    set_loc(op, expr, sm);
                    op->set_int("VpiOpType", comp_op);
                    // The assignment owns the lvalue. Reuse its identity for the implicit read.
                    op->add_list_ref("Operands", lhs);
                    op->add_list_ref("Operands", rhs);
                    rhs = op;
                }
                asgn->set_ref("Lhs", lhs);
                asgn->set_ref("Rhs", rhs);
                return asgn;
            }
            case SyntaxKind::PostincrementExpression:
            case SyntaxKind::PostdecrementExpression:
            case SyntaxKind::UnaryPreincrementExpression:
            case SyntaxKind::UnaryPredecrementExpression: {
                const ExpressionSyntax* operand =
                    (expr->kind == SyntaxKind::PostincrementExpression || expr->kind == SyntaxKind::PostdecrementExpression)
                        ? static_cast<const PostfixUnaryExpressionSyntax*>(expr)->operand
                        : static_cast<const PrefixUnaryExpressionSyntax*>(expr)->operand;
                bool is_inc = (expr->kind == SyntaxKind::PostincrementExpression || expr->kind == SyntaxKind::UnaryPreincrementExpression);
                UhdmNode* asgn = db_.create(UhdmObjectType::Assignment);
                asgn->parent = parent;
                set_loc(asgn, expr, sm);
                asgn->set_bool("VpiBlocking", true);
                // Both phases of an update address the same evaluated selection.
                auto* lhs = lower_expr(operand, scope, asgn, sm);
                asgn->set_ref("Lhs", lhs);
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = asgn;
                op->set_int("VpiOpType", is_inc ? UhdmVpi::VpiAddOp : UhdmVpi::VpiSubOp);
                op->add_list_ref("Operands", lhs);
                op->add_list_ref("Operands", make_uint_const(1));
                asgn->set_ref("Rhs", op);
                return asgn;
            }
            case SyntaxKind::NewClassExpression: {
                // e.g. `super.new(args);` inside a derived class constructor
                const auto* nc = static_cast<const NewClassExpressionSyntax*>(expr);
                UhdmNode* call = db_.create(UhdmObjectType::MethodTaskCall);
                call->parent = parent;
                set_loc(call, nc, sm);
                call->set_string("VpiName", "new");
                if (nc->scopedNew && nc->scopedNew->kind == SyntaxKind::ScopedName) {
                    const auto* sc = static_cast<const ScopedNameSyntax*>(nc->scopedNew);
                    if (sc->left) call->set_ref("Prefix", lower_expr(sc->left, scope, call, sm));
                } else {
                    call->set_ref("Prefix", make_ref_obj("super", nullptr, call));
                }
                if (nc->argList) {
                    for (const auto* a : nc->argList->parameters) {
                        const ExpressionSyntax* e = nullptr;
                        if (a->kind == SyntaxKind::OrderedArgument)
                            e = unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr);
                        // Ordered UHDM lists cannot encode holes or formal names.
                        if (!e) {
                            add_error("VFE_UNSUPPORTED_CTOR_ARGUMENT " + call->file + ":" +
                                      std::to_string(call->line_no) + ":" + std::to_string(call->column_no) +
                                      " use positional base constructor arguments without holes");
                            break;
                        }
                        call->add_list_ref("Tf_call_args", lower_expr(e, scope, call, sm));
                    }
                }
                return call;
            }
            case SyntaxKind::SuperNewDefaultedArgsExpression: {
                // Argument forwarding must not become a zero-argument call.
                UhdmNode* call = db_.create(UhdmObjectType::MethodTaskCall);
                call->parent = parent;
                set_loc(call, expr, sm);
                add_error("VFE_UNSUPPORTED_CTOR_ARGUMENT " + call->file + ":" +
                          std::to_string(call->line_no) + " super.new(default) needs argument forwarding");
                call->set_string("VpiName", "new");
                call->set_ref("Prefix", make_ref_obj("super", nullptr, call));
                return call;
            }
            case SyntaxKind::InvocationExpression: {
                const auto* inv = static_cast<const InvocationExpressionSyntax*>(expr);
                if (auto* draw=lower_scope_draw(inv,nullptr,scope,parent,sm,true)) return draw;
                if (inv->left && inv->left->kind == SyntaxKind::MemberAccessExpression) {
                    const auto* mae = static_cast<const MemberAccessExpressionSyntax*>(inv->left);
                    if (auto* bound = lower_interface_call(mae, inv->arguments, true, scope, parent, sm)) return bound;
                    std::string mname(mae->name.value_text());
                    UhdmNode* call = db_.create(UhdmObjectType::MethodTaskCall);
                    call->parent = parent;
                    set_loc(call, inv, sm);
                    call->set_string("VpiName", mname);
                    call->set_ref("Prefix", lower_expr(mae->left, scope, call, sm));
                    if (inv->arguments) {
                        for (const auto* a : inv->arguments->parameters) {
                            const ExpressionSyntax* e = nullptr;
                            if (a->kind == SyntaxKind::OrderedArgument)
                                e = unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr);
                            else if (a->kind == SyntaxKind::NamedArgument)
                                e = unwrap_prop_expr(static_cast<const NamedArgumentSyntax*>(a)->expr);
                            if (e) {
                                auto rank = (mname=="push_front" || mname=="push_back")
                                    ? nested_rank(call->get_field_ref("Prefix"),scope) : 0;
                                call->add_list_ref("Tf_call_args", rank>1
                                    ? lower_sequence_pattern(e,rank-1,scope,call,sm)
                                    : lower_expr(e,scope,call,sm));
                            }
                        }
                    }
                    return call;
                }
                std::string fn;
                bool is_sys = false;
                if (inv->left && inv->left->kind == SyntaxKind::SystemName) {
                    fn = std::string(static_cast<const SystemNameSyntax*>(inv->left)->systemIdentifier.value_text());
                    is_sys = !fn.empty() && fn[0] == '$';
                } else if (inv->left && inv->left->kind == SyntaxKind::IdentifierName) {
                    fn = std::string(static_cast<const IdentifierNameSyntax*>(inv->left)->identifier.value_text());
                    is_sys = !fn.empty() && fn[0] == '$';
                } else if (inv->left && inv->left->kind == SyntaxKind::ScopedName) {
                    const auto* sc = static_cast<const ScopedNameSyntax*>(inv->left);
                    std::string pn = sc->left ? extract_name_text(sc->left) : "";
                    std::string mn = sc->right ? extract_name_text(sc->right) : "";
                    if (!pn.empty() && !mn.empty()) {
                        fn = pn + "::" + mn;
                    } else {
                        fn = extract_name_text(static_cast<const NameSyntax*>(inv->left));
                    }
                }
                if (!fn.empty()) {
                    UhdmNode* call = db_.create(is_sys ? UhdmObjectType::SysTaskCall : UhdmObjectType::TaskCall);
                    call->parent = parent;
                    set_loc(call, inv, sm);
                    call->set_string("VpiName", fn);
                    if (!is_sys) {
                        if (UhdmNode* td = scope.lookup_function(fn)) {
                            call->set_ref("Task", td);
                        }
                    }
                    if (inv->arguments) {
                        for (const auto* a : inv->arguments->parameters) {
                            const ExpressionSyntax* e = nullptr;
                            if (a->kind == SyntaxKind::OrderedArgument) {
                                e = unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr);
                            } else if (a->kind == SyntaxKind::NamedArgument) {
                                e = unwrap_prop_expr(static_cast<const NamedArgumentSyntax*>(a)->expr);
                            }
                            if (e) {
                                call->add_list_ref("Tf_call_args", lower_expr(e, scope, call, sm));
                            }
                        }
                    }
                    return call;
                }
                UhdmNode* n = db_.create(UhdmObjectType::NullStmt);
                n->parent = parent;
                set_loc(n, expr, sm);
                return n;
            }
            case SyntaxKind::IdentifierName: {
                // A class function invoked as a statement can have side
                // effects even when its return value is discarded. The
                // packed Task slot cannot reference a Function.
                const auto* id = static_cast<const IdentifierNameSyntax*>(expr);
                std::string fn(id->identifier.value_text());
                if (UhdmNode* td = scope.lookup_function(fn); td &&
                    (td->object_type() == UhdmObjectType::Task ||
                     (td->parent && td->parent->object_type() == UhdmObjectType::ClassDefn))) {
                    const bool function = td->object_type() == UhdmObjectType::Function;
                    UhdmNode* call = db_.create(function ? UhdmObjectType::FuncCall : UhdmObjectType::TaskCall);
                    call->parent = parent;
                    set_loc(call, expr, sm);
                    call->set_string("VpiName", fn);
                    call->set_ref(function ? "Function" : "Task", td);
                    return call;
                }
                UhdmNode* n = db_.create(UhdmObjectType::NullStmt);
                n->parent = parent;
                set_loc(n, expr, sm);
                return n;
            }
            case SyntaxKind::ArrayOrRandomizeMethodExpression: {
                if (UhdmNode* c = lower_array_with_call(static_cast<const ArrayOrRandomizeMethodExpressionSyntax*>(expr), scope, parent, sm, true))
                    return c;
                UhdmNode* n = db_.create(UhdmObjectType::NullStmt);
                n->parent = parent;
                set_loc(n, expr, sm);
                return n;
            }
            case SyntaxKind::MemberAccessExpression: {
                if (auto* bound = lower_interface_call(static_cast<const MemberAccessExpressionSyntax*>(expr),
                                                       nullptr, true, scope, parent, sm)) return bound;
                // A parenthesis-free array method statement (`q.sort;`, `q.reverse;`, IEEE 1800 7.12): a
                // MethodTaskCall with no arguments, like `q.sort()` or `obj.reset()`.
                const auto* mae = static_cast<const MemberAccessExpressionSyntax*>(expr);
                if (mae->left && mae->left->kind == SyntaxKind::IdentifierName) {
                    const std::string an(static_cast<const IdentifierNameSyntax*>(mae->left)->identifier.value_text());
                    // array methods (`q.sort;`) and hierarchical task calls on an instance (`u_mon.accessor;`, the
                    // prefix is not a declared variable), or a declared class handle.
                    UhdmNode* ad = scope.lookup_decl(an);
                    if (!ad || ad->object_type() == UhdmObjectType::ArrayVar || ad->object_type() == UhdmObjectType::ClassVar) {
                        UhdmNode* call = db_.create(UhdmObjectType::MethodTaskCall);
                        call->parent = parent;
                        set_loc(call, expr, sm);
                        call->set_string("VpiName", std::string(mae->name.value_text()));
                        call->set_ref("Prefix", lower_expr(mae->left, scope, call, sm));
                        return call;
                    }
                }
                UhdmNode* n = db_.create(UhdmObjectType::NullStmt);
                n->parent = parent;
                set_loc(n, expr, sm);
                return n;
            }
            case SyntaxKind::SystemName: {
                // A parenthesis-free system task statement such as `$finish;` / `$stop;`.
                const auto* sn = static_cast<const SystemNameSyntax*>(expr);
                std::string fn(sn->systemIdentifier.value_text());
                if (!fn.empty() && fn[0] == '$') {
                    UhdmNode* call = db_.create(UhdmObjectType::SysTaskCall);
                    call->parent = parent;
                    set_loc(call, expr, sm);
                    call->set_string("VpiName", fn);
                    return call;
                }
                UhdmNode* n = db_.create(UhdmObjectType::NullStmt);
                n->parent = parent;
                set_loc(n, expr, sm);
                return n;
            }
            default: {
                UhdmNode* n = db_.create(UhdmObjectType::NullStmt);
                n->parent = parent;
                set_loc(n, expr, sm);
                return n;
            }
        }
    }

    static int64_t compound_assign_op(SyntaxKind k) {
        switch (k) {
            case SyntaxKind::AddAssignmentExpression: return UhdmVpi::VpiAddOp;
            case SyntaxKind::SubtractAssignmentExpression: return UhdmVpi::VpiSubOp;
            case SyntaxKind::MultiplyAssignmentExpression: return UhdmVpi::VpiMultOp;
            case SyntaxKind::DivideAssignmentExpression: return UhdmVpi::VpiDivOp;
            case SyntaxKind::ModAssignmentExpression: return UhdmVpi::VpiModOp;
            case SyntaxKind::AndAssignmentExpression: return UhdmVpi::VpiBitAndOp;
            case SyntaxKind::OrAssignmentExpression: return UhdmVpi::VpiBitOrOp;
            case SyntaxKind::XorAssignmentExpression: return UhdmVpi::VpiBitXorOp;
            case SyntaxKind::LogicalLeftShiftAssignmentExpression: return UhdmVpi::VpiLShiftOp;
            case SyntaxKind::LogicalRightShiftAssignmentExpression: return UhdmVpi::VpiRShiftOp;
            case SyntaxKind::ArithmeticLeftShiftAssignmentExpression: return UhdmVpi::VpiArithLShiftOp;
            case SyntaxKind::ArithmeticRightShiftAssignmentExpression: return UhdmVpi::VpiArithRShiftOp;
            default: return 0;
        }
    }

    UhdmNode* ensure_global_clock(ScopeContext& scope, const SyntaxNode* loc_syn, const text::SourceManager* sm) {
        ScopeContext* mod_scope = &scope;
        while (mod_scope->parent &&
               (!mod_scope->scope_node || mod_scope->scope_node->object_type() != UhdmObjectType::ModuleInst)) {
            mod_scope = mod_scope->parent;
        }
        static constexpr const char* kGclkName = "__vf_gbl_clk";
        if (auto it = mod_scope->decls.find(kGclkName); it != mod_scope->decls.end())
            return it->second;

        UhdmNode* owner = mod_scope->scope_node;
        TypeInfo ti = resolve_data_type(nullptr, *mod_scope, owner, sm);
        UhdmNode* gclk = emit_signal_decl(*mod_scope, owner, kGclkName, ti, /*is_net=*/false, nullptr, false, sm);
        set_loc(gclk, loc_syn, sm);
        UhdmNode* attr = db_.create(UhdmObjectType::Attribute);
        attr->parent = gclk;
        set_loc(attr, loc_syn, sm);
        attr->set_string("VpiName", "gclk");
        gclk->add_list_ref("Attributes", attr);
        if (owner && owner->get_bool(UhdmVpi::VpiTopModule)) {
            int64_t next_idx = static_cast<int64_t>(owner->many(UhdmVpi::VpiPort).size());
            UhdmNode* port = create_port(owner, kGclkName, UhdmVpi::VpiInput, gclk, ti, next_idx, loc_syn, sm);
            UhdmNode* pattr = db_.create(UhdmObjectType::Attribute);
            pattr->parent = port;
            set_loc(pattr, loc_syn, sm);
            pattr->set_string("VpiName", "gclk");
            port->add_list_ref("Attributes", pattr);
        }
        return gclk;
    }

    UhdmNode* lower_event_expr(const EventExpressionSyntax* ev, ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        if (!ev) return nullptr;
        switch (ev->kind) {
            case SyntaxKind::ParenthesizedEventExpression:
                return lower_event_expr(static_cast<const ParenthesizedEventExpressionSyntax*>(ev)->expr, scope, parent, sm);
            case SyntaxKind::SignalEventExpression: {
                const auto* se = static_cast<const SignalEventExpressionSyntax*>(ev);
                if (se->expr && se->expr->kind == SyntaxKind::SystemName) {
                    const auto* sn = static_cast<const SystemNameSyntax*>(se->expr);
                    if (sn->systemIdentifier.value_text() == "$global_clock") {
                        UhdmNode* gclk = ensure_global_clock(scope, sn, sm);
                        UhdmNode* op = db_.create(UhdmObjectType::Operation);
                        op->parent = parent;
                        set_loc(op, se, sm);
                        op->set_int("VpiOpType", se->edge.kind == TokenKind::NegEdgeKeyword
                                    ? UhdmVpi::VpiNegedgeOp : UhdmVpi::VpiPosedgeOp);
                        UhdmNode* ref = make_ref_obj("__vf_gbl_clk", gclk, op);
                        set_loc(ref, sn, sm);
                        op->add_list_ref("Operands", ref);
                        return op;
                    }
                }
                if (se->edge.kind == TokenKind::PosEdgeKeyword || se->edge.kind == TokenKind::NegEdgeKeyword) {
                    UhdmNode* op = db_.create(UhdmObjectType::Operation);
                    op->parent = parent;
                    set_loc(op, se, sm);
                    op->set_int("VpiOpType", se->edge.kind == TokenKind::PosEdgeKeyword
                                ? UhdmVpi::VpiPosedgeOp : UhdmVpi::VpiNegedgeOp);
                    op->add_list_ref("Operands", lower_expr(se->expr, scope, op, sm));
                    // The iff guard rides as a second operand (edge ops otherwise have exactly one).
                    if (se->iffClause && se->iffClause->expr) op->add_list_ref("Operands", lower_expr(se->iffClause->expr, scope, op, sm));
                    return op;
                }
                if (se->edge.kind == TokenKind::EdgeKeyword) {
                    UhdmNode* or_op = db_.create(UhdmObjectType::Operation);
                    or_op->parent = parent;
                    set_loc(or_op, se, sm);
                    or_op->set_int("VpiOpType", UhdmVpi::VpiEventOrOp);
                    for (int ot : {UhdmVpi::VpiPosedgeOp, UhdmVpi::VpiNegedgeOp}) {
                        UhdmNode* sub_op = db_.create(UhdmObjectType::Operation);
                        sub_op->parent = or_op;
                        set_loc(sub_op, se, sm);
                        sub_op->set_int("VpiOpType", ot);
                        sub_op->add_list_ref("Operands", lower_expr(se->expr, scope, sub_op, sm));
                        or_op->add_list_ref("Operands", sub_op);
                    }
                    return or_op;
                }
                return lower_expr(se->expr, scope, parent, sm);
            }
            case SyntaxKind::BinaryEventExpression: {
                const auto* be = static_cast<const BinaryEventExpressionSyntax*>(ev);
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, be, sm);
                op->set_int("VpiOpType", UhdmVpi::VpiEventOrOp);
                if (auto* l = lower_event_expr(be->left, scope, op, sm)) op->add_list_ref("Operands", l);
                if (auto* r = lower_event_expr(be->right, scope, op, sm)) op->add_list_ref("Operands", r);
                return op;
            }
            default:
                return nullptr;
        }
    }

    // ------------------------------------------------------------------------
    // Expression Lowering
    // ------------------------------------------------------------------------

    UhdmNode* lower_expr(const ExpressionSyntax* expr, ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        if (!expr) return make_uint_const(0);
        switch (expr->kind) {
            case SyntaxKind::ParenthesizedExpression:
                return lower_expr(static_cast<const ParenthesizedExpressionSyntax*>(expr)->expression, scope, parent, sm);

            case SyntaxKind::IntegerLiteralExpression: {
                const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
                int64_t v = 0;
                if (auto iv = lit->literal.int_value()) {
                    if (auto u = iv->as_u64()) v = static_cast<int64_t>(*u);
                } else if (auto pv = parse_int_text(lit->literal.raw_text)) {
                    v = *pv;
                }
                UhdmNode* c = make_uint_const(v, 32, true);
                c->set_ref("Typespec", get_signed_const_ts());
                c->parent = parent;
                set_loc(c, lit, sm);
                return c;
            }
            case SyntaxKind::AssignmentExpression:
            case SyntaxKind::AddAssignmentExpression:
            case SyntaxKind::SubtractAssignmentExpression:
            case SyntaxKind::MultiplyAssignmentExpression:
            case SyntaxKind::DivideAssignmentExpression:
            case SyntaxKind::ModAssignmentExpression:
            case SyntaxKind::AndAssignmentExpression:
            case SyntaxKind::OrAssignmentExpression:
            case SyntaxKind::XorAssignmentExpression:
            case SyntaxKind::LogicalLeftShiftAssignmentExpression:
            case SyntaxKind::LogicalRightShiftAssignmentExpression:
            case SyntaxKind::ArithmeticLeftShiftAssignmentExpression:
            case SyntaxKind::ArithmeticRightShiftAssignmentExpression:
            case SyntaxKind::PostincrementExpression:
            case SyntaxKind::PostdecrementExpression:
            case SyntaxKind::UnaryPreincrementExpression:
            case SyntaxKind::UnaryPredecrementExpression: {
                // Assignment used as an expression: Operation(AssignmentOp | PostInc/PostDec) with operands {lhs, rhs}
                UhdmNode* asgn = lower_expr_as_stmt(expr, scope, parent, sm);
                if (!asgn || asgn->object_type() != UhdmObjectType::Assignment) return make_uint_const(0);
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, expr, sm);
                int64_t t = UhdmVpi::VpiAssignmentOp;
                if (expr->kind == SyntaxKind::PostincrementExpression) t = UhdmVpi::VpiPostIncOp;
                else if (expr->kind == SyntaxKind::PostdecrementExpression) t = UhdmVpi::VpiPostDecOp;
                op->set_int("VpiOpType", t);
                UhdmNode* l = asgn->get_field_ref("Lhs");
                UhdmNode* r = asgn->get_field_ref("Rhs");
                if (l) { l->parent = op; op->add_list_ref("Operands", l); }
                if (r) { r->parent = op; op->add_list_ref("Operands", r); }
                return op;
            }
            case SyntaxKind::TimeLiteralExpression: {
                const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
                int unit_exp = -9;
                for (const auto* tr : trees_) {
                    if (tr && tr->metadata().default_time_scale) {
                        const auto& b = tr->metadata().default_time_scale->base;
                        static constexpr int kExp[] = {0, -3, -6, -9, -12, -15};
                        unit_exp = kExp[static_cast<int>(b.unit)] +
                                   (b.magnitude == numeric::TimeScaleMagnitude::Ten ? 1
                                    : b.magnitude == numeric::TimeScaleMagnitude::Hundred ? 2 : 0);
                        break;
                    }
                }
                static constexpr int kLitExp[] = {0, -3, -6, -9, -12, -15};
                double val = lit->literal.real_value().value_or(0.0);
                if (lit->literal.value.kind == parsing::TokenValueKind::Time)
                    val *= std::pow(10.0, kLitExp[static_cast<int>(lit->literal.value.time.unit)] - unit_exp);
                int64_t v = static_cast<int64_t>(std::llround(val));
                UhdmNode* c = make_uint_const(v, 64, false);
                c->parent = parent;
                set_loc(c, lit, sm);
                return c;
            }
            case SyntaxKind::RealLiteralExpression: {
                const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
                UhdmNode* c = db_.create(UhdmObjectType::Constant);
                c->parent = parent;
                set_loc(c, lit, sm);
                c->set_int("VpiConstType", UhdmVpi::VpiRealConst);
                {
                    // parsed value, not the raw text: `1_00_0.0_1` / `1e3` (IEEE 1800 5.7.2 allows `_` separators)
                    char rb[64];
                    std::snprintf(rb, sizeof rb, "%.17g", lit->literal.real_value().value_or(0.0));
                    c->set_string("VpiValue", std::string("REAL:") + rb);
                }
                c->set_string("VpiDecompile", std::string(lit->literal.raw_text));
                return c;
            }
            case SyntaxKind::UnbasedUnsizedLiteralExpression: {
                const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
                UhdmNode* c = db_.create(UhdmObjectType::Constant);
                c->parent = parent;
                set_loc(c, lit, sm);
                c->set_int("VpiSize", -1);
                c->set_int("VpiConstType", UhdmVpi::VpiBinaryConst);
                char bit = lit->literal.raw_text.size() >= 2 ? static_cast<char>(std::tolower(static_cast<unsigned char>(lit->literal.raw_text[1]))) : '0';
                c->set_string("VpiValue", std::string("BIN:") + bit);
                c->set_string("VpiDecompile", std::string(lit->literal.raw_text));
                return c;
            }
            case SyntaxKind::StringLiteralExpression: {
                const auto* lit = static_cast<const LiteralExpressionSyntax*>(expr);
                UhdmNode* c = db_.create(UhdmObjectType::Constant);
                c->parent = parent;
                set_loc(c, lit, sm);
                c->set_int("VpiConstType", UhdmVpi::VpiStringConst);
                c->set_string("VpiValue", "STRING:" + std::string(lit->literal.value_text()));
                c->set_string("VpiDecompile", std::string(lit->literal.raw_text));
                return c;
            }
            case SyntaxKind::IntegerVectorExpression: {
                const auto* vec = static_cast<const IntegerVectorExpressionSyntax*>(expr);
                return lower_vector_literal(vec, parent, sm);
            }
            case SyntaxKind::IdentifierName: {
                const auto* id = static_cast<const IdentifierNameSyntax*>(expr);
                std::string name(id->identifier.value_text());
                if (auto pop = lookup_let_arg_pop(name)) {
                    ++let_depth_;
                    UhdmNode* out = lower_expr(static_cast<const ExpressionSyntax*>(pop->first), scope, parent, sm);
                    --let_depth_;
                    restore_let_arg_frames(std::move(pop->second));
                    return out;
                }
                UhdmNode* actual = scope.lookup_decl(name);
                if (actual) {
                    UhdmNode* r = make_ref_obj(name, actual, parent);
                    set_loc(r, id, sm);
                    return r;
                }
                if (const auto* ld = lookup_let_decl(name); ld && let_depth_ < 16) {
                    ++let_depth_;
                    UhdmNode* out = lower_expr(ld->expr, scope, parent, sm);
                    --let_depth_;
                    return out;
                }
                if (const auto* ec = scope.lookup_enum(name)) {
                    int64_t ew = ec->width > 0 ? ec->width : 32;
                    UhdmNode* c = (ew != 32 || !ec->is_signed)
                        ? make_bits_const(ConstBits::from_i64(ec->value, static_cast<uint32_t>(ew), ec->is_signed))
                        : make_uint_const(ec->value, 32, true);
                    if (ew == 32 && ec->is_signed) c->set_ref("Typespec", get_signed_const_ts());
                    c->parent = parent;
                    set_loc(c, id, sm);
                    return c;
                }
                if (auto wb = scope.lookup_wide_param(name)) {
                    UhdmNode* c = (wb->width != 32 || !wb->is_signed)
                        ? make_bits_const(*wb)
                        : make_uint_const(wb->to_i64(), 32, true);
                    if (wb->width == 32 && wb->is_signed) c->set_ref("Typespec", get_signed_const_ts());
                    c->parent = parent;
                    set_loc(c, id, sm);
                    return c;
                }
                if (auto pv = scope.lookup_param(name)) {
                    UhdmNode* c = make_uint_const(*pv, 32, true);
                    c->set_ref("Typespec", get_signed_const_ts());
                    c->parent = parent;
                    set_loc(c, id, sm);
                    return c;
                }
                if (auto sv = scope.lookup_string_param(name)) {
                    UhdmNode* c = db_.create(UhdmObjectType::Constant);
                    c->parent = parent;
                    set_loc(c, id, sm);
                    c->set_int("VpiConstType", UhdmVpi::VpiStringConst);
                    c->set_string("VpiValue", "STRING:" + *sv);
                    c->set_string("VpiDecompile", *sv);
                    c->set_int("VpiSize", static_cast<int64_t>(sv->size() * 8));
                    return c;
                }
                UhdmNode* r = make_ref_obj(name, actual, parent);
                set_loc(r, id, sm);
                return r;
            }
            case SyntaxKind::IdentifierSelectName: {
                const auto* isn = static_cast<const IdentifierSelectNameSyntax*>(expr);
                return lower_ident_select_name(isn, scope, parent, sm);
            }
            case SyntaxKind::ScopedName: {
                const auto* sc = static_cast<const ScopedNameSyntax*>(expr);
                if (sc->separator.kind == TokenKind::Dot)
                    return lower_dot_scoped_name(sc, scope, parent, sm);
                if (auto wb = eval_const_bits(expr, scope, nullptr, 0)) {
                    UhdmNode* c = (wb->width != 32 || !wb->is_signed)
                        ? make_bits_const(*wb)
                        : make_uint_const(wb->to_i64(), 32, true);
                    if (wb->width == 32 && wb->is_signed) c->set_ref("Typespec", get_signed_const_ts());
                    c->parent = parent;
                    set_loc(c, expr, sm);
                    return c;
                }
                if (sc->left && sc->left->kind == SyntaxKind::IdentifierName &&
                    sc->right && sc->right->kind == SyntaxKind::IdentifierSelectName) {
                    std::string pn(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                    const auto* isn = static_cast<const IdentifierSelectNameSyntax*>(sc->right);
                    std::string snm(isn->identifier.value_text());
                    ensure_package_elaborated(pn);
                    std::vector<const ElementSelectSyntax*> sels;
                    for (const auto* sel : isn->selectors) sels.push_back(sel);
                    if (auto wit = pkg_wide_params_.find(pn); wit != pkg_wide_params_.end()) {
                        if (auto wv = wit->second.find(snm); wv != wit->second.end()) {
                            if (auto pit = pkg_param_packed_dims_.find(pn); pit != pkg_param_packed_dims_.end()) {
                                if (auto pd = pit->second.find(snm); pd != pit->second.end()) {
                                    auto dims_copy = pd->second;
                                    if (UhdmNode* mux = build_packed_param_mux(wv->second, dims_copy, sels, expr, scope, parent, sm))
                                        return mux;
                                }
                            }
                        }
                    }
                    if (auto cit = pkg_const_arrays_.find(pn); cit != pkg_const_arrays_.end()) {
                        if (auto ca = cit->second.find(snm); ca != cit->second.end()) {
                            auto carr_copy = ca->second;
                            if (UhdmNode* lut = lower_const_array_select(carr_copy, sels, expr, scope, parent, sm))
                                return lut;
                        }
                    }
                }
                if (auto v = eval_const(expr, scope)) {
                    UhdmNode* c = make_uint_const(*v, 32, true);
                    c->set_ref("Typespec", get_signed_const_ts());
                    c->parent = parent;
                    set_loc(c, expr, sm);
                    return c;
                }
                if (sc->left && sc->left->kind == SyntaxKind::IdentifierName && sc->right && sc->right->kind == SyntaxKind::IdentifierName) {
                    std::string pn2(static_cast<const IdentifierNameSyntax*>(sc->left)->identifier.value_text());
                    std::string vn2(static_cast<const IdentifierNameSyntax*>(sc->right)->identifier.value_text());
                    ensure_package_elaborated(pn2);
                    if (auto pv = pkg_vars_.find(pn2); pv != pkg_vars_.end())
                        if (auto vv = pv->second.find(vn2); vv != pv->second.end()) {
                            UhdmNode* r = make_ref_obj(pn2 + "::" + vn2, vv->second, parent);
                            set_loc(r, expr, sm);
                            return r;
                        }
                }
                // Bind the property itself so a following dotted suffix
                // starts with a typed handle, even for an inherited field.
                UhdmNode* property = nullptr;
                if (sc->left && sc->right && sc->right->kind == SyntaxKind::IdentifierName) {
                    const auto member = extract_name_text(sc->right);
                    std::unordered_set<UhdmNode*> seen;
                    for (auto* cd = static_owner(sc->left, scope); cd && seen.insert(cd).second;) {
                        for (auto* v : cd->get_field_list("Variables"))
                            if (v && v->name() == member) { property = v; break; }
                        if (property) break;
                        auto* ext = cd->get_field_ref("Extends");
                        auto* ts = ext ? ext->get_field_ref("Class_typespec") : nullptr;
                        if (ts && ts->object_type() == UhdmObjectType::RefTypespec) ts = ts->get_field_ref("Actual_typespec");
                        cd = ts ? ts->get_field_ref("Class_defn") : nullptr;
                    }
                    if (property && property->get_field_bool("VpiAutomatic"))
                        add_error("VFE_STATIC_TYPE " + property->file + ":" + std::to_string(property->line_no) +
                                  " instance property requires an object");
                }
                UhdmNode* r = make_ref_obj(extract_name_text(static_cast<const NameSyntax*>(expr)), property, parent);
                set_loc(r, expr, sm);
                return r;
            }
            case SyntaxKind::ElementSelectExpression: {
                const auto* ese = static_cast<const ElementSelectExpressionSyntax*>(expr);
                return lower_element_select(ese, scope, parent, sm);
            }
            case SyntaxKind::NullLiteralExpression: {
                UhdmNode* c = make_uint_const(0, 64, false);
                c->parent = parent;
                set_loc(c, expr, sm);
                c->set_string("VpiDecompile", "null");
                return c;
            }
            case SyntaxKind::ThisHandle: {
                UhdmNode* r = make_ref_obj("this", nullptr, parent);
                set_loc(r, expr, sm);
                return r;
            }
            case SyntaxKind::SuperHandle: {
                UhdmNode* r = make_ref_obj("super", nullptr, parent);
                set_loc(r, expr, sm);
                return r;
            }
            case SyntaxKind::EmptyQueueExpression: {
                UhdmNode* call = db_.create(UhdmObjectType::FuncCall);
                call->parent = parent;
                set_loc(call, expr, sm);
                call->set_string("VpiName", "__empty_queue__");
                return call;
            }
            case SyntaxKind::NewClassExpression: {
                const auto* nc = static_cast<const NewClassExpressionSyntax*>(expr);
                UhdmNode* call = nullptr;
                if (nc->scopedNew && nc->scopedNew->kind == SyntaxKind::ScopedName) {
                    const auto* sc = static_cast<const ScopedNameSyntax*>(nc->scopedNew);
                    call = db_.create(UhdmObjectType::MethodFuncCall);
                    call->parent = parent;
                    set_loc(call, nc, sm);
                    call->set_string("VpiName", "new");
                    if (sc->left) call->set_ref("Prefix", lower_expr(sc->left, scope, call, sm));
                } else {
                    call = db_.create(UhdmObjectType::FuncCall);
                    call->parent = parent;
                    set_loc(call, nc, sm);
                    call->set_string("VpiName", "new");
                }
                if (nc->argList) {
                    for (const auto* a : nc->argList->parameters) {
                        const ExpressionSyntax* e = nullptr;
                        if (a->kind == SyntaxKind::OrderedArgument)
                            e = unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr);
                        // The positional UHDM list loses named bindings and empty slots.
                        // Reject instead of shifting later values into earlier formals.
                        if (!e) {
                            add_error("VFE_UNSUPPORTED_CTOR_ARGUMENT " + call->file + ":" +
                                      std::to_string(call->line_no) + ":" + std::to_string(call->column_no) +
                                      " use positional constructor arguments without holes");
                            break;
                        }
                        call->add_list_ref("Tf_call_args", lower_expr(e, scope, call, sm));
                    }
                }
                return call;
            }
            case SyntaxKind::CopyClassExpression: {
                const auto* cc = static_cast<const CopyClassExpressionSyntax*>(expr);
                UhdmNode* call = db_.create(UhdmObjectType::FuncCall);
                call->parent = parent;
                set_loc(call, cc, sm);
                call->set_string("VpiName", "__copy_new__");
                if (cc->expr) call->add_list_ref("Tf_call_args", lower_expr(cc->expr, scope, call, sm));
                return call;
            }
            case SyntaxKind::NewArrayExpression: {
                const auto* na = static_cast<const NewArrayExpressionSyntax*>(expr);
                UhdmNode* call = db_.create(UhdmObjectType::FuncCall);
                call->parent = parent;
                set_loc(call, na, sm);
                call->set_string("VpiName", "__new_array__");
                if (na->sizeExpr) call->add_list_ref("Tf_call_args", lower_expr(na->sizeExpr, scope, call, sm));
                if (na->initializer && na->initializer->expression)
                    call->add_list_ref("Tf_call_args", lower_expr(na->initializer->expression, scope, call, sm));
                return call;
            }
            case SyntaxKind::MemberAccessExpression: {
                const auto* mae = static_cast<const MemberAccessExpressionSyntax*>(expr);
                if (mae->left && mae->left->kind == SyntaxKind::IdentifierName && mae->name.value_text() == "index") {
                    const std::string itn(static_cast<const IdentifierNameSyntax*>(mae->left)->identifier.value_text());
                    if (auto wit = with_index_vars_.find(itn); wit != with_index_vars_.end())
                        return make_ref_obj(itn + ".index", wit->second, parent);
                }
                return lower_member_access(mae, scope, parent, sm);
            }
            case SyntaxKind::ConcatenationExpression: {
                const auto* ce = static_cast<const ConcatenationExpressionSyntax*>(expr);
                if (pat_uarr_target_) {
                    // Unpacked-array concatenation (IEEE 1800 10.10): each item is one element (or a sub-array),
                    // so nested `{..}` items stay separate operands instead of merging into one bit vector.
                    pat_uarr_target_ = false;
                    UhdmNode* op = db_.create(UhdmObjectType::Operation);
                    op->parent = parent;
                    set_loc(op, ce, sm);
                    op->set_int("VpiOpType", UhdmVpi::VpiConcatOp);
                    for (const auto* e : ce->expressions)
                        if (e && !is_zero_width_expr(e, scope)) op->add_list_ref("Operands", lower_expr(e, scope, op, sm));
                    pat_uarr_target_ = true;
                    // A single element still constructs an unpacked sequence.
                    // Keep the operation for splicing and preserve parent links.
                    return op;
                }
                return lower_concat_list(ce->expressions, ce, scope, parent, sm);
            }
            case SyntaxKind::MultipleConcatenationExpression: {
                const auto* mce = static_cast<const MultipleConcatenationExpressionSyntax*>(expr);
                auto rep_const = eval_const(mce->expression, scope);
                if (rep_const && *rep_const <= 0) {
                    UhdmNode* z = make_uint_const(0, 0, false);
                    z->parent = parent;
                    set_loc(z, mce, sm);
                    return z;
                }
                if (!mce->concatenation || is_empty_concat(mce->concatenation, scope)) {
                    UhdmNode* z = make_uint_const(0, 0, false);
                    z->parent = parent;
                    set_loc(z, mce, sm);
                    return z;
                }
                if (rep_const && *rep_const == 1) {
                    return lower_concat_list(mce->concatenation->expressions, mce->concatenation, scope, parent, sm);
                }
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, mce, sm);
                op->set_int("VpiOpType", UhdmVpi::VpiMultiConcatOp);
                UhdmNode* cnt = rep_const ? make_uint_const(*rep_const) : lower_expr(mce->expression, scope, op, sm);
                cnt->parent = op;
                op->add_list_ref("Operands", cnt);
                UhdmNode* body = lower_concat_list(mce->concatenation->expressions, mce->concatenation, scope, op, sm);
                op->add_list_ref("Operands", body);
                return op;
            }
            case SyntaxKind::ConditionalExpression: {
                const auto* ce = static_cast<const ConditionalExpressionSyntax*>(expr);
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, ce, sm);
                op->set_int("VpiOpType", UhdmVpi::VpiConditionOp);
                if (auto* c0 = ce->predicate ? ce->predicate->conditions.first_node() : nullptr)
                    op->add_list_ref("Operands", lower_expr(c0->expr, scope, op, sm));
                op->add_list_ref("Operands", lower_expr(ce->left, scope, op, sm));
                op->add_list_ref("Operands", lower_expr(ce->right, scope, op, sm));
                return op;
            }
            case SyntaxKind::SystemName: {
                const auto* sn = static_cast<const SystemNameSyntax*>(expr);
                if (sn->systemIdentifier.value_text() == "$inferred_disable") {
                    if (const auto* de = scope.lookup_default_disable_expr()) return lower_expr(de, scope, parent, sm);
                    return make_sva_int_const(0, 1, parent);
                }
                UhdmNode* call = db_.create(UhdmObjectType::SysFuncCall);
                call->parent = parent;
                set_loc(call, sn, sm);
                call->set_string("VpiName", std::string(sn->systemIdentifier.value_text()));
                return call;
            }
            case SyntaxKind::InvocationExpression: {
                const auto* inv = static_cast<const InvocationExpressionSyntax*>(expr);
                if (auto* draw=lower_scope_draw(inv,nullptr,scope,parent,sm,false)) return draw;
                if (inv->left && inv->left->kind == SyntaxKind::IdentifierName) {
                    std::string lname(static_cast<const IdentifierNameSyntax*>(inv->left)->identifier.value_text());
                    if (const auto* ld = lookup_let_decl(lname); ld && let_depth_ < 16) {
                        push_assertion_args(ld->portList, inv->arguments);
                        ++let_depth_;
                        UhdmNode* out = lower_expr(ld->expr, scope, parent, sm);
                        --let_depth_;
                        pop_assertion_args();
                        return out;
                    }
                }
                if (inv->left && inv->left->kind == SyntaxKind::MemberAccessExpression) {
                    auto* member = static_cast<const MemberAccessExpressionSyntax*>(inv->left);
                    if (auto* bound = lower_interface_call(member, inv->arguments, false, scope, parent, sm)) return bound;
                }
                if (auto bv = try_fold_const_call(inv, scope, nullptr, 0)) {
                    UhdmNode* c = make_bits_const(*bv);
                    c->parent = parent;
                    set_loc(c, inv, sm);
                    return c;
                }
                if (auto wb = eval_const_bits(expr, scope, nullptr, 0)) {
                    UhdmNode* c = make_bits_const(*wb);
                    c->parent = parent;
                    set_loc(c, inv, sm);
                    return c;
                }
                if (auto cv = eval_const(expr, scope)) {
                    UhdmNode* c = make_uint_const(*cv, 32, *cv < 0);
                    c->parent = parent;
                    set_loc(c, inv, sm);
                    return c;
                }
                if (inv->left && inv->left->kind == SyntaxKind::MemberAccessExpression) {
                    const auto* mae = static_cast<const MemberAccessExpressionSyntax*>(inv->left);
                    std::string mname(mae->name.value_text());
                    UhdmNode* call = db_.create(UhdmObjectType::MethodFuncCall);
                    call->parent = parent;
                    set_loc(call, inv, sm);
                    call->set_string("VpiName", mname);
                    call->set_ref("Prefix", lower_expr(mae->left, scope, call, sm));
                    if (inv->arguments) {
                        for (const auto* a : inv->arguments->parameters) {
                            const ExpressionSyntax* e = nullptr;
                            if (a->kind == SyntaxKind::OrderedArgument)
                                e = unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr);
                            else if (a->kind == SyntaxKind::NamedArgument)
                                e = unwrap_prop_expr(static_cast<const NamedArgumentSyntax*>(a)->expr);
                            if (e) {
                                auto rank = (mname=="push_front" || mname=="push_back")
                                    ? nested_rank(call->get_field_ref("Prefix"),scope) : 0;
                                call->add_list_ref("Tf_call_args", rank>1
                                    ? lower_sequence_pattern(e,rank-1,scope,call,sm)
                                    : lower_expr(e,scope,call,sm));
                            }
                        }
                    }
                    return call;
                }
                std::string fn;
                UhdmNode* pkg_target_fn = nullptr;
                if (inv->left && inv->left->kind == SyntaxKind::SystemName)
                    fn = std::string(static_cast<const SystemNameSyntax*>(inv->left)->systemIdentifier.value_text());
                else if (inv->left && inv->left->kind == SyntaxKind::IdentifierName)
                    fn = std::string(static_cast<const IdentifierNameSyntax*>(inv->left)->identifier.value_text());
                else if (inv->left && inv->left->kind == SyntaxKind::ScopedName) {
                    const auto* sc = static_cast<const ScopedNameSyntax*>(inv->left);
                    std::string pn = sc->left ? extract_name_text(sc->left) : "";
                    fn = sc->right ? extract_name_text(sc->right) : "";
                    if (!pn.empty() && !fn.empty()) {
                        ensure_package_elaborated(pn);
                        if (auto pit = pkg_functions_.find(pn); pit != pkg_functions_.end()) {
                            if (auto fit = pit->second.find(fn); fit != pit->second.end())
                                pkg_target_fn = fit->second;
                        }
                        if (!pkg_target_fn) {
                            if (auto* cd = static_owner(sc->left, scope)) {
                                for (UhdmNode* tf : cd->get_field_list("Task_funcs")) {
                                    if (tf && tf->name() == fn) { pkg_target_fn = tf; break; }
                                }
                            }
                            if (!pkg_target_fn) fn = pn + "::" + fn;
                        }
                    }
                }
                bool is_sys = !fn.empty() && fn[0] == '$';
                if (fn == "$inferred_disable") {
                    if (const auto* de = scope.lookup_default_disable_expr()) return lower_expr(de, scope, parent, sm);
                    return make_sva_int_const(0, 1, parent);
                }
                UhdmNode* call = db_.create(is_sys ? UhdmObjectType::SysFuncCall : UhdmObjectType::FuncCall);
                call->parent = parent;
                set_loc(call, inv, sm);
                call->set_string("VpiName", fn);
                if (!is_sys) {
                    if (pkg_target_fn)
                        call->set_ref("Function", pkg_target_fn);
                    else if (auto* target_fn = scope.lookup_function(fn))
                        call->set_ref("Function", target_fn);
                }
                bool reordered = false;
                if (inv->arguments && !is_sys && !pkg_target_fn) {
                    bool special = false;
                    for (const auto* a : inv->arguments->parameters)
                        if (a->kind == SyntaxKind::NamedArgument || a->kind == SyntaxKind::EmptyArgument) special = true;
                    const FunctionDeclarationSyntax* fd = special ? scope.lookup_func_decl(fn) : nullptr;
                    if (fd && fd->prototype && fd->prototype->portList) {
                        std::vector<const FunctionPortSyntax*> ports;
                        for (const auto* p : fd->prototype->portList->ports)
                            if (p && p->kind == SyntaxKind::FunctionPort)
                                ports.push_back(static_cast<const FunctionPortSyntax*>(p));
                        std::vector<const ExpressionSyntax*> supplied(ports.size(), nullptr);
                        std::vector<bool> given(ports.size(), false);
                        size_t pos = 0;
                        bool ok = true;
                        for (const auto* a : inv->arguments->parameters) {
                            if (a->kind == SyntaxKind::NamedArgument) {
                                const auto* na = static_cast<const NamedArgumentSyntax*>(a);
                                std::string nm(na->name.value_text());
                                size_t idx = ports.size();
                                for (size_t i = 0; i < ports.size(); i++)
                                    if (ports[i]->declarator && std::string(ports[i]->declarator->name.value_text()) == nm) idx = i;
                                if (idx == ports.size()) { ok = false; break; }
                                given[idx] = true;
                                supplied[idx] = static_cast<const ExpressionSyntax*>(unwrap_prop_expr(na->expr));
                            } else {
                                if (pos >= ports.size()) { ok = false; break; }
                                if (a->kind == SyntaxKind::OrderedArgument) {
                                    given[pos] = true;
                                    supplied[pos] = static_cast<const ExpressionSyntax*>(
                                        unwrap_prop_expr(static_cast<const OrderedArgumentSyntax*>(a)->expr));
                                }
                                pos++;
                            }
                        }
                        // last port needed
                        size_t last = 0;
                        for (size_t i = 0; i < ports.size(); i++)
                            if (given[i] || (ports[i]->declarator && ports[i]->declarator->initializer)) last = i + 1;
                        for (size_t i = 0; ok && i < last; i++) {
                            const ExpressionSyntax* e = supplied[i];
                            if (!e && ports[i]->declarator && ports[i]->declarator->initializer)
                                e = ports[i]->declarator->initializer->expr;
                            if (!e) { ok = false; break; }
                            call->add_list_ref("Tf_call_args", lower_expr(e, scope, call, sm));
                        }
                        if (ok) reordered = true;
                    }
                }
                if (inv->arguments && !reordered) {
                    for (const auto* a : inv->arguments->parameters) {
                        if (a->kind == SyntaxKind::OrderedArgument) {
                            const auto* oa = static_cast<const OrderedArgumentSyntax*>(a);
                            if (const auto* e = unwrap_prop_expr(oa->expr))
                                call->add_list_ref("Tf_call_args", lower_expr(e, scope, call, sm));
                        } else if (a->kind == SyntaxKind::NamedArgument) {
                            const auto* na = static_cast<const NamedArgumentSyntax*>(a);
                            if (const auto* e = unwrap_prop_expr(na->expr))
                                call->add_list_ref("Tf_call_args", lower_expr(e, scope, call, sm));
                        }
                    }
                }
                return call;
            }
            case SyntaxKind::CastExpression: {
                const auto* ce = static_cast<const CastExpressionSyntax*>(expr);
                if (auto wb = eval_const_bits(expr, scope, nullptr, 0)) {
                    UhdmNode* c = make_bits_const(*wb);
                    c->parent = parent;
                    set_loc(c, expr, sm);
                    return c;
                }
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, expr, sm);
                op->set_int("VpiOpType", UhdmVpi::VpiCastOp);
                op->add_list_ref("Operands", lower_expr(ce->right ? ce->right->expression : nullptr, scope, op, sm));
                if (auto w = eval_const(ce->left, scope); w && *w > 0) {
                    op->set_int("VpiSize", *w);
                } else if (auto ti = try_resolve_type_expr(ce->left, scope, op, sm)) {
                    if (ti->width > 0) op->set_int("VpiSize", ti->width);
                    if (ti->typespec) op->set_ref("Typespec", ti->typespec);
                }
                return op;
            }
            case SyntaxKind::SignedCastExpression: {
                const auto* sce = static_cast<const SignedCastExpressionSyntax*>(expr);
                if (auto wb = eval_const_bits(expr, scope, nullptr, 0)) {
                    UhdmNode* c = make_bits_const(*wb);
                    c->parent = parent;
                    set_loc(c, expr, sm);
                    return c;
                }
                bool is_signed = (sce->signing.kind == TokenKind::SignedKeyword);
                UhdmNode* ts = is_signed ? get_signed_const_ts() : get_unsigned_const_ts();
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, expr, sm);
                op->set_int("VpiOpType", UhdmVpi::VpiCastOp);
                op->set_int("VpiSize", -1);
                op->set_ref("Typespec", ts);
                op->add_list_ref("Operands", lower_expr(sce->inner ? sce->inner->expression : nullptr, scope, op, sm));
                return op;
            }
            case SyntaxKind::InsideExpression: {
                const auto* ie = static_cast<const InsideExpressionSyntax*>(expr);
                UhdmNode* acc = nullptr;
                if (ie->ranges) {
                    for (const auto* item : ie->ranges->valueRanges) {
                        UhdmNode* term = nullptr;
                        if (item->kind == SyntaxKind::ValueRangeExpression) {
                            const auto* vre = static_cast<const ValueRangeExpressionSyntax*>(item);
                            UhdmNode* ge = db_.create(UhdmObjectType::Operation);
                            ge->set_int("VpiOpType", UhdmVpi::VpiGeOp);
                            ge->add_list_ref("Operands", lower_expr(ie->expr, scope, ge, sm));
                            ge->add_list_ref("Operands", lower_expr(vre->left, scope, ge, sm));
                            UhdmNode* le = db_.create(UhdmObjectType::Operation);
                            le->set_int("VpiOpType", UhdmVpi::VpiLeOp);
                            le->add_list_ref("Operands", lower_expr(ie->expr, scope, le, sm));
                            le->add_list_ref("Operands", lower_expr(vre->right, scope, le, sm));
                            term = db_.create(UhdmObjectType::Operation);
                            term->set_int("VpiOpType", UhdmVpi::VpiLogAndOp);
                            ge->parent = term;
                            le->parent = term;
                            term->add_list_ref("Operands", ge);
                            term->add_list_ref("Operands", le);
                        } else if (item->kind==SyntaxKind::IdentifierName &&
                                   is_sequence_set(static_cast<const IdentifierNameSyntax*>(item),scope)) {
                            // A whole sequence in a value list denotes its elements.
                            // Distinguish it from wildcard scalar equality in UHDM.
                            term=db_.create(UhdmObjectType::Operation);
                            term->set_int("VpiOpType",UhdmVpi::VpiInsideOp);
                            set_loc(term,item,sm);
                            term->add_list_ref("Operands",lower_expr(ie->expr,scope,term,sm));
                            term->add_list_ref("Operands",lower_expr(item,scope,term,sm));
                        } else {
                            term = db_.create(UhdmObjectType::Operation);
                            term->set_int("VpiOpType", UhdmVpi::VpiWildEqOp);
                            term->add_list_ref("Operands", lower_expr(ie->expr, scope, term, sm));
                            term->add_list_ref("Operands", lower_expr(item, scope, term, sm));
                        }
                        if (!acc) {
                            acc = term;
                        } else {
                            UhdmNode* or_op = db_.create(UhdmObjectType::Operation);
                            or_op->set_int("VpiOpType", UhdmVpi::VpiLogOrOp);
                            acc->parent = or_op;
                            term->parent = or_op;
                            or_op->add_list_ref("Operands", acc);
                            or_op->add_list_ref("Operands", term);
                            acc = or_op;
                        }
                    }
                }
                if (!acc) acc = make_uint_const(0, 1, false);
                acc->parent = parent;
                set_loc(acc, ie, sm);
                return acc;
            }
            case SyntaxKind::AssignmentPatternExpression: {
                const auto* ape = static_cast<const AssignmentPatternExpressionSyntax*>(expr);
                if (!ape->pattern) return make_uint_const(0);
                if (ape->pattern->kind == SyntaxKind::SimpleAssignmentPattern) {
                    const auto* sp = static_cast<const SimpleAssignmentPatternSyntax*>(ape->pattern);
                    const bool sequence_decl = parent && parent->object_type() == UhdmObjectType::ArrayVar &&
                        (parent->get_field_int("VpiArrayType") == UhdmVpi::VpiQueueArray ||
                         parent->get_field_int("VpiArrayType") == UhdmVpi::VpiDynamicArray);
                    if ((pat_assoc_target_ || sequence_decl) && sp->items.empty()) {
                        // An empty container pattern has no elements, not one zero.
                        UhdmNode* eop = db_.create(UhdmObjectType::Operation);
                        eop->parent = parent;
                        set_loc(eop, ape, sm);
                        eop->set_int("VpiOpType", UhdmVpi::VpiAssignmentPatternOp);
                        return eop;
                    }
                    // Outer pattern of an unpacked array of structs: each item is an element pattern whose target is the
                    // struct itself; a struct target's own items are scalars (no target).
                    UhdmNode* const saved_pts = pat_target_ts_;
                    const bool saved_uarr = pat_uarr_target_;
                    UhdmNode* const elem_sts = unwrap_to_struct_typespec(pat_target_ts_);
                    // Array target -> items are elements (target = element struct); struct target -> items are scalars.
                    pat_target_ts_ = saved_uarr ? elem_sts : nullptr;
                    pat_uarr_target_ = false;
                    UhdmNode* lst_node = lower_concat_list(sp->items, ape, scope, parent, sm);
                    pat_target_ts_ = saved_pts;
                    pat_uarr_target_ = saved_uarr;
                    return lst_node;
                }
                if (ape->pattern->kind == SyntaxKind::ReplicatedAssignmentPattern) {
                    const auto* rp = static_cast<const ReplicatedAssignmentPatternSyntax*>(ape->pattern);
                    auto cnt_v = eval_const(rp->countExpr, scope);
                    if (cnt_v && *cnt_v <= 0) {
                        UhdmNode* z = make_uint_const(0, 0, false);
                        z->parent = parent;
                        set_loc(z, ape, sm);
                        return z;
                    }
                    if (cnt_v && *cnt_v == 1)
                        return lower_concat_list(rp->items, ape, scope, parent, sm);
                    UhdmNode* op = db_.create(UhdmObjectType::Operation);
                    op->parent = parent;
                    set_loc(op, ape, sm);
                    op->set_int("VpiOpType", UhdmVpi::VpiMultiConcatOp);
                    UhdmNode* cnt = cnt_v ? make_uint_const(*cnt_v) : lower_expr(rp->countExpr, scope, op, sm);
                    cnt->parent = op;
                    op->add_list_ref("Operands", cnt);
                    // Keep packed replication distinct when the consumer
                    // resolves the destination as a sequence.
                    if (cnt_v && rp->items.size()==1) {
                        auto* tag = db_.create(UhdmObjectType::Attribute);
                        tag->parent = op;
                        tag->set_string("VpiName", "vfe.pattern.repeat_one");
                        op->add_list_ref("Attributes", tag);
                    }
                    op->add_list_ref("Operands", lower_concat_list(rp->items, ape, scope, op, sm));
                    return op;
                }
                if (ape->pattern->kind == SyntaxKind::StructuredAssignmentPattern) {
                    const auto* stp = static_cast<const StructuredAssignmentPatternSyntax*>(ape->pattern);
                    if (pat_assoc_target_) {
                        // '{key: value, ...} on an associative array: Operation(AssignmentPatternOp) with operands key0,val0,key1,val1,...
                        // Keep explicit pairs in order. A trailing tagged_pattern
                        // holds the missing-key expression, never a map entry.
                        UhdmNode* aop = db_.create(UhdmObjectType::Operation);
                        aop->parent = parent;
                        set_loc(aop, ape, sm);
                        aop->set_int("VpiOpType", UhdmVpi::VpiAssignmentPatternOp);
                        pat_assoc_target_ = false;
                        UhdmNode* fallback = nullptr;
                        for (const auto* item : stp->items) {
                            if (!item || !item->expr || !item->key) continue;
                            if (item->key->kind == SyntaxKind::DefaultPatternKeyExpression) {
                                if (fallback) {
                                    add_error("VFE_DUPLICATE_DEFAULT " + aop->file + ":" +
                                              std::to_string(aop->line_no) + " duplicate associative default");
                                    continue;
                                }
                                fallback = db_.create(UhdmObjectType::TaggedPattern);
                                fallback->parent = aop;
                                set_loc(fallback, item->key, sm);
                                fallback->set_string("VpiName", "default");
                                fallback->set_ref("Pattern", lower_expr(item->expr, scope, fallback, sm));
                                continue;
                            }
                            aop->add_list_ref("Operands", lower_expr(item->key, scope, aop, sm));
                            aop->add_list_ref("Operands", lower_expr(item->expr, scope, aop, sm));
                        }
                        if (fallback) aop->add_list_ref("Operands", fallback);
                        return aop;
                    }
                    const ExpressionSyntax* default_expr = nullptr;
                    std::vector<std::pair<std::string, const ExpressionSyntax*>> named;
                    for (const auto* item : stp->items) {
                        if (!item || !item->expr) continue;
                        if (item->key && item->key->kind == SyntaxKind::IdentifierName) {
                            std::string k(static_cast<const IdentifierNameSyntax*>(item->key)->identifier.value_text());
                            named.emplace_back(std::move(k), item->expr);
                        } else {
                            default_expr = item->expr;
                        }
                    }
                    // `'{default: v}` on a struct target (incl. an element of an array-of-struct pattern) fills every
                    // member below; only a scalar/unknown target collapses to the bare value.
                    if (named.empty() && default_expr && !ape->type && !unwrap_to_struct_typespec(pat_target_ts_))
                        return lower_expr(default_expr, scope, parent, sm);
                    // Reorder named fields to match explicit struct type if provided
                    std::vector<const ExpressionSyntax*> ordered;
                    std::vector<int64_t> ordered_w;  // member widths, parallel to 'ordered' (0 = unknown)
                    UhdmNode* pat_ts = nullptr;
                    if (ape->type) pat_ts = resolve_data_type(ape->type, scope, parent, sm).typespec;
                    else pat_ts = unwrap_to_struct_typespec(pat_target_ts_);
                    if (ape->type || pat_ts) {
                        TypeInfo ti; ti.typespec = pat_ts;
                        if (ti.typespec && ti.typespec->object_type() == UhdmObjectType::StructTypespec) {
                            for (auto* mem : ti.typespec->get_field_list("Members")) {
                                const ExpressionSyntax* chosen = default_expr;
                                for (const auto& [k, e] : named) {
                                    if (k == mem->name()) { chosen = e; break; }
                                }
                                if (chosen) {
                                    ordered.push_back(chosen);
                                    ordered_w.push_back(typespec_width(unwrap_ref_typespec(mem->get_field_ref("Typespec"))));
                                }
                            }
                        }
                    }
                    if (ordered.empty()) {
                        for (const auto& [_, e] : named) ordered.push_back(e);
                    }
                    if (ordered.size() == 1) return lower_expr(ordered[0], scope, parent, sm);
                    UhdmNode* op = db_.create(UhdmObjectType::Operation);
                    op->parent = parent;
                    set_loc(op, ape, sm);
                    op->set_int("VpiOpType", UhdmVpi::VpiConcatOp);
                    for (size_t oi = 0; oi < ordered.size(); ++oi) {
                        const auto* e = ordered[oi];
                        UhdmNode* ev = lower_expr(e, scope, op, sm);
                        const int64_t mw = oi < ordered_w.size() ? ordered_w[oi] : 0;
                        auto ew = eval_bits_of_expr(e, scope);
                        if (mw > 0 && ew && *ew > 0 && *ew != mw) {
                            // size the element to its member width (sign-extends a signed source)
                            UhdmNode* cst = db_.create(UhdmObjectType::Operation);
                            cst->parent = op;
                            set_loc(cst, e, sm);
                            cst->set_int("VpiOpType", UhdmVpi::VpiCastOp);
                            cst->set_int("VpiSize", mw);
                            ev->parent = cst;
                            cst->add_list_ref("Operands", ev);
                            ev = cst;
                        }
                        op->add_list_ref("Operands", ev);
                    }
                    return op;
                }
                return make_uint_const(0);
            }
            case SyntaxKind::StreamingConcatenationExpression: {
                const auto* sce = static_cast<const StreamingConcatenationExpressionSyntax*>(expr);
                bool is_reverse = (sce->operatorToken.raw_text == "<<");
                std::vector<const ExpressionSyntax*> items;
                for (const auto* se : sce->expressions) {
                    if (se && se->expression) items.push_back(se->expression);
                }
                if (items.empty()) return make_uint_const(0, 0, false);
                if (is_reverse && items.size() == 1) {
                    // Preserve the error location and fail elaboration instead of
                    // turning an unsupported reversal into an identity operation.
                    auto reject_stream = [&](const char* reason) {
                        auto* node = db_.create(UhdmObjectType::Operation);
                        node->parent = parent;
                        set_loc(node, sce, sm);
                        add_error("VFE_STREAM_SLICE " + node->file + ":" + std::to_string(node->line_no) + " " + reason);
                        return node;
                    };
                    int64_t slice_w = 1;
                    if (sce->sliceSize) {
                        if (auto sv = eval_const(sce->sliceSize, scope)) {
                            if (*sv <= 0) return reject_stream("slice size must be positive");
                            slice_w = *sv;
                        }
                        else if (auto bw = eval_bits_of_expr(sce->sliceSize, scope); bw && *bw > 0) slice_w = *bw;
                    }
                    const auto total_w = eval_bits_of_expr(items[0], scope);
                    if (!total_w || *total_w <= 0) return reject_stream("unknown packed source width");
                    if (*total_w > slice_w) {
                        if ((*total_w - 1) / slice_w >= 64) return reject_stream("more than 64 groups unsupported");
                        if (*total_w % slice_w != 0 && items[0]->kind != SyntaxKind::IdentifierName)
                            return reject_stream("partial groups require a single identifier");
                        // Consume complete groups from the LSB, then the short
                        // high group. Avoid rounding up by addition or repeating
                        // evaluation of a newly supported effectful expression.
                        const int64_t n_slices = 1 + (*total_w - 1) / slice_w;
                        UhdmNode* op = db_.create(UhdmObjectType::Operation);
                        op->parent = parent;
                        set_loc(op, sce, sm);
                        op->set_int("VpiOpType", UhdmVpi::VpiConcatOp);
                        std::string bname;
                        UhdmNode* bactual = nullptr;
                        if (items[0]->kind == SyntaxKind::IdentifierName) {
                            bname = std::string(static_cast<const IdentifierNameSyntax*>(items[0])->identifier.value_text());
                            bactual = scope.lookup_decl(bname);
                        }
                        // PartSelect bounds are declared indices, not bit offsets.
                        const auto* decl = scope.lookup_decl_type(bname);
                        auto index = [&](int64_t offset) {
                            if (!decl || !decl->has_explicit_range || !decl->packed_dims.empty()) return offset;
                            return decl->left < decl->right ? decl->right - offset : decl->right + offset;
                        };
                        for (int64_t s = 0; s < n_slices; ++s) {
                            const int64_t start = s * slice_w;
                            const int64_t lo = index(start);
                            const int64_t hi = index(s + 1 == n_slices ? *total_w - 1 : start + slice_w - 1);
                            UhdmNode* ps = db_.create(UhdmObjectType::PartSelect);
                            ps->parent = op;
                            set_loc(ps, sce, sm);
                            ps->set_string("VpiName", bname);
                            ps->set_ref("Actual_group", bactual ? bactual : lower_expr(items[0], scope, ps, sm));
                            ps->set_bool("VpiConstantSelect", true);
                            UhdmNode* lc = make_uint_const(hi);
                            lc->parent = ps;
                            UhdmNode* rc = make_uint_const(lo);
                            rc->parent = ps;
                            ps->set_ref("Left_range", lc);
                            ps->set_ref("Right_range", rc);
                            op->add_list_ref("Operands", ps);
                        }
                        return op;
                    }
                }
                if (items.size() == 1) return lower_expr(items[0], scope, parent, sm);
                UhdmNode* op = db_.create(UhdmObjectType::Operation);
                op->parent = parent;
                set_loc(op, sce, sm);
                op->set_int("VpiOpType", UhdmVpi::VpiConcatOp);
                for (const auto* e : items)
                    op->add_list_ref("Operands", lower_expr(e, scope, op, sm));
                return op;
            }
            case SyntaxKind::ArrayOrRandomizeMethodExpression: {
                if (UhdmNode* c = lower_array_with_call(static_cast<const ArrayOrRandomizeMethodExpressionSyntax*>(expr), scope, parent, sm, false))
                    return c;
                return lower_expr(static_cast<const ArrayOrRandomizeMethodExpressionSyntax*>(expr)->method, scope, parent, sm);
            }
            default: {
                if (int64_t uop = unary_vpi_op(expr->kind); uop != 0) {
                    const auto* u = static_cast<const PrefixUnaryExpressionSyntax*>(expr);
                    UhdmNode* op = db_.create(UhdmObjectType::Operation);
                    op->parent = parent;
                    set_loc(op, expr, sm);
                    op->set_int("VpiOpType", uop);
                    op->add_list_ref("Operands", lower_expr(u->operand, scope, op, sm));
                    return op;
                }
                if (int64_t bop = binary_vpi_op(expr->kind); bop != 0) {
                    const auto* b = static_cast<const BinaryExpressionSyntax*>(expr);
                    if (expr->kind == SyntaxKind::PowerExpression &&
                        b->left && b->left->kind == SyntaxKind::IntegerLiteralExpression) {
                        if (b->right && b->right->kind == SyntaxKind::IntegerLiteralExpression) {
                            if (auto cv = eval_const(expr, scope)) {
                                UhdmNode* c = make_uint_const(*cv, 32, *cv < 0);
                                c->parent = parent;
                                set_loc(c, expr, sm);
                                return c;
                            }
                        }
                        if (auto lv = eval_const(b->left, scope); lv && *lv == 2) {
                            UhdmNode* op = db_.create(UhdmObjectType::Operation);
                            op->parent = parent;
                            set_loc(op, expr, sm);
                            op->set_int("VpiOpType", UhdmVpi::VpiLShiftOp);
                            UhdmNode* one = make_uint_const(1, 32, false);
                            one->parent = op;
                            op->add_list_ref("Operands", one);
                            op->add_list_ref("Operands", lower_expr(b->right, scope, op, sm));
                            return op;
                        }
                    }
                    if (b->kind == SyntaxKind::EqualityExpression || b->kind == SyntaxKind::InequalityExpression ||
                        b->kind == SyntaxKind::CaseEqualityExpression || b->kind == SyntaxKind::CaseInequalityExpression) {
                        if (auto ls = eval_const_string(b->left, scope)) {
                            if (auto rs = eval_const_string(b->right, scope)) {
                                bool is_eq = (b->kind == SyntaxKind::EqualityExpression || b->kind == SyntaxKind::CaseEqualityExpression);
                                UhdmNode* c = make_uint_const((*ls == *rs) == is_eq ? 1 : 0, 1, false);
                                c->parent = parent;
                                set_loc(c, expr, sm);
                                return c;
                            }
                        }
                    }
                    UhdmNode* op = db_.create(UhdmObjectType::Operation);
                    op->parent = parent;
                    set_loc(op, expr, sm);
                    op->set_int("VpiOpType", bop);
                    op->add_list_ref("Operands", lower_expr(b->left, scope, op, sm));
                    op->add_list_ref("Operands", lower_expr(b->right, scope, op, sm));
                    return op;
                }
                return make_uint_const(0);
            }
        }
    }

    UhdmNode* lower_selector_on(const std::string& base_name, UhdmNode* base_actual,
                                const ElementSelectSyntax* select, const SyntaxNode* loc_syn,
                                ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        if (!select || !select->selector) return make_ref_obj(base_name, base_actual, parent);
        const auto* sel = select->selector;

        if (sel->kind == SyntaxKind::BitSelect) {
            const auto* bs = static_cast<const BitSelectSyntax*>(sel);
            UhdmNode* node = db_.create(UhdmObjectType::BitSelect);
            node->parent = parent;
            set_loc(node, loc_syn, sm);
            node->set_string("VpiName", base_name);
            node->set_ref("Actual_group", base_actual);
            // The index domain belongs to the map. Folding through an int
            // here used to discard the upper limbs of constant keys.
            if (base_actual && base_actual->object_type() == UhdmObjectType::ArrayVar &&
                base_actual->get_field_int("VpiArrayType") == UhdmVpi::VpiAssocArray)
                node->set_ref("VpiIndex", lower_expr(bs->expr, scope, node, sm));
            else if (auto iv = eval_const(bs->expr, scope))
                // Match signed range bounds so negative keys retain their order.
                node->set_ref("VpiIndex", make_uint_const(*iv, 32, *iv < 0));
            else
                node->set_ref("VpiIndex", lower_expr(bs->expr, scope, node, sm));
            return node;
        }
        if (sel->kind == SyntaxKind::SimpleRangeSelect) {
            const auto* rs = static_cast<const RangeSelectSyntax*>(sel);
            UhdmNode* node = db_.create(UhdmObjectType::PartSelect);
            node->parent = parent;
            set_loc(node, loc_syn, sm);
            node->set_string("VpiName", base_name);
            node->set_ref("Actual_group", base_actual);
            node->set_bool("VpiConstantSelect", true);
            if (auto lv = eval_const(rs->left, scope))
                node->set_ref("Left_range", make_uint_const(*lv));
            else
                node->set_ref("Left_range", lower_expr(rs->left, scope, node, sm));
            if (auto rv = eval_const(rs->right, scope))
                node->set_ref("Right_range", make_uint_const(*rv));
            else
                node->set_ref("Right_range", lower_expr(rs->right, scope, node, sm));
            return node;
        }
        if (sel->kind == SyntaxKind::AscendingRangeSelect || sel->kind == SyntaxKind::DescendingRangeSelect) {
            const auto* rs = static_cast<const RangeSelectSyntax*>(sel);
            UhdmNode* node = db_.create(UhdmObjectType::IndexedPartSelect);
            node->parent = parent;
            set_loc(node, loc_syn, sm);
            node->set_string("VpiName", base_name);
            node->set_ref("Actual_group", base_actual);
            node->set_int("VpiIndexedPartSelectType",
                sel->kind == SyntaxKind::AscendingRangeSelect ? UhdmVpi::VpiPosIndexed : UhdmVpi::VpiNegIndexed);
            if (auto bv = eval_const(rs->left, scope)) {
                node->set_bool("VpiConstantSelect", true);
                node->set_ref("Base_expr", make_uint_const(*bv));
            } else {
                node->set_ref("Base_expr", lower_expr(rs->left, scope, node, sm));
            }
            if (auto wv = eval_const(rs->right, scope))
                node->set_ref("Width_expr", make_uint_const(*wv));
            else
                node->set_ref("Width_expr", lower_expr(rs->right, scope, node, sm));
            return node;
        }
        return make_ref_obj(base_name, base_actual, parent);
    }

    bool is_zero_width_expr(const ExpressionSyntax* expr, const ScopeContext& scope) {
        while (expr && expr->kind == SyntaxKind::ParenthesizedExpression)
            expr = static_cast<const ParenthesizedExpressionSyntax*>(expr)->expression;
        if (!expr) return true;
        if (expr->kind == SyntaxKind::MultipleConcatenationExpression) {
            const auto* mce = static_cast<const MultipleConcatenationExpressionSyntax*>(expr);
            if (auto r = eval_const(mce->expression, scope); r && *r <= 0) return true;
            return !mce->concatenation || is_empty_concat(mce->concatenation, scope);
        }
        if (expr->kind == SyntaxKind::ConcatenationExpression)
            return is_empty_concat(static_cast<const ConcatenationExpressionSyntax*>(expr), scope);
        return false;
    }

    bool is_empty_concat(const ConcatenationExpressionSyntax* ce, const ScopeContext& scope) {
        if (!ce) return true;
        for (const auto* e : ce->expressions) {
            if (!is_zero_width_expr(e, scope)) return false;
        }
        return true;
    }

    void collect_concat_operands(SeparatedSyntaxList<ExpressionSyntax> exprs, const ScopeContext& scope,
                                 std::vector<const ExpressionSyntax*>& active) {
        for (const auto* e : exprs) {
            if (is_zero_width_expr(e, scope)) continue;
            if (e && e->kind == SyntaxKind::ConcatenationExpression) {
                const auto* inner_ce = static_cast<const ConcatenationExpressionSyntax*>(e);
                collect_concat_operands(inner_ce->expressions, scope, active);
            } else {
                active.push_back(e);
            }
        }
    }

    UhdmNode* lower_concat_list(SeparatedSyntaxList<ExpressionSyntax> exprs, const SyntaxNode* loc_syn,
                                ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        std::vector<const ExpressionSyntax*> active;
        collect_concat_operands(exprs, scope, active);
        if (active.empty()) {
            UhdmNode* z = make_uint_const(0, 0, false);
            z->parent = parent;
            set_loc(z, loc_syn, sm);
            return z;
        }
        if (active.size() == 1) {
            return lower_expr(active[0], scope, parent, sm);
        }
        UhdmNode* op = db_.create(UhdmObjectType::Operation);
        op->parent = parent;
        set_loc(op, loc_syn, sm);
        op->set_int("VpiOpType", UhdmVpi::VpiConcatOp);
        for (const auto* e : active)
            op->add_list_ref("Operands", lower_expr(e, scope, op, sm));
        return op;
    }

    UhdmNode* lower_flattened_array_index(const ArrayDimInfo& adi,
                                          std::span<const ElementSelectSyntax* const> dim_sels,
                                          ScopeContext& scope, UhdmNode* parent,
                                          const text::SourceManager* sm) {
        // Linearizing first would let an invalid column alias a valid
        // neighbor. Keep the original expressions exactly once, including
        // constants with X/Z, for the native compiler's checked path.
        if (options_.checked_multidim_indices) {
            auto* call = db_.create(UhdmObjectType::FuncCall);
            call->parent = parent;
            set_loc(call, dim_sels.front(), sm);
            call->set_string("VpiName", "$vfe$checked_index");
            for (size_t i = 0; i < adi.dims.size(); ++i) {
                const auto* bs = static_cast<const BitSelectSyntax*>(dim_sels[i]->selector);
                call->add_list_ref("Tf_call_args", lower_expr(bs->expr, scope, call, sm));
                auto* low = make_uint_const(adi.dims[i].low, 64, true);
                auto* count = make_uint_const(adi.dims[i].length, 64);
                low->parent = count->parent = call;
                call->add_list_ref("Tf_call_args", low);
                call->add_list_ref("Tf_call_args", count);
            }
            return call;
        }
        // Fast path: all indices constant -> single folded constant
        bool all_const = true;
        int64_t flat_const = 0;
        for (size_t i = 0; i < adi.dims.size(); ++i) {
            const auto* bs = static_cast<const BitSelectSyntax*>(dim_sels[i]->selector);
            auto iv = eval_const(bs->expr, scope);
            if (!iv) { all_const = false; break; }
            flat_const += (*iv - adi.dims[i].low) * adi.dims[i].stride;
        }
        if (all_const) {
            UhdmNode* c = make_uint_const(flat_const);
            c->parent = parent;
            return c;
        }

        UhdmNode* acc = nullptr;
        for (size_t i = 0; i < adi.dims.size(); ++i) {
            const auto* bs = static_cast<const BitSelectSyntax*>(dim_sels[i]->selector);
            const auto& d = adi.dims[i];
            UhdmNode* term = nullptr;
            if (auto iv = eval_const(bs->expr, scope)) {
                int64_t cval = (*iv - d.low) * d.stride;
                if (cval == 0) continue;
                term = make_uint_const(cval);
            } else {
                term = lower_expr(bs->expr, scope, parent, sm);
                if (d.low != 0) {
                    UhdmNode* sub = db_.create(UhdmObjectType::Operation);
                    sub->parent = parent;
                    sub->set_int("VpiOpType", UhdmVpi::VpiSubOp);
                    term->parent = sub;
                    UhdmNode* lo_c = make_uint_const(d.low);
                    lo_c->parent = sub;
                    sub->add_list_ref("Operands", term);
                    sub->add_list_ref("Operands", lo_c);
                    term = sub;
                }
                if (d.stride != 1) {
                    UhdmNode* mul = db_.create(UhdmObjectType::Operation);
                    mul->parent = parent;
                    mul->set_int("VpiOpType", UhdmVpi::VpiMultOp);
                    term->parent = mul;
                    UhdmNode* st_c = make_uint_const(d.stride);
                    st_c->parent = mul;
                    mul->add_list_ref("Operands", term);
                    mul->add_list_ref("Operands", st_c);
                    term = mul;
                }
            }
            if (!acc) {
                acc = term;
            } else {
                UhdmNode* add = db_.create(UhdmObjectType::Operation);
                add->parent = parent;
                add->set_int("VpiOpType", UhdmVpi::VpiAddOp);
                acc->parent = add;
                term->parent = add;
                add->add_list_ref("Operands", acc);
                add->add_list_ref("Operands", term);
                acc = add;
            }
        }
        if (!acc) {
            acc = make_uint_const(0);
            acc->parent = parent;
        }
        return acc;
    }

    UhdmNode* build_packed_param_mux(const ConstBits& wb,
                                     const std::vector<std::pair<int64_t, int64_t>>& pdims,
                                     std::span<const ElementSelectSyntax* const> sels,
                                     const SyntaxNode* loc_syn, ScopeContext& scope,
                                     UhdmNode* parent, const text::SourceManager* sm) {
        if (pdims.size() < 2 || sels.empty() || !sels[0] || !sels[0]->selector ||
            sels[0]->selector->kind != SyntaxKind::BitSelect)
            return nullptr;
        const auto* bs0 = static_cast<const BitSelectSyntax*>(sels[0]->selector);
        auto [dl, dr] = pdims[0];
        int64_t count = std::abs(dl - dr) + 1;
        if (count <= 0 || count > 256) return nullptr;
        int64_t elem_w = 1;
        for (size_t d = 1; d < pdims.size(); ++d)
            elem_w *= (std::abs(pdims[d].first - pdims[d].second) + 1);
        int64_t lo_idx = std::min(dl, dr);
        int64_t hi_idx = std::max(dl, dr);
        UhdmNode* idx_node = lower_expr(bs0->expr, scope, parent, sm);
        UhdmNode* cur_expr = nullptr;
        for (int64_t idx = hi_idx; idx >= lo_idx; --idx) {
            int64_t off = (dl >= dr) ? (idx - dr) : (dr - idx);
            int64_t lo = off * elem_w;
            int64_t hi = lo + elem_w - 1;
            ConstBits elem_bits = wb.slice(static_cast<uint32_t>(hi), static_cast<uint32_t>(lo));
            UhdmNode* elem_c = make_bits_const(elem_bits);
            if (cur_expr) {
                UhdmNode* cond_op = db_.create(UhdmObjectType::Operation);
                cond_op->set_int("VpiOpType", UhdmVpi::VpiConditionOp);
                UhdmNode* eq_op = db_.create(UhdmObjectType::Operation);
                eq_op->parent = cond_op;
                eq_op->set_int("VpiOpType", UhdmVpi::VpiEqOp);
                UhdmNode* idx_c = make_uint_const(idx, 32, true);
                idx_c->parent = eq_op;
                UhdmNode* idx_dup = (idx == lo_idx) ? idx_node : lower_expr(bs0->expr, scope, eq_op, sm);
                idx_dup->parent = eq_op;
                eq_op->add_list_ref("Operands", idx_dup);
                eq_op->add_list_ref("Operands", idx_c);
                elem_c->parent = cond_op;
                cur_expr->parent = cond_op;
                cond_op->add_list_ref("Operands", eq_op);
                cond_op->add_list_ref("Operands", elem_c);
                cond_op->add_list_ref("Operands", cur_expr);
                cur_expr = cond_op;
            } else {
                cur_expr = elem_c;
            }
        }
        if (!cur_expr) return nullptr;
        cur_expr->parent = parent;
        set_loc(cur_expr, loc_syn, sm);
        if (sels.size() == 1) return cur_expr;
        return lower_selectors_on_decl({}, cur_expr, sels.subspan(1), loc_syn, scope, parent, sm);
    }

    UhdmNode* lower_const_array_select(const LocalConstArray& carr,
                                       std::span<const ElementSelectSyntax* const> sels,
                                       const SyntaxNode* loc_syn, ScopeContext& scope,
                                       UhdmNode* parent, const text::SourceManager* sm) {
        size_t nd = carr.dims.size();
        if (nd == 0 || sels.size() < nd) return nullptr;
        for (size_t i = 0; i < nd; ++i) {
            if (!sels[i] || !sels[i]->selector || sels[i]->selector->kind != SyntaxKind::BitSelect)
                return nullptr;
        }
        std::vector<int64_t> const_indices;
        const_indices.reserve(nd);
        bool all_const = true;
        for (size_t i = 0; i < nd; ++i) {
            const auto* bs = static_cast<const BitSelectSyntax*>(sels[i]->selector);
            if (auto iv = eval_const(bs->expr, scope)) {
                const_indices.push_back(*iv);
            } else {
                all_const = false;
                break;
            }
        }
        if (all_const) {
            auto fi = carr.linear_index(const_indices);
            ConstBits val = (fi && *fi < carr.elems.size())
                ? carr.elems[*fi]
                : ConstBits::from_u64(0, carr.elem_width, carr.is_signed);
            size_t consumed = nd;
            while (consumed < sels.size()) {
                const auto* sel = sels[consumed] ? sels[consumed]->selector : nullptr;
                if (!sel) break;
                if (sel->kind == SyntaxKind::BitSelect) {
                    const auto* bs = static_cast<const BitSelectSyntax*>(sel);
                    if (auto iv = eval_const(bs->expr, scope)) {
                        bool bit = (*iv >= 0 && static_cast<uint32_t>(*iv) < val.width)
                            ? val.get_bit(static_cast<uint32_t>(*iv))
                            : false;
                        val = ConstBits::from_u64(bit ? 1u : 0u, 1, false);
                        ++consumed;
                    } else {
                        break;
                    }
                } else if (sel->kind == SyntaxKind::SimpleRangeSelect ||
                           sel->kind == SyntaxKind::AscendingRangeSelect ||
                           sel->kind == SyntaxKind::DescendingRangeSelect) {
                    const auto* rs = static_cast<const RangeSelectSyntax*>(sel);
                    auto lv = eval_const(rs->left, scope);
                    auto rv = eval_const(rs->right, scope);
                    if (lv && rv) {
                        int64_t hi = 0, lo = 0;
                        if (sel->kind == SyntaxKind::SimpleRangeSelect) {
                            hi = std::max(*lv, *rv);
                            lo = std::min(*lv, *rv);
                        } else if (sel->kind == SyntaxKind::AscendingRangeSelect) {
                            hi = *lv + *rv - 1;
                            lo = *lv;
                        } else {
                            hi = *lv;
                            lo = *lv - *rv + 1;
                        }
                        if (hi >= lo && lo >= 0) {
                            val = val.slice(static_cast<uint32_t>(hi), static_cast<uint32_t>(lo));
                            ++consumed;
                        } else {
                            break;
                        }
                    } else {
                        break;
                    }
                } else {
                    break;
                }
            }
            UhdmNode* c = make_bits_const(val);
            c->parent = parent;
            set_loc(c, loc_syn, sm);
            if (consumed == sels.size()) return c;
            return lower_selectors_on_decl({}, c, sels.subspan(consumed), loc_syn, scope, parent, sm);
        }
        if (!carr.elems.empty() && carr.elems.size() <= 1024) {
            std::vector<UhdmNode*> idx_exprs;
            idx_exprs.reserve(nd);
            for (size_t i = 0; i < nd; ++i) {
                const auto* bs = static_cast<const BitSelectSyntax*>(sels[i]->selector);
                idx_exprs.push_back(lower_expr(bs->expr, scope, parent, sm));
            }
            UhdmNode* cur_node = make_bits_const(carr.elems.back());
            cur_node->parent = parent;
            for (size_t flat = carr.elems.size() - 1; flat > 0; --flat) {
                size_t fi = flat - 1;
                size_t rem = fi;
                UhdmNode* cond_node = nullptr;
                for (size_t d = 0; d < nd; ++d) {
                    size_t stride = static_cast<size_t>(std::max<int64_t>(1, carr.dims[d].stride));
                    size_t off = rem / stride;
                    rem %= stride;
                    int64_t d_left = carr.dims[d].left;
                    int64_t d_right = carr.dims[d].right;
                    int64_t raw_idx = (d_left <= d_right)
                        ? (d_left + static_cast<int64_t>(off))
                        : (d_left - static_cast<int64_t>(off));
                    UhdmNode* eq_op = db_.create(UhdmObjectType::Operation);
                    eq_op->set_int("VpiOpType", UhdmVpi::VpiEqOp);
                    UhdmNode* idx_c = make_uint_const(raw_idx, 32, true);
                    idx_c->parent = eq_op;
                    eq_op->add_list_ref("Operands", idx_exprs[d]);
                    eq_op->add_list_ref("Operands", idx_c);
                    if (!cond_node) {
                        cond_node = eq_op;
                    } else {
                        UhdmNode* and_op = db_.create(UhdmObjectType::Operation);
                        and_op->set_int("VpiOpType", UhdmVpi::VpiLogAndOp);
                        cond_node->parent = and_op;
                        eq_op->parent = and_op;
                        and_op->add_list_ref("Operands", cond_node);
                        and_op->add_list_ref("Operands", eq_op);
                        cond_node = and_op;
                    }
                }
                UhdmNode* elem_c = make_bits_const(carr.elems[fi]);
                UhdmNode* mux = db_.create(UhdmObjectType::Operation);
                mux->parent = parent;
                mux->set_int("VpiOpType", UhdmVpi::VpiConditionOp);
                cond_node->parent = mux;
                elem_c->parent = mux;
                cur_node->parent = mux;
                mux->add_list_ref("Operands", cond_node);
                mux->add_list_ref("Operands", elem_c);
                mux->add_list_ref("Operands", cur_node);
                cur_node = mux;
            }
            set_loc(cur_node, loc_syn, sm);
            if (sels.size() == nd) return cur_node;
            return lower_selectors_on_decl({}, cur_node, sels.subspan(nd), loc_syn, scope, parent, sm);
        }
        return nullptr;
    }

    UhdmNode* try_lower_scoped_packed_param_mux(const ExpressionSyntax* base,
                                                std::span<const ElementSelectSyntax* const> sels,
                                                const SyntaxNode* loc_syn, ScopeContext& scope,
                                                UhdmNode* parent, const text::SourceManager* sm) {
        if (!base || base->kind != SyntaxKind::ScopedName) return nullptr;
        const auto* sn = static_cast<const ScopedNameSyntax*>(base);
        if (!sn->left || sn->left->kind != SyntaxKind::IdentifierName ||
            !sn->right || sn->right->kind != SyntaxKind::IdentifierName)
            return nullptr;
        std::string pn(static_cast<const IdentifierNameSyntax*>(sn->left)->identifier.value_text());
        std::string snm(static_cast<const IdentifierNameSyntax*>(sn->right)->identifier.value_text());
        ensure_package_elaborated(pn);
        if (auto wit = pkg_wide_params_.find(pn); wit != pkg_wide_params_.end()) {
            if (auto wv = wit->second.find(snm); wv != wit->second.end()) {
                if (auto pit = pkg_param_packed_dims_.find(pn); pit != pkg_param_packed_dims_.end()) {
                    if (auto pd = pit->second.find(snm); pd != pit->second.end()) {
                        auto dims_copy = pd->second;
                        if (UhdmNode* mux = build_packed_param_mux(wv->second, dims_copy, sels, loc_syn, scope, parent, sm))
                            return mux;
                    }
                }
            }
        }
        if (auto cit = pkg_const_arrays_.find(pn); cit != pkg_const_arrays_.end()) {
            if (auto ca = cit->second.find(snm); ca != cit->second.end()) {
                auto carr_copy = ca->second;
                if (UhdmNode* lut = lower_const_array_select(carr_copy, sels, loc_syn, scope, parent, sm))
                    return lut;
            }
        }
        return nullptr;
    }

    UhdmNode* lower_selectors_on_decl(const std::string& base_name, UhdmNode* base_actual,
                                      std::span<const ElementSelectSyntax* const> sels,
                                      const SyntaxNode* loc_syn, ScopeContext& scope,
                                      UhdmNode* parent, const text::SourceManager* sm,
                                      const std::vector<std::pair<int64_t, int64_t>>* base_pdims = nullptr) {
        if (!base_name.empty() && !sels.empty()) {
            // Multi-dimensional packed parameter constant selects (static fold or dynamic mux)
            if (const auto* pdims = scope.lookup_param_packed_dims(base_name); pdims && pdims->size() >= 2) {
                auto pdims_copy = *pdims;
                ConstBits val;
                if (eval_select_chain_bits(base_name, nullptr, sels, scope, nullptr, 0, val)) {
                    UhdmNode* c = make_bits_const(val);
                    c->parent = parent;
                    set_loc(c, loc_syn, sm);
                    return c;
                }
                if (auto wb = scope.lookup_wide_param(base_name)) {
                    if (UhdmNode* mux = build_packed_param_mux(*wb, pdims_copy, sels, loc_syn, scope, parent, sm))
                        return mux;
                }
            }
            // Constant unpacked localparam/parameter array lookups (1D/2D/ND static or dynamic LUTs)
            if (const LocalConstArray* carr = scope.lookup_const_array(base_name)) {
                LocalConstArray carr_copy = *carr;
                if (UhdmNode* lut = lower_const_array_select(carr_copy, sels, loc_syn, scope, parent, sm))
                    return lut;
            }
        }
        if (!base_actual && !base_name.empty()) {
            base_actual = make_ref_obj(base_name, nullptr, parent);
        }
        size_t idx = 0;
        UhdmNode* res = base_actual;
        size_t unpacked_nd = 0;
        if (!base_name.empty()) {
            if (const ArrayDimInfo* adi = scope.lookup_array_dims(base_name)) {
                unpacked_nd = adi->dims.size();
            }
            if (options_.flatten_multidim_arrays && unpacked_nd >= 2 && sels.size() >= unpacked_nd) {
                const ArrayDimInfo* adi = scope.lookup_array_dims(base_name);
                bool all_bit = true;
                for (size_t i = 0; i < unpacked_nd; ++i) {
                    if (!sels[i] || !sels[i]->selector || sels[i]->selector->kind != SyntaxKind::BitSelect) {
                        all_bit = false;
                        break;
                    }
                }
                if (all_bit && adi) {
                    UhdmNode* node = db_.create(UhdmObjectType::BitSelect);
                    node->parent = parent;
                    set_loc(node, loc_syn, sm);
                    node->set_string("VpiName", base_name);
                    node->set_ref("Actual_group", base_actual);
                    UhdmNode* flat_idx = lower_flattened_array_index(*adi, sels.first(unpacked_nd), scope, node, sm);
                    node->set_ref("VpiIndex", flat_idx);
                    res = node;
                    idx = unpacked_nd;
                }
            } else if (idx == 0 && unpacked_nd >= 1 && sels.size() >= unpacked_nd) {
                bool all_bit = true;
                for (size_t i = 0; i < unpacked_nd; ++i) {
                    if (!sels[i] || !sels[i]->selector || sels[i]->selector->kind != SyntaxKind::BitSelect) {
                        all_bit = false;
                        break;
                    }
                }
                if (all_bit) {
                    for (size_t i = 0; i < unpacked_nd; ++i) {
                        res = lower_selector_on(i == 0 ? base_name : std::string{}, res, sels[i], loc_syn, scope, parent, sm);
                    }
                    idx = unpacked_nd;
                }
            }
        }
            // IEEE 1800 §7.4.1 multi-dimensional packed array slicing (e.g. logic [3:0][7:0] p; p[2] -> p[23:16]; logic [0:3][7:0] a; a[0] -> a[31:24])
            if (idx == unpacked_nd) {
                const std::vector<std::pair<int64_t, int64_t>>* pdims_ptr = nullptr;
                if (!base_name.empty()) {
                    if (const TypeInfo* dt = scope.lookup_decl_type(base_name); dt && dt->packed_dims.size() >= 2)
                        pdims_ptr = &dt->packed_dims;
                } else if (base_pdims && base_pdims->size() >= 2) {
                    pdims_ptr = base_pdims;
                }
                if (pdims_ptr) {
                    const auto& pdims = *pdims_ptr;
                    size_t pdim_idx = 0;
                    while (pdim_idx + 1 < pdims.size() && idx < sels.size() &&
                           sels[idx] && sels[idx]->selector) {
                        int64_t elem_w = 1;
                        for (size_t d = pdim_idx + 1; d < pdims.size(); ++d)
                            elem_w *= (std::abs(pdims[d].first - pdims[d].second) + 1);
                        auto [l0, r0] = pdims[pdim_idx];
                        const auto* sel_syn = sels[idx]->selector;
                        if (sel_syn->kind == SyntaxKind::SimpleRangeSelect ||
                            sel_syn->kind == SyntaxKind::AscendingRangeSelect ||
                            sel_syn->kind == SyntaxKind::DescendingRangeSelect) {
                            const auto* rs0 = static_cast<const RangeSelectSyntax*>(sel_syn);
                            auto norm = [l0, r0](int64_t iv) { return (l0 >= r0) ? (iv - r0) : (r0 - iv); };
                            auto lv = eval_const(rs0->left, scope);
                            auto rv = eval_const(rs0->right, scope);
                            std::optional<std::pair<int64_t, int64_t>> bounds;
                            if (lv && rv) {
                                if (sel_syn->kind == SyntaxKind::SimpleRangeSelect) {
                                    int64_t a = norm(*lv), b = norm(*rv);
                                    bounds = {std::min(a, b), std::max(a, b)};
                                } else if (sel_syn->kind == SyntaxKind::AscendingRangeSelect && *rv > 0) {
                                    int64_t a = norm(*lv), b = norm(*lv + *rv - 1);
                                    bounds = {std::min(a, b), std::max(a, b)};
                                } else if (sel_syn->kind == SyntaxKind::DescendingRangeSelect && *rv > 0) {
                                    int64_t a = norm(*lv), b = norm(*lv - *rv + 1);
                                    bounds = {std::min(a, b), std::max(a, b)};
                                }
                            }
                            if (bounds) {
                                int64_t lo = bounds->first * elem_w;
                                int64_t hi = (bounds->second + 1) * elem_w - 1;
                                UhdmNode* ps = db_.create(UhdmObjectType::PartSelect);
                                ps->parent = parent;
                                set_loc(ps, loc_syn, sm);
                                if (idx == 0) ps->set_string("VpiName", base_name);
                                ps->set_ref("Actual_group", res);
                                ps->set_bool("VpiConstantSelect", true);
                                UhdmNode* lc = make_uint_const(hi);
                                lc->parent = ps;
                                UhdmNode* rc = make_uint_const(lo);
                                rc->parent = ps;
                                ps->set_ref("Left_range", lc);
                                ps->set_ref("Right_range", rc);
                                res = ps;
                                ++idx;
                            }
                            break;
                        }
                        if (sel_syn->kind != SyntaxKind::BitSelect)
                            break;
                        const auto* bs0 = static_cast<const BitSelectSyntax*>(sel_syn);
                        if (auto iv = eval_const(bs0->expr, scope)) {
                            int64_t idx_from_lsb = (l0 >= r0) ? (*iv - r0) : (r0 - *iv);
                            int64_t lo = idx_from_lsb * elem_w;
                            int64_t hi = lo + elem_w - 1;
                            UhdmNode* ps = db_.create(UhdmObjectType::PartSelect);
                            ps->parent = parent;
                            set_loc(ps, loc_syn, sm);
                            if (idx == 0) ps->set_string("VpiName", base_name);
                            ps->set_ref("Actual_group", res);
                            ps->set_bool("VpiConstantSelect", true);
                            UhdmNode* lc = make_uint_const(hi);
                            lc->parent = ps;
                            UhdmNode* rc = make_uint_const(lo);
                            rc->parent = ps;
                            ps->set_ref("Left_range", lc);
                            ps->set_ref("Right_range", rc);
                            res = ps;
                        } else {
                            UhdmNode* ips = db_.create(UhdmObjectType::IndexedPartSelect);
                            ips->parent = parent;
                            set_loc(ips, loc_syn, sm);
                            if (idx == 0) ips->set_string("VpiName", base_name);
                            ips->set_ref("Actual_group", res);
                            ips->set_int("VpiIndexedPartSelectType", UhdmVpi::VpiPosIndexed);
                            UhdmNode* idx_expr = lower_expr(bs0->expr, scope, ips, sm);
                            if (l0 < r0) {
                                UhdmNode* sub = db_.create(UhdmObjectType::Operation);
                                sub->parent = ips;
                                sub->set_int("VpiOpType", UhdmVpi::VpiSubOp);
                                idx_expr->parent = sub;
                                UhdmNode* r0c = make_uint_const(r0);
                                r0c->parent = sub;
                                sub->add_list_ref("Operands", r0c);
                                sub->add_list_ref("Operands", idx_expr);
                                idx_expr = sub;
                            } else if (r0 != 0) {
                                UhdmNode* sub = db_.create(UhdmObjectType::Operation);
                                sub->parent = ips;
                                sub->set_int("VpiOpType", UhdmVpi::VpiSubOp);
                                idx_expr->parent = sub;
                                sub->add_list_ref("Operands", idx_expr);
                                UhdmNode* r0c = make_uint_const(r0);
                                r0c->parent = sub;
                                sub->add_list_ref("Operands", r0c);
                                idx_expr = sub;
                            }
                            if (elem_w != 1) {
                                UhdmNode* mul = db_.create(UhdmObjectType::Operation);
                                mul->parent = ips;
                                mul->set_int("VpiOpType", UhdmVpi::VpiMultOp);
                                idx_expr->parent = mul;
                                mul->add_list_ref("Operands", idx_expr);
                                UhdmNode* ew = make_uint_const(elem_w);
                                ew->parent = mul;
                                mul->add_list_ref("Operands", ew);
                                idx_expr = mul;
                            }
                            ips->set_ref("Base_expr", idx_expr);
                            UhdmNode* wc = make_uint_const(elem_w);
                            wc->parent = ips;
                            ips->set_ref("Width_expr", wc);
                            res = ips;
                        }
                        ++idx;
                        ++pdim_idx;
                    }
                }
            }
        for (; idx < sels.size(); ++idx) {
            res = lower_selector_on(idx == 0 ? base_name : std::string{}, res, sels[idx], loc_syn, scope, parent, sm);
        }
        return res;
    }

    UhdmNode* lower_ident_select_name(const IdentifierSelectNameSyntax* isn, ScopeContext& scope,
                                      UhdmNode* parent, const text::SourceManager* sm) {
        std::string base_name(isn->identifier.value_text());
        std::vector<const ElementSelectSyntax*> sels;
        for (const auto* sel : isn->selectors) sels.push_back(sel);
        if (auto pop = lookup_let_arg_pop(base_name)) {
            ++let_depth_;
            UhdmNode* base = lower_expr(static_cast<const ExpressionSyntax*>(pop->first), scope, parent, sm);
            --let_depth_;
            restore_let_arg_frames(std::move(pop->second));
            std::string bname;
            UhdmNode* bactual = base;
            if (base && base->object_type() == UhdmObjectType::RefObj) {
                bname = base->get_field_string("VpiName");
                if (UhdmNode* ag = base->get_field_ref("Actual_group")) bactual = ag;
            }
            return lower_selectors_on_decl(bname, bactual, sels, isn, scope, parent, sm);
        }
        UhdmNode* cur = scope.lookup_decl(base_name);
        return lower_selectors_on_decl(base_name, cur, sels, isn, scope, parent, sm);
    }

    UhdmNode* lower_dot_scoped_name(const ScopedNameSyntax* sc, ScopeContext& scope,
                                    UhdmNode* parent, const text::SourceManager* sm) {
        std::vector<std::string> parts;
        if (collect_dotted_parts(sc, parts) && parts.size() >= 2) {
            std::string dotted = join_dotted(parts);
            if (auto wb = scope.lookup_wide_param(dotted)) {
                UhdmNode* c = (wb->width != 32 || !wb->is_signed)
                    ? make_bits_const(*wb)
                    : make_uint_const(wb->to_i64(), 32, true);
                if (wb->width == 32 && wb->is_signed) c->set_ref("Typespec", get_signed_const_ts());
                c->parent = parent;
                set_loc(c, sc, sm);
                return c;
            }
            return build_hier_path(parts, sc, scope, parent, sm);
        }
        const NameSyntax* cur = sc;
        while (cur && cur->kind == SyntaxKind::ScopedName) {
            const auto* s = static_cast<const ScopedNameSyntax*>(cur);
            if (s->right && s->right->kind == SyntaxKind::IdentifierName)
                parts.emplace_back(static_cast<const IdentifierNameSyntax*>(s->right)->identifier.value_text());
            cur = s->left;
        }
        if (cur && cur->kind == SyntaxKind::IdentifierName)
            parts.emplace_back(static_cast<const IdentifierNameSyntax*>(cur)->identifier.value_text());
        std::reverse(parts.begin(), parts.end());
        return build_hier_path(parts, sc, scope, parent, sm);
    }

    UhdmNode* build_hier_path(const std::vector<std::string>& parts_in, const SyntaxNode* loc_syn,
                              ScopeContext& scope, UhdmNode* parent, const text::SourceManager* sm) {
        // `ifc_inst.modport.member` -> `ifc_inst.member`: a modport only restricts visibility (Phase 1d).
        std::vector<std::string> parts = parts_in;
        if (parts.size() >= 3) {
            std::string root = parts[0];
            if (auto br = root.find('['); br != std::string::npos) root.resize(br);
            if (const std::string* ity = scope.lookup_iface_inst_type(root)) {
                if (auto iit = interfaces_.find(*ity); iit != interfaces_.end() && interface_has_modport(iit->second, parts[1]))
                    parts.erase(parts.begin() + 1);
            }
        }
        UhdmNode* hp = db_.create(UhdmObjectType::HierPath);
        hp->parent = parent;
        set_loc(hp, loc_syn, sm);
        std::string full;
        for (size_t i = 0; i < parts.size(); ++i) {
            if (i > 0) full.push_back('.');
            full.append(parts[i]);
        }
        hp->set_string("VpiName", full);

        if (!parts.empty()) {
            UhdmNode* root_decl = scope.lookup_decl(parts[0]);
            hp->add_list_ref("Path_elems", make_ref_obj(parts[0], root_decl, hp));
            const TypeInfo* cur_ti = scope.lookup_decl_type(parts[0]);
            UhdmNode* cur_ts = cur_ti ? cur_ti->typespec : nullptr;
            for (size_t i = 1; i < parts.size(); ++i) {
                UhdmNode* member_actual = nullptr;
                if (cur_ts && (cur_ts->vpi_type() == UhdmVpi::VpiStructTypespec ||
                               cur_ts->vpi_type() == UhdmVpi::VpiUnionTypespec)) {
                    for (auto* tm : cur_ts->many(UhdmVpi::VpiTypespecMember)) {
                        if (tm->name() == parts[i]) {
                            member_actual = tm;
                            auto* rt = tm->one(UhdmVpi::VpiTypespec);
                            cur_ts = rt ? rt->one(UhdmVpi::VpiActual) : nullptr;
                            break;
                        }
                    }
                }
                hp->add_list_ref("Path_elems", make_ref_obj(parts[i], member_actual, hp));
            }
        }
        return hp;
    }

    UhdmNode* lower_vector_literal(const IntegerVectorExpressionSyntax* vec, UhdmNode* parent, const text::SourceManager* sm) {
        std::string_view base = vec->base.raw_text;
        char fmt = 'd';
        bool is_signed = false;
        for (char ch : base) {
            char lc = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
            if (lc == 's') is_signed = true;
            if (lc == 'b' || lc == 'o' || lc == 'd' || lc == 'h') fmt = lc;
        }
        UhdmNode* signed_ts = is_signed ? get_signed_const_ts() : nullptr;

        UhdmNode* c = db_.create(UhdmObjectType::Constant);
        c->parent = parent;
        set_loc(c, vec, sm);

        int64_t width = 32;
        if (!vec->size.is_empty()) {
            if (auto sv = parse_int_text(vec->size.raw_text)) width = *sv;
        }
        c->set_int("VpiSize", width);

        std::string clean_digits;
        for (char ch : vec->value.raw_text) {
            if (ch != '_') clean_digits.push_back(static_cast<char>(std::tolower(static_cast<unsigned char>(ch))));
        }

        if (fmt == 'b') {
            c->set_int("VpiConstType", UhdmVpi::VpiBinaryConst);
            c->set_string("VpiValue", "BIN:" + clean_digits);
        } else if (fmt == 'h') {
            c->set_int("VpiConstType", UhdmVpi::VpiHexConst);
            c->set_string("VpiValue", "HEX:" + clean_digits);
        } else if (fmt == 'o') {
            c->set_int("VpiConstType", UhdmVpi::VpiOctConst);
            c->set_string("VpiValue", "OCT:" + clean_digits);
        } else if (is_signed) {
            c->set_int("VpiConstType", UhdmVpi::VpiIntConst);
            c->set_string("VpiValue", "INT:" + clean_digits);
        } else {
            c->set_int("VpiConstType", UhdmVpi::VpiDecConst);
            c->set_string("VpiValue", "DEC:" + clean_digits);
        }
        c->set_string("VpiDecompile", std::string(vec->size.raw_text) + std::string(vec->base.raw_text) + std::string(vec->value.raw_text));
        if (signed_ts) c->set_ref("Typespec", signed_ts);
        return c;
    }

    UhdmNode* lower_element_select(const ElementSelectExpressionSyntax* ese, ScopeContext& scope,
                                   UhdmNode* parent, const text::SourceManager* sm) {
        std::vector<const ElementSelectSyntax*> sels;
        const ExpressionSyntax* cur = ese;
        while (cur && cur->kind == SyntaxKind::ElementSelectExpression) {
            const auto* e = static_cast<const ElementSelectExpressionSyntax*>(cur);
            sels.push_back(e->select);
            cur = e->left;
        }
        std::reverse(sels.begin(), sels.end());
        std::string base_name;
        UhdmNode* base_actual = nullptr;
        if (cur && cur->kind == SyntaxKind::IdentifierName) {
            std::string nm(static_cast<const IdentifierNameSyntax*>(cur)->identifier.value_text());
            if (auto pop = lookup_let_arg_pop(nm)) {
                ++let_depth_;
                UhdmNode* base = lower_expr(static_cast<const ExpressionSyntax*>(pop->first), scope, parent, sm);
                --let_depth_;
                restore_let_arg_frames(std::move(pop->second));
                if (base && base->object_type() == UhdmObjectType::RefObj) {
                    base_name = base->get_field_string("VpiName");
                    base_actual = base->get_field_ref("Actual_group");
                    if (!base_actual) base_actual = base;
                } else {
                    base_actual = base;
                }
            } else {
                base_name = std::move(nm);
                base_actual = scope.lookup_decl(base_name);
                if (!base_actual && !scope.lookup_const_array(base_name) &&
                    !scope.lookup_param_packed_dims(base_name)) {
                    base_actual = lower_expr(cur, scope, parent, sm);
                }
            }
        } else if (cur && cur->kind == SyntaxKind::ScopedName) {
            ConstBits val;
            if (eval_select_chain_bits("", cur, sels, scope, nullptr, 0, val)) {
                UhdmNode* c = make_bits_const(val);
                c->parent = parent;
                set_loc(c, ese, sm);
                return c;
            }
            if (UhdmNode* mux = try_lower_scoped_packed_param_mux(cur, sels, ese, scope, parent, sm))
                return mux;
            base_actual = lower_expr(cur, scope, parent, sm);
        } else {
            base_actual = lower_expr(cur, scope, parent, sm);
        }
        std::optional<std::vector<std::pair<int64_t, int64_t>>> base_pdims;
        if (base_name.empty()) base_pdims = resolve_expr_packed_dims(cur, scope);
        return lower_selectors_on_decl(
            base_name, base_actual, sels, ese, scope, parent, sm,
            base_pdims ? &*base_pdims : nullptr);
    }

    UhdmNode* lower_member_access(const MemberAccessExpressionSyntax* mae, ScopeContext& scope,
                                  UhdmNode* parent, const text::SourceManager* sm) {
        std::vector<std::string> parts;
        if (collect_dotted_parts_eval(mae, scope, parts) && parts.size() >= 2) {
            std::string dotted = join_dotted(parts);
            if (auto wb = scope.lookup_wide_param(dotted)) {
                UhdmNode* c = (wb->width != 32 || !wb->is_signed)
                    ? make_bits_const(*wb)
                    : make_uint_const(wb->to_i64(), 32, true);
                if (wb->width == 32 && wb->is_signed) c->set_ref("Typespec", get_signed_const_ts());
                c->parent = parent;
                set_loc(c, mae, sm);
                return c;
            }
            if (UhdmNode* decl_id = scope.lookup_decl(dotted)) {
                UhdmNode* ro = make_ref_obj(dotted, decl_id, parent);
                set_loc(ro, mae, sm);
                return ro;
            }
            return build_hier_path(parts, mae, scope, parent, sm);
        }
        std::string field_name(mae->name.value_text());
        if (UhdmNode* ts = resolve_expr_struct_typespec(mae->left, scope)) {
            if (auto rng = find_struct_member_range(ts, field_name)) {
                auto [hi, lo, mts] = *rng;
                UhdmNode* ps = db_.create(UhdmObjectType::PartSelect);
                ps->parent = parent;
                set_loc(ps, mae, sm);
                // A member access uses the member's declared type even when
                // the storage access is lowered to an equivalent bit range.
                ps->set_bool("VpiStructMember", true);
                if (mts) ps->set_ref("Typespec", wrap_ref_typespec(mts, ps));
                UhdmNode* base_node = lower_expr(mae->left, scope, ps, sm);
                UhdmNode* lr = make_uint_const(static_cast<int64_t>(hi), 32, true);
                UhdmNode* rr = make_uint_const(static_cast<int64_t>(lo), 32, true);
                lr->parent = ps;
                rr->parent = ps;
                ps->set_ref("Actual_group", base_node);
                ps->set_ref("Left_range", lr);
                ps->set_ref("Right_range", rr);
                ps->set_int("VpiSize", static_cast<int64_t>(hi - lo + 1));
                return ps;
            }
        }
        // Class handle / `this` / `super` / chained member access -> HierPath(prefix, field)
        if (mae->left) {
            UhdmNode* hp = db_.create(UhdmObjectType::HierPath);
            hp->parent = parent;
            set_loc(hp, mae, sm);
            hp->add_list_ref("Path_elems", lower_expr(mae->left, scope, hp, sm));
            hp->add_list_ref("Path_elems", make_ref_obj(field_name, nullptr, hp));
            return hp;
        }
        UhdmNode* r = make_ref_obj(field_name, nullptr, parent);
        set_loc(r, mae, sm);
        return r;
    }

    static int64_t unary_vpi_op(SyntaxKind k) {
        switch (k) {
            case SyntaxKind::UnaryPlusExpression:          return UhdmVpi::VpiPlusOp;
            case SyntaxKind::UnaryMinusExpression:         return UhdmVpi::VpiMinusOp;
            case SyntaxKind::UnaryLogicalNotExpression:    return UhdmVpi::VpiNotOp;
            case SyntaxKind::UnaryBitwiseNotExpression:    return UhdmVpi::VpiBitNegOp;
            case SyntaxKind::UnaryBitwiseAndExpression:    return UhdmVpi::VpiUnaryAndOp;
            case SyntaxKind::UnaryBitwiseNandExpression:   return UhdmVpi::VpiUnaryNandOp;
            case SyntaxKind::UnaryBitwiseOrExpression:     return UhdmVpi::VpiUnaryOrOp;
            case SyntaxKind::UnaryBitwiseNorExpression:    return UhdmVpi::VpiUnaryNorOp;
            case SyntaxKind::UnaryBitwiseXorExpression:    return UhdmVpi::VpiUnaryXorOp;
            case SyntaxKind::UnaryBitwiseXnorExpression:   return UhdmVpi::VpiUnaryXNorOp;
            default: return 0;
        }
    }

    static int64_t binary_vpi_op(SyntaxKind k) {
        switch (k) {
            case SyntaxKind::AddExpression:                 return UhdmVpi::VpiAddOp;
            case SyntaxKind::SubtractExpression:            return UhdmVpi::VpiSubOp;
            case SyntaxKind::MultiplyExpression:            return UhdmVpi::VpiMultOp;
            case SyntaxKind::DivideExpression:              return UhdmVpi::VpiDivOp;
            case SyntaxKind::ModExpression:                 return UhdmVpi::VpiModOp;
            case SyntaxKind::PowerExpression:               return UhdmVpi::VpiPowerOp;
            case SyntaxKind::BinaryAndExpression:           return UhdmVpi::VpiBitAndOp;
            case SyntaxKind::BinaryOrExpression:            return UhdmVpi::VpiBitOrOp;
            case SyntaxKind::BinaryXorExpression:           return UhdmVpi::VpiBitXorOp;
            case SyntaxKind::BinaryXnorExpression:          return UhdmVpi::VpiBitXNorOp;
            case SyntaxKind::LogicalAndExpression:          return UhdmVpi::VpiLogAndOp;
            case SyntaxKind::LogicalOrExpression:           return UhdmVpi::VpiLogOrOp;
            case SyntaxKind::LogicalImplicationExpression:  return UhdmVpi::VpiImplyOp;
            case SyntaxKind::LogicalEquivalenceExpression:  return UhdmVpi::VpiIffOp;
            case SyntaxKind::EqualityExpression:            return UhdmVpi::VpiEqOp;
            case SyntaxKind::InequalityExpression:          return UhdmVpi::VpiNeqOp;
            case SyntaxKind::CaseEqualityExpression:        return UhdmVpi::VpiCaseEqOp;
            case SyntaxKind::CaseInequalityExpression:      return UhdmVpi::VpiCaseNeqOp;
            case SyntaxKind::WildcardEqualityExpression:    return UhdmVpi::VpiWildEqOp;
            case SyntaxKind::WildcardInequalityExpression:  return UhdmVpi::VpiWildNeqOp;
            case SyntaxKind::LessThanExpression:            return UhdmVpi::VpiLtOp;
            case SyntaxKind::LessThanEqualExpression:       return UhdmVpi::VpiLeOp;
            case SyntaxKind::GreaterThanExpression:         return UhdmVpi::VpiGtOp;
            case SyntaxKind::GreaterThanEqualExpression:    return UhdmVpi::VpiGeOp;
            case SyntaxKind::LogicalShiftLeftExpression:    return UhdmVpi::VpiLShiftOp;
            case SyntaxKind::LogicalShiftRightExpression:   return UhdmVpi::VpiRShiftOp;
            case SyntaxKind::ArithmeticShiftLeftExpression: return UhdmVpi::VpiArithLShiftOp;
            case SyntaxKind::ArithmeticShiftRightExpression:return UhdmVpi::VpiArithRShiftOp;
            default: return 0;
        }
    }

    struct PendingNetInit {
        UhdmNode* scope_node;
        UhdmNode* net_node;
        std::string name;
        const ExpressionSyntax* rhs_expr;
        const text::SourceManager* sm;
    };

    std::span<const SyntaxTree* const> trees_;
    ElaborationOptions options_;
    UhdmDatabase db_;
    UhdmNode* design_ = nullptr;
    UhdmNode* current_module_ = nullptr;
    struct PatOv { const ExpressionSyntax* expr; const ScopeContext* scope; };
    std::unordered_map<std::string, PatOv> pending_pattern_overrides_;
    std::unordered_map<std::string, double> pending_named_real_ov_;  // real-valued #(.P(1.5)) overrides for the module being elaborated
    std::vector<std::optional<double>> pending_ordered_real_ov_;  // pname -> '{...} override for the module being elaborated
    bool pat_assoc_target_ = false;
    std::unordered_map<std::string, UhdmNode*> with_index_vars_;  // iterator name -> hidden `<it>.index` var
    bool pat_uarr_target_ = false;   // LHS is a static/dynamic/queue unpacked array: the outer pattern lists elements  // LHS of the assignment being lowered is an associative array
    UhdmNode* pat_target_ts_ = nullptr;  // typespec of the assignment LHS while lowering an untyped '{...} on the RHS
    UhdmNode* signed_const_ts_ = nullptr;
    UhdmNode* unsigned_const_ts_ = nullptr;
    std::vector<std::string> errors_;
    std::vector<std::string> module_order_;
    std::unordered_map<std::string, ModuleDef> modules_;
    std::unordered_map<std::string, ModuleDef> interfaces_;
    std::unordered_set<std::string> known_non_modules_;
    std::unordered_map<std::string, PackageDef> packages_;
    std::unordered_set<std::string> pkg_elaborated_;
    std::unordered_map<std::string, std::unordered_map<std::string, int64_t>> pkg_params_;
    std::unordered_map<std::string, std::unordered_map<std::string, ConstBits>> pkg_wide_params_;
    std::unordered_map<std::string, std::unordered_map<std::string, std::string>> pkg_string_params_;
    std::unordered_map<std::string, std::unordered_map<std::string, std::vector<std::pair<int64_t, int64_t>>>> pkg_param_packed_dims_;
    std::unordered_map<std::string, std::unordered_map<std::string, LocalConstArray>> pkg_const_arrays_;
    std::unordered_map<std::string, std::unordered_map<std::string, UhdmNode*>> pkg_vars_;
    std::unordered_map<std::string, std::unordered_map<std::string, TypeInfo>> pkg_typedefs_;
    std::unordered_set<UhdmNode*> unresolved_enum_types_;
    // Fixed unpacked dimensions may share their element typespec.
    std::unordered_set<UhdmNode*> unpacked_formals_;
    std::unordered_map<std::string, std::unordered_map<std::string, EnumConstInfo>> pkg_enums_;
    std::unordered_map<std::string, std::unordered_map<std::string, const FunctionDeclarationSyntax*>> pkg_func_decls_;
    std::unordered_map<std::string, std::unordered_map<std::string, UhdmNode*>> pkg_functions_;
    std::unordered_map<std::string, std::unordered_map<std::string, const PropertyDeclarationSyntax*>> pkg_prop_decls_;
    std::unordered_map<std::string, std::unordered_map<std::string, const SequenceDeclarationSyntax*>> pkg_seq_decls_;
    std::unordered_map<std::string, std::unordered_map<std::string, const LetDeclarationSyntax*>> pkg_let_decls_;
    std::unordered_map<std::string, std::unordered_set<std::string>> pkg_checkers_;
    std::unordered_map<UhdmNode*, std::unordered_map<std::string, const PropertyDeclarationSyntax*>> mod_prop_decls_;
    std::unordered_map<UhdmNode*, std::unordered_map<std::string, const SequenceDeclarationSyntax*>> mod_seq_decls_;
    std::unordered_map<UhdmNode*, std::unordered_map<std::string, const LetDeclarationSyntax*>> mod_let_decls_;
    std::unordered_map<std::string, const LetDeclarationSyntax*> top_let_decls_;
    std::vector<std::unordered_map<std::string, const SyntaxNode*>> let_arg_frames_;
    size_t let_depth_ = 0;
    int eval_const_depth_ = 0;
    // Track declaration identity, not the dotted spelling, across instances.
    std::unordered_set<const UhdmNode*> modport_inputs_;
    std::unordered_map<UhdmNode*, std::unordered_map<std::string, IfacePortInfo>> iface_ports_;
    std::unordered_map<std::string, std::unordered_map<std::string, std::pair<int64_t, std::optional<ConstBits>>>> iface_inst_params_by_hier_;
    std::unordered_map<UhdmNode*, std::vector<LogicalPort>> logical_ports_;
    std::vector<PendingNetInit> pending_net_inits_;
    std::vector<BindEntry> bind_entries_;
    std::unordered_map<UhdmNode*, std::pair<const ExpressionSyntax*, const text::SourceManager*>> port_defaults_;
    std::unordered_map<const UhdmNode*, UhdmNode*> elem_struct_ts_by_ts_;
    std::unordered_map<const UhdmNode*, std::vector<std::pair<int64_t, int64_t>>> packed_dims_by_ts_;
    std::unordered_map<UhdmNode*, std::unordered_map<std::string, TypeInfo>> cls_typedefs_;
    std::unordered_map<UhdmNode*, TypeInfo> foreach_keys_;
    std::unordered_map<UhdmNode*, std::unordered_map<std::string, int64_t>> cls_params_;
    ScopeContext root_scope_;
    uint64_t gen_counter_ = 0;
};

} // namespace

ElaborationResult UhdmElaborator::elaborate(const SyntaxTree& tree, const ElaborationOptions& options) {
    const SyntaxTree* ptr = &tree;
    return elaborate(std::span<const SyntaxTree* const>(&ptr, 1), options);
}

ElaborationResult UhdmElaborator::elaborate(std::span<const SyntaxTree* const> trees,
                                            const ElaborationOptions& options) {
    WidePoolScope pool_guard;
    return ElaboratorImpl(trees, options).run();
}

} // namespace vfe::uhdm
