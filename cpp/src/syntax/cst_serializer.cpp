#include "slang/syntax/cst_serializer.hpp"

#include "slang/parsing/lexer_facts.hpp"

namespace slang::syntax {

void CstJsonVisitor::write_invalid_node(std::span<const SyntaxChild> children) {
    start_node(SyntaxKind::Unknown);
    writer_.write_raw_property_name("children");
    writer_.write_start_array();
    for (const auto& ch : children) {
        if (ch.is_node())
            write_cst_json_node(*ch.node(), *this);
        else if (ch.token().is_valid())
            write_token_value(ch.token());
    }
    writer_.write_end_array();
    end_node();
}

void CstJsonVisitor::write_trivia(const parsing::Trivia& trivia, bool expanded) {
    writer_.write_start_object();
    writer_.write_raw_property_prequoted("kind", parsing::to_quoted_json(trivia.kind));

    if (expanded)
        writer_.write_bool_true("fromExpansion");

    if (trivia.fast_text_id != 0) {
        writer_.write_raw_property_prequoted("text", parsing::fast_trivia_quoted_json(trivia.fast_text_id));
    } else {
        switch (trivia.payload_kind) {
            case parsing::TriviaPayloadKind::RawText:
                writer_.write_raw_property_escaped("text", trivia.raw_text());
                break;
            case parsing::TriviaPayloadKind::Syntax:
                if (const auto* sn = trivia.syntax_node()) {
                    writer_.write_raw_property_name("syntax");
                    write_cst_json_node(*sn, *this);
                }
                break;
            case parsing::TriviaPayloadKind::SkippedTokens:
                writer_.write_raw_property_name("tokens");
                writer_.write_start_array();
                for (const auto& tok : trivia.skipped_tokens())
                    write_token_value(tok);
                writer_.write_end_array();
                break;
        }
    }

    writer_.write_end_object();
}

void CstJsonVisitor::write_trivia_list(std::span<const parsing::Trivia> trivia, bool parent_expanded) {
    if (!has_expansions_) {
        for (const auto& t : trivia) {
            if (should_write_trivia(t))
                write_trivia(t, false);
        }
        return;
    }

    size_t group_start = 0;
    for (size_t i = 0; i < trivia.size(); i++) {
        if (auto loc = trivia[i].get_explicit_location()) {
            bool expanded = is_expanded_loc(*loc);
            for (size_t j = group_start; j <= i; j++) {
                if (should_write_trivia(trivia[j]))
                    write_trivia(trivia[j], expanded);
            }
            group_start = i + 1;
        }
    }
    for (size_t j = group_start; j < trivia.size(); j++) {
        if (should_write_trivia(trivia[j]))
            write_trivia(trivia[j], parent_expanded);
    }
}

void CstJsonVisitor::write_token_value(const parsing::Token& token) {
    if (mode_ == CstJsonMode::SimpleTokens) {
        if (!token.missing) {
            auto fq = parsing::LexerFacts::get_fixed_text_quoted_json(token.kind);
            if (!fq.empty()) {
                writer_.write_prequoted_value(fq);
                return;
            }
        }
        writer_.write_escaped_value(token.raw_text);
        return;
    }

    writer_.write_start_object();
    writer_.write_raw_property_prequoted("kind", parsing::to_quoted_json(token.kind));

    if (!token.missing) {
        auto fq = parsing::LexerFacts::get_fixed_text_quoted_json(token.kind);
        if (!fq.empty())
            writer_.write_raw_property_prequoted("text", fq);
        else
            writer_.write_raw_property_escaped("text", token.raw_text);
    } else {
        writer_.write_raw_property_escaped("text", token.raw_text);
    }

    bool expanded = is_expanded_loc(token.location);
    if (expanded)
        writer_.write_bool_true("fromExpansion");

    if (!token.trivia.empty()) {
        switch (mode_) {
            case CstJsonMode::Full:
                writer_.write_raw_property_name("trivia");
                writer_.write_start_array();
                write_trivia_list(token.trivia, expanded);
                writer_.write_end_array();
                break;
            case CstJsonMode::NoWhitespace: {
                bool any = false;
                for (const auto& t : token.trivia) {
                    if (should_write_trivia(t)) {
                        any = true;
                        break;
                    }
                }
                if (any) {
                    writer_.write_raw_property_name("trivia");
                    writer_.write_start_array();
                    write_trivia_list(token.trivia, expanded);
                    writer_.write_end_array();
                }
                break;
            }
            case CstJsonMode::SimpleTrivia: {
                std::string combined;
                for (const auto& t : token.trivia)
                    combined += t.to_text();
                writer_.write_raw_property_escaped("trivia", combined);
                break;
            }
            default:
                break;
        }
    }

    writer_.write_end_object();
}

void CstSerializer::serialize_tree_to_stream(std::ostream& out, const SyntaxNode& root,
                                             const text::SourceManager* sm, CstJsonMode mode,
                                             bool pretty) {
    text::FastJsonWriter writer(&out, pretty, 65536);
    writer.write_start_object();
    writer.write_raw_property_prequoted("kind", "\"SyntaxTree\"");
    writer.write_raw_property_name("root");
    CstJsonVisitor visitor(writer, mode, sm);
    write_cst_json_node(root, visitor);
    writer.write_end_object();
    writer.flush();
}

std::string CstSerializer::serialize_tree_to_string(const SyntaxNode& root,
                                                    const text::SourceManager* sm, CstJsonMode mode,
                                                    bool pretty) {
    size_t est = (sm && sm->total_source_length() > 0)
        ? std::min<size_t>(64 * 1024 * 1024,
                           std::max<size_t>(4096, sm->total_source_length() * (mode == CstJsonMode::Full ? 28 : 8)))
        : 4096;
    text::FastJsonWriter writer(pretty, est);
    writer.write_start_object();
    writer.write_raw_property_prequoted("kind", "\"SyntaxTree\"");
    writer.write_raw_property_name("root");
    CstJsonVisitor visitor(writer, mode, sm);
    write_cst_json_node(root, visitor);
    writer.write_end_object();
    return writer.str();
}

} // namespace slang::syntax
