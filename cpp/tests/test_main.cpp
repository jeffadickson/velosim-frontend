#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <filesystem>
#include <fstream>
#include <functional>
#include <iostream>
#include <map>
#include <memory>
#include <random>
#include <sstream>
#include <stdexcept>
#include <string>
#include <set>
#include <string_view>
#ifdef _WIN32
#include <process.h>
#define VFE_GETPID() _getpid()
#else
#include <sys/wait.h>
#include <unistd.h>
#define VFE_GETPID() getpid()
#endif
#include <variant>
#include <vector>

#include "vfe/diagnostics/diag_code.g.hpp"
#include "vfe/diagnostics/diagnostics.hpp"
#include "vfe/numeric/sv_int.hpp"
#include "vfe/numeric/time.hpp"
#include "vfe/parsing/lexer.hpp"
#include "vfe/parsing/preprocessor.hpp"
#include "vfe/syntax/all_syntax.g.hpp"
#include "vfe/syntax/syntax_tree.hpp"
#include "vfe/text/source_manager.hpp"
#include "vfe/uhdm/capnp_wire.hpp"
#include "vfe/uhdm/build_cache.hpp"
#include "vfe/uhdm/elaborator.hpp"
#include "vfe/uhdm/uhdm_graph.hpp"
#include "vfe/util/arena.hpp"
#include "vfe/util/contracts.hpp"
#include "vfe/util/simd.hpp"

using namespace vfe::diagnostics;
using namespace vfe::numeric;
using namespace vfe::parsing;
using namespace vfe::syntax;
using namespace vfe::text;
using namespace vfe::uhdm;
using namespace vfe::util;

namespace {

std::string upstream_slang_bin() {
    if (const char* env = std::getenv("SLANG_UPSTREAM_BIN"); env && *env)
        return env;
    return "/home/antigravity/upstream-slang/build/bin/slang";
}

int g_passed = 0;
int g_failed = 0;

void run_test(const char* name, const std::function<void()>& body) {
    try {
        body();
        std::cout << "  [PASS] " << name << "\n";
        ++g_passed;
    } catch (const std::exception& ex) {
        std::cerr << "  [FAIL] " << name << ": " << ex.what() << "\n";
        ++g_failed;
    }
}

void assert_true(bool cond, const std::string& msg = "assertion failed") {
    if (!cond) throw std::runtime_error(msg);
}

template<typename T, typename U>
void assert_eq(const T& actual, const U& expected, const std::string& msg = {}) {
    if (!(actual == expected)) {
        if (!msg.empty()) throw std::runtime_error(msg);
        std::ostringstream oss;
        oss << "assertion failed: values differ";
        throw std::runtime_error(oss.str());
    }
}

void assert_eq_str(std::string_view actual, std::string_view expected, const std::string& msg = {}) {
    if (actual != expected) {
        if (!msg.empty()) throw std::runtime_error(msg + " (expected '" + std::string(expected) + "', got '" + std::string(actual) + "')");
        throw std::runtime_error("expected '" + std::string(expected) + "', got '" + std::string(actual) + "'");
    }
}

struct LexResult {
    std::shared_ptr<Arena> arena;
    std::string source;
    std::vector<Token> tokens;
    Diagnostics diags;
};

LexResult lex_text(std::string src, LexerOptions opts = {}) {
    LexResult res;
    res.arena = std::make_shared<Arena>();
    res.source = std::move(src);
    Lexer lexer(BufferID(1), res.source, *res.arena, res.diags, opts);
    while (true) {
        Token tok = lexer.lex();
        res.tokens.push_back(tok);
        if (tok.kind == TokenKind::EndOfFile) break;
    }
    return res;
}

struct PpResult {
    std::vector<std::string> tokens;
    Diagnostics diags;
};

PpResult preprocess_tokens(std::string src) {
    SourceManager sm;
    auto buf = sm.assign_text(std::move(src));
    Arena arena;
    PpResult res;
    Preprocessor pp(sm, arena, res.diags);
    pp.push_source(buf);
    while (true) {
        Token tok = pp.next();
        if (tok.kind == TokenKind::EndOfFile) break;
        res.tokens.emplace_back(tok.raw_text);
    }
    return res;
}

std::string join_spaces(const std::vector<std::string>& v) {
    std::string out;
    for (size_t i = 0; i < v.size(); ++i) {
        if (i > 0) out.push_back(' ');
        out.append(v[i]);
    }
    return out;
}

SyntaxTree parse_ok(std::string src) {
    std::string copy = src;
    auto tree = SyntaxTree::from_text(std::move(copy));
    assert_true(tree.diagnostics().empty(), "unexpected diagnostics:\n" + tree.format_diagnostics());
    assert_eq_str(tree.to_source_string(), src, "lossless CST roundtrip mismatch");
    return tree;
}

// ============================================================================
// Minimal zero-dependency JSON parser & canonical formatter for differential tests
// ============================================================================

struct JsonValue {
    // A vector may name an incomplete element. Defer the by-value member
    // definition until JsonValue is complete, including on libstdc++ 14.
    struct Member;
    using Object = std::vector<Member>;
    using Array = std::vector<JsonValue>;
    std::variant<std::nullptr_t, bool, std::string, double, Array, Object> data;

    const JsonValue* find(std::string_view key) const;
};

struct JsonValue::Member {
    std::string key;
    JsonValue value;
};

const JsonValue* JsonValue::find(std::string_view key) const {
    if (auto* obj = std::get_if<Object>(&data)) {
        for (const auto& [k, v] : *obj) {
            if (k == key) return &v;
        }
    }
    return nullptr;
}

class MiniJsonParser {
public:
    explicit MiniJsonParser(std::string_view s) : s_(s) {}

    JsonValue parse() {
        skip_ws();
        auto v = parse_value();
        skip_ws();
        if (pos_ != s_.size()) throw std::runtime_error("trailing garbage in JSON");
        return v;
    }

private:
    void skip_ws() {
        while (pos_ < s_.size() && (s_[pos_] == ' ' || s_[pos_] == '\n' || s_[pos_] == '\r' || s_[pos_] == '\t'))
            ++pos_;
    }

    char peek() const { return pos_ < s_.size() ? s_[pos_] : '\0'; }
    char get() { return pos_ < s_.size() ? s_[pos_++] : '\0'; }

    JsonValue parse_value() {
        skip_ws();
        char c = peek();
        if (c == '{') return parse_object();
        if (c == '[') return parse_array();
        if (c == '"') return JsonValue{parse_string()};
        if (c == 't') { expect("true"); return JsonValue{true}; }
        if (c == 'f') { expect("false"); return JsonValue{false}; }
        if (c == 'n') { expect("null"); return JsonValue{nullptr}; }
        if (c == '-' || (c >= '0' && c <= '9')) return parse_number();
        throw std::runtime_error("unexpected char in JSON at offset " + std::to_string(pos_));
    }

    void expect(std::string_view lit) {
        if (s_.substr(pos_, lit.size()) != lit)
            throw std::runtime_error("expected '" + std::string(lit) + "' in JSON");
        pos_ += lit.size();
    }

    std::string parse_string() {
        if (get() != '"') throw std::runtime_error("expected '\"'");
        std::string out;
        while (pos_ < s_.size()) {
            char c = get();
            if (c == '"') return out;
            if (c == '\\') {
                char e = get();
                switch (e) {
                    case '"': out.push_back('"'); break;
                    case '\\': out.push_back('\\'); break;
                    case '/': out.push_back('/'); break;
                    case 'b': out.push_back('\b'); break;
                    case 'f': out.push_back('\f'); break;
                    case 'n': out.push_back('\n'); break;
                    case 'r': out.push_back('\r'); break;
                    case 't': out.push_back('\t'); break;
                    case 'u': {
                        if (pos_ + 4 > s_.size()) throw std::runtime_error("truncated \\u escape");
                        unsigned code = 0;
                        for (int i = 0; i < 4; ++i) {
                            char h = get();
                            code <<= 4;
                            if (h >= '0' && h <= '9') code |= static_cast<unsigned>(h - '0');
                            else if (h >= 'a' && h <= 'f') code |= static_cast<unsigned>(h - 'a' + 10);
                            else if (h >= 'A' && h <= 'F') code |= static_cast<unsigned>(h - 'A' + 10);
                            else throw std::runtime_error("invalid hex in \\u escape");
                        }
                        if (code < 0x80) {
                            out.push_back(static_cast<char>(code));
                        } else if (code < 0x800) {
                            out.push_back(static_cast<char>(0xC0 | (code >> 6)));
                            out.push_back(static_cast<char>(0x80 | (code & 0x3F)));
                        } else {
                            out.push_back(static_cast<char>(0xE0 | (code >> 12)));
                            out.push_back(static_cast<char>(0x80 | ((code >> 6) & 0x3F)));
                            out.push_back(static_cast<char>(0x80 | (code & 0x3F)));
                        }
                        break;
                    }
                    default: throw std::runtime_error("invalid escape in JSON");
                }
            } else {
                out.push_back(c);
            }
        }
        throw std::runtime_error("unterminated JSON string");
    }

    JsonValue parse_number() {
        size_t start = pos_;
        if (peek() == '-') get();
        while (pos_ < s_.size() && (std::isdigit(static_cast<unsigned char>(s_[pos_])) ||
                                    s_[pos_] == '.' || s_[pos_] == 'e' || s_[pos_] == 'E' ||
                                    s_[pos_] == '+' || s_[pos_] == '-')) {
            ++pos_;
        }
        std::string num(s_.substr(start, pos_ - start));
        return JsonValue{std::stod(num)};
    }

    JsonValue parse_array() {
        get(); // '['
        JsonValue::Array arr;
        skip_ws();
        if (peek() == ']') { get(); return JsonValue{std::move(arr)}; }
        while (true) {
            arr.push_back(parse_value());
            skip_ws();
            if (peek() == ',') { get(); continue; }
            if (peek() == ']') { get(); break; }
            throw std::runtime_error("expected ',' or ']' in JSON array");
        }
        return JsonValue{std::move(arr)};
    }

    JsonValue parse_object() {
        get(); // '{'
        JsonValue::Object obj;
        skip_ws();
        if (peek() == '}') { get(); return JsonValue{std::move(obj)}; }
        while (true) {
            skip_ws();
            std::string key = parse_string();
            skip_ws();
            if (get() != ':') throw std::runtime_error("expected ':' in JSON object");
            JsonValue val = parse_value();
            obj.emplace_back(std::move(key), std::move(val));
            skip_ws();
            if (peek() == ',') { get(); continue; }
            if (peek() == '}') { get(); break; }
            throw std::runtime_error("expected ',' or '}' in JSON object");
        }
        return JsonValue{std::move(obj)};
    }

    std::string_view s_;
    size_t pos_ = 0;
};

void format_canonical_json(const JsonValue& v, std::string& out, int indent) {
    auto write_indent = [&](int n) { out.append(static_cast<size_t>(n) * 2, ' '); };
    auto write_str = [&](const std::string& s) {
        out.push_back('"');
        for (unsigned char c : s) {
            switch (c) {
                case '"': out.append("\\\""); break;
                case '\\': out.append("\\\\"); break;
                case '\b': out.append("\\b"); break;
                case '\f': out.append("\\f"); break;
                case '\n': out.append("\\n"); break;
                case '\r': out.append("\\r"); break;
                case '\t': out.append("\\t"); break;
                default:
                    if (c < 0x20) {
                        char buf[8];
                        std::snprintf(buf, sizeof(buf), "\\u%04x", c);
                        out.append(buf);
                    } else {
                        out.push_back(static_cast<char>(c));
                    }
                    break;
            }
        }
        out.push_back('"');
    };

    if (std::holds_alternative<std::nullptr_t>(v.data)) {
        out.append("null");
    } else if (auto* b = std::get_if<bool>(&v.data)) {
        out.append(*b ? "true" : "false");
    } else if (auto* s = std::get_if<std::string>(&v.data)) {
        write_str(*s);
    } else if (auto* d = std::get_if<double>(&v.data)) {
        std::ostringstream oss;
        oss << *d;
        out.append(oss.str());
    } else if (auto* arr = std::get_if<JsonValue::Array>(&v.data)) {
        if (arr->empty()) {
            out.append("[]");
        } else {
            out.append("[\n");
            for (size_t i = 0; i < arr->size(); ++i) {
                write_indent(indent + 1);
                format_canonical_json((*arr)[i], out, indent + 1);
                if (i + 1 < arr->size()) out.push_back(',');
                out.push_back('\n');
            }
            write_indent(indent);
            out.push_back(']');
        }
    } else if (auto* obj = std::get_if<JsonValue::Object>(&v.data)) {
        if (obj->empty()) {
            out.append("{}");
        } else {
            out.append("{\n");
            for (size_t i = 0; i < obj->size(); ++i) {
                write_indent(indent + 1);
                write_str((*obj)[i].key);
                out.append(": ");
                format_canonical_json((*obj)[i].value, out, indent + 1);
                if (i + 1 < obj->size()) out.push_back(',');
                out.push_back('\n');
            }
            write_indent(indent);
            out.push_back('}');
        }
    }
}

std::string canonical_json(std::string_view raw, bool extract_first_syntax_tree) {
    JsonValue root = MiniJsonParser(raw).parse();
    const JsonValue* target = &root;
    if (extract_first_syntax_tree) {
        const JsonValue* trees = root.find("syntaxTrees");
        if (!trees) throw std::runtime_error("missing syntaxTrees");
        auto* arr = std::get_if<JsonValue::Array>(&trees->data);
        if (!arr || arr->empty()) throw std::runtime_error("empty syntaxTrees");
        target = &(*arr)[0];
    }
    std::string out;
    format_canonical_json(*target, out, 0);
    return out;
}

std::string run_upstream_cst_json(const std::string& oracle, std::string_view src, const char* mode = "full") {
#ifdef _WIN32
    (void)oracle;
    (void)src;
    (void)mode;
    throw std::runtime_error("POSIX fork/pipe unavailable on Win32");
#else
    int in_pipe[2];
    int out_pipe[2];
    if (pipe(in_pipe) != 0 || pipe(out_pipe) != 0)
        throw std::runtime_error("pipe() failed");

    pid_t pid = fork();
    if (pid < 0) throw std::runtime_error("fork() failed");
    if (pid == 0) {
        dup2(in_pipe[0], STDIN_FILENO);
        dup2(out_pipe[1], STDOUT_FILENO);
        close(in_pipe[0]);
        close(in_pipe[1]);
        close(out_pipe[0]);
        close(out_pipe[1]);
        execl(oracle.c_str(), oracle.c_str(),
              "--parse-only", "--cst-json", "-", "--cst-json-mode", mode, "-",
              static_cast<char*>(nullptr));
        _exit(127);
    }

    close(in_pipe[0]);
    close(out_pipe[1]);

    size_t written = 0;
    while (written < src.size()) {
        ssize_t n = write(in_pipe[1], src.data() + written, src.size() - written);
        if (n <= 0) break;
        written += static_cast<size_t>(n);
    }
    close(in_pipe[1]);

    std::string stdout_data;
    char buf[4096];
    while (true) {
        ssize_t n = read(out_pipe[0], buf, sizeof(buf));
        if (n <= 0) break;
        stdout_data.append(buf, static_cast<size_t>(n));
    }
    close(out_pipe[0]);

    int status = 0;
    waitpid(pid, &status, 0);
    if (!WIFEXITED(status) || WEXITSTATUS(status) != 0) {
        throw std::runtime_error("upstream C++ slang failed (exit " + std::to_string(WEXITSTATUS(status)) + ")");
    }
    return canonical_json(stdout_data, true);
#endif
}

std::vector<std::string> split_lines(const std::string& s) {
    std::vector<std::string> lines;
    std::istringstream iss(s);
    std::string line;
    while (std::getline(iss, line)) lines.push_back(line);
    return lines;
}

void assert_cst_parity(const char* name, std::string src) {
    auto tree = parse_ok(src);
    std::string our_json = canonical_json(tree.to_cst_json(CstJsonMode::Full, false), false);

    std::string oracle = upstream_slang_bin();
    if (!std::filesystem::exists(oracle)) return;

    std::string ref_json = run_upstream_cst_json(oracle, src, "full");
    if (ref_json != our_json) {
        auto ref_lines = split_lines(ref_json);
        auto our_lines = split_lines(our_json);
        size_t max_lines = std::max(ref_lines.size(), our_lines.size());
        for (size_t i = 0; i < max_lines; ++i) {
            std::string rl = i < ref_lines.size() ? ref_lines[i] : "<EOF>";
            std::string ol = i < our_lines.size() ? our_lines[i] : "<EOF>";
            if (rl != ol) {
                throw std::runtime_error(
                    std::string("CST JSON mismatch for '") + name + "' at line " + std::to_string(i + 1) +
                    ":\n  upstream: " + rl + "\n  vfe-cpp: " + ol);
            }
        }
        throw std::runtime_error(std::string("CST JSON mismatch for '") + name + "'");
    }
}

} // namespace

int main() {
    // ========================================================================
    // 1. Lexer Unit Tests (8)
    // ========================================================================
    std::cout << "Running Lexer tests...\n";

    run_test("lexer_punctuation_and_operators", [] {
        const char* src = "' '{ { } [ ] ( ) ; : := :/ :: , . / * ** *> + ++ +: +/- +%- - -- -: -> ->> ~ ~& ~| ~^ $ ? # ## #-# #=# ^ ^~ = == ==? === => += -= /= *= &= |= %= ^= <<= <<<= >>= >>>= << >> <<< >>> ! != !=? !== % < <= <-> > >= | || |-> |=> @ @@ & && &&&";
        auto res = lex_text(src);
        assert_eq(res.diags.size(), size_t{0});

        const std::vector<TokenKind> expected = {
            TokenKind::Apostrophe, TokenKind::ApostropheOpenBrace, TokenKind::OpenBrace, TokenKind::CloseBrace,
            TokenKind::OpenBracket, TokenKind::CloseBracket, TokenKind::OpenParenthesis, TokenKind::CloseParenthesis,
            TokenKind::Semicolon, TokenKind::Colon, TokenKind::ColonEquals, TokenKind::ColonSlash, TokenKind::DoubleColon,
            TokenKind::Comma, TokenKind::Dot, TokenKind::Slash, TokenKind::Star, TokenKind::DoubleStar, TokenKind::StarArrow,
            TokenKind::Plus, TokenKind::DoublePlus, TokenKind::PlusColon, TokenKind::PlusDivMinus, TokenKind::PlusModMinus,
            TokenKind::Minus, TokenKind::DoubleMinus, TokenKind::MinusColon, TokenKind::MinusArrow, TokenKind::MinusDoubleArrow,
            TokenKind::Tilde, TokenKind::TildeAnd, TokenKind::TildeOr, TokenKind::TildeXor,
            TokenKind::Dollar, TokenKind::Question, TokenKind::Hash, TokenKind::DoubleHash, TokenKind::HashMinusHash, TokenKind::HashEqualsHash,
            TokenKind::Xor, TokenKind::XorTilde, TokenKind::Equals, TokenKind::DoubleEquals, TokenKind::DoubleEqualsQuestion,
            TokenKind::TripleEquals, TokenKind::EqualsArrow,
            TokenKind::PlusEqual, TokenKind::MinusEqual, TokenKind::SlashEqual, TokenKind::StarEqual,
            TokenKind::AndEqual, TokenKind::OrEqual, TokenKind::PercentEqual, TokenKind::XorEqual,
            TokenKind::LeftShiftEqual, TokenKind::TripleLeftShiftEqual, TokenKind::RightShiftEqual, TokenKind::TripleRightShiftEqual,
            TokenKind::LeftShift, TokenKind::RightShift, TokenKind::TripleLeftShift, TokenKind::TripleRightShift,
            TokenKind::Exclamation, TokenKind::ExclamationEquals, TokenKind::ExclamationEqualsQuestion, TokenKind::ExclamationDoubleEquals,
            TokenKind::Percent, TokenKind::LessThan, TokenKind::LessThanEquals, TokenKind::LessThanMinusArrow,
            TokenKind::GreaterThan, TokenKind::GreaterThanEquals,
            TokenKind::Or, TokenKind::DoubleOr, TokenKind::OrMinusArrow, TokenKind::OrEqualsArrow,
            TokenKind::At, TokenKind::DoubleAt, TokenKind::And, TokenKind::DoubleAnd, TokenKind::TripleAnd,
            TokenKind::EndOfFile,
        };
        assert_eq(res.tokens.size(), expected.size());
        for (size_t i = 0; i < expected.size(); ++i) {
            assert_eq(res.tokens[i].kind, expected[i], "token kind mismatch at index " + std::to_string(i));
        }
    });

    run_test("lexer_colon_before_comment_not_colon_slash", [] {
        auto res = lex_text("foo:// comment\nbar:/* block */baz");
        assert_eq(res.diags.size(), size_t{0});
        assert_eq(res.tokens[0].kind, TokenKind::Identifier);
        assert_eq(res.tokens[1].kind, TokenKind::Colon);
        assert_eq(res.tokens[2].kind, TokenKind::Identifier);
        assert_eq(res.tokens[3].kind, TokenKind::Colon);
        assert_eq(res.tokens[4].kind, TokenKind::Identifier);
    });

    run_test("lexer_numeric_and_time_literals", [] {
        auto res = lex_text("42 1_000_000 3.14 2.5e-3 10ns 1.5ps 1step '0 '1 'x 'z 'h 'sb");
        assert_eq(res.diags.size(), size_t{0});
        assert_eq(res.tokens[0].kind, TokenKind::IntegerLiteral);
        assert_eq(res.tokens[0].int_value()->as_u64(), uint64_t{42});
        assert_eq(res.tokens[1].int_value()->as_u64(), uint64_t{1000000});
        assert_eq(res.tokens[2].kind, TokenKind::RealLiteral);
        assert_true(std::abs(*res.tokens[2].real_value() - 3.14) < 1e-12);
        assert_eq(res.tokens[3].kind, TokenKind::RealLiteral);
        assert_true(std::abs(*res.tokens[3].real_value() - 0.0025) < 1e-12);
        assert_eq(res.tokens[4].kind, TokenKind::TimeLiteral);
        assert_true(res.tokens[4].value.kind == TokenValueKind::Time &&
                    std::abs(res.tokens[4].value.time.value - 10.0) < 1e-12 &&
                    res.tokens[4].value.time.unit == TimeUnit::Nanoseconds);
        assert_eq(res.tokens[5].kind, TokenKind::TimeLiteral);
        assert_true(res.tokens[5].value.kind == TokenValueKind::Time &&
                    std::abs(res.tokens[5].value.time.value - 1.5) < 1e-12 &&
                    res.tokens[5].value.time.unit == TimeUnit::Picoseconds);
        assert_eq(res.tokens[6].kind, TokenKind::OneStep);
        assert_eq(*res.tokens[7].bit_value(), Logic::Zero);
        assert_eq(*res.tokens[8].bit_value(), Logic::One);
        assert_eq(*res.tokens[9].bit_value(), Logic::X);
        assert_eq(*res.tokens[10].bit_value(), Logic::Z);
        assert_eq(res.tokens[11].kind, TokenKind::IntegerBase);
        assert_eq(res.tokens[12].kind, TokenKind::IntegerBase);
        assert_true(res.tokens[12].numeric_flags.is_signed());
    });

    run_test("lexer_string_literals_and_escapes", [] {
        auto res = lex_text("\"hello\\n\\t\\\\\\\"\\x41\\101\" \"line1\\\nline2\"");
        assert_eq(res.diags.size(), size_t{0});
        assert_eq(res.tokens[0].kind, TokenKind::StringLiteral);
        assert_eq_str(res.tokens[0].value_text(), "hello\n\t\\\"AA");
        assert_eq_str(res.tokens[1].value_text(), "line1line2");
    });

    run_test("lexer_sv2023_triple_quoted_strings", [] {
        Arena arena;
        Diagnostics diags;
        LexerOptions opts;
        opts.language_version = LanguageVersion::V1800_2023;
        std::string src = "\"\"\"hello\n\"world\"\n\"\"\"";
        Lexer lexer(BufferID(1), src, arena, diags, opts);
        Token tok = lexer.lex();
        assert_eq(diags.size(), size_t{0});
        assert_eq(tok.kind, TokenKind::StringLiteral);
        assert_eq_str(tok.value_text(), "hello\n\"world\"\n");
    });

    run_test("lexer_escaped_and_system_identifiers", [] {
        auto res = lex_text("\\busa+index \\module $display $unit $root");
        assert_eq(res.diags.size(), size_t{0});
        assert_eq(res.tokens[0].kind, TokenKind::Identifier);
        assert_eq_str(res.tokens[0].raw_text, "\\busa+index");
        assert_eq_str(res.tokens[0].value_text(), "busa+index");
        assert_eq(res.tokens[1].kind, TokenKind::Identifier);
        assert_eq_str(res.tokens[1].value_text(), "module");
        assert_eq(res.tokens[2].kind, TokenKind::SystemIdentifier);
        assert_eq(res.tokens[3].kind, TokenKind::UnitSystemName);
        assert_eq(res.tokens[4].kind, TokenKind::RootSystemName);
    });

    run_test("lexer_keyword_versions", [] {
        Arena arena;
        Diagnostics diags;
        std::string src = "logic nettype module";
        Lexer lexer(BufferID(1), src, arena, diags);
        assert_eq(lexer.lex(KeywordVersion::V1364_1995).kind, TokenKind::Identifier);
        assert_eq(lexer.lex(KeywordVersion::V1800_2005).kind, TokenKind::Identifier);
        assert_eq(lexer.lex(KeywordVersion::V1364_1995).kind, TokenKind::ModuleKeyword);
    });

    run_test("lexer_trivia_and_unterminated_comment", [] {
        auto res = lex_text("  // hello\n/* block */ foo");
        assert_eq(res.diags.size(), size_t{0});
        assert_eq(res.tokens[0].kind, TokenKind::Identifier);
        const std::vector<TriviaKind> expected = {
            TriviaKind::Whitespace, TriviaKind::LineComment, TriviaKind::EndOfLine,
            TriviaKind::BlockComment, TriviaKind::Whitespace
        };
        assert_eq(res.tokens[0].trivia.size(), expected.size());
        for (size_t i = 0; i < expected.size(); ++i)
            assert_eq(res.tokens[0].trivia[i].kind, expected[i]);

        auto err = lex_text("/* unterminated");
        bool found = false;
        for (const auto& d : err.diags.items())
            if (d.code == DiagCode::UnterminatedBlockComment) found = true;
        assert_true(found);
    });

    // ========================================================================
    // 2. Preprocessor Unit Tests (8)
    // ========================================================================
    std::cout << "Running Preprocessor tests...\n";

    run_test("pp_object_and_function_macros", [] {
        const char* src = R"SV(`define WIDTH 8
`define ADD(a, b = 1) ((a) + (b))
logic [`WIDTH-1:0] x = `ADD(3, 4);
logic [`WIDTH-1:0] y = `ADD(5);
)SV";
        auto res = preprocess_tokens(src);
        assert_eq(res.diags.size(), size_t{0});
        std::string joined = join_spaces(res.tokens);
        assert_true(joined.find("logic [ 8 - 1 : 0 ] x = ( ( 3 ) + ( 4 ) ) ;") != std::string::npos, "got: " + joined);
        assert_true(joined.find("logic [ 8 - 1 : 0 ] y = ( ( 5 ) + ( 1 ) ) ;") != std::string::npos, "got: " + joined);
    });

    run_test("pp_token_pasting_and_stringification", [] {
        const char* src = R"SV(`define CAT(a, b) a``b
`define STR(x) `"hello x`"
int `CAT(foo_, bar) = 1;
string s = `STR(world);
)SV";
        auto res = preprocess_tokens(src);
        assert_eq(res.diags.size(), size_t{0});
        std::string joined = join_spaces(res.tokens);
        assert_true(joined.find("int foo_bar = 1 ;") != std::string::npos, "got: " + joined);
        assert_true(joined.find("string s = \"hello world\" ;") != std::string::npos, "got: " + joined);
    });

    run_test("pp_ifdef_elsif_else_endif_and_boolean_expr", [] {
        const char* src = R"SV(`define A
`ifdef A
  int a_val;
`else
  int bad_val;
`endif

`ifndef B
  int b_missing;
`endif

`ifdef (A && !B)
  int sv2023_ok;
`elsif A
  int unreachable;
`endif
)SV";
        auto res = preprocess_tokens(src);
        assert_eq(res.diags.size(), size_t{0});
        std::string joined = join_spaces(res.tokens);
        assert_true(joined.find("int a_val ;") != std::string::npos);
        assert_true(joined.find("bad_val") == std::string::npos);
        assert_true(joined.find("int b_missing ;") != std::string::npos);
        assert_true(joined.find("int sv2023_ok ;") != std::string::npos);
        assert_true(joined.find("unreachable") == std::string::npos);
    });

    run_test("pp_undef_and_undefineall", [] {
        const char* src = R"SV(`define FOO 1
`undef FOO
`ifdef FOO
  int bad;
`else
  int good;
`endif
`define BAR 2
`undefineall
`ifdef BAR
  int bad2;
`else
  int good2;
`endif
)SV";
        auto res = preprocess_tokens(src);
        assert_eq(res.diags.size(), size_t{0});
        std::string joined = join_spaces(res.tokens);
        assert_true(joined.find("int good ;") != std::string::npos);
        assert_true(joined.find("int good2 ;") != std::string::npos);
        assert_true(joined.find("bad") == std::string::npos);
    });

    run_test("pp_include_files", [] {
        auto dir = std::filesystem::temp_directory_path() / ("vfe_cpp_inc_" + std::to_string(VFE_GETPID()));
        std::filesystem::create_directories(dir);
        struct Cleanup {
            std::filesystem::path p;
            ~Cleanup() { std::error_code ec; std::filesystem::remove_all(p, ec); }
        } cleanup{dir};

        {
            std::ofstream f(dir / "defs.svh");
            f << "`define MAGIC 42\nparameter int P = `MAGIC;\n";
        }
        auto top = dir / "top.sv";
        {
            std::ofstream f(top);
            f << "module m;\n`include \"defs.svh\"\nendmodule\n";
        }

        auto sm = std::make_shared<SourceManager>();
        sm->add_user_directory(dir.string());
        auto tree = SyntaxTree::from_file(top.string(), sm);
        assert_true(tree.has_value());
        assert_eq(tree->diagnostics().size(), size_t{0}, tree->format_diagnostics());
        std::string json = tree->to_cst_json(CstJsonMode::Full, false);
        assert_true(json.find("IncludeDirective") != std::string::npos);
        assert_true(json.find("\"fromExpansion\":true") != std::string::npos);
    });

    run_test("pp_begin_keywords_timescale_default_nettype", [] {
        const char* src = R"SV(`timescale 1ns / 1ps
`default_nettype none
`begin_keywords "1364-1995"
module m;
  wire logic;
endmodule
`end_keywords
`default_nettype wire
)SV";
        auto tree = SyntaxTree::from_text(src, "test.sv", ParseOptions::with_language_version(LanguageVersion::V1800_2017));
        assert_eq(tree.diagnostics().size(), size_t{0}, tree.format_diagnostics());
        assert_true(tree.metadata().default_time_scale.has_value());
        assert_eq(tree.metadata().default_net_type, TokenKind::WireKeyword);
    });

    run_test("pp_recursive_macro_guard", [] {
        auto res = preprocess_tokens("`define LOOP `LOOP\nint x = `LOOP;\n");
        bool found = false;
        for (const auto& d : res.diags.items())
            if (d.code == DiagCode::RecursiveMacro) found = true;
        assert_true(found);
    });

    run_test("pp_intrinsic_file_and_line_macros", [] {
        auto res = preprocess_tokens("string f = `__FILE__;\nint l = `__LINE__;\n");
        assert_eq(res.diags.size(), size_t{0});
        bool has_file = false, has_line = false;
        for (const auto& t : res.tokens) {
            if (t == "\"<source>\"") has_file = true;
            if (t == "2") has_line = true;
        }
        assert_true(has_file);
        assert_true(has_line);
    });

    // ========================================================================
    // 3. Parser Unit Tests (6)
    // ========================================================================
    std::cout << "Running Parser tests...\n";

    run_test("parser_expression_precedence_and_literals", [] {
        auto t1 = SyntaxTree::parse_expression("a + b * c ** 2");
        assert_eq(t1.diagnostics().size(), size_t{0});
        assert_eq(t1.root().kind, SyntaxKind::AddExpression);

        auto t2 = SyntaxTree::parse_expression("8'h1e+2");
        assert_eq(t2.diagnostics().size(), size_t{0}, t2.format_diagnostics());
        assert_eq(t2.root().kind, SyntaxKind::AddExpression);
        const auto& bin = static_cast<const BinaryExpressionSyntax&>(t2.root());
        assert_eq(bin.left->kind, SyntaxKind::IntegerVectorExpression);
        assert_eq(bin.right->kind, SyntaxKind::IntegerLiteralExpression);

        assert_eq(SyntaxTree::parse_expression("a ? b : c ? d : e").root().kind, SyntaxKind::ConditionalExpression);
        assert_eq(SyntaxTree::parse_expression("x inside {1, [2:5], [10+/-2]}").root().kind, SyntaxKind::InsideExpression);
        assert_eq(SyntaxTree::parse_expression("{<< 8 {a, b with [0+:4]}}").root().kind, SyntaxKind::StreamingConcatenationExpression);
        assert_eq(SyntaxTree::parse_expression("'{a: 1, b: 2, default: 0}").root().kind, SyntaxKind::AssignmentPatternExpression);
        assert_eq(SyntaxTree::parse_expression("int'(foo) + signed'(bar) + 8'(baz)").root().kind, SyntaxKind::AddExpression);
    });

    run_test("parser_statements_all_constructs", [] {
        parse_ok(R"SV(module stmts;
  logic clk, rst, en;
  logic [7:0] a, b, c;
  int arr[4];
  event ev;

  always_ff @(posedge clk or negedge rst) begin : proc_blk
    if (!rst) begin
      a <= 8'h00;
    end else if (en) begin
      a <= #1 b + 8'd1;
    end else begin
      unique case (b)
        8'h00, 8'h01: c = a;
        default: c = ~a;
      endcase
    end
  end : proc_blk

  initial begin
    for (int i = 0; i < 4; i++) begin
      arr[i] = i * 2;
    end
    foreach (arr[idx]) begin
      arr[idx] += 1;
    end
    do begin
      a = a - 1;
    end while (a > 0);
    repeat (3) @(posedge clk);
    fork : f1
      #5 -> ev;
      wait (en) disable fork;
    join_none
    void'(foo(1, .bar(2)));
    assert (a == 0) else $error("fail");
  end
endmodule
)SV");
    });

    run_test("parser_classes_packages_constraints_dpi", [] {
        auto tree = parse_ok(R"SV(package my_pkg;
  typedef enum logic [1:0] { IDLE = 2'd0, RUN = 2'd1, DONE = 2'd2 } state_e;
  typedef struct packed {
    logic valid;
    logic [7:0] data;
  } pkt_t;

  import "DPI-C" pure function int c_add(input int a, input int b);

  class base_tx #(parameter int W = 8);
    rand bit [W-1:0] payload;
    protected int id;

    constraint c_range {
      soft payload inside {[1:100]};
      solve id before payload;
    }

    function new(int id = 0);
      this.id = id;
    endfunction

    virtual function int get_id();
      return id;
    endfunction

    extern virtual task run();
  endclass : base_tx

  class ext_tx extends base_tx #(16);
    function new(int id = 1);
      super.new(id);
    endfunction
  endclass
endpackage : my_pkg
)SV");
        assert_eq(tree.metadata().package_names.size(), size_t{1});
        assert_eq_str(tree.metadata().package_names[0], "my_pkg");
        assert_eq(tree.metadata().class_names.size(), size_t{2});
        assert_eq_str(tree.metadata().class_names[0], "base_tx");
        assert_eq_str(tree.metadata().class_names[1], "ext_tx");
    });

    run_test("parser_interfaces_modports_clocking_generates", [] {
        parse_ok(R"SV(interface bus_if #(parameter int DW = 32) (input logic clk);
  logic valid;
  logic ready;
  logic [DW-1:0] data;

  modport master (output valid, output data, input ready);
  modport slave  (input valid, input data, output ready);

  clocking cb @(posedge clk);
    default input #1step output #2ns;
    input valid, data;
    output ready;
  endclocking
endinterface

module top #(parameter int N = 4) (
  input  logic clk,
  input  logic rst_n,
  output logic [N-1:0] done
);
  bus_if #(.DW(16)) u_bus (.clk(clk));

  genvar g;
  generate
    for (g = 0; g < N; g = g + 1) begin : gen_lane
      if (g == 0) begin : gen_first
        assign done[g] = rst_n;
      end else begin : gen_rest
        and #(1, 2) u_and (done[g], rst_n, done[g-1]);
      end
    end
  endgenerate
endmodule
)SV");
    });

    run_test("parser_sva_covergroup_udp_specify_config", [] {
        auto tree = parse_ok(R"SV(module sva_and_cov(input logic clk, input logic req, input logic ack, input logic [3:0] addr);
  sequence s_handshake;
    req ##[1:3] ack;
  endsequence

  property p_req_ack;
    @(posedge clk) disable iff (!req) req |-> ##1 ack;
  endproperty

  a_req_ack: assert property (p_req_ack);

  covergroup cg @(posedge clk);
    cp_addr: coverpoint addr {
      bins low = {[0:7]};
      bins high = {[8:15]};
    }
    cx: cross cp_addr, req;
  endgroup

  specify
    (req => ack) = (1, 2);
    $setup(req, posedge clk, 3);
  endspecify
endmodule

primitive my_and (y, a, b);
  output y;
  input a, b;
  table
    0 0 : 0;
    0 1 : 0;
    1 0 : 0;
    1 1 : 1;
  endtable
endprimitive

config cfg_top;
  design work.sva_and_cov;
  default liblist work;
endconfig
)SV");
        assert_true(tree.metadata().has_config_blocks);
    });

    run_test("parser_error_recovery_and_roundtrip", [] {
        const std::string broken = "module m(input logic a); assign b = ; endmodule\n";
        auto tree = SyntaxTree::from_text(broken);
        assert_true(tree.diagnostics().has_errors());
        assert_eq_str(tree.to_source_string(), broken);
        std::string json = tree.to_cst_json(CstJsonMode::Full, true);
        assert_true(json.find("\"kind\": \"ModuleDeclaration\"") != std::string::npos);
    });

    run_test("malformed_function_macro_inside_actual_arg_lossless", [] {
        const std::string src = "`define FZ_BIAS(( 16'd12\n`define FZ_XOR(a, b) ((a) ^ (b))\nmodule m(input logic [15:0] x, output logic [15:0] y);\n  always_comb y = `FZ_XOR(x, `FZ_BIAS);\nendmodule\n";
        assert_eq_str(SyntaxTree::from_text(src).to_source_string(), src);
        const std::string ok = "`define M2(z) ((z)+1)\n`define M1(a) (a)\nmodule m2; wire w = `M1(`M2(x)); endmodule\n";
        assert_eq_str(SyntaxTree::from_text(ok).to_source_string(), ok);
    });

    // ========================================================================
    // 4. Live Differential CST JSON Parity Tests vs Upstream C++ Slang (20/20)
    // ========================================================================
    std::string oracle = upstream_slang_bin();
    std::cout << "Running Differential CST JSON parity tests (upstream oracle: "
              << (std::filesystem::exists(oracle) ? "FOUND" : "NOT FOUND") << ")...\n";

    run_test("diff_01_simple_module_ansi_ports", [] {
        assert_cst_parity("simple_module_ansi_ports",
            "module top(input logic a, output logic [7:0] b);\n  assign b = {8{a}};\nendmodule\n");
    });

    run_test("diff_02_parameterized_module_and_instantiation", [] {
        assert_cst_parity("parameterized_module", R"SV(module adder #(parameter int W = 8) (
  input  logic [W-1:0] a,
  input  logic [W-1:0] b,
  output logic [W-1:0] sum
);
  assign sum = a + b;
endmodule

module top;
  logic [15:0] x, y, z;
  adder #(.W(16)) u0 (.a(x), .b(y), .sum(z));
endmodule
)SV");
    });

    run_test("diff_03_non_ansi_module", [] {
        assert_cst_parity("non_ansi_module", R"SV(module legacy(clk, d, q);
  input clk;
  input [3:0] d;
  output reg [3:0] q;
  always @(posedge clk) q <= d;
endmodule
)SV");
    });

    run_test("diff_04_expressions_precedence_and_casts", [] {
        assert_cst_parity("expressions", R"SV(module exprs;
  logic [7:0] a, b, c;
  assign a = b + c * 8'hFF - (b << 2);
  assign b = (a == 8'd0) ? ~c : (c & 8'b1010_0101);
  assign c = int'(a) + signed'(b);
endmodule
)SV");
    });

    run_test("diff_05_procedural_blocks_and_control_flow", [] {
        assert_cst_parity("procedural_control_flow", R"SV(module fsm(input logic clk, input logic rst, input logic go, output logic [1:0] st);
  always_ff @(posedge clk or posedge rst) begin
    if (rst) begin
      st <= 2'd0;
    end else begin
      case (st)
        2'd0: if (go) st <= 2'd1;
        2'd1: st <= 2'd2;
        default: st <= 2'd0;
      endcase
    end
  end
endmodule
)SV");
    });

    run_test("diff_06_loops_and_functions", [] {
        assert_cst_parity("loops_and_functions", R"SV(module funcs;
  function automatic int popcount(input logic [7:0] v);
    int cnt;
    cnt = 0;
    for (int i = 0; i < 8; i++) begin
      if (v[i]) cnt += 1;
    end
    return cnt;
  endfunction
endmodule
)SV");
    });

    run_test("diff_07_package_typedef_struct_enum", [] {
        assert_cst_parity("package_types", R"SV(package types_pkg;
  typedef enum logic [1:0] {
    S_IDLE = 2'd0,
    S_BUSY = 2'd1
  } state_t;

  typedef struct packed {
    logic valid;
    logic [7:0] data;
  } frame_t;
endpackage : types_pkg
)SV");
    });

    run_test("diff_08_class_inheritance_and_constraints", [] {
        assert_cst_parity("class_and_constraints", R"SV(class packet;
  rand bit [7:0] addr;
  rand bit [7:0] data;
  constraint c_addr {
    addr inside {[8'h10:8'hFF]};
  }
  function new();
    addr = 0;
  endfunction
endclass
)SV");
    });

    run_test("diff_09_generate_for_and_if", [] {
        assert_cst_parity("generate_for_if", R"SV(module gen_ex #(parameter int N = 4) (input logic [N-1:0] a, output logic [N-1:0] y);
  genvar i;
  generate
    for (i = 0; i < N; i = i + 1) begin : g_bit
      if (i == 0) begin : g_zero
        assign y[i] = ~a[i];
      end else begin : g_other
        assign y[i] = a[i];
      end
    end
  endgenerate
endmodule
)SV");
    });

    run_test("diff_10_interface_and_modport", [] {
        assert_cst_parity("interface_modport", R"SV(interface simple_if(input logic clk);
  logic req;
  logic gnt;
  modport master (output req, input gnt);
  modport slave  (input req, output gnt);
endinterface
)SV");
    });

    run_test("diff_11_preprocessor_define_ifdef_and_comments", [] {
        assert_cst_parity("preprocessor_directives", R"SV(// Header comment
`timescale 1ns/1ps
`define WIDTH 8
`ifdef WIDTH
module pp_mod(input logic [`WIDTH-1:0] a, output logic [`WIDTH-1:0] b);
  /* assign output */
  assign b = a;
endmodule
`endif
)SV");
    });

    run_test("diff_12_sva_property_and_assertion", [] {
        assert_cst_parity("sva_property", R"SV(module sva_ex(input logic clk, input logic a, input logic b);
  property p_ab;
    @(posedge clk) a |-> ##1 b;
  endproperty
  a_ab: assert property (p_ab);
endmodule
)SV");
    });

    run_test("diff_13_sync_fifo_rtl", [] {
        assert_cst_parity("sync_fifo_rtl", R"SV(module sync_fifo #(
  parameter int DEPTH = 16,
  parameter int WIDTH = 32
) (
  input  logic             clk,
  input  logic             rst_n,
  input  logic             wr_en,
  input  logic             rd_en,
  input  logic [WIDTH-1:0] din,
  output logic [WIDTH-1:0] dout,
  output logic             full,
  output logic             empty
);
  localparam int PTR_W = $clog2(DEPTH);
  logic [WIDTH-1:0] mem [0:DEPTH-1];
  logic [PTR_W:0] wr_ptr, rd_ptr;

  assign empty = (wr_ptr == rd_ptr);
  assign full  = (wr_ptr[PTR_W] != rd_ptr[PTR_W]) &&
                 (wr_ptr[PTR_W-1:0] == rd_ptr[PTR_W-1:0]);
  assign dout  = mem[rd_ptr[PTR_W-1:0]];

  always_ff @(posedge clk or negedge rst_n) begin
    if (!rst_n) begin
      wr_ptr <= '0;
      rd_ptr <= '0;
    end else begin
      if (wr_en && !full) begin
        mem[wr_ptr[PTR_W-1:0]] <= din;
        wr_ptr <= wr_ptr + 1'b1;
      end
      if (rd_en && !empty) begin
        rd_ptr <= rd_ptr + 1'b1;
      end
    end
  end
endmodule
)SV");
    });

    run_test("diff_14_streaming_and_assignment_patterns", [] {
        assert_cst_parity("streaming_and_patterns", R"SV(module stream_pat;
  logic [31:0] x, y;
  int arr [4];
  initial begin
    y = {<< 8 {x}};
    arr = '{0, 1, 2, 3};
    arr = '{default: 0};
    arr = '{4{1}};
  end
endmodule
)SV");
    });

    run_test("diff_15_case_inside_and_foreach_and_fork", [] {
        assert_cst_parity("case_inside_foreach_fork", R"SV(module ctrl;
  int arr [4];
  int x;
  initial begin
    foreach (arr[i]) begin
      case (arr[i]) inside
        [0:3]: x = 1;
        4, 5:  x = 2;
        default: x = 0;
      endcase
    end
    do begin
      x = x - 1;
    end while (x > 0);
    fork
      #5 x = 1;
      #10 x = 2;
    join_any
  end
endmodule
)SV");
    });

    run_test("diff_16_attributes_and_gate_primitives", [] {
        assert_cst_parity("attributes_and_gates", R"SV((* keep = "true" *) module gate_ex(input wire a, input wire b, output wire y);
  (* dont_touch *) wire w;
  and #(1, 2) u1 (w, a, b);
  not u2 (y, w);
endmodule
)SV");
    });

    run_test("diff_17_dpi_and_let_and_alias", [] {
        assert_cst_parity("dpi_let_alias", R"SV(module misc;
  wire a, b;
  alias a = b;
  let max(x, y) = (x > y) ? x : y;
  import "DPI-C" pure function int c_mul(input int a, input int b);
  export "DPI-C" function sv_cb;
  function int sv_cb(int v);
    return v + 1;
  endfunction
endmodule
)SV");
    });

    run_test("diff_18_covergroup_and_clocking", [] {
        assert_cst_parity("covergroup_clocking", R"SV(module cov_clk(input logic clk, input logic [3:0] a, input logic b);
  clocking cb @(posedge clk);
    default input #1ns output #2ns;
    input a;
    output b;
  endclocking

  covergroup cg @(posedge clk);
    cp_a: coverpoint a {
      bins lo = {[0:7]};
      bins hi = {[8:15]};
    }
    cx: cross cp_a, b;
  endgroup
endmodule
)SV");
    });

    run_test("diff_19_udp_and_config_and_specify", [] {
        assert_cst_parity("udp_config_specify", R"SV(module spec_m(input logic a, output logic y);
  specify
    (a => y) = (1, 2);
  endspecify
endmodule

primitive udp_inv(y, a);
  output y;
  input a;
  table
    0 : 1;
    1 : 0;
  endtable
endprimitive

config cfg_m;
  design work.spec_m;
  default liblist work;
endconfig
)SV");
    });

    run_test("diff_20_function_like_macros", [] {
        assert_cst_parity("function_like_macros", R"SV(`define ADD(a, b) ((a) + (b))
module mac_ex;
  int x = `ADD(1, 2);
endmodule
)SV");
    });

    // ========================================================================
    // 5. UHDM Wire Codec, Object Model & Elaborator Tests (6)
    // ========================================================================
    std::cout << "\nRunning UHDM tests...\n";

    run_test("uhdm_capnp_packed_roundtrip", [] {
        std::vector<uint8_t> raw(64, 0);
        // Word 0: all zero, Word 1: all zero (tests 0x00 zero-run)
        // Word 2: sparse bytes
        raw[16] = 0x11; raw[19] = 0x42; raw[23] = 0x7f;
        // Word 3 & 4: full non-zero words (tests 0xFF literal run)
        for (size_t i = 24; i < 40; ++i) raw[i] = static_cast<uint8_t>(i + 1);
        // Word 5..7: trailing zeros
        auto packed = CapnpPackedStream::pack(raw);
        auto unpacked = CapnpPackedStream::unpack(packed);
        assert_eq(unpacked.size(), raw.size(), "unpacked size mismatch");
        assert_true(unpacked == raw, "packed/unpacked bytes mismatch");
    });

    run_test("uhdm_size_limits_follow_the_file_but_stop_damaged_ones", [] {
        const auto refused = [](auto&& read) {
            try { read(); } catch (const std::runtime_error&) { return true; }
            return false;
        };
        // A message over the old fixed limit of 128 MB.
        CapnpMessageWriter writer;
        const auto root = writer.allocate_struct(0, 0, 1);
        const auto list = writer.allocate_pointer_list(root, 40);
        const std::string text(4'000'000, 'x');
        for (int32_t i = 0; i < 40; ++i) writer.write_text(list + i, text);
        const auto reader = CapnpMessageReader::from_packed(writer.to_packed_bytes());
        assert_true(reader.get_root_struct().read_list(0).read_text(39) == text, "the last text differs");

        // 200 KB of zero runs stand for 200 MB.
        std::vector<uint8_t> zeros(200'000, 0);
        for (size_t i = 1; i < zeros.size(); i += 2) zeros[i] = 0xFF;
        assert_true(refused([&] { (void)CapnpPackedStream::unpack(zeros); }), "expected the size limit");
        assert_true(refused([] { (void)CapnpPackedStream::unpack(std::vector<uint8_t>{0x00, 0x01, 0xFF, 1, 2, 3}); }), "expected a truncated word");

        // Lists of half a billion elements without any words.
        for (const uint64_t pointer : {1ull | 7ull << 32, 1ull | 0x1FFFFFFFull << 35}) {
            std::vector<uint8_t> raw(8 + 3 * 8, 0);
            const uint64_t words[] = {3ull << 32, 1ull << 48, pointer, 0x1FFFFFFFull << 2};
            for (size_t w = 0; w < 4; ++w)
                for (size_t b = 0; b < 8; ++b) raw[w * 8 + b] = static_cast<uint8_t>(words[w] >> (b * 8));
            const auto hollow = CapnpMessageReader::from_unpacked(raw);
            assert_true(refused([&] { (void)hollow.get_root_struct().read_list(0); }), "expected the word budget to stop a hollow list");
        }
    });

    run_test("uhdm_nodes_keep_only_the_fields_that_are_set", [] {
        UhdmDatabase db;
        auto* op = db.create(UhdmObjectType::Operation);
        auto* a = db.create(UhdmObjectType::Constant);
        auto* b = db.create(UhdmObjectType::Constant);
        a->set_string("VpiValue", "UINT:1")->set_int("VpiSize", 32)->set_string("VpiDecompile", "1");
        a->file = "a.sv";
        op->add_list_ref("Operands", a)->set_int("VpiOpType", 5)->add_list_ref("Operands", a);
        assert_eq(op->slots().size(), size_t{2}, "slots");
        assert_true(op->replace_list_ref("Operands", 1, b), "replace");
        assert_true(!op->replace_list_ref("Operands", 2, b), "no third operand");
        assert_true(op->get_field_list("Operands")[0] == a && op->get_field_list("Operands")[1] == b, "operands");

        const UhdmNode copy(*a);
        a->set_string("VpiValue", "UINT:2");
        assert_eq_str(copy.get_field_string("VpiValue"), "UINT:1");
        assert_eq(copy.get_field_int("VpiSize"), int64_t{32}, "size");
        assert_true(copy.file == a->file && copy.file == "a.sv", "file");
        a->set_ref("Typespec", nullptr);
        assert_true(a->get_field_ref("Typespec") == nullptr && a->get_field_string("VpiName").empty(), "unset fields");
    });

    run_test("uhdm_counter_elaboration_and_roundtrip", [] {
        auto tree = parse_ok(R"SV(module counter #(parameter int WIDTH = 8) (
    input  logic clk,
    input  logic rst_n,
    output logic [WIDTH-1:0] count
);
    always_ff @(posedge clk or negedge rst_n) begin
        if (!rst_n) count <= '0;
        else count <= count + 1'b1;
    end
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        UhdmDatabase db = std::move(UhdmElaborator::elaborate(trees).database);
        auto bytes = db.to_packed_bytes();
        assert_true(bytes.size() > 64, "expected non-empty .uhdm payload");

        UhdmDatabase reloaded = UhdmDatabase::load(bytes);
        assert_eq(reloaded.designs().size(), size_t{1});
        auto* design = reloaded.designs()[0];
        assert_eq_str(design->name(), "design");
        assert_true(design->get_bool(UhdmVpi::VpiElaborated), "expected elaborated=true");
        auto tops = design->many(UhdmVpi::UhdmtopModules);
        assert_eq(tops.size(), size_t{1});
        auto* mod = tops[0];
        assert_eq_str(mod->name(), "counter");
        assert_eq_str(mod->def_name(), "work@counter");
        assert_eq(mod->many(UhdmVpi::VpiPort).size(), size_t{3});
        assert_eq(mod->many(UhdmVpi::VpiProcess).size(), size_t{1});
        auto* proc = mod->many(UhdmVpi::VpiProcess)[0];
        assert_eq(proc->get_int(UhdmVpi::VpiAlwaysType), int64_t{UhdmVpi::VpiAlwaysFF});
    });

    run_test("uhdm_hierarchy_and_param_overrides", [] {
        auto tree = parse_ok(R"SV(module adder #(parameter int W = 8) (
    input  logic [W-1:0] a,
    input  logic [W-1:0] b,
    output logic [W-1:0] sum
);
    assign sum = a + b;
endmodule

module hier_top (
    input  logic [15:0] x,
    input  logic [15:0] y,
    output logic [15:0] z
);
    adder #(.W(16)) u0 (.a(x), .b(y), .sum(z));
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        UhdmDatabase db = std::move(UhdmElaborator::elaborate(trees).database);
        auto bytes = db.to_packed_bytes();
        UhdmDatabase reloaded = UhdmDatabase::load(bytes);
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        assert_eq_str(top->name(), "hier_top");
        auto subs = top->many(UhdmVpi::VpiModule);
        assert_eq(subs.size(), size_t{1});
        assert_eq_str(subs[0]->name(), "u0");
        assert_eq_str(subs[0]->def_name(), "work@adder");
        auto pas = subs[0]->many(UhdmVpi::VpiParamAssign);
        assert_eq(pas.size(), size_t{1});
        assert_eq_str(pas[0]->get_field_ref("Rhs")->get_field_string("VpiValue"), "INT:16");
        for (auto* p : subs[0]->many(UhdmVpi::VpiPort)) {
            assert_true(p->get_field_ref("High_conn") != nullptr, "expected High_conn on child port");
        }
    });

    run_test("uhdm_generate_for_and_if", [] {
        auto tree = parse_ok(R"SV(module gen_top (
    input  logic [3:0] a,
    output logic [3:0] y
);
    genvar i;
    generate
        for (i = 0; i < 4; i = i + 1) begin : g
            if (i == 0) begin : b0
                assign y[i] = ~a[i];
            end else begin : b1
                assign y[i] = a[i];
            end
        end
    endgenerate
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        UhdmDatabase db = std::move(UhdmElaborator::elaborate(trees).database);
        auto reloaded = UhdmDatabase::load(db.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        auto arrays = top->get_field_list("Gen_scope_arrays");
        assert_eq(arrays.size(), size_t{1});
        auto scopes = arrays[0]->get_field_list("Gen_scopes");
        assert_eq(scopes.size(), size_t{4});
        assert_true(scopes[0]->get_field_list("Param_assigns")[0]->line_no > 0, "genvar param needs line_no");
    });

    run_test("uhdm_function_ports_inherit_type_and_direction", [] {
        auto tree = parse_ok(R"SV(module fp_top(input logic [3:0] i, output logic [7:0] o);
    function integer paeth(input integer a, b, c);
        paeth = a + b - c;
    endfunction
    function [13:0] hsh(input [7:0] a, b, c);
        hsh = {6'b0, a} ^ {6'b0, b} ^ {6'b0, c};
    endfunction
    assign o = paeth(i, 1, 2) + hsh(i, 3, 4);
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        UhdmDatabase db = std::move(UhdmElaborator::elaborate(trees).database);
        auto reloaded = UhdmDatabase::load(db.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        int checked = 0;
        for (auto* f : top->get_field_list("Task_funcs")) {
            const int64_t want = f->name() == "paeth" ? 32 : 8;
            auto ios = f->get_field_list("Io_decls");
            assert_eq(ios.size(), size_t{3});
            for (auto* io : ios) {
                assert_eq(io->get_field_int("VpiSize"), want);
                assert_eq(io->get_field_int("VpiDirection"), static_cast<int64_t>(UhdmVpi::VpiInput));
                ++checked;
            }
            if (f->name() == "paeth")
                for (auto* io : ios) assert_true(io->get_field_bool("VpiSigned"), "integer ports are signed");
        }
        assert_eq(checked, 6);
    });

    run_test("uhdm_packed_struct_and_enum", [] {
        auto tree = parse_ok(R"SV(typedef struct packed {
    logic       valid;
    logic [7:0] data;
} pkt_t;

module struct_top (
    input  pkt_t       p,
    output logic       v,
    output logic [7:0] d
);
    always_comb begin
        v = p.valid;
        d = p.data;
    end
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        UhdmDatabase db = std::move(UhdmElaborator::elaborate(trees).database);
        auto reloaded = UhdmDatabase::load(db.to_packed_bytes());
        assert_true(reloaded.get_factory(UhdmObjectType::StructTypespec).size() == 1, "expected 1 struct_typespec");
        assert_true(reloaded.get_factory(UhdmObjectType::TypespecMember).size() == 2, "expected 2 typespec_members");
        assert_true(reloaded.get_factory(UhdmObjectType::HierPath).size() == 2, "expected 2 hier_paths for p.valid/p.data");
    });

    run_test("uhdm_unpacked_memory_and_clog2", [] {
        auto tree = parse_ok(R"SV(module sync_fifo #(parameter int WIDTH = 32, parameter int DEPTH = 16) (
    input  logic clk,
    input  logic wr_en,
    input  logic [WIDTH-1:0] wr_data,
    output logic [WIDTH-1:0] rd_data
);
    localparam int PTR_W = $clog2(DEPTH);
    logic [WIDTH-1:0] mem [0:DEPTH-1];
    logic [PTR_W-1:0] ptr;
    always_ff @(posedge clk) begin
        if (wr_en) mem[ptr] <= wr_data;
    end
    assign rd_data = mem[ptr];
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        UhdmDatabase db = std::move(UhdmElaborator::elaborate(trees).database);
        auto reloaded = UhdmDatabase::load(db.to_packed_bytes());
        assert_eq(reloaded.get_factory(UhdmObjectType::ArrayVar).size(), size_t{1});
        assert_eq(reloaded.get_factory(UhdmObjectType::ArrayVar)[0]->get_field_list("Ranges").size(), size_t{1});
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        bool found_ptr_w = false;
        for (auto* pa : top->many(UhdmVpi::VpiParamAssign)) {
            if (pa->get_field_ref("Lhs")->name() == "PTR_W") {
                assert_eq_str(pa->get_field_ref("Rhs")->get_field_string("VpiValue"), "INT:4");
                found_ptr_w = true;
            }
        }
        assert_true(found_ptr_w, "expected PTR_W = $clog2(16) = 4");
    });

    run_test("uhdm_bind_fpv_wrapper_auto_elaboration", [] {
        auto tree = parse_ok(R"SV(module dut_checker (
    input logic clk,
    input logic [7:0] x
);
endmodule

module dut (
    input logic clk,
    input logic [7:0] x,
    output logic [7:0] y
);
    assign y = x;
endmodule

module dut_bind_fpv;
    bind dut dut_checker u_chk (.clk(clk), .x(x));
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "dut";
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees, opts).database.to_packed_bytes());
        auto* design = reloaded.designs()[0];
        auto tops = design->many(UhdmVpi::UhdmtopModules);
        assert_eq(tops.size(), size_t{1});
        assert_eq_str(tops[0]->name(), "dut");
        auto all_mods = design->many(UhdmVpi::UhdmallModules);
        assert_eq(all_mods.size(), size_t{2});
        auto bound_subs = tops[0]->many(UhdmVpi::VpiModule);
        assert_eq(bound_subs.size(), size_t{1});
        assert_eq_str(bound_subs[0]->name(), "u_chk");
        assert_eq_str(bound_subs[0]->def_name(), "work@dut_checker");
        assert_eq(bound_subs[0]->many(UhdmVpi::VpiPort).size(), size_t{2});
        for (auto* p : bound_subs[0]->many(UhdmVpi::VpiPort))
            assert_true(p->get_field_ref("High_conn") != nullptr, "bound checker port must have High_conn");
    });

    run_test("uhdm_multidim_unpacked_array_flattening", [] {
        auto tree = parse_ok(R"SV(module rf_2d (
    input  logic       clk,
    input  logic [1:0] bank,
    input  logic [2:0] idx,
    input  logic [31:0] wdata,
    output logic [31:0] rdata_dyn,
    output logic [31:0] rdata_const
);
    logic [31:0] rf [0:3][0:7];
    always_ff @(posedge clk) begin
        rf[bank][idx] <= wdata;
    end
    assign rdata_dyn = rf[bank][idx];
    assign rdata_const = rf[2][5];
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees).database.to_packed_bytes());
        auto arrs = reloaded.get_factory(UhdmObjectType::ArrayVar);
        assert_eq(arrs.size(), size_t{1});
        auto ranges = arrs[0]->get_field_list("Ranges");
        assert_eq(ranges.size(), size_t{1});
        assert_eq_str(ranges[0]->get_field_ref("Left_expr")->get_field_string("VpiValue"), "UINT:0");
        assert_eq_str(ranges[0]->get_field_ref("Right_expr")->get_field_string("VpiValue"), "UINT:31");
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        auto cas = top->many(UhdmVpi::VpiContAssign);
        assert_eq(cas.size(), size_t{2});
        auto* const_bs = cas[1]->get_field_ref("Rhs");
        assert_eq(const_bs->object_type(), UhdmObjectType::BitSelect);
        assert_eq_str(const_bs->get_field_ref("VpiIndex")->get_field_string("VpiValue"), "UINT:21");
    });

    run_test("uhdm_power_and_zero_count_concat", [] {
        auto tree = parse_ok(R"SV(module lzc_serv #(parameter int LEVELS = 4, parameter int W = 8) (
    input  logic [3:0] a,
    input  logic [3:0] b,
    output logic [7:0] y,
    output logic [15:0] rep_y,
    output logic [7:0] pow_out
);
    localparam int N = 2 ** LEVELS;
    assign y = {a, {(W - W){1'b0}}, b};
    assign rep_y = {2{a, b}};
    assign pow_out = 2 ** 3;
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees).database.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        bool found_n = false;
        for (auto* pa : top->many(UhdmVpi::VpiParamAssign)) {
            if (pa->get_field_ref("Lhs")->name() == "N") {
                assert_eq_str(pa->get_field_ref("Rhs")->get_field_string("VpiValue"), "INT:16");
                found_n = true;
            }
        }
        assert_true(found_n, "expected N = 2**4 = 16");
        auto cas = top->many(UhdmVpi::VpiContAssign);
        assert_eq(cas.size(), size_t{3});
        auto* concat_rhs = cas[0]->get_field_ref("Rhs");
        assert_eq(concat_rhs->get_int(UhdmVpi::VpiOpType), int64_t{UhdmVpi::VpiConcatOp});
        assert_eq(concat_rhs->many(UhdmVpi::VpiOperand).size(), size_t{2});
        auto* rep_rhs = cas[1]->get_field_ref("Rhs");
        assert_eq(rep_rhs->get_int(UhdmVpi::VpiOpType), int64_t{UhdmVpi::VpiMultiConcatOp});
        assert_eq(rep_rhs->many(UhdmVpi::VpiOperand).size(), size_t{2});
        auto* pow_rhs = cas[2]->get_field_ref("Rhs");
        assert_eq(pow_rhs->object_type(), UhdmObjectType::Constant);
        assert_eq_str(pow_rhs->get_field_string("VpiValue"), "UINT:8");
    });

    run_test("uhdm_full_case_parallel_case_and_latch", [] {
        auto tree = parse_ok(R"SV(module picorv_case (
    input  logic [1:0] sel,
    input  logic       en,
    input  logic [7:0] d,
    output logic [7:0] q,
    output logic [7:0] y
);
    always_comb begin
        (* full_case, parallel_case *)
        case (sel)
            2'b00: y = 8'h11;
            2'b01: y = 8'h22;
            2'b10: y = 8'h33;
            2'b11: y = 8'h44;
        endcase
    end
    always_latch begin
        if (en) q = d;
    end
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees).database.to_packed_bytes());
        auto cases = reloaded.get_factory(UhdmObjectType::CaseStmt);
        assert_eq(cases.size(), size_t{1});
        assert_eq(cases[0]->get_int(UhdmVpi::VpiQualifier), int64_t{UhdmVpi::VpiUniqueQualifier});
        auto attrs = cases[0]->many(UhdmVpi::VpiAttribute);
        assert_eq(attrs.size(), size_t{2});
        assert_eq_str(attrs[0]->name(), "full_case");
        assert_eq_str(attrs[1]->name(), "parallel_case");
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        auto procs = top->many(UhdmVpi::VpiProcess);
        assert_eq(procs.size(), size_t{2});
        assert_eq(procs[1]->get_int(UhdmVpi::VpiAlwaysType), int64_t{UhdmVpi::VpiAlwaysLatch});
    });

    run_test("uhdm_single_unit_cross_file_macros", [] {
        auto sm = std::make_shared<SourceManager>();
        auto b0 = sm->assign_text_with_name("macros.svh", "`define MY_W 12\n");
        auto b1 = sm->assign_text_with_name("su_top.sv",
            "module su_top(input logic [`MY_W-1:0] a, output logic [`MY_W-1:0] b);\n"
            "  assign b = a;\n"
            "endmodule\n");
        std::vector<SourceBuffer> bufs = { b0, b1 };
        auto tree = SyntaxTree::from_buffers(bufs, sm);
        assert_true(!tree.diagnostics().has_errors(), tree.format_diagnostics());
        std::vector<const SyntaxTree*> trees = { &tree };
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees).database.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        bool found_a = false;
        for (auto* v : top->many(UhdmVpi::VpiVariables)) {
            if (v->name() == "a") {
                assert_eq(v->get_int(UhdmVpi::VpiSize), int64_t{12});
                found_a = true;
            }
        }
        assert_true(found_a, "expected 12-bit signal 'a' from cross-file macro");
    });

    run_test("uhdm_yosys_global_clock_and_decl_attrs", [] {
        auto tree = parse_ok(R"SV(module gclk_mod (
    (* gclk *) input logic ext_clk,
    input logic d,
    output logic q1,
    output logic q2
);
    (* anyconst *) logic [7:0] c_val;
    (* anyseq *) wire s_val;
    always @($global_clock) q1 <= d;
    always @($global_clock) q2 <= q1;
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees).database.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        int gclk_count = 0;
        bool saw_c_attr = false, saw_ext_attr = false, saw_s_attr = false;
        for (auto* v : top->many(UhdmVpi::VpiVariables)) {
            if (v->name() == "__vf_gbl_clk") {
                ++gclk_count;
                auto attrs = v->many(UhdmVpi::VpiAttribute);
                assert_eq(attrs.size(), size_t{1});
                assert_eq_str(attrs[0]->name(), "gclk");
            } else if (v->name() == "c_val") {
                for (auto* a : v->many(UhdmVpi::VpiAttribute))
                    if (a->name() == "anyconst") saw_c_attr = true;
            } else if (v->name() == "ext_clk") {
                for (auto* a : v->many(UhdmVpi::VpiAttribute))
                    if (a->name() == "gclk") saw_ext_attr = true;
            }
        }
        for (auto* n : top->many(UhdmVpi::VpiNet)) {
            if (n->name() == "s_val") {
                for (auto* a : n->many(UhdmVpi::VpiAttribute))
                    if (a->name() == "anyseq") saw_s_attr = true;
            }
        }
        assert_eq(gclk_count, 1);
        assert_true(saw_c_attr, "expected anyconst attribute on c_val");
        assert_true(saw_ext_attr, "expected gclk attribute on ext_clk");
        assert_true(saw_s_attr, "expected anyseq attribute on s_val");
        auto procs = top->many(UhdmVpi::VpiProcess);
        assert_eq(procs.size(), size_t{2});
        for (auto* p : procs) {
            auto* ec = p->get_field_ref("Stmt");
            assert_eq(ec->object_type(), UhdmObjectType::EventControl);
            auto* cond = ec->get_field_ref("VpiCondition");
            assert_eq(cond->get_int(UhdmVpi::VpiOpType), int64_t{UhdmVpi::VpiPosedgeOp});
            assert_eq_str(cond->many(UhdmVpi::VpiOperand)[0]->name(), "__vf_gbl_clk");
        }
    });

    run_test("uhdm_const_if_shortcircuit_pow2_shift_and_param_override", [] {
        auto tree = parse_ok(R"SV(module ptest #(parameter int W = 8, parameter int EN = 1) (
    input  logic [2:0] sh,
    output logic [W-1:0] y,
    output logic [W-1:0] p
);
    always_comb begin
        if (EN)
            y = '1;
        else
            y = '0;
    end
    assign p = 2 ** sh;
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "ptest";
        opts.param_overrides["W"] = 16;
        opts.param_overrides["EN"] = 0;
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees, opts).database.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        bool found_y = false;
        for (auto* v : top->many(UhdmVpi::VpiVariables)) {
            if (v->name() == "y") {
                assert_eq(v->get_int(UhdmVpi::VpiSize), int64_t{16});
                found_y = true;
            }
        }
        assert_true(found_y, "expected 16-bit overridden port y");
        assert_eq(reloaded.get_factory(UhdmObjectType::IfElse).size(), size_t{0});
        assert_eq(reloaded.get_factory(UhdmObjectType::IfStmt).size(), size_t{0});
        auto cas = top->many(UhdmVpi::VpiContAssign);
        assert_eq(cas.size(), size_t{1});
        auto* rhs = cas[0]->get_field_ref("Rhs");
        assert_eq(rhs->get_int(UhdmVpi::VpiOpType), int64_t{UhdmVpi::VpiLShiftOp});
        auto ops = rhs->many(UhdmVpi::VpiOperand);
        assert_eq(ops.size(), size_t{2});
        assert_eq_str(ops[0]->get_field_string("VpiValue"), "UINT:1");
        assert_eq_str(ops[1]->name(), "sh");
    });

    run_test("uhdm_type_params_and_multidim_packed", [] {
        auto tree = parse_ok(R"SV(typedef struct packed {
    logic [7:0] a;
    logic [7:0] b;
} pair_t;

module sub #(parameter type T = logic [7:0]) (
    input  T x,
    output logic [$bits(T)-1:0] y
);
    assign y = x;
endmodule

module top (
    input  logic [3:0][7:0] p,
    input  pair_t in_pair,
    output logic [7:0] byte2,
    output logic [15:0] out_pair
);
    assign byte2 = p[2];
    sub #(.T(pair_t)) u0 (.x(in_pair), .y(out_pair));
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "top";
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees, opts).database.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        bool found_p = false;
        for (auto* v : top->many(UhdmVpi::VpiVariables)) {
            if (v->name() == "p") {
                assert_eq(v->get_int(UhdmVpi::VpiSize), int64_t{32});
                found_p = true;
            }
        }
        assert_true(found_p, "expected 32-bit flattened multi-dim packed p");
        auto cas = top->many(UhdmVpi::VpiContAssign);
        assert_eq(cas.size(), size_t{1});
        auto* rhs = cas[0]->get_field_ref("Rhs");
        assert_eq(rhs->object_type(), UhdmObjectType::PartSelect);
        assert_eq_str(rhs->get_field_ref("Left_range")->get_field_string("VpiValue"), "UINT:23");
        assert_eq_str(rhs->get_field_ref("Right_range")->get_field_string("VpiValue"), "UINT:16");
        assert_true(reloaded.get_factory(UhdmObjectType::TypeParameter).size() >= 1, "expected TypeParameter node");
        auto mods = top->many(UhdmVpi::VpiModule);
        assert_eq(mods.size(), size_t{1});
        bool found_sub_y = false;
        for (auto* v : mods[0]->many(UhdmVpi::VpiVariables)) {
            if (v->name() == "y") {
                assert_eq(v->get_int(UhdmVpi::VpiSize), int64_t{16});
                found_sub_y = true;
            }
        }
        assert_true(found_sub_y, "expected 16-bit $bits(T) output y in child instance");
    });

    run_test("uhdm_sys_query_funcs_const_func_and_enum_ranges", [] {
        auto tree = parse_ok(R"SV(package audit_pkg;
    localparam int PW = 6;
    typedef enum logic [2:0] { IDLE = 0, RUN[3] = 2 } state_t;
    function automatic int add1(input int v);
        return v + 1;
    endfunction
endpackage

module top (
    input  logic [7:0] bus,
    output logic [7:0] out_v
);
    import audit_pkg::PW;
    import audit_pkg::RUN2;
    function automatic int double_it(input int v);
        return v * 2;
    endfunction
    localparam int L = $left(bus);
    localparam int R = $right(bus);
    localparam int S = $size(bus);
    localparam int B = $bits(bus);
    localparam int C = $countones(8'b10110010);
    localparam int O = $onehot(4'b0100);
    localparam int E = RUN2;
    localparam int F1 = double_it(PW);
    localparam int F2 = audit_pkg::add1(PW);
    assign out_v = bus;
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "top";
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees, opts).database.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        std::map<std::string, std::string> pvals;
        for (auto* p : top->many(UhdmVpi::VpiParamAssign)) {
            auto* lhs = p->get_field_ref("Lhs");
            auto* rhs = p->get_field_ref("Rhs");
            if (lhs && rhs) pvals[std::string(lhs->name())] = std::string(rhs->get_field_string("VpiValue"));
        }
        assert_eq_str(pvals["L"], "INT:7");
        assert_eq_str(pvals["R"], "INT:0");
        assert_eq_str(pvals["S"], "INT:8");
        assert_eq_str(pvals["B"], "INT:8");
        assert_eq_str(pvals["C"], "INT:4");
        assert_eq_str(pvals["O"], "INT:1");
        assert_eq_str(pvals["E"], "INT:4");
        assert_eq_str(pvals["F1"], "INT:12");
        assert_eq_str(pvals["F2"], "INT:7");
    });

    run_test("uhdm_inside_assign_pattern_streaming_and_port_defaults", [] {
        auto tree = parse_ok(R"SV(typedef struct packed {
    logic [7:0] hi;
    logic [7:0] lo;
} s_t;

module sub_def (
    input  logic [7:0] a = 8'hAA,
    output logic [7:0] y
);
    assign y = a;
endmodule

module top (
    input  logic [3:0]  a,
    input  logic [7:0]  b,
    input  logic [31:0] x,
    output logic        in_hit,
    output logic [3:0]  ci_out,
    output s_t          st_out,
    output logic [31:0] rev_out,
    output logic [7:0]  def_out
);
    assign in_hit = a inside {4'd0, [4'd4:4'd7], 4'd9};
    always_comb begin
        case (a) inside
            [4'd2:4'd4]: ci_out = 4'd1;
            default:     ci_out = 4'd0;
        endcase
    end
    assign st_out = s_t'{lo: 8'h5A, hi: b};
    assign rev_out = {<< 8 {x}};
    sub_def u_def (.y(def_out));
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "top";
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees, opts).database.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        auto cas = top->many(UhdmVpi::VpiContAssign);
        assert_eq(cas.size(), size_t{3});
        // in_hit: inside lowered to VpiLogOrOp
        assert_eq(cas[0]->get_field_ref("Rhs")->get_int(UhdmVpi::VpiOpType), int64_t{UhdmVpi::VpiLogOrOp});
        // st_out: reordered to {hi (b), lo (8'h5A)}
        auto* st_rhs = cas[1]->get_field_ref("Rhs");
        assert_eq(st_rhs->get_int(UhdmVpi::VpiOpType), int64_t{UhdmVpi::VpiConcatOp});
        auto st_ops = st_rhs->many(UhdmVpi::VpiOperand);
        assert_eq(st_ops.size(), size_t{2});
        assert_eq_str(st_ops[0]->name(), "b");
        assert_eq_str(st_ops[1]->get_field_string("VpiValue"), "HEX:5a");
        // rev_out: {<< 8 {x}} -> 4 byte PartSelects [7:0], [15:8], [23:16], [31:24]
        auto* rev_rhs = cas[2]->get_field_ref("Rhs");
        assert_eq(rev_rhs->get_int(UhdmVpi::VpiOpType), int64_t{UhdmVpi::VpiConcatOp});
        auto rev_ops = rev_rhs->many(UhdmVpi::VpiOperand);
        assert_eq(rev_ops.size(), size_t{4});
        assert_eq_str(rev_ops[0]->get_field_ref("Left_range")->get_field_string("VpiValue"), "UINT:7");
        assert_eq_str(rev_ops[3]->get_field_ref("Left_range")->get_field_string("VpiValue"), "UINT:31");
        // The closed interval retains its two original sized bounds.
        auto citems = reloaded.get_factory(UhdmObjectType::CaseItem);
        assert_true(citems.size() >= 1, "expected CaseItem");
        auto bounds = citems[0]->many(UhdmVpi::VpiExpr);
        assert_eq(bounds.size(), size_t{1});
        assert_eq_str(bounds[0]->get_field_ref("Left_expr")->get_field_string("VpiValue"), "DEC:2");
        assert_eq_str(bounds[0]->get_field_ref("Right_expr")->get_field_string("VpiValue"), "DEC:4");
        // ANSI port default value bound to High_conn of sub_def.a
        auto sub_mods = top->many(UhdmVpi::VpiModule);
        assert_eq(sub_mods.size(), size_t{1});
        bool bound_default = false;
        for (auto* p : sub_mods[0]->many(UhdmVpi::VpiPort)) {
            if (p->name() == "a") {
                auto* hc = p->get_field_ref("High_conn");
                assert_true(hc != nullptr, "expected High_conn default for unconnected port a");
                assert_eq_str(hc->get_field_string("VpiValue"), "HEX:aa");
                bound_default = true;
            }
        }
        assert_true(bound_default, "expected port a with bound default");
    });

    run_test("uhdm_foreach_do_while_immediate_assert_and_sv2023_diag", [] {
        auto tree = parse_ok(R"SV(module top (
    input  logic [7:0] a,
    output logic [7:0] sum
);
    logic [7:0] arr [0:3];
    localparam int ARR_SZ = $size(arr);
    localparam int ARR_BITS = $bits(arr);
    always_comb begin
        sum = 8'd0;
        foreach (arr[i]) begin
            arr[i] = a + i[7:0];
            sum = sum + arr[i];
        end
        do begin
            if (a == 8'd0) break;
            if (a == 8'd1) continue;
            sum = sum + 8'd1;
        end while (1'b0);
        p_nz: assert (a != 8'hFF);
        assume (a != 8'hFE);
        cover (a == 8'h00);
    end
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees).database.to_packed_bytes());
        assert_true(reloaded.get_factory(UhdmObjectType::ForStmt).size() >= 1, "expected foreach->ForStmt");
        assert_true(reloaded.get_factory(UhdmObjectType::DoWhile).size() >= 1, "expected DoWhile");
        assert_true(reloaded.get_factory(UhdmObjectType::BreakStmt).size() >= 1, "expected BreakStmt");
        assert_true(reloaded.get_factory(UhdmObjectType::ContinueStmt).size() >= 1, "expected ContinueStmt");
        assert_true(reloaded.get_factory(UhdmObjectType::ImmediateAssert).size() == 1, "expected ImmediateAssert");
        assert_true(reloaded.get_factory(UhdmObjectType::ImmediateAssume).size() == 1, "expected ImmediateAssume");
        assert_true(reloaded.get_factory(UhdmObjectType::ImmediateCover).size() == 1, "expected ImmediateCover");
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        std::map<std::string, std::string> pvals;
        for (auto* p : top->many(UhdmVpi::VpiParamAssign)) {
            auto* lhs = p->get_field_ref("Lhs");
            auto* rhs = p->get_field_ref("Rhs");
            if (lhs && rhs) pvals[std::string(lhs->name())] = std::string(rhs->get_field_string("VpiValue"));
        }
        assert_eq_str(pvals["ARR_SZ"], "INT:4");
        assert_eq_str(pvals["ARR_BITS"], "INT:32");

        // Verify WrongLanguageVersion diagnostic formats version argument instead of '{}'
        auto bad = SyntaxTree::from_text(R"SV(module m; localparam string S = """hi"""; endmodule)SV");
        std::string diag_str = bad.format_diagnostics();
        assert_true(diag_str.find("version 1800-2017") != std::string::npos,
                    "expected formatted version 1800-2017 in diagnostic, got: " + diag_str);
        assert_true(diag_str.find("{}") == std::string::npos,
                    "unexpected unformatted '{}' placeholder in diagnostic: " + diag_str);
    });

    run_test("uhdm_const_user_func_folding_and_lfsr_matrix", [] {
        auto tree = parse_ok(R"SV(module mini_lfsr #(
    parameter LFSR_WIDTH = 32,
    parameter LFSR_POLY = 32'h04c11db7,
    parameter LFSR_CONFIG = "GALOIS",
    parameter DATA_WIDTH = 64,
    parameter STYLE = "AUTO"
) (
    input  wire [7:0] dyn_in,
    output wire [7:0] dyn_out,
    output wire [LFSR_WIDTH+DATA_WIDTH-1:0] m0,
    output wire [LFSR_WIDTH+DATA_WIDTH-1:0] m1,
    output wire [LFSR_WIDTH+DATA_WIDTH-1:0] m2,
    output wire [LFSR_WIDTH+DATA_WIDTH-1:0] m3
);
    localparam STYLE_INT = (STYLE == "AUTO") ? "REDUCTION" : STYLE;

    function [LFSR_WIDTH+DATA_WIDTH-1:0] lfsr_mask(input [31:0] index);
        reg [LFSR_WIDTH-1:0] lfsr_mask_state [LFSR_WIDTH-1:0];
        reg [DATA_WIDTH-1:0] lfsr_mask_data [LFSR_WIDTH-1:0];
        reg [LFSR_WIDTH-1:0] state_val;
        reg [DATA_WIDTH-1:0] data_val;
        reg [DATA_WIDTH-1:0] data_mask;
        integer i, j;
        begin
            for (i = 0; i < LFSR_WIDTH; i = i + 1) begin
                lfsr_mask_state[i] = 0;
                lfsr_mask_state[i][i] = 1'b1;
                lfsr_mask_data[i] = 0;
            end
            for (data_mask = {1'b1, {DATA_WIDTH-1{1'b0}}}; data_mask != 0; data_mask = data_mask >> 1) begin
                if (LFSR_CONFIG == "GALOIS") begin
                    state_val = lfsr_mask_state[LFSR_WIDTH-1];
                    data_val = lfsr_mask_data[LFSR_WIDTH-1] ^ data_mask;
                    for (j = LFSR_WIDTH-1; j > 0; j = j - 1) begin
                        if (LFSR_POLY & (1 << j)) begin
                            lfsr_mask_state[j] = lfsr_mask_state[j-1] ^ state_val;
                            lfsr_mask_data[j] = lfsr_mask_data[j-1] ^ data_val;
                        end else begin
                            lfsr_mask_state[j] = lfsr_mask_state[j-1];
                            lfsr_mask_data[j] = lfsr_mask_data[j-1];
                        end
                    end
                    lfsr_mask_state[0] = state_val;
                    lfsr_mask_data[0] = data_val;
                end
            end
            lfsr_mask = {lfsr_mask_data[index], lfsr_mask_state[index]};
        end
    endfunction

    function [7:0] add1(input [7:0] x);
        add1 = x + 8'd1;
    endfunction

    assign dyn_out = add1(dyn_in);

    wire [LFSR_WIDTH+DATA_WIDTH-1:0] masks [0:3];
    genvar n;
    generate
        if (STYLE_INT == "REDUCTION") begin : gen_red
            for (n = 0; n < 4; n = n + 1) begin : loop_n
                wire [LFSR_WIDTH+DATA_WIDTH-1:0] mask = lfsr_mask(n);
                assign masks[n] = mask;
            end
        end
    endgenerate

    assign m0 = masks[0];
    assign m1 = masks[1];
    assign m2 = masks[2];
    assign m3 = masks[3];
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "mini_lfsr";
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees, opts).database.to_packed_bytes());

        // Only the non-constant add1(dyn_in) call remains as a FuncCall; all 4 lfsr_mask(n) calls fold!
        assert_eq(reloaded.get_factory(UhdmObjectType::FuncCall).size(), size_t{1});
        assert_eq_str(reloaded.get_factory(UhdmObjectType::FuncCall)[0]->name(), "add1");

        std::vector<std::string> folded_hex;
        for (const auto& ca : reloaded.get_factory(UhdmObjectType::ContAssign)) {
            auto* lhs = ca->get_field_ref("Lhs");
            auto* rhs = ca->get_field_ref("Rhs");
            if (lhs && lhs->name() == "mask" && rhs && rhs->object_type() == UhdmObjectType::Constant) {
                assert_eq(rhs->get_int(UhdmVpi::VpiSize), int64_t{96});
                assert_eq(rhs->get_int(UhdmVpi::VpiConstType), int64_t{UhdmVpi::VpiHexConst});
                folded_hex.emplace_back(rhs->get_field_string("VpiValue"));
            }
        }
        assert_eq(folded_hex.size(), size_t{4});
        assert_eq_str(folded_hex[0], "HEX:b4e5b025f7011641b4e5b025");
        assert_eq_str(folded_hex[1], "HEX:dd2ed06e19033ac3dd2ed06e");
        assert_eq_str(folded_hex[2], "HEX:eb810f9c50763c70eb810f9");
        assert_eq_str(folded_hex[3], "HEX:1d7021f38a0ec78e1d7021f3");
    });

    run_test("uhdm_nested_concat_flatten_and_static_queries", [] {
        auto tree = parse_ok(R"SV(module m #(parameter int W = 8) (
    input  logic [W-1:0] a,
    input  logic [W-1:0] b,
    input  logic [W-1:0] c,
    output logic [3*W-1:0] y,
    output logic [$high(a):$low(a)] z
);
    localparam int SZ = $size(a);
    localparam int HI = $high(a);
    assign y = {a, {b, {0{a}}, c}};
    assign z = a;
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees).database.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        auto cas = top->many(UhdmVpi::VpiContAssign);
        assert_eq(cas.size(), size_t{2});
        auto* rhs_y = cas[0]->get_field_ref("Rhs");
        assert_eq(rhs_y->get_int(UhdmVpi::VpiOpType), int64_t{UhdmVpi::VpiConcatOp});
        auto ops = rhs_y->many(UhdmVpi::VpiOperand);
        assert_eq(ops.size(), size_t{3});
        assert_eq_str(ops[0]->name(), "a");
        assert_eq_str(ops[1]->name(), "b");
        assert_eq_str(ops[2]->name(), "c");

        bool found_z = false;
        for (auto* v : top->many(UhdmVpi::VpiVariables)) {
            if (v->name() == "z") {
                assert_eq(v->get_int(UhdmVpi::VpiSize), int64_t{8});
                found_z = true;
            }
        }
        assert_true(found_z, "expected 8-bit port z from [$high(a):$low(a)]");
    });

    run_test("uhdm_audit_regressions", [] {
        auto tree = parse_ok(R"SV(module audit_top (
    input  logic [7:0] din,
    output logic [7:0] sum_out,
    output logic [31:0] udiv_out,
    output logic [7:0] se_out
);
    function automatic logic [7:0] sum2(input logic [7:0] a, b);
        return a + b;
    endfunction

    function automatic int unsigned udiv2(input int unsigned a, b);
        return a / b;
    endfunction

    function automatic logic [7:0] side_fx(input logic [7:0] x, output logic [7:0] y);
        y = x + 8'd1;
        return x;
    endfunction

    logic [7:0] tmp_y;
    assign sum_out  = sum2(8'h12, 8'h34);
    assign udiv_out = udiv2(32'h80000000, 32'd2);
    assign se_out   = side_fx(8'h05, tmp_y);
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "audit_top";
        auto packed = UhdmElaborator::elaborate(trees, opts).database.to_packed_bytes();

        // 1. Verify RootDesignsPointerSlot (slot 0) is populated on the wire.
        auto reader = CapnpMessageReader::from_packed(packed);
        auto root = reader.get_root_struct();
        assert_true(!root.is_null(), "expected valid Cap'n Proto root struct");
        auto design_list = root.read_list(UhdmSchema::RootDesignsPointerSlot);
        assert_eq(design_list.count, int32_t{1});

        auto reloaded = UhdmDatabase::load(packed);
        assert_eq(reloaded.designs().size(), size_t{1});
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        assert_true(top->one(UhdmVpi::VpiParent) == reloaded.designs()[0], "expected VpiParent to resolve");
        assert_eq(top->get_int(UhdmVpi::VpiType), int64_t{UhdmVpi::VpiModule});

        // 2. side_fx has an output port -> MUST NOT fold (stays FuncCall); sum2 & udiv2 MUST fold.
        auto calls = reloaded.get_factory(UhdmObjectType::FuncCall);
        assert_eq(calls.size(), size_t{1});
        assert_eq_str(calls[0]->name(), "side_fx");

        std::map<std::string, std::string> ca_vals;
        for (auto* ca : top->many(UhdmVpi::VpiContAssign)) {
            auto* lhs = ca->get_field_ref("Lhs");
            auto* rhs = ca->get_field_ref("Rhs");
            if (lhs && rhs && rhs->object_type() == UhdmObjectType::Constant)
                ca_vals[std::string(lhs->name())] = std::string(rhs->get_field_string("VpiValue"));
        }
        assert_eq_str(ca_vals["sum_out"], "HEX:46");
        assert_eq_str(ca_vals["udiv_out"], "HEX:40000000");

        // 3. Verify Cap'n Proto bounds / zip-bomb rejection.
        bool threw_trunc = false;
        try {
            std::vector<uint8_t> bad = { 0xFF, 0x01, 0x02 };
            (void)CapnpPackedStream::unpack(bad);
        } catch (const std::exception&) {
            threw_trunc = true;
        }
        assert_true(threw_trunc, "expected truncated packed stream to throw");

        bool threw_limit = false;
        try {
            std::vector<uint8_t> bomb = { 0x00, 0xFF }; // 256 zero words = 2048 bytes
            (void)CapnpPackedStream::unpack(bomb, 128);
        } catch (const std::exception&) {
            threw_limit = true;
        }
        assert_true(threw_limit, "expected oversized zero-word run to throw");
    });

    run_test("uhdm_formal_silicon_parser_and_elaborator_regressions", []() {
        const char* src = R"(
module formal_regressions #(
    parameter int unsigned DataWidth = 8,
    parameter type data_t = logic [DataWidth-1:0]
) (
    input  wire        clk,
    input  wire        rst,
    input  wire        s0,
    input  wire        s1,
    input  wire [7:0]  a,
    input  wire [7:0]  b,
    input  wire [7:0]  c,
    input  wire        v,
    input  wire        stall,
    input  wire [3:0]  cnt,
    output wire [7:0]  y,
    output reg         zero,
    output reg  [3:0]  f_nreqs, f_nacks, f_outstanding
);
    assign y = s0 ? (s1 ? a : b) : c;
    always @(posedge clk) begin
        zero <= (cnt <= 4'd1);
    end
    always @(posedge clk)
    if (rst)
        assume(!v);
    else if (stall)
    begin
        assume(v);
        assume(a == 8'h5a);
    end
    data_t [1:0] mem_d, mem_q;
    always_comb mem_d = mem_q;
    function [7:0] mask_fn;
        input [7:0] x;
        input [7:0] m;
        mask_fn = x & m;
    endfunction
    always @(posedge clk) begin
        f_nreqs <= cnt;
        f_nacks <= cnt;
        f_outstanding <= cnt;
    end
endmodule
)";
        auto tree = SyntaxTree::from_text(src);
        assert_eq(tree.diagnostics().size(), size_t{0});
        std::vector<const SyntaxTree*> trees = { &tree };
        auto res = UhdmElaborator::elaborate(trees, ElaborationOptions{});
        auto& db = res.database;
        auto* top = db.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];

        size_t cond_ops = 0, le_ops = 0;
        for (auto* op : db.get_factory(UhdmObjectType::Operation)) {
            if (op->get_field_int("VpiOpType") == UhdmVpi::VpiConditionOp) cond_ops++;
            if (op->get_field_int("VpiOpType") == UhdmVpi::VpiLeOp) le_ops++;
        }
        assert_eq(cond_ops, size_t{2});
        assert_eq(le_ops, size_t{1});
        assert_eq(db.get_factory(UhdmObjectType::ImmediateAssume).size(), size_t{3});

        bool found_mem_d = false, found_mem_q = false;
        for (auto* vn : top->many(UhdmVpi::VpiVariables)) {
            if (vn->name() == "mem_d" || vn->name() == "mem_q") {
                assert_true(vn->object_type() == UhdmObjectType::LogicVar, "expected LogicVar");
                assert_eq(vn->get_field_int("VpiSize"), int64_t{16});
                if (vn->name() == "mem_d") found_mem_d = true;
                if (vn->name() == "mem_q") found_mem_q = true;
            }
        }
        assert_true(found_mem_d && found_mem_q, "expected packed typedef arrays mem_d and mem_q");

        auto* fn = top->many(UhdmVpi::VpiTaskFunc)[0];
        assert_eq(fn->many(UhdmVpi::VpiIODecl).size(), size_t{2});

        for (const char* pname : { "f_nreqs", "f_nacks", "f_outstanding" }) {
            UhdmNode* port = nullptr;
            for (auto* p : top->many(UhdmVpi::VpiPort)) {
                if (p->name() == pname) { port = p; break; }
            }
            assert_true(port != nullptr, "missing ANSI output port");
            assert_eq(port->get_field_int("VpiDirection"), int64_t{UhdmVpi::VpiOutput});
            auto* lc = port->get_field_ref("Low_conn");
            auto* sig = lc->get_field_ref("Actual_group");
            if (!sig) sig = lc;
            assert_eq(sig->get_field_int("VpiSize"), int64_t{4});
        }
    });

    run_test("veloformal_audit_regressions", [] {
        auto tree = parse_ok(R"SV(package vf_pkg;
    typedef logic [7:0] data_t;
endpackage

module vf_top (
    input  logic clk,
    input  logic sel,
    input  logic [7:0] a,
    input  logic [7:0] b,
    output logic [7:0] y,
    output logic       q
);
    typedef logic [7:0] local_data_t;
    local_data_t [1:0] local_mem;
    vf_pkg::data_t [1:0] pkg_mem;

    assign y = sel ? a : b;

    always_ff @(posedge clk) begin
        q <= (a <= b);
        if (sel) begin
            assert (a == b) ;
        end else begin
            q <= 1'b0;
        end
    end

    function [7:0] non_ansi_fn;
        input [7:0] x;
        begin
            non_ansi_fn = x + 8'd1;
        end
    endfunction

    logic [7:0] fn_out;
    assign fn_out = non_ansi_fn(8'd41);
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "vf_top";
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees, opts).database.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        std::map<std::string, int64_t> var_sizes;
        for (auto* v : top->many(UhdmVpi::VpiVariables))
            var_sizes[std::string(v->name())] = v->get_int(UhdmVpi::VpiSize);
        assert_eq(var_sizes["local_mem"], int64_t{16});
        assert_eq(var_sizes["pkg_mem"], int64_t{16});
        bool found_folded = false;
        for (auto* ca : top->many(UhdmVpi::VpiContAssign)) {
            auto* lhs = ca->get_field_ref("Lhs");
            auto* rhs = ca->get_field_ref("Rhs");
            if (lhs && lhs->name() == "fn_out" && rhs && rhs->object_type() == UhdmObjectType::Constant) {
                assert_eq_str(rhs->get_field_string("VpiValue"), "HEX:2a");
                found_folded = true;
            }
        }
        assert_true(found_folded, "expected non-ANSI function body port decl to fold to 0x2a");
    });

    run_test("ieee1800_preprocessor_compliance", [] {
        auto tree = parse_ok(R"SV(module cov_macros;
    localparam int A = `SV_COV_START;
    localparam int B = `SV_COV_STOP;
    localparam int C = `SV_COV_RESET;
    localparam int D = `SV_COV_CHECK;
    localparam int E = `SV_COV_MODULE;
    localparam int F = `SV_COV_HIER;
    localparam int G = `SV_COV_ASSERTION;
    localparam int H = `SV_COV_FSM_STATE;
    localparam int I = `SV_COV_STATEMENT;
    localparam int J = `SV_COV_TOGGLE;
    localparam int K = `SV_COV_OVERFLOW;
    localparam int L = `SV_COV_ERROR;
    localparam int M = `SV_COV_NOCOV;
    localparam int N = `SV_COV_OK;
    localparam int O = `SV_COV_PARTIAL;
    `define DO_INCLUDE(FN) `include FN
endmodule
)SV");
        assert_true(!tree.diagnostics().has_errors(), "expected SV_COV_* and macro-embedded `include to parse");
    });

    run_test("ieee1800_classes_methods_and_constraints", [] {
        parse_ok(R"SV(interface class IC1;
    pure virtual function void f1(logic);
endclass
interface class IC2;
    pure virtual function void f2(int);
endclass
interface class IC3 extends IC1, IC2;
endclass

class static Base #(type T = int);
    function new(int a);
    endfunction : new
endclass

class uvm_tlm_if_base #(type T1 = int, type T2 = int);
endclass
class uvm_port_base #(type IF = int);
endclass
class uvm_analysis_imp #(type T = int, type IMP = int) extends uvm_port_base #(uvm_tlm_if_base #(T, T));
endclass

class Derived extends Base#(int);
    interface class NestedIC;
    endclass
    virtual class NestedVC;
    endclass
    rand bit q;
    rand logic [7:0] value;
    constraint c1 {
        solve value before q;
        soft value[3:1] > 1;
        q -> { value[4] == 0; }
        if (q) { foreach (value[b]) { value[b] == 0; } } else { disable soft value; }
    }
    extern function new(int b, default);
    extern function void SetN(logic);
endclass

function Derived::new(int b, default);
    super.new(b);
endfunction : new

interface bus_if;
    extern function void Write(int);
    extern task Read;
    modport m(import foo, import function void bar(int, logic), task baz);
    modport e(export foo, function void bar(int, logic), task baz, export func);
endinterface

module sub_mod;
    import "DPI-C" context \begin = function void dpi_f1(input, output logic[]);
    function void fn_body;
        const ref int b;
        nettype int nt;
    endfunction
    task bus_if.Read;
    endtask
endmodule
)SV");
    });

    run_test("ieee1800_randsequence_and_covergroup", [] {
        parse_ok(R"SV(module rs_cg(input logic clk, input logic [3:0] a, input logic [3:0] b);
    int x;
    initial begin
        randsequence (main)
            main : first | second := 2 | rand join (0.5) third fourth;
            first : { x = 1; };
            second : if (x > 0) first else third;
            third : repeat (2) fourth;
            fourth : case (x)
                0 : first;
                default : second;
            endcase;
        endsequence
    end

    typedef enum { RED, GREEN, BLUE } color_e;
    color_e col;

    covergroup g_block @@(begin main_blk or end main_blk);
    endgroup

    covergroup cg @(posedge clk);
        typedef int my_int_t;
        ;
        function int helper(int v); return v + 1; endfunction
        int cp_a: coverpoint a {
            bins lo = {[0:3]};
            bins tr1 = (0 => 1 => [2:3]);
            bins tr2 = (2 [-> 3:5]);
        }
        cp_b: coverpoint b;
        cp_col: coverpoint col {
            bins t1 = (RED => 1 => [0:2]);
        }
        cx: cross cp_a, cp_b {
            bins c1 = binsof(cp_a) intersect {[0:1]} && !binsof(cp_b.lo) with (cp_a > 0);
        }
    endgroup
endmodule
)SV");
    });

    run_test("ieee1800_sva_and_events", [] {
        parse_ok(R"SV(module sva_full(input logic clk, clk1, clk2, a, b, c, d, e, p, q, valid, in1, x, y);
    logic [7:0] lv;
    sequence s_match;
        (valid, lv = in1) ##1 (~a)[*1:$];
    endsequence
    property recProp(pp, bb);
        pp and (1'b1 |=> recProp(pp, bb));
    endproperty
    property pq(xx, qq);
        qq and nexttime pq(xx, qq);
    endproperty

    always @((a) && (b)) begin end
    always @$global_clock begin end

    initial begin
        if (a ? b : c) begin end
        if (a matches 1'b1 &&& b ? 1 : 0) begin end
    end

    assert property (@(posedge clk) a[*2] |-> ((##[1:3] c) or (d |=> e)));
    assert property (##0 a[*1:4] ##0 b[=4] ##0 c[->1:2] ##0 c[*] ##1 d[+]);
    assert property ((a within b) within (((c))[*3]));
    assert property ((@(posedge b) a iff b) implies c);
    cover property (event_arg_example((x iff y, negedge clk)));
    a4: assert property (p_multiclock(negedge clk2, , posedge clk1, a));
endmodule
)SV");
    });

    run_test("ieee1800_udps_specify_params_checkers", [] {
        parse_ok(R"SV(package chk_pkg;
    checker c(input int x, event ev = posedge clk);
    endchecker
    class C #(type T = int);
    endclass
endpackage

checker c1(event e, input logic a);
endchecker

extern (* asdf = 1 *) primitive ep1(output reg r, input a);
primitive p1((* a *) output reg o = 1'bx, (* b, c = 1 *) input i, j);
    table 0 0 : 0; endtable
endprimitive
primitive ep1(.*);
    table 0 : 1; endtable
endprimitive

interface my_if;
    typedef int data_t;
    int a;
    modport mod(input a);
endinterface

module param_mod #(foo, foo2 [3:1][9:0] = 4:3:9, parameter blah = 1,
                   localparam type stuff = shortint, stuff2, stuff3 = int, int val = 2) (p, y);
    my_if p;
    my_if.mod y;
    typedef p.data_t my_data_t;
    parameter bar = type(val)'{1, 2, 3};
    defparam u.i = 1:2:3;

    $unit::c1 u_unit();
    chk_pkg::c u_pkg(1);
    bind param_mod chk_pkg::c u_bind(1);
    bind param_mod Probe #(.T(chk_pkg::C#())) u_probe();
    p1 #1 u_udp(o, i, j);
    p1 (supply0, pull1) u_str(o, i, j);

    initial begin
        chk_pkg::c u_proc(1);
        c1 check_inside(posedge i, j);
        for (enum {A, B} f = A; f != B; f = B) begin
            automatic int k = B;
        end
    end

    specify
        specparam PATHPULSE$ = (1:2:3, 4:5:6);
        pulsestyle_onevent o;
        if (i == 1'b1) (i => o) = (5.6, 8.0);
        ifnone (i => o) = 15.0, 15.0;
        (i -=> (o +: 1)) = (1, 2, 3);
        $setuphold(posedge i, j, 1, 2, notify, 0:1:0);
        $setup(j &&& i, posedge i, 0:1:2);
    endspecify
endmodule
)SV");
    });

    run_test("ieee1800_advanced_preprocessor_compliance", [] {
        auto tree = parse_ok(R"SV(`ifdef UNDEF_BRANCH
`define Q `endif
bogus_should_be_skipped
`endif

`define FOO(x) x
`define TOP(a, b) a + b
`define IGNORE(x) 1
`define REPEAT(n, d) `REPEAT_``n(d)
`define REPEAT_1(d) d
`define REPEAT_2(d) `REPEAT_1(d) + d
`define FUNC(n) n
`define FROB(asdf) `asdf
`define FROB_DEF(asdf) `asdf STUFF 7
`FROB_DEF(define)

`define OUTER(n) \
  `define INNER(x) (x + n) \
  `define INNER2 `INNER(2) + `INNER(3) \
  localparam int P_OUTER = `INNER(1) + `INNER2;

`define DEF_WITH_BLANK(d) d \

`define COND_MAC \
  `ifdef NEVER_DEF \
    `unknown_skipped \
  `else \
    42 \
  `endif

`define LINE_CONT_COMMENT(v) v // comment with continuation \
  + 1

module adv_pp;
    localparam int A = `FOO(`FOO(3));
    localparam int B = `TOP(`TOP(1, 2), `TOP(3, 4));
    localparam int C = `IGNORE(`UNDEF_ARG_OK);
    localparam int D = `REPEAT(`FUNC(2), 5);
    localparam int E = `FROB(STUFF);
    `OUTER(4)
    localparam int F = `DEF_WITH_BLANK(9);
    localparam int G = `COND_MAC;
    localparam int H = `LINE_CONT_COMMENT(10);
endmodule
)SV");
        assert_true(!tree.diagnostics().has_errors(), "expected advanced IEEE 1800 preprocessor constructs to pass");
        std::vector<const SyntaxTree*> trees = { &tree };
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees).database.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        std::map<std::string, std::string> pvals;
        for (auto* p : top->many(UhdmVpi::VpiParamAssign)) {
            auto* lhs = p->get_field_ref("Lhs");
            auto* rhs = p->get_field_ref("Rhs");
            if (lhs && rhs) pvals[std::string(lhs->name())] = std::string(rhs->get_field_string("VpiValue"));
        }
        assert_eq_str(pvals["A"], "INT:3");
        assert_eq_str(pvals["B"], "INT:10");
        assert_eq_str(pvals["C"], "INT:1");
        assert_eq_str(pvals["D"], "INT:10");
        assert_eq_str(pvals["E"], "INT:7");
        assert_eq_str(pvals["P_OUTER"], "INT:18");
        assert_eq_str(pvals["F"], "INT:9");
        assert_eq_str(pvals["G"], "INT:42");
        assert_eq_str(pvals["H"], "INT:11");
    });

    run_test("uhdm_concurrent_sva_assertions_and_properties", [] {
        auto tree = parse_ok(R"SV(
module sva_top (
    input logic clk,
    input logic rst,
    input logic req,
    input logic gnt,
    input logic ack
);
    sequence s_req_gnt;
        req ##[1:$] gnt;
    endsequence

    property p_liveness;
        @(posedge clk) disable iff (rst)
        req |-> s_eventually gnt;
    endproperty

    p_assert_live: assert property (p_liveness);
    p_assume_fair: assume property (@(posedge clk) disable iff (rst) req |=> ##2 ack);
    p_cover_seq:   cover property (@(posedge clk) disable iff (rst) s_req_gnt);
    p_repeat:      assert property (@(posedge clk) disable iff (rst) req[*2] |-> gnt);
    always_ff @(posedge clk) if (!$initstate) assert (req || !req);
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "sva_top";
        auto reloaded = UhdmDatabase::load(UhdmElaborator::elaborate(trees, opts).database.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];

        assert_eq(top->get_field_list("Sequence_decls").size(), size_t{1});
        assert_eq(top->get_field_list("Property_decls").size(), size_t{1});
        auto assertions = top->get_field_list("Assertions");
        assert_eq(assertions.size(), size_t{4});

        assert_true(assertions[0]->object_type() == UhdmObjectType::AssertStmt, "assert 0 type");
        assert_eq_str(assertions[0]->get_field_string("VpiName"), "p_assert_live");
        assert_true(assertions[1]->object_type() == UhdmObjectType::Assume, "assert 1 type");
        assert_eq_str(assertions[1]->get_field_string("VpiName"), "p_assume_fair");
        assert_true(assertions[2]->object_type() == UhdmObjectType::Cover, "assert 2 type");
        assert_eq_str(assertions[2]->get_field_string("VpiName"), "p_cover_seq");
        assert_true(assertions[3]->object_type() == UhdmObjectType::AssertStmt, "assert 3 type");
        assert_eq_str(assertions[3]->get_field_string("VpiName"), "p_repeat");

        auto has_op = [&](int64_t op_type) {
            for (auto* op : reloaded.get_factory(UhdmObjectType::Operation)) {
                if (op->get_field_int("VpiOpType") == op_type) return true;
            }
            return false;
        };
        assert_true(has_op(UhdmVpi::VpiOverlapImplyOp), "expected VpiOverlapImplyOp");
        assert_true(has_op(UhdmVpi::VpiNonOverlapImplyOp), "expected VpiNonOverlapImplyOp");
        assert_true(has_op(UhdmVpi::VpiSEventuallyOp), "expected VpiSEventuallyOp");
        assert_true(has_op(UhdmVpi::VpiCycleDelayOp), "expected VpiCycleDelayOp");
        assert_true(has_op(UhdmVpi::VpiConsecRepeatOp), "expected VpiConsecRepeatOp");
        assert_true(!reloaded.get_factory(UhdmObjectType::PropertyInst).empty(), "expected PropertyInst");
        assert_true(!reloaded.get_factory(UhdmObjectType::SequenceInst).empty(), "expected SequenceInst");
        bool has_initstate = false;
        for (auto* sf : reloaded.get_factory(UhdmObjectType::SysFuncCall)) {
            if (sf->get_field_string("VpiName") == "$initstate") has_initstate = true;
        }
        assert_true(has_initstate, "expected bare $initstate SysFuncCall");
    });

    run_test("uhdm_veloformal_dual_frontend_parity_regressions", [] {
        const char* sv = R"(
package parity_pkg;
    typedef enum logic [6:0] {
        OP_LOAD = 7'h03,
        OP_ADD  = 7'h33
    } op_e;

    typedef struct packed {
        logic [3:0] tag;
        logic [7:0] val;
    } entry_t;

    localparam logic [1:0][7:0] PKG_PACK2D = {8'hDE, 8'hAD};

    function automatic logic [7:0] add_one(input logic [7:0] x);
        return x + 8'd1;
    endfunction

    property p_imp(a, b);
        a |-> b;
    endproperty
endpackage

interface bus_if;
    logic       req;
    logic       ack;
    logic [7:0] data;

    modport dev (
        input  req, data,
        output ack
    );
endinterface

module bus_dev (
    input  logic clk,
    bus_if.dev   bus
);
    assign bus.ack = bus.req;
endmodule

module parity_top #(
    parameter logic [7:0] FillOnes = '1
) (
    input  logic       clk,
    input  logic       a,
    input  logic       b,
    input  logic [1:0] idx,
    input  logic [7:0] din,
    input  parity_pkg::entry_t [1:0] entries,
    output logic [7:0] y_lut,
    output logic [7:0] y_mat,
    output logic [7:0] y_fn,
    output logic [7:0] y_fill,
    output logic [7:0] y_pack,
    output logic [7:0] y_pkg_pack,
    output logic [14:0] y_concat,
    output logic       y_imp,
    output logic       y_iff,
    output logic       y_let,
    output logic       y_ack,
    output logic [3:0] y_cfg_tag,
    output logic [3:0] y_arr_tag,
    output logic [15:0] y_str_bits
);
    import parity_pkg::*;

    localparam logic [7:0] LUT [0:3] = '{8'h11, 8'h22, 8'h33, 8'h44};
    localparam logic [7:0] MAT [0:1][0:1] = '{'{8'h01, 8'h02}, '{8'h03, 8'h04}};
    localparam logic [1:0][7:0] PACKED2D = {8'hAA, 8'h55};
    localparam logic [6:0] LOCAL_OP = 7'h17;
    localparam entry_t CFG = '{tag: 4'hA, val: 8'h5C};

    assign y_lut      = LUT[idx];
    assign y_mat      = MAT[1][0];
    assign y_fn       = add_one(din);
    assign y_fill     = FillOnes;
    assign y_pack     = PACKED2D[1];
    assign y_pkg_pack = parity_pkg::PKG_PACK2D[idx[0]][7:0];
    assign y_concat   = {1'b1, OP_ADD, LOCAL_OP};
    assign y_imp      = a -> b;
    assign y_iff      = a <-> b;
    assign y_cfg_tag  = CFG.tag;
    assign y_arr_tag  = entries[idx[0]].tag;
    assign y_str_bits = 16'("AB");

    let nz = (din != 8'd0);
    let eq_val(x, v) = (x == v);
    assign y_let = nz && eq_val(din, 8'h42);

    if (1) begin : g_blk
        typedef logic [3:0] nib_t;
        let g_ok(v) = (v != 4'd0);
        nib_t g_sig;
        assign g_sig = CFG.tag;
        assert property (@(posedge clk) parity_pkg::p_imp(g_ok(g_sig), b));
    end

    bus_if u_bus();
    assign u_bus.req  = a;
    assign u_bus.data = din;
    assign y_ack      = u_bus.ack;
    bus_dev u_dev (
        .clk (clk),
        .bus (u_bus.dev)
    );
endmodule
)";
        auto tree = SyntaxTree::from_text(sv, "parity_top.sv");
        assert_true(tree.diagnostics().empty(), "expected clean parse for parity_top");
        ElaborationOptions opts;
        opts.top_module = "parity_top";
        auto res = UhdmElaborator::elaborate(tree, opts);
        assert_true(res.ok() && res.database.elaboration_errors().empty(), "expected clean elaboration for parity_top");

        auto verify_db = [](const UhdmDatabase& db) {
            assert_eq(db.designs().size(), size_t{1});
            auto* design = db.designs()[0];
            auto pkgs = design->get_field_list("AllPackages");
            assert_eq(pkgs.size(), size_t{1});
            bool found_add_one = false;
            for (auto* f : pkgs[0]->get_field_list("Task_funcs")) {
                if (f->get_field_string("VpiName") == "add_one") found_add_one = true;
            }
            assert_true(found_add_one, "expected package function add_one in Design::AllPackages");

            auto* top = design->get_field_list("TopModules")[0];
            std::unordered_map<std::string, std::pair<int64_t, std::string>> param_sizes;
            for (auto* pn : top->get_field_list("Parameters")) {
                std::string name = pn->get_field_string("VpiName");
                auto* expr = pn->get_field_ref("Expr");
                param_sizes[name] = {pn->get_field_int("VpiSize"), expr ? expr->get_field_string("VpiValue") : ""};
            }
            assert_eq(param_sizes["FillOnes"].first, int64_t{8});
            assert_eq_str(param_sizes["FillOnes"].second, "HEX:ff");
            assert_eq(param_sizes["LOCAL_OP"].first, int64_t{7});
            assert_eq_str(param_sizes["LOCAL_OP"].second, "HEX:17");

            std::unordered_map<std::string, UhdmNode*> cont_rhs;
            for (auto* ca : top->get_field_list("Cont_assigns")) {
                auto* lhs = ca->get_field_ref("Lhs");
                auto* rhs = ca->get_field_ref("Rhs");
                if (lhs && rhs) cont_rhs[lhs->get_field_string("VpiName")] = rhs;
            }
            assert_eq_str(cont_rhs["y_mat"]->get_field_string("VpiValue"), "HEX:3");
            assert_eq_str(cont_rhs["y_pack"]->get_field_string("VpiValue"), "HEX:aa");
            assert_eq_str(cont_rhs["y_cfg_tag"]->get_field_string("VpiValue"), "HEX:a");
            assert_eq_str(cont_rhs["y_str_bits"]->get_field_string("VpiValue"), "HEX:4142");
            assert_eq(cont_rhs["y_imp"]->get_field_int("VpiOpType"), int64_t{UhdmVpi::VpiImplyOp});
            assert_eq(cont_rhs["y_iff"]->get_field_int("VpiOpType"), int64_t{UhdmVpi::VpiIffOp});
            assert_eq(cont_rhs["y_lut"]->get_field_int("VpiOpType"), int64_t{UhdmVpi::VpiConditionOp});
            assert_eq(cont_rhs["y_let"]->get_field_int("VpiOpType"), int64_t{UhdmVpi::VpiLogAndOp});
            // y_pkg_pack slices a dynamic mux over PKG_PACK2D
            assert_true(cont_rhs["y_pkg_pack"] != nullptr, "expected y_pkg_pack rhs");
            // y_arr_tag should be a PartSelect [11:8] on entries[idx[0]]
            assert_true(cont_rhs["y_arr_tag"]->object_type() == UhdmObjectType::PartSelect,
                        "expected PartSelect for indexed struct-array member");
            assert_eq(cont_rhs["y_arr_tag"]->get_field_int("VpiSize"), int64_t{4});

            // y_concat operand 1 (OP_ADD) and operand 2 (LOCAL_OP) must have VpiSize == 7
            auto concat_ops = cont_rhs["y_concat"]->get_field_list("Operands");
            assert_eq(concat_ops.size(), size_t{3});
            assert_eq(concat_ops[1]->get_field_int("VpiSize"), int64_t{7});
            assert_eq(concat_ops[2]->get_field_int("VpiSize"), int64_t{7});

            // Interface instance u_bus and modport-expanded u_dev child module
            UhdmNode* u_dev = nullptr;
            bool saw_u_bus = false;
            for (auto* child : top->get_field_list("Modules")) {
                auto cname = child->get_field_string("VpiName");
                if (cname == "u_bus") saw_u_bus = true;
                if (cname == "u_dev") u_dev = child;
            }
            assert_true(saw_u_bus, "expected u_bus interface child");
            assert_true(u_dev != nullptr, "expected u_dev child");
            bool saw_req = false;
            bool saw_ack = false;
            for (auto* p : u_dev->get_field_list("Ports")) {
                auto pname = p->get_field_string("VpiName");
                auto dir = p->get_field_int("VpiDirection");
                auto* hc = p->get_field_ref("High_conn");
                auto hfull = hc ? hc->get_field_string("VpiFullName") : std::string{};
                if (pname == "bus.req" && dir == UhdmVpi::VpiInput && hfull == "u_bus.req") saw_req = true;
                if (pname == "bus.ack" && dir == UhdmVpi::VpiOutput && hfull == "u_bus.ack") saw_ack = true;
            }
            assert_true(saw_req, "expected bus.req input wired to u_bus.req");
            assert_true(saw_ack, "expected bus.ack output wired to u_bus.ack");

            // Package parameterized property p_imp expanded into Assert with VpiOverlapImplyOp
            bool saw_overlap_imply = false;
            for (auto* op : db.get_factory(UhdmObjectType::Operation)) {
                if (op->get_field_int("VpiOpType") == UhdmVpi::VpiOverlapImplyOp) saw_overlap_imply = true;
            }
            assert_true(saw_overlap_imply, "expected package property p_imp expanded with VpiOverlapImplyOp");
        };

        verify_db(res.database);
        auto bytes = res.database.to_packed_bytes();
        auto reloaded = UhdmDatabase::load(bytes);
        verify_db(reloaded);

        // Unknown module diagnostic reporting
        auto bad_tree = SyntaxTree::from_text("module bad_top; missing_sub u0(); endmodule", "bad.sv");
        auto bad_res = UhdmElaborator::elaborate(bad_tree);
        assert_true(!bad_res.ok(), "expected elaboration error on unknown module");
        bool saw_missing = false;
        for (const auto& e : bad_res.database.elaboration_errors()) {
            if (e.find("missing_sub") != std::string::npos) saw_missing = true;
        }
        assert_true(saw_missing, "expected unknown module error mentioning missing_sub");
    });

    run_test("uhdm_static_audit_fixes_regressions", [] {
        const char* sv = R"(
module audit_fixes (
    input  logic [7:0]        a,
    input  logic signed [7:0] sa,
    input  logic [0:3][7:0]   asc_p,
    output logic [15:0]       w_cast,
    output logic signed [7:0] s_cast,
    output logic [7:0]        u_cast,
    output logic [7:0]        asc_elem0,
    output logic [7:0]        case_out,
    output logic [63:0]       ashr0_out,
    output logic [7:0]        mixed_out,
    output logic signed [7:0] slit_out
);
    // 1. ConstBits::ashr on 64-bit negative value with shift == 0 (was shift-by-64 UB / -1 corruption)
    localparam logic signed [63:0] NEG64 = 64'sh8000_0000_0000_0005;
    localparam logic signed [63:0] ASHR0 = NEG64 >>> 0;
    assign ashr0_out = ASHR0;

    // 2. IEEE 1800 §11.8.2 mixed signed/unsigned widening (4'sb1111 + 8'd0 == 8'h0F, NOT 8'hFF)
    localparam logic [7:0] MIXED = 4'sb1111 + 8'd0;
    assign mixed_out = MIXED;

    // 3. Signed vector literal carries signed Typespec
    assign slit_out = 8'sd5;

    // 4. Non-constant CastExpression and SignedCastExpression emit VpiCastOp
    assign w_cast = 16'(a);
    assign s_cast = signed'(a);
    assign u_cast = unsigned'(sa);

    // 5. Ascending multi-dim packed array: asc_p[0] is MSB [31:24], NOT [7:0]
    assign asc_elem0 = asc_p[0];

    // 6. case (...) inside preserves VpiCaseInside
    always_comb begin
        case (a) inside
            8'b1???_0000: case_out = 8'hAA;
            default:      case_out = 8'h55;
        endcase
    end
endmodule
)";
        auto tree = SyntaxTree::from_text(sv, "audit_fixes.sv");
        assert_true(tree.diagnostics().empty(), "expected clean parse for audit_fixes");
        auto res = UhdmElaborator::elaborate(tree);
        assert_true(res.ok() && res.database.elaboration_errors().empty(), "expected clean elaboration for audit_fixes");

        auto verify_db = [](const UhdmDatabase& db) {
            auto* top = db.designs()[0]->get_field_list("TopModules")[0];

            bool found_ashr0 = false;
            bool found_mixed = false;
            bool ashr0_signed_ts = false;
            for (auto* pa : top->get_field_list("Param_assigns")) {
                auto* lhs = pa->get_field_ref("Lhs");
                auto* rhs = pa->get_field_ref("Rhs");
                if (!lhs || !rhs) continue;
                auto pname = lhs->get_field_string("VpiName");
                if (pname == "ASHR0") {
                    assert_eq_str(rhs->get_field_string("VpiValue"), "HEX:8000000000000005");
                    if (auto* ts = rhs->get_field_ref("Typespec"); ts && ts->get_field_bool("VpiSigned"))
                        ashr0_signed_ts = true;
                    found_ashr0 = true;
                } else if (pname == "MIXED") {
                    assert_eq_str(rhs->get_field_string("VpiValue"), "HEX:f");
                    found_mixed = true;
                }
            }
            assert_true(found_ashr0 && found_mixed, "expected ASHR0 and MIXED param assigns");
            assert_true(ashr0_signed_ts, "expected signed Typespec on signed Constant ASHR0");

            // Verify signed vector literal 8'sd5 carries signed Typespec
            bool saw_slit_signed = false;
            for (auto* ca : top->get_field_list("Cont_assigns")) {
                auto* lhs = ca->get_field_ref("Lhs");
                auto* rhs = ca->get_field_ref("Rhs");
                if (lhs && rhs && lhs->get_field_string("VpiName") == "slit_out") {
                    if (auto* ts = rhs->get_field_ref("Typespec"); ts && ts->get_field_bool("VpiSigned"))
                        saw_slit_signed = true;
                }
            }
            assert_true(saw_slit_signed, "expected signed Typespec on 8'sd5 vector literal");

            // Verify VpiCastOp operations for w_cast (size 16), s_cast (signed), u_cast (unsigned)
            int cast_ops = 0;
            bool saw_width_cast = false;
            bool saw_signed_cast = false;
            bool saw_unsigned_cast = false;
            for (auto* op : db.get_factory(UhdmObjectType::Operation)) {
                if (op->get_field_int("VpiOpType") == UhdmVpi::VpiCastOp) {
                    ++cast_ops;
                    int64_t sz = op->get_field_int("VpiSize");
                    if (sz == 16) {
                        saw_width_cast = true;
                    } else if (sz == -1) {
                        if (auto* ts = op->get_field_ref("Typespec")) {
                            if (ts->get_field_bool("VpiSigned")) saw_signed_cast = true;
                            else saw_unsigned_cast = true;
                        }
                    }
                }
            }
            assert_eq(cast_ops, 3);
            assert_true(saw_width_cast && saw_signed_cast && saw_unsigned_cast,
                        "expected width, signed, and unsigned VpiCastOp nodes");

            // Verify asc_p[0] -> PartSelect [31:24]
            bool saw_asc_slice = false;
            for (auto* ps : db.get_factory(UhdmObjectType::PartSelect)) {
                if (ps->get_field_string("VpiName") == "asc_p") {
                    assert_eq_str(ps->get_field_ref("Left_range")->get_field_string("VpiValue"), "UINT:31");
                    assert_eq_str(ps->get_field_ref("Right_range")->get_field_string("VpiValue"), "UINT:24");
                    saw_asc_slice = true;
                }
            }
            assert_true(saw_asc_slice, "expected asc_p[0] PartSelect [31:24]");

            // Verify case (...) inside has VpiCaseType == VpiCaseInside
            auto cases = db.get_factory(UhdmObjectType::CaseStmt);
            assert_eq(cases.size(), size_t{1});
            assert_eq(cases[0]->get_field_int("VpiCaseType"), int64_t{UhdmVpi::VpiCaseInside});
        };

        verify_db(res.database);
        auto bytes = res.database.to_packed_bytes();
        auto reloaded = UhdmDatabase::load(bytes);
        verify_db(reloaded);
    });

    run_test("cpp26_contracts_and_std_simd", [] {
        // 1. Verify C++26 compilation, Contracts, std::simd, and C++26 placeholder variables (`_`)
#ifdef _MSC_VER
        VFE_STATIC_ASSERT_MSG(_MSVC_LANG >= 202400L,
                              std::string_view("vfe_cpp_tests must be compiled as C++26 / c++latest"));
#else
        VFE_STATIC_ASSERT_MSG(__cplusplus >= 202400L,
                              std::string_view("vfe_cpp_tests must be compiled as C++26"));
#endif
#if VFE_HAS_STD_SIMD
        VFE_STATIC_ASSERT_MSG(VFE_HAS_STD_SIMD == 1,
                              std::string_view("std::simd / <experimental/simd> must be enabled"));
        VFE_CONTRACT_ASSERT(vfe::util::kSimdByteWidth >= 16);
        assert_true(vfe::util::kSimdByteWidth >= 16, "expected >= 128-bit SIMD byte vectors");
#endif
#if defined(__cpp_contracts)
        VFE_STATIC_ASSERT_MSG(VFE_HAS_CONTRACTS == 1,
                                std::string_view("C++26 contracts must be active when __cpp_contracts is defined"));
#endif
#if VFE_HAS_PLACEHOLDER_VARS
        auto _ = vfe::util::kSimdByteWidth;
        auto _ = vfe::util::kSimdU64Width;
#endif

        // 2. Exhaustive SIMD boundary testing across lengths 0..130 (crossing 16/32/64 byte lanes)
        for (size_t prefix : {size_t{0}, size_t{1}, size_t{7}, size_t{15}, size_t{16}, size_t{17},
                              size_t{31}, size_t{32}, size_t{33}, size_t{63}, size_t{64}, size_t{65}, size_t{129}}) {
            // Horizontal whitespace skipping
            std::string ws(prefix, ' ');
            if (prefix > 2) ws[prefix / 2] = '\t';
            ws.push_back('x');
            assert_eq(vfe::util::simd_skip_horizontal_ws(ws.data(), 0, ws.size()), prefix);

            // Newline search (\n and \r\n across SIMD boundaries)
            std::string line(prefix, 'a');
            line += "\r\nb";
            assert_eq(vfe::util::simd_find_newline(line.data(), 0, line.size()), prefix);
            auto loff = SourceManager::compute_line_offsets(line);
            assert_eq(loff.size(), size_t{2});
            assert_eq(loff[0], uint32_t{0});
            assert_eq(loff[1], static_cast<uint32_t>(prefix + 2));

            // Block comment end (including decoy '*' before real '*/')
            std::string bc(prefix, 'c');
            if (prefix > 4) bc[prefix / 2] = '*';
            bc += "*/tail";
            assert_eq(vfe::util::simd_find_block_comment_end(bc.data(), 0, bc.size()), prefix);

            // Identifier scan
            std::string id(prefix, 'A');
            if (prefix > 3) { id[1] = '_'; id[2] = '$'; id[3] = '9'; }
            id += "+rest";
            assert_eq(vfe::util::simd_skip_identifier(id.data(), 0, id.size()), prefix);

            // String special scan (normal vs triple-quoted)
            std::string str(prefix, 'z');
            str += "\n\"";
            assert_eq(vfe::util::simd_find_string_special(str.data(), 0, str.size(), false), prefix);
            assert_eq(vfe::util::simd_find_string_special(str.data(), 0, str.size(), true), prefix + 1);

            // JSON escape scan
            std::string js(prefix, 'k');
            js += "\\n";
            assert_eq(vfe::util::simd_find_json_escape(js.data(), 0, js.size()), prefix);
        }

        // 3. Cap'n Proto SIMD tag computation parity against scalar bitmask for all 256 patterns
        for (uint32_t pat = 0; pat < 256; ++pat) {
            uint8_t word[8];
            for (int b = 0; b < 8; ++b)
                word[b] = ((pat >> b) & 1u) ? static_cast<uint8_t>(0x11u * (b + 1)) : uint8_t{0};
            assert_eq(vfe::util::simd_compute_capnp_tag(word), static_cast<uint8_t>(pat));
        }

        // 4. Cap'n Proto SIMD zero-word run counting across 0..40 words
        std::vector<uint8_t> zbuf(40 * 8, 0);
        assert_eq(vfe::util::simd_count_zero_words(zbuf.data(), 40), size_t{40});
        for (size_t nz : {size_t{0}, size_t{1}, size_t{3}, size_t{4}, size_t{5}, size_t{17}, size_t{39}}) {
            std::fill(zbuf.begin(), zbuf.end(), 0);
            zbuf[nz * 8 + 3] = 0x5A;
            assert_eq(vfe::util::simd_count_zero_words(zbuf.data(), 40), nz);
        }

        // 5. Wide SVInt (> 256 bits) std::simd unknown detection + contracts
        std::vector<uint64_t> wide_val(10, 0xCAFEBABE12345678ULL);
        std::vector<uint64_t> wide_unk(10, 0ULL);
        SVInt clean = SVInt::from_words(640, wide_val, wide_unk, false);
        assert_true(!clean.has_unknown(), "expected 640-bit clean SVInt to have no unknowns");
        wide_unk[7] = 1ULL << 13;
        SVInt dirty = SVInt::from_words(640, wide_val, wide_unk, false);
        assert_true(dirty.has_unknown(), "expected 640-bit SVInt with unknown in word 7 to detect unknown");
    });

    run_test("uhdm_packed_struct_array_large_struct_and_bits_indexed_select", [] {
        auto tree = parse_ok(R"SV(
package parity_pkg;
    typedef struct packed {
        int unsigned exp_bits;
        int unsigned man_bits;
    } enc_t;

    localparam enc_t [0:1] ENCS = '{ '{8, 23}, '{11, 52} };

    function automatic int unsigned enc_w(input int unsigned idx);
        return ENCS[idx].exp_bits + ENCS[idx].man_bits + 1;
    endfunction

    typedef struct packed {
        logic [63:0][63:0] big_arr;
        bit                en_flag;
        int unsigned       hi_idx;
        int unsigned       lo_idx;
    } big_cfg_t;

    localparam big_cfg_t BIG_ZERO = big_cfg_t'(0);
endpackage

module parity_top #(
    parameter parity_pkg::big_cfg_t CFG = parity_pkg::BIG_ZERO,
    parameter int PAT = 8'b0000_0101,
    localparam int WIDTH = parity_pkg::enc_w(1),
    localparam int PBITS = $bits(PAT),
    localparam int SLICE_BITS = $bits(PAT[2:0])
) (
    input  logic [WIDTH-1:0]  fp_in,
    input  logic [31:0]       bus_in,
    output logic [PBITS-1:0]  pat_out,
    output logic              flag_out,
    output logic [7:0]        slice_out
);
    localparam logic [15:0] IND = 16'h0201;
    assign pat_out = PBITS'(SLICE_BITS);
    always_comb begin
        if (CFG.en_flag)
            flag_out = 1'b1;
        else
            flag_out = 1'b0;
    end
    assign slice_out = bus_in[IND[0*8 +: 8]*8 +: 8];
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "parity_top";
        auto elab = UhdmElaborator::elaborate(trees, opts);
        assert_true(elab.errors.empty(), "expected no elaboration errors");
        auto reloaded = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];

        std::unordered_map<std::string, std::string> pmap;
        for (auto* pa : top->get_field_list("Param_assigns")) {
            auto* lhs = pa->get_field_ref("Lhs");
            auto* rhs = pa->get_field_ref("Rhs");
            if (lhs && rhs) pmap[lhs->name()] = rhs->get_field_string("VpiValue");
        }
        assert_eq_str(pmap["WIDTH"], "INT:64");
        assert_eq_str(pmap["PBITS"], "INT:32");
        assert_eq_str(pmap["SLICE_BITS"], "INT:3");

        int64_t fp_w = -1;
        for (auto* v : top->many(UhdmVpi::VpiVariables)) {
            if (v->name() == "fp_in") fp_w = v->get_int(UhdmVpi::VpiSize);
        }
        assert_eq(fp_w, int64_t{64});

        auto ips = reloaded.get_factory(UhdmObjectType::IndexedPartSelect);
        assert_true(!ips.empty(), "expected IndexedPartSelect node");
        auto* base_expr = ips[0]->get_field_ref("Base_expr");
        assert_true(base_expr != nullptr && base_expr->object_type() == UhdmObjectType::Constant,
                    "expected constant-folded IndexedPartSelect Base_expr");
    });

    run_test("uhdm_typedef_cast_width_and_default_clocking_disable", []() {
        auto tree = parse_ok(R"SV(
package cast_pkg;
    typedef enum logic [11:0] { CSR_MSTATUS = 12'h300 } csr_e;
endpackage

module sva_cast_top (
    input logic clk,
    input logic rstn,
    input logic [31:0] instr,
    input logic req,
    input logic gnt,
    output logic [6:0] op_out,
    output logic [11:0] csr_out
);
    typedef enum logic [6:0] { OP_LUI = 7'h37 } op_e;
    assign op_out = op_e'(instr[6:0]);
    assign csr_out = cast_pkg::csr_e'(instr[31:20]);

    default clocking cb @(posedge clk); endclocking
    default disable iff (!rstn);

    a_inherit: assert property (req |-> gnt);
    a_override: assert property (@(negedge clk) disable iff (0) !rstn |=> !req);
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "sva_cast_top";
        auto elab = UhdmElaborator::elaborate(trees, opts);
        assert_true(elab.errors.empty(), "expected no elaboration errors");
        auto reloaded = UhdmDatabase::load(elab.database.to_packed_bytes());

        std::vector<int64_t> cast_sizes;
        for (auto* op : reloaded.get_factory(UhdmObjectType::Operation)) {
            if (op->get_field_int("VpiOpType") == UhdmVpi::VpiCastOp) {
                cast_sizes.push_back(op->get_field_int("VpiSize"));
            }
        }
        std::sort(cast_sizes.begin(), cast_sizes.end());
        assert_eq(cast_sizes.size(), size_t{2});
        assert_eq(cast_sizes[0], int64_t{7});
        assert_eq(cast_sizes[1], int64_t{12});

        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        auto asserts = top->get_field_list("Assertions");
        assert_eq(asserts.size(), size_t{2});
        bool checked_inherit = false, checked_override = false;
        for (auto* a : asserts) {
            auto* ps = a->get_field_ref("VpiProperty");
            assert_true(ps != nullptr, "VpiProperty");
            auto* clk_ev = ps->get_field_ref("VpiClockingEvent");
            auto* dis_cond = ps->get_field_ref("VpiDisableCondition");
            assert_true(clk_ev != nullptr && dis_cond != nullptr, "default clocking and disable");
            auto* cond_node = clk_ev->get_field_ref("VpiCondition");
            assert_true(cond_node != nullptr, "VpiCondition");
            int64_t edge_op = cond_node->get_field_int("VpiOpType");
            if (a->name() == "a_inherit") {
                assert_eq(edge_op, int64_t{UhdmVpi::VpiPosedgeOp});
                assert_true(dis_cond->object_type() != UhdmObjectType::Constant, "inherit !rstn");
                checked_inherit = true;
            } else if (a->name() == "a_override") {
                assert_eq(edge_op, int64_t{UhdmVpi::VpiNegedgeOp});
                assert_true(dis_cond->object_type() == UhdmObjectType::Constant, "override 0");
                checked_override = true;
            }
        }
        assert_true(checked_inherit && checked_override, "both assertions checked");
    });

    run_test("uhdm_sva_parameterized_delay_bound_and_disable", []() {
        auto tree = parse_ok(R"SV(
package sva_param_pkg;
    property max_stall_p(valid, ready, max_stall);
        valid |-> ##[0:max_stall] ready;
    endproperty
endpackage

module sva_param_top #(parameter int MAX_S = 4) (
    input logic clk,
    input logic rstn,
    input logic valid,
    input logic ready
);
    import sva_param_pkg::*;
    default clocking cb @(posedge clk); endclocking
    default disable iff (!rstn);
    a_stall: assert property (max_stall_p(valid, ready, MAX_S));
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "sva_param_top";
        auto elab = UhdmElaborator::elaborate(trees, opts);
        assert_true(elab.errors.empty(), "expected no elaboration errors");
        auto reloaded = UhdmDatabase::load(elab.database.to_packed_bytes());

        auto* top = reloaded.designs()[0]->many(UhdmVpi::UhdmtopModules)[0];
        auto asserts = top->get_field_list("Assertions");
        assert_eq(asserts.size(), size_t{1});
        auto* ps = asserts[0]->get_field_ref("VpiProperty");
        assert_true(ps != nullptr, "VpiProperty");
        assert_true(ps->get_field_ref("VpiClockingEvent") != nullptr, "VpiClockingEvent");
        assert_true(ps->get_field_ref("VpiDisableCondition") != nullptr, "VpiDisableCondition");

        bool found_max_s = false;
        for (auto* rng : reloaded.get_factory(UhdmObjectType::Range)) {
            auto* rn = rng->get_field_ref("Right_expr");
            if (rn && rn->object_type() == UhdmObjectType::RefObj && rn->name() == "MAX_S") {
                auto* ag = rn->get_field_ref("Actual_group");
                assert_true(ag != nullptr, "Actual_group");
                assert_eq(static_cast<int>(ag->object_type()), static_cast<int>(UhdmObjectType::Parameter));
                assert_eq_str(ag->get_field_string("VpiName"), "MAX_S");
                auto* pexpr = ag->get_field_ref("Expr");
                assert_true(pexpr != nullptr, "Parameter Expr");
                assert_eq_str(pexpr->get_field_string("VpiValue"), "INT:4");
                found_max_s = true;
            }
        }
        assert_true(found_max_s, "expected Range Right_expr RefObj MAX_S -> Parameter INT:4");
    });

    run_test("uhdm_corpus_400_parity_regressions", [&]() {
        const char* src = R"SV(
typedef struct packed {
    logic select;
    logic [3:0] tag;
} pkt_t;

typedef struct packed {
    bit BUILD_AHB_LITE;
    int VAL;
} cfg_t;

typedef union packed {
    logic [11:0] address;
    logic [11:0] raw;
} csr_u_t;

typedef struct packed {
    pkt_t [3:0] pkts_q;
} csr_probe_t;

typedef struct packed {
    int unsigned w;
} sub_cfg_t;

typedef struct packed {
    int unsigned XLEN;
    sub_cfg_t    sub;
} full_cfg_t;

function automatic full_cfg_t build_cfg(cfg_t u);
    full_cfg_t cfg;
    cfg.XLEN = u.VAL;
    cfg.sub.w = u.BUILD_AHB_LITE ? 16 : 8;
    return cfg;
endfunction

function automatic logic [2:0] f_Enc8to3;
    input logic [7:0] Dec_value;
    logic [2:0] Enc_value;
    Enc_value[0] = Dec_value[1] | Dec_value[3] | Dec_value[5] | Dec_value[7];
    Enc_value[1] = Dec_value[2] | Dec_value[3] | Dec_value[6] | Dec_value[7];
    Enc_value[2] = Dec_value[4] | Dec_value[5] | Dec_value[6] | Dec_value[7];
    return Enc_value[2:0];
endfunction

module child_cfg #(
    parameter cfg_t cfg = '{BUILD_AHB_LITE: 1'b0, VAL: 1}
) (
    output logic ahb_en
);
    assign ahb_en = cfg.BUILD_AHB_LITE;
endmodule

module child_gen (
    output logic [3:0] o
);
    assign o = 4'hA;
endmodule

module parity400_top #(
    parameter int N_ZERO = 0,
    parameter cfg_t USER_CFG = '{BUILD_AHB_LITE: 1'b1, VAL: 64},
    parameter full_cfg_t BUILT_CFG = build_cfg(USER_CFG)
) (
    input  pkt_t [1:0] pkts,
    input  csr_u_t     csr_addr,
    input  csr_probe_t csr_probe,
    input  logic [7:0] dec_in,
    input  logic       sel,
    output logic       sel0_out,
    output logic [3:0] tag1_out,
    output logic [11:0] csr_addr_out,
    output logic [3:0] probe_tag_out,
    output logic [BUILT_CFG.XLEN-1:0] cfg_xlen_out,
    output logic [BUILT_CFG.sub.w-1:0] cfg_sub_out,
    output logic [7:0] mem_out,
    output logic [7:0] mem2_out,
    output logic       ahb_out,
    output logic [2:0] enc_out,
    output logic [3:0] gen_reg_out
);
    logic [1:0][7:0] mem_read[N_ZERO];
    logic [1:0][7:0] mem2[2];
    assign mem_out  = mem_read[sel][0];
    assign mem2_out = mem2[sel][sel];
    assign sel0_out = pkts[0].select;
    assign tag1_out = pkts[1].tag;
    assign csr_addr_out = csr_addr.address;
    assign probe_tag_out = csr_probe.pkts_q[2].tag;
    assign cfg_xlen_out = BUILT_CFG.XLEN;
    assign cfg_sub_out  = BUILT_CFG.sub.w;
    assign enc_out  = f_Enc8to3(dec_in);

    localparam cfg_t PARENT_CFG = '{BUILD_AHB_LITE: 1'b1, VAL: 7};
    child_cfg #(.cfg(PARENT_CFG)) u_child (.ahb_en(ahb_out));

    generate
        wire [3:0] gen_reg_w;
        if (1) begin
            child_gen u_gen (.o(gen_reg_w));
        end
    endgenerate
    logic [3:0][70:0] wb_dout_way_pre;
    always_comb begin
        wb_dout_way_pre[3:0] = '0;
        wb_dout_way_pre[2][70:0] |= 71'h5;
    end
    assign gen_reg_out = gen_reg_w;
endmodule
)SV";
        auto tree = parse_ok(src);
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "parity400_top";
        auto elab = UhdmElaborator::elaborate(trees, opts);
        assert_true(elab.errors.empty(), "expected no elaboration errors");
        auto reloaded = UhdmDatabase::load(elab.database.to_packed_bytes());

        auto* design = reloaded.designs()[0];
        bool found_cu_fn = false;
        for (auto* fn : design->get_field_list("Task_funcs")) {
            if (fn->get_field_string("VpiName") == "f_Enc8to3") found_cu_fn = true;
        }
        assert_true(found_cu_fn, "expected $unit function f_Enc8to3 in Design.Task_funcs");

        bool found_call_bound = false;
        for (auto* fc : reloaded.get_factory(UhdmObjectType::FuncCall)) {
            if (fc->get_field_string("VpiName") == "f_Enc8to3") {
                assert_true(fc->get_field_ref("Function") != nullptr, "expected FuncCall.Function bound");
                found_call_bound = true;
            }
        }
        assert_true(found_call_bound, "expected FuncCall f_Enc8to3");

        bool found_mem_ranges = false;
        for (auto* av : reloaded.get_factory(UhdmObjectType::ArrayVar)) {
            if (av->get_field_string("VpiName") == "mem_read") {
                assert_true(!av->get_field_list("Ranges").empty(), "expected mem_read Ranges");
                found_mem_ranges = true;
            }
        }
        assert_true(found_mem_ranges, "expected ArrayVar mem_read");

        bool found_mem_ps = false;
        for (auto* ps : reloaded.get_factory(UhdmObjectType::PartSelect)) {
            if (auto* ag = ps->get_field_ref("Actual_group")) {
                if (ag->object_type() == UhdmObjectType::BitSelect && ag->get_field_string("VpiName") == "mem_read")
                    found_mem_ps = true;
            }
        }
        assert_true(found_mem_ps, "expected mem_read[sel][0] -> PartSelect(BitSelect(mem_read))");

        bool found_mem2_ips = false;
        for (auto* ips : reloaded.get_factory(UhdmObjectType::IndexedPartSelect)) {
            if (auto* ag = ips->get_field_ref("Actual_group")) {
                if (ag->object_type() == UhdmObjectType::BitSelect && ag->get_field_string("VpiName") == "mem2")
                    found_mem2_ips = true;
            }
        }
        assert_true(found_mem2_ips, "expected mem2[sel][sel] -> IndexedPartSelect(BitSelect(mem2))");

        for (auto* ro : reloaded.get_factory(UhdmObjectType::RefObj)) {
            auto nm = ro->get_field_string("VpiName");
            assert_true(!nm.empty(), "unexpected empty VpiName RefObj");
            assert_true(nm != "select" && nm != "tag", "pkts/pkts_q field access should lower to PartSelect");
        }
        bool has_union_addr_hp = false;
        for (auto* hp : reloaded.get_factory(UhdmObjectType::HierPath)) {
            auto nm = hp->get_field_string("VpiName");
            assert_true(nm != "cfg.BUILD_AHB_LITE", "expected folded cfg.BUILD_AHB_LITE");
            auto elems = hp->get_field_list("Path_elems");
            if (elems.size() == 2 &&
                elems[0]->get_field_string("VpiName") == "csr_addr" &&
                elems[1]->get_field_string("VpiName") == "address" &&
                elems[1]->get_field_ref("Actual_group") != nullptr) {
                has_union_addr_hp = true;
            }
        }
        bool has_probe_elem2_ps = false;
        for (auto* ps : reloaded.get_factory(UhdmObjectType::PartSelect)) {
            auto* lr = ps->get_field_ref("Left_range");
            auto* rr = ps->get_field_ref("Right_range");
            auto lv = lr ? lr->get_field_string("VpiValue") : "";
            auto rv = rr ? rr->get_field_string("VpiValue") : "";
            if (lv == "UINT:14" && rv == "UINT:10") has_probe_elem2_ps = true;
        }
        assert_true(has_probe_elem2_ps, "expected csr_probe.pkts_q[2] to slice [14:10] PartSelect");
        assert_true(has_union_addr_hp, "expected csr_addr.address packed union HierPath with bound TypespecMember");
        auto* top_mod = design->get_field_list("TopModules")[0];
        bool has_gen_net = false;
        for (auto* nn : top_mod->get_field_list("Nets")) {
            if (nn->get_field_string("VpiName") == "gen_reg_w" && nn->get_field_int("VpiSize") == 4)
                has_gen_net = true;
        }
        assert_true(has_gen_net, "expected GenerateRegion net gen_reg_w on top module Nets");
        for (auto* ro : reloaded.get_factory(UhdmObjectType::RefObj)) {
            if (ro->get_field_string("VpiName") == "gen_reg_w")
                assert_true(ro->get_field_ref("Actual_group") != nullptr, "expected gen_reg_w RefObj bound");
        }
        bool cfg_xlen_ok = false, cfg_sub_ok = false;
        for (auto* lv : reloaded.get_factory(UhdmObjectType::LogicVar)) {
            if (lv->get_field_string("VpiName") == "cfg_xlen_out" && lv->get_field_int("VpiSize") == 64) cfg_xlen_ok = true;
            if (lv->get_field_string("VpiName") == "cfg_sub_out" && lv->get_field_int("VpiSize") == 16) cfg_sub_ok = true;
        }
        assert_true(cfg_xlen_ok, "expected BUILT_CFG.XLEN == 64 on cfg_xlen_out");
        assert_true(cfg_sub_ok, "expected BUILT_CFG.sub.w == 16 on cfg_sub_out");
        bool has_wb_scaled_ps = false;
        for (auto* ps : reloaded.get_factory(UhdmObjectType::PartSelect)) {
            if (ps->get_field_string("VpiName") == "wb_dout_way_pre") {
                auto* lr = ps->get_field_ref("Left_range");
                auto* rr = ps->get_field_ref("Right_range");
                if (lr && rr && lr->get_field_string("VpiValue") == "UINT:283" && rr->get_field_string("VpiValue") == "UINT:0")
                    has_wb_scaled_ps = true;
            }
        }
        assert_true(has_wb_scaled_ps, "expected wb_dout_way_pre[3:0] to scale to PartSelect [283:0]");
    });

    run_test("nested_class_identity_survives_roundtrip", [&]() {
        auto tree = parse_ok(R"SV(
class A;
  class Inner; int x; endclass
endclass
class B extends A;
  class Inner extends A::Inner; int y; endclass
endclass
typedef class Later;
class Later; endclass
module top; endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        auto elab = UhdmElaborator::elaborate(trees);
        assert_true(elab.ok(), "nested classes elaborate");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        UhdmNode* base = nullptr;
        UhdmNode* derived = nullptr;
        unsigned later = 0;
        for (auto* cd : graph.get_factory(UhdmObjectType::ClassDefn)) {
            if (cd->name() == "Later") ++later;
            if (cd->name() != "Inner" || !cd->parent) continue;
            if (cd->parent->name() == "A") base = cd;
            if (cd->parent->name() == "B") derived = cd;
        }
        assert_true(later == 1, "reuse a same-scope forward declaration");
        assert_true(base && derived && base != derived, "derived class owns a fresh nested type");
        auto* ext = derived->get_field_ref("Extends");
        auto* ref = ext ? ext->get_field_ref("Class_typespec") : nullptr;
        auto* type = ref ? ref->get_field_ref("Actual_typespec") : nullptr;
        assert_true(type && type->get_field_ref("Class_defn") == base, "nested inheritance preserves base identity");
    });

    run_test("reject_class_inheritance_cycle", [&]() {
        auto tree = parse_ok("class Loop extends Loop; endclass module top; endmodule");
        std::vector<const SyntaxTree*> trees = { &tree };
        auto elab = UhdmElaborator::elaborate(trees);
        assert_true(!elab.ok() && !elab.errors.empty() &&
                    elab.errors.front().find("VFE_INHERITANCE_CYCLE") != std::string::npos,
                    "self-inheritance must terminate with a diagnostic");
    });

    run_test("forward_class_cycle_has_definition_location", [&]() {
        auto tree = parse_ok("typedef class B; class A extends B; endclass\n"
                             "class B extends A; endclass module top; endmodule");
        std::vector<const SyntaxTree*> trees = { &tree };
        auto elab = UhdmElaborator::elaborate(trees);
        assert_true(!elab.ok() && !elab.errors.empty() &&
                    elab.errors.front().find(":2 cyclic base class for B") != std::string::npos,
                    "the forward placeholder must acquire the definition location");
    });

    run_test("reject_lossy_constructor_arguments", [&]() {
        for (const auto* args : {".b(4)", ",4"}) {
            auto tree = parse_ok(std::string("module top; class C; function new(int a=1,int b=2); "
                                              "endfunction endclass C c; initial c=new(") + args + "); endmodule");
            auto elab = UhdmElaborator::elaborate(tree);
            assert_true(!elab.ok() && !elab.errors.empty() &&
                        elab.errors.front().find("VFE_UNSUPPORTED_CTOR_ARGUMENT") != std::string::npos,
                        "do not silently shift a later actual into an earlier slot");
        }
    });

    run_test("base_constructor_slots", [&]() {
        const std::string base = "class B; function new(int a=1,int b=2); endfunction endclass class C extends B";
        for (const auto* form : {"(.b(4));", "(,4);", "; function new(); super.new(.b(4)); endfunction",
                                 "; function new(); super.new(,4); endfunction",
                                 "; function new(); super.new(default); endfunction"}) {
            auto tree = parse_ok(base + form + " endclass module t; C c; endmodule");
            auto result = UhdmElaborator::elaborate(tree);
            assert_true(!result.ok() && !result.errors.empty() &&
                        result.errors.front().find("VFE_UNSUPPORTED_CTOR_ARGUMENT") != std::string::npos,
                        std::string("lost constructor slot in ") + form);
        }
        auto tree = parse_ok(base + "(5,6); endclass module t; C c; endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        bool checked = false;
        for (auto* c : db.get_factory(UhdmObjectType::ClassDefn)) if (c->name() == "C") {
            auto* ext = c->get_field_ref("Extends");
            assert_true(ext && ext->get_field_list("Arguments").size() == 2, "base constructor slots after reload");
            checked = true;
        }
        assert_true(checked && result.ok(), "ordered base constructor");
    });

    run_test("interface_class_edges_roundtrip", [&]() {
        auto tree = parse_ok("module top; interface class I; endclass interface class J; endclass "
                             "interface class K extends I,J; endclass class B; endclass "
                             "class C extends B implements K,J; endclass endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "interface class elaboration");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        unsigned checked = 0;
        for (auto* cd : graph.get_factory(UhdmObjectType::ClassDefn)) {
            if (cd->name() != "K" && cd->name() != "C") continue;
            auto links = cd->get_field_list("Class_typespecs");
            assert_true(links.size() == 3 && links[0]->get_field_ref("Class_defn") == cd,
                        "self and both direct interfaces");
            assert_true(links[1]->get_field_ref("Class_defn")->name() == (cd->name() == "K" ? "I" : "K") &&
                        links[2]->get_field_ref("Class_defn")->name() == "J", "ordered interface identities");
            if (cd->name() == "C") assert_true(cd->get_field_ref("Extends") != nullptr, "keep concrete base");
            ++checked;
        }
        assert_true(checked == 2, "both edges checked");
    });

    run_test("reject_concrete_implements", [&]() {
        auto tree = parse_ok("module top; class B; endclass class C implements B; endclass endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(!elab.ok() && !elab.errors.empty() &&
                    elab.errors.front().find("VFE_INVALID_INTERFACE") != std::string::npos,
                    "implements needs an interface class");
    });

    run_test("packed_map_index_roundtrip", [&]() {
        auto tree = parse_ok("module top; int m[bit signed [64:0]]; initial m[65'h10000000000000001]=7; endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "wide map");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto maps = graph.get_factory(UhdmObjectType::ArrayVar);
        assert_true(maps.size() == 1, "one map");
        auto* ref = maps.front()->get_field_ref("Typespec");
        auto* ts = ref ? ref->get_field_ref("Actual_typespec") : nullptr;
        auto* index = ts ? ts->get_field_ref("Index_typespec") : nullptr;
        auto* key = index ? index->get_field_ref("Actual_typespec") : nullptr;
        assert_true(key && key->get_field_bool("VpiSigned") && key->get_field_list("Ranges").size() == 1,
                    "key retains signed packed dimension");
        auto selects = graph.get_factory(UhdmObjectType::BitSelect);
        auto* value = selects.size() == 1 ? selects.front()->get_field_ref("VpiIndex") : nullptr;
        assert_true(value && value->get_field_int("VpiSize") == 65, "wide literal survives select lowering");
    });

    run_test("integral_foreach_roundtrip", [&]() {
        auto tree = parse_ok("module top; bit [7:0] m[int]; string i; initial foreach(m[i]) $display(i); endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "integer map iteration");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto loops = graph.get_factory(UhdmObjectType::ForStmt);
        assert_true(loops.size() == 1, "one loop");
        auto* loop = loops.front();
        auto* first = loop->get_field_ref("VpiForInitStmt")->get_field_ref("Rhs");
        auto* next = loop->get_field_ref("VpiForIncStmt")->get_field_ref("Rhs");
        assert_true(first && first->name() == "first" && next && next->name() == "next",
                    "iterate actual integer keys");
        auto args = first->get_field_list("Tf_call_args");
        auto* cursor = args.size() == 1 ? args[0]->get_field_ref("Actual_group") : nullptr;
        assert_true(cursor && cursor->parent == loop && cursor->object_type() == UhdmObjectType::IntVar,
                    "use the key type, independent of element type and outer name");
    });

    run_test("string_foreach_roundtrip", [&]() {
        auto tree = parse_ok("module top; int m[string]; int i; initial foreach(m[i]) $display(i); endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "string iteration");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto loops = graph.get_factory(UhdmObjectType::ForStmt);
        assert_true(loops.size() == 1, "one loop");
        auto* loop = loops.front();
        auto* init = loop->get_field_ref("VpiForInitStmt");
        auto* step = loop->get_field_ref("VpiForIncStmt");
        auto* first = init ? init->get_field_ref("Rhs") : nullptr;
        auto* next = step ? step->get_field_ref("Rhs") : nullptr;
        assert_true(first && first->name() == "first" && next && next->name() == "next",
                    "iterate actual keys instead of element bounds");
        auto args = first->get_field_list("Tf_call_args");
        auto* cursor = args.size() == 1 ? args[0]->get_field_ref("Actual_group") : nullptr;
        assert_true(cursor && cursor->parent == loop && cursor->object_type() == UhdmObjectType::StringVar,
                    "cursor must not alias outer int");
    });

    run_test("empty_sequence_declaration", [&]() {
        auto tree = parse_ok("module top; int a[] = '{}; int b[$] = '{}; endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "empty sequence declarations");
        auto arrays = result.database.get_factory(UhdmObjectType::ArrayVar);
        assert_true(arrays.size() == 2, "queue and dynamic array");
        for (auto* array : arrays) {
            auto* init = array->get_field_ref("Expr");
            assert_true(init && init->get_field_int("VpiOpType") == UhdmVpi::VpiAssignmentPatternOp &&
                        init->get_field_list("Operands").empty(), "empty sequence has no fabricated element");
        }
    });

    run_test("sequence_rank", [&]() {
        auto tree = parse_ok("module top; int a[][$][]; int x; int y; initial begin "
                             "x=$unpacked_dimensions(a); y=$dimensions(a); end endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "sequence rank");
        auto assigns = result.database.get_factory(UhdmObjectType::Assignment);
        assert_true(assigns.size() == 2, "both rank queries");
        assert_eq_str(assigns[0]->get_field_ref("Rhs")->get_field_string("VpiValue"), "INT:3");
        assert_eq_str(assigns[1]->get_field_ref("Rhs")->get_field_string("VpiValue"), "INT:4");
    });

    run_test("constraint_braces_progress", [] {
        parse_ok("class C; rand bit a,b; constraint c { {a,b} != 0; if(a) { {b,a} == 2; } else {a,b} != 1; } endclass");
        auto bad = SyntaxTree::from_text("class C; constraint c { , ) ; } endclass");
        assert_true(!bad.diagnostics().empty(), "expected constraint recovery diagnostic");
        auto tree = parse_ok("class C; rand int x; extern constraint k; endclass constraint C::k {x==3;} module t; C c; endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "constraint prototype");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        const auto blocks = db.get_factory(UhdmObjectType::Constraint);
        assert_true(blocks.size() == 1 && blocks.front()->name() == "k", "missing constraint prototype");
    });

    run_test("class_statement_calls", [&]() {
        auto tree = parse_ok(R"SV(
class C;
  int n;
  function void reset(); n = 7; endfunction
  function void run(); reset; endfunction
endclass
module t; C c; initial begin c = new; c.run; end endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "class statement calls");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        bool bare = false, explicit_handle = false;
        for (auto* call : db.get_factory(UhdmObjectType::FuncCall))
            if (call->name() == "reset" && call->get_field_ref("Function") &&
                call->get_field_ref("Function")->name() == "reset") bare = true;
        for (auto* call : db.get_factory(UhdmObjectType::MethodTaskCall))
            if (call->name() == "run" && call->get_field_ref("Prefix")) explicit_handle = true;
        assert_true(bare && explicit_handle, "lost zero argument side effect");
    });

    run_test("random_field_metadata", [&]() {
        auto tree = parse_ok(R"SV(
class Base;
  rand byte x, z;
  randc bit [2:0] y;
  int keep;
  constraint impossible { x == 1; x == 2; }
endclass
class Derived extends Base;
  rand int other;
endclass
module t; Derived obj; endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "random property declarations");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        unsigned checked = 0, blocks = 0;
        for (auto* c : db.get_factory(UhdmObjectType::ClassDefn)) {
            for (auto* v : c->get_field_list("Variables")) {
                const int expected = v->name() == "keep" ? 1 : v->name() == "y" ? 3 : 2;
                assert_true(v->get_field_int("VpiRandType") == expected &&
                            v->get_field_bool("VpiIsRandomized") == (expected != 1), "field qualifier");
                ++checked;
            }
            for (auto* block : c->get_field_list("Constraints")) {
                const auto attrs = block->get_field_list("Attributes");
                assert_true(c->name() == "Base" && block->name() == "impossible" &&
                            block->line_no && block->get_field_bool("VpiIsConstraintEnabled") &&
                            attrs.size() == 1 && attrs.front()->get_field_string("VpiValue").find("x == 2") != std::string::npos,
                            "constraint ownership and source after reload");
                auto terms = block->get_field_list("Constraint_items");
                assert_true(attrs.front()->name() == "vfe.hard_intervals.1" && terms.size() == 2 &&
                            terms[1]->get_field_list("Operands").size() == 2 &&
                            terms[1]->get_field_list("Operands")[1]->get_field_string("VpiValue") == "INT:2",
                            "hard conjunction survives reload");
                ++blocks;
            }
        }
        assert_true(checked == 5 && blocks == 1, "field or constraint missing after reload");
        for (const auto* call : {"c.randomize() with { x == 1; };",
                                 "if (c.randomize() with { x == 1; }) $finish;",
                                 "if (c.randomize(x) with { x == 1; }) $finish;"}) {
            auto test = parse_ok(std::string("class C; rand int x; endclass module t; C c; initial begin ") +
                                 call + " end endmodule");
            auto accepted = UhdmElaborator::elaborate(test);
            assert_true(accepted.ok(), "inline hard comparison");
            auto packed = UhdmDatabase::load(accepted.database.to_packed_bytes());
            auto calls = packed.get_factory(call[0] == 'c' ? UhdmObjectType::MethodTaskCall : UhdmObjectType::MethodFuncCall);
            assert_true(calls.size() == 1 && calls.front()->get_field_ref("Prefix"), "inline object receiver");
            auto* with = calls.front()->get_field_ref("With");
            if (std::string_view(call).find("randomize(x)")!=std::string_view::npos)
                assert_true(calls.front()->get_field_list("Tf_call_args")[0]->name()=="x" &&
                            with && with->get_field_list("Attributes")[0]->name()=="vfe.object.field.1",
                            "an explicit activation list must survive reload");
            assert_true(with && with->object_type() == UhdmObjectType::Constraint && with->line_no &&
                        with->get_field_list("Constraint_items").size() == 1 &&
                        with->get_field_list("Attributes").size() == 1, "packed call-local interval");
        }
        for (const auto* call : {"c.randomize() with { x == 1; soft x != 2; };",
                                 "if (c.randomize() with { soft x == 1; }) $finish;",
                                 "if (c.randomize(x) with { soft x == 1; }) $finish;"}) {
            auto test = parse_ok(std::string("class C; rand int x; endclass module t; C c; initial begin ") +
                                 call + " end endmodule");
            auto rejected = UhdmElaborator::elaborate(test);
            const auto& errors = rejected.database.elaboration_errors();
            assert_true(!errors.empty() && errors.front().find("VFE_UNSUPPORTED_INLINE_CONSTRAINT") != std::string::npos,
                        "inline constraint must not disappear");
        }
    });

    run_test("membership_missing_operand", [] {
        for (auto list : {"{}", "{1,}"}) {
            auto sv = std::string("module t; int x; initial if(x inside ") + list + ") $finish; endmodule";
            auto tree = SyntaxTree::from_text(sv);
            assert_true(tree.diagnostics().has_errors(), "missing membership value");
            assert_eq_str(tree.to_source_string(), sv);
        }
    });

    run_test("symbolic_select_terms", [&]() {
        auto tree = parse_ok(R"SV(
class C;
  rand bit [1:0] idx;
  rand bit [7:0] x[4];
  rand bit [7:0] value;
  constraint c {solve idx before value; value==x[idx]; foreach(x[i]) x[i] inside {[8'd10:8'd50]};}
  constraint bad {solve idx before value; value==x[idx++];}
  int q[$];
  function new; q='{10{3}}; endfunction
endclass
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "symbolic select syntax");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        int repeats = 0;
        for (auto* op : db.get_factory(UhdmObjectType::Operation))
            for (auto* tag : op->get_field_list("Attributes"))
                if (tag->name()=="vfe.pattern.repeat_one") ++repeats;
        assert_true(repeats==1, "retain replicated pattern identity");
        int seen = 0;
        for (auto* b : db.get_factory(UhdmObjectType::Constraint)) {
            auto terms = b->get_field_list("Constraint_items");
            if (b->name()=="bad") {
                assert_true(terms.empty(), "reject side effects and partial order");
                continue;
            }
            assert_true(terms.size()==3, "preserve order, select and range");
            auto* order = terms[0]->get_field_list("Operands").front();
            auto* selection = terms[1]->get_field_list("Operands").front();
            assert_true(order->name()=="vfe.array.before" && selection->name()=="vfe.array.select", "retain roles");
            auto args = selection->get_field_list("Tf_call_args");
            assert_true(args.size()==2 && args[0]->name()=="x" && args[1]->name()=="idx", "retain index");
            ++seen;
        }
        assert_true(seen==1, "one complete selection");
    });

    run_test("occurrence_terms", [&]() {
        auto tree = parse_ok(R"SV(
class C;
  rand byte x[6];
  rand byte y;
  constraint legal {
    x.sum() with (int'(item == y)) == 2;
    foreach (x[j]) x[j] != y -> x.sum() with (int'(item == x[j])) == 1;
  }
  constraint bad {
    x.sum() with (int'(item == y)) == 2;
    foreach (x[j]) x[j] != y -> x.sum() with (int'(item == x[k])) == 1;
  }
endclass
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "occurrence syntax");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        int seen = 0;
        for (auto* b : db.get_factory(UhdmObjectType::Constraint)) {
            auto terms = b->get_field_list("Constraint_items");
            if (b->name()=="bad") {
                assert_true(terms.empty(), "do not discard foreign index");
                continue;
            }
            assert_true(terms.size()==2, "retain count and uniqueness");
            auto* count = terms[0]->get_field_list("Operands").front();
            auto* unique = terms[1]->get_field_list("Operands").front();
            assert_true(count->name()=="vfe.array.count" && unique->name()=="vfe.array.unique_except",
                        "preserve distinct aggregate operations");
            auto args = count->get_field_list("Tf_call_args");
            assert_true(args.size()==2 && args[1]->name()=="y", "retain target field");
            ++seen;
        }
        assert_true(seen==1, "one complete occurrence constraint");
    });

    run_test("coupled_iterator_terms", [&]() {
        auto tree = parse_ok(R"SV(
class C;
  rand int a[4];
  constraint legal {
    foreach(a[j]) a[j] inside {[0:j*2]};
    a.sum() with ((item.index<2) ? item : 0) <= a.sum() with ((item.index>=2) ? item : 0);
    a.sum() with (item) >= -3;
  }
  constraint bad { a.sum() with (item.index) == 1; foreach(a[j]) a[j] inside {[0:k*2]}; }
endclass
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "coupled iterator syntax");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        int seen = 0;
        for (auto* b : db.get_factory(UhdmObjectType::Constraint)) {
            auto terms = b->get_field_list("Constraint_items");
            if (b->name()=="bad") {
                assert_true(terms.empty(), "foreign iterator rejects conjunction");
                continue;
            }
            assert_true(terms.size()==3, "retain all three clauses");
            auto pair = terms[1]->get_field_list("Operands");
            assert_true(pair.size()==2 && pair[1]->name()=="vfe.array.index.sum", "retain rhs fold");
            assert_true(terms[0]->get_field_list("Operands").front()->name()=="vfe.array.each_scaled",
                        "preserve index-dependent range");
            ++seen;
        }
        assert_true(seen==1, "one complete block");
    });

    run_test("index_reduction_terms", [&]() {
        auto tree = parse_ok(R"SV(
class C;
  rand int a[4];
  constraint legal { a.sum() with (item.index * 2 + item) <= 20; }
  constraint bad { a.sum() with (item.index + unknown()) == 0; }
endclass
)SV");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "iterator syntax");
        auto db = UhdmDatabase::load(elab.database.to_packed_bytes());
        int valid = 0;
        for (auto* block : db.get_factory(UhdmObjectType::Constraint)) {
            auto terms = block->get_field_list("Constraint_items");
            if (block->name()=="bad") {
                assert_true(terms.empty(), "reject arbitrary iterator calls");
                continue;
            }
            assert_true(terms.size()==1, "retain indexed fold");
            auto args = terms.front()->get_field_list("Operands");
            assert_true(args.size()==2 && args[0]->name()=="vfe.array.index.sum", "distinct indexed selector");
            auto parts = args[0]->get_field_list("Tf_call_args");
            assert_true(parts.size()==2 && parts[1]->get_field_int("VpiOpType")==UhdmVpi::VpiAddOp,
                        "retain arithmetic after serialization");
            ++valid;
        }
        assert_true(valid==1, "one legal block");
    });

    run_test("array_reduction_terms", [&]() {
        auto tree = parse_ok(R"SV(
class P;
  rand int a[];
  rand bit [7:0] b[3];
  rand int r;
  constraint k { a.sum()==200; r==a.xor(); b.or()!=0; r==a.product(); r==a.and(); }
  constraint opaque { a.size()==4; a.sum() with (item * 2) == 3; }
endclass
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "reduction class");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        int found = 0;
        for (auto* block : db.get_factory(UhdmObjectType::Constraint)) {
            auto terms = block->get_field_list("Constraint_items");
            if (block->name()=="opaque") {
                assert_true(terms.empty(), "no partial reduction solve");
                continue;
            }
            const char* kinds[] = {"sum","xor","or","product","and"};
            assert_true(terms.size()==5, "retain all reduction terms");
            size_t i=0;
            for (auto* op : terms) {
                auto args = op->get_field_list("Operands");
                assert_true(args.size()==2 && args[0]->name()==std::string("vfe.array.")+kinds[i++],
                            "normalized reduction name");
            }
            ++found;
        }
        assert_true(found==1, "one typed block");
        bool fixed=false;
        for (auto* array : db.get_factory(UhdmObjectType::ArrayVar))
            for (auto* tag : array->get_field_list("Attributes"))
                if (array->name()=="b" && tag->name()=="vfe.fixed_sequence.1") fixed=true;
        assert_true(fixed, "one resolved fixed axis");
    });

    run_test("array_constraint_terms", [&]() {
        auto tree = parse_ok(R"SV(
class P;
  rand int n;
  rand int q[$];
  rand byte d[];
  constraint lengths { n inside {[2:6]}; d.size == n; q.size() == n; }
  constraint elements {
    foreach(q[i]) q[i] inside {[10:20]};
    q[0] != q[q.size()-1];
    foreach(d[j]) d[j] inside {8'h00,8'hff};
  }
  constraint indexed { q[1] == q[0] + 1; }
  constraint opaque { q.size()==3; foreach(q[i]) q[i] == n*i; }
endclass
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "class constraints");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        int count = 0;
        for (auto* block : db.get_factory(UhdmObjectType::Constraint)) {
            auto tags = block->get_field_list("Attributes");
            auto terms = block->get_field_list("Constraint_items");
            assert_true(tags.size() == 1, "one tag");
            if (block->name() == "opaque") {
                assert_true(terms.empty() && tags.front()->name()=="vfe.unsolved_constraint", "no partial solve");
                continue;
            }
            assert_true(tags.front()->name()=="vfe.hard_intervals.3", std::string(block->name()));
            auto expected = block->name()=="indexed" ? 1u : 3u;
            assert_true(terms.size()==expected, "all terms");
            auto* selector = terms.back()->get_field_list("Operands").front();
            assert_true(selector->object_type()==UhdmObjectType::SysFuncCall &&
                        selector->name()==(block->name()=="lengths" ? "vfe.array.size" :
                            block->name()=="indexed" ? "vfe.array.at" : "vfe.array.each"), "select kind");
            ++count;
        }
        assert_true(count==3, "all supported blocks preserved");
        auto vars = db.get_factory(UhdmObjectType::ArrayVar);
        assert_true(vars.size()==2, "two sequences");
        for (auto* v : vars) {
            auto tags = v->get_field_list("Attributes");
            assert_true(v->get_field_int("VpiRandType")==2 && v->get_field_bool("VpiAutomatic") &&
                        tags.size()==1 && tags.front()->name()=="vfe.unbounded_sequence.1", "random sequence metadata");
        }
    });

    run_test("implicit_formals", [&]() {
        auto tree=parse_ok("class E; rand bit [7:0] x,y; function int run(bit [7:0] a,bit [7:0] b); return randomize() with { x==a; y==b; }; endfunction endclass module t; E e; endmodule");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"implicit receiver with input formals");
        auto graph=UhdmDatabase::load(result.database.to_packed_bytes());
        auto* call=graph.get_factory(UhdmObjectType::MethodFuncCall)[0];
        auto* block=call->get_field_ref("With");
        assert_true(call->get_field_ref("Prefix")->name()=="this" && block &&
            block->get_field_list("Attributes")[0]->name()=="vfe.hard_intervals.9","implicit receiver");
        auto ops=block->get_field_list("Constraint_items");
        assert_true(ops.size()==2,"both equalities");
        for (size_t i=0;i<ops.size();++i) {
            auto* io=ops[i]->get_field_list("Operands")[1]->get_field_ref("Actual_group");
            assert_true(io && io->object_type()==UhdmObjectType::IoDecl &&
                io->name()==(i ? "b" : "a") && io->get_field_int("VpiSize")==8,"bound formal");
        }
        auto wrong=parse_ok("class E; rand bit [7:0] x,y; function int run(bit [7:0] a,bit [7:0] b); return randomize() with { x==a; y==absent; }; endfunction endclass module t; E e; endmodule");
        assert_true(!UhdmElaborator::elaborate(wrong).ok(),"missing formal must reject the entire block");
    });

    run_test("explicit_field", [&]() {
        auto tree=parse_ok("class E; int x; endclass module t; E e; int x,ok; initial ok=e.randomize(x) with { x>3 && x<22; }; endmodule");
        auto wrong=parse_ok("class E; int x; endclass module t; E e; int x,ok; initial ok=e.randomize(x) with { x>3 && x<8'dx; }; endmodule");
        assert_true(!UhdmElaborator::elaborate(wrong).ok(),"reject malformed bound");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"explicit field");
        auto graph=UhdmDatabase::load(result.database.to_packed_bytes());
        auto* block=graph.get_factory(UhdmObjectType::MethodFuncCall)[0]->get_field_ref("With");
        assert_true(block && block->get_field_list("Attributes")[0]->name()=="vfe.object.field.1","typed comparisons");
        auto ops=block->get_field_list("Constraint_items");
        auto pair=ops[0]->get_field_list("Operands");
        assert_true(ops.size()==2 && pair[0]->name()=="x" && !pair[0]->get_field_ref("Actual_group") &&
            pair[1]->get_field_string("VpiValue")=="INT:3" && pair[1]->get_field_int("VpiSize")==32 &&
            ops[1]->get_field_list("Operands")[0]->name()=="x","explicit target and signed bound");
    });

    run_test("class_bound_specialization", [&]() {
        auto tree=parse_ok("class C #(int N=3); rand int x; constraint cap { x<=N; } endclass "
                           "module t; C#() a; C#(5) b; C#(-2) c; endmodule");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"class parameter binding");
        auto graph=UhdmDatabase::load(result.database.to_packed_bytes());
        std::set<std::string> bounds;
        for (auto* cd:graph.get_factory(UhdmObjectType::ClassDefn)) {
            auto* block=cd->get_field_list("Constraints")[0];
            assert_true(block->get_field_list("Attributes")[0]->name()=="vfe.hard_intervals.4",
                        "bound must be a typed comparison");
            auto* rhs=block->get_field_list("Constraint_items")[0]->get_field_list("Operands")[1];
            assert_true(rhs->get_field_int("VpiSize")==32,"parameter width");
            bounds.emplace(rhs->get_field_string("VpiValue"));
        }
        assert_true(bounds==std::set<std::string>{"INT:3","INT:5","INT:4294967294"},"specialization values");
    });

    run_test("decimal_exclusion", [&]() {
        auto tree=parse_ok("class E; rand int x,y,z; endclass module t; E e; int y,ok; initial ok=e.randomize() with { x!=1000; x==1; }; endmodule");
        auto wrong=parse_ok("class E; rand int x,y,z; endclass module t; E e; int y,ok; initial ok=e.randomize() with { x!=1000; soft x==1; }; endmodule");
        assert_true(!UhdmElaborator::elaborate(wrong).ok(),"reject unsupported conjunct");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"decimal exclusion");
        auto graph=UhdmDatabase::load(result.database.to_packed_bytes());
        auto* block=graph.get_factory(UhdmObjectType::MethodFuncCall)[0]->get_field_ref("With");
        assert_true(block && block->get_field_list("Attributes")[0]->name()=="vfe.hard_intervals.4","typed comparisons");
        auto ops=block->get_field_list("Constraint_items");
        auto pair=ops[0]->get_field_list("Operands");
        assert_true(ops.size()==2 && pair[0]->name()=="x" && !pair[0]->get_field_ref("Actual_group") &&
            pair[1]->get_field_string("VpiValue")=="INT:1000" && pair[1]->get_field_int("VpiSize")==32 &&
            ops[1]->get_field_list("Operands")[0]->name()=="x","receiver operands");
    });

    run_test("field_order", [&]() {
        auto tree=parse_ok("class E; rand int x,y,z; endclass module t; E e; int y,ok; initial ok=e.randomize() with { x<y; y>z; }; endmodule");
        auto wrong=parse_ok("class E; rand int x,y,z; endclass module t; E e; int y,ok; initial ok=e.randomize() with { x<y; y>8'dx; }; endmodule");
        assert_true(!UhdmElaborator::elaborate(wrong).ok(),"reject unknown bound");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"field order");
        auto graph=UhdmDatabase::load(result.database.to_packed_bytes());
        auto* block=graph.get_factory(UhdmObjectType::MethodFuncCall)[0]->get_field_ref("With");
        assert_true(block && block->get_field_list("Attributes")[0]->name()=="vfe.field_order.1","typed comparisons");
        auto ops=block->get_field_list("Constraint_items");
        auto pair=ops[0]->get_field_list("Operands");
        assert_true(ops.size()==2 && pair[0]->name()=="x" && !pair[0]->get_field_ref("Actual_group") &&
            pair[1]->name()=="y" && !pair[1]->get_field_ref("Actual_group") &&
            ops[1]->get_field_list("Operands")[0]->name()=="y","receiver operands");
    });

    run_test("receiver_bounds", [&]() {
        auto tree=parse_ok("class E; rand bit [7:0] x,y; endclass module t; E e; int ok; initial ok=e.randomize() with { this.x>8'd3; y<8'd22; }; endmodule");
        auto wrong=parse_ok("class E; rand bit [7:0] x,y; endclass module t; E e; int ok; initial ok=e.randomize() with { this.x>8'dx; y<8'd22; }; endmodule");
        assert_true(!UhdmElaborator::elaborate(wrong).ok(),"reject unknown bound");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"receiver bounds");
        auto graph=UhdmDatabase::load(result.database.to_packed_bytes());
        auto* block=graph.get_factory(UhdmObjectType::MethodFuncCall)[0]->get_field_ref("With");
        assert_true(block && block->get_field_list("Attributes")[0]->name()=="vfe.hard_intervals.4","typed comparisons");
        auto ops=block->get_field_list("Constraint_items");
        auto pair=ops[0]->get_field_list("Operands");
        assert_true(ops.size()==2 && pair[0]->name()=="x" && !pair[0]->get_field_ref("Actual_group") &&
            pair[1]->get_field_string("VpiValue")=="UINT:3" && pair[1]->get_field_int("VpiSize")==8 &&
            ops[1]->get_field_list("Operands")[0]->name()=="y","receiver and unsigned bound");
    });

    run_test("handle_slot", [&]() {
        auto tree=parse_ok("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b[2]; int i,j,ok; initial ok=b[i].randomize() with { b[i].items[1].x>8'd3; items[1].x<22; }; endmodule");
        auto wrong=parse_ok("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b[2]; int i,j,ok; initial ok=b[i].randomize() with { b[j].items[1].x>8'd3; items[1].x<22; }; endmodule");
        assert_true(!UhdmElaborator::elaborate(wrong).ok(),"reject foreign receiver index");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"selected child");
        auto graph=UhdmDatabase::load(result.database.to_packed_bytes());
        auto* block=graph.get_factory(UhdmObjectType::MethodFuncCall)[0]->get_field_ref("With");
        assert_true(block && block->get_field_list("Attributes")[0]->name()=="vfe.handle_slot.1","foreach contract");
        auto ops=block->get_field_list("Constraint_items");
        auto lhs=ops[0]->get_field_list("Operands")[0]->get_field_list("Path_elems");
        assert_true(ops.size()==2 && lhs.size()==2 && lhs[0]->name()=="items" &&
            lhs[0]->get_field_ref("VpiIndex")->get_field_string("VpiValue")=="INT:1" &&
            lhs[1]->name()=="x" && ops[0]->get_field_list("Operands")[1]->get_field_int("VpiSize")==8,
            "selected path and bound width");
    });

    run_test("handle_foreach", [&]() {
        auto tree=parse_ok("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b; int ok; initial ok=b.randomize() with { foreach (items[i]) { items[i].x>3; items[i].x<22; } }; endmodule");
        auto wrong=parse_ok("class E; rand bit [7:0] x; endclass class B; rand E items[]; endclass module t; B b; int ok; initial ok=b.randomize() with { foreach (items[i]) { items[i].x>3; items[j].x<22; } }; endmodule");
        assert_true(!UhdmElaborator::elaborate(wrong).ok(),"reject foreign iterator");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"member foreach");
        auto graph=UhdmDatabase::load(result.database.to_packed_bytes());
        auto* block=graph.get_factory(UhdmObjectType::MethodFuncCall)[0]->get_field_ref("With");
        assert_true(block && block->get_field_list("Attributes")[0]->name()=="vfe.handle_foreach.1","foreach contract");
        auto* loop=block->get_field_list("Constraint_items")[0];
        assert_true(loop->object_type()==UhdmObjectType::ConstrForeach &&
            loop->get_field_ref("Variable")->name()=="items" && loop->get_field_list("VpiLoopVars")[0]->name()=="i","loop binding");
        auto ops=loop->get_field_list("Constraint_exprs");
        assert_true(ops.size()==2 && ops[0]->get_field_list("Operands")[0]->name()=="x" &&
            ops[1]->get_field_list("Operands")[1]->get_field_string("VpiValue")=="INT:22","projected fields");
    });

    run_test("object_path_inputs", [&]() {
        auto tree=parse_ok("class B; rand int x,sel; int wanted; endclass class A; B b; endclass module t; A a; int wanted,ok; initial begin ok=a.b.randomize() with { a.b.x<3; }; ok=a.b.randomize() with { x==local::wanted; }; ok=a.b.randomize() with { x==wanted; }; ok=a.b.randomize() with { if (a.b.sel==1) a.b.x==local::wanted; }; ok=a.b.randomize() with { if (sel==2) x==wanted; }; ok=a.b.randomize() with { if (wanted==97) x==11; }; end endmodule");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"bind object paths");
        auto other=parse_ok("class B; rand int x; endclass class A; B b; endclass module t; A a,other; int ok; initial ok=a.b.randomize() with { other.b.x<3; }; endmodule");
        assert_true(!UhdmElaborator::elaborate(other).ok(),"different receiver");
        auto g=UhdmDatabase::load(result.database.to_packed_bytes());
        auto calls=g.get_factory(UhdmObjectType::MethodFuncCall);
        assert_true(calls.size()==6,"ordinary and guarded object relations");
        for (size_t i=3;i<6;i++) {
            auto* block=calls[i]->get_field_ref("With");
            assert_true(block && block->get_field_list("Attributes")[0]->name()=="vfe.hard_intervals.8","guard contract");
            auto items=block->get_field_list("Constraint_items");
            assert_true(items.size()==2,"ordered guard and consequent");
            auto guard=items[0]->get_field_list("Operands");
            auto rhs=items[1]->get_field_list("Operands")[1];
            if (i==3) {
                auto path=guard[0]->get_field_list("Path_elems");
                auto root=calls[i]->get_field_ref("Prefix")->get_field_list("Path_elems")[0];
                assert_true(path.size()==3 && path[2]->name()=="sel" && path[0]->get_field_ref("Actual_group") &&
                    path[0]->get_field_ref("Actual_group")==root->get_field_ref("Actual_group"),"guard root");
            } else assert_true(guard[0]->name()==(i==4 ? "sel" : "wanted"),"relative guard");
            assert_true(bool(rhs->get_field_ref("Actual_group"))==(i==3),"guarded local binding");
        }
        for (size_t i=0;i<3;i++) {
            auto* block=calls[i]->get_field_ref("With");
            assert_true(block && block->get_field_list("Attributes")[0]->name()=="vfe.hard_intervals.7","path contract");
            auto operands=block->get_field_list("Constraint_items")[0]->get_field_list("Operands");
            auto prefix=calls[i]->get_field_ref("Prefix")->get_field_list("Path_elems");
            assert_true(prefix.size()==2 && prefix[1]->name()=="b","child receiver");
            if (!i) {
                auto path=operands[0]->get_field_list("Path_elems");
                auto* decl=prefix[0]->get_field_ref("Actual_group");
                assert_true(path.size()==3 && path[2]->name()=="x" && decl &&
                    path[0]->get_field_ref("Actual_group")==decl,"bound root");
            } else assert_true(operands[1]->name()=="wanted" &&
                bool(operands[1]->get_field_ref("Actual_group"))==(i==1),"local and receiver input");
        }
    });

    run_test("guarded_scope_draws", [&]() {
        auto tree=parse_ok("class C; static int n; endclass class B; C q[$]; endclass module t; B b; int i,a,ok; initial ok=std::randomize(a) with { if (b.q[i].n>1) { a inside {[0:(b.q[i].n-1)]}; a!=0; } }; endmodule");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"guarded draw");
        auto graph=UhdmDatabase::load(result.database.to_packed_bytes());
        auto calls=graph.get_factory(UhdmObjectType::MethodFuncCall);
        assert_true(calls.size()==1 && calls.front()->name()=="vfe.std.guarded.1","guarded tag");
        auto* call=calls.front();
        auto args=call->get_field_list("Tf_call_args");
        auto terms=call->get_field_ref("With")->get_field_list("Constraint_items");
        assert_true(call->get_field_ref("Prefix")->name()=="a" && args.size()==1 &&
                    args.front()->get_field_int("VpiOpType")==UhdmVpi::VpiGtOp && terms.size()==2 &&
                    terms[0]->get_field_int("VpiOpType")==UhdmVpi::VpiLogAndOp &&
                    terms[1]->get_field_int("VpiOpType")==UhdmVpi::VpiNeqOp,"retain guard, range and exclusion");
        auto* member=args.front()->get_field_list("Operands")[0];
        auto path=member->get_field_list("Path_elems");
        assert_true(path.size()==2 && path[1]->name()=="n" &&
                    path[0]->object_type()==UhdmObjectType::BitSelect,"indexed receiver");
        auto* idx=path[0]->get_field_ref("VpiIndex");
        auto* base=path[0]->get_field_ref("Actual_group");
        assert_true(idx && idx->name()=="i" && idx->get_field_ref("Actual_group") && base &&
                    base->get_field_list("Path_elems")[1]->name()=="q","retain queue and bound iterator");
    });

    run_test("joint_scope_draws", [&]() {
        auto tree=parse_ok("class C; int n; endclass module t; int a, ok, lim; C c; initial ok=std::randomize(a,c.n) with { 2<a; a<lim; c.n==a+1; }; endmodule");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"joint targets");
        auto graph=UhdmDatabase::load(result.database.to_packed_bytes());
        auto calls=graph.get_factory(UhdmObjectType::MethodFuncCall);
        assert_true(calls.size()==1 && calls.front()->name()=="vfe.std.joint.1","joint tag");
        auto* call=calls.front();
        auto targets=call->get_field_list("Tf_call_args");
        auto terms=call->get_field_ref("With")->get_field_list("Constraint_items");
        assert_true(call->get_field_ref("Prefix")->name()=="a" && targets.size()==1 &&
                    targets.front()->get_field_list("Path_elems")[1]->name()=="n" && terms.size()==3 &&
                    terms[2]->get_field_list("Operands")[1]->get_field_int("VpiOpType")==UhdmVpi::VpiAddOp,
                    "retain target tuple and relational operands");
        for (auto clause:{"std::randomize(a,a) with {a>2;}", "std::randomize(a,b) with {a>1; z==2;}",
                          "std::randomize(a,b) with {soft b>a;}"}) {
            auto t=parse_ok(std::string("module t; int a,b,z; initial z=")+clause+"; endmodule");
            assert_true(!UhdmElaborator::elaborate(t).ok(),clause);
        }
    });

    run_test("selected_dimensions", [&]() {
        auto tree=parse_ok("module t; int cells[4:3][1:3]; int ok; initial ok=std::randomize(cells[4][2]) with {cells[4][2] inside {[7:9]};}; endmodule");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"two indices");
        auto graph=UhdmDatabase::load(result.database.to_packed_bytes());
        auto* call=graph.get_factory(UhdmObjectType::MethodFuncCall).front();
        auto* arr=call->get_field_ref("Prefix")->get_field_ref("Actual_group");
        auto axes=arr->get_field_list("Attributes");
        assert_true(axes.size()==2 && axes[0]->name()=="vfe.fixed_axis.1" &&
                    axes[0]->get_field_string("VpiValue")=="4:3" &&
                    axes[1]->get_field_string("VpiValue")=="1:3" &&
                    call->get_field_list("Tf_call_args").size()==2,"original axes and selector rank");
        auto invalid=parse_ok("module t; const int a[2]='{1,2}; int ok; initial ok=std::randomize(a[1]) with {a[1] inside {[1:2]};}; endmodule");
        assert_true(!UhdmElaborator::elaborate(invalid).ok(),"constant storage");
        auto observer=parse_ok("class Leaf; int d[2]; endclass class Root; Leaf child; endclass module t; Root r; int ok; initial ok=r.randomize(child) with {child.d[1] inside {[2:6]};}; endmodule");
        auto guarded=UhdmElaborator::elaborate(observer);
        assert_true(guarded.ok(),"explicit handle predicate");
        auto check=UhdmDatabase::load(guarded.database.to_packed_bytes());
        auto* guard=check.get_factory(UhdmObjectType::MethodFuncCall).front();
        auto parts=guard->get_field_ref("Prefix")->get_field_list("Path_elems");
        assert_true(guard->name()=="vfe.object.selection.1" && parts.size()==3 &&
                    parts[0]->name()=="r" && parts[1]->name()=="child" && parts[2]->name()=="d" &&
                    guard->get_field_list("Tf_call_args").size()==1,"receiver-relative predicate");
    });

    run_test("selected_scope_draws", [&]() {
        auto tree=parse_ok("class Box; int q[$]; int d[]; endclass module t; Box b; int a[4]; int x,i,ok; initial begin ok=std::randomize(a[i]) with {a[i] inside {[2:6]};}; ok=std::randomize(b.d[1]) with {b.d[1] inside {[4:8]};}; ok=std::randomize(x) with {x inside {b.q};}; end endmodule");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"selection");
        auto db=UhdmDatabase::load(result.database.to_packed_bytes());
        auto calls=db.get_factory(UhdmObjectType::MethodFuncCall);
        assert_true(calls.size()==3,"three calls");
        for (auto* call:calls) {
            auto* p=call->get_field_ref("Prefix");
            assert_true(call->name()=="vfe.std.randomize.2" && p,"selection protocol");
            auto* root=p->object_type()==UhdmObjectType::HierPath ? p->get_field_list("Path_elems").front() : p;
            auto* decl=root->get_field_ref("Actual_group");
            assert_true(decl && decl->name()==root->name(),"bound root");
            auto args=call->get_field_ref("With")->get_field_list("Constraint_items").front()->get_field_list("Operands");
            assert_true(args.size()==2 && args[0]==p,"shared selector");
            assert_true(call->get_field_list("Tf_call_args").size()==(root->name()=="x"?0u:1u),"selection rank");
            if (root->name()=="x") assert_true(args[1]->get_field_list("Path_elems")[1]->name()=="q","member source");
            else assert_true(args[1]->get_field_ref("Right_expr")->get_field_string("VpiValue")==
                             (root->name()=="a"?"INT:6":"INT:8"),"interval bound");
        }
        for (auto term:{"a[2] inside {[2:6]}", "a[i] inside {[8:2]}", "a[i] inside {missing.q}", "soft a[i] inside {[2:6]}"}) {
            auto invalid=parse_ok(std::string("module t; int a[4]; int i,ok; initial ok=std::randomize(a[i]) with {")+term+";}; endmodule");
            assert_true(!UhdmElaborator::elaborate(invalid).ok(),term);
        }
    });

    run_test("scope_randomize_targets", [&]() {
        auto tree=parse_ok("module t; int x,ok; int q[$]; initial begin "
                           "ok=std::randomize(x) with {x inside {q};}; "
                           "std::randomize(q) with {foreach(q[i]) q[i]<32'd50;}; "
                           "if (!(x inside {q})) $stop; end endmodule");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"scope targets");
        auto db=UhdmDatabase::load(result.database.to_packed_bytes());
        auto calls=db.get_factory(UhdmObjectType::MethodFuncCall);
        auto tasks=db.get_factory(UhdmObjectType::MethodTaskCall);
        assert_true(calls.size()==1 && tasks.size()==1,"value and discarded draws");
        auto target=[&](UhdmNode* call) {
            auto* arg=call->get_field_ref("Prefix");
            auto* decl=arg ? arg->get_field_ref("Actual_group") : nullptr;
            assert_true(call->name()=="vfe.std.randomize.1" && decl && arg->line_no==1 &&
                        decl->name()==arg->name(),"bound target survives reload");
            return decl;
        };
        auto* x=target(calls.front());
        auto* q=target(tasks.front());
        auto operands=[&](UhdmNode* call) {
            auto* block=call->get_field_ref("With");
            assert_true(block && block->get_field_list("Constraint_items").size()==1,"one inline predicate");
            return block->get_field_list("Constraint_items").front()->get_field_list("Operands");
        };
        auto scalar=operands(calls.front());
        auto each=operands(tasks.front());
        assert_true(scalar.size()==2 && scalar[0]->get_field_ref("Actual_group")==x &&
                    scalar[1]->get_field_ref("Actual_group")==q && x!=q,"read-only sequence source");
        assert_true(each.size()==2 && each[0]->name()=="vfe.array.each" &&
                    each[0]->get_field_list("Tf_call_args").size()==1 &&
                    each[0]->get_field_list("Tf_call_args")[0]->get_field_ref("Actual_group")==q &&
                    each[1]->get_field_int("VpiSize")==32 && each[1]->get_field_string("VpiValue")=="UINT:50",
                    "typed foreach comparison");
        for (const char* call : {"std::randomize(x,y)", "std::randomize(k)", "std::randomize(w)",
                                 "std::randomize(q[0])", "std::randomize(missing)",
                                 "std::randomize(x) with {x>1; y==2;}",
                                 "std::randomize(q) with {foreach(q[i]) q[j]<3;}"}) {
            auto bad=parse_ok(std::string("module t; int x,y,j; int q[$]; const int k=4; wire w; initial ")+
                              call+"; endmodule");
            assert_true(!UhdmElaborator::elaborate(bad).ok(),std::string("reject scope call ")+call);
        }
    });

    run_test("caller_interval_operands", [&]() {
        auto tree=parse_ok("class C; rand int x; endclass "
                           "class D; function int solve_it(C c, int x); "
                           "return c.randomize() with {x == local::x;}; endfunction endclass "
                           "module t; endmodule");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"capture caller input");
        auto db=UhdmDatabase::load(result.database.to_packed_bytes());
        auto blocks=db.get_factory(UhdmObjectType::Constraint);
        assert_true(blocks.size()==1,"one inline constraint");
        auto terms=blocks[0]->get_field_list("Constraint_items");
        auto attrs=blocks[0]->get_field_list("Attributes");
        assert_true(terms.size()==1 && attrs.size()==1 && attrs[0]->name()=="vfe.hard_intervals.6",
                    "versioned captured input");
        auto args=terms[0]->get_field_list("Operands");
        assert_true(args.size()==2 && args[1]->line_no==1 && args[1]->name()=="x","capture location");
        auto* bound=args[1]->get_field_ref("Actual_group");
        assert_true(bound && bound->object_type()==UhdmObjectType::IoDecl &&
                    bound->parent && bound->parent->name()=="solve_it" &&
                    bound->get_field_int("VpiSize")==32 && !args[0]->get_field_ref("Actual_group"),
                    "packed RHS belongs to caller, LHS resolves on receiver");
        // Fixed arrays in separate prototypes and old-style declarations
        // can carry the scalar element typespec on their IoDecl.
        for (const char* declaration : {
                 "class D; function int apply; input C c; input int x[2]; "
                 "return c.randomize() with {x==local::x;}; endfunction endclass ",
                 "class D; extern function int apply(input C c, input int x[2]); endclass "
                 "function int D::apply(input C c, input int x[2]); "
                 "return c.randomize() with {x==local::x;}; endfunction "}) {
            auto bad=parse_ok(std::string("class C; rand int x; endclass ")+declaration+"module t; endmodule");
            assert_true(!UhdmElaborator::elaborate(bad).ok(),"do not capture an array as its first element");
        }
        for (const char* arg : {"output int x", "ref int x", "int x[2]", "int y",
                                "string x", "longint x", "int x[]"}) {
            auto bad=parse_ok(std::string("class C; rand int x; endclass class D; function int f(C c, ")+
                              arg+"); return c.randomize() with {x == local::x;}; endfunction endclass module t; endmodule");
            assert_true(!UhdmElaborator::elaborate(bad).ok(),std::string("invalid capture ")+arg);
        }
    });

    run_test("enum_interval_operands", [&]() {
        auto tree=parse_ok("typedef enum int { READY=20, DONE=33 } state_e; "
                           "class C; rand state_e r; constraint k {r != DONE;} endclass "
                           "module t; C c; initial c.randomize() with {r == READY;}; endmodule");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"named and inline enum label");
        auto db=UhdmDatabase::load(result.database.to_packed_bytes());
        auto blocks=db.get_factory(UhdmObjectType::Constraint);
        auto labels=db.get_factory(UhdmObjectType::EnumConst);
        assert_true(blocks.size()==2 && labels.size()==2,"both blocks and both labels");
        for (auto* block : blocks) {
            auto tags=block->get_field_list("Attributes");
            auto terms=block->get_field_list("Constraint_items");
            assert_true(tags.size()==1 && tags.front()->name()=="vfe.hard_intervals.5" &&
                        terms.size()==1,"versioned enum block");
            auto args=terms.front()->get_field_list("Operands");
            assert_true(args.size()==2,"selector and RHS");
            auto* rhs=args[1];
            auto* label=rhs->get_field_ref("Actual_group");
            const bool named=block->name()=="k";
            assert_true(rhs->object_type()==UhdmObjectType::RefObj && rhs->line_no==1 &&
                        label==labels[named ? 1 : 0] && label->name()==(named ? "DONE" : "READY") &&
                        rhs->name()==label->name(),"enum identity survives packed reload");
        }
        for (const char* value : {"MISSING","4'hx"}) {
            auto bad=parse_ok(std::string("typedef enum logic [3:0] { BAD=")+value+
                " } E; class C; rand E x; endclass module t; C c; initial c.randomize(); endmodule");
            assert_true(!UhdmElaborator::elaborate(bad).ok(),"no guessed enum ordinal");
        }
        auto partial=parse_ok("typedef enum int { LABEL[0:1024] } E; class C; rand E r; endclass "
                              "module t; C c; initial c.randomize(); endmodule");
        assert_true(!UhdmElaborator::elaborate(partial).ok(),"no truncated random enum domain");
        auto hidden=parse_ok("typedef enum int { READY=20 } E; class C; rand E r; endclass "
                             "module t; C c; int READY; initial c.randomize() with {r==READY;}; endmodule");
        assert_true(!UhdmElaborator::elaborate(hidden).ok(),"do not capture a shadowed enum label");
    });

    run_test("sized_interval_operands", [&]() {
        auto tree=parse_ok("class C; rand bit [7:0] x; constraint k { x <= 8'hf0; } endclass "
                           "module t; C c; initial c.randomize() with { x == 4'shf; }; endmodule");
        auto result=UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"typed hard literals");
        auto db=UhdmDatabase::load(result.database.to_packed_bytes());
        auto blocks=db.get_factory(UhdmObjectType::Constraint);
        assert_true(blocks.size()==2,"declaration and inline block");
        for (auto* block : blocks) {
            auto tags=block->get_field_list("Attributes");
            auto terms=block->get_field_list("Constraint_items");
            assert_true(tags.size()==1 && tags[0]->name()=="vfe.hard_intervals.4" &&
                        terms.size()==1,"versioned typed block");
            auto args=terms[0]->get_field_list("Operands");
            assert_true(args.size()==2,"two comparison operands");
            const bool decl=block->name()=="k";
            assert_true(args[1]->get_field_int("VpiSize")==(decl ? 8 : 4) &&
                        args[1]->get_field_string("VpiValue")== (decl ? "UINT:240" : "INT:15"),
                        "preserve literal width, sign and masked bits");
        }
        for (const auto* bad : {"8'hx1","8'b1z","33'h1"}) {
            auto negative=parse_ok(std::string("class C; rand int x; endclass module t; C c; ")+
                "initial c.randomize() with {x>1; x=="+bad+";}; endmodule");
            assert_true(!UhdmElaborator::elaborate(negative).ok(),"no partially solved block");
        }
    });

    run_test("jagged_foreach_binding", [&]() {
        auto tree = parse_ok("module t; int j=77; int a[][]; initial foreach (a[i,j]) a[i][j]=i+j; endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"jagged foreach");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        auto loops = db.get_factory(UhdmObjectType::ForStmt);
        assert_true(loops.size()==2,"two axes");
        auto* outer = loops[0]->get_field_ref("VpiStmt")==loops[1] ? loops[0] : loops[1];
        auto* inner = outer->get_field_ref("VpiStmt");
        assert_true(inner && inner->object_type()==UhdmObjectType::ForStmt,"nested loop");
        auto vars=outer->get_field_list("Variables");
        auto cols=inner->get_field_list("Variables");
        assert_true(vars.size()==1 && cols.size()==1 && vars[0]->name()=="i" &&
                    cols[0]->name()=="j","local cursors");
        auto operands=inner->get_field_ref("VpiCondition")->get_field_list("Operands");
        assert_true(operands.size()==2 && operands[0]->get_field_ref("Actual_group")==cols[0],
                    "shadow enclosing j");
        auto* row=operands[1]->get_field_ref("Prefix");
        assert_true(row && row->object_type()==UhdmObjectType::BitSelect &&
                    row->get_field_ref("VpiIndex")->get_field_ref("Actual_group")==vars[0],
                    "live length of selected row");
    });

    run_test("procedural_queue_rows", [&]() {
        auto tree = parse_ok("module t; int q[$][$]; initial begin "
                             "q='{'{5},{7,8}}; q[0]={9}; q.push_back('{11}); end endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(),"procedural queue rows");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        auto assignments = db.get_factory(UhdmObjectType::Assignment);
        assert_true(assignments.size()==2,"whole and row assignments");
        bool whole=false, row=false;
        for (auto* a : assignments) {
            auto* rhs = a->get_field_ref("Rhs");
            auto items = rhs->get_field_list("Operands");
            if (items.size()==2)
                whole = items[0]->get_field_list("Operands").size()==1 &&
                        items[1]->get_field_list("Operands").size()==2;
            if (items.size()==1) row = rhs->get_field_int("VpiOpType")==UhdmVpi::VpiConcatOp;
        }
        assert_true(whole && row,"preserve singleton row delimiters");
        auto pushes = db.get_factory(UhdmObjectType::MethodTaskCall);
        assert_true(pushes.size()==1,"one push");
        auto args = pushes[0]->get_field_list("Tf_call_args");
        assert_true(args.size()==1 && args[0]->get_field_list("Operands").size()==1,
                    "one queue argument containing one scalar");
    });

    run_test("queue_outer_domains", [&]() {
        auto tree = parse_ok("module t; int fixed_rows[5:3][$]; int mapped[int][$]; endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "outer domains");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        unsigned count=0;
        for (auto* a : db.get_factory(UhdmObjectType::ArrayVar)) {
            if (a->name()!="fixed_rows" && a->name()!="mapped") continue;
            auto rows=a->get_field_list("Variables");
            assert_true(rows.size()==1 && rows.front()->object_type()==UhdmObjectType::ArrayVar &&
                        rows.front()->get_field_int("VpiArrayType")==UhdmVpi::VpiQueueArray, "inner queue");
            if (a->name()=="fixed_rows")
                assert_true(a->get_field_list("Ranges").size()==1 &&
                            a->get_field_int("VpiArrayType")==UhdmVpi::VpiStaticArray, "one fixed dimension");
            else assert_true(a->get_field_int("VpiArrayType")==UhdmVpi::VpiAssocArray, "map domain");
            ++count;
        }
        assert_true(count==2,"both outer domains");
    });

    run_test("queue_bounds", [&]() {
        auto tree = parse_ok("module t; int flat[$:2]; int nested[$][$:3]; int freeq[$][$]; endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "bounded queue declaration");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        unsigned seen=0;
        for (auto* a : db.get_factory(UhdmObjectType::ArrayVar)) {
            if (a->name()!="flat" && a->name()!="nested" && a->name()!="freeq") continue;
            bool bounded=false;
            for (auto* tag : a->get_field_list("Attributes"))
                bounded |= tag->name()=="vfe.bounded_queue.1";
            assert_true(bounded==(a->name()!="freeq"), "queue bound "+a->name());
            ++seen;
        }
        assert_true(seen==3,"all named queues");
    });

    run_test("expanded_delay_operands", [&]() {
        auto tree = parse_ok(R"SV(
`define PAUSE(n) # n;
module t;
  task run;
    `PAUSE(1)
    # /* delay */ 2.5ns;
  endtask
  initial run();
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "expanded delays");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        unsigned first=0, second=0;
        for (auto* control : db.get_factory(UhdmObjectType::DelayControl)) {
            auto text = control->get_field_string("VpiDelay");
            if (text=="#1") ++first;
            if (text=="#2.5ns") ++second;
            assert_true(control->get_field_ref("Delay") && control->line_no>0, "retain expression and location");
        }
        assert_true(first==1 && second==1, "expanded delay text");
    });

    run_test("distribution_domains", [&]() {
        auto tree = parse_ok(R"SV(
class P;
  rand bit [3:0] a[4];
  rand int x;
  int hi;
  constraint d { foreach (a[i]) { a[i] dist {0 := 3, [1:hi] :/ 1}; } }
  constraint s { x dist {[-9:0]}; }
  constraint wrong { foreach (a[i]) a[j] dist {0}; }
  constraint bound { foreach (a[i]) a[i] dist {[0:i]}; }
  constraint weight { foreach (a[i]) a[i] dist {1 := i}; }
  rand bit mode;
  constraint choose { if(mode) { x dist {0:=1,1:=3}; } else x dist {0:=3,1:=1}; }
  constraint mismatch { if(mode) x dist {0,1}; else x dist {0,2}; }
  constraint missing { if(mode) x dist {0,1}; }
  constraint longer { if(mode) x dist {0}; else x dist {0,1}; }
  constraint shorter { if(mode) x dist {0,1}; else x dist {0}; }
  bit en, live;
  constraint gated { foreach(a[i]) if(en==1'b1) { a[i] dist {1,2}; } }
  constraint chained { foreach(a[i]) en -> (live -> (a[i] dist {1,2})); }
  constraint capture { foreach(a[i]) i -> a[i] dist {1,2}; }
  constraint otherwise { foreach(a[i]) if(en) a[i] dist {1}; else a[i] dist {2}; }
endclass
module t; P p; endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "distribution domains");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        int count=0;
        for (auto* c : db.get_factory(UhdmObjectType::Constraint)) {
            ++count;
            auto tags=c->get_field_list("Attributes");
            auto terms=c->get_field_list("Constraint_items");
            assert_true(tags.size()==1, "one distribution tag");
            if (c->name()=="d" || c->name()=="s") {
                assert_true(tags.front()->name()=="vfe.dist.2" && !terms.empty(), "extended distribution");
                auto args=terms.back()->get_field_list("Tf_call_args");
                assert_true(args.size()==4, "dist item shape");
                if (c->name()=="d")
                    assert_true(terms.size()==2 && terms.back()->name()=="vfe.dist.foreach.range" &&
                                args[0]->name()=="a" && args[2]->name()=="hi", "foreach binding and live bound");
                else assert_true(args[1]->get_field_string("VpiValue")=="INT:-9", "signed lower endpoint");
            } else if (c->name()=="gated" || c->name()=="chained") {
                assert_true(tags.front()->name()=="vfe.dist.4" && terms.size()==2, "guarded "+c->name());
                for (auto* t : terms) {
                    auto args=t->get_field_list("Tf_call_args");
                    assert_true(args.size()==(c->name()=="gated" ? 5 : 6) && args[4]->name()=="en" &&
                                (args.size()==5 || args[5]->name()=="live"), "preserve guard order");
                }
            } else if (c->name()=="choose") {
                assert_true(tags.front()->name()=="vfe.dist.3" && terms.size()==2, "conditional tag");
                auto args=terms.back()->get_field_list("Tf_call_args");
                assert_true(args.size()==6 && args[4]->name()=="mode" &&
                    args[3]->get_field_string("VpiValue")=="INT:3" &&
                    args[5]->get_field_string("VpiValue")=="INT:1", "preserve both masses");
            } else assert_true(terms.empty() && tags.front()->name()=="vfe.unsolved_constraint", "invalid binder or branch");
        }
        assert_true(count==14, "distribution cases");
    });

    run_test("scalar_distribution", [&]() {
        auto tree = parse_ok(R"SV(
class P;
  rand bit [7:0] x;
  int w;
  constraint valid { x dist {8'd0 := w, [8'd1:8'd9] :/ 3, 10}; }
  constraint mixed { x dist {1,2}; x>1; }
  constraint dependent { x dist {1,2 := w+1}; }
  constraint truncation { x dist {2'd7}; }
  constraint soft_dist { soft x dist {1}; }
endclass
module t; P p; endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "dist syntax");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        int count = 0;
        for (auto* c : db.get_factory(UhdmObjectType::Constraint)) {
            ++count;
            auto tags = c->get_field_list("Attributes");
            auto terms = c->get_field_list("Constraint_items");
            assert_true(tags.size()==1, "one version tag");
            if (c->name()!="valid") {
                assert_true(tags.front()->name()=="vfe.unsolved_constraint" && terms.empty(), "opaque entire block");
                continue;
            }
            assert_true(tags.front()->name()=="vfe.dist.1" && terms.size()==3, "typed distribution");
            for (int i=0; i<3; ++i) {
                auto args = terms[i]->get_field_list("Tf_call_args");
                assert_true(terms[i]->name()==(i==1 ? "vfe.dist.range" : "vfe.dist.each") &&
                            terms[i]->line_no==5 && args.size()==4 && args[0]->name()=="x", "source and operator");
                if (!i) assert_true(args[3]->name()=="w", "variable weight");
                if (i==1) assert_true(args[1]->get_field_string("VpiValue")=="INT:1" &&
                    args[2]->get_field_string("VpiValue")=="INT:9" && args[3]->get_field_string("VpiValue")=="INT:3", "range");
                if (i==2) assert_true(args[3]->get_field_string("VpiValue")=="INT:1", "implicit weight");
            }
        }
        assert_true(count==5, "all constraints accounted");
    });

    run_test("hard_membership_ranges", [&]() {
        auto tree = parse_ok(R"SV(
class C;
  rand bit [3:0] x;
  constraint a {x inside {4, [1:5], 4}; x>1;}
  constraint opaque {x inside {3, [1:x]}; x==2;}
endclass
module t;
  C c;
  initial if (c.randomize() with {x inside {1,2};}) $finish;
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "membership block");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        int count = 0;
        for (auto* block : db.get_factory(UhdmObjectType::Constraint)) {
            auto tags = block->get_field_list("Attributes");
            auto terms = block->get_field_list("Constraint_items");
            assert_true(tags.size() == 1, "one version tag");
            if (block->name() == "opaque") {
                assert_true(tags.front()->name() == "vfe.unsolved_constraint" && terms.empty(), "no partial terms");
                continue;
            }
            assert_true(tags.front()->name() == "vfe.hard_intervals.2" && !terms.empty(), "typed membership");
            auto values = terms.front()->get_field_list("Operands");
            assert_true(terms.front()->get_field_int("VpiOpType") == UhdmVpi::VpiInsideOp &&
                        values.size() >= 3 && values.front()->name() == "x", "set shape");
            if (block->name() == "a") {
                auto* range = values[2];
                assert_true(values.size() == 4 && terms.size() == 2 && range->object_type() == UhdmObjectType::Range &&
                            range->get_field_ref("Left_expr") && range->get_field_ref("Right_expr") &&
                            range->get_field_ref("Left_expr")->get_field_string("VpiValue") == "INT:1" &&
                            range->get_field_ref("Right_expr")->get_field_string("VpiValue") == "INT:5",
                            "closed bounds retained through packed transport");
            }
            ++count;
        }
        assert_true(count == 2, "class and inline membership");
    });

    run_test("constant_string_returns", [&]() {
        auto tree = parse_ok(R"SV(module t;
            function automatic string f(int n);
                return $sformatf("'%d'", n);
            endfunction
            function automatic string g();
                g = "x";
                for (int i=0; i<3; i++) g=$sformatf("%s%0d",g,i);
            endfunction
            localparam string F=f(-5), G=g();
            initial $display("%s%s", F, G);
        endmodule)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "string constants");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        bool padded = false, loop = false;
        for (auto* c : db.get_factory(UhdmObjectType::Constant)) {
            auto v = c->get_field_string("VpiValue");
            padded |= v == "STRING:'         -5'";
            loop |= v == "STRING:x012";
        }
        assert_true(padded && loop, "function results after reload");
        auto bad = parse_ok(R"SV(module t; localparam string X=$sformatf("%d"); endmodule)SV");
        assert_true(!UhdmElaborator::elaborate(bad).ok(), "missing argument must not become zero");
    });

    run_test("ordered_case_ranges", [&]() {
        auto tree = parse_ok("module t; int x; initial case(x) inside [5:1], [x:900]: x=1; endcase endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "inside case");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        auto items = db.get_factory(UhdmObjectType::CaseItem);
        assert_true(items.size() == 1, "one action");
        auto es = items[0]->get_field_list("VpiExprs");
        assert_true(es.size() == 2 && es[0]->object_type() == UhdmObjectType::Range &&
                    es[1]->object_type() == UhdmObjectType::Range, "no enumeration");
        assert_true(es[0]->get_field_ref("Left_expr")->get_field_string("VpiValue") == "INT:5" &&
                    es[0]->get_field_ref("Right_expr")->get_field_string("VpiValue") == "INT:1" &&
                    es[1]->get_field_ref("Left_expr")->object_type() == UhdmObjectType::RefObj,
                    "direction and dynamic bounds after reload");
    });

    run_test("weighted_branches", [&]() {
        auto tree = parse_ok("module t; int x; initial randcase 0: ; 2: x=3; endcase endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "weighted case");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        auto cases = db.get_factory(UhdmObjectType::CaseStmt);
        assert_true(cases.size() == 1 && cases[0]->get_field_int("VpiRandType") == 2 &&
                    cases[0]->get_field_list("Case_items").size() == 2, "random case after reload");
        for (auto* item : cases[0]->get_field_list("Case_items"))
            assert_true(item->get_field_list("VpiExprs").size() == 1 && item->get_field_ref("Stmt"),
                        "weight and action after reload");
        auto actions = parse_ok("module t; initial randsequence (a) a : b b; b : { $stop; }; endsequence endmodule");
        auto expanded = UhdmElaborator::elaborate(actions);
        assert_true(expanded.ok(), "finite production must elaborate");
        auto graph = UhdmDatabase::load(expanded.database.to_packed_bytes());
        assert_true(graph.get_factory(UhdmObjectType::SysTaskCall).size() == 2,
                    "each production invocation must preserve its action");
        auto unsupported = parse_ok("module t; initial randsequence (a) a : a; endsequence endmodule");
        auto bad = UhdmElaborator::elaborate(unsupported);
        const auto& errors = bad.database.elaboration_errors();
        assert_true(!errors.empty() && errors.front().find("VFE_UNSUPPORTED_RANDSEQUENCE") != std::string::npos,
                    "recursive production must fail closed");
    });

    run_test("driver_delay_slots", [&]() {
        auto tree = parse_ok("module t; bit d; wire #3 n, m=d; assign #2 n=d; endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "delayed drivers");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        int nets = 0, drivers = 0;
        for (auto* net : db.get_factory(UhdmObjectType::LogicNet))
            for (auto* ctrl : net->get_field_list("Exprs"))
                if (ctrl->get_field_string("VpiDelay") == "#3") ++nets;
        for (auto* ca : db.get_factory(UhdmObjectType::ContAssign))
            if (auto* ctrl = ca->get_field_ref("Delay"))
                if (ctrl->get_field_string("VpiDelay") == "#2") ++drivers;
        assert_true(nets == 2 && drivers == 1, "independent net and driver controls");
        auto array = parse_ok("module t; wire [3:0] #5 n[2]; endmodule");
        auto rejected = UhdmElaborator::elaborate(array);
        const auto& errors = rejected.database.elaboration_errors();
        assert_true(!errors.empty() && errors.front().find("VFE_UNSUPPORTED_NET_DELAY") != std::string::npos,
                    "diagnose unpacked net without writing an invalid Exprs field");
    });

    run_test("dependent_class_defaults", [&]() {
        auto tree = parse_ok(R"SV(
interface Bus #(int unsigned W=16); endinterface
package lib;
 class Reader;
   int data;
   extern virtual task read(output int status,output longint value);
 endclass
 task Reader::read(output int status,output longint value);
   status=3;
   value=data;
 endtask
endpackage
class Item; endclass
class Tag #(type T=int); endclass
class Pool #(type T=int,type U=T);
 static int n;
 static function int inc(); return ++n; endfunction
endclass
class Nested #(type T=int,type V=Tag#(T));
 static int n;
 static function int inc(); return ++n; endfunction
endclass
module t;
 import lib::*;
 initial begin
   Reader r;
   int status, value;
   r=new;
   r.data=81;
   r.read(status,value);
   $display("%0d %0d",status,value);
   $display("%0d",Pool#(Item)::inc());
   $display("%0d",Pool#(Item,Item)::inc());
   $display("%0d",Pool#(Item,int)::inc());
   $display("%0d",Nested#(Item)::inc());
   $display("%0d",Nested#(Item,Tag#(Item))::inc());
   $display("%0d",Pool#(real)::inc());
   $display("%0d",Pool#(real,real)::inc());
   $display("%0d",Pool#(virtual Bus#(8),int)::inc());
   $display("%0d",Pool#(virtual Bus#(),int)::inc());
   $display("%0d",Pool#(virtual Bus#(16),int)::inc());
 end
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "specialized class declarations");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        std::vector<UhdmNode*> calls;
        for (auto* call : db.get_factory(UhdmObjectType::FuncCall)) {
            auto* fn = call->get_field_ref("Function");
            if (fn && fn->name() == "inc") calls.push_back(fn);
        }
        assert_true(calls.size() == 10, "missing bound count calls");
        assert_true(calls[0] == calls[1] && calls[1] != calls[2], "dependent alias default");
        assert_true(calls[3] == calls[4], "nested class default");
        assert_true(calls[5] == calls[6] && calls[5] != calls[0], "real key");
        assert_true(calls[7] != calls[8] && calls[8] == calls[9], "interface width key");
    });

    run_test("procedural_conditions_are_preserved", [&]() {
        auto tree = parse_ok(R"SV(
module t #(parameter IMAGE="");
  initial begin
    if (IMAGE != "") $stop;
    if ("other" == IMAGE) $stop;
    if ((5'b10110 << 2) != 5'b11000) $stop;
    if ((3'sb111 >>> 3) != -1) $stop;
    if ((4'b0010 <-> 4'b1000) != 1) $stop;
    $display("predicate widths verified");
    $finish;
  end
endmodule
)SV");
        auto res = UhdmElaborator::elaborate(tree);
        assert_true(res.ok(), "width-sensitive procedural conditions");
        auto db = UhdmDatabase::load(res.database.to_packed_bytes());
        auto checks = db.get_factory(UhdmObjectType::IfStmt);
        assert_true(checks.size() == 3, "the parameter evaluator must not delete procedural branches");
        for (auto* check : checks)
            assert_true(check->get_field_ref("VpiCondition") && check->get_field_ref("VpiStmt"),
                        "missing predicate or conditional action after reload");
    });

    run_test("interface_dependent_struct_width", [&]() {
        auto tree = parse_ok(R"SV(
interface sample_bus #(parameter W=1)();
  typedef logic [W-1:0] element_t;
endinterface
module t;
  localparam int N=13;
  sample_bus #(N) source();
  typedef source.element_t item_t;
  typedef struct packed { item_t first; item_t last; logic valid; } pair_t;
  pair_t pair;
  localparam int TOTAL=$bits(pair_t);
endmodule
)SV");
        auto res = UhdmElaborator::elaborate(tree);
        assert_true(res.ok(), "dependent consumer");
        auto db = UhdmDatabase::load(res.database.to_packed_bytes());
        bool width = false;
        for (auto* p : db.get_factory(UhdmObjectType::Parameter))
            if (p->name() == "TOTAL" && p->get_field_string("VpiValue") == "INT:27") width = true;
        assert_true(width, "packed consumer must use the specialized member size");
    });

    run_test("interface_actual_type_parameters", [&]() {
        auto tree = parse_ok(R"SV(
interface chan #(parameter W=3)();
  typedef logic [W-1:0] word_t;
endinterface
module sink(chan pins[5:4]);
  localparam type sample_t = pins[4].word_t;
  sample_t payload;
  initial if ($bits(payload)!=11) $fatal;
endmodule
module t;
  chan #(.W(7)) narrow();
  chan #(.W(11)) wide[0:1]();
  localparam type item_t = narrow.word_t;
  item_t item;
  sink consume(wide);
  initial begin
    if ($bits(item)!=7) $fatal;
    #1;
    $display("checked specialized interface aliases");
    $finish;
  end
endmodule
)SV");
        auto res = UhdmElaborator::elaborate(tree);
        assert_true(res.ok(), "resolve parameterized interface member types");
        auto db = UhdmDatabase::load(res.database.to_packed_bytes());
        int seen = 0;
        for (auto* v : db.get_factory(UhdmObjectType::LogicVar)) {
            if (v->name() == "item" && v->get_field_int("VpiSize") == 7) ++seen;
            if (v->name() == "payload" && v->get_field_int("VpiSize") == 11) ++seen;
        }
        assert_true(seen == 2, "actual width must survive formal reindexing and packed reload");
        auto bad = parse_ok("interface i; endinterface module t; i x(); localparam type A=x.unknown; endmodule");
        auto rejected = UhdmElaborator::elaborate(bad);
        const auto& errors = rejected.database.elaboration_errors();
        assert_true(!errors.empty() && errors.front().find("VFE_INTERFACE_TYPE") != std::string::npos,
                    "do not invent a scalar member type");
        auto header = parse_ok("module t #(parameter type T = x.data_t) (); endmodule");
        auto invalid = UhdmElaborator::elaborate(header);
        assert_true(!invalid.database.elaboration_errors().empty(), "unavailable header alias must fail");
    });

    run_test("nested_callback_type_identity", [&]() {
        auto tree = parse_ok(R"SV(
// A specialized callback may use another specialization of its own
// template. The base callback is shared by all variants of a given T.
class Root; endclass
class Derived extends Root; endclass
class Row; endclass
class Family #(type T=Root, type CB=Root);
  static int count;
  static function int step();
    count=count+1;
    return count;
  endfunction
  static function int base_step();
    return Family#(T,Root)::step();
  endfunction
endclass
module t;
  initial begin
    if (Family#(Row,Derived)::base_step()!=1) $stop;
    if (Family#(Row,Root)::step()!=2) $stop;
    if (Family#(Row,Derived)::step()!=1) $stop;
    if (Family#(Root,Root)::step()!=1) $stop;
    if (Family#(Row,Derived)::base_step()!=3) $stop;
    $display("callback identity 5");
    $finish;
  end
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "different bindings of the same template are not a cycle");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        std::vector<UhdmNode*> steps;
        for (auto* call : db.get_factory(UhdmObjectType::FuncCall)) {
            auto* fn = call->get_field_ref("Function");
            if (fn && fn->name() == "step") {
                if (std::find(steps.begin(), steps.end(), fn) == steps.end()) steps.push_back(fn);
            }
        }
        assert_true(steps.size() == 3, "default, base and derived step targets must remain distinct");
    });

    run_test("scalar_class_type_identity", [&]() {
        // A class default must not dictate the actual type of subsequent
        // specializations. Resolve identical scalars through aliases too.
        auto tree = parse_ok(R"SV(
class Base; endclass
typedef bit flag_t;
typedef int counter_t;
class Slot #(type T=Base);
  static int count;
  static function int step(); return ++count; endfunction
endclass
module t;
  initial begin
    $display("%0d", Slot#(bit)::step());
    $display("%0d", Slot#(flag_t)::step());
    $display("%0d", Slot#(logic)::step());
    $display("%0d", Slot#(bit signed)::step());
    $display("%0d", Slot#(bit [0:0])::step());
    $display("%0d", Slot#(int)::step());
    $display("%0d", Slot#(counter_t)::step());
    $display("%0d", Slot#(int unsigned)::step());
  end
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "scalar specialization rejected");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        std::vector<UhdmNode*> methods;
        for (auto* call : db.get_factory(UhdmObjectType::FuncCall)) {
            auto* fn = call->get_field_ref("Function");
            if (fn && fn->name()=="step") methods.push_back(fn);
        }
        const int group[] = {0,0,1,2,3,4,4,5};
        assert_true(methods.size()==8, "missing scalar specialization");
        for (size_t i=0; i<methods.size(); ++i)
            for (size_t j=0; j<i; ++j)
                assert_true((methods[i]==methods[j]) == (group[i]==group[j]), "wrong scalar method identity");
    });

    run_test("packed_class_type_identity", [&]() {
        auto tree = parse_ok(R"SV(
typedef logic signed [7:0] octet_t;
typedef logic signed [7:0] twin_t;
typedef logic signed [0:7] reverse_t;
typedef logic [7:0] unsigned_t;
typedef logic signed [1:0][3:0] matrix_t;
typedef bit signed [7:0] bits_t;
class Slot #(type T=int);
  static int count;
  static function int step(); return ++count; endfunction
endclass
module t;
  initial begin
    $display("%0d", Slot#(octet_t)::step());
    $display("%0d", Slot#(twin_t)::step());
    $display("%0d", Slot#(reverse_t)::step());
    $display("%0d", Slot#(unsigned_t)::step());
    $display("%0d", Slot#(matrix_t)::step());
    $display("%0d", Slot#(bits_t)::step());
  end
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "packed specialization rejected");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        std::vector<UhdmNode*> methods;
        for (auto* call : db.get_factory(UhdmObjectType::FuncCall)) {
            auto* fn = call->get_field_ref("Function");
            if (fn && fn->name()=="step") methods.push_back(fn);
        }
        assert_true(methods.size()==6, "missing packed specialization");
        assert_true(methods[0]==methods[1], "matching typedefs must share a specialization");
        for (size_t i=2; i<methods.size(); ++i)
            for (size_t j=0; j<i; ++j)
                assert_true(methods[i]!=methods[j], "distinct packed type keys merged");
    });

    run_test("class_extern_specialization", [&]() {
        auto tree = parse_ok(R"SV(
class Box #(type T=int unsigned);
 T data;
 extern static function Box#(T) create(T value);
endclass
function Box#(Box::T) Box::create(T value);
 Box#(T) b=new();
 b.data=value;
 return b;
endfunction
module t;
 class Bank #(byte N=0);
   static int count;
   static function int bump(); return ++count; endfunction
 endclass
 initial begin
   Box#(string) a,b;
   Box#(int unsigned) number;
   string payload;
   payload="long-prefix-Atail";
   a=Box#(string)::create("Atail");
   b=Box#(string)::create("Btail");
   number=Box#(int unsigned)::create(73);
   $display("%s %s %0d",a.data,b.data,number.data);
   a=Box#(string)::create(payload);
   $display("%s %s",a.data,b.data);
   $display("%0d",Bank#(-1)::bump());
   $display("%0d",Bank#(255)::bump());
   $display("%0d",Bank#(0)::bump());
 end
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "class type and byte specialization");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        std::vector<UhdmNode*> factories, counters;
        for (auto* call : db.get_factory(UhdmObjectType::FuncCall)) {
            auto* fn = call->get_field_ref("Function");
            if (fn && fn->name() == "create") factories.push_back(fn);
            if (fn && fn->name() == "bump") counters.push_back(fn);
        }
        assert_true(factories.size() == 4 && factories[0] == factories[1] &&
                    factories[0] == factories[3] && factories[0] != factories[2],
                    "specialized extern prototype identity");
        bool string_field = false;
        for (auto* field : factories[0]->parent->many(UhdmVpi::VpiVariables))
            if (field->name() == "data" && field->object_type() == UhdmObjectType::StringVar)
                string_field = true;
        assert_true(string_field, "string specialization retained integer storage");
        assert_true(counters.size() == 3 && counters[0] == counters[1] && counters[0] != counters[2],
                    "normalized byte parameter identity");
    });

    run_test("class_static_identity", [&]() {
        auto tree = parse_ok(R"SV(
class Bank #(parameter N=1);
  static int count;
  static function int inc();
    int fresh = 1;
    static int persistent = 2;
    return ++count;
  endfunction
endclass
module t;
  int a,b,c;
  initial begin
    a=Bank#(1)::inc();
    b=Bank#(2)::inc();
    c=Bank#(.N(2))::inc();
  end
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "static specialization elaboration");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        auto calls = db.get_factory(UhdmObjectType::FuncCall);
        assert_true(calls.size() == 3, "expected three calls");
        auto* one = calls[0]->get_field_ref("Function");
        auto* two = calls[1]->get_field_ref("Function");
        assert_true(one && two && one != two && one->parent != two->parent, "specializations share a declaration");
        assert_true(calls[2]->get_field_ref("Function") == two, "equivalent arguments split storage");
        auto vars = two->get_field_list("Variables");
        assert_true(vars.size() == 2 && vars[0]->get_field_bool("VpiAutomatic") &&
                    !vars[1]->get_field_bool("VpiAutomatic"), "method local lifetime lost");
    });

    run_test("package_self_type_missing", [&]() {
        auto tree = parse_ok("package P; typedef P::missing bad_t; endpackage module t; import P::*; bad_t v; endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(!result.ok() && !result.errors.empty() &&
                    result.errors.front().starts_with("VFE_PACKAGE_TYPE "), "expected missing package type");
    });

    run_test("package_self_type", [&]() {
        auto tree = parse_ok("package P; typedef logic [11:0] word_t; typedef P::word_t alias_t; endpackage module t; P::alias_t a; endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "package alias failed");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        auto vars = db.get_factory(UhdmObjectType::LogicVar);
        assert_true(vars.size() == 1 && vars[0]->name() == "a", "lost alias variable");
        assert_eq(vars[0]->get_field_int("VpiSize"), int64_t{12});
    });

    run_test("partial_stream_errors", [&]() {
        auto tree = parse_ok("module t; bit [64:0] x,y; initial begin y={<<0{x}}; y={<<1{x}}; y={<<3{x+x}}; end endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        const auto& errors = result.database.elaboration_errors();
        assert_true(!result.ok() && errors.size() == 3, "expected three rejected streams");
        for (const auto& msg : errors)
            assert_true(msg.starts_with("VFE_STREAM_SLICE ") && msg.find(":1 ") != std::string::npos,
                        "expected located stream error");
    });

    run_test("partial_stream", [&]() {
        auto tree = parse_ok("module t; bit [3:0] x; bit [0:3] a; bit [7:4] b; bit [3:0] y; initial begin y={<<3{x}}; y={<<3{a}}; y={<<3{b}}; end endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "stream must elaborate");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        auto parts = db.get_factory(UhdmObjectType::PartSelect);
        assert_true(parts.size() == 6, "each stream needs both groups");
        // The short high group follows the three low bits in concat order.
        size_t i = 0;
        for (int bound : {2,0,3,3,1,3,0,0,6,4,7,7}) {
            auto* c = parts[i / 2]->get_field_ref(i % 2 ? "Right_range" : "Left_range");
            assert_true(c != nullptr, "missing stream bound");
            assert_eq_str(c->get_field_string("VpiValue"), "UINT:" + std::to_string(bound));
            ++i;
        }
    });

    run_test("conditional_wait", [&]() {
        auto tree = parse_ok("module t; bit a,b; initial begin wait(a) b=1; wait(b); end endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "wait must elaborate");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        auto waits = db.get_factory(UhdmObjectType::WaitStmt);
        assert_true(waits.size() == 2, "wait disappeared");
        for (auto* w : waits)
            assert_true(w->get_field_ref("VpiCondition") && w->line_no, "lost predicate or source");
        auto* body = waits[0]->get_field_ref("VpiStmt");
        assert_true(body && body->object_type() == UhdmObjectType::Assignment, "lost wait body");
    });

    run_test("fork_join_modes", [&]() {
        auto tree = parse_ok("module t; int x; initial fork x=1; join initial fork x=2; join_none initial fork : f x=3; join_any initial begin wait fork; disable fork; end endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "fork modes must elaborate");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        assert_true(db.get_factory(UhdmObjectType::WaitFork).size() == 1 &&
                    db.get_factory(UhdmObjectType::DisableFork).size() == 1, "lost child control");
        auto plain = db.get_factory(UhdmObjectType::ForkStmt);
        auto named = db.get_factory(UhdmObjectType::NamedFork);
        assert_true(plain.size() == 2 && named.size() == 1, "parallel block identity");
        assert_true(plain[0]->get_field_int("VpiJoinType") == 0 &&
                    plain[1]->get_field_int("VpiJoinType") == 1 &&
                    named[0]->get_field_int("VpiJoinType") == 2, "lost join policy");
    });

    run_test("indexed_update_identity", [&]() {
        auto tree = parse_ok("module t; int a[4]; int i; initial begin a[i]++; --a[i]; a[i] += 3; a[i] = a[i] + 1; end endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "indexed updates must elaborate");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        int shared = 0, distinct = 0;
        for (auto* a : db.get_factory(UhdmObjectType::Assignment)) {
            auto* lhs = a->get_field_ref("Lhs");
            auto args = a->get_field_ref("Rhs")->get_field_list("Operands");
            assert_true(args.size() == 2, "expected binary RHS");
            if (lhs == args[0]) ++shared;
            else ++distinct;
        }
        assert_true(shared == 3 && distinct == 1, "lost indexed update identity");
    });

    run_test("concurrent_action_schema", [&]() {
        auto valid = parse_ok("module t(input bit clk); int n; assume property (@(posedge clk) clk); assert property (@(posedge clk) clk) else n++; endmodule");
        auto result = UhdmElaborator::elaborate(valid);
        assert_true(result.ok(), "plain assume and assert action must elaborate");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        auto asserts = db.get_factory(UhdmObjectType::AssertStmt);
        assert_true(asserts.size() == 1 && asserts[0]->get_field_ref("Else_stmt"),
                    "assert failure action must survive serialization");
        auto bad = parse_ok("module t(input bit clk); int n;\nassume property (@(posedge clk) clk) else n++; endmodule");
        auto rejected = UhdmElaborator::elaborate(bad);
        assert_true(rejected.errors.size() == 1 &&
                    rejected.errors.front().starts_with("VFE_UNSUPPORTED_SVA_ELSE ") &&
                    rejected.errors.front().find(":2 ") != std::string::npos,
                    "assume failure action requires a located diagnostic");
    });

    run_test("nested_interface_specializations", [&]() {
        auto tree = parse_ok(R"(
interface leaf #(parameter int W=1) ();
  localparam int N=2*W;
  typedef logic [N-1:0] word_t;
endinterface
interface bus #(parameter int W=2) ();
  leaf #(W) data();
  leaf #(W+1) check();
  typedef data.word_t alias_t;
endinterface
module sink(input logic valid, bus io);
  typedef io.alias_t payload;
  typedef io.check.word_t checksum;
  localparam int result = 10000*$bits(payload)+100*$bits(checksum)+io.data.N;
endmodule
module top;
  bus #(3) x();
  bus #(7) y();
  sink a(.valid(1'b1),.io(x));
  sink b(1'b1,y);
  typedef x.check.word_t parent_t;
  initial $display("%0d", $bits(parent_t));
endmodule
)");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "interface binding");
        auto graph = UhdmDatabase::load(result.database.to_packed_bytes());
        int seen = 0;
        for (auto* p : graph.get_factory(UhdmObjectType::Parameter)) {
            if (p->name() != "result") continue;
            assert_eq_str(p->get_field_string("VpiValue"), p->parent->name() == "a" ? "INT:60806" : "INT:141614");
            ++seen;
        }
        assert_true(seen == 2, "independent nested interface specializations");
    });

    run_test("named_event_trigger_diagnostic", [&]() {
        for (std::string op : {"->", "->>", "->> #2"}) {
            auto tree = parse_ok("module t; event done; initial @done $stop;\n"
                                 "initial begin " + op + " done; end endmodule");
            auto result = UhdmElaborator::elaborate(tree);
            assert_true(!result.ok() && !result.errors.empty() &&
                        result.errors.front().find("VFE_UNSUPPORTED_EVENT_TRIGGER") != std::string::npos,
                        "event trigger disappeared");
            auto events = result.database.get_factory(UhdmObjectType::EventStmt);
            assert_true(events.size() == 1 && events.front()->line_no == 2 &&
                        events.front()->get_field_bool("VpiBlocking") == (op == "->"),
                        "lost event trigger location or region");
        }
    });

    run_test("virtual_interface_identity", [&]() {
        auto tree = parse_ok(R"SV(
interface Bus; logic value; modport reader(input value); endinterface
interface Param #(parameter N=1); logic [N-1:0] value; endinterface
module top;
  virtual Bus plain;
  virtual Bus.reader restricted;
  virtual Param #(2) specialized;
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "virtual interface declarations");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        bool plain = false, restricted = false, specialized = false;
        for (auto* ts : db.get_factory(UhdmObjectType::InterfaceTypespec)) {
            if (ts->name() == "Bus" && ts->def_name() == "work@Bus") {
                if (ts->get_field_bool("VpiIsModPort")) restricted = true;
                else plain = true;
            }
            if (ts->name() == "Param" && ts->def_name().empty()) specialized = true;
        }
        assert_true(plain && restricted && specialized, "lost virtual interface type or view");
    });

    run_test("class_property_bits", [&]() {
        auto tree = parse_ok(R"SV(
package dims; parameter OFFSET=3; endpackage
class Base;
  int data;
  bit [0:12] tag;
endclass
class Child extends Base;
  logic [70:0] payload;
endclass
module Sink #(parameter P); endmodule
module t;
  Child c;
  Sink #(.P(dims::OFFSET+$bits(c.data))) a();
  Sink #(.P($bits(c.tag))) b();
  Sink #(.P($bits(c.payload))) d();
  initial begin
    $display("widths %0d %0d %0d",a.P,b.P,d.P);
    if (a.P!=35 || b.P!=13 || d.P!=71) $stop;
    $finish;
  end
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "class property widths through null handle");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        std::vector<std::string> widths;
        for (auto* p : db.get_factory(UhdmObjectType::Parameter))
            if (p->name() == "P") widths.emplace_back(p->get_field_string("VpiValue"));
        std::sort(widths.begin(), widths.end());
        assert_true(widths == std::vector<std::string>{"INT:13", "INT:35", "INT:71"},
                    "wrong class property width or lost parameter");
    });

    run_test("class_property_bits_rejected", [&]() {
        // A default parameter width must never stand in for a specialization.
        for (std::string cls : {"class C; int other;", "class C; string x;",
                                "class C #(parameter N=5); bit [N-1:0] x;"}) {
            auto tree = parse_ok(cls + " endclass module Sub #(parameter P); endmodule "
                "module top; C c; Sub #(.P($bits(c.x))) s(); endmodule");
            auto result = UhdmElaborator::elaborate(tree);
            assert_true(!result.ok() && !result.errors.empty() &&
                        result.errors.front().find("VFE_CLASS_BITS") != std::string::npos,
                        "invalid or unsupported property folded");
        }
    });

    run_test("interface_call_targets", [&]() {
        auto tree = parse_ok(R"SV(
interface Bank #(parameter int Bias=0);
  int value;
  task automatic put(input int v); value=v+Bias; endtask
  function automatic int get(); return value; endfunction
  modport client(import put, get);
endinterface
module Access(interface.client port, input int d, output int ack);
  initial begin
    #1;
    port.put(d);
    ack=port.get();
  end
endmodule
module Relay(interface link, input int d, output int reply);
  Access a(.port(link),.d(d),.ack(reply));
endmodule
module t;
  Bank #(2) x(); Bank #(5) y();
  wire [31:0] a,b;
  Relay first(x,10,a); Relay second(y,20,b);
  initial begin
    #2;
    if(a!==12 || b!==25 || x.value!=12 || y.value!=25) $stop;
    $display("readback %0d %0d",a,b);
    $finish;
  end
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "forwarded interface calls");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        // Packing must preserve distinct receiver identities even for two
        // specializations whose method names and signatures coincide.
        auto check = [&](UhdmObjectType kind, const char* field, const char* name) {
            std::vector<std::string> owners;
            for (auto* call : db.get_factory(kind)) {
                if (call->name() != name) continue;
                auto* target = call->get_field_ref(field);
                assert_true(target && target->parent && target->name() == name, "lost interface target");
                owners.emplace_back(target->parent->name());
            }
            std::sort(owners.begin(), owners.end());
            assert_true(owners == std::vector<std::string>{"x", "y"}, "wrong receiver");
        };
        check(UhdmObjectType::TaskCall, "Task", "put");
        check(UhdmObjectType::FuncCall, "Function", "get");
    });

    run_test("interface_call_rejected", [&]() {
        for (std::string stmt : {"p.put(3)", "x=p.put(3)", "p.get(4)", "p.missing()", "p.get(.v(2))"}) {
            // Restrict only the first case. Forwarding through an unrestricted
            // formal must not make put visible again.
            std::string view = stmt == "p.put(3)" ? ".reader" : "";
            auto tree = parse_ok("interface Bus; int v; task put(input int i); v=i; endtask "
                "function int get(); return v; endfunction modport reader(import get); endinterface "
                "module Leaf(interface p); int x; initial " + stmt + "; endmodule "
                "module Relay(interface" + view + " q); Leaf l(q); endmodule "
                "module top; Bus b(); Relay r(b); endmodule");
            auto result = UhdmElaborator::elaborate(tree);
            assert_true(!result.ok() && !result.errors.empty() &&
                        result.errors.front().find("VFE_INTERFACE_CALL") != std::string::npos,
                        "bad interface call accepted: " + stmt);
        }
    });

    run_test("generic_interface_binding", [&]() {
        auto tree = parse_ok(R"SV(
interface One #(parameter W=1); int v; endinterface
interface Two #(parameter W=2); int z; endinterface
module Leaf(input logic en, interface io);
  localparam int actual=io.W;
endmodule
module Relay(interface data); Leaf leaf(1'b1,data); endmodule
module top;
  One #(7) x(); Two #(13) y();
  Relay a(.data(x)); Relay b(y);
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "generic forwarding");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        std::vector<std::string> values;
        for (auto* p : db.get_factory(UhdmObjectType::Parameter))
            if (p->name() == "actual") values.emplace_back(p->get_field_string("VpiValue"));
        assert_true(values == std::vector<std::string>{"INT:7", "INT:13"}, "instance-local parameter binding");
        for (auto* form : {"module use_it(interface.mp p); initial p.v=1; endmodule",
                           "module use_it(interface.mp p); assign p.v=1; endmodule",
                           "module use_it(interface.missing p); endmodule"}) {
            auto bad = parse_ok(std::string("interface Bus; int v; modport mp(input v); endinterface ") +
                                form + " module t; Bus b(); use_it u(b); endmodule");
            auto rejected = UhdmElaborator::elaborate(bad);
            const auto code = std::string_view(form).find("missing") != std::string_view::npos
                ? "VFE_GENERIC_INTERFACE" : "VFE_MODPORT_INPUT_WRITE";
            assert_true(!rejected.ok() && !rejected.errors.empty() &&
                        rejected.errors.front().find(code) != std::string::npos, form);
        }
    });

    run_test("explicit_modport_alias_forwarding", [&]() {
        auto tree = parse_ok(R"SV(
interface Bus #(parameter W=4);
  logic [W-1:0] source, sink;
  modport view(input .read_data(source), output .write_data(sink));
endinterface
module Leaf(Bus.view p);
  assign p.write_data = p.read_data ^ 8'h5a;
endmodule
module Relay(Bus.view link);
  Leaf child(link);
endmodule
module t;
  Bus #(8) b();
  Relay relay(b);
  initial begin
    b.source = 8'ha5;
    #1;
    if (b.sink !== 8'hff) $fatal;
    b.source = 8'h6d;
    #1;
    if (b.sink !== 8'h37) $fatal;
    $display("alias %0h", b.sink);
    $finish;
  end
endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "explicit aliases elaborate");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        std::unordered_map<std::string, std::string> paths;
        for (auto* port : db.get_factory(UhdmObjectType::Port))
            if (auto* high = port->get_field_ref("High_conn"))
                paths[port->name()] = high->get_field_string("VpiFullName");
        assert_true(paths["link.read_data"] == "b.source" && paths["link.write_data"] == "b.sink" &&
                    paths["p.read_data"] == "link.read_data" && paths["p.write_data"] == "link.write_data",
                    "bind backing names only at concrete instance");
        for (const auto& [expr, code] : std::vector<std::pair<std::string, std::string>>{
                 {"x", "VFE_MODPORT_INPUT_WRITE"}, {"x + 1", "VFE_MODPORT_EXPRESSION"},
                 {"absent", "VFE_MODPORT_EXPRESSION"}}) {
            auto bad = parse_ok("interface I; int x; modport m(input .v(" + expr +
                                ")); endinterface module L(I.m a); assign a.v=0; endmodule "
                                "module top; I b(); L child(b); endmodule");
            auto rejected = UhdmElaborator::elaborate(bad);
            assert_true(!rejected.ok() && rejected.errors.front().find(code) != std::string::npos,
                        "reject invalid alias " + expr);
        }
    });

    run_test("explicit_modport_projections", [&]() {
        auto tree = parse_ok(R"SV(
interface Window;
  logic [2:17] raw;
  logic [7:0] d;
  modport tap(input .d(raw[2:9]));
endinterface
module Capture(Window.tap bus); endmodule
module top; Window w(); Capture c(w); endmodule
)SV");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "part select shadows raw name");
        auto db = UhdmDatabase::load(result.database.to_packed_bytes());
        int count = 0;
        for (auto* port : db.get_factory(UhdmObjectType::Port)) {
            if (port->name() != "bus.d") continue;
            ++count;
            auto* high = port->get_field_ref("High_conn");
            assert_true(port->get_field_int("VpiSize") == 8 && high &&
                        high->object_type() == UhdmObjectType::Operation, "unsigned 8-bit input projection");
        }
        assert_true(count == 1, "single public port");
        for (auto form : {"input .d(raw[20:13])", "input .d(raw[9:2])", "output .d(raw[2:9])"}) {
            auto invalid = parse_ok(std::string("interface I; logic [2:17] raw; modport m(") + form +
                                    "); endinterface module L(I.m a); endmodule module t; I b(); L c(b); endmodule");
            auto bad = UhdmElaborator::elaborate(invalid);
            assert_true(!bad.ok() && bad.errors.front().find("VFE_MODPORT_EXPRESSION") != std::string::npos, form);
        }
        auto cross = parse_ok(R"SV(
interface I;
  logic a,b;
  modport first(input .val(a));
  modport second(input .val(b));
endinterface
module Leaf(I.first p); endmodule
module Relay(I.second q); Leaf l(q); endmodule
module top; I x(); Relay r(x); endmodule
)SV");
        auto rejected = UhdmElaborator::elaborate(cross);
        assert_true(!rejected.ok() && rejected.errors.front().find("cannot rebind") != std::string::npos,
                    "do not confuse equal names on different views");
    });

    run_test("forwarded_interface_width_property", [&]() {
        std::mt19937 widths(2238);
        for (unsigned i = 0; i < 20; ++i) {
            const unsigned w = 2 + widths() % 127;
            auto tree = parse_ok("interface bus #(parameter W=1) (); localparam int N=W+1; "
                "typedef logic [N-1:0] word_t; endinterface "
                "module sink(bus port); typedef port.word_t item_t; "
                "localparam int n=$bits(item_t)+port.N; endmodule "
                "module relay(bus io); sink s(io); endmodule "
                "module top; bus #(" + std::to_string(w) + ") actual(); relay r(actual); endmodule");
            auto result = UhdmElaborator::elaborate(tree);
            assert_true(result.ok(), "forwarded interface");
            int seen = 0;
            for (auto* p : result.database.get_factory(UhdmObjectType::Parameter)) {
                if (p->name() != "n") continue;
                assert_eq_str(p->get_field_string("VpiValue"), "INT:" + std::to_string(2 * (w + 1)));
                ++seen;
            }
            assert_true(seen == 1, "missing forwarded parameter");
        }
    });

    run_test("wrong_interface_actual", [&]() {
        auto tree = parse_ok("interface bus; typedef logic [3:0] word_t; endinterface "
                             "interface other; typedef logic [6:0] word_t; endinterface "
                             "module sink(bus io); typedef io.word_t t; endmodule "
                             "module top; other bad(); sink s(bad); endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(!result.ok(), "unrelated interface cannot supply same-named member type");
    });

    run_test("specialized_class_typedefs", [&]() {
        auto tree = parse_ok(R"(
class C #(parameter W=2, localparam type T=logic [W-1:0]);
  typedef struct packed { T a,b; } pair_t;
endclass
module sink #(parameter type T=logic);
  localparam int actual_width=$bits(T);
endmodule
module top;
  typedef C#(5) five;
  typedef five::pair_t pair5;
  sink #(C#(8)::pair_t) a();
  sink #(.T(pair5)) b();
  sink #(.T(C#(.W(3))::pair_t)) c();
endmodule
)");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "class typedef elaboration");
        auto graph = UhdmDatabase::load(result.database.to_packed_bytes());
        int seen = 0;
        for (auto* p : graph.get_factory(UhdmObjectType::Parameter)) {
            if (p->name() != "actual_width") continue;
            auto name = p->parent->name();
            auto value = p->get_field_string("VpiValue");
            assert_eq_str(value, name == "a" ? "INT:16" : name == "b" ? "INT:10" : "INT:6");
            ++seen;
        }
        assert_true(seen == 3, "all parameter overrides must survive serialization");
    });

    run_test("specialized_type_width_property", [&]() {
        // An independently chosen width must survive both type arguments
        // and packing. Include widths beyond a machine word.
        std::mt19937 widths(2238);
        for (unsigned i = 0; i < 24; ++i) {
            const unsigned w = 1 + widths() % 129;
            auto tree = parse_ok("class Box #(parameter type T=logic); "
                "typedef struct packed { T a, b; bit flag; } payload; endclass "
                "module top; typedef logic [" + std::to_string(w - 1) + ":0] word_t; "
                "typedef Box#(word_t)::payload pair_t; localparam int n=$bits(pair_t); endmodule");
            auto result = UhdmElaborator::elaborate(tree);
            assert_true(result.ok(), "type parameter specialization");
            bool seen = false;
            for (auto* p : result.database.get_factory(UhdmObjectType::Parameter)) {
                if (p->name() != "n") continue;
                assert_eq_str(p->get_field_string("VpiValue"), "INT:" + std::to_string(2 * w + 1),
                              "payload width for W=" + std::to_string(w));
                seen = true;
            }
            assert_true(seen, "width parameter must be emitted");
        }
    });

    run_test("specialized_class_bad_arguments", [&]() {
        for (const std::string args : {".BAD(5)", ".W(4),.W(5)", "3,4"}) {
            auto tree = parse_ok("class C #(parameter W=2); typedef logic [W-1:0] word_t; endclass "
                                 "module top; typedef C#(" + args + ")::word_t bad_t; bad_t x; endmodule");
            auto result = UhdmElaborator::elaborate(tree);
            assert_true(!result.ok(), "invalid specialization cannot fall back to one bit");
        }
    });

    run_test("singleton_unpacked_concat", [&]() {
        // Both a single element and a single spliced sequence require
        // an outer concatenation even after packed database transport.
        auto tree = parse_ok("module top; int q[$] = {13}; int d[] = {q}; endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "singleton concatenations");
        auto graph = UhdmDatabase::load(result.database.to_packed_bytes());
        auto arrays = graph.get_factory(UhdmObjectType::ArrayVar);
        assert_true(arrays.size() == 2, "queue and dynamic array");
        for (auto* array : arrays) {
            auto* init = array->get_field_ref("Expr");
            assert_true(init && init->get_field_int("VpiOpType") == UhdmVpi::VpiConcatOp,
                        "retain unpacked concatenation");
            auto items = init->get_field_list("Operands");
            assert_true(items.size() == 1 && items.front()->parent == init, "one owned operand");
        }
    });

    run_test("nested_sequence_roundtrip", [&]() {
        auto tree = parse_ok("module top; int rows[][$] = '{'{}, '{4}, '{5,6}}; "
                             "int fixed_rows[$][2] = '{}; endmodule");
        auto result = UhdmElaborator::elaborate(tree);
        assert_true(result.ok(), "nested declarations");
        auto graph = UhdmDatabase::load(result.database.to_packed_bytes());
        auto arrays = graph.get_factory(UhdmObjectType::ArrayVar);
        assert_true(arrays.size() == 4, "retain two axes per declaration");
        for (auto* array : arrays) {
            auto* init = array->get_field_ref("Expr");
            if (!init) continue;
            auto* inner = array->get_field_list("Variables").front();
            assert_true(inner->object_type() == UhdmObjectType::ArrayVar, "nested array element");
            assert_true(init->get_field_int("VpiOpType") == UhdmVpi::VpiAssignmentPatternOp, "outer pattern");
            auto rows = init->get_field_list("Operands");
            if (array->name() == "rows") {
                assert_true(inner->get_field_int("VpiArrayType") == UhdmVpi::VpiQueueArray, "queue row");
                assert_true(rows.size() == 3, "retain all rows");
                for (size_t i = 0; i < rows.size(); ++i)
                    assert_true(rows[i]->get_field_list("Operands").size() == i, "preserve row length");
            } else {
                assert_true(rows.empty() && inner->get_field_list("Ranges").size() == 1, "empty outer and fixed shape");
            }
        }
    });

    run_test("checked_flattening_roundtrip", [&]() {
        auto tree = parse_ok("module top; int a[2][-1:1]; int j; int dst; "
                             "initial begin dst=a[0][2]; a[1][j]=7; end endmodule");
        ElaborationOptions opts;
        opts.checked_multidim_indices = true;
        auto elab = UhdmElaborator::elaborate(tree, opts);
        assert_true(elab.ok(), "checked index");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto calls = graph.get_factory(UhdmObjectType::FuncCall);
        assert_true(calls.size() == 2, "retain both constant and dynamic coordinates");
        for (auto* call : calls) {
            auto args = call->get_field_list("Tf_call_args");
            assert_true(call->name() == "$vfe$checked_index" && args.size() == 6, "two triples");
            assert_eq_str(args[1]->get_field_string("VpiValue"), "INT:0");
            assert_eq_str(args[2]->get_field_string("VpiValue"), "UINT:2");
            assert_eq_str(args[4]->get_field_string("VpiValue"), "INT:-1");
            assert_eq_str(args[5]->get_field_string("VpiValue"), "UINT:3");
        }
    });

    run_test("indexed_pattern_roundtrip", [&]() {
        auto tree = parse_ok("module top; int d[3:2]; int a,b; initial d='{2:b,3:a}; endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "indexed assignment");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto assigns = graph.get_factory(UhdmObjectType::Assignment);
        assert_true(assigns.size() == 1, "one assignment");
        auto* rhs = assigns.front()->get_field_ref("Rhs");
        assert_true(rhs && rhs->get_field_int("VpiOpType") == UhdmVpi::VpiAssignmentPatternOp,
                    "preserve two elements");
        auto items = rhs->get_field_list("Operands");
        assert_true(items.size() == 2 && items[0]->name() == "a" && items[1]->name() == "b",
                    "declaration order after reload");
    });

    run_test("invalid_indexed_patterns", [&]() {
        for (const char* keys : {"1:4,1:5", "1:4,3:5", "1:4", "i:4,2:5"}) {
            auto tree = parse_ok(std::string("module top; int i; int d[1:2]; initial d='{") +
                                 keys + "}; endmodule");
            auto elab = UhdmElaborator::elaborate(tree);
            bool diagnosed = false;
            for (const auto& msg : elab.database.elaboration_errors())
                if (msg.find("VFE_PATTERN_INDEX") != std::string::npos) diagnosed = true;
            assert_true(diagnosed, keys);
        }
    });

    run_test("static_counter_roundtrip", [&]() {
        auto tree = parse_ok("module top; int result; function automatic int next(); "
                             "static int count=4; int tmp; ++count; tmp=count; return tmp; "
                             "endfunction initial result=next(); endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "static counter");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto fs = graph.get_factory(UhdmObjectType::Function);
        assert_true(fs.size() == 1 && fs.front()->get_field_bool("VpiAutomatic"), "function lifetime");
        auto vars = fs.front()->get_field_list("Variables");
        assert_true(vars.size() == 2, "counter and temporary");
        for (auto* v : vars)
            assert_true(v->get_field_bool("VpiAutomatic") == (v->name() == "tmp"), "local lifetime");
        assert_true(graph.get_factory(UhdmObjectType::FuncCall).size() == 1, "stateful call retained");
    });

    run_test("fixed_result_roundtrip", [&]() {
        auto tree = parse_ok("module top; typedef int row_t[8]; row_t dst; "
                             "function automatic row_t make(); row_t tmp; tmp[1]=7; return tmp; "
                             "endfunction initial dst=make(); endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "fixed result");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto fs = graph.get_factory(UhdmObjectType::Function);
        assert_true(fs.size() == 1, "one function");
        auto* rv = fs.front()->get_field_ref("Return");
        auto* ref = rv ? rv->get_field_ref("Typespec") : nullptr;
        auto* ts = ref ? ref->get_field_ref("Actual_typespec") : nullptr;
        assert_true(ts && ts->object_type() == UhdmObjectType::ArrayTypespec &&
                    ts->get_field_int("VpiArrayType") == UhdmVpi::VpiStaticArray &&
                    ts->get_field_list("Ranges").size() == 1, "fixed return domain");
        auto vars = graph.get_factory(UhdmObjectType::ArrayVar);
        assert_true(vars.size() == 2, "two fixed arrays");
        for (auto* v : vars) assert_true(v->get_field_list("Ranges").size() == 1, "typedef dimension");
    });

    run_test("retain_effectful_calls", [&]() {
        // An unmodeled write or output cannot be removed by folding a scalar return.
        for (const char* effect : {"++y.y;", "y.y--;", "$display(\"called\");"}) {
            auto tree = parse_ok(std::string("module top; typedef struct {int y;} y_t; int dst; "
                                 "function automatic int make(); y_t y; ") + effect +
                                 " return y.y; endfunction initial dst=make(); endmodule");
            auto elab = UhdmElaborator::elaborate(tree);
            assert_true(elab.ok(), "effectful call");
            auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
            auto calls = graph.get_factory(UhdmObjectType::FuncCall);
            assert_true(calls.size() == 1 && calls.front()->name() == "make" &&
                        calls.front()->get_field_ref("Function"), effect);
        }
    });

    run_test("preserve_container_call", [&]() {
        auto tree = parse_ok("module top; typedef int dict_t[int]; dict_t dst; "
                             "function automatic dict_t make(); dict_t tmp; tmp[1]=7; return tmp; endfunction "
                             "initial dst=make(); endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "container call");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto calls = graph.get_factory(UhdmObjectType::FuncCall);
        assert_true(calls.size() == 1 && calls.front()->name() == "make" &&
                    calls.front()->get_field_ref("Function"), "do not fold a map to integer bits");
    });

    run_test("map_function_domain_roundtrip", [&]() {
        auto tree = parse_ok("module top; typedef string dict_t[int]; int wild[*]; "
                             "function automatic dict_t make(); static int keep[$]; dict_t tmp; return tmp; endfunction endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "map function");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto fs = graph.get_factory(UhdmObjectType::Function);
        assert_true(fs.size() == 1, "function retained");
        auto* rv = fs.front()->get_field_ref("Return");
        auto* ref = rv ? rv->get_field_ref("Typespec") : nullptr;
        auto* ts = ref ? ref->get_field_ref("Actual_typespec") : nullptr;
        assert_true(ts && ts->get_field_int("VpiArrayType") == UhdmVpi::VpiAssocArray &&
                    ts->name() == "assoc_int" && ts->get_field_ref("Index_typespec"),
                    "typed associative return survives packed reload");
        auto vars = graph.get_factory(UhdmObjectType::ArrayVar);
        assert_true(vars.size() == 3, "three containers");
        for (auto* v : vars) {
            if (v->name() == "wild") assert_true(v->get_field_string("VpiDecompile") == "wildcard", "wildcard tag");
            else assert_true(v->get_field_bool("VpiAutomatic") == (v->name() == "tmp"), "local lifetime");
        }
    });

    run_test("associative_lifetime_roundtrip", [&]() {
        auto tree = parse_ok("module top; initial begin automatic int tmp[int]; static int kept[int]; "
                             "automatic int seeded[int] = '{default:7}; end endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "block maps");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto maps = graph.get_factory(UhdmObjectType::ArrayVar);
        assert_true(maps.size() == 3, "three block maps");
        for (auto* map : maps)
            assert_true(map->get_field_bool("VpiAutomatic") == (map->name() != "kept"),
                        "explicit lifetime survives independently of initialization");
    });

    run_test("associative_initializer_roundtrip", [&]() {
        auto tree = parse_ok("module top; int d[int] = '{default:45, 7:123}; endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "associative declaration");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto maps = graph.get_factory(UhdmObjectType::ArrayVar);
        assert_true(maps.size() == 1, "one associative declaration");
        auto* init = maps.front()->get_field_ref("Expr");
        assert_true(init && init->get_field_int("VpiOpType") == UhdmVpi::VpiAssignmentPatternOp,
                    "initializer retains pattern");
        const auto& ops = init->get_field_list("Operands");
        assert_true(ops.size() == 3 && ops[2]->object_type() == UhdmObjectType::TaggedPattern &&
                    ops[2]->get_field_ref("Pattern"), "key, value, tagged fallback survive packed reload");
    });

    run_test("associative_default_roundtrip", [&]() {
        auto tree = parse_ok(R"(module top;
            string m[string];
            initial begin
                m = '{"key":"value", default:"fallback"};
                m = '{default:"only"};
                m = '{};
            end
        endmodule)");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "associative patterns");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto tags = graph.get_factory(UhdmObjectType::TaggedPattern);
        assert_true(tags.size() == 2, "explicit defaults must survive packed reload");
        unsigned count = 0;
        for (auto* tag : tags) {
            assert_true(tag->name() == "default", "default name");
            auto* expr = tag->get_field_ref("Pattern");
            assert_true(expr != nullptr, "default expression");
            auto* op = tag->parent;
            assert_true(op && op->object_type() == UhdmObjectType::Operation, "assignment pattern");
            const auto operands = op->get_field_list("Operands");
            const auto value = expr->get_field_string("VpiValue");
            if (value == "STRING:fallback" && operands.size() == 3) count |= 1;
            if (value == "STRING:only" && operands.size() == 1) count |= 2;
        }
        assert_true(count == 3, "preserve pairs and default-only patterns independently");
    });

    run_test("reject_duplicate_associative_default", [&]() {
        auto tree = parse_ok("module top; int m[int]; initial m = '{default:1, default:2}; endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(!elab.ok() && !elab.errors.empty() &&
                    elab.errors.front().find("VFE_DUPLICATE_DEFAULT") != std::string::npos,
                    "do not silently pick one of two defaults");
    });

    run_test("class_index_roundtrip", [&]() {
        auto tree = parse_ok("module top; class Key; endclass int cache[Key]; endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "class key");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto arrays = graph.get_factory(UhdmObjectType::ArrayVar);
        assert_true(arrays.size() == 1, "one map");
        auto* ref = arrays[0]->get_field_ref("Typespec");
        auto* type = ref ? ref->get_field_ref("Actual_typespec") : nullptr;
        auto* index = type ? type->get_field_ref("Index_typespec") : nullptr;
        auto* key = index ? index->get_field_ref("Actual_typespec") : nullptr;
        auto* def = key ? key->get_field_ref("Class_defn") : nullptr;
        assert_true(def && def->name() == "Key", "class key identity survives reload");
    });

    run_test("negative_index_roundtrip", [&]() {
        auto tree = parse_ok("module top; logic [-1:-6] bits; initial bits[-5]=1; endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "negative select");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto selects = graph.get_factory(UhdmObjectType::BitSelect);
        assert_true(selects.size() == 1, "one select");
        auto* index = selects[0]->get_field_ref("VpiIndex");
        assert_true(index && index->get_field_string("VpiValue") == "INT:-5", "negative index must stay signed");
    });

    run_test("formal_defaults_roundtrip", [&]() {
        auto tree = parse_ok("module top; function int f(int a, int b=42, int c=0); return a+b+c; endfunction endmodule");
        auto elab = UhdmElaborator::elaborate(tree);
        assert_true(elab.ok(), "formal elaboration");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        auto ports = graph.get_factory(UhdmObjectType::IoDecl);
        assert_true(ports.size() == 3, "three formals");
        for (auto* io : ports)
            assert_true((io->get_field_ref("Expr") != nullptr) == (io->get_field_string("VpiName") != "a"),
                        "explicit zero differs from absent default");
    });

    run_test("packed_member_sign_survives_select_roundtrip", [&]() {
        auto tree = parse_ok(R"SV(
module top;
  typedef struct packed { logic [3:0] a; logic signed [3:0] b; } pair;
  pair items[2];
  initial $display("%d %d", items[1].a, items[1].b);
endmodule
)SV");
        std::vector<const SyntaxTree*> trees = { &tree };
        auto elab = UhdmElaborator::elaborate(trees);
        assert_true(elab.ok(), "member elaboration");
        auto graph = UhdmDatabase::load(elab.database.to_packed_bytes());
        unsigned signed_count = 0, unsigned_count = 0;
        for (auto* ps : graph.get_factory(UhdmObjectType::PartSelect)) {
            if (!ps->get_field_bool("VpiStructMember")) continue;
            auto* ref = ps->get_field_ref("Typespec");
            auto* type = ref ? ref->get_field_ref("Actual_typespec") : nullptr;
            assert_true(type != nullptr, "member has declared type");
            if (type->get_field_bool("VpiSigned")) ++signed_count;
            else ++unsigned_count;
        }
        assert_true(signed_count == 1 && unsigned_count == 1, "both member signs preserved");
    });

    run_test("uhdm_integration_suite_parity_regressions", [&]() {
        const char* src = R"SV(
package parity_util_pkg;
    parameter logic [3:0] MUBI_TRUE = 4'b1010;
    function automatic int unsigned idx_width(input int unsigned n);
        if (n > 32'd1) begin
            return unsigned'($clog2(n));
        end else begin
            return 32'd1;
        end
    endfunction
endpackage

module parity_imp_sub (
    input  logic a,
    output logic g
);
    assign g = a;
endmodule

module parity_int_top #(
    parameter int unsigned Width = 2,
    localparam int unsigned CntW = parity_util_pkg::idx_width(Width)
) (
    input  logic clk,
    input  logic a,
    input  logic b,
    output logic [CntW-1:0] cnt_o,
    output logic            imp_o,
    output logic            sel_out
);
    wire forward_sel = a & grant_valid;
    assign sel_out = forward_sel;

    parity_imp_sub u_sub (.a(a), .g(grant_valid));

    task empty_statement;
    endtask

    always @(posedge clk) begin
        empty_statement;
    end

    assign cnt_o = '0;
    assign imp_o = (a -> b) && (a <-> b);
endmodule
)SV";
        auto tree = parse_ok(src);
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "parity_int_top";
        opts.param_overrides["Width"] = 16;
        auto elab = UhdmElaborator::elaborate(trees, opts);
        assert_true(elab.errors.empty(), "expected no elaboration errors");
        auto reloaded = UhdmDatabase::load(elab.database.to_packed_bytes());

        bool found_cnt = false;
        for (auto* port : reloaded.get_factory(UhdmObjectType::Port)) {
            if (port->get_field_string("VpiName") == "cnt_o") {
                assert_eq<int64_t>(port->get_field_int("VpiSize"), 4, "expected cnt_o width 4 for Width=16");
                found_cnt = true;
            }
        }
        assert_true(found_cnt, "expected cnt_o port");

        bool has_imply = false, has_iff = false;
        for (auto* op : reloaded.get_factory(UhdmObjectType::Operation)) {
            if (op->get_field_int("VpiOpType") == UhdmVpi::VpiImplyOp) has_imply = true;
            if (op->get_field_int("VpiOpType") == UhdmVpi::VpiIffOp) has_iff = true;
        }
        assert_true(has_imply, "expected VpiImplyOp");
        assert_true(has_iff, "expected VpiIffOp");

        bool found_gv_net = false, found_gv_bound = false;
        for (auto* m : reloaded.get_factory(UhdmObjectType::ModuleInst)) {
            if (m->get_field_string("VpiName") == "parity_int_top") {
                for (auto* n : m->get_field_list("Nets")) {
                    if (n->get_field_string("VpiName") == "grant_valid") found_gv_net = true;
                }
                for (auto* ca : m->get_field_list("Cont_assigns")) {
                    auto* lhs = ca->get_field_ref("Lhs");
                    if (lhs && lhs->get_field_string("VpiName") == "forward_sel") {
                        if (auto* rhs = ca->get_field_ref("Rhs")) {
                            for (auto* op : rhs->get_field_list("Operands")) {
                                if (op->object_type() == UhdmObjectType::RefObj &&
                                    op->get_field_string("VpiName") == "grant_valid" &&
                                    op->get_field_ref("Actual_group") != nullptr) {
                                    found_gv_bound = true;
                                }
                            }
                        }
                    }
                }
            }
        }
        assert_true(found_gv_net, "expected implicit port net grant_valid in Nets");
        assert_true(found_gv_bound, "expected grant_valid RefObj bound in forward_sel");

        for (auto* bg : reloaded.get_factory(UhdmObjectType::Begin)) {
            for (auto* st : bg->get_field_list("Stmts")) {
                assert_true(st->object_type() != UhdmObjectType::RefObj, "task enable must not be RefObj stmt");
            }
        }
        bool has_pkg_param = false;
        for (auto* pkg : reloaded.designs()[0]->get_field_list("AllPackages")) {
            for (auto* prm : pkg->get_field_list("Parameters")) {
                if (prm->get_field_string("VpiName") == "MUBI_TRUE" && prm->get_field_int("VpiSize") == 4)
                    has_pkg_param = true;
            }
        }
        assert_true(has_pkg_param, "expected MUBI_TRUE Parameter (size 4) on Package node");
    });

    run_test("uhdm_packed_union_localparam_regression", [&]() {
        const char* src = R"SV(
module union_lp_test (
    output logic [5:0] out_hi,
    output logic [5:0] out_lo,
    output logic [11:0] out_raw,
    output logic [3:0] out_ashr
);
    typedef struct packed {
        logic [5:0] hi;
        logic [5:0] lo;
    } pair_s;
    typedef union packed {
        pair_s s;
        logic [11:0] raw;
    } u_t;
    function automatic u_t fn_build(input logic [5:0] x, input logic [5:0] y);
        u_t tmp;
        tmp = '0;
        tmp.s.hi = x ^ y;
        tmp.s.lo = x + y;
        return tmp;
    endfunction
    localparam u_t LP_CFG = fn_build(6'd19, 6'd44);
    assign out_hi = LP_CFG.s.hi;
    assign out_lo = LP_CFG.s.lo;
    assign out_raw = LP_CFG.raw;
    assign out_ashr = $unsigned($signed(4'd12) >>> 2);
endmodule
)SV";
        auto tree = parse_ok(src);
        std::vector<const SyntaxTree*> trees = { &tree };
        ElaborationOptions opts;
        opts.top_module = "union_lp_test";
        auto elab = UhdmElaborator::elaborate(trees, opts);
        assert_true(elab.errors.empty(), "expected no elaboration errors");
        auto reloaded = UhdmDatabase::load(elab.database.to_packed_bytes());

        UhdmNode* top = nullptr;
        for (auto* m : reloaded.get_factory(UhdmObjectType::ModuleInst)) {
            if (m->get_field_string("VpiName") == "union_lp_test") { top = m; break; }
        }
        assert_true(top != nullptr, "expected union_lp_test ModuleInst");

        bool found_lp = false;
        for (auto* p : top->get_field_list("Parameters")) {
            if (p->get_field_string("VpiName") == "LP_CFG") {
                assert_eq<int64_t>(p->get_field_int("VpiSize"), 12, "packed union LP_CFG must be 12 bits");
                found_lp = true;
            }
        }
        assert_true(found_lp, "expected LP_CFG Parameter");

        auto lower_str = [](std::string s) {
            for (char& ch : s) ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
            return s;
        };
        int matched = 0;
        for (auto* ca : top->get_field_list("Cont_assigns")) {
            auto* lhs = ca->get_field_ref("Lhs");
            auto* rhs = ca->get_field_ref("Rhs");
            if (!lhs || !rhs) continue;
            std::string nm = lhs->get_field_string("VpiName");
            if (nm == "out_hi" || nm == "out_lo") {
                assert_eq<int64_t>(rhs->get_field_int("VpiSize"), 6, nm);
                assert_eq<std::string>(lower_str(rhs->get_field_string("VpiValue")), "hex:3f", nm);
                ++matched;
            } else if (nm == "out_raw") {
                assert_eq<int64_t>(rhs->get_field_int("VpiSize"), 12, nm);
                assert_eq<std::string>(lower_str(rhs->get_field_string("VpiValue")), "hex:fff", nm);
                ++matched;
            } else if (nm == "out_ashr") {
                assert_eq<int64_t>(rhs->get_field_int("VpiSize"), 4, nm);
                assert_eq<std::string>(lower_str(rhs->get_field_string("VpiValue")), "hex:f", nm);
                ++matched;
            }
        }
        assert_eq<int>(matched, 4, "expected 4 continuous assign checks");
    });

    run_test("uhdm_sv_tests_and_interface_array_regressions", [] {
        auto t_misc = parse_ok(R"SV(
`define PASTE_M(ARG) \
    if (1) begin: size``ARG \
        assign var_``ARG = 1'b1; \
    end
`define DEF_M(x, y) \
    `ifndef x \
        `define x (y) \
    `endif
`DEF_M(BAZ_VAL,
    1 ?
        42 :
        7)

package chk_pkg;
    checker my_chk(a);
    endchecker
endpackage

module req_mod #(parameter int REQ_P);
    logic x;
endmodule

module baz_mod(input q);
endmodule

module n_mod #(parameter int f);
    logic thing;
endmodule

module misc_top;
    import chk_pkg::*;
    my_chk c1(1);

    localparam int j = 42;
    n_mod #(j + 5) n1();
    bind n_mod baz_mod bz(.q(b_imp));

    wire [3:0] aa = 4'd8, bb = 4'd5;
    assign imp_c = |(aa | bb);

    reg toggle = 0;
    wire clk = 0;
    always @(edge clk) toggle = ~toggle;

    logic var_4K;
    `PASTE_M(4K)
    localparam int baz_lp = `BAZ_VAL;
endmodule
)SV");
        std::vector<const SyntaxTree*> ts_misc = { &t_misc };
        auto elab_misc = UhdmElaborator::elaborate(ts_misc, ElaborationOptions{});
        assert_true(elab_misc.errors.empty(), "expected no misc elaboration errors");
        auto db_misc = UhdmDatabase::load(elab_misc.database.to_packed_bytes());

        std::vector<std::string> tops;
        UhdmNode* mtop = nullptr;
        for (auto* m : db_misc.get_factory(UhdmObjectType::ModuleInst)) {
            if (m->get_field_bool("VpiTopModule")) tops.push_back(m->get_field_string("VpiName"));
            if (m->get_field_string("VpiName") == "misc_top") mtop = m;
        }
        assert_eq<size_t>(tops.size(), 1, "expected single top module");
        assert_eq<std::string>(tops[0], "misc_top", "misc_top name");
        assert_true(mtop != nullptr, "expected misc_top");

        bool has_imp_c = false;
        for (auto* net : mtop->get_field_list("Nets")) {
            if (net->get_field_string("VpiName") == "imp_c") has_imp_c = true;
        }
        assert_true(has_imp_c, "expected implicit net imp_c");

        bool checked_baz = false;
        for (auto* p : mtop->get_field_list("Parameters")) {
            if (p->get_field_string("VpiName") == "baz_lp") {
                assert_eq<std::string>(p->get_field_ref("Expr")->get_field_string("VpiValue"), "INT:42", "baz_lp value");
                checked_baz = true;
            }
        }
        assert_true(checked_baz, "expected baz_lp == 42");

        bool has_dual_edge = false;
        for (auto* op : db_misc.get_factory(UhdmObjectType::Operation)) {
            if (op->get_field_int("VpiOpType") == UhdmVpi::VpiEventOrOp &&
                op->get_field_list("Operands").size() == 2) {
                has_dual_edge = true;
            }
        }
        assert_true(has_dual_edge, "expected always @(edge clk) EventOrOp");

        auto t_if = parse_ok(R"SV(
interface intf_t #(parameter int P = 0);
    int val;
    modport mod(input val);
endinterface

module sub_wrap(input logic d);
    intf_t #(3) i1();
endmodule

module dut_hier(intf_t pi);
    localparam int LP_P = pi.P;
endmodule

module dut_na(x, y);
    intf_t x;
    localparam int LP_X = x.P;
    wire int w_y = y.val;
    intf_t.mod y;
endmodule

module sub_arr(intf_t iface [3:2]);
    assign iface[2].val = iface[3].val;
endmodule

interface mp_bus_if;
    logic clk;
    logic [7:0] data;
    modport data_only(output data);
endinterface

module mp_child(mp_bus_if bus);
    assign bus.data = 8'h55;
endmodule

module mp_parent(mp_bus_if.data_only bus);
    mp_child u_c(.bus(bus));
endmodule

module iface_top;
    dut_hier dh(sw.i1);
    sub_wrap sw(.d(1'b0));
    intf_t #(7) i_na();
    dut_na dna(i_na, i_na);
    intf_t arr_i[1:0]();
    sub_arr sa(arr_i);
    mp_bus_if mp_bus();
    mp_parent u_mp(.bus(mp_bus.data_only));
endmodule
)SV");
        std::vector<const SyntaxTree*> ts_if = { &t_if };
        ElaborationOptions opts_if;
        opts_if.top_module = "iface_top";
        auto elab_if = UhdmElaborator::elaborate(ts_if, opts_if);
        assert_true(elab_if.errors.empty(), "expected no iface elaboration errors");
        auto db_if = UhdmDatabase::load(elab_if.database.to_packed_bytes());

        UhdmNode *dh = nullptr, *dna = nullptr, *sa = nullptr, *u_c = nullptr;
        for (auto* m : db_if.get_factory(UhdmObjectType::ModuleInst)) {
            auto nm = m->get_field_string("VpiName");
            if (nm == "dh") dh = m;
            else if (nm == "dna") dna = m;
            else if (nm == "sa") sa = m;
            else if (nm == "u_c") u_c = m;
        }
        assert_true(dh && dna && sa && u_c, "expected dh, dna, sa, u_c");
        auto find_param = [](UhdmNode* mod, std::string_view pname) -> std::string {
            for (auto* p : mod->get_field_list("Parameters"))
                if (p->get_field_string("VpiName") == pname && p->get_field_ref("Expr"))
                    return p->get_field_ref("Expr")->get_field_string("VpiValue");
            return "";
        };
        assert_eq<std::string>(find_param(dh, "LP_P"), "INT:3", "dh LP_P");
        assert_eq<std::string>(find_param(dna, "LP_X"), "INT:7", "dna LP_X");

        std::string p3_high;
        for (auto* p : sa->get_field_list("Ports")) {
            if (p->get_field_string("VpiName") == "iface[3].val" && p->get_field_ref("High_conn"))
                p3_high = p->get_field_ref("High_conn")->get_field_string("VpiFullName");
        }
        assert_eq<std::string>(p3_high, "arr_i[1].val", "sa p3_high");

        std::string uc_data_high;
        bool uc_clk_has_high = false;
        for (auto* p : u_c->get_field_list("Ports")) {
            auto pnm = p->get_field_string("VpiName");
            if (pnm == "bus.data" && p->get_field_ref("High_conn"))
                uc_data_high = p->get_field_ref("High_conn")->get_field_string("VpiFullName");
            else if (pnm == "bus.clk" && p->get_field_ref("High_conn"))
                uc_clk_has_high = true;
        }
        assert_eq<std::string>(uc_data_high, "bus.data", "uc_data_high");
        assert_true(!uc_clk_has_high, "uc_clk should not have High_conn");

        auto t_fz = SyntaxTree::from_text(R"SV(
typedef struct packed { logic [3:0] hi; logic [3:0] lo; } fz_pair_t;
interface fz_if;
    logic [3:0] fwd;
    logic [3:0] rev;
endinterface
module fz_if_sub(fz_if bus [1:0]);
    assign bus[0].rev = bus[0].fwd;
    assign bus[1].rev = ~bus[1].fwd;
endmodule
module fz_leaf #(parameter int LW = 4, parameter int BIAS = 1) (
    input logic [LW-1:0] d_in,
    output logic [LW-1:0] d_out
);
    logic [LW-1:0] acc;
    always_comb begin
        acc = d_in;
        for (int i = 0; i < 2; i++) begin
            acc = acc ^ LW'(i + BIAS);
        end
        d_out = acc;
    end
endmodule
module fz_top(input logic [7:0] a, output logic [7:0] y, output logic [3:0] sy, output logic [3:0] iy);
    fz_pair_t ps_w;
    assign ps_w = a;
    assign sy = {<<{ps_w.hi}};
    for (genvar i = 0; i < 2; i++) begin : g
        fz_leaf #(.LW(4), .BIAS(i + 1)) u_leaf (.d_in(a[i*4 +: 4]), .d_out(y[i*4 +: 4]));
    end
    fz_if arr [1:0] ();
    assign arr[0].fwd = a[3:0];
    assign arr[1].fwd = a[7:4];
    fz_if_sub u_sub(.bus(arr));
    assign iy = arr[0].rev ^ arr[1].rev;
endmodule
)SV");
        std::vector<const SyntaxTree*> ts_fz = { &t_fz };
        ElaborationOptions opts_fz;
        opts_fz.top_module = "fz_top";
        auto elab_fz = UhdmElaborator::elaborate(ts_fz, opts_fz);
        assert_true(elab_fz.errors.empty(), "expected no fz elaboration errors");
        auto db_fz = UhdmDatabase::load(elab_fz.database.to_packed_bytes());

        UhdmNode* fz_top = nullptr;
        for (auto* m : db_fz.get_factory(UhdmObjectType::ModuleInst)) {
            if (m->get_field_string("VpiName") == "fz_top") fz_top = m;
        }
        assert_true(fz_top != nullptr, "expected fz_top");
        bool has_arr_net = false;
        for (auto* n : fz_top->get_field_list("Nets")) {
            if (n->get_field_string("VpiName") == "arr") has_arr_net = true;
        }
        assert_true(!has_arr_net, "expected no implicit net 'arr'");

        UhdmNode* sy_rhs = nullptr;
        for (auto* ca : fz_top->get_field_list("Cont_assigns")) {
            auto* lhs = ca->get_field_ref("Lhs");
            if (lhs && lhs->get_field_string("VpiName") == "sy")
                sy_rhs = ca->get_field_ref("Rhs");
        }
        assert_true(sy_rhs && sy_rhs->object_type() == UhdmObjectType::Operation &&
                    sy_rhs->get_field_list("Operands").size() == 4,
                    "expected streaming {<<{ps_w.hi}} to expand to 4 operands");

        bool has_loop_var_ref = false;
        for (auto* ro : db_fz.get_factory(UhdmObjectType::RefObj)) {
            auto* ag = ro->get_field_ref("Actual_group");
            if (ro->get_field_string("VpiName") == "i" && ag && ag->object_type() == UhdmObjectType::IntVar)
                has_loop_var_ref = true;
        }
        assert_true(has_loop_var_ref, "expected child for-loop var 'i' not folded to outer genvar");
    });

    run_test("uhdm_build_cache_hit_invalidation_and_parallel_hashing", [] {
        namespace fs = std::filesystem;
        assert_eq(UhdmBuildCache::sha256_hex("abc"),
                  std::string("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"));
        assert_eq(UhdmBuildCache::sha256_hex(""),
                  std::string("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"));

        auto dir = fs::temp_directory_path() / ("vfe_cache_cpp_" + std::to_string(VFE_GETPID()));
        fs::remove_all(dir);
        fs::create_directories(dir);
        struct Cleanup {
            fs::path p;
            ~Cleanup() { std::error_code ec; fs::remove_all(p, ec); }
        } cleanup{dir};

        auto top = (dir / "top.sv").string();
        auto defs = (dir / "defs.svh").string();
        auto out_path = (dir / "out.uhdm").string();
        const std::string top_text =
            "`include \"defs.svh\"\nmodule ct(input logic [W-1:0] a, output logic [W-1:0] y);\n  assign y = a; // v1\nendmodule\n";
        auto write = [](const std::string& p, const std::string& s) {
            std::ofstream f(p, std::ios::binary | std::ios::trunc);
            f << s;
        };
        write(top, top_text);
        write(defs, "localparam W = 8;\n");

        auto make_key = [&](const std::string& top_name, std::vector<std::string> defines,
                            std::unordered_map<std::string, int64_t> prm) {
            UhdmCacheKey k;
            k.top_module = top_name;
            k.language_version = LanguageVersion::V1800_2017;
            k.input_files = {top};
            k.include_dirs = {dir.string()};
            k.predefines = std::move(defines);
            k.param_overrides = std::move(prm);
            return k;
        };
        auto key = [&] { return make_key("ct", {}, {}); };

        assert_true(!UhdmBuildCache::try_check_hit(out_path, key()), "cold must miss");

        auto sm = std::make_shared<SourceManager>();
        sm->add_user_directory(dir.string());
        auto tree = SyntaxTree::from_file(top, sm);
        assert_true(tree.has_value());
        auto dep_future = UhdmBuildCache::begin_hash_dependencies(sm->loaded_file_paths());
        std::vector<const SyntaxTree*> trees{&*tree};
        ElaborationOptions eopts;
        eopts.top_module = "ct";
        auto res = UhdmElaborator::elaborate(trees, eopts);
        assert_true(res.ok(), "elaboration failed");
        res.database.save(out_path);
        UhdmBuildCache::save_manifest(out_path, key(), dep_future);

        assert_true(UhdmBuildCache::try_check_hit(out_path, key()), "warm must hit");

        // Same-size edit with preserved mtime must still miss (content hash, not metadata).
        auto top_time = fs::last_write_time(top);
        write(top, top_text.substr(0, top_text.find("v1")) + "v2" + top_text.substr(top_text.find("v1") + 2));
        fs::last_write_time(top, top_time);
        assert_true(!UhdmBuildCache::try_check_hit(out_path, key()), "same-size same-mtime edit must miss");
        write(top, top_text);
        fs::last_write_time(top, top_time);
        assert_true(UhdmBuildCache::try_check_hit(out_path, key()), "restored top must hit");

        // Transitive include edit invalidates.
        write(defs, "localparam W = 9;\n");
        assert_true(!UhdmBuildCache::try_check_hit(out_path, key()), "include edit must miss");
        write(defs, "localparam W = 8;\n");
        assert_true(UhdmBuildCache::try_check_hit(out_path, key()), "restored include must hit");

        // Option changes invalidate.
        assert_true(!UhdmBuildCache::try_check_hit(out_path, make_key("other", {}, {})), "top change must miss");
        assert_true(!UhdmBuildCache::try_check_hit(out_path, make_key("ct", {"FOO=1"}, {})), "define change must miss");
        assert_true(!UhdmBuildCache::try_check_hit(out_path, make_key("ct", {}, {{"W", 4}})), "param change must miss");

        // Corrupt or delete the output.
        std::string bytes;
        {
            std::ifstream in(out_path, std::ios::binary);
            bytes.assign(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>());
        }
        std::string bad = bytes;
        bad[bad.size() / 2] = static_cast<char>(bad[bad.size() / 2] ^ 0xFF);
        write(out_path, bad);
        assert_true(!UhdmBuildCache::try_check_hit(out_path, key()), "corrupt output must miss");
        write(out_path, bytes);
        assert_true(UhdmBuildCache::try_check_hit(out_path, key()), "restored output must hit");
        fs::remove(out_path);
        assert_true(!UhdmBuildCache::try_check_hit(out_path, key()), "deleted output must miss");
    });

    run_test("uhdm_sva_throughout_intersect_within_first_match_and_accept_reject", [] {
        const char* src = R"(
module sva_ops_dut(
    input logic clk, rst, err, req, busy, ack, a, b, c, d
);
    ap_throughout: assert property (@(posedge clk) req |-> (busy throughout (##2 ack)));
    ap_intersect:  assert property (@(posedge clk) (a ##1 b) intersect (c ##1 d));
    ap_within:     assert property (@(posedge clk) (a ##1 b) within (c ##[1:3] d));
    ap_firstmatch: assert property (@(posedge clk) first_match(a ##[1:2] b) |-> c);
    ap_accept:     assert property (@(posedge clk) accept_on(rst) (req |=> ack));
    ap_reject:     assert property (@(posedge clk) reject_on(err) (req |=> ack));
    ap_saccept:    assert property (@(posedge clk) sync_accept_on(rst) (req |=> ack));
    ap_sreject:    assert property (@(posedge clk) sync_reject_on(err) (req |=> ack));
endmodule
)";
        auto tree = SyntaxTree::from_text(src);
        assert_true(tree.diagnostics().empty(), "expected no parse diagnostics");
        std::vector<const SyntaxTree*> trees{&tree};
        ElaborationOptions eopts;
        eopts.top_module = "sva_ops_dut";
        auto res = UhdmElaborator::elaborate(trees, eopts);
        assert_true(res.ok(), "elaboration failed");

        const int32_t expected_ops[] = {
            UhdmVpi::VpiThroughoutOp,
            UhdmVpi::VpiWithinOp,
            UhdmVpi::VpiIntersectOp,
            UhdmVpi::VpiFirstMatchOp,
            UhdmVpi::VpiAcceptOnOp,
            UhdmVpi::VpiRejectOnOp,
            UhdmVpi::VpiSyncAcceptOnOp,
            UhdmVpi::VpiSyncRejectOnOp,
        };
        auto check_db = [&](const UhdmDatabase& db, const char* phase) {
            for (int32_t code : expected_ops) {
                bool found = false;
                for (const auto* n : db.get_factory(UhdmObjectType::Operation)) {
                    if (n->get_int(UhdmVpi::VpiOpType) == code) {
                        found = true;
                        break;
                    }
                }
                assert_true(found, std::string("missing SVA VpiOpType=") + std::to_string(code) + " in " + phase);
            }
        };
        check_db(res.database, "elaborated");
        auto bytes = res.database.to_packed_bytes();
        auto rt = UhdmDatabase::load(std::span<const uint8_t>(bytes.data(), bytes.size()));
        check_db(rt, "capnp roundtrip");
    });

    std::cout << "\nSummary: " << g_passed << " passed, " << g_failed << " failed (total " << (g_passed + g_failed) << ")\n";
    return g_failed == 0 ? 0 : 1;
}
