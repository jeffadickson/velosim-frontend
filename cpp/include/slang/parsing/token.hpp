#pragma once

#include <cstdint>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <vector>

#include "slang/numeric/sv_int.hpp"
#include "slang/numeric/time.hpp"
#include "slang/parsing/token_kind.g.hpp"
#include "slang/syntax/syntax_kind.g.hpp"
#include "slang/text/source_location.hpp"
#include "slang/util/arena.hpp"

namespace slang::syntax {
struct SyntaxNode;
}

namespace slang::parsing {

struct Token;

enum class LiteralBase : uint8_t {
    Binary = 0,
    Octal = 1,
    Decimal = 2,
    Hex = 3,
};

struct NumericTokenFlags {
    uint8_t raw = 0;

    constexpr bool has_base() const noexcept { return (raw & 0x04) != 0; }
    constexpr LiteralBase base() const noexcept { return static_cast<LiteralBase>(raw & 0x03); }
    constexpr bool is_signed() const noexcept { return (raw & 0x08) != 0; }
    constexpr bool has_unit() const noexcept { return (raw & 0x80) != 0; }
    constexpr numeric::TimeUnit unit() const noexcept {
        return static_cast<numeric::TimeUnit>((raw >> 4) & 0x07);
    }
    constexpr bool out_of_range() const noexcept { return has_unit() && false; }

    bool is_out_of_range = false;

    static constexpr NumericTokenFlags with_base(LiteralBase b, bool is_signed) noexcept {
        NumericTokenFlags f;
        f.raw = static_cast<uint8_t>(static_cast<uint8_t>(b) | 0x04 | (is_signed ? 0x08 : 0));
        return f;
    }

    static constexpr NumericTokenFlags with_unit(numeric::TimeUnit u, bool oor = false) noexcept {
        NumericTokenFlags f;
        f.raw = static_cast<uint8_t>(0x80 | ((static_cast<uint8_t>(u) & 0x07) << 4));
        f.is_out_of_range = oor;
        return f;
    }
};

enum class TokenValueKind : uint8_t {
    None,
    Text,
    Int,
    Real,
    Bit,
    Base,
    Time,
    SystemName,
    Directive,
};

struct TokenValue {
    TokenValueKind kind = TokenValueKind::None;
    union {
        struct {
            const char* ptr;
            size_t len;
        } text;
        numeric::SVIntStorage integer;
        double real;
        numeric::Logic bit;
        struct {
            LiteralBase base;
            bool is_signed;
        } base_info;
        struct {
            double value;
            numeric::TimeUnit unit;
        } time;
        KnownSystemName system_name;
        syntax::SyntaxKind directive;
    };

    constexpr TokenValue() noexcept : kind(TokenValueKind::None), real(0.0) {}

    static constexpr TokenValue none() noexcept { return TokenValue{}; }

    static constexpr TokenValue make_text(std::string_view sv) noexcept {
        TokenValue v;
        v.kind = TokenValueKind::Text;
        v.text = {sv.data(), sv.size()};
        return v;
    }

    static constexpr TokenValue make_int(const numeric::SVIntStorage& s) noexcept {
        TokenValue v;
        v.kind = TokenValueKind::Int;
        v.integer = s;
        return v;
    }

    static constexpr TokenValue make_real(double d) noexcept {
        TokenValue v;
        v.kind = TokenValueKind::Real;
        v.real = d;
        return v;
    }

    static constexpr TokenValue make_bit(numeric::Logic b) noexcept {
        TokenValue v;
        v.kind = TokenValueKind::Bit;
        v.bit = b;
        return v;
    }

    static constexpr TokenValue make_base(LiteralBase b, bool is_signed) noexcept {
        TokenValue v;
        v.kind = TokenValueKind::Base;
        v.base_info = {b, is_signed};
        return v;
    }

    static constexpr TokenValue make_time(double val, numeric::TimeUnit unit) noexcept {
        TokenValue v;
        v.kind = TokenValueKind::Time;
        v.time = {val, unit};
        return v;
    }

    static constexpr TokenValue make_system_name(KnownSystemName name) noexcept {
        TokenValue v;
        v.kind = TokenValueKind::SystemName;
        v.system_name = name;
        return v;
    }

    static constexpr TokenValue make_directive(syntax::SyntaxKind dir) noexcept {
        TokenValue v;
        v.kind = TokenValueKind::Directive;
        v.directive = dir;
        return v;
    }
};

enum class TriviaPayloadKind : uint8_t {
    RawText,
    SkippedTokens,
    Syntax,
};

struct Trivia {
    TriviaKind kind = TriviaKind::Unknown;
    TriviaPayloadKind payload_kind = TriviaPayloadKind::RawText;
    /// 1..16 = N ASCII spaces, 17 = '\t', 18 = '\n', 19 = '\r', 20 = '\r\n', 0 = other.
    uint8_t fast_text_id = 0;
    bool has_explicit_loc = false;
    text::SourceLocation explicit_loc{};
    union {
        struct {
            const char* ptr;
            size_t len;
        } raw;
        struct {
            const Token* ptr;
            size_t len;
        } tokens;
        const syntax::SyntaxNode* syntax;
    };

    constexpr Trivia() noexcept : raw{nullptr, 0} {}

    static constexpr Trivia from_text(TriviaKind k, std::string_view sv, uint8_t fast_id = 0) noexcept {
        Trivia t;
        t.kind = k;
        t.payload_kind = TriviaPayloadKind::RawText;
        t.fast_text_id = fast_id;
        t.raw = {sv.data(), sv.size()};
        return t;
    }

    static Trivia from_whitespace(std::string_view sv) noexcept;
    static Trivia from_newline(bool is_cr, bool has_lf) noexcept;

    static constexpr Trivia from_skipped_tokens(std::span<const Token> toks) noexcept;

    static constexpr Trivia from_directive(const syntax::SyntaxNode* node) noexcept {
        Trivia t;
        t.kind = TriviaKind::Directive;
        t.payload_kind = TriviaPayloadKind::Syntax;
        t.syntax = node;
        return t;
    }

    static constexpr Trivia from_skipped_syntax(const syntax::SyntaxNode* node) noexcept {
        Trivia t;
        t.kind = TriviaKind::SkippedSyntax;
        t.payload_kind = TriviaPayloadKind::Syntax;
        t.syntax = node;
        return t;
    }

    static std::span<const Trivia> make_span(util::Arena& arena, const std::vector<Trivia>& buf);

    Trivia with_location(text::SourceLocation loc) const noexcept {
        if (payload_kind != TriviaPayloadKind::RawText)
            return *this;
        Trivia copy = *this;
        copy.has_explicit_loc = true;
        copy.explicit_loc = loc;
        return copy;
    }

    std::string_view raw_text() const noexcept {
        return payload_kind == TriviaPayloadKind::RawText
            ? std::string_view(raw.ptr, raw.len)
            : std::string_view{};
    }

    std::span<const Token> skipped_tokens() const noexcept;

    const syntax::SyntaxNode* syntax_node() const noexcept {
        return payload_kind == TriviaPayloadKind::Syntax ? syntax : nullptr;
    }

    std::optional<text::SourceLocation> get_explicit_location() const noexcept;
    std::string to_text() const;
};

struct Token {
    TokenKind kind = TokenKind::Unknown;
    bool missing = false;
    NumericTokenFlags numeric_flags{};
    text::SourceLocation location{};
    std::string_view raw_text{};
    std::span<const Trivia> trivia{};
    TokenValue value{};

    constexpr Token() noexcept = default;

    constexpr Token(TokenKind k, std::string_view raw, text::SourceLocation loc,
                    std::span<const Trivia> tr = {}, bool is_missing = false,
                    TokenValue val = {}, NumericTokenFlags flags = {}) noexcept
        : kind(k), missing(is_missing), numeric_flags(flags), location(loc),
          raw_text(raw), trivia(tr), value(val) {}

    static constexpr Token empty() noexcept { return Token{}; }

    static constexpr Token create_missing(TokenKind k, text::SourceLocation loc) noexcept {
        return Token(k, {}, loc, {}, true);
    }

    constexpr Token with_value(TokenValue v) const noexcept {
        Token t = *this;
        t.value = v;
        return t;
    }

    constexpr Token with_numeric_flags(NumericTokenFlags f) const noexcept {
        Token t = *this;
        t.numeric_flags = f;
        return t;
    }

    constexpr Token with_trivia(std::span<const Trivia> tr) const noexcept {
        Token t = *this;
        t.trivia = tr;
        return t;
    }

    constexpr Token with_location(text::SourceLocation loc) const noexcept {
        Token t = *this;
        t.location = loc;
        return t;
    }

    constexpr bool is_empty() const noexcept {
        return kind == TokenKind::Unknown && raw_text.empty() && trivia.empty();
    }

    constexpr bool is_valid() const noexcept { return !is_empty(); }

    constexpr std::string_view value_text() const noexcept {
        return value.kind == TokenValueKind::Text
            ? std::string_view(value.text.ptr, value.text.len)
            : raw_text;
    }

    std::optional<numeric::SVInt> int_value() const {
        if (value.kind == TokenValueKind::Int)
            return numeric::SVInt::from_storage(value.integer);
        return std::nullopt;
    }

    constexpr std::optional<double> real_value() const noexcept {
        if (value.kind == TokenValueKind::Real) return value.real;
        if (value.kind == TokenValueKind::Time) return value.time.value;
        return std::nullopt;
    }

    constexpr std::optional<numeric::Logic> bit_value() const noexcept {
        if (value.kind == TokenValueKind::Bit) return value.bit;
        return std::nullopt;
    }

    constexpr syntax::SyntaxKind directive_kind() const noexcept {
        return value.kind == TokenValueKind::Directive
            ? value.directive
            : syntax::SyntaxKind::Unknown;
    }

    constexpr text::SourceRange range() const noexcept {
        return {location, location + static_cast<uint32_t>(raw_text.size())};
    }

    bool is_on_same_line() const noexcept {
        for (const auto& t : trivia) {
            if (t.kind == TriviaKind::EndOfLine)
                return false;
        }
        return true;
    }

    std::string to_full_string() const;
};

inline constexpr Trivia Trivia::from_skipped_tokens(std::span<const Token> toks) noexcept {
    Trivia t;
    t.kind = TriviaKind::SkippedTokens;
    t.payload_kind = TriviaPayloadKind::SkippedTokens;
    t.tokens = {toks.data(), toks.size()};
    return t;
}

inline std::span<const Token> Trivia::skipped_tokens() const noexcept {
    return payload_kind == TriviaPayloadKind::SkippedTokens
        ? std::span<const Token>(tokens.ptr, tokens.len)
        : std::span<const Token>{};
}

static_assert(std::is_trivially_destructible_v<Trivia>);
static_assert(std::is_trivially_destructible_v<Token>);

/// Static pre-quoted UTF-8 text table for Trivia::fast_text_id (1..20).
std::string_view fast_trivia_quoted_json(uint8_t fast_id) noexcept;

} // namespace slang::parsing
