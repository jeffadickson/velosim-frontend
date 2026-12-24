#pragma once

#include <span>
#include <string>
#include <unordered_map>
#include <vector>

#include "vfe/syntax/syntax_tree.hpp"
#include "vfe/uhdm/uhdm_graph.hpp"

namespace vfe::uhdm {

struct ElaborationOptions {
    /// Explicit top module name. If empty, auto-detects uninstantiated top module(s).
    std::string top_module;
    /// Top-module parameter overrides (e.g. from `-G NAME=VAL` / `--param NAME=VAL`).
    std::unordered_map<std::string, int64_t> param_overrides;
    /// Maximum module instantiation / generate recursion depth.
    int32_t max_depth = 64;
    /// Maximum iterations for a single generate-for loop.
    int32_t max_generate_iterations = 4096;
    /// Auto-elaborate portless IEEE 1800 / OpenTitan / JasperGold bind-wrapper modules
    /// (`*_bind_fpv`, `*_bind`, or portless modules containing `bind` directives) alongside `--top`.
    bool auto_elaborate_bind_wrappers = true;
    /// Flatten multi-dimensional unpacked arrays (e.g. `logic [31:0] mem [0:3][0:7]`) into
    /// 1D memories (`[0:31]`) and linearize multi-index accesses (`mem[i][j]`).
    bool flatten_multidim_arrays = true;
    /// Native compiler contract. Preserve each coordinate until its bounds
    /// have been checked. Other UHDM consumers retain arithmetic lowering.
    bool checked_multidim_indices = false;
};

struct ElaborationResult {
    UhdmDatabase database;
    std::vector<std::string> errors;

    bool ok() const noexcept { return errors.empty(); }
};

/// Elaborates one or more parsed SystemVerilog CST SyntaxTrees into a wire-compatible
/// UHDM database (matching pinned chipsalliance/UHDM and VeloSim conventions).
class UhdmElaborator {
public:
    static ElaborationResult elaborate(const syntax::SyntaxTree& tree,
                                       const ElaborationOptions& options = {});

    static ElaborationResult elaborate(std::span<const syntax::SyntaxTree* const> trees,
                                       const ElaborationOptions& options = {});
};

} // namespace vfe::uhdm
