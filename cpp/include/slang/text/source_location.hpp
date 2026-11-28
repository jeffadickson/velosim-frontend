#pragma once

#include <cstdint>

namespace slang::text {

struct BufferID {
    uint32_t value = 0;

    static constexpr BufferID invalid() noexcept { return BufferID{0}; }
    static constexpr BufferID placeholder() noexcept { return BufferID{0xFFFF'FFFFu}; }

    constexpr bool valid() const noexcept { return value != 0; }
    constexpr bool operator==(const BufferID&) const noexcept = default;
    constexpr auto operator<=>(const BufferID&) const noexcept = default;
};

struct SourceLocation {
    BufferID buffer_id{};
    uint32_t offset = 0;

    static constexpr SourceLocation no_location() noexcept {
        return SourceLocation{BufferID::invalid(), 0};
    }

    constexpr bool valid() const noexcept { return buffer_id.valid(); }
    constexpr explicit operator bool() const noexcept { return valid(); }

    constexpr SourceLocation operator+(uint32_t delta) const noexcept {
        return SourceLocation{buffer_id, offset + delta};
    }

    constexpr SourceLocation operator-(uint32_t delta) const noexcept {
        return SourceLocation{buffer_id, offset >= delta ? offset - delta : 0};
    }

    constexpr bool operator==(const SourceLocation&) const noexcept = default;
};

struct SourceRange {
    SourceLocation start{};
    SourceLocation end{};

    static constexpr SourceRange no_location() noexcept {
        return SourceRange{SourceLocation::no_location(), SourceLocation::no_location()};
    }

    constexpr bool valid() const noexcept { return start.valid() && end.valid(); }
    constexpr bool operator==(const SourceRange&) const noexcept = default;
};

} // namespace slang::text
