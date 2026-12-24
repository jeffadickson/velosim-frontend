// Generate valid and malformed unpacked sequence initializers. Check that
// transport retains the outer concatenation for plain singleton operands.
#include "vfe/syntax/syntax_tree.hpp"
#include "vfe/uhdm/elaborator.hpp"
#include <cstdint>
#include <cstdlib>
#include <iterator>
#include <string>
#include <utility>

extern "C" int LLVMFuzzerTestOneInput(const uint8_t* bytes, size_t size) {
    if (size < 2 || size > 24) return 0;
    constexpr const char* tokens[] = {"q", "7", "x", ",", "{", "}", "(", ")", "0", "[", "]", "1"};
    std::string source = "module top; int x; int q[$]; int d";
    source += (bytes[0] & 1) ? "[$] = {" : "[] = {";
    for (size_t i = 1; i < size; ++i) {
        source += tokens[bytes[i] % std::size(tokens)];
        source += ' ';
    }
    source += "}; endmodule";
    auto tree = vfe::syntax::SyntaxTree::from_text(std::move(source));
    using namespace vfe::uhdm;
    const bool singleton = size == 2 && bytes[1] % std::size(tokens) < 3;
    if (!tree.diagnostics().has_errors()) {
        auto result = UhdmElaborator::elaborate(tree);
        if (result.ok()) {
            auto graph = UhdmDatabase::load(result.database.to_packed_bytes());
            if (!singleton) return 0;
            for (auto* array : graph.get_factory(UhdmObjectType::ArrayVar)) {
                if (array->name() != "d") continue;
                auto* op = array->get_field_ref("Expr");
                if (op && op->get_field_int("VpiOpType") == UhdmVpi::VpiConcatOp &&
                    op->get_field_list("Operands").size() == 1) return 0;
            }
        }
    }
    if (singleton) std::abort();
    return 0;
}
