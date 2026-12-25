#include "vfe/uhdm/build_cache.hpp"

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <thread>

#if defined(_WIN32)
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <process.h>
#include <windows.h>
#else
#include <unistd.h>
#endif

namespace vfe::uhdm {

namespace {

namespace fs = std::filesystem;

constexpr std::string_view kMagic = "vfe.cache.v1";

// ---- SHA-256 (FIPS 180-4) ----------------------------------------------------------------
constexpr std::array<uint32_t, 64> kK = {
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
    0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
    0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
    0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2};

constexpr uint32_t rotr(uint32_t x, int n) { return (x >> n) | (x << (32 - n)); }

class Sha256 {
public:
    Sha256() = default;

    void update(const uint8_t* data, size_t len) {
        total_ += len;
        while (len > 0) {
            size_t take = std::min(len, buf_.size() - used_);
            std::memcpy(buf_.data() + used_, data, take);
            used_ += take;
            data += take;
            len -= take;
            if (used_ == buf_.size()) {
                block(buf_.data());
                used_ = 0;
            }
        }
    }

    std::string finish_hex() {
        const uint64_t bits = total_ * 8;
        uint8_t pad = 0x80;
        update(&pad, 1);
        uint8_t zero = 0;
        while (used_ != 56) update(&zero, 1);
        std::array<uint8_t, 8> len_be{};
        for (int i = 0; i < 8; ++i) len_be[static_cast<size_t>(i)] = static_cast<uint8_t>(bits >> (56 - 8 * i));
        update(len_be.data(), 8);
        static constexpr char kHex[] = "0123456789abcdef";
        std::string out;
        out.reserve(64);
        for (uint32_t word : h_) {
            for (int shift = 28; shift >= 0; shift -= 4) out.push_back(kHex[(word >> shift) & 0xF]);
        }
        return out;
    }

private:
    void block(const uint8_t* p) {
        std::array<uint32_t, 64> w{};
        for (size_t i = 0; i < 16; ++i) {
            w[i] = (uint32_t(p[i * 4]) << 24) | (uint32_t(p[i * 4 + 1]) << 16) | (uint32_t(p[i * 4 + 2]) << 8) |
                   uint32_t(p[i * 4 + 3]);
        }
        for (size_t i = 16; i < 64; ++i) {
            uint32_t s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >> 3);
            uint32_t s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }
        uint32_t a = h_[0], b = h_[1], c = h_[2], d = h_[3], e = h_[4], f = h_[5], g = h_[6], h = h_[7];
        for (size_t i = 0; i < 64; ++i) {
            uint32_t S1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25);
            uint32_t ch = (e & f) ^ (~e & g);
            uint32_t t1 = h + S1 + ch + kK[i] + w[i];
            uint32_t S0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22);
            uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
            uint32_t t2 = S0 + maj;
            h = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
        }
        h_[0] += a; h_[1] += b; h_[2] += c; h_[3] += d; h_[4] += e; h_[5] += f; h_[6] += g; h_[7] += h;
    }

    std::array<uint32_t, 8> h_ = {0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a,
                                  0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19};
    std::array<uint8_t, 64> buf_{};
    size_t used_ = 0;
    uint64_t total_ = 0;
};

// ---- helpers -----------------------------------------------------------------------------
std::string canon(const std::string& p) {
    std::error_code ec;
    auto abs = fs::absolute(fs::path(p), ec);
    if (ec) return p;
    return abs.lexically_normal().string();
}

int64_t mtime_ns(const std::string& p) {
    std::error_code ec;
    auto ft = fs::last_write_time(fs::path(p), ec);
    if (ec) return 0;
    return std::chrono::duration_cast<std::chrono::nanoseconds>(ft.time_since_epoch()).count();
}

std::string tool_fingerprint() {
    std::string exe;
#if defined(_WIN32)
    char buf[MAX_PATH * 4] = {};
    DWORD n = GetModuleFileNameA(nullptr, buf, static_cast<DWORD>(sizeof(buf)));
    if (n > 0 && n < sizeof(buf)) exe.assign(buf, n);
#else
    std::error_code ec;
    auto p = fs::read_symlink("/proc/self/exe", ec);
    if (!ec) exe = p.string();
#endif
    if (exe.empty()) return "unknown";
    std::error_code size_ec;
    auto size = fs::file_size(fs::path(exe), size_ec);
    return exe + "|" + std::to_string(size_ec ? 0 : static_cast<uint64_t>(size)) + "|" + std::to_string(mtime_ns(exe));
}

int current_pid() {
#if defined(_WIN32)
    return _getpid();
#else
    return static_cast<int>(getpid());
#endif
}

unsigned worker_count(size_t items) {
    unsigned hw = std::max(1u, std::thread::hardware_concurrency());
    return static_cast<unsigned>(std::min<size_t>(items, hw));
}

/// Runs fn(i) for i in [0, n) on a small pool; fn must be thread safe.
template <class Fn>
void parallel_for(size_t n, Fn fn) {
    if (n == 0) return;
    if (n == 1) {
        fn(size_t{0});
        return;
    }
    std::atomic<size_t> cursor{0};
    {
        // Not std::jthread: libc++ only provides it as an experimental feature before version 20.
        struct Workers : std::vector<std::thread> {
            ~Workers() { for (auto& worker : *this) worker.join(); }
        } workers;
        unsigned count = worker_count(n);
        workers.reserve(count);
        for (unsigned t = 0; t < count; ++t) {
            workers.emplace_back([&]() {
                for (;;) {
                    size_t i = cursor.fetch_add(1, std::memory_order_relaxed);
                    if (i >= n) return;
                    fn(i);
                }
            });
        }
    }
}

std::vector<std::string> split(const std::string& s, char sep, size_t max_parts) {
    std::vector<std::string> out;
    size_t start = 0;
    while (out.size() + 1 < max_parts) {
        size_t pos = s.find(sep, start);
        if (pos == std::string::npos) break;
        out.push_back(s.substr(start, pos - start));
        start = pos + 1;
    }
    out.push_back(s.substr(start));
    return out;
}

bool parse_u64(const std::string& s, uint64_t& out) {
    if (s.empty()) return false;
    uint64_t v = 0;
    for (char c : s) {
        if (c < '0' || c > '9') return false;
        v = v * 10 + static_cast<uint64_t>(c - '0');
    }
    out = v;
    return true;
}

bool parse_i64(const std::string& s, int64_t& out) {
    if (s.empty()) return false;
    bool neg = s[0] == '-';
    uint64_t mag = 0;
    if (!parse_u64(neg ? s.substr(1) : s, mag)) return false;
    out = neg ? -static_cast<int64_t>(mag) : static_cast<int64_t>(mag);
    return true;
}

} // namespace

std::string UhdmBuildCache::sha256_hex(std::string_view data) {
    Sha256 h;
    h.update(reinterpret_cast<const uint8_t*>(data.data()), data.size());
    return h.finish_hex();
}

std::string UhdmBuildCache::sha256_file_hex(const std::string& path) {
    std::ifstream in(path, std::ios::binary);
    if (!in) throw std::runtime_error("cannot open " + path);
    Sha256 h;
    std::array<char, 1 << 16> buf{};
    while (in) {
        in.read(buf.data(), static_cast<std::streamsize>(buf.size()));
        auto got = in.gcount();
        if (got > 0) h.update(reinterpret_cast<const uint8_t*>(buf.data()), static_cast<size_t>(got));
    }
    return h.finish_hex();
}

std::string UhdmBuildCache::get_manifest_path(std::string_view uhdm_path) {
    return std::string(uhdm_path) + ".vfe_cache";
}

std::string UhdmBuildCache::compute_options_digest(const UhdmCacheKey& key) {
    std::string s;
    s.append(kMagic).append("\n");
    s.append(tool_fingerprint()).append("\n");
    s.append("top=").append(key.top_module).append("\n");
    s.append("std=").append(std::to_string(static_cast<int>(key.language_version))).append("\n");
    s.append("single=").append(key.single_unit ? "1" : "0").append("\n");
    for (const auto& f : key.input_files) s.append("file=").append(canon(f)).append("\n");
    for (const auto& d : key.include_dirs) s.append("inc=").append(canon(d)).append("\n");
    for (const auto& d : key.predefines) s.append("def=").append(d).append("\n");
    for (const auto& d : key.undefines) s.append("undef=").append(d).append("\n");
    std::vector<std::string> names;
    names.reserve(key.param_overrides.size());
    for (const auto& kv : key.param_overrides) names.push_back(kv.first);
    std::sort(names.begin(), names.end());
    for (const auto& n : names) s.append("param=").append(n).append("=").append(std::to_string(key.param_overrides.at(n))).append("\n");
    return sha256_hex(s);
}

bool UhdmBuildCache::try_check_hit(const std::string& uhdm_path, const UhdmCacheKey& key) {
    try {
        const std::string manifest = get_manifest_path(uhdm_path);
        std::error_code ec;
        if (!fs::exists(fs::path(uhdm_path), ec) || !fs::exists(fs::path(manifest), ec)) return false;

        std::ifstream in(manifest, std::ios::binary);
        if (!in) return false;
        std::vector<std::string> lines;
        for (std::string line; std::getline(in, line);) {
            if (!line.empty() && line.back() == '\r') line.pop_back();
            if (!line.empty()) lines.push_back(std::move(line));
        }
        if (lines.size() < 3 || lines[0] != kMagic) return false;

        std::string options;
        bool have_output = false;
        uint64_t out_size = 0;
        std::string out_sha;
        std::vector<UhdmCacheDep> deps;
        for (size_t i = 1; i < lines.size(); ++i) {
            const std::string& line = lines[i];
            if (line.starts_with("options=")) {
                options = line.substr(8);
            } else if (line.starts_with("output=")) {
                auto p = split(line.substr(7), '|', 3);
                int64_t mt = 0;
                if (p.size() != 3 || !parse_u64(p[0], out_size) || !parse_i64(p[1], mt)) return false;
                out_sha = p[2];
                have_output = true;
            } else if (line.starts_with("dep=")) {
                auto p = split(line.substr(4), '|', 4);
                UhdmCacheDep d;
                if (p.size() != 4 || !parse_u64(p[0], d.size) || !parse_i64(p[1], d.mtime_ns)) return false;
                d.sha256 = p[2];
                d.path = p[3];
                deps.push_back(std::move(d));
            }
        }
        if (options.empty() || !have_output || deps.empty()) return false;
        if (options != compute_options_digest(key)) return false;

        auto sz = fs::file_size(fs::path(uhdm_path), ec);
        if (ec || static_cast<uint64_t>(sz) != out_size) return false;
        if (sha256_file_hex(uhdm_path) != out_sha) return false;

        std::atomic<bool> miss{false};
        parallel_for(deps.size(), [&](size_t i) {
            if (miss.load(std::memory_order_relaxed)) return;
            try {
                const auto& d = deps[i];
                std::error_code e2;
                if (!fs::exists(fs::path(d.path), e2)) { miss = true; return; }
                auto fsz = fs::file_size(fs::path(d.path), e2);
                if (e2 || static_cast<uint64_t>(fsz) != d.size) { miss = true; return; }
                if (sha256_file_hex(d.path) != d.sha256) miss = true;
            } catch (...) {
                miss = true;
            }
        });
        return !miss.load();
    } catch (...) {
        return false;
    }
}

std::future<std::vector<UhdmCacheDep>> UhdmBuildCache::begin_hash_dependencies(std::vector<std::string> canonical_paths) {
    std::sort(canonical_paths.begin(), canonical_paths.end());
    canonical_paths.erase(std::unique(canonical_paths.begin(), canonical_paths.end()), canonical_paths.end());
    return std::async(std::launch::async, [paths = std::move(canonical_paths)]() {
        std::vector<UhdmCacheDep> results(paths.size());
        std::atomic<bool> failed{false};
        parallel_for(paths.size(), [&](size_t i) {
            try {
                std::error_code ec;
                auto sz = fs::file_size(fs::path(paths[i]), ec);
                if (ec) { failed = true; return; }
                results[i] = UhdmCacheDep{paths[i], static_cast<uint64_t>(sz), mtime_ns(paths[i]), sha256_file_hex(paths[i])};
            } catch (...) {
                failed = true;
            }
        });
        if (failed.load()) results.clear();
        return results;
    });
}

void UhdmBuildCache::save_manifest(const std::string& uhdm_path, const UhdmCacheKey& key,
                                   std::future<std::vector<UhdmCacheDep>>& dep_future) {
    std::string tmp;
    try {
        auto deps = dep_future.get();
        std::error_code ec;
        if (deps.empty() || !fs::exists(fs::path(uhdm_path), ec)) return;
        auto out_size = fs::file_size(fs::path(uhdm_path), ec);
        if (ec) return;
        std::string text;
        text.append(kMagic).append("\n");
        text.append("options=").append(compute_options_digest(key)).append("\n");
        text.append("output=").append(std::to_string(static_cast<uint64_t>(out_size))).append("|")
            .append(std::to_string(mtime_ns(uhdm_path))).append("|").append(sha256_file_hex(uhdm_path)).append("\n");
        for (const auto& d : deps) {
            text.append("dep=").append(std::to_string(d.size)).append("|").append(std::to_string(d.mtime_ns)).append("|")
                .append(d.sha256).append("|").append(d.path).append("\n");
        }
        const std::string manifest = get_manifest_path(uhdm_path);
        std::ostringstream tid;
        tid << std::this_thread::get_id();
        tmp = manifest + "." + std::to_string(current_pid()) + "." + tid.str() + ".tmp";
        {
            std::ofstream out(tmp, std::ios::binary | std::ios::trunc);
            if (!out) return;
            out.write(text.data(), static_cast<std::streamsize>(text.size()));
            if (!out) { out.close(); fs::remove(fs::path(tmp), ec); return; }
        }
        fs::rename(fs::path(tmp), fs::path(manifest), ec);
        if (ec) {
            // Windows rename fails when the target exists on some filesystems; replace explicitly.
            fs::remove(fs::path(manifest), ec);
            ec.clear();
            fs::rename(fs::path(tmp), fs::path(manifest), ec);
        }
        if (ec) fs::remove(fs::path(tmp), ec);
    } catch (...) {
        if (!tmp.empty()) {
            std::error_code ec;
            fs::remove(fs::path(tmp), ec);
        }
    }
}

} // namespace vfe::uhdm
