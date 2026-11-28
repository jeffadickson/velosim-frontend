#pragma once

#include <cstdint>
#include <string>
#include <string_view>
#include <unordered_map>
#include <variant>
#include <vector>

#include "slang/diagnostics/diag_code.g.hpp"
#include "slang/text/source_location.hpp"
#include "slang/text/source_manager.hpp"

namespace slang::diagnostics {

using DiagArg = std::variant<std::string, int64_t, uint64_t, char>;

std::string format_diag_arg(const DiagArg& arg);

struct Diagnostic {
    DiagCode code;
    text::SourceLocation location;
    std::vector<DiagArg> args;
    std::vector<text::SourceRange> ranges;
    std::vector<Diagnostic> notes;

    Diagnostic(DiagCode c, text::SourceLocation loc) : code(c), location(loc) {}

    bool is_error() const noexcept {
        auto sev = get_diag_meta(code).severity;
        return sev == DiagnosticSeverity::Error || sev == DiagnosticSeverity::Fatal;
    }

    Diagnostic& add_arg(DiagArg arg) {
        args.push_back(std::move(arg));
        return *this;
    }

    Diagnostic& operator<<(std::string_view s) {
        args.emplace_back(std::string(s));
        return *this;
    }

    Diagnostic& operator<<(std::string s) {
        args.emplace_back(std::move(s));
        return *this;
    }

    Diagnostic& operator<<(const char* s) {
        args.emplace_back(std::string(s));
        return *this;
    }

    Diagnostic& operator<<(int64_t v) {
        args.emplace_back(v);
        return *this;
    }

    Diagnostic& operator<<(uint64_t v) {
        args.emplace_back(v);
        return *this;
    }

    Diagnostic& operator<<(char c) {
        args.emplace_back(c);
        return *this;
    }

    std::string format_message() const;
};

class Diagnostics {
public:
    size_t size() const noexcept { return items_.size(); }
    bool empty() const noexcept { return items_.empty(); }
    bool has_errors() const noexcept;

    const std::vector<Diagnostic>& items() const noexcept { return items_; }
    const Diagnostic& operator[](size_t idx) const noexcept { return items_[idx]; }
    const Diagnostic& back() const noexcept { return items_.back(); }

    Diagnostic& add(DiagCode code, text::SourceLocation location) {
        return items_.emplace_back(code, location);
    }

    void add(Diagnostic d) { items_.push_back(std::move(d)); }
    void clear() { items_.clear(); }

private:
    std::vector<Diagnostic> items_;
};

class DiagnosticEngine {
public:
    explicit DiagnosticEngine(const text::SourceManager& sm) : sm_(sm) {}

    void set_severity(DiagCode code, DiagnosticSeverity sev) { severities_[code] = sev; }
    DiagnosticSeverity get_severity(DiagCode code) const noexcept;

    std::string report_all(const Diagnostics& diags) const;

private:
    void format_one(const Diagnostic& diag, std::string& out) const;

    const text::SourceManager& sm_;
    std::unordered_map<DiagCode, DiagnosticSeverity> severities_;
};

} // namespace slang::diagnostics
