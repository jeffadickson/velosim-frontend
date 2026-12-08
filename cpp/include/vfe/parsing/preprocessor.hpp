#pragma once

#include <cstdint>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "vfe/diagnostics/diagnostics.hpp"
#include "vfe/numeric/time.hpp"
#include "vfe/parsing/lexer.hpp"
#include "vfe/parsing/token.hpp"
#include "vfe/syntax/all_syntax.g.hpp"
#include "vfe/text/source_manager.hpp"
#include "vfe/util/arena.hpp"

namespace vfe::parsing {

struct PreprocessorOptions {
    size_t max_include_depth = 1024;
    std::vector<std::string> predefines;
    std::vector<std::string> undefines;
    LanguageVersion language_version = LanguageVersion::V1800_2017;
    LexerOptions lexer_options{};
};

struct FormalMacroArg {
    std::string name;
    std::optional<std::vector<Token>> default_tokens;
};

struct MacroDefinition {
    std::string name;
    std::optional<std::vector<FormalMacroArg>> formal_args;
    std::vector<Token> body;
    text::SourceLocation location;
    bool is_intrinsic = false;
};

/// SystemVerilog preprocessor yielding lossless tokens with directive trivia.
class Preprocessor {
public:
    Preprocessor(text::SourceManager& source_manager, util::Arena& arena,
                 diagnostics::Diagnostics& diagnostics, PreprocessorOptions options = {});

    void push_source(text::SourceBuffer buffer);
    bool is_macro_defined(std::string_view name) const;
    Token next();

    TokenKind default_net_type() const noexcept { return default_net_type_; }
    TokenKind unconnected_drive() const noexcept { return unconnected_drive_; }
    std::optional<numeric::TimeScale> default_time_scale() const noexcept { return default_time_scale_; }
    bool in_cell_define() const noexcept { return in_cell_define_; }

    text::SourceManager& source_manager() noexcept { return sm_; }
    const text::SourceManager& source_manager() const noexcept { return sm_; }
    util::Arena& arena() noexcept { return arena_; }
    diagnostics::Diagnostics& diagnostics() noexcept { return diagnostics_; }
    const PreprocessorOptions& options() const noexcept { return options_; }

    KeywordVersion current_keyword_version() const noexcept {
        return !keyword_version_stack_.empty()
            ? keyword_version_stack_.back()
            : LexerFacts::get_default_keyword_version(options_.language_version);
    }

private:
    struct BranchEntry {
        bool any_taken = false;
        bool current_active = false;
        bool seen_else = false;
        text::SourceLocation location{};
    };

    struct ExpansionFrame {
        std::string macro_name;
        std::vector<Token> tokens;
        size_t index = 0;
    };

    void register_intrinsics();
    void apply_predefines();

    Token next_internal();
    std::optional<Token> next_from_expansion();
    const Token* peek_expansion_token() const noexcept;
    Token next_raw_token();
    bool is_next_raw_on_same_line(bool allow_directives = false, bool after_continuation = false) const noexcept;
    std::optional<Token> next_raw_on_same_line();
    bool is_next_char_open_paren() const noexcept;
    Token next_macro_def_token();
    Token next_token_for_macro_call();
    std::pair<std::string_view, Token> skip_disabled_branch();

    void push_directive_trivia(const syntax::SyntaxNode* node);
    void push_directive_trivia(const syntax::SyntaxNode* node, const Token& directive);
    void handle_directive(const Token& directive);
    void handle_define(const Token& directive);
    void handle_undef(const Token& directive);

    std::pair<syntax::ConditionalDirectiveExpressionSyntax*, bool> parse_conditional_expr();
    std::pair<syntax::ConditionalDirectiveExpressionSyntax*, bool> parse_cond_or();
    std::pair<syntax::ConditionalDirectiveExpressionSyntax*, bool> parse_cond_and();
    std::pair<syntax::ConditionalDirectiveExpressionSyntax*, bool> parse_cond_primary();

    void handle_ifdef(const Token& directive, syntax::SyntaxKind kind);
    void handle_elsif(const Token& directive);
    void handle_else(const Token& directive);
    void handle_endif(const Token& directive);
    void handle_include(const Token& directive);
    void handle_timescale(const Token& directive);
    Token parse_timescale_token(text::SourceLocation fallback);
    static std::optional<numeric::TimeScaleValue> parse_ts_value(const Token& tok);
    void handle_default_nettype(const Token& directive);
    void handle_unconnected_drive(const Token& directive);
    void handle_begin_keywords(const Token& directive);
    void handle_line_directive(const Token& directive);
    void handle_pragma(const Token& directive);
    syntax::PragmaExpressionSyntax* parse_pragma_expr(const Token& first);
    void handle_macro_usage(const Token& directive);
    std::vector<Token> expand_actual_arg(std::vector<Token> arg_toks);
    std::vector<Token> expand_macro_body(
        const std::vector<Token>& body,
        const std::unordered_map<std::string_view, std::span<const Token>>& arg_map,
        text::BufferID exp_buf);

    text::SourceManager& sm_;
    util::Arena& arena_;
    diagnostics::Diagnostics& diagnostics_;
    PreprocessorOptions options_;

    std::unordered_map<std::string, MacroDefinition> macros_;
    std::unordered_set<std::string> active_macros_;
    std::vector<Lexer> lexer_stack_;
    std::vector<ExpansionFrame> expansion_stack_;
    std::vector<BranchEntry> branch_stack_;
    std::vector<KeywordVersion> keyword_version_stack_;
    std::vector<Trivia> pending_trivia_;
    std::vector<Token> scratch_tokens_;
    // Expansion-stack floors of active expand_actual_arg calls.
    std::vector<size_t> actual_arg_floors_;

    TokenKind default_net_type_ = TokenKind::WireKeyword;
    TokenKind unconnected_drive_ = TokenKind::Unknown;
    std::optional<numeric::TimeScale> default_time_scale_;
    bool in_cell_define_ = false;
};

} // namespace vfe::parsing
