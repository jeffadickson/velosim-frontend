#include <algorithm>
#include <charconv>
#include <future>
#include <fstream>
#include <iostream>
#include <memory>
#include <optional>
#include <sstream>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

#include "vfe/diagnostics/diagnostics.hpp"
#include "vfe/parsing/lexer_facts.hpp"
#include "vfe/parsing/preprocessor.hpp"
#include "vfe/syntax/cst_serializer.hpp"
#include "vfe/syntax/syntax_tree.hpp"
#include "vfe/text/json_writer.hpp"
#include "vfe/text/source_manager.hpp"
#include "vfe/uhdm/build_cache.hpp"
#include "vfe/uhdm/elaborator.hpp"

using namespace vfe::diagnostics;
using namespace vfe::parsing;
using namespace vfe::syntax;
using namespace vfe::text;
using namespace vfe::uhdm;

namespace {

std::optional<CstJsonMode> parse_cst_json_mode(std::string_view s) {
    if (s == "full") return CstJsonMode::Full;
    if (s == "no-whitespace") return CstJsonMode::NoWhitespace;
    if (s == "simple-trivia") return CstJsonMode::SimpleTrivia;
    if (s == "no-trivia") return CstJsonMode::NoTrivia;
    if (s == "simple-tokens") return CstJsonMode::SimpleTokens;
    return std::nullopt;
}

bool parse_param_override(std::string_view spec, std::unordered_map<std::string, int64_t>& out) {
    auto eq = spec.find('=');
    if (eq == std::string_view::npos || eq == 0 || eq + 1 >= spec.size()) return false;
    std::string_view name = spec.substr(0, eq);
    std::string_view val_sv = spec.substr(eq + 1);
    int base = 10;
    bool neg = false;
    if (!val_sv.empty() && val_sv[0] == '-') {
        neg = true;
        val_sv.remove_prefix(1);
    }
    if (val_sv.size() > 2 && val_sv[0] == '0' && (val_sv[1] == 'x' || val_sv[1] == 'X')) {
        base = 16;
        val_sv.remove_prefix(2);
    }
    int64_t val = 0;
    auto [ptr, ec] = std::from_chars(val_sv.data(), val_sv.data() + val_sv.size(), val, base);
    if (ec != std::errc{} || ptr != val_sv.data() + val_sv.size()) return false;
    out[std::string(name)] = neg ? -val : val;
    return true;
}

void print_usage() {
    std::cerr
        << "Usage: vfe-cpp [options] <file.sv>...\n"
        << "Options:\n"
        << "  --cst-json <path>        Write CST JSON to <path> ('-' for stdout)\n"
        << "  --cst-json-mode <mode>   full | no-whitespace | simple-trivia | no-trivia | simple-tokens\n"
        << "  --uhdm <path>            Elaborate and write Cap'n Proto .uhdm binary to <path>\n"
        << "  --top <module>           Top module name for UHDM elaboration\n"
        << "  -G, --param <NAME>=<VAL> Override top-module integer parameter\n"
        << "  --single-unit            Compile all input files as a single compilation unit\n"
        << "  --uhdm-dump              Elaborate and print UHDM hierarchy summary\n"
        << "  --skip-identical         (default) Reuse an existing --uhdm output when all inputs hash identically\n"
        << "  --no-skip-identical      Always re-elaborate and rewrite the --uhdm output\n"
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
    std::unordered_map<std::string, int64_t> param_overrides;
    std::optional<std::string> cst_json_out;
    std::optional<std::string> uhdm_out;
    std::string top_module;
    bool uhdm_dump = false;
    bool single_unit = false;
    bool skip_identical = true;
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
        } else if (arg == "--skip-identical") {
            skip_identical = true;
        } else if (arg == "--no-skip-identical") {
            skip_identical = false;
        } else if (arg == "--single-unit") {
            single_unit = true;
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
        } else if (arg == "-G" || arg == "--param") {
            if (++i >= argc || !parse_param_override(argv[i], param_overrides)) {
                std::cerr << "error: expected NAME=VAL after " << arg << "\n";
                return 1;
            }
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
        } else if (arg.starts_with("-G")) {
            if (!parse_param_override(arg.substr(2), param_overrides)) {
                std::cerr << "error: invalid -G override '" << arg.substr(2) << "'\n";
                return 1;
            }
        } else if (arg.starts_with("--param=")) {
            if (!parse_param_override(arg.substr(8), param_overrides)) {
                std::cerr << "error: invalid --param override '" << arg.substr(8) << "'\n";
                return 1;
            }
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
        if (single_unit && files.size() > 1) {
            auto sm = std::make_shared<SourceManager>();
            for (const auto& inc : include_dirs) sm->add_user_directory(inc);
            std::vector<SourceBuffer> buffers;
            buffers.reserve(files.size());
            for (const auto& f : files) {
                if (f == "-") {
                    buffers.push_back(sm->assign_text_with_name("<stdin>", read_stdin_all()));
                } else {
                    auto opt_buf = sm->read_source(f);
                    if (!opt_buf) {
                        std::cerr << "error: " << f << ": could not read file\n";
                        return 1;
                    }
                    buffers.push_back(*opt_buf);
                }
            }
            vfe::util::Arena arena;
            Diagnostics diags;
            Preprocessor pp(*sm, arena, diags, options.preprocessor);
            for (size_t i = buffers.size(); i-- > 0;) pp.push_source(buffers[i]);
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
            return 0;
        }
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
            vfe::util::Arena arena;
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

    std::optional<UhdmCacheKey> cache_key;
    if (skip_identical && uhdm_out && !uhdm_dump && !cst_json_out && !roundtrip &&
        std::find(files.begin(), files.end(), "-") == files.end()) {
        UhdmCacheKey k;
        k.top_module = top_module;
        k.language_version = lang_ver;
        k.single_unit = single_unit;
        k.input_files = files;
        k.include_dirs = include_dirs;
        k.predefines = predefines;
        k.undefines = undefines;
        k.param_overrides = param_overrides;
        if (UhdmBuildCache::try_check_hit(*uhdm_out, k)) return 0;
        cache_key = std::move(k);
    }

    std::vector<SyntaxTree> trees;
    trees.reserve(files.size());
    bool had_errors = false;

    if (single_unit && files.size() > 1) {
        auto sm = std::make_shared<SourceManager>();
        for (const auto& inc : include_dirs) sm->add_user_directory(inc);
        std::vector<SourceBuffer> buffers;
        buffers.reserve(files.size());
        for (const auto& f : files) {
            if (f == "-") {
                buffers.push_back(sm->assign_text_with_name("<stdin>", read_stdin_all()));
            } else {
                auto opt_buf = sm->read_source(f);
                if (!opt_buf) {
                    std::cerr << "error: " << f << ": could not read file\n";
                    return 1;
                }
                buffers.push_back(*opt_buf);
            }
        }
        SyntaxTree tree = SyntaxTree::from_buffers(buffers, sm, options);
        if (!tree.diagnostics().empty()) {
            std::cerr << tree.format_diagnostics();
        }
        if (tree.diagnostics().has_errors()) {
            had_errors = true;
        }
        if (roundtrip) {
            auto src = tree.to_source_string();
            std::cout.write(src.data(), static_cast<std::streamsize>(src.size()));
        }
        trees.push_back(std::move(tree));
    } else {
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

    // Hash sources/includes on background threads while elaboration and serialization run.
    std::optional<std::future<std::vector<UhdmCacheDep>>> dep_future;
    if (cache_key && !had_errors) {
        std::vector<std::string> loaded;
        for (const auto& t : trees) {
            auto p = t.source_manager().loaded_file_paths();
            loaded.insert(loaded.end(), p.begin(), p.end());
        }
        dep_future = UhdmBuildCache::begin_hash_dependencies(std::move(loaded));
    }

    if (uhdm_out || uhdm_dump) {
        std::vector<const SyntaxTree*> ptrs;
        ptrs.reserve(trees.size());
        for (const auto& t : trees) ptrs.push_back(&t);
        ElaborationOptions elab_opts;
        elab_opts.top_module = top_module;
        elab_opts.param_overrides = param_overrides;
        auto res = UhdmElaborator::elaborate(ptrs, elab_opts);
        for (const auto& err : res.errors) {
            std::cerr << "elaboration error: " << err << "\n";
            had_errors = true;
        }
        if (res.ok()) {
            if (uhdm_dump) std::cout << res.database.dump_summary();
            if (uhdm_out) res.database.save(*uhdm_out);
            if (uhdm_out && dep_future && !had_errors) UhdmBuildCache::save_manifest(*uhdm_out, *cache_key, *dep_future);
        }
    }

    return had_errors ? 1 : 0;
}
