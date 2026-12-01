#pragma once

#include <optional>
#include <string>
#include <vector>

#include "vfe/numeric/time.hpp"
#include "vfe/parsing/token.hpp"

namespace vfe::parsing {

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

} // namespace vfe::parsing
