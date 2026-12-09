#pragma once

#include <cstdint>
#include <memory>
#include <optional>
#include <string>
#include <string_view>
#include <unordered_map>
#include <variant>
#include <vector>

#include "vfe/text/source_location.hpp"

namespace vfe::text {

struct SourceBuffer {
    std::string_view data;
    BufferID id;
};

struct LineDirectiveInfo {
    uint32_t line_in_file = 0;
    uint32_t line_of_directive = 0;
    std::string name;
    uint8_t level = 0;
};

struct FileBufferInfo {
    std::string name;
    std::string directory;
    std::shared_ptr<const std::string> data;
    SourceLocation include_loc;
    mutable std::vector<uint32_t> line_offsets;
    mutable bool line_offsets_computed = false;
    std::vector<LineDirectiveInfo> line_directives;

    const std::vector<uint32_t>& get_line_offsets() const;
};

struct ExpansionBufferInfo {
    SourceLocation original_loc;
    SourceRange expansion_range;
    std::string macro_name;
    bool is_from_arg = false;
};

struct InvalidBufferInfo {};

using BufferEntry = std::variant<InvalidBufferInfo, FileBufferInfo, ExpansionBufferInfo>;

/// Manages source buffers, include search paths, lazy line/column lookup,
/// `line directives, and macro expansion chains.
class SourceManager {
public:
    SourceManager();

    bool has_macros() const noexcept { return has_macros_; }
    bool has_includes() const noexcept { return has_includes_; }
    bool has_expansions() const noexcept { return has_macros_ || has_includes_; }
    size_t total_source_length() const noexcept { return total_source_length_; }

    /// Canonical paths of every source file and transitively included header read so far.
    std::vector<std::string> loaded_file_paths() const {
        std::vector<std::string> paths;
        paths.reserve(file_cache_.size());
        for (const auto& kv : file_cache_) paths.push_back(kv.first);
        return paths;
    }

    void add_user_directory(std::string path);
    void add_system_directory(std::string path);

    SourceBuffer assign_text(std::string text);
    SourceBuffer assign_text_with_name(std::string name, std::string text);

    std::optional<SourceBuffer> read_source(std::string_view path);
    std::optional<SourceBuffer> read_header(std::string_view path, SourceLocation included_from,
                                            bool is_system_path);

    BufferID create_expansion_source(SourceLocation original_loc, SourceRange expansion_range,
                                     std::string macro_name, bool is_from_arg);

    void add_line_directive(SourceLocation loc, uint32_t line_num, std::string name, uint8_t level);

    const BufferEntry& get_entry(BufferID id) const noexcept;
    std::optional<std::string_view> get_source_text(BufferID id) const noexcept;
    std::string_view get_raw_file_name(BufferID id) const noexcept;
    std::string_view get_file_name(SourceLocation loc) const;

    uint32_t get_raw_line_number(SourceLocation loc) const;
    uint32_t get_line_number(SourceLocation loc) const;
    uint32_t get_column_number(SourceLocation loc) const;
    std::optional<std::string_view> get_line_text(SourceLocation loc) const;

    bool is_file_loc(SourceLocation loc) const noexcept {
        return std::holds_alternative<FileBufferInfo>(get_entry(loc.buffer_id));
    }

    bool is_macro_loc(SourceLocation loc) const noexcept {
        return has_macros_ && std::holds_alternative<ExpansionBufferInfo>(get_entry(loc.buffer_id));
    }

    bool is_included_file_loc(SourceLocation loc) const noexcept {
        if (!has_includes_) return false;
        const auto* fi = std::get_if<FileBufferInfo>(&get_entry(loc.buffer_id));
        return fi && fi->include_loc.valid();
    }

    bool is_preprocessed_loc(SourceLocation loc) const noexcept {
        return (has_macros_ || has_includes_) && (is_macro_loc(loc) || is_included_file_loc(loc));
    }

    SourceLocation get_original_loc(SourceLocation loc) const noexcept;
    SourceLocation get_expansion_loc(SourceLocation loc) const noexcept;
    SourceLocation get_fully_original_loc(SourceLocation loc) const noexcept;
    SourceLocation get_fully_expanded_loc(SourceLocation loc) const noexcept;

    static std::vector<uint32_t> compute_line_offsets(std::string_view text);

private:
    SourceBuffer assign_buffer_internal(std::string name, std::string directory,
                                        std::shared_ptr<const std::string> data,
                                        SourceLocation include_loc);

    std::vector<BufferEntry> buffers_;
    std::vector<std::string> include_dirs_;
    std::vector<std::string> system_include_dirs_;
    std::unordered_map<std::string, std::shared_ptr<const std::string>> file_cache_;
    bool has_macros_ = false;
    bool has_includes_ = false;
    size_t total_source_length_ = 0;
};

} // namespace vfe::text
