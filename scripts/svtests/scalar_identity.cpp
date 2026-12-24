// Read a serialized scalar_identity.sv model from any frontend port.
// Compare the target method partition, independent of factory node IDs.
#include "vfe/uhdm/uhdm_graph.hpp"
#include <iostream>
#include <vector>

int main(int argc, char** argv) {
    using namespace vfe::uhdm;
    if (argc != 2) return 2;
    auto db = UhdmDatabase::load(std::string(argv[1]));
    std::vector<UhdmNode*> methods;
    for (auto* call : db.get_factory(UhdmObjectType::FuncCall)) {
        auto* fn = call->get_field_ref("Function");
        if (fn && fn->name() == "step") methods.push_back(fn);
    }
    // Calls appear in source order in this single initial block.
    constexpr int group[] = {0,0,1,2,3,4,4,5,0,4};
    std::cout << "resolved step calls " << methods.size() << '\n';
    if (methods.size() != std::size(group)) return 1;
    for (size_t i = 0; i < methods.size(); ++i) {
        for (size_t j = 0; j < i; ++j) {
            if ((methods[i] == methods[j]) != (group[i] == group[j])) {
                std::cerr << "wrong method identity at calls " << j << " and " << i << '\n';
                return 1;
            }
        }
    }
    return 0;
}
