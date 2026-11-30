#pragma once

#include <algorithm>
#include <array>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <ostream>
#include <string>
#include <string_view>
#include <vector>

#include "slang/util/contracts.hpp"
#include "slang/util/simd.hpp"

namespace slang::text {

/// Zero-dependency, high-throughput UTF-8 JSON writer supporting both direct
/// 64 KB buffered FILE*/ostream streaming and in-memory string construction.
class FastJsonWriter {
public:
    static constexpr size_t DefaultStreamBufferSize = 65536;

    explicit FastJsonWriter(bool pretty = false, size_t initial_capacity = 4096)
        : pretty_(pretty), stream_(nullptr) {
        buf_.resize(std::max<size_t>(initial_capacity, 256));
    }

    explicit FastJsonWriter(std::ostream* out, bool pretty = false,
                            size_t buffer_size = DefaultStreamBufferSize)
        : pretty_(pretty), stream_(out) {
        buf_.resize(std::max<size_t>(buffer_size, 4096));
    }

    ~FastJsonWriter() { flush(); }

    FastJsonWriter(const FastJsonWriter&) = delete;
    FastJsonWriter& operator=(const FastJsonWriter&) = delete;

    void flush() {
        if (stream_ && pos_ > 0) {
            stream_->write(buf_.data(), static_cast<std::streamsize>(pos_));
            pos_ = 0;
        }
    }

    std::string_view view() const noexcept { return {buf_.data(), pos_}; }

    std::string str() const { return std::string(buf_.data(), pos_); }

    void write_start_object() {
        if (need_comma_)
            write_comma_sep();
        else if (in_array_ && pretty_)
            write_newline_indent();
        write_char('{');
        push_container(false);
    }

    void write_end_object()
        SLANG_PRE(depth_ > 0 && !in_array_)
    {
        bool had_items = need_comma_;
        pop_container();
        if (pretty_ && had_items)
            write_newline_indent();
        write_char('}');
        need_comma_ = true;
    }

    void write_start_array() {
        if (need_comma_)
            write_comma_sep();
        else if (in_array_ && pretty_)
            write_newline_indent();
        write_char('[');
        push_container(true);
    }

    void write_end_array()
        SLANG_PRE(depth_ > 0 && in_array_)
    {
        bool had_items = need_comma_;
        pop_container();
        if (pretty_ && had_items)
            write_newline_indent();
        write_char(']');
        need_comma_ = true;
    }

    /// Writes a known-clean ASCII property name (`"name":` or `"name": `).
    void write_raw_property_name(std::string_view name) {
        if (need_comma_)
            write_comma_sep();
        else if (pretty_ && depth_ > 0)
            write_newline_indent();
        size_t need = name.size() + 4;
        ensure(need);
        char* p = buf_.data() + pos_;
        *p++ = '"';
        if (!name.empty()) {
            std::memcpy(p, name.data(), name.size());
            p += name.size();
        }
        *p++ = '"';
        *p++ = ':';
        if (pretty_)
            *p++ = ' ';
        pos_ = static_cast<size_t>(p - buf_.data());
        SLANG_CONTRACT_ASSERT(pos_ <= buf_.size());
        need_comma_ = false;
    }

    /// Writes a known-clean property name + pre-quoted UTF-8 value in one fast path.
    void write_raw_property_prequoted(std::string_view name, std::string_view prequoted_value) {
        if (need_comma_)
            write_comma_sep();
        else if (pretty_ && depth_ > 0)
            write_newline_indent();
        size_t need = name.size() + prequoted_value.size() + 4;
        ensure(need);
        char* p = buf_.data() + pos_;
        *p++ = '"';
        if (!name.empty()) {
            std::memcpy(p, name.data(), name.size());
            p += name.size();
        }
        *p++ = '"';
        *p++ = ':';
        if (pretty_)
            *p++ = ' ';
        if (!prequoted_value.empty()) {
            std::memcpy(p, prequoted_value.data(), prequoted_value.size());
            p += prequoted_value.size();
        }
        pos_ = static_cast<size_t>(p - buf_.data());
        SLANG_CONTRACT_ASSERT(pos_ <= buf_.size());
        need_comma_ = true;
    }

    void write_raw_property_escaped(std::string_view name, std::string_view value) {
        write_raw_property_name(name);
        write_quoted_string(value);
        need_comma_ = true;
    }

    void write_bool_true(std::string_view name) {
        write_raw_property_prequoted(name, "true");
    }

    void write_prequoted_value(std::string_view prequoted_value) {
        if (need_comma_)
            write_comma_sep();
        else if (in_array_ && pretty_)
            write_newline_indent();
        write_raw(prequoted_value);
        need_comma_ = true;
    }

    void write_escaped_value(std::string_view value) {
        if (need_comma_)
            write_comma_sep();
        else if (in_array_ && pretty_)
            write_newline_indent();
        write_quoted_string(value);
        need_comma_ = true;
    }

    void write_quoted_string(std::string_view s) {
        const char* data = s.data();
        const size_t len = s.size();
        ensure(len + 2);
        char* dst = buf_.data() + pos_;
        *dst++ = '"';
        size_t first_esc = util::simd_find_json_escape(data, 0, len);
        if (first_esc > 0) {
            std::memcpy(dst, data, first_esc);
            dst += first_esc;
        }
        if (first_esc < len) [[unlikely]] {
            pos_ = static_cast<size_t>(dst - buf_.data());
            write_escaped_remainder(s, first_esc);
            return;
        }
        *dst++ = '"';
        pos_ = static_cast<size_t>(dst - buf_.data());
        SLANG_CONTRACT_ASSERT(pos_ <= buf_.size());
    }

    void write_newline() { write_char('\n'); }

private:
    static constexpr auto kSpaces = []() constexpr {
        std::array<char, 128> a{};
        for (char& c : a) c = ' ';
        return a;
    }();

    static constexpr auto kNeedsEscape = []() constexpr {
        std::array<uint8_t, 256> t{};
        for (int i = 0; i < 0x20; i++) t[i] = 1;
        t['"'] = 1;
        t['\\'] = 1;
        return t;
    }();

    void ensure(size_t extra) {
        if (pos_ + extra <= buf_.size()) [[likely]]
            return;
        ensure_slow(extra);
    }

    [[gnu::noinline]] void ensure_slow(size_t extra) {
        if (stream_) {
            flush();
            if (extra <= buf_.size())
                return;
        }
        size_t new_cap = std::max(buf_.size() * 2, pos_ + extra + 1024);
        buf_.resize(new_cap);
    }

    void write_char(char c) {
        ensure(1);
        buf_[pos_++] = c;
    }

    void write_raw(std::string_view s) {
        if (s.empty()) return;
        ensure(s.size());
        std::memcpy(buf_.data() + pos_, s.data(), s.size());
        pos_ += s.size();
    }

    void write_newline_indent() {
        size_t spaces = depth_ * 2;
        ensure(1 + spaces);
        buf_[pos_++] = '\n';
        while (spaces > 0) {
            size_t chunk = std::min(spaces, kSpaces.size());
            std::memcpy(buf_.data() + pos_, kSpaces.data(), chunk);
            pos_ += chunk;
            spaces -= chunk;
        }
    }

    void write_comma_sep() {
        if (!pretty_) {
            write_char(',');
            return;
        }
        size_t spaces = depth_ * 2;
        ensure(2 + spaces);
        buf_[pos_++] = ',';
        buf_[pos_++] = '\n';
        while (spaces > 0) {
            size_t chunk = std::min(spaces, kSpaces.size());
            std::memcpy(buf_.data() + pos_, kSpaces.data(), chunk);
            pos_ += chunk;
            spaces -= chunk;
        }
    }

    void push_container(bool is_arr) {
        if (depth_ >= is_array_stack_.size())
            is_array_stack_.resize(depth_ * 2 + 16, 0);
        is_array_stack_[depth_] = is_arr ? 1 : 0;
        depth_++;
        in_array_ = is_arr;
        need_comma_ = false;
    }

    void pop_container() {
        if (depth_ > 0) depth_--;
        in_array_ = depth_ > 0 && is_array_stack_[depth_ - 1] != 0;
    }

    [[gnu::noinline]] void write_escaped_remainder(std::string_view s, size_t start) {
        static constexpr char kHex[] = "0123456789abcdef";
        const char* data = s.data();
        const size_t len = s.size();
        size_t last = start;
        for (size_t i = start; i < len; i++) {
            uint8_t uc = static_cast<uint8_t>(data[i]);
            if (kNeedsEscape[uc]) {
                if (i > last)
                    write_raw({data + last, i - last});
                switch (uc) {
                    case '"':  write_raw("\\\""); break;
                    case '\\': write_raw("\\\\"); break;
                    case '\b': write_raw("\\b"); break;
                    case '\f': write_raw("\\f"); break;
                    case '\n': write_raw("\\n"); break;
                    case '\r': write_raw("\\r"); break;
                    case '\t': write_raw("\\t"); break;
                    default: {
                        ensure(6);
                        char* p = buf_.data() + pos_;
                        p[0] = '\\';
                        p[1] = 'u';
                        p[2] = '0';
                        p[3] = '0';
                        p[4] = kHex[(uc >> 4) & 0xF];
                        p[5] = kHex[uc & 0xF];
                        pos_ += 6;
                        break;
                    }
                }
                last = i + 1;
            }
        }
        if (last < len)
            write_raw({data + last, len - last});
        write_char('"');
    }

    bool pretty_ = false;
    std::ostream* stream_ = nullptr;
    std::vector<char> buf_;
    size_t pos_ = 0;
    size_t depth_ = 0;
    bool in_array_ = false;
    bool need_comma_ = false;
    std::vector<uint8_t> is_array_stack_{std::vector<uint8_t>(64, 0)};
};

} // namespace slang::text
