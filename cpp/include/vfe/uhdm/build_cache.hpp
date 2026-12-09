#pragma once

#include <cstdint>
#include <future>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

#include "vfe/parsing/lexer_facts.hpp"

namespace vfe::uhdm {

/// One hashed input (source or transitively included header) recorded in a cache manifest.
struct UhdmCacheDep {
    std::string path;
    uint64_t size = 0;
    int64_t mtime_ns = 0;
    std::string sha256;
};

/// Everything besides file contents that influences the generated UHDM.
struct UhdmCacheKey {
    std::string top_module;
    parsing::LanguageVersion language_version = parsing::LanguageVersion::V1800_2017;
    bool single_unit = false;
    std::vector<std::string> input_files;
    std::vector<std::string> include_dirs;
    std::vector<std::string> predefines;
    std::vector<std::string> undefines;
    std::unordered_map<std::string, int64_t> param_overrides;
};

/// Content-hashed "skip identical" cache for `--uhdm` outputs (parity with the C# and Rust frontends).
/// A sidecar manifest records the option digest, the output hash and the SHA-256 of every source/include read.
/// Hits are verified in parallel; on misses dependency hashing runs concurrently with elaboration.
class UhdmBuildCache {
public:
    static std::string sha256_hex(std::string_view data);
    static std::string sha256_file_hex(const std::string& path);
    static std::string get_manifest_path(std::string_view uhdm_path);
    static std::string compute_options_digest(const UhdmCacheKey& key);

    /// True only when the output and every recorded input still hash identically and options match.
    static bool try_check_hit(const std::string& uhdm_path, const UhdmCacheKey& key);

    /// Starts hashing all dependencies on background threads so it overlaps elaboration.
    static std::future<std::vector<UhdmCacheDep>> begin_hash_dependencies(std::vector<std::string> canonical_paths);

    /// Writes the sidecar manifest atomically; failures are swallowed so a good compile is never broken.
    static void save_manifest(const std::string& uhdm_path, const UhdmCacheKey& key,
                              std::future<std::vector<UhdmCacheDep>>& dep_future);
};

} // namespace vfe::uhdm
