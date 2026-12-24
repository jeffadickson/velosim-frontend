#include "vfe/uhdm/uhdm_graph.hpp"

#include <algorithm>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <stdexcept>
#include <unordered_set>

namespace vfe::uhdm {

// ============================================================================
// UhdmNode
// ============================================================================

UhdmNode::UhdmNode(const UhdmClassSpec* spec, [[maybe_unused]] uint64_t id)
    : uhdm_id(id), spec_(spec) {
    if (spec->total_field_count > 255) throw std::logic_error("UHDM class has too many fields.");
}

UhdmNode::UhdmNode(const UhdmNode& other)
    : uhdm_id(other.uhdm_id), parent(other.parent), file(other.file), line_no(other.line_no),
      end_line_no(other.end_line_no), column_no(other.column_no), end_column_no(other.end_column_no),
      spec_(other.spec_) {
    for (const auto& from : other.slots()) {
        auto value = from.value_;
        if (from.kind_ == UhdmSlot::Kind::OwnText) value.text = new std::string(*value.text);
        else if (from.kind_ == UhdmSlot::Kind::List) value.list = new std::vector<UhdmNode*>(*value.list);
        auto& slot = reset_slot(from.field_);
        slot.value_ = value;
        slot.kind_ = from.kind_;
    }
}

UhdmNode::~UhdmNode() {
    for (size_t i = 0; i < slot_count_; ++i) slots_[i].clear();
}

UhdmSlot& UhdmNode::reset_slot(size_t field) {
    size_t at = 0;
    while (at < slot_count_ && slots_[at].field_ < field) ++at;
    if (at < slot_count_ && slots_[at].field_ == field) {
        slots_[at].clear();
        return slots_[at];
    }
    if (slot_count_ == slot_capacity_) {
        // Most nodes have few fields, and loading adds them in order.
        const size_t capacity = slot_capacity_ < 4 ? slot_capacity_ + 2u : std::min<size_t>(slot_capacity_ * 2u, 255);
        auto larger = std::make_unique<UhdmSlot[]>(capacity);
        std::copy_n(slots_.get(), slot_count_, larger.get());
        slots_ = std::move(larger);
        slot_capacity_ = static_cast<uint8_t>(capacity);
    }
    std::copy_backward(slots_.get() + at, slots_.get() + slot_count_, slots_.get() + slot_count_ + 1);
    ++slot_count_;
    slots_[at] = UhdmSlot{};
    slots_[at].field_ = static_cast<uint8_t>(field);
    return slots_[at];
}

int32_t UhdmNode::field_position(std::string_view field_name) const {
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const int32_t idx = UhdmSchema::by_class_id(cids[i])->find_field_index(field_name);
        if (idx >= 0) return static_cast<int32_t>(bases[i]) + idx;
    }
    return -1;
}

UhdmNode* UhdmNode::one(int32_t vpi_relation) const {
    if (vpi_relation == UhdmVpi::VpiParent) return parent;
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        if (const auto* rel = c->find_vpi_rel(vpi_relation); rel && rel->single_field_index >= 0) {
            const auto* slot = find_slot(static_cast<size_t>(bases[i]) + static_cast<size_t>(rel->single_field_index));
            if (slot && slot->node()) return slot->node();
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
            const auto* slot = find_slot(static_cast<size_t>(bases[i]) + static_cast<size_t>(rel->vector_field_index));
            if (slot && slot->kind_ == UhdmSlot::Kind::List) return *slot->value_.list;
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
        if (idx < 0) continue;
        const auto* slot = find_slot(static_cast<size_t>(bases[i]) + static_cast<size_t>(idx));
        return slot ? slot->number() : 0;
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
            const auto* slot = find_slot(static_cast<size_t>(bases[i]) + static_cast<size_t>(idx));
            if (const auto* text = slot ? slot->text() : nullptr) value = *text;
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
    const int32_t at = field_position(field_name);
    const auto* slot = at < 0 ? nullptr : find_slot(static_cast<size_t>(at));
    const auto* text = slot ? slot->text() : nullptr;
    return text ? *text : std::string{};
}

int64_t UhdmNode::get_field_int(std::string_view field_name) const {
    const int32_t at = field_position(field_name);
    const auto* slot = at < 0 ? nullptr : find_slot(static_cast<size_t>(at));
    return slot ? slot->number() : 0;
}

UhdmNode* UhdmNode::get_field_ref(std::string_view field_name) const {
    const int32_t at = field_position(field_name);
    const auto* slot = at < 0 ? nullptr : find_slot(static_cast<size_t>(at));
    return slot ? slot->node() : nullptr;
}

std::span<UhdmNode* const> UhdmNode::get_field_list(std::string_view field_name) const {
    const int32_t at = field_position(field_name);
    const auto* slot = at < 0 ? nullptr : find_slot(static_cast<size_t>(at));
    if (!slot || slot->kind_ != UhdmSlot::Kind::List) return {};
    return *slot->value_.list;
}

UhdmNode* UhdmNode::set_string(std::string_view field_name, std::string value) {
    const int32_t at = field_position(field_name);
    if (at < 0)
        throw std::invalid_argument("UHDM class '" + std::string(class_name()) +
                                    "' has no string field '" + std::string(field_name) + "'.");
    auto text = std::make_unique<const std::string>(std::move(value));
    auto& slot = reset_slot(static_cast<size_t>(at));
    slot.value_.text = text.release();
    slot.kind_ = UhdmSlot::Kind::OwnText;
    return this;
}

UhdmNode* UhdmNode::set_int(std::string_view field_name, int64_t value) {
    auto cids = spec_->chain_ids;
    auto bases = spec_->chain_field_bases;
    for (size_t i = 0; i < cids.size(); ++i) {
        const auto* c = UhdmSchema::by_class_id(cids[i]);
        int32_t idx = c->find_field_index(field_name);
        if (idx < 0) continue;
        switch (c->fields[static_cast<size_t>(idx)].kind) {
            case UhdmFieldKind::Bool:   value = value != 0; break;
            case UhdmFieldKind::UInt32: value = static_cast<uint32_t>(value); break;
            case UhdmFieldKind::UInt16: value = static_cast<uint16_t>(value); break;
            default: break;
        }
        reset_slot(static_cast<size_t>(bases[i]) + static_cast<size_t>(idx)).value_.number = value;
        return this;
    }
    throw std::invalid_argument("UHDM class '" + std::string(class_name()) +
                                "' has no integer field '" + std::string(field_name) + "'.");
}

UhdmNode* UhdmNode::set_ref(std::string_view field_name, UhdmNode* target) {
    const int32_t at = field_position(field_name);
    if (at < 0)
        throw std::invalid_argument("UHDM class '" + std::string(class_name()) +
                                    "' has no reference field '" + std::string(field_name) + "'.");
    auto& slot = reset_slot(static_cast<size_t>(at));
    if (target) {
        slot.value_.node = target;
        slot.kind_ = UhdmSlot::Kind::Node;
    }
    return this;
}

UhdmNode* UhdmNode::add_list_ref(std::string_view field_name, UhdmNode* target) {
    if (!target) throw std::invalid_argument("Cannot add null UhdmNode to list field.");
    const int32_t at = field_position(field_name);
    if (at < 0)
        throw std::invalid_argument("UHDM class '" + std::string(class_name()) +
                                    "' has no list reference field '" + std::string(field_name) + "'.");
    if (const auto* slot = find_slot(static_cast<size_t>(at)); slot && slot->kind_ == UhdmSlot::Kind::List) {
        slot->value_.list->push_back(target);
        return this;
    }
    auto list = std::make_unique<std::vector<UhdmNode*>>(1, target);
    auto& slot = reset_slot(static_cast<size_t>(at));
    slot.value_.list = list.release();
    slot.kind_ = UhdmSlot::Kind::List;
    return this;
}

bool UhdmNode::replace_list_ref(std::string_view field_name, size_t index, UhdmNode* target) {
    const int32_t at = field_position(field_name);
    const auto* slot = at < 0 ? nullptr : find_slot(static_cast<size_t>(at));
    if (!slot || slot->kind_ != UhdmSlot::Kind::List || index >= slot->value_.list->size()) return false;
    (*slot->value_.list)[index] = target;
    return true;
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

UhdmDatabase UhdmDatabase::load(const std::string& path, std::optional<uint64_t> max_unpacked_bytes,
                                std::optional<int64_t> traversal_limit_words, int32_t nesting_limit) {
    std::ifstream in(path, std::ios::binary | std::ios::ate);
    if (!in) throw std::runtime_error("Could not open UHDM file: " + path);
    auto sz = in.tellg();
    in.seekg(0, std::ios::beg);
    std::vector<uint8_t> bytes(static_cast<size_t>(sz));
    if (sz > 0) in.read(reinterpret_cast<char*>(bytes.data()), sz);
    return load(bytes, max_unpacked_bytes, traversal_limit_words, nesting_limit);
}

UhdmDatabase UhdmDatabase::load(std::span<const uint8_t> packed_bytes, std::optional<uint64_t> max_unpacked_bytes,
                                std::optional<int64_t> traversal_limit_words, int32_t nesting_limit) {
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
    db.symbols_ = std::make_unique<std::vector<std::string>>(static_cast<size_t>(sym_list.count));
    for (int32_t i = 0; i < sym_list.count; ++i)
        (*db.symbols_)[static_cast<size_t>(i)] = sym_list.read_text(i);
    std::vector<UhdmFileName> files(db.symbols_->size()); // By symbol, filled as they are used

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
            populate_chain(db, files, nodes[static_cast<size_t>(i)], cap_list.read_struct(i));
        }
    }
    return db;
}

void UhdmDatabase::populate_chain(UhdmDatabase& db, std::vector<UhdmFileName>& files,
                                  UhdmNode* node, const CapnpStruct& top_struct) {
    CapnpStruct cur = top_struct;
    auto cids = node->spec()->chain_ids;
    auto bases = node->spec()->chain_field_bases;
    using Kind = UhdmSlot::Kind;

    for (size_t level = 0; level < cids.size(); ++level) {
        const auto* spec = UhdmSchema::by_class_id(cids[level]);
        size_t base = bases[level];
        const auto store = [&](size_t f, Kind kind, UhdmSlot::Value value) {
            auto& slot = node->reset_slot(base + f);
            slot.value_ = value;
            slot.kind_ = kind;
        };
        // A field that is not set reads as zero, so zeros take no slot.
        const auto store_number = [&](size_t f, int64_t number) {
            if (number != 0) store(f, Kind::Number, {.number = number});
        };
        const auto store_list = [&](size_t f, std::vector<UhdmNode*>&& nodes) {
            auto list = std::make_unique<std::vector<UhdmNode*>>(std::move(nodes));
            auto& slot = node->reset_slot(base + f);
            slot.value_.list = list.release();
            slot.kind_ = Kind::List;
        };
        for (size_t f = 0; f < spec->fields.size(); ++f) {
            const auto& field = spec->fields[f];
            switch (field.kind) {
                case UhdmFieldKind::Symbol:
                    if (const auto* text = db.resolve_symbol(cur.read_u64(field.offset))) store(f, Kind::SharedText, {.text = text});
                    break;
                case UhdmFieldKind::Bool:
                    store_number(f, cur.read_bool(field.offset));
                    break;
                case UhdmFieldKind::Int64:
                    store_number(f, cur.read_i64(field.offset));
                    break;
                case UhdmFieldKind::UInt64:
                    store_number(f, static_cast<int64_t>(cur.read_u64(field.offset)));
                    break;
                case UhdmFieldKind::UInt32:
                    store_number(f, cur.read_u32(field.offset));
                    break;
                case UhdmFieldKind::UInt16:
                    store_number(f, cur.read_u16(field.offset));
                    break;
                case UhdmFieldKind::ObjRef:
                    if (auto* target = resolve_obj_index(db, cur.read_struct(field.offset)))
                        store(f, Kind::Node, {.node = target});
                    break;
                case UhdmFieldKind::FactoryRef:
                    if (auto* target = resolve_factory_index(db, field.target_uhdm_type, cur.read_u64(field.offset)))
                        store(f, Kind::Node, {.node = target});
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
                        store_list(f, std::move(result));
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
                        store_list(f, std::move(result));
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
        const uint64_t file = cur.read_u64(UhdmSchema::AnyVpiFileByteOffset);
        if (const auto* name = db.resolve_symbol(file)) {
            auto& shared = files[static_cast<size_t>(file)];
            if (shared.empty()) shared = *name;
            node->file = shared;
        }
        node->line_no = cur.read_u32(UhdmSchema::AnyVpiLineNoByteOffset);
        node->end_line_no = cur.read_u32(UhdmSchema::AnyVpiEndLineNoByteOffset);
        node->column_no = cur.read_u16(UhdmSchema::AnyVpiColumnNoByteOffset);
        node->end_column_no = cur.read_u16(UhdmSchema::AnyVpiEndColumnNoByteOffset);
    }
}

const std::string* UhdmDatabase::resolve_symbol(uint64_t raw_id) const {
    if (raw_id == 0 || raw_id >= symbols_->size()) return nullptr;
    const auto& s = (*symbols_)[static_cast<size_t>(raw_id)];
    return s.empty() || s == BadSymbol ? nullptr : &s;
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

        for (size_t level = 0; level < cids.size(); ++level) {
            const auto* spec = UhdmSchema::by_class_id(cids[level]);
            size_t base = bases[level];
            int32_t ptr_base = cur_start + spec->data_words;

            for (size_t f = 0; f < spec->fields.size(); ++f) {
                const auto& field = spec->fields[f];
                const auto* slot = node->find_slot(base + f);
                if (!slot) continue;

                switch (field.kind) {
                    case UhdmFieldKind::Symbol:
                        writer.set_u64(cur_start, field.offset, intern(slot->text() ? *slot->text() : std::string{}));
                        break;
                    case UhdmFieldKind::Bool:
                        writer.set_bool(cur_start, field.offset, slot->number() != 0);
                        break;
                    case UhdmFieldKind::Int64:
                        writer.set_i64(cur_start, field.offset, slot->number());
                        break;
                    case UhdmFieldKind::UInt64:
                        writer.set_u64(cur_start, field.offset, static_cast<uint64_t>(slot->number()));
                        break;
                    case UhdmFieldKind::UInt32:
                        writer.set_u32(cur_start, field.offset, static_cast<uint32_t>(slot->number()));
                        break;
                    case UhdmFieldKind::UInt16:
                        writer.set_u16(cur_start, field.offset, static_cast<uint16_t>(slot->number()));
                        break;
                    case UhdmFieldKind::ObjRef: {
                        auto* target = slot->node();
                        if (auto it = node_index.find(target); it != node_index.end()) {
                            int32_t obj_word = writer.allocate_struct(
                                ptr_base + field.offset, UhdmSchema::ObjIndexDataWords, UhdmSchema::ObjIndexPointerCount);
                            writer.set_u64(obj_word, UhdmSchema::ObjIndexByteOffset, it->second);
                            writer.set_u32(obj_word, UhdmSchema::ObjTypeByteOffset, target->spec()->uhdm_type);
                        }
                        break;
                    }
                    case UhdmFieldKind::FactoryRef: {
                        auto* target = slot->node();
                        if (auto it = node_index.find(target); it != node_index.end())
                            writer.set_u64(cur_start, field.offset, it->second);
                        break;
                    }
                    case UhdmFieldKind::ObjList: {
                        const auto items = slot->links();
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
                        const auto items = slot->links();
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

} // namespace vfe::uhdm
