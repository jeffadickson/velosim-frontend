#pragma once

#include <ostream>
#include <span>
#include <string>
#include <string_view>

#include "slang/parsing/token.hpp"
#include "slang/syntax/syntax_node.hpp"
#include "slang/text/json_writer.hpp"
#include "slang/text/source_manager.hpp"

namespace slang::syntax {

enum class CstJsonMode : uint8_t {
    Full,
    NoWhitespace,
    SimpleTrivia,
    NoTrivia,
    SimpleTokens,
};

class CstJsonVisitor {
public:
    CstJsonVisitor(text::FastJsonWriter& writer, CstJsonMode mode, const text::SourceManager* sm)
        : writer_(writer), mode_(mode), sm_(sm),
          has_expansions_(sm != nullptr && sm->has_expansions()) {}

    void start_node(SyntaxKind kind) {
        writer_.write_start_object();
        writer_.write_raw_property_prequoted("kind", to_quoted_json(kind));
    }

    void end_node() { writer_.write_end_object(); }

    void write_invalid_node(std::span<const SyntaxChild> children);

    void write_token(std::string_view name, const parsing::Token& token) {
        if (token.raw_text.empty()) {
            if (mode_ == CstJsonMode::SimpleTokens || mode_ == CstJsonMode::NoTrivia)
                return;
            if (token.trivia.empty())
                return;
        }
        writer_.write_raw_property_name(name);
        write_token_value(token);
    }

    void write_node(std::string_view name, const SyntaxNode& node) {
        writer_.write_raw_property_name(name);
        write_cst_json_node(node, *this);
    }

    void write_optional_node(std::string_view name, const SyntaxNode* node) {
        if (!node) return;
        writer_.write_raw_property_name(name);
        write_cst_json_node(*node, *this);
    }

    void write_token_list(std::string_view name, TokenList list) {
        if (list.empty()) return;
        writer_.write_raw_property_name(name);
        writer_.write_start_array();
        for (const auto& tok : list)
            write_token_value(tok);
        writer_.write_end_array();
    }

    template<typename T>
    void write_syntax_list(std::string_view name, SyntaxList<T> list) {
        if (list.empty()) return;
        writer_.write_raw_property_name(name);
        writer_.write_start_array();
        for (const auto* item : list)
            write_cst_json_node(*item, *this);
        writer_.write_end_array();
    }

    template<typename T>
    void write_separated_syntax_list(std::string_view name, SeparatedSyntaxList<T> list) {
        if (list.empty()) return;
        writer_.write_raw_property_name(name);
        writer_.write_start_array();
        for (const auto& el : list.elements()) {
            if (el.is_node())
                write_cst_json_node(*el.node(), *this);
            else
                write_token_value(el.token());
        }
        writer_.write_end_array();
    }

private:
    bool is_expanded_loc(text::SourceLocation loc) const noexcept {
        return has_expansions_ && sm_->is_preprocessed_loc(loc);
    }

    bool should_write_trivia(const parsing::Trivia& t) const noexcept {
        return mode_ != CstJsonMode::NoWhitespace ||
               (t.kind != parsing::TriviaKind::Whitespace && t.kind != parsing::TriviaKind::EndOfLine);
    }

    void write_trivia(const parsing::Trivia& trivia, bool expanded);
    void write_trivia_list(std::span<const parsing::Trivia> trivia, bool parent_expanded);
    void write_token_value(const parsing::Token& token);

    text::FastJsonWriter& writer_;
    CstJsonMode mode_;
    const text::SourceManager* sm_;
    bool has_expansions_;
};

class CstSerializer {
public:
    static void serialize_tree_to_stream(std::ostream& out, const SyntaxNode& root,
                                         const text::SourceManager* sm, CstJsonMode mode,
                                         bool pretty);
    static std::string serialize_tree_to_string(const SyntaxNode& root,
                                                const text::SourceManager* sm, CstJsonMode mode,
                                                bool pretty);
};

} // namespace slang::syntax
