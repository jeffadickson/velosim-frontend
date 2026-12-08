#include "vfe/syntax/syntax_printer.hpp"

namespace vfe::syntax {

std::string SyntaxNode::to_source_string() const {
    return SyntaxPrinter::print_node(*this);
}

SyntaxPrinter::SyntaxPrinter(const text::SourceManager* sm, size_t initial_cap) : sm_(sm) {
    size_t cap = initial_cap > 0
        ? initial_cap
        : (sm && sm->total_source_length() > 0 ? sm->total_source_length() : 256);
    out_.reserve(cap);
}

SyntaxPrinter& SyntaxPrinter::print(const SyntaxNode& node) {
    check_expansions_ = sm_ != nullptr &&
        ((!expand_macros && sm_->has_macros()) || (!expand_includes && sm_->has_includes()));
    print_syntax_node(node, *this);
    return *this;
}

bool SyntaxPrinter::should_print_token(const parsing::Token& token) const noexcept {
    if (!check_expansions_)
        return true;
    auto loc = token.location;
    if (!expand_macros && sm_->is_macro_loc(loc)) return false;
    if (!expand_includes && sm_->is_included_file_loc(loc)) return false;
    return true;
}

void SyntaxPrinter::print_token(const parsing::Token& token) {
    if (token.is_empty())
        return;
    bool print_tok = should_print_token(token);
    if (include_trivia) {
        for (const auto& t : token.trivia) {
            if (print_tok || t.kind == parsing::TriviaKind::Directive ||
                t.kind == parsing::TriviaKind::SkippedTokens ||
                t.kind == parsing::TriviaKind::SkippedSyntax ||
                t.kind == parsing::TriviaKind::DisabledText)
                print_trivia(t);
        }
    }
    if (print_tok && (!token.missing || include_missing))
        out_.append(token.raw_text);
}

void SyntaxPrinter::print_trivia(const parsing::Trivia& trivia) {
    switch (trivia.kind) {
        case parsing::TriviaKind::LineComment:
        case parsing::TriviaKind::BlockComment:
            if (!include_comments) return;
            break;
        case parsing::TriviaKind::Directive:
            if (!include_directives) return;
            break;
        case parsing::TriviaKind::SkippedTokens:
        case parsing::TriviaKind::SkippedSyntax:
        case parsing::TriviaKind::DisabledText:
            if (!include_skipped) return;
            break;
        case parsing::TriviaKind::EndOfLine:
            if (squash_newlines) {
                out_.push_back(' ');
                return;
            }
            break;
        default:
            break;
    }

    switch (trivia.payload_kind) {
        case parsing::TriviaPayloadKind::RawText:
            out_.append(trivia.raw_text());
            break;
        case parsing::TriviaPayloadKind::SkippedTokens:
            for (const auto& tok : trivia.skipped_tokens())
                print_token(tok);
            break;
        case parsing::TriviaPayloadKind::Syntax:
            if (const auto* sn = trivia.syntax_node())
                print_syntax_node(*sn, *this);
            break;
    }
}

std::string SyntaxPrinter::print_node(const SyntaxNode& node, const text::SourceManager* sm) {
    SyntaxPrinter p(sm);
    p.print(node);
    return p.take_string();
}

} // namespace vfe::syntax
