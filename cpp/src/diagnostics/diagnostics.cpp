#include "slang/diagnostics/diagnostics.hpp"

#include <charconv>

namespace slang::diagnostics {

std::string format_diag_arg(const DiagArg& arg) {
    return std::visit(
        [](const auto& v) -> std::string {
            using T = std::decay_t<decltype(v)>;
            if constexpr (std::is_same_v<T, std::string>) return v;
            else if constexpr (std::is_same_v<T, char>) return std::string(1, v);
            else return std::to_string(v);
        },
        arg);
}

std::string Diagnostic::format_message() const {
    std::string_view fmt = get_diag_meta(code).format;
    std::string out;
    out.reserve(fmt.size() + 16);
    size_t next_arg = 0;

    for (size_t i = 0; i < fmt.size();) {
        if (fmt[i] == '{') {
            if (i + 1 < fmt.size() && fmt[i + 1] == '{') {
                out.push_back('{');
                i += 2;
                continue;
            }
            size_t close = fmt.find('}', i + 1);
            if (close != std::string_view::npos) {
                std::string_view inner = fmt.substr(i + 1, close - i - 1);
                if (size_t colon = inner.find(':'); colon != std::string_view::npos)
                    inner = inner.substr(0, colon);

                std::optional<size_t> idx;
                if (inner.empty()) {
                    idx = next_arg++;
                } else {
                    size_t parsed = 0;
                    auto [ptr, ec] = std::from_chars(inner.data(), inner.data() + inner.size(), parsed);
                    if (ec == std::errc{} && ptr == inner.data() + inner.size())
                        idx = parsed;
                }

                if (idx && *idx < args.size())
                    out += format_diag_arg(args[*idx]);
                else
                    out.append(fmt.substr(i, close - i + 1));

                i = close + 1;
                continue;
            }
        } else if (fmt[i] == '}' && i + 1 < fmt.size() && fmt[i + 1] == '}') {
            out.push_back('}');
            i += 2;
            continue;
        }
        out.push_back(fmt[i++]);
    }
    return out;
}

bool Diagnostics::has_errors() const noexcept {
    for (const auto& d : items_) {
        if (d.is_error()) return true;
    }
    return false;
}

DiagnosticSeverity DiagnosticEngine::get_severity(DiagCode code) const noexcept {
    if (auto it = severities_.find(code); it != severities_.end())
        return it->second;
    return get_diag_meta(code).severity;
}

std::string DiagnosticEngine::report_all(const Diagnostics& diags) const {
    std::string out;
    for (const auto& d : diags.items())
        format_one(d, out);
    return out;
}

void DiagnosticEngine::format_one(const Diagnostic& diag, std::string& out) const {
    auto sev = get_severity(diag.code);
    if (sev == DiagnosticSeverity::Ignored)
        return;

    if (diag.location.valid()) {
        auto file = sm_.get_file_name(diag.location);
        uint32_t line = sm_.get_line_number(diag.location);
        uint32_t col = sm_.get_column_number(diag.location);
        out.append(file);
        out.push_back(':');
        out += std::to_string(line);
        out.push_back(':');
        out += std::to_string(col);
        out += ": ";
    }
    out.append(to_string(sev));
    out += ": ";
    out += diag.format_message();
    out.push_back('\n');

    if (diag.location.valid()) {
        if (auto line_text = sm_.get_line_text(diag.location)) {
            uint32_t col = sm_.get_column_number(diag.location);
            out += "  ";
            out.append(*line_text);
            out.push_back('\n');
            if (col > 0) {
                out += "  ";
                out.append(col - 1, ' ');
                out += "^\n";
            }
        }
    }

    for (const auto& note : diag.notes)
        format_one(note, out);
}

} // namespace slang::diagnostics
