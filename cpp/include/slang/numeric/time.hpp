#pragma once

#include <cstdint>
#include <optional>
#include <string_view>

namespace slang::numeric {

enum class TimeUnit : uint8_t {
    Seconds,
    Milliseconds,
    Microseconds,
    Nanoseconds,
    Picoseconds,
    Femtoseconds,
};

enum class TimeScaleMagnitude : uint8_t {
    One = 1,
    Ten = 10,
    Hundred = 100,
};

struct TimeScaleValue {
    TimeUnit unit = TimeUnit::Nanoseconds;
    TimeScaleMagnitude magnitude = TimeScaleMagnitude::One;

    constexpr bool operator==(const TimeScaleValue&) const noexcept = default;
};

struct TimeScale {
    TimeScaleValue base{};
    TimeScaleValue precision{};

    constexpr bool operator==(const TimeScale&) const noexcept = default;
};

inline constexpr std::string_view to_string(TimeUnit unit) noexcept {
    switch (unit) {
        case TimeUnit::Seconds: return "s";
        case TimeUnit::Milliseconds: return "ms";
        case TimeUnit::Microseconds: return "us";
        case TimeUnit::Nanoseconds: return "ns";
        case TimeUnit::Picoseconds: return "ps";
        case TimeUnit::Femtoseconds: return "fs";
    }
    return "s";
}

inline constexpr std::optional<TimeUnit> parse_time_unit(std::string_view s) noexcept {
    if (s == "s") return TimeUnit::Seconds;
    if (s == "ms") return TimeUnit::Milliseconds;
    if (s == "us") return TimeUnit::Microseconds;
    if (s == "ns") return TimeUnit::Nanoseconds;
    if (s == "ps") return TimeUnit::Picoseconds;
    if (s == "fs") return TimeUnit::Femtoseconds;
    return std::nullopt;
}

inline constexpr std::optional<TimeScaleMagnitude> parse_time_magnitude(uint64_t v) noexcept {
    switch (v) {
        case 1: return TimeScaleMagnitude::One;
        case 10: return TimeScaleMagnitude::Ten;
        case 100: return TimeScaleMagnitude::Hundred;
        default: return std::nullopt;
    }
}

} // namespace slang::numeric
