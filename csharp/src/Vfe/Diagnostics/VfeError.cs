using System.Text.Json.Serialization;
using RailwayForge;

namespace Vfe.Diagnostics;

/// <summary>
/// Closed C# 15 error hierarchy for <see cref="Result{T, TError}"/> and <see cref="Result{TError}"/>
/// across the Slang C# frontend, enabling zero-boxing Railway-Oriented error propagation and
/// compiler-checked exhaustive <c>switch</c> handling.
/// </summary>
[JsonPolymorphic(InferClosedTypePolymorphism = true)]
public closed record class VfeError(string Code, string Message) : IForgeError
{
    /// <summary>Failed to read a SystemVerilog source file from disk.</summary>
    public sealed record class SourceRead(string Path, string Message, string? ExceptionType = null)
        : VfeError("SOURCE_READ", Message);

    /// <summary>Could not locate a referenced <c>`include</c> file on any search path.</summary>
    public sealed record class IncludeNotFound(string IncludePath, string Message)
        : VfeError("INCLUDE_NOT_FOUND", Message);

    /// <summary>Invalid CLI flag, language version, parameter override, or API argument.</summary>
    public sealed record class InvalidOption(string Option, string Value, string Message)
        : VfeError("INVALID_OPTION", Message);

    /// <summary>SystemVerilog lexing, preprocessing, or parsing produced error diagnostics.</summary>
    public sealed record class ParseFailed(IReadOnlyList<Diagnostic> Diagnostics, string Formatted)
        : VfeError("PARSE_FAILED", $"Parsing failed with {Diagnostics.Count} diagnostic(s).");

    /// <summary>UHDM elaboration reported one or more semantic/hierarchy errors.</summary>
    public sealed record class Elaboration(IReadOnlyList<string> Errors)
        : VfeError("ELABORATION", string.Join("; ", Errors));

    /// <summary>Malformed, truncated, or oversized Cap'n Proto wire stream.</summary>
    public sealed record class CapnpFormat(string Message)
        : VfeError("CAPNP_FORMAT", Message);

    /// <summary>Invalid UHDM binary version, missing root struct, or out-of-bounds reference.</summary>
    public sealed record class UhdmFormat(string Message)
        : VfeError("UHDM_FORMAT", Message);

    /// <summary>Failed to write an output artifact (CST JSON or UHDM binary) to disk.</summary>
    public sealed record class IoWrite(string Path, string Message, string? ExceptionType = null)
        : VfeError("IO_WRITE", Message);
}
