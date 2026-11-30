#pragma once

#include <cstdint>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#include "slang/diagnostics/diagnostics.hpp"
#include "slang/parsing/lexer_facts.hpp"
#include "slang/parsing/token.hpp"
#include "slang/text/source_location.hpp"
#include "slang/util/arena.hpp"

namespace slang::parsing {

struct LexerOptions {
    uint32_t max_errors = 16;
    LanguageVersion language_version = LanguageVersion::V1800_2017;
    bool enable_legacy_protect = false;
    bool allow_macro_trailing_space = false;
};

/// Zero-copy SystemVerilog lexer backed by std::string_view and Arena.
class Lexer {
public:
    Lexer(text::BufferID buffer_id, std::string_view source, util::Arena& arena,
          diagnostics::Diagnostics& diagnostics, LexerOptions options = {},
          size_t start_pos = 0);

    text::BufferID buffer_id() const noexcept { return buffer_id_; }
    size_t position() const noexcept { return pos_; }
    const LexerOptions& options() const noexcept { return options_; }
    void set_file_path_mode(bool enable) noexcept { file_path_mode_ = enable; }

    Token lex();
    Token lex(KeywordVersion keyword_version);
    Token lex_include_file_name();
    bool is_next_token_on_same_line(bool allow_directives = false, bool after_continuation = false) const noexcept;
    std::pair<std::string_view, Token> lex_disabled_branch();

    static bool concatenate_tokens(util::Arena& arena, LexerOptions options,
                                   KeywordVersion keyword_version, const Token& left,
                                   const Token& right, std::vector<Token>& results);

    static Token stringify(util::Arena& arena, LexerOptions options, const Token& start_token,
                           std::span<const Token> body_tokens, const Token* end_token);

    static void split_tokens(util::Arena& arena, LexerOptions options,
                             KeywordVersion keyword_version, const Token& source_token,
                             size_t offset, diagnostics::Diagnostics& diagnostics,
                             std::vector<Token>& results);

private:
    char peek(size_t offset = 0) const noexcept {
        return pos_ + offset < source_.size() ? source_[pos_ + offset] : '\0';
    }

    bool at_end() const noexcept { return pos_ >= source_.size(); }

    void advance(size_t n = 1) noexcept {
        pos_ = pos_ + n < source_.size() ? pos_ + n : source_.size();
    }

    bool consume(char expected) noexcept {
        if (pos_ < source_.size() && source_[pos_] == expected) {
            pos_++;
            return true;
        }
        return false;
    }

    std::string_view lexeme() const noexcept {
        return source_.substr(mark_pos_, pos_ - mark_pos_);
    }

    void add_diag(diagnostics::DiagCode code, size_t offset);

    Token create(TokenKind kind);
    Token create_fixed(TokenKind kind, std::string_view text);
    Token create_with_value(TokenKind kind, TokenValue val, NumericTokenFlags flags = {});
    Token create_with_raw_and_value(TokenKind kind, std::string_view raw, TokenValue val,
                                    NumericTokenFlags flags = {});

    void lex_trivia(bool stop_after_newline);
    Token lex_token(KeywordVersion keyword_version);
    void scan_identifier() noexcept;
    Token lex_dollar_sign();
    Token lex_directive();
    Token lex_escape_sequence(bool is_macro_name);
    Token lex_string_literal();
    Token lex_apostrophe();
    Token lex_numeric_literal();
    std::optional<numeric::TimeUnit> lex_time_unit() noexcept;
    static std::optional<LiteralBase> literal_base_from_char(char c) noexcept;

    text::BufferID buffer_id_;
    std::string_view source_;
    util::Arena& arena_;
    diagnostics::Diagnostics& diagnostics_;
    LexerOptions options_;
    size_t pos_ = 0;
    size_t mark_pos_ = 0;
    std::vector<Trivia> trivia_buf_;
    uint32_t error_count_ = 0;
    bool file_path_mode_ = false;
};

} // namespace slang::parsing
