// libFuzzer input selects tokens inside a single class constraint.
// Limit nesting while allowing missing delimiters and adjacent brace groups.
#include "vfe/syntax/syntax_tree.hpp"
#include <cstdint>
#include <string>
#include <iterator>

extern "C" int LLVMFuzzerTestOneInput(const uint8_t* bytes, size_t size) {
    if (size > 24) return 0;
    constexpr const char* tokens[] = {"{","}","x",",",";","==","0","if","(",")","->","inside","1","else"};
    std::string source = "class C; rand int x; constraint k { ";
    for (size_t i = 0; i < size; ++i) {
        source += tokens[bytes[i] % std::size(tokens)];
        source += ' ';
    }
    source += " } endclass";
    (void)vfe::syntax::SyntaxTree::from_text(std::move(source));
    return 0;
}
