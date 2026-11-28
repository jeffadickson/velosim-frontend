#pragma once

#include <cstdint>
#include <optional>
#include <string_view>

#include "slang/parsing/token_kind.g.hpp"
#include "slang/syntax/syntax_kind.g.hpp"

namespace slang::parsing {

enum class LanguageVersion : uint8_t {
    V1364_2005,
    V1800_2017,
    V1800_2023,
};

enum class KeywordVersion : uint8_t {
    V1364_1995 = 0,
    V1364_2001NoConfig = 1,
    V1364_2001 = 2,
    V1364_2005 = 3,
    V1800_2005 = 4,
    V1800_2009 = 5,
    V1800_2012 = 6,
    V1800_2017 = 7,
    V1800_2023 = 8,
};

struct LexerFacts {
    static std::optional<LanguageVersion> parse_language_version(std::string_view text) noexcept;
    static KeywordVersion get_default_keyword_version(LanguageVersion lang) noexcept;
    static std::optional<KeywordVersion> get_keyword_version(std::string_view text) noexcept;
    static TokenKind get_system_keyword_kind(std::string_view text) noexcept;
    static syntax::SyntaxKind get_directive_kind(std::string_view directive,
                                                 bool enable_legacy_protect) noexcept;
    static std::optional<TokenKind> lookup_keyword(std::string_view text,
                                                   KeywordVersion version) noexcept;
    static bool is_keyword(TokenKind kind) noexcept;
    static std::string_view get_token_kind_text(TokenKind kind) noexcept;
    static std::string_view get_fixed_text(TokenKind kind) noexcept;
    static std::string_view get_fixed_text_quoted_json(TokenKind kind) noexcept;
};

} // namespace slang::parsing
