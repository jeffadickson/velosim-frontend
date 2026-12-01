#pragma once

#include <cstdint>
#include <deque>
#include <memory>
#include <span>
#include <string>
#include <string_view>
#include <unordered_map>
#include <variant>
#include <vector>

#include "slang/uhdm/capnp_wire.hpp"
#include "slang/uhdm/uhdm_schema.g.hpp"
#include "slang/uhdm/uhdm_vpi.g.hpp"
#include "slang/util/contracts.hpp"

namespace slang::uhdm {

class UhdmNode;
class UhdmDatabase;

using UhdmFieldValue = std::variant<
    std::monostate,
    bool,
    int64_t,
    uint64_t,
    uint32_t,
    uint16_t,
    std::string,
    UhdmNode*,
    std::vector<UhdmNode*>>;

/// Clean-room UHDM node across all 208 concrete UHDM classes with flattened single-allocation storage,
/// VPI-compatible traversal (`one`, `many`, `get_int`, `get_string`), and direct named accessors.
class UhdmNode {
public:
    UhdmNode(const UhdmClassSpec* spec, [[maybe_unused]] uint64_t uhdm_id)
        SLANG_PRE(spec != nullptr);

    const UhdmClassSpec* spec() const noexcept { return spec_; }
    std::vector<UhdmFieldValue>& flat_values() noexcept { return values_; }
    const std::vector<UhdmFieldValue>& flat_values() const noexcept { return values_; }

    UhdmObjectType object_type() const noexcept { return static_cast<UhdmObjectType>(spec_->uhdm_type); }
    int32_t vpi_type() const noexcept { return spec_->vpi_type; }
    std::string_view class_name() const noexcept { return spec_->name; }

    uint64_t uhdm_id = 0;
    UhdmNode* parent = nullptr;
    std::string file;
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

    std::string compute_full_name() const;

private:
    const UhdmClassSpec* spec_;
    std::vector<UhdmFieldValue> values_;
};

/// In-memory UHDM database supporting wire-compatible Cap'n Proto `.uhdm` load/save and inspection.
class UhdmDatabase {
public:
    static constexpr std::string_view BadSymbol = "@@BAD_SYMBOL@@";

    uint32_t version() const noexcept { return version_; }

    UhdmNode* create(UhdmObjectType type)
        SLANG_POST(r, r != nullptr && r->uhdm_id > 0);
    std::span<UhdmNode* const> designs() const;
    std::span<UhdmNode* const> get_factory(UhdmObjectType type) const;

    static UhdmDatabase load(const std::string& path,
                             size_t max_unpacked_bytes = CapnpPackedStream::DefaultMaxUnpackedBytes,
                             int64_t traversal_limit_words = CapnpMessageReader::DefaultTraversalLimitWords,
                             int32_t nesting_limit = CapnpMessageReader::DefaultNestingLimit);

    static UhdmDatabase load(std::span<const uint8_t> packed_bytes,
                             size_t max_unpacked_bytes = CapnpPackedStream::DefaultMaxUnpackedBytes,
                             int64_t traversal_limit_words = CapnpMessageReader::DefaultTraversalLimitWords,
                             int32_t nesting_limit = CapnpMessageReader::DefaultNestingLimit);

    void save(const std::string& path) const;
    std::vector<uint8_t> to_packed_bytes() const;

    /// Emits a human-readable hierarchical summary of the elaborated UHDM design(s).
    std::string dump_summary() const;

    void add_elaboration_error(std::string msg) { elaboration_errors_.push_back(std::move(msg)); }
    const std::vector<std::string>& elaboration_errors() const noexcept { return elaboration_errors_; }

private:
    static void populate_chain(UhdmDatabase& db, const std::vector<std::string>& symbols,
                               UhdmNode* node, const CapnpStruct& top_struct);
    static std::string resolve_symbol(const std::vector<std::string>& symbols, uint64_t raw_id);
    static UhdmNode* resolve_obj_index(UhdmDatabase& db, const CapnpStruct& obj_index);
    static UhdmNode* resolve_factory_index(UhdmDatabase& db, uint32_t uhdm_type, uint64_t one_based);

    uint32_t version_ = UhdmVpi::FormatVersion;
    uint64_t next_object_id_ = 0;
    std::deque<UhdmNode> owned_nodes_;
    std::unordered_map<uint32_t, std::vector<UhdmNode*>> factories_;
    std::vector<std::string> elaboration_errors_;
};

} // namespace slang::uhdm
