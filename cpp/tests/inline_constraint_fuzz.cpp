// Exercise the object invocation grammar and the all-or-nothing inline
// constraint lowering. Limit nesting and keep malformed inputs in scope.
#include "vfe/syntax/syntax_tree.hpp"
#include "vfe/uhdm/elaborator.hpp"
#include <cstdint>
#include <iterator>
#include <string>
#include <utility>

extern "C" int LLVMFuzzerTestOneInput(const uint8_t* bytes, size_t size) {
    if (size > 24) return 0;
    constexpr const char* tokens[] = {"x", "==", "0", ";", "&&", ">", "<=", "1", "soft",
                                      "(", ")", "inside", "{", "}", "y", "2147483648",
                                      "4'shf", "8'hxx", "32'hffff_ffff", "0'd1", "33'b1", "!=", "r", "READY", "DONE",
                                      "local", "::", "arg", "q", "foreach", "[", "]", "i", "8'd10", ".", "c", ":", "a"};
    // Keep the same predicate corpus for object, scalar and sequence scopes.
    const char* call = size && bytes[0]=='a' ? "std::randomize(c.a[i])" :
                       size && bytes[0]=='q' ? "std::randomize(q)" :
                       size && bytes[0]=='x' ? "std::randomize(x)" : "c.randomize()";
    std::string source = "typedef enum int {READY=20,DONE=33} E; "
                         "class C; rand int x; rand E r; int a[4]; endclass module t; C c; int i; "
                         "int x; int q[$]; function int f(int arg); return ";
    source += call;
    source += " with { ";
    for (size_t i = (call[0]=='s' ? 1 : 0); i < size; ++i) {
        source += tokens[bytes[i] % std::size(tokens)];
        source += ' ';
    }
    source += " }; endfunction endmodule";
    auto tree = vfe::syntax::SyntaxTree::from_text(std::move(source));
    if (!tree.diagnostics().has_errors()) {
        auto result = vfe::uhdm::UhdmElaborator::elaborate(tree);
        if (result.ok()) (void)result.database.to_packed_bytes();
    }
    return 0;
}
