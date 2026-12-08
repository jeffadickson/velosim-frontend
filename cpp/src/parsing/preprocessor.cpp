#include "vfe/parsing/preprocessor.hpp"

#include <algorithm>
#include <cmath>

#include "vfe/syntax/syntax_facts.hpp"

namespace vfe::parsing {

using namespace text;
using namespace diagnostics;
using namespace syntax;

namespace {

std::string_view trim_sv(std::string_view s) noexcept {
    while (!s.empty() && (s.front() == ' ' || s.front() == '\t' || s.front() == '\r' || s.front() == '\n'))
        s.remove_prefix(1);
    while (!s.empty() && (s.back() == ' ' || s.back() == '\t' || s.back() == '\r' || s.back() == '\n'))
        s.remove_suffix(1);
    return s;
}

} // namespace

Preprocessor::Preprocessor(SourceManager& source_manager, util::Arena& arena,
                           Diagnostics& diagnostics, PreprocessorOptions options)
    : sm_(source_manager), arena_(arena), diagnostics_(diagnostics), options_(std::move(options)) {
    keyword_version_stack_.push_back(LexerFacts::get_default_keyword_version(options_.language_version));
    register_intrinsics();
    apply_predefines();
}

void Preprocessor::register_intrinsics() {
    macros_.emplace("__FILE__", MacroDefinition{"__FILE__", std::nullopt, {}, SourceLocation::no_location(), true});
    macros_.emplace("__LINE__", MacroDefinition{"__LINE__", std::nullopt, {}, SourceLocation::no_location(), true});
}

void Preprocessor::apply_predefines() {
    static constexpr std::pair<std::string_view, std::string_view> kCoverageMacros[] = {
        {"SV_COV_START", "0"},      {"SV_COV_STOP", "1"},       {"SV_COV_RESET", "2"},
        {"SV_COV_CHECK", "3"},      {"SV_COV_MODULE", "10"},    {"SV_COV_HIER", "11"},
        {"SV_COV_ASSERTION", "20"}, {"SV_COV_FSM_STATE", "21"}, {"SV_COV_STATEMENT", "22"},
        {"SV_COV_TOGGLE", "23"},    {"SV_COV_OVERFLOW", "-2"},  {"SV_COV_ERROR", "-1"},
        {"SV_COV_NOCOV", "0"},      {"SV_COV_OK", "1"},         {"SV_COV_PARTIAL", "2"},
    };
    auto define_one = [this](std::string_view name, std::string_view val) {
        std::string src = "`define ";
        src.append(name);
        src.push_back(' ');
        src.append(val);
        src.push_back('\n');

        auto buf = sm_.assign_text_with_name("<predefine>", std::move(src));
        push_source(buf);
        while (next().kind != TokenKind::EndOfFile) {}
        pending_trivia_.clear();
    };
    for (const auto& [name, val] : kCoverageMacros) {
        define_one(name, val);
    }
    for (const auto& def : options_.predefines) {
        size_t eq = def.find('=');
        auto name = trim_sv(eq != std::string::npos ? std::string_view(def).substr(0, eq) : std::string_view(def));
        auto val = eq != std::string::npos ? std::string_view(def).substr(eq + 1) : std::string_view("1");
        if (name.empty()) continue;
        define_one(name, val);
    }
    for (const auto& undef : options_.undefines) {
        auto key = std::string(trim_sv(undef));
        macros_.erase(key);
    }
}

void Preprocessor::push_source(SourceBuffer buffer) {
    lexer_stack_.emplace_back(buffer.id, buffer.data, arena_, diagnostics_, options_.lexer_options);
}

bool Preprocessor::is_macro_defined(std::string_view name) const {
    return macros_.find(std::string(name)) != macros_.end();
}

Token Preprocessor::next() {
    Token tok = next_internal();
    if (!pending_trivia_.empty()) {
        std::vector<Trivia> combined;
        combined.reserve(pending_trivia_.size() + tok.trivia.size());
        combined.insert(combined.end(), pending_trivia_.begin(), pending_trivia_.end());
        combined.insert(combined.end(), tok.trivia.begin(), tok.trivia.end());
        pending_trivia_.clear();
        return tok.with_trivia(arena_.copy_vec(combined));
    }
    return tok;
}

Token Preprocessor::next_internal() {
    while (true) {
        if (!scratch_tokens_.empty()) {
            Token raw = scratch_tokens_.back();
            scratch_tokens_.pop_back();
            if (raw.kind == TokenKind::Directive) {
                handle_directive(raw);
                continue;
            }
            return raw;
        }
        if (auto exp_tok = next_from_expansion()) {
            if (exp_tok->kind == TokenKind::Directive) {
                handle_directive(*exp_tok);
                continue;
            }
            return *exp_tok;
        }

        Token raw = next_raw_token();
        switch (raw.kind) {
            case TokenKind::EndOfFile:
                if (lexer_stack_.size() > 1) {
                    lexer_stack_.pop_back();
                    for (const auto& t : raw.trivia)
                        pending_trivia_.push_back(t.with_location(raw.location));
                    continue;
                }
                while (!branch_stack_.empty()) {
                    diagnostics_.add(DiagCode::MissingEndIfDirective, branch_stack_.back().location);
                    branch_stack_.pop_back();
                }
                return raw;

            case TokenKind::Directive:
                handle_directive(raw);
                break;

            case TokenKind::LineContinuation:
                diagnostics_.add(DiagCode::MisplacedDirectiveChar, raw.location);
                for (const auto& t : raw.trivia) pending_trivia_.push_back(t);
                pending_trivia_.push_back(Trivia::from_text(TriviaKind::SkippedTokens, raw.raw_text));
                break;

            default:
                return raw;
        }
    }
}

std::optional<Token> Preprocessor::next_from_expansion() {
    while (!expansion_stack_.empty()) {
        auto& frame = expansion_stack_.back();
        if (frame.index < frame.tokens.size())
            return frame.tokens[frame.index++];
        if (!frame.macro_name.empty())
            active_macros_.erase(frame.macro_name);
        expansion_stack_.pop_back();
    }
    return std::nullopt;
}

const Token* Preprocessor::peek_expansion_token() const noexcept {
    for (size_t i = expansion_stack_.size(); i > 0; --i) {
        const auto& frame = expansion_stack_[i - 1];
        if (frame.index < frame.tokens.size())
            return &frame.tokens[frame.index];
    }
    return nullptr;
}

Token Preprocessor::next_raw_token() {
    if (!scratch_tokens_.empty()) {
        Token t = scratch_tokens_.back();
        scratch_tokens_.pop_back();
        return t;
    }
    if (auto exp = next_from_expansion())
        return *exp;
    if (lexer_stack_.empty())
        return Token(TokenKind::EndOfFile, {}, SourceLocation::no_location());
    return lexer_stack_.back().lex(current_keyword_version());
}

bool Preprocessor::is_next_raw_on_same_line(bool allow_directives, bool after_continuation) const noexcept {
    if (!scratch_tokens_.empty()) {
        const auto& t = scratch_tokens_.back();
        if (!after_continuation && !t.is_on_same_line()) return false;
        if (!allow_directives && t.kind == TokenKind::Directive)
            return t.directive_kind() == SyntaxKind::MacroUsage;
        return true;
    }
    if (const Token* et = peek_expansion_token()) {
        if (!after_continuation && !et->is_on_same_line()) return false;
        if (!allow_directives && et->kind == TokenKind::Directive)
            return et->directive_kind() == SyntaxKind::MacroUsage;
        return true;
    }
    return !lexer_stack_.empty() && lexer_stack_.back().is_next_token_on_same_line(allow_directives, after_continuation);
}

std::optional<Token> Preprocessor::next_raw_on_same_line() {
    return is_next_raw_on_same_line() ? std::optional<Token>(next_raw_token()) : std::nullopt;
}

bool Preprocessor::is_next_char_open_paren() const noexcept {
    if (!scratch_tokens_.empty()) {
        const auto& t = scratch_tokens_.back();
        return t.kind == TokenKind::OpenParenthesis && t.trivia.empty();
    }
    if (const Token* et = peek_expansion_token()) {
        return et->kind == TokenKind::OpenParenthesis && et->trivia.empty();
    }
    if (lexer_stack_.empty())
        return false;
    const auto& lex = lexer_stack_.back();
    auto src = sm_.get_source_text(lex.buffer_id());
    return src && lex.position() < src->size() && (*src)[lex.position()] == '(';
}

Token Preprocessor::next_macro_def_token() {
    while (true) {
        Token tok = next_raw_token();
        if (tok.kind == TokenKind::LineContinuation) continue;
        return tok;
    }
}

Token Preprocessor::next_token_for_macro_call() {
    if (!scratch_tokens_.empty()) {
        Token t = scratch_tokens_.back();
        scratch_tokens_.pop_back();
        return t;
    }
    if (!actual_arg_floors_.empty()) {
        size_t floor = actual_arg_floors_.back();
        while (expansion_stack_.size() >= floor + 1) {
            auto& frame = expansion_stack_.back();
            if (frame.index < frame.tokens.size())
                return frame.tokens[frame.index++];
            if (expansion_stack_.size() == floor + 1)
                break;
            if (!frame.macro_name.empty())
                active_macros_.erase(frame.macro_name);
            expansion_stack_.pop_back();
        }
        return Token(TokenKind::EndOfFile, {}, SourceLocation::no_location());
    }
    if (auto t = next_from_expansion()) return *t;
    return next_raw_token();
}

std::pair<std::string_view, Token> Preprocessor::skip_disabled_branch() {
    int nesting = 0;
    std::string prefix;
    while (true) {
        std::optional<Token> next;
        bool from_scratch = false;
        if (!scratch_tokens_.empty()) {
            next = scratch_tokens_.back();
            scratch_tokens_.pop_back();
            from_scratch = true;
        } else {
            next = next_from_expansion();
        }
        if (!next) break;
        const Token& exp = *next;
        if (exp.kind == TokenKind::Directive) {
            auto dk = exp.directive_kind();
            if (dk == SyntaxKind::DefineDirective) {
                while (const Token* next_et = peek_expansion_token()) {
                    if (!next_et->is_on_same_line()) break;
                    (void)next_from_expansion();
                }
                continue;
            }
            if (dk == SyntaxKind::IfDefDirective || dk == SyntaxKind::IfNDefDirective) {
                nesting++;
                if (from_scratch && !sm_.is_macro_loc(exp.location))
                    prefix += exp.to_full_string();
                continue;
            }
            if (dk == SyntaxKind::EndIfDirective && nesting > 0) {
                nesting--;
                if (from_scratch && !sm_.is_macro_loc(exp.location))
                    prefix += exp.to_full_string();
                continue;
            }
            if (nesting == 0 && (dk == SyntaxKind::EndIfDirective || dk == SyntaxKind::ElseDirective ||
                                 dk == SyntaxKind::ElsIfDirective)) {
                return {prefix.empty() ? std::string_view{} : arena().copy_string(prefix), exp};
            }
        }
        if (from_scratch && !sm_.is_macro_loc(exp.location))
            prefix += exp.to_full_string();
    }
    if (!lexer_stack_.empty()) {
        auto [disabled, next_dir] = lexer_stack_.back().lex_disabled_branch();
        if (prefix.empty())
            return {disabled, next_dir};
        prefix += disabled;
        return {arena().copy_string(prefix), next_dir};
    }
    return {prefix.empty() ? std::string_view{} : arena().copy_string(prefix), Token::empty()};
}

void Preprocessor::push_directive_trivia(const SyntaxNode* node) {
    if (expansion_stack_.empty())
        pending_trivia_.push_back(Trivia::from_directive(node));
}

void Preprocessor::push_directive_trivia(const SyntaxNode* node, const Token& directive) {
    if (expansion_stack_.empty() || !sm_.is_macro_loc(directive.location))
        pending_trivia_.push_back(Trivia::from_directive(node));
}

void Preprocessor::handle_directive(const Token& directive) {
    auto kind = directive.directive_kind();
    switch (kind) {
        case SyntaxKind::DefineDirective: handle_define(directive); break;
        case SyntaxKind::UndefDirective: handle_undef(directive); break;
        case SyntaxKind::UndefineAllDirective:
            std::erase_if(macros_, [](const auto& kv) { return !kv.second.is_intrinsic; });
            push_directive_trivia(arena_.emplace<SimpleDirectiveSyntax>(SyntaxKind::UndefineAllDirective, directive));
            break;
        case SyntaxKind::IfDefDirective:
        case SyntaxKind::IfNDefDirective:
            handle_ifdef(directive, kind);
            break;
        case SyntaxKind::ElsIfDirective: handle_elsif(directive); break;
        case SyntaxKind::ElseDirective: handle_else(directive); break;
        case SyntaxKind::EndIfDirective: handle_endif(directive); break;
        case SyntaxKind::IncludeDirective: handle_include(directive); break;
        case SyntaxKind::TimeScaleDirective: handle_timescale(directive); break;
        case SyntaxKind::DefaultNetTypeDirective: handle_default_nettype(directive); break;
        case SyntaxKind::UnconnectedDriveDirective: handle_unconnected_drive(directive); break;
        case SyntaxKind::NoUnconnectedDriveDirective:
            unconnected_drive_ = TokenKind::Unknown;
            push_directive_trivia(arena_.emplace<SimpleDirectiveSyntax>(SyntaxKind::NoUnconnectedDriveDirective, directive));
            break;
        case SyntaxKind::CellDefineDirective:
            in_cell_define_ = true;
            push_directive_trivia(arena_.emplace<SimpleDirectiveSyntax>(SyntaxKind::CellDefineDirective, directive));
            break;
        case SyntaxKind::EndCellDefineDirective:
            in_cell_define_ = false;
            push_directive_trivia(arena_.emplace<SimpleDirectiveSyntax>(SyntaxKind::EndCellDefineDirective, directive));
            break;
        case SyntaxKind::ResetAllDirective:
            default_net_type_ = TokenKind::WireKeyword;
            unconnected_drive_ = TokenKind::Unknown;
            default_time_scale_.reset();
            in_cell_define_ = false;
            push_directive_trivia(arena_.emplace<SimpleDirectiveSyntax>(SyntaxKind::ResetAllDirective, directive));
            break;
        case SyntaxKind::BeginKeywordsDirective: handle_begin_keywords(directive); break;
        case SyntaxKind::EndKeywordsDirective:
            if (keyword_version_stack_.size() > 1) keyword_version_stack_.pop_back();
            else diagnostics_.add(DiagCode::MismatchedEndKeywordsDirective, directive.location);
            push_directive_trivia(arena_.emplace<SimpleDirectiveSyntax>(SyntaxKind::EndKeywordsDirective, directive));
            break;
        case SyntaxKind::LineDirective: handle_line_directive(directive); break;
        case SyntaxKind::PragmaDirective: handle_pragma(directive); break;
        case SyntaxKind::DefaultDecayTimeDirective: {
            auto val = next_raw_on_same_line().value_or(Token::create_missing(TokenKind::IntegerLiteral, directive.location));
            push_directive_trivia(arena_.emplace<DefaultDecayTimeDirectiveSyntax>(directive, val));
            break;
        }
        case SyntaxKind::DefaultTriregStrengthDirective: {
            auto val = next_raw_on_same_line().value_or(Token::create_missing(TokenKind::IntegerLiteral, directive.location));
            push_directive_trivia(arena_.emplace<DefaultTriregStrengthDirectiveSyntax>(directive, val));
            break;
        }
        case SyntaxKind::DelayModeDistributedDirective:
        case SyntaxKind::DelayModePathDirective:
        case SyntaxKind::DelayModeUnitDirective:
        case SyntaxKind::DelayModeZeroDirective:
        case SyntaxKind::ProtectDirective:
        case SyntaxKind::EndProtectDirective:
        case SyntaxKind::ProtectedDirective:
        case SyntaxKind::EndProtectedDirective:
            push_directive_trivia(arena_.emplace<SimpleDirectiveSyntax>(kind, directive));
            break;
        case SyntaxKind::MacroUsage:
            handle_macro_usage(directive);
            break;
        default:
            diagnostics_.add(DiagCode::UnknownDirective, directive.location) << directive.raw_text;
            for (const auto& t : directive.trivia) pending_trivia_.push_back(t);
            pending_trivia_.push_back(Trivia::from_text(TriviaKind::SkippedTokens, directive.raw_text));
            break;
    }
}

void Preprocessor::handle_define(const Token& directive) {
    auto name_tok = next_raw_on_same_line();
    if (!name_tok || (name_tok->kind != TokenKind::Identifier && !LexerFacts::is_keyword(name_tok->kind))) {
        if (name_tok) scratch_tokens_.push_back(*name_tok);
        diagnostics_.add(DiagCode::ExpectedIdentifier, directive.location);
        push_directive_trivia(arena_.emplace<DefineDirectiveSyntax>(
            directive, Token::create_missing(TokenKind::Identifier, directive.location),
            nullptr, TokenList::empty_list()));
        return;
    }

    std::string macro_name(name_tok->value_text());
    MacroFormalArgumentListSyntax* formal_syntax = nullptr;
    std::optional<std::vector<FormalMacroArg>> formal_defs;

    if (is_next_char_open_paren()) {
        Token open_paren = next_raw_token();
        std::vector<SyntaxElement<MacroFormalArgumentSyntax>> arg_elems;
        formal_defs.emplace();
        Token close_paren;

        while (true) {
            Token tok = next_macro_def_token();
            if (tok.kind == TokenKind::CloseParenthesis || tok.kind == TokenKind::EndOfFile) {
                close_paren = tok;
                break;
            }
            if (tok.kind == TokenKind::Comma) {
                arg_elems.emplace_back(tok);
                continue;
            }

            std::string arg_name(tok.value_text());
            MacroArgumentDefaultSyntax* default_syntax = nullptr;
            std::optional<std::vector<Token>> default_toks;

            Token peek = next_macro_def_token();
            Token sep_tok;
            if (peek.kind == TokenKind::Equals) {
                std::vector<Token> dtoks;
                int pd = 0, bd = 0, kd = 0;
                while (true) {
                    Token dt = next_macro_def_token();
                    if (dt.kind == TokenKind::EndOfFile) { sep_tok = dt; break; }
                    if (pd == 0 && bd == 0 && kd == 0 &&
                        (dt.kind == TokenKind::Comma || dt.kind == TokenKind::CloseParenthesis)) {
                        sep_tok = dt;
                        break;
                    }
                    switch (dt.kind) {
                        case TokenKind::OpenParenthesis: pd++; break;
                        case TokenKind::CloseParenthesis: if (pd > 0) pd--; break;
                        case TokenKind::OpenBrace:
                        case TokenKind::ApostropheOpenBrace: bd++; break;
                        case TokenKind::CloseBrace: if (bd > 0) bd--; break;
                        case TokenKind::OpenBracket: kd++; break;
                        case TokenKind::CloseBracket: if (kd > 0) kd--; break;
                        default: break;
                    }
                    dtoks.push_back(dt);
                }
                default_syntax = arena_.emplace<MacroArgumentDefaultSyntax>(
                    peek, TokenList(arena_.copy_vec(dtoks)));
                default_toks = std::move(dtoks);
            } else {
                sep_tok = peek;
            }

            formal_defs->push_back(FormalMacroArg{std::move(arg_name), std::move(default_toks)});
            arg_elems.emplace_back(arena_.emplace<MacroFormalArgumentSyntax>(tok, default_syntax));

            if (sep_tok.kind == TokenKind::Comma) {
                arg_elems.emplace_back(sep_tok);
            } else if (sep_tok.kind == TokenKind::CloseParenthesis) {
                close_paren = sep_tok;
                break;
            } else {
                close_paren = Token::create_missing(TokenKind::CloseParenthesis, sep_tok.location);
                scratch_tokens_.push_back(sep_tok);
                break;
            }
        }

        formal_syntax = arena_.emplace<MacroFormalArgumentListSyntax>(
            open_paren,
            SeparatedSyntaxList<MacroFormalArgumentSyntax>(arena_.copy_vec(arg_elems)),
            close_paren);
    }

    std::vector<Token> body;
    std::vector<Token> body_for_def;
    bool cont = false;
    bool pending_eol = false;
    while (true) {
        if (!is_next_raw_on_same_line(true, cont)) break;
        Token tok = next_raw_token();
        if (tok.kind == TokenKind::EndOfFile) {
            scratch_tokens_.push_back(tok);
            break;
        }
        if (tok.kind == TokenKind::LineContinuation) {
            body.push_back(tok);
            cont = true;
            pending_eol = true;
            continue;
        }
        cont = false;
        Token def_tok = tok;
        if (pending_eol) {
            pending_eol = false;
            if (def_tok.is_on_same_line()) {
                std::vector<Trivia> tr;
                tr.reserve(def_tok.trivia.size() + 1);
                tr.push_back(Trivia::from_text(TriviaKind::EndOfLine, "\n"));
                tr.insert(tr.end(), def_tok.trivia.begin(), def_tok.trivia.end());
                def_tok = def_tok.with_trivia(arena_.copy_vec(tr));
            }
        }
        body_for_def.push_back(def_tok);
        body.push_back(tok);
    }

    macros_[macro_name] = MacroDefinition{
        macro_name, std::move(formal_defs), std::move(body_for_def), name_tok->location, false
    };
    push_directive_trivia(arena_.emplace<DefineDirectiveSyntax>(
        directive, *name_tok, formal_syntax, TokenList(arena_.copy_vec(body))));
}

void Preprocessor::handle_undef(const Token& directive) {
    auto name = next_raw_on_same_line();
    Token name_tok;
    if (!name) {
        diagnostics_.add(DiagCode::ExpectedIdentifier, directive.location);
        name_tok = Token::create_missing(TokenKind::Identifier, directive.location);
    } else {
        macros_.erase(std::string(name->value_text()));
        name_tok = *name;
    }
    push_directive_trivia(arena_.emplace<UndefDirectiveSyntax>(directive, name_tok));
}

std::pair<ConditionalDirectiveExpressionSyntax*, bool> Preprocessor::parse_conditional_expr() {
    return parse_cond_or();
}

std::pair<ConditionalDirectiveExpressionSyntax*, bool> Preprocessor::parse_cond_or() {
    auto [left, val] = parse_cond_and();
    while (is_next_raw_on_same_line()) {
        Token tok = next_raw_token();
        if (tok.kind == TokenKind::DoubleOr || tok.kind == TokenKind::MinusArrow ||
            tok.kind == TokenKind::LessThanMinusArrow) {
            auto [right, rval] = parse_cond_and();
            if (tok.kind == TokenKind::DoubleOr) val = val || rval;
            else if (tok.kind == TokenKind::MinusArrow) val = !val || rval;
            else val = (val == rval);
            left = arena_.emplace<BinaryConditionalDirectiveExpressionSyntax>(left, tok, right);
        } else {
            scratch_tokens_.push_back(tok);
            break;
        }
    }
    return {left, val};
}

std::pair<ConditionalDirectiveExpressionSyntax*, bool> Preprocessor::parse_cond_and() {
    auto [left, val] = parse_cond_primary();
    while (is_next_raw_on_same_line()) {
        Token tok = next_raw_token();
        if (tok.kind == TokenKind::DoubleAnd) {
            auto [right, rval] = parse_cond_primary();
            val = val && rval;
            left = arena_.emplace<BinaryConditionalDirectiveExpressionSyntax>(left, tok, right);
        } else {
            scratch_tokens_.push_back(tok);
            break;
        }
    }
    return {left, val};
}

std::pair<ConditionalDirectiveExpressionSyntax*, bool> Preprocessor::parse_cond_primary() {
    auto tok = next_raw_on_same_line();
    if (!tok) {
        return {
            arena_.emplace<NamedConditionalDirectiveExpressionSyntax>(
                Token::create_missing(TokenKind::Identifier, SourceLocation::no_location())),
            false
        };
    }

    if (tok->kind == TokenKind::Exclamation) {
        auto [op, v] = parse_cond_primary();
        return {arena_.emplace<UnaryConditionalDirectiveExpressionSyntax>(*tok, op), !v};
    }
    if (tok->kind == TokenKind::OpenParenthesis) {
        auto [op, v] = parse_conditional_expr();
        auto close = next_raw_on_same_line();
        Token close_tok;
        if (!close || close->kind != TokenKind::CloseParenthesis) {
            if (close) scratch_tokens_.push_back(*close);
            close_tok = Token::create_missing(TokenKind::CloseParenthesis, tok->location);
        } else {
            close_tok = *close;
        }
        return {arena_.emplace<ParenthesizedConditionalDirectiveExpressionSyntax>(*tok, op, close_tok), v};
    }
    bool defined = is_macro_defined(tok->value_text());
    return {arena_.emplace<NamedConditionalDirectiveExpressionSyntax>(*tok), defined};
}

void Preprocessor::handle_ifdef(const Token& directive, SyntaxKind kind) {
    auto [expr, cond_val] = parse_conditional_expr();
    bool take = (kind == SyntaxKind::IfNDefDirective) ? !cond_val : cond_val;
    branch_stack_.push_back(BranchEntry{take, take, false, directive.location});

    if (!take) {
        auto [disabled, next_dir] = skip_disabled_branch();
        bool from_macro = !expansion_stack_.empty() && sm_.is_macro_loc(directive.location);
        std::vector<Token> disabled_toks;
        if (!disabled.empty()) {
            Trivia dt = Trivia::from_text(TriviaKind::DisabledText, disabled);
            if (from_macro) {
                pending_trivia_.push_back(dt);
            } else {
                auto tr = arena_.copy_span(std::span<const Trivia>(&dt, 1));
                disabled_toks.emplace_back(TokenKind::Unknown, std::string_view{}, text::SourceLocation::no_location(), tr);
            }
        }
        push_directive_trivia(arena_.emplace<ConditionalBranchDirectiveSyntax>(
            kind, directive, expr, TokenList(arena_.copy_vec(disabled_toks))), directive);
        if (next_dir.kind == TokenKind::Directive) handle_directive(next_dir);
        else if (!next_dir.is_empty()) scratch_tokens_.push_back(next_dir);
    } else {
        push_directive_trivia(arena_.emplace<ConditionalBranchDirectiveSyntax>(
            kind, directive, expr, TokenList::empty_list()), directive);
    }
}

void Preprocessor::handle_elsif(const Token& directive) {
    auto [expr, cond_val] = parse_conditional_expr();
    bool take = false;
    if (!branch_stack_.empty()) {
        auto& top = branch_stack_.back();
        if (top.seen_else) {
            diagnostics_.add(DiagCode::UnexpectedConditionalDirective, directive.location);
        } else if (top.any_taken) {
            top.current_active = false;
        } else if (cond_val) {
            top.any_taken = true;
            top.current_active = true;
            take = true;
        } else {
            top.current_active = false;
        }
    } else {
        diagnostics_.add(DiagCode::UnexpectedConditionalDirective, directive.location);
    }

    if (!take) {
        auto [disabled, next_dir] = skip_disabled_branch();
        bool from_macro = !expansion_stack_.empty() && sm_.is_macro_loc(directive.location);
        std::vector<Token> disabled_toks;
        if (!disabled.empty()) {
            Trivia dt = Trivia::from_text(TriviaKind::DisabledText, disabled);
            if (from_macro) {
                pending_trivia_.push_back(dt);
            } else {
                auto tr = arena_.copy_span(std::span<const Trivia>(&dt, 1));
                disabled_toks.emplace_back(TokenKind::Unknown, std::string_view{}, text::SourceLocation::no_location(), tr);
            }
        }
        push_directive_trivia(arena_.emplace<ConditionalBranchDirectiveSyntax>(
            SyntaxKind::ElsIfDirective, directive, expr, TokenList(arena_.copy_vec(disabled_toks))), directive);
        if (next_dir.kind == TokenKind::Directive) handle_directive(next_dir);
        else if (!next_dir.is_empty()) scratch_tokens_.push_back(next_dir);
    } else {
        push_directive_trivia(arena_.emplace<ConditionalBranchDirectiveSyntax>(
            SyntaxKind::ElsIfDirective, directive, expr, TokenList::empty_list()), directive);
    }
}

void Preprocessor::handle_else(const Token& directive) {
    bool take = false;
    if (!branch_stack_.empty()) {
        auto& top = branch_stack_.back();
        if (top.seen_else) {
            diagnostics_.add(DiagCode::UnexpectedConditionalDirective, directive.location);
        } else {
            top.seen_else = true;
            take = !top.any_taken;
            top.any_taken = true;
            top.current_active = take;
        }
    } else {
        diagnostics_.add(DiagCode::UnexpectedConditionalDirective, directive.location);
    }

    if (!take) {
        auto [disabled, next_dir] = skip_disabled_branch();
        bool from_macro = !expansion_stack_.empty() && sm_.is_macro_loc(directive.location);
        std::vector<Token> disabled_toks;
        if (!disabled.empty()) {
            Trivia dt = Trivia::from_text(TriviaKind::DisabledText, disabled);
            if (from_macro) {
                pending_trivia_.push_back(dt);
            } else {
                auto tr = arena_.copy_span(std::span<const Trivia>(&dt, 1));
                disabled_toks.emplace_back(TokenKind::Unknown, std::string_view{}, text::SourceLocation::no_location(), tr);
            }
        }
        push_directive_trivia(arena_.emplace<UnconditionalBranchDirectiveSyntax>(
            SyntaxKind::ElseDirective, directive, TokenList(arena_.copy_vec(disabled_toks))), directive);
        if (next_dir.kind == TokenKind::Directive) handle_directive(next_dir);
        else if (!next_dir.is_empty()) scratch_tokens_.push_back(next_dir);
    } else {
        push_directive_trivia(arena_.emplace<UnconditionalBranchDirectiveSyntax>(
            SyntaxKind::ElseDirective, directive, TokenList::empty_list()), directive);
    }
}

void Preprocessor::handle_endif(const Token& directive) {
    if (!branch_stack_.empty()) branch_stack_.pop_back();
    else diagnostics_.add(DiagCode::UnexpectedConditionalDirective, directive.location);
    push_directive_trivia(arena_.emplace<UnconditionalBranchDirectiveSyntax>(
        SyntaxKind::EndIfDirective, directive, TokenList::empty_list()));
}

void Preprocessor::handle_include(const Token& directive) {
    auto dir_loc = directive.location;
    Token file_tok;
    std::string angle_buf;
    if (auto exp = next_from_expansion()) {
        file_tok = *exp;
        if (file_tok.kind == TokenKind::LessThan) {
            angle_buf.push_back('<');
            while (auto t = next_from_expansion()) {
                angle_buf.append(t->raw_text);
                if (t->kind == TokenKind::GreaterThan) break;
            }
            file_tok = Token(TokenKind::IncludeFileName, arena_.copy_string(angle_buf), file_tok.location);
        }
    } else if (!lexer_stack_.empty()) {
        file_tok = lexer_stack_.back().lex_include_file_name();
    } else {
        file_tok = Token::create_missing(TokenKind::IncludeFileName, dir_loc);
    }

    if (file_tok.kind == TokenKind::Directive && file_tok.directive_kind() == SyntaxKind::MacroUsage) {
        handle_macro_usage(file_tok);
        file_tok = next_from_expansion().value_or(Token::create_missing(TokenKind::IncludeFileName, dir_loc));
    }

    bool is_system = !file_tok.raw_text.empty() && file_tok.raw_text.front() == '<';
    std::string_view path_str;
    if (file_tok.value.kind == TokenValueKind::Text) {
        path_str = file_tok.value_text();
    } else if (file_tok.raw_text.size() >= 2 &&
               (file_tok.raw_text.front() == '"' || file_tok.raw_text.front() == '<')) {
        path_str = file_tok.raw_text.substr(1, file_tok.raw_text.size() - 2);
    } else {
        path_str = file_tok.raw_text;
    }

    push_directive_trivia(arena_.emplace<IncludeDirectiveSyntax>(directive, file_tok));

    if (lexer_stack_.size() >= options_.max_include_depth) {
        diagnostics_.add(DiagCode::ExceededMaxIncludeDepth, dir_loc);
        return;
    }

    if (!path_str.empty()) {
        SourceLocation search_loc = dir_loc;
        if (!lexer_stack_.empty()) {
            search_loc = SourceLocation(lexer_stack_.back().buffer_id(), 0);
        }
        if (auto buf = sm_.read_header(path_str, search_loc, is_system))
            push_source(*buf);
        else if (auto buf2 = sm_.read_header(path_str, dir_loc, is_system))
            push_source(*buf2);
        else
            diagnostics_.add(DiagCode::CouldNotOpenIncludeFile, dir_loc) << path_str;
    }
}

void Preprocessor::handle_timescale(const Token& directive) {
    auto loc = directive.location;
    Token unit_tok = parse_timescale_token(loc);
    auto slash = next_raw_on_same_line();
    Token slash_tok;
    if (!slash || slash->kind != TokenKind::Slash) {
        if (slash) scratch_tokens_.push_back(*slash);
        slash_tok = Token::create_missing(TokenKind::Slash, loc);
    } else {
        slash_tok = *slash;
    }
    Token prec_tok = parse_timescale_token(loc);

    if (auto u = parse_ts_value(unit_tok)) {
        if (auto p = parse_ts_value(prec_tok))
            default_time_scale_ = numeric::TimeScale{*u, *p};
    }

    push_directive_trivia(arena_.emplace<TimeScaleDirectiveSyntax>(directive, unit_tok, slash_tok, prec_tok));
}

Token Preprocessor::parse_timescale_token(SourceLocation fallback) {
    auto tok = next_raw_on_same_line();
    if (!tok) return Token::create_missing(TokenKind::TimeLiteral, fallback);
    if (tok->kind == TokenKind::TimeLiteral) return *tok;
    if (tok->kind == TokenKind::IntegerLiteral) {
        if (auto nxt = next_raw_on_same_line()) {
            if (auto unit = numeric::parse_time_unit(nxt->raw_text)) {
                double val = 1.0;
                if (auto iv = tok->int_value()) {
                    if (auto u = iv->as_u64()) val = static_cast<double>(*u);
                }
                std::string combined(tok->raw_text);
                combined += nxt->to_full_string();
                return Token(TokenKind::TimeLiteral, arena_.copy_string(combined),
                             tok->location, tok->trivia, false, TokenValue::make_time(val, *unit));
            }
            scratch_tokens_.push_back(*nxt);
        }
    }
    return *tok;
}

std::optional<numeric::TimeScaleValue> Preprocessor::parse_ts_value(const Token& tok) {
    if (tok.value.kind != TokenValueKind::Time)
        return std::nullopt;
    double v = tok.value.time.value;
    auto mag = numeric::parse_time_magnitude(static_cast<uint64_t>(std::llround(v)));
    if (!mag) return std::nullopt;
    return numeric::TimeScaleValue{tok.value.time.unit, *mag};
}

void Preprocessor::handle_default_nettype(const Token& directive) {
    auto net_type = next_raw_on_same_line();
    Token tok;
    if (!net_type) {
        diagnostics_.add(DiagCode::ExpectedNetType, directive.location);
        tok = Token::create_missing(TokenKind::WireKeyword, directive.location);
    } else {
        tok = *net_type;
        if (tok.raw_text == "none") default_net_type_ = TokenKind::Unknown;
        else if (SyntaxFacts::is_net_type(tok.kind)) default_net_type_ = tok.kind;
        else diagnostics_.add(DiagCode::ExpectedNetType, tok.location);
    }
    push_directive_trivia(arena_.emplace<DefaultNetTypeDirectiveSyntax>(directive, tok));
}

void Preprocessor::handle_unconnected_drive(const Token& directive) {
    Token strength = next_raw_on_same_line().value_or(Token::create_missing(TokenKind::Pull0Keyword, directive.location));
    if (strength.kind == TokenKind::Pull0Keyword || strength.kind == TokenKind::Pull1Keyword)
        unconnected_drive_ = strength.kind;
    push_directive_trivia(arena_.emplace<UnconnectedDriveDirectiveSyntax>(directive, strength));
}

void Preprocessor::handle_begin_keywords(const Token& directive) {
    Token ver = next_raw_on_same_line().value_or(Token::create_missing(TokenKind::StringLiteral, directive.location));
    if (ver.kind == TokenKind::StringLiteral) {
        if (auto kv = LexerFacts::get_keyword_version(ver.value_text()))
            keyword_version_stack_.push_back(*kv);
        else
            diagnostics_.add(DiagCode::UnrecognizedKeywordVersion, ver.location);
    }
    push_directive_trivia(arena_.emplace<BeginKeywordsDirectiveSyntax>(directive, ver));
}

void Preprocessor::handle_line_directive(const Token& directive) {
    auto loc = directive.location;
    Token line_num = next_raw_on_same_line().value_or(Token::create_missing(TokenKind::IntegerLiteral, loc));
    Token file_name = next_raw_on_same_line().value_or(Token::create_missing(TokenKind::StringLiteral, loc));
    Token level = next_raw_on_same_line().value_or(Token::create_missing(TokenKind::IntegerLiteral, loc));

    if (auto iv = line_num.int_value(); iv && file_name.kind == TokenKind::StringLiteral) {
        if (auto ln = iv->as_u64()) {
            uint8_t lvl = 0;
            if (auto liv = level.int_value())
                lvl = static_cast<uint8_t>(liv->as_u64().value_or(0));
            sm_.add_line_directive(loc, static_cast<uint32_t>(*ln), std::string(file_name.value_text()), lvl);
        }
    }
    push_directive_trivia(arena_.emplace<LineDirectiveSyntax>(directive, line_num, file_name, level));
}

void Preprocessor::handle_pragma(const Token& directive) {
    auto loc = directive.location;
    Token name = next_raw_on_same_line().value_or(Token::create_missing(TokenKind::Identifier, loc));
    std::vector<SyntaxElement<PragmaExpressionSyntax>> args;
    while (auto tok = next_raw_on_same_line()) {
        if (tok->kind == TokenKind::Comma) args.emplace_back(*tok);
        else args.emplace_back(parse_pragma_expr(*tok));
    }
    push_directive_trivia(arena_.emplace<PragmaDirectiveSyntax>(
        directive, name, SeparatedSyntaxList<PragmaExpressionSyntax>(arena_.copy_vec(args))));
}

PragmaExpressionSyntax* Preprocessor::parse_pragma_expr(const Token& first) {
    if (first.kind == TokenKind::OpenParenthesis) {
        std::vector<SyntaxElement<PragmaExpressionSyntax>> vals;
        Token close;
        while (true) {
            auto tok = next_raw_on_same_line();
            if (!tok) { close = Token::create_missing(TokenKind::CloseParenthesis, first.location); break; }
            if (tok->kind == TokenKind::CloseParenthesis) { close = *tok; break; }
            if (tok->kind == TokenKind::Comma) vals.emplace_back(*tok);
            else vals.emplace_back(parse_pragma_expr(*tok));
        }
        return arena_.emplace<ParenPragmaExpressionSyntax>(
            first, SeparatedSyntaxList<PragmaExpressionSyntax>(arena_.copy_vec(vals)), close);
    }
    if (auto next = next_raw_on_same_line()) {
        if (next->kind == TokenKind::Equals) {
            Token val_tok = next_raw_on_same_line().value_or(Token::create_missing(TokenKind::Identifier, next->location));
            return arena_.emplace<NameValuePragmaExpressionSyntax>(first, *next, parse_pragma_expr(val_tok));
        }
        scratch_tokens_.push_back(*next);
    }
    return arena_.emplace<SimplePragmaExpressionSyntax>(first);
}

void Preprocessor::handle_macro_usage(const Token& directive) {
    auto loc = directive.location;
    std::string_view raw_name = directive.raw_text;
    while (!raw_name.empty() && raw_name.front() == '`') raw_name.remove_prefix(1);
    if (!raw_name.empty() && raw_name.front() == '\\') raw_name.remove_prefix(1);
    std::string name(raw_name);

    auto it = macros_.find(name);
    if (it == macros_.end()) {
        diagnostics_.add(DiagCode::UnknownDirective, loc) << name;
        push_directive_trivia(arena_.emplace<MacroUsageSyntax>(directive, nullptr));
        return;
    }
    // Copy def info we need because recursive/nested macro calls could mutate macros_
    const MacroDefinition def = it->second;

    if (def.is_intrinsic) {
        push_directive_trivia(arena_.emplace<MacroUsageSyntax>(directive, nullptr));
        auto exp_buf = sm_.create_expansion_source(
            loc, SourceRange{loc, loc + static_cast<uint32_t>(name.size() + 1)}, name, false);
        SourceLocation exp_loc{exp_buf, 0};
        Token tok;
        if (name == "__FILE__") {
            auto fname = arena_.copy_string(sm_.get_file_name(loc));
            std::string quoted = "\"";
            quoted.append(fname);
            quoted.push_back('"');
            tok = Token(TokenKind::StringLiteral, arena_.copy_string(quoted), exp_loc, {},
                        false, TokenValue::make_text(fname));
        } else {
            uint32_t line = sm_.get_line_number(loc);
            auto line_str = arena_.copy_string(std::to_string(line));
            auto sv = numeric::SVInt::from_u64(32, line, true).to_storage(arena_);
            tok = Token(TokenKind::IntegerLiteral, line_str, exp_loc, {}, false, TokenValue::make_int(sv));
        }
        expansion_stack_.push_back(ExpansionFrame{name, {tok}, 0});
        return;
    }

    if (active_macros_.contains(name)) {
        diagnostics_.add(DiagCode::RecursiveMacro, loc) << name;
        push_directive_trivia(arena_.emplace<MacroUsageSyntax>(directive, nullptr));
        return;
    }

    MacroActualArgumentListSyntax* actual_syntax = nullptr;
    std::vector<std::vector<Token>> actual_values;
    auto end_loc = loc + static_cast<uint32_t>(directive.raw_text.size());

    if (def.formal_args) {
        Token first_tok = next_token_for_macro_call();
        if (first_tok.kind != TokenKind::OpenParenthesis) {
            diagnostics_.add(DiagCode::ExpectedMacroArgs, first_tok.location);
            if (actual_arg_floors_.empty() || first_tok.kind != TokenKind::EndOfFile)
                scratch_tokens_.push_back(first_tok);
            push_directive_trivia(arena_.emplace<MacroUsageSyntax>(directive, nullptr));
            return;
        }

        std::vector<SyntaxElement<MacroActualArgumentSyntax>> arg_elems;
        std::vector<Token> cur_toks;
        int pd = 0, bd = 0, kd = 0;
        Token close_paren;

        while (true) {
            Token tok = next_token_for_macro_call();
            if (tok.kind == TokenKind::EndOfFile) {
                diagnostics_.add(DiagCode::UnbalancedMacroArgDims, tok.location) << ")";
                close_paren = Token::create_missing(TokenKind::CloseParenthesis, tok.location);
                if (actual_arg_floors_.empty())
                    scratch_tokens_.push_back(tok);
                break;
            }
            if (pd == 0 && bd == 0 && kd == 0) {
                if (tok.kind == TokenKind::CloseParenthesis) {
                    if (!cur_toks.empty() || !arg_elems.empty()) {
                        arg_elems.emplace_back(arena_.emplace<MacroActualArgumentSyntax>(
                            TokenList(arena_.copy_vec(cur_toks))));
                        actual_values.push_back(std::move(cur_toks));
                        cur_toks.clear();
                    }
                    end_loc = tok.range().end;
                    close_paren = tok;
                    break;
                }
                if (tok.kind == TokenKind::Comma) {
                    arg_elems.emplace_back(arena_.emplace<MacroActualArgumentSyntax>(
                        TokenList(arena_.copy_vec(cur_toks))));
                    actual_values.push_back(std::move(cur_toks));
                    cur_toks.clear();
                    arg_elems.emplace_back(tok);
                    continue;
                }
            }
            switch (tok.kind) {
                case TokenKind::OpenParenthesis: pd++; break;
                case TokenKind::CloseParenthesis: if (pd > 0) pd--; break;
                case TokenKind::OpenBrace:
                case TokenKind::ApostropheOpenBrace: bd++; break;
                case TokenKind::CloseBrace: if (bd > 0) bd--; break;
                case TokenKind::OpenBracket: kd++; break;
                case TokenKind::CloseBracket: if (kd > 0) kd--; break;
                default: break;
            }
            cur_toks.push_back(tok);
        }

        actual_syntax = arena_.emplace<MacroActualArgumentListSyntax>(
            first_tok,
            SeparatedSyntaxList<MacroActualArgumentSyntax>(arena_.copy_vec(arg_elems)),
            close_paren);
        if (actual_values.size() > def.formal_args->size())
            diagnostics_.add(DiagCode::TooManyActualMacroArgs, loc);
    }

    push_directive_trivia(arena_.emplace<MacroUsageSyntax>(directive, actual_syntax));

    if (def.formal_args) {
        for (auto& av : actual_values) {
            bool has_macro_call = std::any_of(av.begin(), av.end(), [](const Token& t) {
                return t.kind == TokenKind::Directive && t.directive_kind() == SyntaxKind::MacroUsage;
            });
            if (has_macro_call)
                av = expand_actual_arg(std::move(av));
        }
    }

    std::unordered_map<std::string_view, std::span<const Token>> arg_map;
    if (def.formal_args) {
        for (size_t i = 0; i < def.formal_args->size(); i++) {
            const auto& f = (*def.formal_args)[i];
            if (i < actual_values.size() && !actual_values[i].empty())
                arg_map[f.name] = actual_values[i];
            else if (f.default_tokens)
                arg_map[f.name] = *f.default_tokens;
            else
                arg_map[f.name] = {};
        }
    }

    auto exp_buf = sm_.create_expansion_source(def.location, SourceRange{loc, end_loc}, name, false);
    auto expanded = expand_macro_body(def.body, arg_map, exp_buf);
    if (!expanded.empty()) {
        active_macros_.insert(name);
        expansion_stack_.push_back(ExpansionFrame{std::move(name), std::move(expanded), 0});
    }
}

std::vector<Token> Preprocessor::expand_actual_arg(std::vector<Token> arg_toks) {
    size_t saved_depth = expansion_stack_.size();
    actual_arg_floors_.push_back(saved_depth);
    expansion_stack_.push_back(ExpansionFrame{{}, std::move(arg_toks), 0});
    std::vector<Token> result;
    while (expansion_stack_.size() > saved_depth) {
        auto& frame = expansion_stack_.back();
        if (frame.index >= frame.tokens.size()) {
            if (!frame.macro_name.empty())
                active_macros_.erase(frame.macro_name);
            expansion_stack_.pop_back();
            continue;
        }
        Token tok = frame.tokens[frame.index++];
        if (tok.kind == TokenKind::Directive && tok.directive_kind() == SyntaxKind::MacroUsage) {
            std::string_view mname = tok.raw_text;
            while (!mname.empty() && mname.front() == '`') mname.remove_prefix(1);
            if (!mname.empty() && mname.front() == '\\') mname.remove_prefix(1);
            if (is_macro_defined(mname)) {
                handle_macro_usage(tok);
                continue;
            }
        }
        result.push_back(tok);
    }
    actual_arg_floors_.pop_back();
    return result;
}

std::vector<Token> Preprocessor::expand_macro_body(
    const std::vector<Token>& body,
    const std::unordered_map<std::string_view, std::span<const Token>>& arg_map,
    BufferID exp_buf) {
    auto kv = current_keyword_version();
    std::vector<Token> substituted;
    substituted.reserve(body.size());

    // Pass 1: formal arg substitution & stringification
    for (size_t i = 0; i < body.size();) {
        const auto& tok = body[i];
        if (tok.kind == TokenKind::MacroQuote || tok.kind == TokenKind::MacroTripleQuote) {
            auto close_kind = tok.kind;
            i++;
            std::vector<Token> str_body;
            const Token* end_tok = nullptr;
            while (i < body.size()) {
                if (body[i].kind == close_kind) {
                    end_tok = &body[i++];
                    break;
                }
                const auto& cur = body[i++];
                if (cur.kind == TokenKind::MacroPaste) continue;
                if (auto it = arg_map.find(cur.value_text()); it != arg_map.end()) {
                    for (size_t j = 0; j < it->second.size(); j++)
                        str_body.push_back(j == 0 ? it->second[j].with_trivia(cur.trivia) : it->second[j]);
                } else {
                    str_body.push_back(cur);
                }
            }
            substituted.push_back(Lexer::stringify(arena_, options_.lexer_options, tok, str_body, end_tok));
            continue;
        }

        if (tok.kind == TokenKind::Directive && tok.directive_kind() == SyntaxKind::MacroUsage) {
            std::string_view dname = tok.raw_text;
            while (!dname.empty() && dname.front() == '`') dname.remove_prefix(1);
            if (auto it = arg_map.find(dname); it != arg_map.end() && !it->second.empty()) {
                std::string combined = "`";
                combined.append(it->second[0].raw_text);
                auto combined_sv = arena_.copy_string(combined);
                auto dkind = LexerFacts::get_directive_kind(
                    combined_sv.substr(1), options_.lexer_options.enable_legacy_protect);
                substituted.emplace_back(TokenKind::Directive, combined_sv, tok.location, tok.trivia,
                                         false, TokenValue::make_directive(dkind));
                for (size_t j = 1; j < it->second.size(); j++)
                    substituted.push_back(it->second[j]);
                i++;
                continue;
            }
        }

        if (tok.kind == TokenKind::Identifier || LexerFacts::is_keyword(tok.kind)) {
            if (auto it = arg_map.find(tok.value_text()); it != arg_map.end()) {
                if (it->second.empty()) {
                    substituted.emplace_back(TokenKind::EmptyMacroArgument, std::string_view{},
                                             tok.location, tok.trivia);
                } else {
                    for (size_t j = 0; j < it->second.size(); j++) {
                        if (j == 0) {
                            substituted.push_back(it->second[j].with_trivia(tok.trivia));
                        } else {
                            bool has_eol = false;
                            for (const auto& tr : it->second[j].trivia) {
                                if (tr.kind == TriviaKind::EndOfLine) { has_eol = true; break; }
                            }
                            if (has_eol) {
                                std::vector<Trivia> triv;
                                triv.reserve(it->second[j].trivia.size());
                                for (const auto& tr : it->second[j].trivia) {
                                    triv.push_back(tr.kind == TriviaKind::EndOfLine
                                        ? Trivia::from_text(TriviaKind::Whitespace, " ") : tr);
                                }
                                substituted.push_back(it->second[j].with_trivia(arena_.copy_vec(triv)));
                            } else {
                                substituted.push_back(it->second[j]);
                            }
                        }
                    }
                }
                i++;
                continue;
            }
        }
        substituted.push_back(tok);
        i++;
    }

    // Pass 2: token pasting (``)
    std::vector<Token> pasted;
    pasted.reserve(substituted.size());
    for (size_t k = 0; k < substituted.size();) {
        if (substituted[k].kind == TokenKind::MacroPaste) {
            k++;
            while (k < substituted.size() && substituted[k].kind == TokenKind::EmptyMacroArgument) k++;
            if (k < substituted.size()) {
                Token right = substituted[k++];
                auto is_ident_char = [](char c) {
                    auto u = static_cast<unsigned char>(c);
                    return std::isalnum(u) || u == '_' || u == '$';
                };
                std::string combined_right;
                while (k < substituted.size()) {
                    const auto& next_t = substituted[k];
                    if (!next_t.trivia.empty() || next_t.kind == TokenKind::MacroPaste ||
                        next_t.kind == TokenKind::EmptyMacroArgument || next_t.kind == TokenKind::EndOfFile)
                        break;
                    std::string_view cur_sv = combined_right.empty() ? right.raw_text : std::string_view(combined_right);
                    if (!cur_sv.empty() && !next_t.raw_text.empty() &&
                        is_ident_char(cur_sv.back()) && is_ident_char(next_t.raw_text.front())) {
                        if (combined_right.empty()) combined_right = std::string(right.raw_text);
                        combined_right.append(next_t.raw_text);
                        k++;
                    } else {
                        break;
                    }
                }
                if (!combined_right.empty()) {
                    right = Token(TokenKind::Identifier, arena_.copy_string(combined_right), right.location, right.trivia);
                }
                while (!pasted.empty() && pasted.back().kind == TokenKind::EmptyMacroArgument)
                    pasted.pop_back();
                if (!pasted.empty()) {
                    Token left = pasted.back();
                    pasted.pop_back();
                    if (left.kind == TokenKind::Slash && right.kind == TokenKind::Star) {
                        std::string text = "/*";
                        while (k < substituted.size()) {
                            Token cur = substituted[k++];
                            if (cur.kind == TokenKind::Star) {
                                size_t next = k;
                                while (next < substituted.size() &&
                                       (substituted[next].kind == TokenKind::MacroPaste ||
                                        substituted[next].kind == TokenKind::EmptyMacroArgument)) {
                                    next++;
                                }
                                if (next < substituted.size() && substituted[next].kind == TokenKind::Slash) {
                                    text += "*/";
                                    k = next + 1;
                                    break;
                                }
                            }
                            if (cur.kind != TokenKind::MacroPaste && cur.kind != TokenKind::EmptyMacroArgument) {
                                for (const auto& tr : cur.trivia) text.append(tr.raw_text());
                                text.append(cur.raw_text);
                            }
                        }
                        auto sv = arena_.copy_string(text);
                        std::vector<Trivia> triv(left.trivia.begin(), left.trivia.end());
                        triv.push_back(Trivia::from_text(TriviaKind::BlockComment, sv));
                        auto triv_span = arena_.copy_span<Trivia>(triv);
                        pasted.emplace_back(TokenKind::EmptyMacroArgument, std::string_view{}, left.location, triv_span);
                        continue;
                    }
                    if (left.kind == TokenKind::Slash && right.kind == TokenKind::Slash) {
                        std::string text = "//";
                        while (k < substituted.size()) {
                            bool has_eol = false;
                            for (const auto& tr : substituted[k].trivia) {
                                if (tr.kind == TriviaKind::EndOfLine) { has_eol = true; break; }
                            }
                            if (has_eol) break;
                            Token cur = substituted[k++];
                            if (cur.kind != TokenKind::MacroPaste && cur.kind != TokenKind::EmptyMacroArgument) {
                                for (const auto& tr : cur.trivia) text.append(tr.raw_text());
                                text.append(cur.raw_text);
                            }
                        }
                        auto sv = arena_.copy_string(text);
                        std::vector<Trivia> triv(left.trivia.begin(), left.trivia.end());
                        triv.push_back(Trivia::from_text(TriviaKind::LineComment, sv));
                        auto triv_span = arena_.copy_span<Trivia>(triv);
                        pasted.emplace_back(TokenKind::EmptyMacroArgument, std::string_view{}, left.location, triv_span);
                        continue;
                    }
                    std::vector<Token> joined;
                    if (Lexer::concatenate_tokens(arena_, options_.lexer_options, kv, left, right, joined)) {
                        pasted.insert(pasted.end(), joined.begin(), joined.end());
                    } else {
                        pasted.push_back(left);
                        pasted.push_back(right);
                    }
                } else {
                    pasted.push_back(right);
                }
            }
            continue;
        }
        pasted.push_back(substituted[k++]);
    }

    // Pass 3: strip empty markers and relocate into expansion buffer
    std::vector<Token> output;
    output.reserve(pasted.size());
    uint32_t offset = 0;
    std::vector<Trivia> carry;
    for (const auto& raw_tok : pasted) {
        Token tok = raw_tok;
        if (tok.kind == TokenKind::EmptyMacroArgument) {
            carry.insert(carry.end(), tok.trivia.begin(), tok.trivia.end());
            continue;
        }
        if (!carry.empty()) {
            std::vector<Trivia> merged;
            merged.reserve(carry.size() + tok.trivia.size());
            merged.insert(merged.end(), carry.begin(), carry.end());
            merged.insert(merged.end(), tok.trivia.begin(), tok.trivia.end());
            carry.clear();
            tok = tok.with_trivia(arena_.copy_vec(merged));
        }
        if (output.empty() && !tok.trivia.empty()) {
            std::vector<Trivia> filtered;
            for (const auto& t : tok.trivia) {
                if (t.kind != TriviaKind::Whitespace)
                    filtered.push_back(t);
            }
            tok = tok.with_trivia(Trivia::make_span(arena_, filtered));
        }
        tok = tok.with_location(SourceLocation{exp_buf, offset});
        offset += static_cast<uint32_t>(std::max<size_t>(1, tok.raw_text.size()));
        output.push_back(tok);
    }
    return output;
}

} // namespace vfe::parsing
