#pragma once

#include <memory>
#include <optional>
#include <ostream>
#include <string>
#include <string_view>

#include "slang/diagnostics/diagnostics.hpp"
#include "slang/parsing/parser_metadata.hpp"
#include "slang/parsing/preprocessor.hpp"
#include "slang/syntax/cst_serializer.hpp"
#include "slang/syntax/syntax_node.hpp"
#include "slang/syntax/syntax_printer.hpp"
#include "slang/text/source_manager.hpp"
#include "slang/util/arena.hpp"

namespace slang::parsing {
struct ParserOptions {
    size_t max_recursion_depth = 1024;
    LanguageVersion language_version = LanguageVersion::V1800_2017;
};
} // namespace slang::parsing

namespace slang::syntax {

struct ParseOptions {
    parsing::LanguageVersion language_version = parsing::LanguageVersion::V1800_2017;
    parsing::PreprocessorOptions preprocessor{};
    parsing::ParserOptions parser{};

    static ParseOptions with_language_version(parsing::LanguageVersion v) {
        ParseOptions o;
        o.language_version = v;
        o.preprocessor.language_version = v;
        o.preprocessor.lexer_options.language_version = v;
        o.parser.language_version = v;
        return o;
    }
};

/// Owns the bump-allocated Concrete Syntax Tree, SourceManager, Diagnostics, and ParserMetadata.
class SyntaxTree {
public:
    static SyntaxTree from_text(std::string text, std::string name = "<source>",
                                ParseOptions options = {});
    static std::optional<SyntaxTree> from_file(std::string_view path,
                                               std::shared_ptr<text::SourceManager> sm = nullptr,
                                               ParseOptions options = {});
    static SyntaxTree from_buffer(text::SourceBuffer buffer,
                                  std::shared_ptr<text::SourceManager> sm,
                                  ParseOptions options = {});
    static SyntaxTree from_buffers(std::span<const text::SourceBuffer> buffers,
                                   std::shared_ptr<text::SourceManager> sm,
                                   ParseOptions options = {});
    static SyntaxTree parse_expression(std::string text, ParseOptions options = {});
    static SyntaxTree parse_statement(std::string text, ParseOptions options = {});

    const SyntaxNode& root() const noexcept { return *root_; }
    const text::SourceManager& source_manager() const noexcept { return *sm_; }
    text::SourceManager& source_manager() noexcept { return *sm_; }
    const diagnostics::Diagnostics& diagnostics() const noexcept { return diagnostics_; }
    const parsing::ParserMetadata& metadata() const noexcept { return metadata_; }

    std::string format_diagnostics() const {
        return diagnostics::DiagnosticEngine(*sm_).report_all(diagnostics_);
    }

    std::string to_source_string() const {
        return SyntaxPrinter::print_node(*root_, sm_.get());
    }

    std::string to_cst_json(CstJsonMode mode = CstJsonMode::Full, bool pretty = false) const {
        return CstSerializer::serialize_tree_to_string(*root_, sm_.get(), mode, pretty);
    }

    void write_cst_json(std::ostream& out, CstJsonMode mode = CstJsonMode::Full,
                        bool pretty = false) const {
        CstSerializer::serialize_tree_to_stream(out, *root_, sm_.get(), mode, pretty);
    }

private:
    SyntaxTree(std::shared_ptr<util::Arena> arena,
               std::shared_ptr<text::SourceManager> sm,
               const SyntaxNode* root,
               diagnostics::Diagnostics diagnostics,
               parsing::ParserMetadata metadata)
        : arena_(std::move(arena)), sm_(std::move(sm)), root_(root),
          diagnostics_(std::move(diagnostics)), metadata_(std::move(metadata)) {}

    std::shared_ptr<util::Arena> arena_;
    std::shared_ptr<text::SourceManager> sm_;
    const SyntaxNode* root_ = nullptr;
    diagnostics::Diagnostics diagnostics_;
    parsing::ParserMetadata metadata_;
};

} // namespace slang::syntax
