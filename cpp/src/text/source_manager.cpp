#include "slang/text/source_manager.hpp"

#include <algorithm>
#include <filesystem>
#include <fstream>

#include "slang/util/contracts.hpp"
#include "slang/util/simd.hpp"

namespace fs = std::filesystem;

namespace slang::text {

namespace {

uint32_t compute_line_number(const std::vector<uint32_t>& offsets, uint32_t offset) noexcept {
    auto it = std::upper_bound(offsets.begin(), offsets.end(), offset);
    if (it == offsets.begin())
        return 1;
    return static_cast<uint32_t>(it - offsets.begin());
}

std::optional<std::string> read_file_bytes(const fs::path& p) {
    std::ifstream in(p, std::ios::binary | std::ios::ate);
    if (!in) return std::nullopt;
    auto sz = in.tellg();
    if (sz < 0) return std::nullopt;
    std::string content(static_cast<size_t>(sz), '\0');
    in.seekg(0);
    if (sz > 0 && !in.read(content.data(), sz))
        return std::nullopt;
    return content;
}

} // namespace

const std::vector<uint32_t>& FileBufferInfo::get_line_offsets() const {
    if (!line_offsets_computed) {
        line_offsets = SourceManager::compute_line_offsets(*data);
        line_offsets_computed = true;
    }
    return line_offsets;
}

SourceManager::SourceManager() {
    buffers_.reserve(16);
    buffers_.emplace_back(InvalidBufferInfo{});
}

void SourceManager::add_user_directory(std::string path) {
    include_dirs_.push_back(std::move(path));
}

void SourceManager::add_system_directory(std::string path) {
    system_include_dirs_.push_back(std::move(path));
}

SourceBuffer SourceManager::assign_text(std::string text) {
    return assign_text_with_name("<source>", std::move(text));
}

SourceBuffer SourceManager::assign_text_with_name(std::string name, std::string text) {
    auto sp = std::make_shared<const std::string>(std::move(text));
    return assign_buffer_internal(std::move(name), {}, std::move(sp), SourceLocation::no_location());
}

std::optional<SourceBuffer> SourceManager::read_source(std::string_view path) {
    std::error_code ec;
    fs::path p(path);
    fs::path canon = fs::weakly_canonical(p, ec);
    std::string canon_str = ec ? p.string() : canon.string();

    auto it = file_cache_.find(canon_str);
    std::shared_ptr<const std::string> data;
    if (it != file_cache_.end()) {
        data = it->second;
    } else {
        auto content = read_file_bytes(p);
        if (!content) return std::nullopt;
        data = std::make_shared<const std::string>(std::move(*content));
        file_cache_.emplace(canon_str, data);
    }

    std::string dir = canon.has_parent_path() ? canon.parent_path().string() : std::string{};
    return assign_buffer_internal(std::string(path), std::move(dir), std::move(data),
                                  SourceLocation::no_location());
}

std::optional<SourceBuffer> SourceManager::read_header(std::string_view path,
                                                       SourceLocation included_from,
                                                       bool is_system_path) {
    std::error_code ec;
    fs::path p(path);
    std::optional<fs::path> resolved;

    if (p.is_absolute() && fs::exists(p, ec)) {
        resolved = p;
    } else {
        if (!is_system_path) {
            auto orig = get_fully_original_loc(included_from);
            if (const auto* fi = std::get_if<FileBufferInfo>(&get_entry(orig.buffer_id));
                fi && !fi->directory.empty()) {
                fs::path cand = fs::path(fi->directory) / p;
                if (fs::exists(cand, ec))
                    resolved = cand;
            }
            if (!resolved) {
                for (const auto& dir : include_dirs_) {
                    fs::path cand = fs::path(dir) / p;
                    if (fs::exists(cand, ec)) {
                        resolved = cand;
                        break;
                    }
                }
            }
        }
        if (!resolved) {
            for (const auto& dir : system_include_dirs_) {
                fs::path cand = fs::path(dir) / p;
                if (fs::exists(cand, ec)) {
                    resolved = cand;
                    break;
                }
            }
        }
        if (!resolved && fs::exists(p, ec))
            resolved = p;
    }

    if (!resolved)
        return std::nullopt;

    fs::path canon = fs::weakly_canonical(*resolved, ec);
    std::string canon_str = ec ? resolved->string() : canon.string();

    auto it = file_cache_.find(canon_str);
    std::shared_ptr<const std::string> data;
    if (it != file_cache_.end()) {
        data = it->second;
    } else {
        auto content = read_file_bytes(*resolved);
        if (!content) return std::nullopt;
        data = std::make_shared<const std::string>(std::move(*content));
        file_cache_.emplace(canon_str, data);
    }

    std::string dir = canon.has_parent_path() ? canon.parent_path().string() : std::string{};
    return assign_buffer_internal(resolved->string(), std::move(dir), std::move(data), included_from);
}

SourceBuffer SourceManager::assign_buffer_internal(std::string name, std::string directory,
                                                   std::shared_ptr<const std::string> data,
                                                   SourceLocation include_loc) {
    BufferID id{static_cast<uint32_t>(buffers_.size())};
    if (include_loc.valid())
        has_includes_ = true;
    total_source_length_ += data->size();
    std::string_view view = *data;
    buffers_.emplace_back(FileBufferInfo{
        std::move(name),
        std::move(directory),
        std::move(data),
        include_loc,
        {},
        false,
        {},
    });
    return SourceBuffer{view, id};
}

BufferID SourceManager::create_expansion_source(SourceLocation original_loc,
                                                SourceRange expansion_range,
                                                std::string macro_name,
                                                bool is_from_arg) {
    has_macros_ = true;
    BufferID id{static_cast<uint32_t>(buffers_.size())};
    buffers_.emplace_back(ExpansionBufferInfo{
        original_loc,
        expansion_range,
        std::move(macro_name),
        is_from_arg,
    });
    return id;
}

void SourceManager::add_line_directive(SourceLocation loc, uint32_t line_num,
                                       std::string name, uint8_t level) {
    uint32_t raw_line = get_raw_line_number(loc);
    if (loc.buffer_id.value < buffers_.size()) {
        if (auto* fi = std::get_if<FileBufferInfo>(&buffers_[loc.buffer_id.value])) {
            fi->line_directives.push_back(LineDirectiveInfo{line_num, raw_line, std::move(name), level});
        }
    }
}

const BufferEntry& SourceManager::get_entry(BufferID id) const noexcept {
    if (id.value < buffers_.size())
        return buffers_[id.value];
    return buffers_[0];
}

std::optional<std::string_view> SourceManager::get_source_text(BufferID id) const noexcept {
    if (const auto* fi = std::get_if<FileBufferInfo>(&get_entry(id)))
        return std::string_view(*fi->data);
    return std::nullopt;
}

std::string_view SourceManager::get_raw_file_name(BufferID id) const noexcept {
    const auto& entry = get_entry(id);
    if (const auto* fi = std::get_if<FileBufferInfo>(&entry))
        return fi->name;
    if (std::holds_alternative<ExpansionBufferInfo>(entry))
        return "<macro>";
    return "<unknown>";
}

std::string_view SourceManager::get_file_name(SourceLocation loc) const {
    auto orig = get_fully_expanded_loc(loc);
    if (const auto* fi = std::get_if<FileBufferInfo>(&get_entry(orig.buffer_id))) {
        uint32_t raw_line = compute_line_number(fi->get_line_offsets(), orig.offset);
        for (size_t i = fi->line_directives.size(); i-- > 0;) {
            const auto& ld = fi->line_directives[i];
            if (ld.line_of_directive < raw_line && !ld.name.empty())
                return ld.name;
        }
        return fi->name;
    }
    return "<unknown>";
}

uint32_t SourceManager::get_raw_line_number(SourceLocation loc) const {
    if (const auto* fi = std::get_if<FileBufferInfo>(&get_entry(loc.buffer_id)))
        return compute_line_number(fi->get_line_offsets(), loc.offset);
    return 0;
}

uint32_t SourceManager::get_line_number(SourceLocation loc) const {
    auto orig = get_fully_expanded_loc(loc);
    if (const auto* fi = std::get_if<FileBufferInfo>(&get_entry(orig.buffer_id))) {
        uint32_t raw_line = compute_line_number(fi->get_line_offsets(), orig.offset);
        for (size_t i = fi->line_directives.size(); i-- > 0;) {
            const auto& ld = fi->line_directives[i];
            if (ld.line_of_directive < raw_line)
                return ld.line_in_file + (raw_line - ld.line_of_directive - 1);
        }
        return raw_line;
    }
    return 0;
}

uint32_t SourceManager::get_column_number(SourceLocation loc) const {
    auto orig = get_fully_expanded_loc(loc);
    if (const auto* fi = std::get_if<FileBufferInfo>(&get_entry(orig.buffer_id))) {
        const auto& offsets = fi->get_line_offsets();
        uint32_t line = compute_line_number(offsets, orig.offset);
        if (line > 0 && line <= offsets.size()) {
            uint32_t start = offsets[line - 1];
            return (orig.offset >= start ? orig.offset - start : 0) + 1;
        }
    }
    return 0;
}

std::optional<std::string_view> SourceManager::get_line_text(SourceLocation loc) const {
    auto orig = get_fully_expanded_loc(loc);
    if (const auto* fi = std::get_if<FileBufferInfo>(&get_entry(orig.buffer_id))) {
        const auto& offsets = fi->get_line_offsets();
        uint32_t line = compute_line_number(offsets, orig.offset);
        if (line > 0 && line <= offsets.size()) {
            size_t start = offsets[line - 1];
            size_t end = line < offsets.size() ? offsets[line] : fi->data->size();
            std::string_view sv(fi->data->data() + start, end - start);
            while (!sv.empty() && (sv.back() == '\n' || sv.back() == '\r'))
                sv.remove_suffix(1);
            return sv;
        }
    }
    return std::nullopt;
}

SourceLocation SourceManager::get_original_loc(SourceLocation loc) const noexcept {
    if (const auto* e = std::get_if<ExpansionBufferInfo>(&get_entry(loc.buffer_id)))
        return e->original_loc + loc.offset;
    return loc;
}

SourceLocation SourceManager::get_expansion_loc(SourceLocation loc) const noexcept {
    if (const auto* e = std::get_if<ExpansionBufferInfo>(&get_entry(loc.buffer_id)))
        return e->expansion_range.start;
    return loc;
}

SourceLocation SourceManager::get_fully_original_loc(SourceLocation loc) const noexcept {
    if (!has_macros_) return loc;
    while (is_macro_loc(loc))
        loc = get_original_loc(loc);
    return loc;
}

SourceLocation SourceManager::get_fully_expanded_loc(SourceLocation loc) const noexcept {
    if (!has_macros_) return loc;
    while (is_macro_loc(loc))
        loc = get_expansion_loc(loc);
    return loc;
}

std::vector<uint32_t> SourceManager::compute_line_offsets(std::string_view text) {
    std::vector<uint32_t> offsets;
    offsets.reserve(std::max<size_t>(64, text.size() / 32));
    offsets.push_back(0);
    const char* p = text.data();
    const size_t n = text.size();
    for (size_t i = 0; i < n;) {
        i = util::simd_find_newline(p, i, n);
        if (i >= n) break;
        if (p[i] == '\n') {
            i++;
            offsets.push_back(static_cast<uint32_t>(i));
        } else {
            // '\r' (optionally followed by '\n')
            i += (i + 1 < n && p[i + 1] == '\n') ? 2 : 1;
            offsets.push_back(static_cast<uint32_t>(i));
        }
    }
    SLANG_CONTRACT_ASSERT(!offsets.empty() && offsets[0] == 0);
    return offsets;
}

} // namespace slang::text
