#pragma once

#include <span>
#include <string>
#include <vector>

#include "slang/syntax/syntax_tree.hpp"
#include "slang/uhdm/uhdm_graph.hpp"

namespace slang::uhdm {

struct ElaborationOptions {
    /// Explicit top module name. If empty, auto-detects uninstantiated top module(s).
    std::string top_module;
    /// Maximum module instantiation / generate recursion depth.
    int32_t max_depth = 64;
    /// Maximum iterations for a single generate-for loop.
    int32_t max_generate_iterations = 4096;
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

} // namespace slang::uhdm
