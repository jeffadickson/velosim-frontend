#include "slang/parsing/token.hpp"

#include <array>

#include "slang/syntax/syntax_node.hpp"
#include "slang/syntax/syntax_printer.hpp"

namespace slang::parsing {

namespace {

constexpr std::string_view kSpaces16 = "                ";
constexpr std::string_view kTab = "\t";
constexpr std::string_view kLF = "\n";
constexpr std::string_view kCR = "\r";
constexpr std::string_view kCRLF = "\r\n";

constexpr std::array<Trivia, 17> make_space_trivias() {
    std::array<Trivia, 17> arr{};
    for (size_t i = 1; i <= 16; i++)
        arr[i] = Trivia::from_text(TriviaKind::Whitespace, kSpaces16.substr(0, i), static_cast<uint8_t>(i));
    return arr;
}

constexpr auto kSpaceTrivias = make_space_trivias();
constexpr Trivia kTabTrivia = Trivia::from_text(TriviaKind::Whitespace, kTab, 17);
constexpr Trivia kLFTrivia = Trivia::from_text(TriviaKind::EndOfLine, kLF, 18);
constexpr Trivia kCRTrivia = Trivia::from_text(TriviaKind::EndOfLine, kCR, 19);
constexpr Trivia kCRLFTrivia = Trivia::from_text(TriviaKind::EndOfLine, kCRLF, 20);

constexpr std::array<std::array<Trivia, 1>, 17> make_single_space_arrays() {
    std::array<std::array<Trivia, 1>, 17> arr{};
    for (size_t i = 1; i <= 16; i++)
        arr[i][0] = kSpaceTrivias[i];
    return arr;
}

constexpr std::array<std::array<Trivia, 2>, 17> make_lf_space_arrays() {
    std::array<std::array<Trivia, 2>, 17> arr{};
    for (size_t i = 1; i <= 16; i++) {
        arr[i][0] = kLFTrivia;
        arr[i][1] = kSpaceTrivias[i];
    }
    return arr;
}

constexpr auto kSingleSpaceArrays = make_single_space_arrays();
constexpr auto kLfSpaceArrays = make_lf_space_arrays();
constexpr std::array<Trivia, 1> kSingleTabArray = {kTabTrivia};
constexpr std::array<Trivia, 1> kSingleLFArray = {kLFTrivia};
constexpr std::array<Trivia, 1> kSingleCRLFArray = {kCRLFTrivia};

constexpr std::array<std::string_view, 21> kFastTriviaQuoted = {
    "",
    "\" \"",
    "\"  \"",
    "\"   \"",
    "\"    \"",
    "\"     \"",
    "\"      \"",
    "\"       \"",
    "\"        \"",
    "\"         \"",
    "\"          \"",
    "\"           \"",
    "\"            \"",
    "\"             \"",
    "\"              \"",
    "\"               \"",
    "\"                \"",
    "\"\\t\"",
    "\"\\n\"",
    "\"\\r\"",
    "\"\\r\\n\"",
};

} // namespace

std::string_view fast_trivia_quoted_json(uint8_t fast_id) noexcept {
    return fast_id < kFastTriviaQuoted.size() ? kFastTriviaQuoted[fast_id] : "";
}

Trivia Trivia::from_whitespace(std::string_view sv) noexcept {
    size_t len = sv.size();
    if (len == 1) {
        if (sv[0] == ' ') return kSpaceTrivias[1];
        if (sv[0] == '\t') return kTabTrivia;
    } else if (len >= 2 && len <= 16) {
        bool all_spaces = true;
        for (size_t i = 0; i < len; i++) {
            if (sv[i] != ' ') {
                all_spaces = false;
                break;
            }
        }
        if (all_spaces)
            return kSpaceTrivias[len];
    }
    return Trivia::from_text(TriviaKind::Whitespace, sv, 0);
}

Trivia Trivia::from_newline(bool is_cr, bool has_lf) noexcept {
    if (!is_cr && has_lf) return kLFTrivia;
    if (is_cr && has_lf) return kCRLFTrivia;
    return kCRTrivia;
}

std::span<const Trivia> Trivia::make_span(util::Arena& arena, const std::vector<Trivia>& buf) {
    size_t count = buf.size();
    if (count == 0)
        return {};
    if (count == 1) {
        const auto& t0 = buf[0];
        if (!t0.has_explicit_loc) {
            uint8_t id = t0.fast_text_id;
            if (id >= 1 && id <= 16) return kSingleSpaceArrays[id];
            if (id == 17) return kSingleTabArray;
            if (id == 18) return kSingleLFArray;
            if (id == 20) return kSingleCRLFArray;
        }
        return arena.copy_span(std::span<const Trivia>(buf.data(), 1));
    }
    if (count == 2) {
        const auto& t0 = buf[0];
        const auto& t1 = buf[1];
        if (!t0.has_explicit_loc && !t1.has_explicit_loc &&
            t0.fast_text_id == 18 && t1.fast_text_id >= 1 && t1.fast_text_id <= 16) {
            return kLfSpaceArrays[t1.fast_text_id];
        }
    }
    return arena.copy_span(std::span<const Trivia>(buf.data(), count));
}

std::optional<text::SourceLocation> Trivia::get_explicit_location() const noexcept {
    switch (payload_kind) {
        case TriviaPayloadKind::RawText:
            return has_explicit_loc ? std::optional<text::SourceLocation>(explicit_loc) : std::nullopt;
        case TriviaPayloadKind::SkippedTokens:
            return tokens.len > 0 ? std::optional<text::SourceLocation>(tokens.ptr[0].location) : std::nullopt;
        case TriviaPayloadKind::Syntax:
            if (syntax) {
                if (auto tok = syntax::first_token_of(*syntax))
                    return tok->location;
            }
            return std::nullopt;
    }
    return std::nullopt;
}

std::string Trivia::to_text() const {
    switch (payload_kind) {
        case TriviaPayloadKind::RawText:
            return std::string(raw.ptr, raw.len);
        case TriviaPayloadKind::SkippedTokens: {
            std::string out;
            for (size_t i = 0; i < tokens.len; i++)
                out += tokens.ptr[i].to_full_string();
            return out;
        }
        case TriviaPayloadKind::Syntax:
            return syntax ? syntax::SyntaxPrinter::print_node(*syntax) : std::string{};
    }
    return {};
}

std::string Token::to_full_string() const {
    std::string out;
    out.reserve(raw_text.size() + trivia.size() * 4);
    for (const auto& t : trivia)
        out += t.to_text();
    if (!missing)
        out.append(raw_text);
    return out;
}

} // namespace slang::parsing
