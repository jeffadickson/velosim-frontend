// Inspect serialized graphs independently of successful CLI exit.
// This fixture has one weighted rule, one repeat, one conditional
// production and seven action assignments plus initialization.
#include "vfe/uhdm/uhdm_graph.hpp"
#include <iostream>

int main(int argc, char** argv) {
    using namespace vfe::uhdm;
    if (argc != 2) return 2;
    auto db = UhdmDatabase::load(std::string(argv[1]));
    auto choices = db.get_factory(UhdmObjectType::CaseStmt);
    auto loops = db.get_factory(UhdmObjectType::Repeat);
    auto conditions = db.get_factory(UhdmObjectType::IfElse);
    auto actions = db.get_factory(UhdmObjectType::Assignment);
    std::cout << "choices " << choices.size() << " repeats " << loops.size()
              << " conditions " << conditions.size() << " assignments " << actions.size() << '\n';
    if (choices.size()!=1 || loops.size()!=1 || conditions.size()!=1 || actions.size()!=8) return 1;
    if (!loops[0]->get_field_ref("VpiCondition") || !loops[0]->get_field_ref("VpiStmt") ||
        !conditions[0]->get_field_ref("VpiCondition") || !conditions[0]->get_field_ref("VpiStmt") ||
        !conditions[0]->get_field_ref("VpiElseStmt")) return 1;
    auto items = choices[0]->get_field_list("Case_items");
    if (choices[0]->get_field_int("VpiRandType")!=2 || items.size()!=2) return 1;
    for (auto* item : items)
        if (!item->get_field_ref("Stmt") || item->get_field_list("VpiExprs").size()!=1) return 1;
    return 0;
}
