#pragma once

#include <bit>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <span>

#include "vfe/util/contracts.hpp"

// ============================================================================
// C++26 std::simd (P1928R15) / libstdc++ <experimental/simd> data-parallel layer
//
// Zero hand-written intrinsics: compiles directly to AVX2 (256-bit ymm, 32 B/iter),
// SSE2/NEON (128-bit, 16 B/iter), or scalar fallback depending on target ISA.
// ============================================================================

#if __has_include(<simd>) && defined(__cpp_lib_simd)
    #include <simd>
    #define VFE_HAS_STD_SIMD 1
    namespace vfe::util::simd_detail {
        namespace stdx = std::datapar;
        using ByteVec = stdx::simd<uint8_t>;
        using Byte8Vec = stdx::fixed_size_simd<uint8_t, 8>;
        using U64Vec = stdx::simd<uint64_t>;
        inline constexpr auto kUnaligned = stdx::flag_default;
    } // namespace vfe::util::simd_detail
// libc++ (macOS) has an <experimental/simd> header too, but it is incomplete, so the scalar loops serve there.
#elif __has_include(<experimental/simd>) && !defined(_LIBCPP_VERSION)
    #include <experimental/simd>
    #define VFE_HAS_STD_SIMD 1
    namespace vfe::util::simd_detail {
        namespace stdx = std::experimental::parallelism_v2;
        using ByteVec = stdx::native_simd<uint8_t>;
        using Byte8Vec = stdx::fixed_size_simd<uint8_t, 8>;
        using U64Vec = stdx::native_simd<uint64_t>;
        inline constexpr auto kUnaligned = stdx::element_aligned;
    } // namespace vfe::util::simd_detail
#else
    #define VFE_HAS_STD_SIMD 0
#endif

namespace vfe::util {

#if VFE_HAS_STD_SIMD
inline constexpr size_t kSimdByteWidth = simd_detail::ByteVec::size();
inline constexpr size_t kSimdU64Width = simd_detail::U64Vec::size();
#else
inline constexpr size_t kSimdByteWidth = 1;
inline constexpr size_t kSimdU64Width = 1;
#endif

/// Skips ASCII horizontal whitespace (` `, `\t`, `\v`, `\f`) using std::simd.
[[nodiscard]] inline size_t simd_skip_horizontal_ws(const char* p, size_t pos, size_t len) noexcept
    VFE_PRE(p != nullptr || len == 0)
    VFE_PRE(pos <= len)
    VFE_POST(r, r >= pos && r <= len)
{
#if VFE_HAS_STD_SIMD
    using V = simd_detail::ByteVec;
    constexpr size_t W = V::size();
    const V sp(static_cast<uint8_t>(' '));
    const V tab(static_cast<uint8_t>('\t'));
    const V vt(static_cast<uint8_t>('\v'));
    const V ff(static_cast<uint8_t>('\f'));
    const auto* bytes = reinterpret_cast<const uint8_t*>(p);

    while (pos + W <= len) {
        V v(bytes + pos, simd_detail::kUnaligned);
        auto ws = (v == sp) || (v == tab) || (v == vt) || (v == ff);
        auto non_ws = !ws;
        if (simd_detail::stdx::any_of(non_ws))
            return pos + static_cast<size_t>(simd_detail::stdx::find_first_set(non_ws));
        pos += W;
    }
#endif
    while (pos < len) {
        char c = p[pos];
        if (c == ' ' || c == '\t' || c == '\v' || c == '\f') pos++;
        else break;
    }
    return pos;
}

/// Scans forward for the next `\n` or `\r` byte using std::simd.
[[nodiscard]] inline size_t simd_find_newline(const char* p, size_t pos, size_t len) noexcept
    VFE_PRE(p != nullptr || len == 0)
    VFE_PRE(pos <= len)
    VFE_POST(r, r >= pos && r <= len)
{
#if VFE_HAS_STD_SIMD
    using V = simd_detail::ByteVec;
    constexpr size_t W = V::size();
    const V lf(static_cast<uint8_t>('\n'));
    const V cr(static_cast<uint8_t>('\r'));
    const auto* bytes = reinterpret_cast<const uint8_t*>(p);

    while (pos + W <= len) {
        V v(bytes + pos, simd_detail::kUnaligned);
        auto nl = (v == lf) || (v == cr);
        if (simd_detail::stdx::any_of(nl))
            return pos + static_cast<size_t>(simd_detail::stdx::find_first_set(nl));
        pos += W;
    }
#endif
    while (pos < len && p[pos] != '\n' && p[pos] != '\r')
        pos++;
    return pos;
}

/// Scans forward inside a `/* ... */` block comment to find the index of `*/`,
/// returning `len` if unterminated.
[[nodiscard]] inline size_t simd_find_block_comment_end(const char* p, size_t pos, size_t len) noexcept
    VFE_PRE(p != nullptr || len == 0)
    VFE_PRE(pos <= len)
    VFE_POST(r, r >= pos && r <= len)
{
#if VFE_HAS_STD_SIMD
    using V = simd_detail::ByteVec;
    constexpr size_t W = V::size();
    const V star(static_cast<uint8_t>('*'));
    const auto* bytes = reinterpret_cast<const uint8_t*>(p);

    while (pos + W < len) {
        V v(bytes + pos, simd_detail::kUnaligned);
        auto m = (v == star);
        if (simd_detail::stdx::any_of(m)) {
            size_t idx = pos + static_cast<size_t>(simd_detail::stdx::find_first_set(m));
            if (idx + 1 < len && p[idx + 1] == '/')
                return idx;
            pos = idx + 1;
        } else {
            pos += W;
        }
    }
#endif
    while (pos + 1 < len) {
        if (p[pos] == '*' && p[pos + 1] == '/')
            return pos;
        pos++;
    }
    return len;
}

/// Skips SystemVerilog simple identifier characters (`[A-Za-z0-9_$]`) using std::simd.
[[nodiscard]] inline size_t simd_skip_identifier(const char* p, size_t pos, size_t len) noexcept
    VFE_PRE(p != nullptr || len == 0)
    VFE_PRE(pos <= len)
    VFE_POST(r, r >= pos && r <= len)
{
#if VFE_HAS_STD_SIMD
    using V = simd_detail::ByteVec;
    constexpr size_t W = V::size();
    const V a_lo(static_cast<uint8_t>('a')), z_hi(static_cast<uint8_t>('z'));
    const V A_lo(static_cast<uint8_t>('A')), Z_hi(static_cast<uint8_t>('Z'));
    const V d0(static_cast<uint8_t>('0')), d9(static_cast<uint8_t>('9'));
    const V us(static_cast<uint8_t>('_')), dl(static_cast<uint8_t>('$'));
    const auto* bytes = reinterpret_cast<const uint8_t*>(p);

    while (pos + W <= len) {
        V v(bytes + pos, simd_detail::kUnaligned);
        auto ok = ((v >= a_lo) && (v <= z_hi)) ||
                  ((v >= A_lo) && (v <= Z_hi)) ||
                  ((v >= d0) && (v <= d9)) ||
                  (v == us) || (v == dl);
        auto stop = !ok;
        if (simd_detail::stdx::any_of(stop))
            return pos + static_cast<size_t>(simd_detail::stdx::find_first_set(stop));
        pos += W;
    }
#endif
    while (pos < len) {
        unsigned char c = static_cast<unsigned char>(p[pos]);
        if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
            (c >= '0' && c <= '9') || c == '_' || c == '$') {
            pos++;
        } else {
            break;
        }
    }
    return pos;
}

/// Scans forward inside a SystemVerilog string literal for the next special byte
/// (`"`, `\`, `\0`, and for non-triple strings `\n` or `\r`) using std::simd.
[[nodiscard]] inline size_t simd_find_string_special(const char* p, size_t pos, size_t len,
                                                     [[maybe_unused]] bool triple) noexcept
    VFE_PRE(p != nullptr || len == 0)
    VFE_PRE(pos <= len)
    VFE_POST(r, r >= pos && r <= len)
{
#if VFE_HAS_STD_SIMD
    using V = simd_detail::ByteVec;
    constexpr size_t W = V::size();
    const V dq(static_cast<uint8_t>('"'));
    const V bs(static_cast<uint8_t>('\\'));
    const V nul(static_cast<uint8_t>('\0'));
    const V lf(static_cast<uint8_t>('\n'));
    const V cr(static_cast<uint8_t>('\r'));
    const auto* bytes = reinterpret_cast<const uint8_t*>(p);

    if (triple) {
        while (pos + W <= len) {
            V v(bytes + pos, simd_detail::kUnaligned);
            auto m = (v == dq) || (v == bs) || (v == nul);
            if (simd_detail::stdx::any_of(m))
                return pos + static_cast<size_t>(simd_detail::stdx::find_first_set(m));
            pos += W;
        }
    } else {
        while (pos + W <= len) {
            V v(bytes + pos, simd_detail::kUnaligned);
            auto m = (v == dq) || (v == bs) || (v == nul) || (v == lf) || (v == cr);
            if (simd_detail::stdx::any_of(m))
                return pos + static_cast<size_t>(simd_detail::stdx::find_first_set(m));
            pos += W;
        }
    }
#endif
    while (pos < len) {
        char c = p[pos];
        if (c == '"' || c == '\\' || c == '\0' || (!triple && (c == '\n' || c == '\r')))
            return pos;
        pos++;
    }
    return len;
}

/// Scans forward in a UTF-8 string for the first byte requiring JSON escaping
/// (`< 0x20`, `"`, or `\`) using std::simd.
[[nodiscard]] inline size_t simd_find_json_escape(const char* p, size_t pos, size_t len) noexcept
    VFE_PRE(p != nullptr || len == 0)
    VFE_PRE(pos <= len)
    VFE_POST(r, r >= pos && r <= len)
{
#if VFE_HAS_STD_SIMD
    using V = simd_detail::ByteVec;
    constexpr size_t W = V::size();
    const V ctrl(static_cast<uint8_t>(0x20));
    const V dq(static_cast<uint8_t>('"'));
    const V bs(static_cast<uint8_t>('\\'));
    const auto* bytes = reinterpret_cast<const uint8_t*>(p);

    while (pos + W <= len) {
        V v(bytes + pos, simd_detail::kUnaligned);
        auto m = (v < ctrl) || (v == dq) || (v == bs);
        if (simd_detail::stdx::any_of(m))
            return pos + static_cast<size_t>(simd_detail::stdx::find_first_set(m));
        pos += W;
    }
#endif
    while (pos < len) {
        uint8_t c = static_cast<uint8_t>(p[pos]);
        if (c < 0x20u || c == '"' || c == '\\')
            return pos;
        pos++;
    }
    return len;
}

/// Computes the 8-bit Cap'n Proto packed-word nonzero byte bitmask using std::simd.
[[nodiscard]] inline uint8_t simd_compute_capnp_tag(const uint8_t* word) noexcept
    VFE_PRE(word != nullptr)
{
#if VFE_HAS_STD_SIMD
    using V8 = simd_detail::Byte8Vec;
    V8 v(word, simd_detail::kUnaligned);
    const V8 zero(static_cast<uint8_t>(0));
    auto nz = (v != zero);
    if (simd_detail::stdx::none_of(nz))
        return 0;
    if (simd_detail::stdx::all_of(nz))
        return 0xFFu;
    uint8_t tag = 0;
    for (size_t b = 0; b < 8; ++b) {
        if (nz[b]) tag |= static_cast<uint8_t>(1u << b);
    }
    return tag;
#else
    uint64_t w;
    std::memcpy(&w, word, 8);
    if (w == 0ULL) return 0;
    uint8_t tag = 0;
    for (int b = 0; b < 8; ++b) {
        if (word[b] != 0) tag |= static_cast<uint8_t>(1u << b);
    }
    return tag;
#endif
}

/// Counts consecutive all-zero 64-bit Cap'n Proto words (up to `max_words`) using std::simd.
[[nodiscard]] inline size_t simd_count_zero_words(const uint8_t* base, size_t max_words) noexcept
    VFE_PRE(base != nullptr || max_words == 0)
    VFE_POST(r, r <= max_words)
{
    size_t count = 0;
#if VFE_HAS_STD_SIMD
    using VU64 = simd_detail::U64Vec;
    constexpr size_t W = VU64::size();
    const VU64 zero(static_cast<uint64_t>(0));
    while (count + W <= max_words) {
        alignas(32) uint64_t tmp[W];
        std::memcpy(tmp, base + count * 8, W * sizeof(uint64_t));
        VU64 v(tmp, simd_detail::kUnaligned);
        auto nz = (v != zero);
        if (simd_detail::stdx::any_of(nz))
            return count + static_cast<size_t>(simd_detail::stdx::find_first_set(nz));
        count += W;
    }
#endif
    while (count < max_words) {
        uint64_t w;
        std::memcpy(&w, base + count * 8, 8);
        if (w != 0ULL) break;
        ++count;
    }
    return count;
}

/// Checks whether any 64-bit word in `words` is nonzero using std::simd (for wide SVInt unknowns).
[[nodiscard]] inline bool simd_any_nonzero_u64(std::span<const uint64_t> words) noexcept {
    size_t i = 0;
    const size_t n = words.size();
#if VFE_HAS_STD_SIMD
    using VU64 = simd_detail::U64Vec;
    constexpr size_t W = VU64::size();
    const VU64 zero(static_cast<uint64_t>(0));
    while (i + W <= n) {
        VU64 v(words.data() + i, simd_detail::kUnaligned);
        if (simd_detail::stdx::any_of(v != zero))
            return true;
        i += W;
    }
#endif
    for (; i < n; ++i) {
        if (words[i] != 0ULL) return true;
    }
    return false;
}

} // namespace vfe::util
