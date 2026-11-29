#include <fstream>
#include <iostream>
#include <memory>
#include <optional>
#include <sstream>
#include <string>
#include <string_view>
#include <vector>

#include "slang/diagnostics/diagnostics.hpp"
#include "slang/parsing/lexer_facts.hpp"
#include "slang/parsing/preprocessor.hpp"
#include "slang/syntax/cst_serializer.hpp"
#include "slang/syntax/syntax_tree.hpp"
#include "slang/text/json_writer.hpp"
#include "slang/text/source_manager.hpp"
#include "slang/uhdm/elaborator.hpp"

using namespace slang::diagnostics;
using namespace slang::parsing;
using namespace slang::syntax;
using namespace slang::text;
using namespace slang::uhdm;

namespace {

std::optional<CstJsonMode> parse_cst_json_mode(std::string_view s) {
    if (s == "full") return CstJsonMode::Full;
    if (s == "no-whitespace") return CstJsonMode::NoWhitespace;
    if (s == "simple-trivia") return CstJsonMode::SimpleTrivia;
    if (s == "no-trivia") return CstJsonMode::NoTrivia;
    if (s == "simple-tokens") return CstJsonMode::SimpleTokens;
    return std::nullopt;
}

void print_usage() {
    std::cerr
        << "Usage: slang-cpp [options] <file.sv>...\n"
        << "Options:\n"
        << "  --cst-json <path>        Write CST JSON to <path> ('-' for stdout)\n"
        << "  --cst-json-mode <mode>   full | no-whitespace | simple-trivia | no-trivia | simple-tokens\n"
        << "  --uhdm <path>            Elaborate and write Cap'n Proto .uhdm binary to <path>\n"
        << "  --top <module>           Top module name for UHDM elaboration\n"
        << "  --uhdm-dump              Elaborate and print UHDM hierarchy summary\n"
        << "  -E, --preprocess         Print preprocessed output and exit\n"
        << "  -I <dir>                 Add include search directory\n"
        << "  -D <name>[=<val>]        Predefine macro\n"
        << "  -U <name>                Undefine macro\n"
        << "  --std <ver>              1364-2005 | 1800-2017 | 1800-2023\n"
        << "  --parse-only             Parse only (default)\n"
        << "  --roundtrip              Print reconstructed source from CST\n"
        << "  -h, --help               Show this help\n";
}

std::string read_stdin_all() {
    std::ostringstream oss;
    oss << std::cin.rdbuf();
    return oss.str();
}

} // namespace

int main(int argc, char** argv) {
    std::ios::sync_with_stdio(false);

    if (argc <= 1) {
        print_usage();
        return 1;
    }

    std::vector<std::string> files;
    std::vector<std::string> include_dirs;
    std::vector<std::string> predefines;
    std::vector<std::string> undefines;
    std::optional<std::string> cst_json_out;
    std::optional<std::string> uhdm_out;
    std::string top_module;
    bool uhdm_dump = false;
    CstJsonMode cst_json_mode = CstJsonMode::Full;
    bool preprocess_only = false;
    bool roundtrip = false;
    LanguageVersion lang_ver = LanguageVersion::V1800_2017;

    for (int i = 1; i < argc; ++i) {
        std::string_view arg(argv[i]);
        if (arg == "-h" || arg == "--help") {
            print_usage();
            return 0;
        } else if (arg == "--parse-only") {
            // default
        } else if (arg == "-E" || arg == "--preprocess") {
            preprocess_only = true;
        } else if (arg == "--roundtrip") {
            roundtrip = true;
        } else if (arg == "--uhdm-dump") {
            uhdm_dump = true;
        } else if (arg == "--uhdm") {
            if (++i >= argc) {
                std::cerr << "error: --uhdm requires an argument\n";
                return 1;
            }
            uhdm_out = argv[i];
        } else if (arg == "--top") {
            if (++i >= argc) {
                std::cerr << "error: --top requires an argument\n";
                return 1;
            }
            top_module = argv[i];
        } else if (arg == "--cst-json") {
            if (++i >= argc) {
                std::cerr << "error: --cst-json requires an argument\n";
                return 1;
            }
            cst_json_out = argv[i];
        } else if (arg == "--cst-json-mode") {
            if (++i >= argc) {
                std::cerr << "error: --cst-json-mode requires an argument\n";
                return 1;
            }
            auto parsed = parse_cst_json_mode(argv[i]);
            if (!parsed) {
                std::cerr << "error: unknown --cst-json-mode '" << argv[i] << "'\n";
                return 1;
            }
            cst_json_mode = *parsed;
        } else if (arg == "-I") {
            if (++i < argc) include_dirs.emplace_back(argv[i]);
        } else if (arg == "-D") {
            if (++i < argc) predefines.emplace_back(argv[i]);
        } else if (arg == "-U") {
            if (++i < argc) undefines.emplace_back(argv[i]);
        } else if (arg == "--std") {
            if (++i < argc) {
                auto v = LexerFacts::parse_language_version(argv[i]);
                if (!v) {
                    std::cerr << "error: unsupported --std '" << argv[i] << "'\n";
                    return 1;
                }
                lang_ver = *v;
            }
        } else if (arg.starts_with("-I")) {
            include_dirs.emplace_back(arg.substr(2));
        } else if (arg.starts_with("-D")) {
            predefines.emplace_back(arg.substr(2));
        } else if (arg.starts_with("-U")) {
            undefines.emplace_back(arg.substr(2));
        } else if (arg.starts_with("--uhdm=")) {
            uhdm_out = std::string(arg.substr(7));
        } else if (arg.starts_with("--top=")) {
            top_module = std::string(arg.substr(6));
        } else if (arg.starts_with("--cst-json=")) {
            cst_json_out = std::string(arg.substr(11));
        } else if (arg.starts_with("--cst-json-mode=")) {
            auto mv = arg.substr(16);
            auto parsed = parse_cst_json_mode(mv);
            if (!parsed) {
                std::cerr << "error: unknown --cst-json-mode '" << mv << "'\n";
                return 1;
            }
            cst_json_mode = *parsed;
        } else {
            files.emplace_back(arg);
        }
    }

    ParseOptions options = ParseOptions::with_language_version(lang_ver);
    options.preprocessor.predefines = predefines;
    options.preprocessor.undefines = undefines;

    if (preprocess_only) {
        for (const auto& f : files) {
            auto sm = std::make_shared<SourceManager>();
            for (const auto& inc : include_dirs) sm->add_user_directory(inc);
            SourceBuffer buf;
            if (f == "-") {
                buf = sm->assign_text_with_name("<stdin>", read_stdin_all());
            } else {
                auto opt_buf = sm->read_source(f);
                if (!opt_buf) {
                    std::cerr << "error: " << f << ": could not read file\n";
                    return 1;
                }
                buf = *opt_buf;
            }
            slang::util::Arena arena;
            Diagnostics diags;
            Preprocessor pp(*sm, arena, diags, options.preprocessor);
            pp.push_source(buf);
            std::string out;
            while (true) {
                Token tok = pp.next();
                for (const auto& tr : tok.trivia) {
                    if (tr.kind != TriviaKind::Directive && tr.kind != TriviaKind::DisabledText) {
                        out.append(tr.to_text());
                    }
                }
                if (tok.kind == TokenKind::EndOfFile) break;
                out.append(tok.raw_text);
            }
            std::cout.write(out.data(), static_cast<std::streamsize>(out.size()));
            if (!diags.empty()) {
                std::cerr << DiagnosticEngine(*sm).report_all(diags);
            }
        }
        return 0;
    }

    std::vector<SyntaxTree> trees;
    trees.reserve(files.size());
    bool had_errors = false;

    for (const auto& f : files) {
        auto sm = std::make_shared<SourceManager>();
        for (const auto& inc : include_dirs) sm->add_user_directory(inc);

        std::optional<SyntaxTree> tree;
        if (f == "-") {
            auto buf = sm->assign_text_with_name("<stdin>", read_stdin_all());
            tree = SyntaxTree::from_buffer(buf, sm, options);
        } else {
            tree = SyntaxTree::from_file(f, sm, options);
        }
        if (!tree) {
            std::cerr << "error: " << f << ": could not read file\n";
            return 1;
        }
        if (!tree->diagnostics().empty()) {
            std::cerr << tree->format_diagnostics();
        }
        if (tree->diagnostics().has_errors()) {
            had_errors = true;
        }
        if (roundtrip) {
            auto src = tree->to_source_string();
            std::cout.write(src.data(), static_cast<std::streamsize>(src.size()));
        }
        trees.push_back(std::move(*tree));
    }

    if (cst_json_out) {
        std::ofstream file_stream;
        std::ostream* out = nullptr;
        if (*cst_json_out == "-") {
            out = &std::cout;
        } else {
            file_stream.open(*cst_json_out, std::ios::binary | std::ios::trunc);
            if (!file_stream) {
                std::cerr << "error writing " << *cst_json_out << ": could not open file\n";
                return 1;
            }
            out = &file_stream;
        }

        if (trees.size() == 1) {
            trees[0].write_cst_json(*out, cst_json_mode, true);
        } else {
            FastJsonWriter writer(out, true);
            writer.write_start_array();
            for (const auto& t : trees) {
                CstJsonVisitor visitor(writer, cst_json_mode, &t.source_manager());
                write_cst_json_node(t.root(), visitor);
            }
            writer.write_end_array();
            writer.flush();
        }
        out->put('\n');
        out->flush();
    }

    if (uhdm_out || uhdm_dump) {
        std::vector<const SyntaxTree*> ptrs;
        ptrs.reserve(trees.size());
        for (const auto& t : trees) ptrs.push_back(&t);
        ElaborationOptions elab_opts;
        elab_opts.top_module = top_module;
        auto res = UhdmElaborator::elaborate(ptrs, elab_opts);
        for (const auto& err : res.errors) {
            std::cerr << "elaboration error: " << err << "\n";
            had_errors = true;
        }
        if (res.ok()) {
            if (uhdm_dump) std::cout << res.database.dump_summary();
            if (uhdm_out) res.database.save(*uhdm_out);
        }
    }

    return had_errors ? 1 : 0;
}
