#pragma once

#include <algorithm>
#include <bit>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <memory>
#include <span>
#include <string_view>
#include <type_traits>
#include <utility>
#include <vector>

#include "slang/util/contracts.hpp"

namespace slang::util {

/// Fast bump-pointer slab allocator for trivially-destructible CST nodes, tokens,
/// trivia spans, and synthesized strings. Bulk-freed in O(#slabs) on destruction.
class Arena {
public:
    static constexpr size_t DefaultSlabSize = 64 * 1024;
    static constexpr size_t MaxSlabSize = 1024 * 1024;

    SLANG_STATIC_ASSERT_MSG(std::has_single_bit(DefaultSlabSize) && std::has_single_bit(MaxSlabSize),
                            std::string_view("Arena slab sizes must be powers of two"));

    Arena() = default;
    Arena(const Arena&) = delete;
    Arena& operator=(const Arena&) = delete;
    Arena(Arena&&) noexcept = default;
    Arena& operator=(Arena&&) noexcept = default;

    [[nodiscard]] void* allocate([[maybe_unused]] size_t size,
                                 [[maybe_unused]] size_t align = alignof(std::max_align_t))
        SLANG_PRE(align > 0 && std::has_single_bit(align))
        SLANG_POST(r, size == 0 || r != nullptr)
    {
        if (size == 0)
            return nullptr;

        uintptr_t cur = reinterpret_cast<uintptr_t>(ptr_);
        uintptr_t aligned = (cur + align - 1) & ~(align - 1);
        uintptr_t next = aligned + size;
        if (next <= reinterpret_cast<uintptr_t>(end_)) [[likely]] {
            ptr_ = reinterpret_cast<uint8_t*>(next);
            SLANG_CONTRACT_ASSERT(ptr_ <= end_);
            SLANG_CONTRACT_ASSERT((aligned & (align - 1)) == 0);
            return reinterpret_cast<void*>(aligned);
        }
        return allocate_slow(size, align);
    }

    template<typename T, typename... Args>
    [[nodiscard]] T* emplace(Args&&... args)
        SLANG_POST(r, r != nullptr)
    {
        SLANG_STATIC_ASSERT_MSG(std::is_trivially_destructible_v<T>,
                                std::string_view("Arena objects must be trivially destructible"));
        void* mem = allocate(sizeof(T), alignof(T));
        return ::new (mem) T(std::forward<Args>(args)...);
    }

    template<typename T>
    [[nodiscard]] std::span<T> alloc_array(size_t count) {
        SLANG_STATIC_ASSERT_MSG(std::is_trivially_destructible_v<T>,
                                std::string_view("Arena arrays must hold trivially destructible types"));
        if (count == 0)
            return {};
        T* p = static_cast<T*>(allocate(sizeof(T) * count, alignof(T)));
        std::span<T> out{p, count};
        SLANG_CONTRACT_ASSERT(out.size() == count && out.data() != nullptr);
        return out;
    }

    template<typename T>
    [[nodiscard]] std::span<const T> copy_span(std::span<const T> src) {
        SLANG_STATIC_ASSERT_MSG(std::is_trivially_copyable_v<T>,
                                std::string_view("Arena copy_span requires trivially copyable types"));
        if (src.empty())
            return {};
        T* dst = static_cast<T*>(allocate(sizeof(T) * src.size(), alignof(T)));
        std::memcpy(dst, src.data(), sizeof(T) * src.size());
        std::span<const T> out{dst, src.size()};
        SLANG_CONTRACT_ASSERT(out.size() == src.size() && out.data() != nullptr);
        return out;
    }

    template<typename T>
    [[nodiscard]] std::span<const T> copy_vec(const std::vector<T>& src) {
        return copy_span(std::span<const T>(src.data(), src.size()));
    }

    [[nodiscard]] std::string_view copy_string(std::string_view src) {
        if (src.empty())
            return {};
        char* dst = static_cast<char*>(allocate(src.size(), 1));
        std::memcpy(dst, src.data(), src.size());
        std::string_view out{dst, src.size()};
        SLANG_CONTRACT_ASSERT(out.size() == src.size());
        return out;
    }

    /// Allocates a null-terminated copy of `src` (the returned view excludes the trailing '\0').
    [[nodiscard]] std::string_view copy_string_z(std::string_view src) {
        char* dst = static_cast<char*>(allocate(src.size() + 1, 1));
        if (!src.empty())
            std::memcpy(dst, src.data(), src.size());
        dst[src.size()] = '\0';
        std::string_view out{dst, src.size()};
        SLANG_CONTRACT_ASSERT(out.size() == src.size() && out.data()[out.size()] == '\0');
        return out;
    }

private:
    [[nodiscard]] void* allocate_slow([[maybe_unused]] size_t size, [[maybe_unused]] size_t align)
        SLANG_PRE(size > 0)
        SLANG_PRE(align > 0 && std::has_single_bit(align))
        SLANG_POST(r, r != nullptr)
    {
        size_t next_slab = std::min(next_slab_size_, MaxSlabSize);
        size_t slab_size = std::max(next_slab, size + align);
        if (next_slab_size_ < MaxSlabSize)
            next_slab_size_ = std::min(next_slab_size_ * 2, MaxSlabSize);

        auto slab = std::make_unique<uint8_t[]>(slab_size);
        uint8_t* base = slab.get();
        slabs_.push_back(std::move(slab));

        uintptr_t cur = reinterpret_cast<uintptr_t>(base);
        uintptr_t aligned = (cur + align - 1) & ~(align - 1);
        ptr_ = reinterpret_cast<uint8_t*>(aligned + size);
        end_ = base + slab_size;
        SLANG_CONTRACT_ASSERT(ptr_ <= end_);
        SLANG_CONTRACT_ASSERT((aligned & (align - 1)) == 0);
        return reinterpret_cast<void*>(aligned);
    }

    uint8_t* ptr_ = nullptr;
    uint8_t* end_ = nullptr;
    size_t next_slab_size_ = DefaultSlabSize;
    std::vector<std::unique_ptr<uint8_t[]>> slabs_;
};

} // namespace slang::util
