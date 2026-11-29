#include "slang/syntax/syntax_tree.hpp"

#include "slang/parsing/parser.hpp"

namespace slang::syntax {

SyntaxTree SyntaxTree::from_text(std::string text, std::string name, ParseOptions options) {
    auto sm = std::make_shared<text::SourceManager>();
    auto buf = sm->assign_text_with_name(std::move(name), std::move(text));
    return from_buffer(buf, std::move(sm), std::move(options));
}

std::optional<SyntaxTree> SyntaxTree::from_file(std::string_view path,
                                                std::shared_ptr<text::SourceManager> sm,
                                                ParseOptions options) {
    if (!sm) sm = std::make_shared<text::SourceManager>();
    auto buf = sm->read_source(path);
    if (!buf) return std::nullopt;
    return from_buffer(*buf, std::move(sm), std::move(options));
}

SyntaxTree SyntaxTree::from_buffer(text::SourceBuffer buffer,
                                   std::shared_ptr<text::SourceManager> sm,
                                   ParseOptions options) {
    return from_buffers(std::span<const text::SourceBuffer>(&buffer, 1), std::move(sm), std::move(options));
}

SyntaxTree SyntaxTree::from_buffers(std::span<const text::SourceBuffer> buffers,
                                    std::shared_ptr<text::SourceManager> sm,
                                    ParseOptions options) {
    auto arena = std::make_shared<util::Arena>();
    diagnostics::Diagnostics diags;
    parsing::Preprocessor pp(*sm, *arena, diags, std::move(options.preprocessor));
    for (size_t i = buffers.size(); i-- > 0;)
        pp.push_source(buffers[i]);
    parsing::Parser parser(pp, options.parser);
    auto* unit = parser.parse_compilation_unit();
    return SyntaxTree(std::move(arena), std::move(sm), unit, std::move(diags),
                      std::move(parser.meta()));
}

SyntaxTree SyntaxTree::parse_expression(std::string text, ParseOptions options) {
    auto sm = std::make_shared<text::SourceManager>();
    auto arena = std::make_shared<util::Arena>();
    auto buf = sm->assign_text_with_name("<expression>", std::move(text));
    diagnostics::Diagnostics diags;
    parsing::Preprocessor pp(*sm, *arena, diags, std::move(options.preprocessor));
    pp.push_source(buf);
    parsing::Parser parser(pp, options.parser);
    auto* expr = parser.parse_expression();
    return SyntaxTree(std::move(arena), std::move(sm), expr, std::move(diags),
                      std::move(parser.meta()));
}

SyntaxTree SyntaxTree::parse_statement(std::string text, ParseOptions options) {
    auto sm = std::make_shared<text::SourceManager>();
    auto arena = std::make_shared<util::Arena>();
    auto buf = sm->assign_text_with_name("<statement>", std::move(text));
    diagnostics::Diagnostics diags;
    parsing::Preprocessor pp(*sm, *arena, diags, std::move(options.preprocessor));
    pp.push_source(buf);
    parsing::Parser parser(pp, options.parser);
    auto* stmt = parser.parse_statement();
    return SyntaxTree(std::move(arena), std::move(sm), stmt, std::move(diags),
                      std::move(parser.meta()));
}

} // namespace slang::syntax
