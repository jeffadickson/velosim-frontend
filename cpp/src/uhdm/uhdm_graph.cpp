#include "slang/uhdm/uhdm_graph.hpp"

#include <algorithm>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <stdexcept>
#include <unordered_set>

namespace slang::uhdm {

namespace {

int64_t field_value_to_int(const UhdmFieldValue& v) noexcept {
    if (auto* b = std::get_if<bool>(&v)) return *b ? 1 : 0;
    if (auto* i = std::get_if<int64_t>(&v)) return *i;
    if (auto* u = std::get_if<uint64_t>(&v)) return static_cast<int64_t>(*u);
    if (auto* u32 = std::get_if<uint32_t>(&v)) return static_cast<int64_t>(*u32);
    if (auto* u16 = std::get_if<uint16_t>(&v)) return static_cast<int64_t>(*u16);
    return 0;
}

} // namespace

// ============================================================================
// UhdmNode
// ============================================================================

UhdmNode::UhdmNode(const UhdmClassSpec* spec, [[maybe_unused]] uint64_t id)
    : uhdm_id(id), spec_(spec), values_(spec->total_field_count) {}

UhdmNode* UhdmNode::one(int32_t vpi_relation) const {
    if (vpi_relation == UhdmVpi::VpiParent) return parent;
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        if (const auto* rel = c->find_vpi_rel(vpi_relation); rel && rel->single_field_index >= 0) {
            if (auto* ptr = std::get_if<UhdmNode*>(&values_[static_cast<size_t>(bases[i]) + static_cast<size_t>(rel->single_field_index)]))
                return *ptr;
        }
    }
    return nullptr;
}

std::span<UhdmNode* const> UhdmNode::many(int32_t vpi_relation) const {
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        if (const auto* rel = c->find_vpi_rel(vpi_relation); rel && rel->vector_field_index >= 0) {
            if (auto* vec = std::get_if<std::vector<UhdmNode*>>(&values_[static_cast<size_t>(bases[i]) + static_cast<size_t>(rel->vector_field_index)]))
                return *vec;
        }
    }
    return {};
}

int64_t UhdmNode::get_int(int32_t vpi_property) const {
    switch (vpi_property) {
        case UhdmVpi::VpiType: return vpi_type();
        case UhdmVpi::VpiLineNo: return line_no;
        case UhdmVpi::VpiColumnNo: return column_no;
        case UhdmVpi::VpiEndLineNo: return end_line_no;
        case UhdmVpi::VpiEndColumnNo: return end_column_no;
        default: break;
    }
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        int32_t idx = c->find_vpi_prop_field(vpi_property);
        if (idx >= 0) return field_value_to_int(values_[static_cast<size_t>(bases[i]) + static_cast<size_t>(idx)]);
    }
    return 0;
}

std::string UhdmNode::get_string(int32_t vpi_property) const {
    if (vpi_property == UhdmVpi::VpiFile) return file;
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        int32_t idx = c->find_vpi_prop_field(vpi_property);
        if (idx >= 0) {
            std::string value;
            if (auto* s = std::get_if<std::string>(&values_[static_cast<size_t>(bases[i]) + static_cast<size_t>(idx)]))
                value = *s;
            if (vpi_property == UhdmVpi::VpiFullName) {
                if (value.empty()) value = compute_full_name();
                std::string local = get_string(UhdmVpi::VpiName);
                return (!value.empty() && value != local) ? value : std::string{};
            }
            return value;
        }
    }
    return {};
}

std::string UhdmNode::get_field_string(std::string_view field_name) const {
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        int32_t idx = c->find_field_index(field_name);
        if (idx >= 0) {
            if (auto* s = std::get_if<std::string>(&values_[static_cast<size_t>(bases[i]) + static_cast<size_t>(idx)]))
                return *s;
            return {};
        }
    }
    return {};
}

int64_t UhdmNode::get_field_int(std::string_view field_name) const {
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        int32_t idx = c->find_field_index(field_name);
        if (idx >= 0) return field_value_to_int(values_[static_cast<size_t>(bases[i]) + static_cast<size_t>(idx)]);
    }
    return 0;
}

UhdmNode* UhdmNode::get_field_ref(std::string_view field_name) const {
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        int32_t idx = c->find_field_index(field_name);
        if (idx >= 0) {
            if (auto* p = std::get_if<UhdmNode*>(&values_[static_cast<size_t>(bases[i]) + static_cast<size_t>(idx)]))
                return *p;
            return nullptr;
        }
    }
    return nullptr;
}

std::span<UhdmNode* const> UhdmNode::get_field_list(std::string_view field_name) const {
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        int32_t idx = c->find_field_index(field_name);
        if (idx >= 0) {
            if (auto* vec = std::get_if<std::vector<UhdmNode*>>(&values_[static_cast<size_t>(bases[i]) + static_cast<size_t>(idx)]))
                return *vec;
            return {};
        }
    }
    return {};
}

UhdmNode* UhdmNode::set_string(std::string_view field_name, std::string value) {
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        int32_t idx = c->find_field_index(field_name);
        if (idx >= 0) {
            values_[static_cast<size_t>(bases[i]) + static_cast<size_t>(idx)] = std::move(value);
            return this;
        }
    }
    throw std::invalid_argument("UHDM class '" + std::string(class_name()) +
                                "' has no string field '" + std::string(field_name) + "'.");
}

UhdmNode* UhdmNode::set_int(std::string_view field_name, int64_t value) {
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        int32_t idx = c->find_field_index(field_name);
        if (idx >= 0) {
            size_t slot = static_cast<size_t>(bases[i]) + static_cast<size_t>(idx);
            auto kind = c->fields[static_cast<size_t>(idx)].kind;
            switch (kind) {
                case UhdmFieldKind::Bool:   values_[slot] = (value != 0); break;
                case UhdmFieldKind::UInt64: values_[slot] = static_cast<uint64_t>(value); break;
                case UhdmFieldKind::UInt32: values_[slot] = static_cast<uint32_t>(value); break;
                case UhdmFieldKind::UInt16: values_[slot] = static_cast<uint16_t>(value); break;
                default:                    values_[slot] = value; break;
            }
            return this;
        }
    }
    throw std::invalid_argument("UHDM class '" + std::string(class_name()) +
                                "' has no integer field '" + std::string(field_name) + "'.");
}

UhdmNode* UhdmNode::set_ref(std::string_view field_name, UhdmNode* target) {
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        int32_t idx = c->find_field_index(field_name);
        if (idx >= 0) {
            size_t slot = static_cast<size_t>(bases[i]) + static_cast<size_t>(idx);
            if (target)
                values_[slot] = target;
            else
                values_[slot] = std::monostate{};
            return this;
        }
    }
    throw std::invalid_argument("UHDM class '" + std::string(class_name()) +
                                "' has no reference field '" + std::string(field_name) + "'.");
}

UhdmNode* UhdmNode::add_list_ref(std::string_view field_name, UhdmNode* target) {
    if (!target) throw std::invalid_argument("Cannot add null UhdmNode to list field.");
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        int32_t idx = c->find_field_index(field_name);
        if (idx >= 0) {
            auto& slot = values_[static_cast<size_t>(bases[i]) + static_cast<size_t>(idx)];
            if (!std::holds_alternative<std::vector<UhdmNode*>>(slot))
                slot = std::vector<UhdmNode*>{};
            std::get<std::vector<UhdmNode*>>(slot).push_back(target);
            return this;
        }
    }
    throw std::invalid_argument("UHDM class '" + std::string(class_name()) +
                                "' has no list reference field '" + std::string(field_name) + "'.");
}

std::string UhdmNode::compute_full_name() const {
    if (object_type() == UhdmObjectType::ModuleInst &&
        parent != nullptr && parent->object_type() == UhdmObjectType::ModuleInst) {
        return def_name();
    }
    std::vector<std::string> names;
    const UhdmNode* cur = this;
    std::unordered_set<const UhdmNode*> visited;
    bool colon = false;
    while (cur != nullptr && visited.insert(cur).second && visited.size() <= 128) {
        if (cur->object_type() == UhdmObjectType::Design) break;
        if (cur->object_type() == UhdmObjectType::Package || cur->object_type() == UhdmObjectType::ClassDefn)
            colon = true;
        std::string n = cur->name();
        if (n.empty()) n = cur->def_name();
        auto ot = cur->object_type();
        bool skip = ot == UhdmObjectType::MethodFuncCall || ot == UhdmObjectType::MethodTaskCall ||
                    ot == UhdmObjectType::FuncCall || ot == UhdmObjectType::TaskCall ||
                    ot == UhdmObjectType::SysFuncCall || ot == UhdmObjectType::SysTaskCall ||
                    (cur->parent && cur->parent->object_type() == UhdmObjectType::RefObj);
        if (!n.empty() && !skip) names.push_back(std::move(n));
        cur = cur->parent;
    }
    if (names.empty()) return {};
    std::reverse(names.begin(), names.end());
    std::string out;
    for (size_t i = 0; i < names.size(); ++i) {
        if (i > 0) out.append(colon && i == 1 ? "::" : ".");
        out.append(names[i]);
    }
    return out;
}

// ============================================================================
// UhdmDatabase
// ============================================================================

UhdmNode* UhdmDatabase::create([[maybe_unused]] UhdmObjectType type) {
    const UhdmClassSpec* spec = UhdmSchema::try_get_by_uhdm_type(type);
    if (!spec) throw std::invalid_argument("Unknown UhdmObjectType");
    UhdmNode* raw = &owned_nodes_.emplace_back(spec, ++next_object_id_);
    factories_[spec->uhdm_type].push_back(raw);
    return raw;
}

std::span<UhdmNode* const> UhdmDatabase::designs() const {
    return get_factory(UhdmObjectType::Design);
}

std::span<UhdmNode* const> UhdmDatabase::get_factory(UhdmObjectType type) const {
    auto it = factories_.find(static_cast<uint32_t>(type));
    if (it == factories_.end()) return {};
    return it->second;
}

UhdmDatabase UhdmDatabase::load(const std::string& path, size_t max_unpacked_bytes,
                                int64_t traversal_limit_words, int32_t nesting_limit) {
    std::ifstream in(path, std::ios::binary | std::ios::ate);
    if (!in) throw std::runtime_error("Could not open UHDM file: " + path);
    auto sz = in.tellg();
    in.seekg(0, std::ios::beg);
    std::vector<uint8_t> bytes(static_cast<size_t>(sz));
    if (sz > 0) in.read(reinterpret_cast<char*>(bytes.data()), sz);
    return load(bytes, max_unpacked_bytes, traversal_limit_words, nesting_limit);
}

UhdmDatabase UhdmDatabase::load(std::span<const uint8_t> packed_bytes, size_t max_unpacked_bytes,
                                int64_t traversal_limit_words, int32_t nesting_limit) {
    auto reader = CapnpMessageReader::from_packed(packed_bytes, max_unpacked_bytes,
                                                  traversal_limit_words, nesting_limit);
    auto root = reader.get_root_struct();
    if (root.is_null()) throw std::runtime_error("UHDM Cap'n Proto root struct is null.");

    uint32_t ver = root.read_u32(0);
    if (ver != UhdmVpi::FormatVersion)
        throw std::runtime_error("Unsupported UHDM binary version: " + std::to_string(ver));

    UhdmDatabase db;
    db.version_ = ver;
    db.next_object_id_ = root.read_u32(4);

    auto sym_list = root.read_list(UhdmSchema::RootSymbolsPointerSlot);
    std::vector<std::string> symbols(static_cast<size_t>(sym_list.count));
    for (int32_t i = 0; i < sym_list.count; ++i)
        symbols[static_cast<size_t>(i)] = sym_list.read_text(i);

    std::vector<std::pair<uint32_t, CapnpList>> factory_lists;
    for (int32_t cid : UhdmSchema::concrete_class_ids()) {
        const auto* spec = UhdmSchema::by_class_id(cid);
        if (!spec || spec->root_factory_pointer_slot < 0) continue;
        auto cap_list = root.read_list(spec->root_factory_pointer_slot);
        if (cap_list.count == 0) continue;
        factory_lists.emplace_back(spec->uhdm_type, cap_list);
        auto& vec = db.factories_[spec->uhdm_type];
        vec.reserve(static_cast<size_t>(cap_list.count));
        for (int32_t i = 0; i < cap_list.count; ++i) {
            UhdmNode* raw = &db.owned_nodes_.emplace_back(spec, 0);
            vec.push_back(raw);
        }
    }

    for (const auto& [uhdm_type, cap_list] : factory_lists) {
        auto& nodes = db.factories_[uhdm_type];
        for (int32_t i = 0; i < cap_list.count; ++i) {
            populate_chain(db, symbols, nodes[static_cast<size_t>(i)], cap_list.read_struct(i));
        }
    }
    return db;
}

void UhdmDatabase::populate_chain(UhdmDatabase& db, const std::vector<std::string>& symbols,
                                  UhdmNode* node, const CapnpStruct& top_struct) {
    CapnpStruct cur = top_struct;
    auto cids = node->spec()->chain_ids;
    auto bases = node->spec()->chain_field_bases;
    auto& values = node->flat_values();

    for (size_t level = 0; level < cids.size(); ++level) {
        const auto* spec = UhdmSchema::by_class_id(cids[level]);
        size_t base = bases[level];
        for (size_t f = 0; f < spec->fields.size(); ++f) {
            const auto& field = spec->fields[f];
            size_t slot = base + f;
            switch (field.kind) {
                case UhdmFieldKind::Symbol:
                    values[slot] = resolve_symbol(symbols, cur.read_u64(field.offset));
                    break;
                case UhdmFieldKind::Bool:
                    values[slot] = cur.read_bool(field.offset);
                    break;
                case UhdmFieldKind::Int64:
                    values[slot] = cur.read_i64(field.offset);
                    break;
                case UhdmFieldKind::UInt64:
                    values[slot] = cur.read_u64(field.offset);
                    break;
                case UhdmFieldKind::UInt32:
                    values[slot] = cur.read_u32(field.offset);
                    break;
                case UhdmFieldKind::UInt16:
                    values[slot] = cur.read_u16(field.offset);
                    break;
                case UhdmFieldKind::ObjRef:
                    if (auto* target = resolve_obj_index(db, cur.read_struct(field.offset)))
                        values[slot] = target;
                    break;
                case UhdmFieldKind::FactoryRef:
                    if (auto* target = resolve_factory_index(db, field.target_uhdm_type, cur.read_u64(field.offset)))
                        values[slot] = target;
                    break;
                case UhdmFieldKind::ObjList: {
                    auto list = cur.read_list(field.offset);
                    if (list.count > 0) {
                        std::vector<UhdmNode*> result;
                        result.reserve(static_cast<size_t>(list.count));
                        for (int32_t k = 0; k < list.count; ++k) {
                            if (auto* target = resolve_obj_index(db, list.read_struct(k)))
                                result.push_back(target);
                        }
                        values[slot] = std::move(result);
                    }
                    break;
                }
                case UhdmFieldKind::FactoryList: {
                    auto list = cur.read_list(field.offset);
                    if (list.count > 0) {
                        std::vector<UhdmNode*> result;
                        result.reserve(static_cast<size_t>(list.count));
                        for (int32_t k = 0; k < list.count; ++k) {
                            if (auto* target = resolve_factory_index(db, field.target_uhdm_type, list.read_u64(k)))
                                result.push_back(target);
                        }
                        values[slot] = std::move(result);
                    }
                    break;
                }
            }
        }
        cur = cur.read_struct(0);
    }

    if (!cur.is_null()) {
        node->uhdm_id = cur.read_u64(UhdmSchema::AnyUhdmIdByteOffset);
        node->parent = resolve_obj_index(db, cur.read_struct(UhdmSchema::AnyVpiParentPtrSlot));
        node->file = resolve_symbol(symbols, cur.read_u64(UhdmSchema::AnyVpiFileByteOffset));
        node->line_no = cur.read_u32(UhdmSchema::AnyVpiLineNoByteOffset);
        node->end_line_no = cur.read_u32(UhdmSchema::AnyVpiEndLineNoByteOffset);
        node->column_no = cur.read_u16(UhdmSchema::AnyVpiColumnNoByteOffset);
        node->end_column_no = cur.read_u16(UhdmSchema::AnyVpiEndColumnNoByteOffset);
    }
}

std::string UhdmDatabase::resolve_symbol(const std::vector<std::string>& symbols, uint64_t raw_id) {
    if (raw_id == 0 || raw_id >= symbols.size()) return {};
    const auto& s = symbols[static_cast<size_t>(raw_id)];
    return s == BadSymbol ? std::string{} : s;
}

UhdmNode* UhdmDatabase::resolve_obj_index(UhdmDatabase& db, const CapnpStruct& obj_index) {
    if (obj_index.is_null()) return nullptr;
    uint64_t one_based = obj_index.read_u64(UhdmSchema::ObjIndexByteOffset);
    if (one_based == 0) return nullptr;
    uint32_t type = obj_index.read_u32(UhdmSchema::ObjTypeByteOffset);
    return resolve_factory_index(db, type, one_based);
}

UhdmNode* UhdmDatabase::resolve_factory_index(UhdmDatabase& db, uint32_t uhdm_type, uint64_t one_based) {
    if (one_based == 0) return nullptr;
    auto it = db.factories_.find(uhdm_type);
    if (it == db.factories_.end()) return nullptr;
    uint64_t zero_based = one_based - 1;
    if (zero_based >= it->second.size())
        throw std::runtime_error("UHDM reference index out of bounds.");
    return it->second[static_cast<size_t>(zero_based)];
}

void UhdmDatabase::save(const std::string& path) const {
    std::filesystem::path p(path);
    if (p.has_parent_path() && !p.parent_path().empty())
        std::filesystem::create_directories(p.parent_path());
    auto bytes = to_packed_bytes();
    std::ofstream out(path, std::ios::binary | std::ios::trunc);
    if (!out) throw std::runtime_error("Could not open UHDM output file: " + path);
    out.write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
}

std::vector<uint8_t> UhdmDatabase::to_packed_bytes() const {
    std::unordered_map<std::string, uint64_t> symbol_map;
    std::vector<std::string> symbol_list;
    symbol_map.reserve(256);
    symbol_list.reserve(256);
    symbol_map.emplace(std::string(BadSymbol), 0ULL);
    symbol_list.emplace_back(BadSymbol);

    auto intern = [&](const std::string& val) -> uint64_t {
        if (val.empty() || val == BadSymbol) return 0ULL;
        auto [it, inserted] = symbol_map.try_emplace(val, static_cast<uint64_t>(symbol_list.size()));
        if (inserted) symbol_list.push_back(val);
        return it->second;
    };

    std::unordered_map<const UhdmNode*, uint64_t> node_index;
    node_index.reserve(owned_nodes_.size());
    for (const auto& [type, list] : factories_) {
        for (size_t i = 0; i < list.size(); ++i)
            node_index.emplace(list[i], static_cast<uint64_t>(i + 1));
    }

    CapnpMessageWriter writer;
    int32_t root_start = writer.allocate_struct(0, UhdmSchema::RootDataWords, UhdmSchema::RootPointerCount);
    writer.set_u32(root_start, 0, version_);
    writer.set_u32(root_start, 4, static_cast<uint32_t>(next_object_id_));

    // Root slot 0: designs (List(ObjIndexType)) for full cross-implementation UHDM compatibility
    if (auto dit = factories_.find(static_cast<uint32_t>(UhdmObjectType::Design));
        dit != factories_.end() && !dit->second.empty()) {
        const auto& dlist = dit->second;
        int32_t d_ptr_word = root_start + UhdmSchema::RootDataWords + UhdmSchema::RootDesignsPointerSlot;
        int32_t d_elem = writer.allocate_composite_struct_list(
            d_ptr_word, static_cast<int32_t>(dlist.size()),
            UhdmSchema::ObjIndexDataWords, UhdmSchema::ObjIndexPointerCount);
        for (size_t i = 0; i < dlist.size(); ++i) {
            int32_t w = d_elem + static_cast<int32_t>(i) * UhdmSchema::ObjIndexDataWords;
            writer.set_u64(w, UhdmSchema::ObjIndexByteOffset, static_cast<uint64_t>(i + 1));
            writer.set_u32(w, UhdmSchema::ObjTypeByteOffset, dlist[i]->spec()->uhdm_type);
        }
    }

    uint64_t stack_raw[64];
    auto write_node_chain = [&](const UhdmNode* node, int32_t struct_start_word) {
        int32_t cur_start = struct_start_word;
        auto cids = node->spec()->chain_ids;
        auto bases = node->spec()->chain_field_bases;
        const auto& values = node->flat_values();

        for (size_t level = 0; level < cids.size(); ++level) {
            const auto* spec = UhdmSchema::by_class_id(cids[level]);
            size_t base = bases[level];
            int32_t ptr_base = cur_start + spec->data_words;

            for (size_t f = 0; f < spec->fields.size(); ++f) {
                const auto& field = spec->fields[f];
                const auto& val = values[base + f];
                if (std::holds_alternative<std::monostate>(val)) continue;

                switch (field.kind) {
                    case UhdmFieldKind::Symbol:
                        writer.set_u64(cur_start, field.offset, intern(std::get<std::string>(val)));
                        break;
                    case UhdmFieldKind::Bool:
                        writer.set_bool(cur_start, field.offset, std::get<bool>(val));
                        break;
                    case UhdmFieldKind::Int64:
                        writer.set_i64(cur_start, field.offset, std::get<int64_t>(val));
                        break;
                    case UhdmFieldKind::UInt64:
                        writer.set_u64(cur_start, field.offset, std::get<uint64_t>(val));
                        break;
                    case UhdmFieldKind::UInt32:
                        writer.set_u32(cur_start, field.offset, std::get<uint32_t>(val));
                        break;
                    case UhdmFieldKind::UInt16:
                        writer.set_u16(cur_start, field.offset, std::get<uint16_t>(val));
                        break;
                    case UhdmFieldKind::ObjRef: {
                        auto* target = std::get<UhdmNode*>(val);
                        if (auto it = node_index.find(target); it != node_index.end()) {
                            int32_t obj_word = writer.allocate_struct(
                                ptr_base + field.offset, UhdmSchema::ObjIndexDataWords, UhdmSchema::ObjIndexPointerCount);
                            writer.set_u64(obj_word, UhdmSchema::ObjIndexByteOffset, it->second);
                            writer.set_u32(obj_word, UhdmSchema::ObjTypeByteOffset, target->spec()->uhdm_type);
                        }
                        break;
                    }
                    case UhdmFieldKind::FactoryRef: {
                        auto* target = std::get<UhdmNode*>(val);
                        if (auto it = node_index.find(target); it != node_index.end())
                            writer.set_u64(cur_start, field.offset, it->second);
                        break;
                    }
                    case UhdmFieldKind::ObjList: {
                        const auto& items = std::get<std::vector<UhdmNode*>>(val);
                        if (!items.empty()) {
                            int32_t elem_start = writer.allocate_composite_struct_list(
                                ptr_base + field.offset, static_cast<int32_t>(items.size()),
                                UhdmSchema::ObjIndexDataWords, UhdmSchema::ObjIndexPointerCount);
                            for (size_t k = 0; k < items.size(); ++k) {
                                auto* target = items[k];
                                if (auto it = node_index.find(target); it != node_index.end()) {
                                    int32_t w = elem_start + static_cast<int32_t>(k) * UhdmSchema::ObjIndexDataWords;
                                    writer.set_u64(w, UhdmSchema::ObjIndexByteOffset, it->second);
                                    writer.set_u32(w, UhdmSchema::ObjTypeByteOffset, target->spec()->uhdm_type);
                                }
                            }
                        }
                        break;
                    }
                    case UhdmFieldKind::FactoryList: {
                        const auto& items = std::get<std::vector<UhdmNode*>>(val);
                        if (!items.empty()) {
                            if (items.size() <= 64) {
                                for (size_t k = 0; k < items.size(); ++k) {
                                    auto it = node_index.find(items[k]);
                                    stack_raw[k] = it != node_index.end() ? it->second : 0ULL;
                                }
                                writer.allocate_u64_list(ptr_base + field.offset, std::span<const uint64_t>(stack_raw, items.size()));
                            } else {
                                std::vector<uint64_t> raw(items.size(), 0ULL);
                                for (size_t k = 0; k < items.size(); ++k) {
                                    if (auto it = node_index.find(items[k]); it != node_index.end())
                                        raw[k] = it->second;
                                }
                                writer.allocate_u64_list(ptr_base + field.offset, raw);
                            }
                        }
                        break;
                    }
                }
            }

            if (level + 1 < cids.size()) {
                const auto* next_spec = UhdmSchema::by_class_id(cids[level + 1]);
                cur_start = writer.allocate_struct(ptr_base, next_spec->data_words, next_spec->pointer_count);
            } else {
                int32_t any_start = writer.allocate_struct(ptr_base, UhdmSchema::AnyDataWords, UhdmSchema::AnyPointerCount);
                writer.set_u64(any_start, UhdmSchema::AnyUhdmIdByteOffset, node->uhdm_id);
                writer.set_u64(any_start, UhdmSchema::AnyVpiFileByteOffset, intern(node->file));
                writer.set_u32(any_start, UhdmSchema::AnyVpiLineNoByteOffset, node->line_no);
                writer.set_u32(any_start, UhdmSchema::AnyVpiEndLineNoByteOffset, node->end_line_no);
                writer.set_u16(any_start, UhdmSchema::AnyVpiColumnNoByteOffset, node->column_no);
                writer.set_u16(any_start, UhdmSchema::AnyVpiEndColumnNoByteOffset, node->end_column_no);
                if (node->parent != nullptr) {
                    if (auto it = node_index.find(node->parent); it != node_index.end()) {
                        int32_t parent_word = writer.allocate_struct(
                            any_start + UhdmSchema::AnyDataWords + UhdmSchema::AnyVpiParentPtrSlot,
                            UhdmSchema::ObjIndexDataWords, UhdmSchema::ObjIndexPointerCount);
                        writer.set_u64(parent_word, UhdmSchema::ObjIndexByteOffset, it->second);
                        writer.set_u32(parent_word, UhdmSchema::ObjTypeByteOffset, node->parent->spec()->uhdm_type);
                    }
                }
            }
        }
    };

    for (int32_t cid : UhdmSchema::concrete_class_ids()) {
        const auto* spec = UhdmSchema::by_class_id(cid);
        if (!spec || spec->root_factory_pointer_slot < 0) continue;
        auto it = factories_.find(spec->uhdm_type);
        if (it == factories_.end() || it->second.empty()) continue;

        const auto& list = it->second;
        int32_t list_ptr_word = root_start + UhdmSchema::RootDataWords + spec->root_factory_pointer_slot;
        int32_t first_elem_word = writer.allocate_composite_struct_list(
            list_ptr_word, static_cast<int32_t>(list.size()), spec->data_words, spec->pointer_count);
        int32_t stride = spec->data_words + spec->pointer_count;
        for (size_t i = 0; i < list.size(); ++i) {
            write_node_chain(list[i], first_elem_word + static_cast<int32_t>(i) * stride);
        }
    }

    int32_t sym_ptr_word = root_start + UhdmSchema::RootDataWords + UhdmSchema::RootSymbolsPointerSlot;
    int32_t sym_list_start = writer.allocate_pointer_list(sym_ptr_word, static_cast<int32_t>(symbol_list.size()));
    for (size_t i = 0; i < symbol_list.size(); ++i)
        writer.write_text(sym_list_start + static_cast<int32_t>(i), symbol_list[i]);

    return writer.to_packed_bytes();
}

std::string UhdmDatabase::dump_summary() const {
    std::ostringstream oss;
    auto dump_scope = [&](auto& self, const UhdmNode* scope, int indent) -> void {
        std::string pad(static_cast<size_t>(indent) * 2, ' ');
        oss << pad << scope->class_name() << " " << scope->name();
        if (!scope->def_name().empty()) oss << " (" << scope->def_name() << ")";
        oss << "\n";
        for (auto* p : scope->many(UhdmVpi::VpiParamAssign)) {
            auto* lhs = p->one(UhdmVpi::VpiLhs);
            auto* rhs = p->one(UhdmVpi::VpiRhs);
            oss << pad << "  param " << (lhs ? lhs->name() : "?")
                << " = " << (rhs ? rhs->get_field_string("VpiValue") : "?") << "\n";
        }
        for (auto* p : scope->many(UhdmVpi::VpiPort)) {
            int64_t dir = p->get_int(UhdmVpi::VpiDirection);
            const char* ds = dir == UhdmVpi::VpiInput ? "input"
                           : dir == UhdmVpi::VpiOutput ? "output"
                           : dir == UhdmVpi::VpiInout ? "inout" : "port";
            oss << pad << "  " << ds << " " << p->name() << "\n";
        }
        for (auto* n : scope->many(UhdmVpi::VpiNet))
            oss << pad << "  net " << n->name() << " [" << n->get_int(UhdmVpi::VpiSize) << "]\n";
        for (auto* v : scope->many(UhdmVpi::VpiVariables))
            oss << pad << "  var " << v->name() << " (" << v->class_name() << ") [" << v->get_int(UhdmVpi::VpiSize) << "]\n";
        for (auto* ca : scope->many(UhdmVpi::VpiContAssign))
            oss << pad << "  cont_assign (" << ca->line_no << ")\n";
        for (auto* pr : scope->many(UhdmVpi::VpiProcess))
            oss << pad << "  process " << pr->class_name() << " (alwaysType=" << pr->get_int(UhdmVpi::VpiAlwaysType) << ")\n";
        for (auto* tf : scope->many(UhdmVpi::VpiTaskFunc))
            oss << pad << "  " << tf->class_name() << " " << tf->name() << "\n";
        for (auto* gsa : scope->many(UhdmVpi::VpiGenScopeArray)) {
            oss << pad << "  gen_scope_array " << gsa->name() << "\n";
            for (auto* gs : gsa->many(UhdmVpi::VpiGenScope))
                self(self, gs, indent + 2);
        }
        for (auto* child : scope->many(UhdmVpi::VpiModule))
            self(self, child, indent + 1);
    };

    for (auto* d : designs()) {
        oss << "design " << d->name() << " (elaborated=" << (d->get_bool(UhdmVpi::VpiElaborated) ? "true" : "false") << ")\n";
        for (auto* top : d->many(UhdmVpi::UhdmtopModules))
            dump_scope(dump_scope, top, 1);
    }
    return oss.str();
}

} // namespace slang::uhdm
