#include "slang/parsing/number_parser.hpp"

#include <algorithm>
#include <bit>

#include "slang/text/char_info.hpp"

namespace slang::parsing {

numeric::SVInt NumberParser::parse_simple_decimal(std::string_view digits_str) {
    uint64_t acc = 0;
    int count = 0;
    bool overflow = false;
    for (char c : digits_str) {
        if (c == '_' || c < '0' || c > '9')
            continue;
        uint64_t d = static_cast<uint64_t>(c - '0');
        if (count < 19) {
            acc = acc * 10 + d;
            count++;
        } else {
            overflow = true;
            break;
        }
    }
    if (!overflow) {
        if (count == 0)
            return numeric::SVInt::from_u64(32, 0, true);
        uint32_t used = acc == 0 ? 1u : static_cast<uint32_t>(std::bit_width(acc));
        return numeric::SVInt::from_u64(std::max<uint32_t>(32u, used), acc, true);
    }

    std::vector<uint64_t> words{0};
    for (char c : digits_str) {
        if (c == '_' || !text::is_decimal_digit(c))
            continue;
        uint64_t carry = static_cast<uint64_t>(c - '0');
        for (size_t w = 0; w < words.size(); w++) {
            uint64_t lo = (words[w] & 0xFFFFFFFFULL) * 10ULL + carry;
            uint64_t hi = (words[w] >> 32) * 10ULL + (lo >> 32);
            words[w] = (lo & 0xFFFFFFFFULL) | ((hi & 0xFFFFFFFFULL) << 32);
            carry = hi >> 32;
        }
        if (carry != 0)
            words.push_back(carry);
    }

    size_t highest = words.size() - 1;
    while (highest > 0 && words[highest] == 0)
        highest--;
    uint64_t top = words[highest];
    uint32_t used_bits = top == 0 ? 1u
        : static_cast<uint32_t>(highest * 64 + static_cast<size_t>(std::bit_width(top)));
    uint32_t bw = std::min(numeric::SVInt::MaxBits, std::max<uint32_t>(32u, used_bits));
    return numeric::SVInt::from_words(bw, words, {}, true);
}

void NumberParser::start_vector(const Token& base_token, const Token* size_token) {
    has_unknown_ = false;
    has_decimal_digits_ = false;
    valid_ = true;
    digits_.clear();
    text_.clear();
    decimal_value_.reset();

    base_ = base_token.numeric_flags.has_base() ? base_token.numeric_flags.base() : LiteralBase::Decimal;
    is_signed_ = base_token.numeric_flags.is_signed();

    if (base_token.raw_text.size() == 2 &&
        (base_token.raw_text[1] == 's' || base_token.raw_text[1] == 'S')) {
        diagnostics_.add(diagnostics::DiagCode::ExpectedIntegerBaseAfterSigned,
                         base_token.location + 1);
    }

    size_bits_ = 0;
    if (size_token && !size_token->is_empty()) {
        if (auto iv = size_token->int_value()) {
            auto u = iv->as_u64();
            if (u && *u == 0) {
                diagnostics_.add(diagnostics::DiagCode::LiteralSizeIsZero, size_token->location);
            } else if (u && *u <= numeric::SVInt::MaxBits) {
                size_bits_ = static_cast<uint32_t>(*u);
            } else {
                size_bits_ = numeric::SVInt::MaxBits;
                diagnostics_.add(diagnostics::DiagCode::LiteralSizeTooLarge, size_token->location)
                    << static_cast<uint64_t>(numeric::SVInt::MaxBits);
            }
        }
    }
}

std::optional<size_t> NumberParser::append(const Token& token, bool is_first) {
    std::string_view chars = token.raw_text;
    text_.append(chars);
    if (!valid_)
        return std::nullopt;
    valid_ = false;

    auto loc = token.location;
    if (is_first && !chars.empty() && chars[0] == '_')
        diagnostics_.add(diagnostics::DiagCode::DigitsLeadingUnderscore, loc);

    switch (base_) {
        case LiteralBase::Binary:
            for (size_t i = 0; i < chars.size(); i++) {
                char c = chars[i];
                if (text::is_logic_digit(c)) add_logic(c);
                else if (text::is_binary_digit(c)) digits_.push_back({static_cast<uint8_t>(c - '0'), false, false});
                else if (c != '_') {
                    diagnostics_.add(diagnostics::DiagCode::BadBinaryDigit, loc + static_cast<uint32_t>(i));
                    return std::nullopt;
                }
            }
            break;

        case LiteralBase::Octal:
            for (size_t i = 0; i < chars.size(); i++) {
                char c = chars[i];
                if (text::is_logic_digit(c)) add_logic(c);
                else if (text::is_octal_digit(c)) digits_.push_back({static_cast<uint8_t>(c - '0'), false, false});
                else if (c != '_') {
                    diagnostics_.add(diagnostics::DiagCode::BadOctalDigit, loc + static_cast<uint32_t>(i));
                    return std::nullopt;
                }
            }
            break;

        case LiteralBase::Decimal:
            if (is_first) {
                if (chars.size() == 1 && text::is_logic_digit(chars[0])) {
                    add_logic(chars[0]);
                    valid_ = true;
                    return std::nullopt;
                }
                if (token.kind == TokenKind::IntegerLiteral) {
                    decimal_value_ = token.int_value();
                    has_decimal_digits_ = true;
                    valid_ = true;
                    return std::nullopt;
                }
            }
            for (size_t i = 0; i < chars.size(); i++) {
                char c = chars[i];
                if (text::is_logic_digit(c) || text::is_decimal_digit(c)) {
                    if (has_unknown_ || (has_decimal_digits_ && text::is_logic_digit(c))) {
                        diagnostics_.add(diagnostics::DiagCode::DecimalDigitMultipleUnknown,
                                         loc + static_cast<uint32_t>(i));
                        return std::nullopt;
                    }
                    if (text::is_logic_digit(c)) add_logic(c);
                    else has_decimal_digits_ = true;
                } else if (c != '_') {
                    diagnostics_.add(diagnostics::DiagCode::BadDecimalDigit, loc + static_cast<uint32_t>(i));
                    return std::nullopt;
                }
            }
            break;

        case LiteralBase::Hex:
            for (size_t i = 0; i < chars.size(); i++) {
                char c = chars[i];
                if (text::is_logic_digit(c)) add_logic(c);
                else if (text::is_hex_digit(c)) digits_.push_back({text::hex_digit_value(c), false, false});
                else if (c == '+' || c == '-') {
                    text_.resize(text_.size() - (chars.size() - i));
                    valid_ = true;
                    return i;
                } else if (c != '_') {
                    diagnostics_.add(diagnostics::DiagCode::BadHexDigit, loc + static_cast<uint32_t>(i));
                    return std::nullopt;
                }
            }
            break;
    }

    valid_ = true;
    return std::nullopt;
}

void NumberParser::add_logic(char c) {
    has_unknown_ = true;
    bool is_z = c == 'z' || c == 'Z' || c == '?';
    digits_.push_back({0, !is_z, is_z});
}

Token NumberParser::finish_value(const Token& first_token, bool single_token) {
    std::string_view raw = single_token ? first_token.raw_text : arena_.copy_string(text_);
    auto sv = build_sv_int();
    return Token(
        TokenKind::IntegerLiteral,
        raw,
        first_token.location,
        first_token.trivia,
        false,
        TokenValue::make_int(sv.to_storage(arena_)),
        NumericTokenFlags::with_base(base_, is_signed_));
}

numeric::SVInt NumberParser::build_sv_int() {
    uint32_t bw = size_bits_ > 0 ? size_bits_ : 32u;
    if (!valid_)
        return numeric::SVInt::from_u64(bw, 0, is_signed_);

    if (base_ == LiteralBase::Decimal) {
        if (has_unknown_) {
            auto fill = (!digits_.empty() && digits_[0].is_z) ? numeric::Logic::Z : numeric::Logic::X;
            return numeric::SVInt::from_logic(bw, fill, is_signed_);
        }
        if (decimal_value_) {
            if (size_bits_ == 0)
                return numeric::SVInt::from_u64(std::max<uint32_t>(32u, decimal_value_->bit_width()),
                                                decimal_value_->as_u64().value_or(0), is_signed_);
            auto dec_out = numeric::SVInt::from_u64(bw, 0, is_signed_);
            uint32_t lim = std::min(bw, decimal_value_->bit_width());
            for (uint32_t b = 0; b < lim; b++)
                dec_out.set_bit(b, decimal_value_->get_bit(b));
            return dec_out;
        }
        return parse_simple_decimal(text_);
    }

    uint32_t bpd = 1;
    if (base_ == LiteralBase::Octal) bpd = 3;
    else if (base_ == LiteralBase::Hex) bpd = 4;

    auto res = numeric::SVInt::from_u64(bw, 0, is_signed_);
    uint32_t bit_idx = 0;
    for (size_t i = digits_.size(); i-- > 0;) {
        const auto& d = digits_[i];
        if (d.is_x || d.is_z) {
            auto l = d.is_z ? numeric::Logic::Z : numeric::Logic::X;
            for (uint32_t b = 0; b < bpd; b++, bit_idx++) {
                if (bit_idx < bw) res.set_bit(bit_idx, l);
            }
        } else {
            for (uint32_t b = 0; b < bpd; b++, bit_idx++) {
                if (bit_idx < bw)
                    res.set_bit(bit_idx, ((d.val >> b) & 1u) ? numeric::Logic::One : numeric::Logic::Zero);
            }
        }
    }

    if (bit_idx < bw && !digits_.empty() && (digits_[0].is_x || digits_[0].is_z)) {
        auto ext = digits_[0].is_z ? numeric::Logic::Z : numeric::Logic::X;
        for (uint32_t b = bit_idx; b < bw; b++)
            res.set_bit(b, ext);
    }

    return res;
}

} // namespace slang::parsing
