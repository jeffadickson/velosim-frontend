#pragma once

#include <string>

#include "slang/parsing/token.hpp"
#include "slang/syntax/syntax_node.hpp"
#include "slang/text/source_manager.hpp"

namespace slang::syntax {

/// Expansion-aware lossless Concrete Syntax Tree printer.
class SyntaxPrinter {
public:
    bool include_trivia = true;
    bool include_missing = false;
    bool include_skipped = true;
    bool include_directives = true;
    bool include_comments = true;
    bool expand_macros = false;
    bool expand_includes = false;
    bool squash_newlines = false;

    explicit SyntaxPrinter(const text::SourceManager* sm = nullptr, size_t initial_cap = 0);

    SyntaxPrinter& print(const SyntaxNode& node);
    void print_token(const parsing::Token& token);
    void print_trivia(const parsing::Trivia& trivia);

    const std::string& str() const noexcept { return out_; }
    std::string take_string() noexcept { return std::move(out_); }

    static std::string print_node(const SyntaxNode& node, const text::SourceManager* sm = nullptr);

private:
    bool should_print_token(const parsing::Token& token) const noexcept;

    const text::SourceManager* sm_ = nullptr;
    std::string out_;
    bool check_expansions_ = false;
};

} // namespace slang::syntax
