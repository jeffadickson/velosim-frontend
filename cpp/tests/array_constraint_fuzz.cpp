// Fuzz constraint targets, binder scope and hard-block atomicity. A
// rejected clause must never leave solvable predicates from its prefix.
#include "vfe/syntax/syntax_tree.hpp"
#include "vfe/uhdm/elaborator.hpp"
#include <cstdint>
#include <cstdlib>
#include <iterator>
#include <string>
#include <utility>

extern "C" int LLVMFuzzerTestOneInput(const uint8_t* bytes, size_t size) {
    if (size > 24) return 0;
    constexpr const char* tokens[] = {"q", "[", "i", "]", "inside", "{", "1", "}", ";",
                                     ".size()", "==", "0", "j", "foreach(q[i])", "-",
                                     ">", "(", ")", "+", "8'hff", ".sum()", ".product()",
                                     ".or()", ".xor()", ".and()", "with", "item", "r"};
    // Alternate between array relations and a scalar distribution.
    // Start with a legal item to catch incorrectly retained prefixes.
    constexpr const char* weights[] = {"0","1","8'd7",":=",":/",",","[",":","]","w","-","4'd31","+", "3"};
    const bool dist = size && (bytes[0] & 128);
    std::string source = dist ? "class C; rand int r; int w; constraint k { r dist {0 := 1, " :
                                "class C; rand int q[$]; rand int r; constraint k { q.size()==3; ";
    for (size_t i=0; i<size; ++i) {
        source += dist ? weights[bytes[i] % std::size(weights)] : tokens[bytes[i] % std::size(tokens)];
        source += ' ';
    }
    if (dist) source += "}; ";
    source += "} endclass module t; C obj; endmodule";
    auto tree = vfe::syntax::SyntaxTree::from_text(std::move(source));
    if (tree.diagnostics().has_errors()) return 0;
    using namespace vfe::uhdm;
    auto result = UhdmElaborator::elaborate(tree);
    if (!result.ok()) return 0;
    auto graph = UhdmDatabase::load(result.database.to_packed_bytes());
    for (auto* block : graph.get_factory(UhdmObjectType::Constraint)) {
        auto tags = block->get_field_list("Attributes");
        auto terms = block->get_field_list("Constraint_items");
        if (tags.size()!=1) std::abort();
        if (tags.front()->name()=="vfe.unsolved_constraint") {
            if (!terms.empty()) std::abort();
        } else if (dist) {
            // A unary minus (including -0, corpus 88 00) or live bound
            // requires v2. Scalar generation never produces a foreach item.
            const auto version = tags.front()->name();
            if ((version!="vfe.dist.1" && version!="vfe.dist.2") || terms.size()<2) std::abort();
            for (auto* term : terms) {
                auto args = term->get_field_list("Tf_call_args");
                if (args.size()!=4 || args[0]->name()!="r" ||
                    (term->name()!="vfe.dist.each" && term->name()!="vfe.dist.range")) std::abort();
                if (version=="vfe.dist.1" && (args[1]->object_type()!=UhdmObjectType::Constant ||
                                              args[2]->object_type()!=UhdmObjectType::Constant)) std::abort();
            }
        } else if (tags.front()->name()!="vfe.hard_intervals.3" || terms.empty()) {
            std::abort();
        }
    }
    return 0;
}
