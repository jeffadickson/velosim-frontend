// A metamorphic check on the production C++ UHDM writer. Vary origins,
// direction and rank independently, then inspect serialized endpoints.
#include "vfe/syntax/syntax_tree.hpp"
#include "vfe/uhdm/elaborator.hpp"
#include <cstdint>
#include <cstdlib>
#include <string>
#include <utility>

extern "C" int LLVMFuzzerTestOneInput(const uint8_t* data, size_t size) {
    if (size < 2 || size > 4) return 0;
    std::string source = "module top(input logic ";
    for (size_t i = 0; i < size; ++i) {
        source += "[" + std::to_string(data[i] >> 4) + ":" + std::to_string(data[i] & 15) + "]";
    }
    source += " a); endmodule";
    auto tree = vfe::syntax::SyntaxTree::from_text(std::move(source));
    if (tree.diagnostics().has_errors()) std::abort();
    using namespace vfe::uhdm;
    auto result = UhdmElaborator::elaborate(tree);
    if (!result.ok()) std::abort();
    auto db = UhdmDatabase::load(result.database.to_packed_bytes());
    auto types = db.get_factory(UhdmObjectType::LogicTypespec);
    if (types.empty()) std::abort();
    for (auto* type : types) {
        auto ranges = type->get_field_list("Ranges");
        if (ranges.size()!=size) std::abort();
        for (size_t i = 0; i < size; ++i) {
            auto* l = ranges[i]->get_field_ref("Left_expr");
            auto* r = ranges[i]->get_field_ref("Right_expr");
            if (!l || !r || l->get_field_string("VpiDecompile")!=std::to_string(data[i] >> 4) ||
                r->get_field_string("VpiDecompile")!=std::to_string(data[i] & 15)) std::abort();
        }
    }
    return 0;
}
