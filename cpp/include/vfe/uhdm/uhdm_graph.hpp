#pragma once

#include <cstdint>
#include <deque>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <unordered_map>
#include <utility>
#include <vector>

#include "vfe/uhdm/capnp_wire.hpp"
#include "vfe/uhdm/uhdm_schema.g.hpp"
#include "vfe/uhdm/uhdm_vpi.g.hpp"
#include "vfe/util/contracts.hpp"

namespace vfe::uhdm {

class UhdmNode;
class UhdmDatabase;

/// The name of a source file. Nodes from the same file share one string.
class UhdmFileName {
public:
    UhdmFileName() = default;
    UhdmFileName(const char* name) : UhdmFileName(std::string(name)) {}
    explicit UhdmFileName(std::string name)
        : name_(name.empty() ? nullptr : std::make_shared<const std::string>(std::move(name))) {}
    UhdmFileName& operator=(std::string name) { return *this = UhdmFileName(std::move(name)); }
    UhdmFileName& operator=(const char* name) { return *this = UhdmFileName(name); }

    const std::string& str() const noexcept {
        static const std::string none;
        return name_ ? *name_ : none;
    }
    operator const std::string&() const noexcept { return str(); }
    bool empty() const noexcept { return !name_; }

    friend bool operator==(const UhdmFileName& a, const UhdmFileName& b) noexcept { return a.name_ == b.name_ || a.str() == b.str(); }
    friend bool operator==(const UhdmFileName& a, std::string_view b) noexcept { return a.str() == b; }
    friend bool operator==(const UhdmFileName& a, const char* b) noexcept { return a.str() == b; }
    friend std::string operator+(const UhdmFileName& a, std::string_view b) { return a.str() + std::string(b); }
    friend std::string operator+(std::string a, const UhdmFileName& b) { return std::move(a) + b.str(); }

private:
    std::shared_ptr<const std::string> name_;
};

/// A field that has been set on a node, 16 bytes. A large design has tens of millions of them.
class UhdmSlot {
public:
    /// The field's position in the flattened layout of the node's class.
    size_t field() const noexcept { return field_; }
    /// The node or nodes that the field refers to. Empty for a number or a text.
    std::span<UhdmNode* const> links() const noexcept {
        if (kind_ == Kind::Node) return {&value_.node, 1};
        if (kind_ == Kind::List) return *value_.list;
        return {};
    }

private:
    friend class UhdmNode;
    friend class UhdmDatabase;
    // SharedText belongs to the database's symbol table, OwnText and List to the node.
    enum class Kind : uint8_t { Number, SharedText, OwnText, Node, List };
    union Value {
        int64_t number;
        const std::string* text;
        UhdmNode* node;
        std::vector<UhdmNode*>* list;
    };

    void clear() noexcept {
        if (kind_ == Kind::OwnText) delete value_.text;
        else if (kind_ == Kind::List) delete value_.list;
        kind_ = Kind::Number;
        value_.number = 0;
    }
    int64_t number() const noexcept { return kind_ == Kind::Number ? value_.number : 0; }
    const std::string* text() const noexcept {
        return kind_ == Kind::SharedText || kind_ == Kind::OwnText ? value_.text : nullptr;
    }
    UhdmNode* node() const noexcept { return kind_ == Kind::Node ? value_.node : nullptr; }

    Value value_{};
    uint8_t field_ = 0;
    Kind kind_ = Kind::Number;
};

/// Clean-room UHDM node across all 208 concrete UHDM classes that stores only the fields that are set,
/// VPI-compatible traversal (`one`, `many`, `get_int`, `get_string`), and direct named accessors.
class UhdmNode {
public:
    UhdmNode(const UhdmClassSpec* spec, [[maybe_unused]] uint64_t uhdm_id)
        VFE_PRE(spec != nullptr);
    /// The copy refers to the same nodes, and must not outlive the original's database.
    UhdmNode(const UhdmNode& other);
    UhdmNode& operator=(const UhdmNode&) = delete;
    ~UhdmNode();

    const UhdmClassSpec* spec() const noexcept { return spec_; }

    /// The fields that are set, in field order. A number or text may be missing here when it is zero or empty.
    std::span<const UhdmSlot> slots() const noexcept { return {slots_.get(), slot_count_}; }
    /// The nodes that one field of the flattened layout refers to.
    std::span<UhdmNode* const> links(size_t field) const noexcept {
        const UhdmSlot* slot = find_slot(field);
        return slot ? slot->links() : std::span<UhdmNode* const>{};
    }

    UhdmObjectType object_type() const noexcept { return static_cast<UhdmObjectType>(spec_->uhdm_type); }
    int32_t vpi_type() const noexcept { return spec_->vpi_type; }
    std::string_view class_name() const noexcept { return spec_->name; }

    uint64_t uhdm_id = 0;
    UhdmNode* parent = nullptr;
    UhdmFileName file;
    uint32_t line_no = 0;
    uint32_t end_line_no = 0;
    uint16_t column_no = 0;
    uint16_t end_column_no = 0;

    std::string name() const { return get_string(UhdmVpi::VpiName); }
    std::string def_name() const { return get_string(UhdmVpi::VpiDefName); }
    std::string full_name() const { return get_string(UhdmVpi::VpiFullName); }

    UhdmNode* one(int32_t vpi_relation) const;
    std::span<UhdmNode* const> many(int32_t vpi_relation) const;
    int64_t get_int(int32_t vpi_property) const;
    bool get_bool(int32_t vpi_property) const { return get_int(vpi_property) != 0; }
    std::string get_string(int32_t vpi_property) const;

    std::string get_field_string(std::string_view field_name) const;
    int64_t get_field_int(std::string_view field_name) const;
    bool get_field_bool(std::string_view field_name) const { return get_field_int(field_name) != 0; }
    UhdmNode* get_field_ref(std::string_view field_name) const;
    std::span<UhdmNode* const> get_field_list(std::string_view field_name) const;

    UhdmNode* set_string(std::string_view field_name, std::string value);
    UhdmNode* set_int(std::string_view field_name, int64_t value);
    UhdmNode* set_bool(std::string_view field_name, bool value) { return set_int(field_name, value ? 1 : 0); }
    UhdmNode* set_ref(std::string_view field_name, UhdmNode* target);
    UhdmNode* add_list_ref(std::string_view field_name, UhdmNode* target);
    /// Puts another node in the place of one element of a list. False when there is no such element.
    bool replace_list_ref(std::string_view field_name, size_t index, UhdmNode* target);

    std::string compute_full_name() const;

private:
    friend class UhdmDatabase;

    const UhdmSlot* find_slot(size_t field) const noexcept {
        for (const auto& slot : slots())
            if (slot.field_ >= field) return slot.field_ == field ? &slot : nullptr;
        return nullptr;
    }
    /// The field's slot, emptied, and added if needed.
    UhdmSlot& reset_slot(size_t field);
    /// The field's position in the flattened layout, or -1.
    int32_t field_position(std::string_view field_name) const;

    const UhdmClassSpec* spec_;
    std::unique_ptr<UhdmSlot[]> slots_;
    uint8_t slot_count_ = 0;
    uint8_t slot_capacity_ = 0;
};

/// In-memory UHDM database supporting wire-compatible Cap'n Proto `.uhdm` load/save and inspection.
class UhdmDatabase {
public:
    static constexpr std::string_view BadSymbol = "@@BAD_SYMBOL@@";

    uint32_t version() const noexcept { return version_; }

    UhdmNode* create(UhdmObjectType type)
        VFE_POST(r, r != nullptr && r->uhdm_id > 0);
    std::span<UhdmNode* const> designs() const;
    std::span<UhdmNode* const> get_factory(UhdmObjectType type) const;

    static UhdmDatabase load(const std::string& path,
                             std::optional<uint64_t> max_unpacked_bytes = {},
                             std::optional<int64_t> traversal_limit_words = {},
                             int32_t nesting_limit = CapnpMessageReader::DefaultNestingLimit);

    static UhdmDatabase load(std::span<const uint8_t> packed_bytes,
                             std::optional<uint64_t> max_unpacked_bytes = {},
                             std::optional<int64_t> traversal_limit_words = {},
                             int32_t nesting_limit = CapnpMessageReader::DefaultNestingLimit);

    void save(const std::string& path) const;
    std::vector<uint8_t> to_packed_bytes() const;

    /// Emits a human-readable hierarchical summary of the elaborated UHDM design(s).
    std::string dump_summary() const;

    void add_elaboration_error(std::string msg) { elaboration_errors_.push_back(std::move(msg)); }
    const std::vector<std::string>& elaboration_errors() const noexcept { return elaboration_errors_; }

private:
    static void populate_chain(UhdmDatabase& db, std::vector<UhdmFileName>& files,
                               UhdmNode* node, const CapnpStruct& top_struct);
    const std::string* resolve_symbol(uint64_t raw_id) const;
    static UhdmNode* resolve_obj_index(UhdmDatabase& db, const CapnpStruct& obj_index);
    static UhdmNode* resolve_factory_index(UhdmDatabase& db, uint32_t uhdm_type, uint64_t one_based);

    uint32_t version_ = UhdmVpi::FormatVersion;
    uint64_t next_object_id_ = 0;
    std::unique_ptr<std::vector<std::string>> symbols_; // Texts that the nodes of a loaded graph point to
    std::deque<UhdmNode> owned_nodes_;
    std::unordered_map<uint32_t, std::vector<UhdmNode*>> factories_;
    std::vector<std::string> elaboration_errors_;
};

} // namespace vfe::uhdm
