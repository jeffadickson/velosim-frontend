#pragma once

#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

#include "slang/diagnostics/diagnostics.hpp"
#include "slang/numeric/sv_int.hpp"
#include "slang/parsing/token.hpp"
#include "slang/util/arena.hpp"

namespace slang::parsing {

/// SystemVerilog sized/unsized 4-state integer vector literal parser.
class NumberParser {
public:
    NumberParser(util::Arena& arena, diagnostics::Diagnostics& diagnostics)
        : arena_(arena), diagnostics_(diagnostics) {}

    static numeric::SVInt parse_simple_decimal(std::string_view digits_str);

    void start_vector(const Token& base_token, const Token* size_token);
    std::optional<size_t> append(const Token& token, bool is_first);
    Token finish_value(const Token& first_token, bool single_token);

private:
    struct Digit {
        uint8_t val = 0;
        bool is_x = false;
        bool is_z = false;
    };

    void add_logic(char c);
    numeric::SVInt build_sv_int();

    util::Arena& arena_;
    diagnostics::Diagnostics& diagnostics_;
    LiteralBase base_ = LiteralBase::Decimal;
    bool is_signed_ = false;
    uint32_t size_bits_ = 0;
    bool has_unknown_ = false;
    bool has_decimal_digits_ = false;
    bool valid_ = true;
    std::vector<Digit> digits_;
    std::string text_;
    std::optional<numeric::SVInt> decimal_value_;
};

} // namespace slang::parsing
