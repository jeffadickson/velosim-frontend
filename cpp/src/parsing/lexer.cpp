#include "slang/parsing/lexer.hpp"

#include <algorithm>
#include <bit>
#include <cmath>
#include <cstdlib>

#include "slang/parsing/number_parser.hpp"
#include "slang/text/char_info.hpp"

namespace slang::parsing {

using namespace text;
using namespace diagnostics;

namespace {

inline numeric::SVIntStorage parse_decimal_fast_storage(std::string_view span, util::Arena& arena) {
    uint64_t acc = 0;
    int count = 0;
    bool overflow = false;
    for (char c : span) {
        if (c == '_') continue;
        if (c < '0' || c > '9') continue;
        if (count < 19) {
            acc = acc * 10 + static_cast<uint64_t>(c - '0');
            count++;
        } else {
            overflow = true;
            break;
        }
    }
    if (!overflow) {
        numeric::SVIntStorage s;
        uint32_t used = (count == 0 || acc == 0) ? 1u : static_cast<uint32_t>(std::bit_width(acc));
        s.bit_width = std::max<uint32_t>(32u, used);
        s.is_signed = true;
        s.has_unknown = false;
        s.is_single_word = true;
        s.inline_.val = acc;
        s.inline_.unk = 0;
        return s;
    }
    return NumberParser::parse_simple_decimal(span).to_storage(arena);
}

} // namespace

Lexer::Lexer(BufferID buffer_id, std::string_view source, util::Arena& arena,
             Diagnostics& diagnostics, LexerOptions options, size_t start_pos)
    : buffer_id_(buffer_id), source_(source), arena_(arena), diagnostics_(diagnostics),
      options_(options), pos_(start_pos), mark_pos_(start_pos) {
    trivia_buf_.reserve(8);
    if (start_pos == 0) {
        if (source_.size() >= 2) {
            auto b0 = static_cast<uint8_t>(source_[0]);
            auto b1 = static_cast<uint8_t>(source_[1]);
            if ((b0 == 0xFF && b1 == 0xFE) || (b0 == 0xFE && b1 == 0xFF)) {
                error_count_++;
                add_diag(DiagCode::UnicodeBOM, 0);
                pos_ = 2;
                mark_pos_ = 2;
            } else if (source_.size() >= 3 && b0 == 0xEF && b1 == 0xBB &&
                       static_cast<uint8_t>(source_[2]) == 0xBF) {
                pos_ = 3;
                mark_pos_ = 3;
            }
        }
    }
}

Token Lexer::lex() {
    return lex(LexerFacts::get_default_keyword_version(options_.language_version));
}

Token Lexer::lex(KeywordVersion keyword_version) {
    trivia_buf_.clear();
    lex_trivia(false);

    mark_pos_ = pos_;
    Token token = lex_token(keyword_version);

    if (token.kind != TokenKind::EndOfFile && error_count_ > options_.max_errors) {
        add_diag(DiagCode::TooManyLexerErrors, pos_);
        std::string_view rest = source_.substr(pos_);
        std::vector<Trivia> tr(token.trivia.begin(), token.trivia.end());
        if (!rest.empty())
            tr.push_back(Trivia::from_text(TriviaKind::DisabledText, rest));
        pos_ = source_.size();
        return Token(TokenKind::Unknown, token.raw_text, token.location,
                     arena_.copy_vec(tr));
    }

    return token;
}

Token Lexer::lex_include_file_name() {
    trivia_buf_.clear();
    lex_trivia(true);
    mark_pos_ = pos_;

    char c = peek(0);
    if (c == '"' || c == '<') {
        char close = c == '"' ? '"' : '>';
        advance(1);
        std::string val;
        while (!at_end()) {
            char ch = peek(0);
            if (ch == close) {
                advance(1);
                return create_with_value(TokenKind::IncludeFileName,
                                         TokenValue::make_text(arena_.copy_string(val)));
            }
            if (is_newline(ch)) {
                add_diag(DiagCode::ExpectedClosingQuote, pos_);
                return create_with_value(TokenKind::IncludeFileName,
                                         TokenValue::make_text(arena_.copy_string(val)));
            }
            val.push_back(ch);
            advance(1);
        }
        add_diag(DiagCode::ExpectedClosingQuote, pos_);
        return create_with_value(TokenKind::IncludeFileName,
                                 TokenValue::make_text(arena_.copy_string(val)));
    }

    return lex_token(LexerFacts::get_default_keyword_version(options_.language_version));
}

bool Lexer::is_next_token_on_same_line(bool allow_directives, bool after_continuation) const noexcept {
    const char* src = source_.data();
    size_t p = pos_;
    size_t len = source_.size();
    if (after_continuation) {
        while (p < len && is_horizontal_whitespace(src[p])) p++;
        if (p < len && src[p] == '\r') p++;
        if (p < len && src[p] == '\n') p++;
    }
    while (p < len) {
        char ch = src[p];
        if (ch == '\r' || ch == '\n') return false;
        if (is_horizontal_whitespace(ch)) { p++; continue; }
        if (ch == '/' && p + 1 < len && src[p + 1] == '/') {
            p += 2;
            while (p < len && !is_newline(src[p])) p++;
            if (allow_directives && p > 0 && src[p - 1] == '\\') {
                if (p < len && src[p] == '\r') p++;
                if (p < len && src[p] == '\n') p++;
            }
            continue;
        }
        if (ch == '/' && p + 1 < len && src[p + 1] == '*') {
            p += 2;
            while (p + 1 < len && !(src[p] == '*' && src[p + 1] == '/')) p++;
            p = (p + 1 < len) ? p + 2 : len;
            continue;
        }
        if (ch == '`') {
            if (allow_directives) return true;
            size_t start = p + 1;
            size_t end = start;
            if (end < len && src[end] == '\\') return true;
            while (end < len && is_identifier_char(src[end])) end++;
            auto name = source_.substr(start, end - start);
            return LexerFacts::get_directive_kind(name, options_.enable_legacy_protect) ==
                   syntax::SyntaxKind::MacroUsage;
        }
        return true;
    }
    return false;
}

std::pair<std::string_view, Token> Lexer::lex_disabled_branch() {
    const char* src = source_.data();
    size_t len = source_.size();
    size_t start = pos_;
    int nesting = 0;

    while (pos_ < len) {
        char c = src[pos_];
        if (c == '/' && pos_ + 1 < len && src[pos_ + 1] == '/') {
            pos_ += 2;
            while (pos_ < len && !is_newline(src[pos_])) pos_++;
            continue;
        }
        if (c == '/' && pos_ + 1 < len && src[pos_ + 1] == '*') {
            pos_ += 2;
            while (pos_ + 1 < len && !(src[pos_] == '*' && src[pos_ + 1] == '/')) pos_++;
            pos_ = (pos_ + 1 < len) ? pos_ + 2 : len;
            continue;
        }
        if (c == '"') {
            pos_++;
            while (pos_ < len) {
                char sc = src[pos_];
                if (sc == '\\' && pos_ + 1 < len) pos_ += 2;
                else if (sc == '"' || is_newline(sc)) {
                    if (sc == '"') pos_++;
                    break;
                } else {
                    pos_++;
                }
            }
            continue;
        }
        if (c == '`') {
            size_t dir_pos = pos_;
            size_t end = dir_pos + 1;
            while (end < len && is_identifier_char(src[end])) end++;
            auto kind = LexerFacts::get_directive_kind(
                source_.substr(dir_pos + 1, end - dir_pos - 1),
                options_.enable_legacy_protect);
            using SK = syntax::SyntaxKind;
            if (kind == SK::DefineDirective) {
                // Directives inside a `define body do not terminate a skipped `ifdef block (IEEE 1800 §22.5.1)
                pos_ = end;
                while (pos_ < len) {
                    char dc = src[pos_];
                    if (dc == '/' && pos_ + 1 < len && src[pos_ + 1] == '/') {
                        pos_ += 2;
                        while (pos_ < len && !is_newline(src[pos_])) pos_++;
                        if (pos_ > 0 && src[pos_ - 1] == '\\') {
                            if (pos_ < len && src[pos_] == '\r') pos_++;
                            if (pos_ < len && src[pos_] == '\n') pos_++;
                            continue;
                        }
                        break;
                    }
                    if (dc == '/' && pos_ + 1 < len && src[pos_ + 1] == '*') {
                        pos_ += 2;
                        while (pos_ + 1 < len && !(src[pos_] == '*' && src[pos_ + 1] == '/')) pos_++;
                        pos_ = (pos_ + 1 < len) ? pos_ + 2 : len;
                        continue;
                    }
                    if (dc == '\\') {
                        if (pos_ + 1 < len && src[pos_ + 1] == '\n') { pos_ += 2; continue; }
                        if (pos_ + 2 < len && src[pos_ + 1] == '\r' && src[pos_ + 2] == '\n') { pos_ += 3; continue; }
                        if (pos_ + 1 < len && src[pos_ + 1] == '\r') { pos_ += 2; continue; }
                    }
                    if (is_newline(dc)) { pos_++; break; }
                    pos_++;
                }
                continue;
            }
            if (kind == SK::IfDefDirective || kind == SK::IfNDefDirective) {
                nesting++;
                pos_ = end;
                continue;
            }
            if (kind == SK::EndIfDirective && nesting > 0) {
                nesting--;
                pos_ = end;
                continue;
            }
            if (nesting == 0 && (kind == SK::EndIfDirective || kind == SK::ElseDirective ||
                                 kind == SK::ElsIfDirective)) {
                std::string_view disabled = source_.substr(start, dir_pos - start);
                pos_ = end;
                mark_pos_ = dir_pos;
                trivia_buf_.clear();
                return {disabled, create_with_value(TokenKind::Directive,
                                                    TokenValue::make_directive(kind))};
            }
            pos_ = std::max(end, dir_pos + 1);
            continue;
        }
        pos_++;
    }

    std::string_view tail = source_.substr(start, pos_ - start);
    Token eof(TokenKind::EndOfFile, {}, SourceLocation{buffer_id_, static_cast<uint32_t>(pos_)});
    return {tail, eof};
}

bool Lexer::concatenate_tokens(util::Arena& arena, LexerOptions options,
                               KeywordVersion keyword_version, const Token& left,
                               const Token& right, std::vector<Token>& results) {
    if (left.raw_text.empty() || right.raw_text.empty())
        return false;
    std::string tmp;
    tmp.reserve(left.raw_text.size() + right.raw_text.size());
    tmp.append(left.raw_text);
    tmp.append(right.raw_text);
    std::string_view combined = arena.copy_string(tmp);

    Diagnostics diags;
    Lexer lexer(BufferID::placeholder(), combined, arena, diags, options);
    Token first = lexer.lex(keyword_version);
    if (first.kind == TokenKind::Unknown || first.raw_text.empty() || diags.has_errors())
        return false;

    auto loc = left.location;
    results.push_back(first.with_trivia(left.trivia).with_location(loc));
    loc = loc + static_cast<uint32_t>(first.raw_text.size());

    while (true) {
        Token tok = lexer.lex(keyword_version);
        if (tok.kind == TokenKind::EndOfFile) break;
        results.push_back(tok.with_location(loc));
        loc = loc + static_cast<uint32_t>(tok.raw_text.size());
    }
    return true;
}

Token Lexer::stringify(util::Arena& arena, LexerOptions options, const Token& start_token,
                       std::span<const Token> body_tokens, const Token* end_token) {
    std::string sb;
    bool triple = start_token.kind == TokenKind::MacroTripleQuote;
    sb += triple ? "\"\"\"" : "\"";

    auto append_trivia = [&](const Token& t) {
        for (const auto& tr : t.trivia) {
            if (tr.kind == TriviaKind::Whitespace || (triple && tr.kind == TriviaKind::EndOfLine))
                sb.append(tr.raw_text());
        }
    };

    for (const auto& cur : body_tokens) {
        append_trivia(cur);
        if (cur.kind == TokenKind::MacroEscapedQuote) {
            sb += "\\\"";
        } else if (cur.kind == TokenKind::StringLiteral) {
            auto raw = cur.raw_text;
            if (raw.starts_with("\"\"\"") && raw.size() >= 6) {
                sb += "\\\"\\\"\\\"";
                sb.append(raw.substr(3, raw.size() - 6));
                sb += "\\\"\\\"\\\"";
            } else if (raw.size() >= 2) {
                sb += "\\\"";
                sb.append(raw.substr(1, raw.size() - 2));
                sb += "\\\"";
            }
        } else if (cur.kind != TokenKind::EmptyMacroArgument) {
            sb.append(cur.raw_text);
        }
    }
    if (end_token)
        append_trivia(*end_token);
    sb += triple ? "\"\"\"" : "\"";

    std::string_view stored = arena.copy_string(sb);
    Diagnostics unused;
    Lexer lexer(BufferID::placeholder(), stored, arena, unused, options);
    Token tok = lexer.lex();
    return tok.with_trivia(start_token.trivia).with_location(start_token.location);
}

void Lexer::split_tokens(util::Arena& arena, LexerOptions options,
                         KeywordVersion keyword_version, const Token& source_token,
                         size_t offset, Diagnostics& diagnostics,
                         std::vector<Token>& results) {
    if (offset >= source_token.raw_text.size())
        return;
    std::string_view raw = source_token.raw_text.substr(offset);
    Lexer lexer(BufferID::placeholder(), raw, arena, diagnostics, options);
    auto loc = source_token.location + static_cast<uint32_t>(offset);
    while (true) {
        Token tok = lexer.lex(keyword_version);
        if (tok.kind == TokenKind::EndOfFile) break;
        results.push_back(tok.with_location(loc));
        loc = loc + static_cast<uint32_t>(tok.raw_text.size());
    }
}

void Lexer::add_diag(DiagCode code, size_t offset) {
    diagnostics_.add(code, SourceLocation{buffer_id_, static_cast<uint32_t>(offset)});
}

Token Lexer::create(TokenKind kind) {
    auto tr = Trivia::make_span(arena_, trivia_buf_);
    trivia_buf_.clear();
    auto fixed = LexerFacts::get_fixed_text(kind);
    std::string_view raw = !fixed.empty() ? fixed : lexeme();
    return Token(kind, raw, SourceLocation{buffer_id_, static_cast<uint32_t>(mark_pos_)}, tr);
}

Token Lexer::create_fixed(TokenKind kind, std::string_view text) {
    auto tr = Trivia::make_span(arena_, trivia_buf_);
    trivia_buf_.clear();
    return Token(kind, text, SourceLocation{buffer_id_, static_cast<uint32_t>(mark_pos_)}, tr);
}

Token Lexer::create_with_value(TokenKind kind, TokenValue val, NumericTokenFlags flags) {
    auto tr = Trivia::make_span(arena_, trivia_buf_);
    trivia_buf_.clear();
    auto fixed = LexerFacts::get_fixed_text(kind);
    std::string_view raw = !fixed.empty() ? fixed : lexeme();
    return Token(kind, raw, SourceLocation{buffer_id_, static_cast<uint32_t>(mark_pos_)},
                 tr, false, val, flags);
}

Token Lexer::create_with_raw_and_value(TokenKind kind, std::string_view raw, TokenValue val,
                                       NumericTokenFlags flags) {
    auto tr = Trivia::make_span(arena_, trivia_buf_);
    trivia_buf_.clear();
    return Token(kind, raw, SourceLocation{buffer_id_, static_cast<uint32_t>(mark_pos_)},
                 tr, false, val, flags);
}

void Lexer::lex_trivia(bool stop_after_newline) {
    const char* src = source_.data();
    size_t pos = pos_;
    const size_t len = source_.size();

    while (pos < len) {
        char c = src[pos];
        if (c == ' ' || c == '\t' || c == '\v' || c == '\f') {
            size_t start = pos++;
            while (pos < len) {
                char w = src[pos];
                if (w == ' ' || w == '\t' || w == '\v' || w == '\f') pos++;
                else break;
            }
            trivia_buf_.push_back(Trivia::from_whitespace({src + start, pos - start}));
        } else if (c == '\n') {
            pos++;
            trivia_buf_.push_back(Trivia::from_newline(false, true));
            if (stop_after_newline) { pos_ = pos; return; }
        } else if (c == '\r') {
            pos++;
            bool has_lf = pos < len && src[pos] == '\n';
            if (has_lf) pos++;
            trivia_buf_.push_back(Trivia::from_newline(true, has_lf));
            if (stop_after_newline) { pos_ = pos; return; }
        } else if (c == '/' && !file_path_mode_ && pos + 1 < len) {
            char next = src[pos + 1];
            if (next == '/') {
                size_t start = pos;
                pos += 2;
                while (pos < len && src[pos] != '\n' && src[pos] != '\r') pos++;
                trivia_buf_.push_back(Trivia::from_text(TriviaKind::LineComment, {src + start, pos - start}));
            } else if (next == '*') {
                size_t start = pos;
                pos += 2;
                bool terminated = false;
                while (pos + 1 < len) {
                    if (src[pos] == '*' && src[pos + 1] == '/') {
                        pos += 2;
                        terminated = true;
                        break;
                    }
                    pos++;
                }
                if (!terminated) {
                    pos = len;
                    add_diag(DiagCode::UnterminatedBlockComment, start);
                }
                trivia_buf_.push_back(Trivia::from_text(TriviaKind::BlockComment, {src + start, pos - start}));
            } else {
                pos_ = pos;
                return;
            }
        } else {
            pos_ = pos;
            return;
        }
    }
    pos_ = pos;
}

Token Lexer::lex_token(KeywordVersion keyword_version) {
    const char* src = source_.data();
    const size_t len = source_.size();
    if (pos_ >= len)
        return create_fixed(TokenKind::EndOfFile, {});

    char c = src[pos_++];
    switch (c) {
        case 'A': case 'B': case 'C': case 'D': case 'E': case 'F': case 'G': case 'H':
        case 'I': case 'J': case 'K': case 'L': case 'M': case 'N': case 'O': case 'P':
        case 'Q': case 'R': case 'S': case 'T': case 'U': case 'V': case 'W': case 'X':
        case 'Y': case 'Z': case '_':
        case 'a': case 'b': case 'c': case 'd': case 'e': case 'f': case 'g': case 'h':
        case 'i': case 'j': case 'k': case 'l': case 'm': case 'n': case 'o': case 'p':
        case 'q': case 'r': case 's': case 't': case 'u': case 'v': case 'w': case 'x':
        case 'y': case 'z': {
            size_t pos = pos_;
            while (pos < len && is_identifier_char(src[pos])) pos++;
            pos_ = pos;
            std::string_view span{src + mark_pos_, pos - mark_pos_};
            if (auto kw = LexerFacts::lookup_keyword(span, keyword_version))
                return create_fixed(*kw, LexerFacts::get_fixed_text(*kw));
            return create_fixed(TokenKind::Identifier, span);
        }
        case '0': case '1': case '2': case '3': case '4':
        case '5': case '6': case '7': case '8': case '9':
            pos_--;
            return lex_numeric_literal();
        case ';': return create_fixed(TokenKind::Semicolon, ";");
        case '(': return create_fixed(TokenKind::OpenParenthesis, "(");
        case ')': return create_fixed(TokenKind::CloseParenthesis, ")");
        case ',': return create_fixed(TokenKind::Comma, ",");
        case '[': return create_fixed(TokenKind::OpenBracket, "[");
        case ']': return create_fixed(TokenKind::CloseBracket, "]");
        case '{': return create_fixed(TokenKind::OpenBrace, "{");
        case '}': return create_fixed(TokenKind::CloseBrace, "}");
        case '.': return create_fixed(TokenKind::Dot, ".");
        case '?': return create_fixed(TokenKind::Question, "?");
        case '\0':
            error_count_++;
            add_diag(DiagCode::EmbeddedNull, mark_pos_);
            return create_fixed(TokenKind::Unknown, {"\0", 1});
        case '!':
            if (consume('=')) {
                if (consume('=')) return create(TokenKind::ExclamationDoubleEquals);
                if (consume('?')) return create(TokenKind::ExclamationEqualsQuestion);
                return create(TokenKind::ExclamationEquals);
            }
            return create(TokenKind::Exclamation);
        case '"': return lex_string_literal();
        case '#':
            if (consume('#')) return create(TokenKind::DoubleHash);
            if (peek(0) == '-' && peek(1) == '#') { advance(2); return create(TokenKind::HashMinusHash); }
            if (peek(0) == '=' && peek(1) == '#') { advance(2); return create(TokenKind::HashEqualsHash); }
            return create(TokenKind::Hash);
        case '$': return lex_dollar_sign();
        case '%': return consume('=') ? create(TokenKind::PercentEqual) : create(TokenKind::Percent);
        case '&':
            if (consume('&')) return consume('&') ? create(TokenKind::TripleAnd) : create(TokenKind::DoubleAnd);
            if (consume('=')) return create(TokenKind::AndEqual);
            return create(TokenKind::And);
        case '\'': return consume('{') ? create(TokenKind::ApostropheOpenBrace) : lex_apostrophe();
        case '*':
            if (consume('*')) return create(TokenKind::DoubleStar);
            if (consume('=')) return create(TokenKind::StarEqual);
            if (consume('>')) return create(TokenKind::StarArrow);
            return create(TokenKind::Star);
        case '+':
            if (consume('+')) return create(TokenKind::DoublePlus);
            if (peek(0) == '=' && peek(1) != '>') { advance(1); return create(TokenKind::PlusEqual); }
            if (consume(':')) return create(TokenKind::PlusColon);
            if (peek(0) == '/' && peek(1) == '-') { advance(2); return create(TokenKind::PlusDivMinus); }
            if (peek(0) == '%' && peek(1) == '-') { advance(2); return create(TokenKind::PlusModMinus); }
            return create(TokenKind::Plus);
        case '-':
            if (consume('-')) return create(TokenKind::DoubleMinus);
            if (peek(0) == '=' && peek(1) != '>') { advance(1); return create(TokenKind::MinusEqual); }
            if (consume(':')) return create(TokenKind::MinusColon);
            if (consume('>')) return consume('>') ? create(TokenKind::MinusDoubleArrow) : create(TokenKind::MinusArrow);
            return create(TokenKind::Minus);
        case '/': return consume('=') ? create(TokenKind::SlashEqual) : create(TokenKind::Slash);
        case ':':
            if (consume('=')) return create(TokenKind::ColonEquals);
            if (peek(0) == '/') {
                char after = peek(1);
                if (after == '/' || after == '*') return create(TokenKind::Colon);
                advance(1);
                return create(TokenKind::ColonSlash);
            }
            if (consume(':')) return create(TokenKind::DoubleColon);
            return create(TokenKind::Colon);
        case '<':
            if (consume('=')) return create(TokenKind::LessThanEquals);
            if (peek(0) == '-' && peek(1) == '>') { advance(2); return create(TokenKind::LessThanMinusArrow); }
            if (consume('<')) {
                if (peek(0) == '<') {
                    if (peek(1) == '=') { advance(2); return create(TokenKind::TripleLeftShiftEqual); }
                    advance(1);
                    return create(TokenKind::TripleLeftShift);
                }
                if (consume('=')) return create(TokenKind::LeftShiftEqual);
                return create(TokenKind::LeftShift);
            }
            return create(TokenKind::LessThan);
        case '=':
            if (consume('=')) {
                if (consume('=')) return create(TokenKind::TripleEquals);
                if (consume('?')) return create(TokenKind::DoubleEqualsQuestion);
                return create(TokenKind::DoubleEquals);
            }
            if (consume('>')) return create(TokenKind::EqualsArrow);
            return create(TokenKind::Equals);
        case '>':
            if (consume('=')) return create(TokenKind::GreaterThanEquals);
            if (consume('>')) {
                if (peek(0) == '>') {
                    if (peek(1) == '=') { advance(2); return create(TokenKind::TripleRightShiftEqual); }
                    advance(1);
                    return create(TokenKind::TripleRightShift);
                }
                if (consume('=')) return create(TokenKind::RightShiftEqual);
                return create(TokenKind::RightShift);
            }
            return create(TokenKind::GreaterThan);
        case '@': return consume('@') ? create(TokenKind::DoubleAt) : create(TokenKind::At);
        case '\\': return lex_escape_sequence(false);
        case '^':
            if (consume('~')) return create(TokenKind::XorTilde);
            if (consume('=')) return create(TokenKind::XorEqual);
            return create(TokenKind::Xor);
        case '`':
            if (consume('"')) {
                if (peek(0) == '"' && peek(1) == '"') { advance(2); return create(TokenKind::MacroTripleQuote); }
                return create(TokenKind::MacroQuote);
            }
            if (consume('`')) return create(TokenKind::MacroPaste);
            if (peek(0) == '\\' && peek(1) == '`' && peek(2) == '"') {
                advance(3);
                return create(TokenKind::MacroEscapedQuote);
            }
            return lex_directive();
        case '|':
            if (consume('|')) return create(TokenKind::DoubleOr);
            if (peek(0) == '-' && peek(1) == '>') { advance(2); return create(TokenKind::OrMinusArrow); }
            if (peek(0) == '=') {
                if (peek(1) == '>') { advance(2); return create(TokenKind::OrEqualsArrow); }
                advance(1);
                return create(TokenKind::OrEqual);
            }
            return create(TokenKind::Or);
        case '~':
            if (consume('&')) return create(TokenKind::TildeAnd);
            if (consume('|')) return create(TokenKind::TildeOr);
            if (consume('^')) return create(TokenKind::TildeXor);
            return create(TokenKind::Tilde);
        default:
            error_count_++;
            if (is_ascii(c)) {
                add_diag(DiagCode::NonPrintableChar, mark_pos_);
            } else {
                add_diag(DiagCode::UTF8Char, mark_pos_);
                while (!at_end() && !is_ascii(peek(0))) advance(1);
            }
            return create(TokenKind::Unknown);
    }
}

void Lexer::scan_identifier() noexcept {
    const char* src = source_.data();
    size_t pos = pos_;
    const size_t len = source_.size();
    while (pos < len && is_identifier_char(src[pos])) pos++;
    pos_ = pos;
}

Token Lexer::lex_dollar_sign() {
    scan_identifier();
    if (pos_ - mark_pos_ == 1) return create(TokenKind::Dollar);
    auto span = lexeme();
    auto sys_kw = LexerFacts::get_system_keyword_kind(span);
    if (sys_kw != TokenKind::Unknown) return create(sys_kw);
    return create_with_value(TokenKind::SystemIdentifier,
                             TokenValue::make_system_name(parse_known_system_name(span)));
}

Token Lexer::lex_directive() {
    if (consume('\\')) return lex_escape_sequence(true);
    scan_identifier();
    if (pos_ - mark_pos_ == 1) return create(TokenKind::Unknown);
    auto dir = LexerFacts::get_directive_kind(lexeme().substr(1), options_.enable_legacy_protect);
    return create_with_value(TokenKind::Directive, TokenValue::make_directive(dir));
}

Token Lexer::lex_escape_sequence(bool is_macro_name) {
    char c = peek(0);
    if (at_end() || is_whitespace(c)) {
        if (options_.allow_macro_trailing_space) {
            size_t off = 0;
            while (c == ' ' || c == '\t') c = peek(++off);
        }
        if (is_newline(c)) return create(TokenKind::LineContinuation);
        return create(TokenKind::Unknown);
    }
    while (!at_end() && is_valid_escaped_id_char(peek(0))) advance(1);
    if (is_macro_name)
        return create_with_value(TokenKind::Directive,
                                 TokenValue::make_directive(syntax::SyntaxKind::MacroUsage));
    return create_with_value(TokenKind::Identifier, TokenValue::make_text(lexeme().substr(1)));
}

Token Lexer::lex_string_literal() {
    bool triple = false;
    if (peek(0) == '"' && peek(1) == '"') {
        if (options_.language_version < LanguageVersion::V1800_2023) {
            const char* ver = options_.language_version == LanguageVersion::V1364_2005 ? "1364-2005" : "1800-2017";
            diagnostics_.add(DiagCode::WrongLanguageVersion,
                             SourceLocation{buffer_id_, static_cast<uint32_t>(mark_pos_)})
                .add_arg(std::string(ver));
        }
        triple = true;
        advance(2);
    }

    std::string val;
    while (!at_end()) {
        size_t offset = pos_;
        char c = peek(0);
        if (c == '\\') {
            advance(1);
            if (at_end()) { add_diag(DiagCode::ExpectedClosingQuote, offset); break; }
            char esc = peek(0);
            advance(1);
            switch (esc) {
                case 'n': val.push_back('\n'); break;
                case 't': val.push_back('\t'); break;
                case '\\': val.push_back('\\'); break;
                case '"': val.push_back('"'); break;
                case 'v': val.push_back('\v'); break;
                case 'f': val.push_back('\f'); break;
                case 'a': val.push_back('\a'); break;
                case '\n': break;
                case '\r': consume('\n'); break;
                case '0': case '1': case '2': case '3':
                case '4': case '5': case '6': case '7': {
                    int code = esc - '0';
                    if (!at_end() && is_octal_digit(peek(0))) {
                        code = code * 8 + (peek(0) - '0');
                        advance(1);
                        if (!at_end() && is_octal_digit(peek(0))) {
                            code = code * 8 + (peek(0) - '0');
                            advance(1);
                        }
                    }
                    if (code > 255) add_diag(DiagCode::OctalEscapeCodeTooBig, offset);
                    else val.push_back(static_cast<char>(code));
                    break;
                }
                case 'x': {
                    if (at_end() || !is_hex_digit(peek(0))) {
                        add_diag(DiagCode::InvalidHexEscapeCode, offset);
                        val.push_back('x');
                    } else {
                        int h = hex_digit_value(peek(0));
                        advance(1);
                        if (!at_end() && is_hex_digit(peek(0))) {
                            h = h * 16 + hex_digit_value(peek(0));
                            advance(1);
                        }
                        val.push_back(static_cast<char>(h));
                    }
                    break;
                }
                default: {
                    auto dc = esc == '%' ? DiagCode::NonstandardEscapeCode : DiagCode::UnknownEscapeCode;
                    diagnostics_.add(dc, SourceLocation{buffer_id_, static_cast<uint32_t>(offset)}) << esc;
                    val.push_back(esc);
                    break;
                }
            }
        } else if (c == '"') {
            if (triple) {
                if (peek(1) == '"' && peek(2) == '"') { advance(3); break; }
                advance(1);
                val.push_back('"');
            } else {
                advance(1);
                break;
            }
        } else if (is_newline(c) && !triple) {
            add_diag(DiagCode::ExpectedClosingQuote, offset);
            break;
        } else if (c == '\0') {
            error_count_++;
            add_diag(DiagCode::EmbeddedNull, offset);
            advance(1);
        } else {
            advance(1);
            val.push_back(c);
        }
    }

    auto raw = lexeme();
    if (at_end() && (raw.empty() || raw.back() != '"'))
        add_diag(DiagCode::ExpectedClosingQuote, pos_);

    return create_with_raw_and_value(TokenKind::StringLiteral, raw,
                                     TokenValue::make_text(arena_.copy_string(val)));
}

Token Lexer::lex_apostrophe() {
    switch (peek(0)) {
        case '0': pos_++; return create_with_raw_and_value(TokenKind::UnbasedUnsizedLiteral, "'0", TokenValue::make_bit(numeric::Logic::Zero));
        case '1': pos_++; return create_with_raw_and_value(TokenKind::UnbasedUnsizedLiteral, "'1", TokenValue::make_bit(numeric::Logic::One));
        case 'x': case 'X': pos_++; return create_with_value(TokenKind::UnbasedUnsizedLiteral, TokenValue::make_bit(numeric::Logic::X));
        case 'z': case 'Z': pos_++; return create_with_value(TokenKind::UnbasedUnsizedLiteral, TokenValue::make_bit(numeric::Logic::Z));
        case 's': case 'S': {
            pos_++;
            auto sbase = literal_base_from_char(peek(0));
            if (sbase) pos_++;
            auto bval = sbase.value_or(LiteralBase::Decimal);
            return create_with_value(TokenKind::IntegerBase, TokenValue::make_base(bval, true),
                                     NumericTokenFlags::with_base(bval, true));
        }
        default:
            if (auto b = literal_base_from_char(peek(0))) {
                pos_++;
                return create_with_value(TokenKind::IntegerBase, TokenValue::make_base(*b, false),
                                         NumericTokenFlags::with_base(*b, false));
            }
            return create_fixed(TokenKind::Apostrophe, "'");
    }
}

Token Lexer::lex_numeric_literal() {
    const char* src = source_.data();
    const size_t len = source_.size();
    size_t pos = pos_;

    if (src[pos] == '1' && pos + 5 <= len && std::string_view(src + pos, 5) == "1step" &&
        (pos + 5 >= len || !is_identifier_char(src[pos + 5]))) {
        pos_ = pos + 5;
        return create_fixed(TokenKind::OneStep, "1step");
    }

    size_t num_start = pos;
    while (pos < len) {
        char ch = src[pos];
        if ((ch >= '0' && ch <= '9') || ch == '_') pos++;
        else break;
    }
    pos_ = pos;

    char next = pos < len ? src[pos] : '\0';
    if (next != '.' && next != 'e' && next != 'E' && next != 's' && next != 'm' &&
        next != 'u' && next != 'n' && next != 'p' && next != 'f') {
        std::string_view span{src + num_start, pos - num_start};
        return create_with_raw_and_value(TokenKind::IntegerLiteral, span,
                                         TokenValue::make_int(parse_decimal_fast_storage(span, arena_)));
    }

    bool is_float = false;
    std::string float_buf;
    auto append_digits = [&](std::string_view sp) {
        for (char ch : sp) {
            if (ch != '_') float_buf.push_back(ch);
        }
    };

    if (next == '.') {
        is_float = true;
        append_digits({src + num_start, pos_ - num_start});
        pos_++;
        float_buf.push_back('.');
        bool any_frac = false;
        while (pos_ < len) {
            char ch = src[pos_];
            if (ch == '_') pos_++;
            else if (ch >= '0' && ch <= '9') { any_frac = true; float_buf.push_back(ch); pos_++; }
            else break;
        }
        if (!any_frac) float_buf.push_back('0');
    }

    std::optional<numeric::TimeUnit> time_unit;
    char c = peek(0);
    if (c == 'e' || c == 'E') {
        size_t idx = 1;
        std::string exp_buf = "e";
        char ec = peek(idx);
        if (ec == '+' || ec == '-') { exp_buf.push_back(ec); ec = peek(++idx); }
        bool any_exp = false;
        while (pos_ + idx < len) {
            if (ec == '_') ec = peek(++idx);
            else if (ec >= '0' && ec <= '9') { any_exp = true; exp_buf.push_back(ec); ec = peek(++idx); }
            else break;
        }
        if (any_exp || is_float) {
            if (!is_float) {
                append_digits({src + num_start, pos_ - num_start});
                is_float = true;
            }
            advance(idx);
            float_buf += exp_buf;
            if (!any_exp) float_buf.push_back('1');
        }
    } else {
        size_t digits_end = pos_;
        time_unit = lex_time_unit();
        if (time_unit && !is_float) {
            append_digits({src + num_start, digits_end - num_start});
            is_float = true;
        }
    }

    if (is_float) {
        char* endptr = nullptr;
        double val = std::strtod(float_buf.c_str(), &endptr);
        bool oor = std::isinf(val);
        if (time_unit) {
            return create_with_value(TokenKind::TimeLiteral, TokenValue::make_time(val, *time_unit),
                                     NumericTokenFlags::with_unit(*time_unit, oor));
        }
        NumericTokenFlags nf;
        nf.is_out_of_range = oor;
        return create_with_value(TokenKind::RealLiteral, TokenValue::make_real(val), nf);
    }

    auto span2 = lexeme();
    return create_with_raw_and_value(TokenKind::IntegerLiteral, span2,
                                     TokenValue::make_int(parse_decimal_fast_storage(span2, arena_)));
}

std::optional<numeric::TimeUnit> Lexer::lex_time_unit() noexcept {
    switch (peek(0)) {
        case 's': advance(1); return numeric::TimeUnit::Seconds;
        case 'm': if (peek(1) == 's') { advance(2); return numeric::TimeUnit::Milliseconds; } break;
        case 'u': if (peek(1) == 's') { advance(2); return numeric::TimeUnit::Microseconds; } break;
        case 'n': if (peek(1) == 's') { advance(2); return numeric::TimeUnit::Nanoseconds; } break;
        case 'p': if (peek(1) == 's') { advance(2); return numeric::TimeUnit::Picoseconds; } break;
        case 'f': if (peek(1) == 's') { advance(2); return numeric::TimeUnit::Femtoseconds; } break;
        default: break;
    }
    return std::nullopt;
}

std::optional<LiteralBase> Lexer::literal_base_from_char(char c) noexcept {
    switch (c) {
        case 'b': case 'B': return LiteralBase::Binary;
        case 'o': case 'O': return LiteralBase::Octal;
        case 'd': case 'D': return LiteralBase::Decimal;
        case 'h': case 'H': return LiteralBase::Hex;
        default: return std::nullopt;
    }
}

} // namespace slang::parsing
