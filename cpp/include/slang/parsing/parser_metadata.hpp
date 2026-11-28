#pragma once

#include <optional>
#include <string>
#include <vector>

#include "slang/numeric/time.hpp"
#include "slang/parsing/token.hpp"

namespace slang::parsing {

struct ParserMetadata {
    Token eof_token = Token::empty();
    TokenKind default_net_type = TokenKind::WireKeyword;
    TokenKind unconnected_drive = TokenKind::Unknown;
    std::optional<numeric::TimeScale> default_time_scale;
    bool has_bind_directives = false;
    bool has_config_blocks = false;
    std::vector<std::string> module_names;
    std::vector<std::string> package_names;
    std::vector<std::string> class_names;
};

} // namespace slang::parsing
