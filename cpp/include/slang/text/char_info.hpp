#pragma once

#include <array>
#include <cstdint>

namespace slang::text {

namespace detail {

inline constexpr uint8_t kIdentStart = 1u << 0;
inline constexpr uint8_t kIdentCont  = 1u << 1;
inline constexpr uint8_t kDecDigit   = 1u << 2;
inline constexpr uint8_t kHexDigit   = 1u << 3;
inline constexpr uint8_t kOctDigit   = 1u << 4;
inline constexpr uint8_t kBinDigit   = 1u << 5;
inline constexpr uint8_t kHWhitespace = 1u << 6;
inline constexpr uint8_t kNewline    = 1u << 7;

inline constexpr auto kCharFlags = []() constexpr {
    std::array<uint8_t, 256> t{};
    for (int c = 'a'; c <= 'z'; c++)
        t[c] |= kIdentStart | kIdentCont;
    for (int c = 'A'; c <= 'Z'; c++)
        t[c] |= kIdentStart | kIdentCont;
    t['_'] |= kIdentStart | kIdentCont;
    t['$'] |= kIdentCont;
    for (int c = '0'; c <= '9'; c++)
        t[c] |= kIdentCont | kDecDigit | kHexDigit;
    for (int c = 'a'; c <= 'f'; c++)
        t[c] |= kHexDigit;
    for (int c = 'A'; c <= 'F'; c++)
        t[c] |= kHexDigit;
    for (int c = '0'; c <= '7'; c++)
        t[c] |= kOctDigit;
    t['0'] |= kBinDigit;
    t['1'] |= kBinDigit;
    t[' '] |= kHWhitespace;
    t['\t'] |= kHWhitespace;
    t['\v'] |= kHWhitespace;
    t['\f'] |= kHWhitespace;
    t['\r'] |= kNewline;
    t['\n'] |= kNewline;
    return t;
}();

} // namespace detail

inline constexpr bool is_identifier_start(char c) noexcept {
    return (detail::kCharFlags[static_cast<uint8_t>(c)] & detail::kIdentStart) != 0;
}

inline constexpr bool is_identifier_char(char c) noexcept {
    return (detail::kCharFlags[static_cast<uint8_t>(c)] & detail::kIdentCont) != 0;
}

inline constexpr bool is_decimal_digit(char c) noexcept {
    return (detail::kCharFlags[static_cast<uint8_t>(c)] & detail::kDecDigit) != 0;
}

inline constexpr bool is_hex_digit(char c) noexcept {
    return (detail::kCharFlags[static_cast<uint8_t>(c)] & detail::kHexDigit) != 0;
}

inline constexpr bool is_octal_digit(char c) noexcept {
    return (detail::kCharFlags[static_cast<uint8_t>(c)] & detail::kOctDigit) != 0;
}

inline constexpr bool is_binary_digit(char c) noexcept {
    return (detail::kCharFlags[static_cast<uint8_t>(c)] & detail::kBinDigit) != 0;
}

inline constexpr bool is_logic_digit(char c) noexcept {
    return c == 'x' || c == 'X' || c == 'z' || c == 'Z' || c == '?';
}

inline constexpr bool is_horizontal_whitespace(char c) noexcept {
    return (detail::kCharFlags[static_cast<uint8_t>(c)] & detail::kHWhitespace) != 0;
}

inline constexpr bool is_newline(char c) noexcept {
    return (detail::kCharFlags[static_cast<uint8_t>(c)] & detail::kNewline) != 0;
}

inline constexpr bool is_whitespace(char c) noexcept {
    return (detail::kCharFlags[static_cast<uint8_t>(c)] & (detail::kHWhitespace | detail::kNewline)) != 0;
}

inline constexpr bool is_printable_ascii(char c) noexcept {
    auto u = static_cast<uint8_t>(c);
    return u >= 0x20 && u <= 0x7E;
}

inline constexpr bool is_ascii(char c) noexcept {
    return static_cast<uint8_t>(c) < 0x80;
}

inline constexpr bool is_valid_escaped_id_char(char c) noexcept {
    auto u = static_cast<uint8_t>(c);
    return u >= 0x21 && u <= 0x7E;
}

inline constexpr uint8_t hex_digit_value(char c) noexcept {
    if (c >= '0' && c <= '9') return static_cast<uint8_t>(c - '0');
    if (c >= 'a' && c <= 'f') return static_cast<uint8_t>(c - 'a' + 10);
    if (c >= 'A' && c <= 'F') return static_cast<uint8_t>(c - 'A' + 10);
    return 0;
}

} // namespace slang::text
