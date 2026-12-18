using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using RailwayForge;
using Vfe.Diagnostics;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

/// <summary>Source and resolved size for an over-limit fixed-array projection.</summary>
public sealed record ReductionLimitDiagnostic(string File,int Line,int Column,string SourceLine,
    string Method,long Extent,int Limit);

public sealed record ElaborationOptions
{
    /// <summary>Optional maximum fixed extent for projected reductions in constraints.</summary>
    public int? ConstraintArrayLimit { get; init; }
    /// <summary>Optional compatibility formatter. Exceeding the limit always fails elaboration.</summary>
    public Func<ReductionLimitDiagnostic,string>? FormatReductionLimit { get; init; }
    public string TopModule { get; init; } = string.Empty;
    public int MaxDepth { get; init; } = 64;
    public int MaxGenerateIterations { get; init; } = 4096;
    /// <summary>Auto-elaborate portless IEEE 1800 / OpenTitan / JasperGold bind-wrapper modules (*_bind_fpv) alongside --top.</summary>
    public bool AutoElaborateBindWrappers { get; init; } = true;
    /// <summary>Flatten multi-dimensional unpacked arrays into 1D memories and linearize multi-index accesses.</summary>
    public bool FlattenMultidimArrays { get; init; } = true;
    /// <summary>Top-module integer parameter overrides (equivalent to CLI -G / --param NAME=VAL).</summary>
    public IReadOnlyDictionary<string, long>? ParamOverrides { get; init; }
    /// <summary>Library search directories (-y) for on-demand module/interface resolution.</summary>
    public IReadOnlyList<string>? LibraryDirs { get; init; }
    /// <summary>Explicit library source files (-v) whose modules register as library definitions without becoming auto-tops.</summary>
    public IReadOnlyList<string>? LibraryFiles { get; init; }
    /// <summary>Library file extensions (+libext+) tried when resolving -y definitions.</summary>
    public IReadOnlyList<string>? LibraryExtensions { get; init; }
    /// <summary>Include search directories (-I) used when parsing on-demand library files.</summary>
    public IReadOnlyList<string>? IncludeDirs { get; init; }
    /// <summary>Parse options used when parsing on-demand library files.</summary>
    public ParseOptions? ParseOptions { get; init; }
}

public sealed record ElaborationResult(UhdmDatabase Database, IReadOnlyList<string> Errors)
{
    public bool Ok => Errors.Count == 0;

    /// <summary>Projects this elaboration result into a zero-boxing RailwayForge <see cref="Result{T, TError}"/>.</summary>
    public Result<UhdmDatabase, VfeError> ToResult() =>
        Ok ? Database : new VfeError.Elaboration(Errors);
}

/// <summary>
/// Elaborates one or more parsed SystemVerilog CST SyntaxTrees into a wire-compatible
/// UHDM database matching pinned chipsalliance/UHDM and VeloSim conventions.
/// </summary>
public sealed partial class UhdmElaborator
{
    [ThreadStatic]
    private static List<ulong[]>? t_widePool;

    public static ElaborationResult Elaborate(SyntaxTree tree, ElaborationOptions? options = null) =>
        Elaborate([tree], options);

    public static ElaborationResult Elaborate(IReadOnlyList<SyntaxTree> trees, ElaborationOptions? options = null)
    {
        var prevPool = t_widePool;
        t_widePool = [with(capacity: 64)];
        try
        {
            return new Impl(trees, options ?? new ElaborationOptions()).Run();
        }
        finally
        {
            t_widePool = prevPool;
        }
    }

    /// <summary>Elaborates a single syntax tree directly into a RailwayForge <see cref="Result{T, TError}"/>.</summary>
    public static Result<UhdmDatabase, VfeError> ElaborateResult(SyntaxTree tree, ElaborationOptions? options = null) =>
        Elaborate([tree], options).ToResult();

    /// <summary>Elaborates one or more syntax trees directly into a RailwayForge <see cref="Result{T, TError}"/>.</summary>
    public static Result<UhdmDatabase, VfeError> ElaborateResult(IReadOnlyList<SyntaxTree> trees, ElaborationOptions? options = null) =>
        Elaborate(trees, options).ToResult();

    private sealed record AssociativeAlias(TypeInfo Key);

    private struct TypeInfo
    {
        public UhdmNode? Typespec;
        public long Width;
        public bool IsSigned;
        public bool IsTwoState;
        public bool HasExplicitRange;
        public long Left;
        public long Right;
        public UhdmObjectType VarKind;
        public UhdmNode? ElemStructTs;
        public (long Left, long Right)[]? PackedDims;
        // Unpacked extent belongs to the alias, not to the class identity.
        public (long Left,long Right)[]? AliasDims;
        public (long L,long R)? AliasRange;
        // A sequence typedef may wrap a fixed row. Keep its domain separate
        // so the outer queue does not acquire a spurious capacity.
        public (long Left,long Right)? FixedRow;
        public int? AliasKind;
        public AssociativeAlias? MapAlias;

        public static TypeInfo Default => new() { Width = 1, VarKind = UhdmObjectType.LogicVar };
    }

    private readonly record struct EnumConstInfo(string Name, long Value, ConstBits Bits, UhdmNode Node, bool StandardRange)
    {
        public long Width => Bits.Width;
    }
    private readonly record struct ArrayDim(long Left, long Right, long Low, long Length, long Stride);
    private readonly record struct ArrayDimInfo(ArrayDim[] Dims, long TotalDepth);

    [InlineArray(8)]
    private struct InlineSelects8
    {
        private ElementSelectSyntax? _element0;
    }

    private sealed class LocalConstArray
    {
        public readonly uint ElemWidth;
        public readonly bool IsSigned;
        public readonly UhdmNode? ElemStructTs;
        // Only compare known two-state int leaves. Width alone cannot
        // distinguish a four-state vector from an int parameter.
        public bool IntElements { get; init; }
        public readonly ArrayDim[] Dims;
        public readonly ConstBits[] Elems;
        public readonly long Dim0Left;
        public readonly long Dim0Right;
        public readonly long Dim0Lo;
        public readonly long Dim0Hi;

        public LocalConstArray(uint elemWidth, bool isSigned, ArrayDim[] dims, ConstBits[] elems, UhdmNode? elemStructTs = null)
        {
            ElemWidth = elemWidth;
            IsSigned = isSigned;
            ElemStructTs = elemStructTs;
            Dims = dims;
            Elems = elems;
            if (dims.Length == 1)
            {
                Dim0Left = dims[0].Left;
                Dim0Right = dims[0].Right;
                Dim0Lo = Math.Min(dims[0].Left, dims[0].Right);
                Dim0Hi = Math.Max(dims[0].Left, dims[0].Right);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int? LinearIndex1D(long idx)
        {
            if (idx < Dim0Lo || idx > Dim0Hi) return null;
            long off = Dim0Left <= Dim0Right ? (idx - Dim0Left) : (Dim0Left - idx);
            return off >= 0 && off < Elems.Length ? (int)off : null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int? LinearIndex(ReadOnlySpan<long> idxs)
        {
            if (idxs.Length != Dims.Length) return null;
            if (Dims.Length == 1) return LinearIndex1D(idxs[0]);
            long flat = 0;
            for (int i = 0; i < Dims.Length; i++)
            {
                long dLo = Math.Min(Dims[i].Left, Dims[i].Right);
                long dHi = Math.Max(Dims[i].Left, Dims[i].Right);
                if (idxs[i] < dLo || idxs[i] > dHi) return null;
                long off = Dims[i].Left <= Dims[i].Right ? (idxs[i] - Dims[i].Left) : (Dims[i].Left - idxs[i]);
                flat += off * Dims[i].Stride;
            }
            return flat >= 0 && flat < Elems.Length ? (int)flat : null;
        }
    }

    private sealed class ScopeContext
    {
        // Inherited by sequential blocks. Static class methods also have
        // automatic locals, independently of their receiver convention.
        public bool AutomaticLocals;
        public UhdmNode? ScopeNode;
        public SourceManager? ParameterSource;
        public ScopeContext? Parent;
        public string HierPath = string.Empty;
        // Default null comparer uses devirtualized ordinal string.GetHashCode/Equals in .NET (zero RhpInterfaceDispatch).
        public Dictionary<string, long> Params = [];
        public Dictionary<string, ConstBits> WideParams = [];
        public HashSet<string> UnboundedParams = [];
        public Dictionary<string, string> StringParams = [];
        public HashSet<string> DynamicTextParameters = [];

        // Stop at the nearest binding, even when an untyped parameter
        // shadows an explicitly declared string in an enclosing scope.
        public bool IsPackedTextParameter(string name) => StringParams.ContainsKey(name)
            ? !DynamicTextParameters.Contains(name) : Parent?.IsPackedTextParameter(name) ?? false;

        public long? TextParameterWidth(string name) =>
            StringParams.TryGetValue(name,out var text)
                ? 8L*(DynamicTextParameters.Contains(name) ? text.Length : Math.Max(1,text.Length))
                : Parent?.TextParameterWidth(name);
        public Dictionary<string, LocalConstArray> ConstArrays = [];
        public Dictionary<string,TextArray> TextArrays = [];
        public TextArray? LookupTextArray(string name) =>
            TextArrays.TryGetValue(name,out var value) ? value :
            Decls.ContainsKey(name) || ConstArrays.ContainsKey(name) || Params.ContainsKey(name) ? null : Parent?.LookupTextArray(name);
        public Dictionary<string, (long Left, long Right)[]> ParamPackedDims = [];
        public Dictionary<string, UhdmNode> Decls = [];
        public Dictionary<string, TypeInfo> DeclTypes = [];
        public Dictionary<string, TypeInfo> Typedefs = [];
        public Dictionary<string, EnumConstInfo> Enums = [];
        public Dictionary<string, UhdmNode> Functions = [];
        public Dictionary<string, FunctionDeclarationSyntax> FuncDecls = [];
        public Dictionary<string, PropertyDeclarationSyntax> PropDecls = [];
        public Dictionary<string, SequenceDeclarationSyntax> SeqDecls = [];
        public Dictionary<string, LetDeclarationSyntax> LetDecls = [];
        public Dictionary<string, ArrayDimInfo> ArrayDims = [];
        // The first component obeys lexical lookup. After entering an
        // instance, only direct children of that instance are visible.
        public Dictionary<string,ScopeContext> ChildScopes = [];
        public HashSet<string> ModuleArrays = new(StringComparer.Ordinal);
        // Compatibility lookup never contributes extra physical children.
        public Dictionary<string,ScopeContext?>? WrappedLoops;
        public ScopeContext? ArrayChild(string part)
        {
            if (ChildScopes.TryGetValue(part,out var child)) return child;
            int bracket=part.IndexOf('[');
            if (bracket<=0 || WrappedLoops==null) return null;
            string name=part[..bracket];
            if (ModuleArrays.Contains(name) || IfaceArrays.ContainsKey(name) ||
                Decls.ContainsKey(name) || ChildScopes.ContainsKey(name)) return null;
            return WrappedLoops.GetValueOrDefault(name)?.ChildScopes.GetValueOrDefault(part);
        }
        public bool HasModuleArray(string name) =>
            ModuleArrays.Contains(name) || (!Decls.ContainsKey(name) && Parent?.HasModuleArray(name)==true);
        public ScopeContext? LookupChildScope(string name) =>
            ChildScopes.TryGetValue(name,out var child) ? child :
                Decls.ContainsKey(name) ? null : Parent?.LookupChildScope(name);
        public HashSet<string> Checkers = [];
        public Dictionary<string, (string IfaceName, InterfaceShape Shape)> IfaceArrays = [];
        public Dictionary<string, HashSet<string>> IfacePortMpMembers = [];
        // Concrete definitions belong to instances, including forwarded formals.
        public Dictionary<string,InterfaceBinding> IfaceBindings = [];
        // A syntax node can recur in different parameter specializations.
        public HashSet<HierarchyInstantiationSyntax>? EarlyInterfaces;
        public InterfaceBinding? LookupBinding(string name) =>
            IfaceBindings.TryGetValue(name,out var binding) ? binding :
                Decls.ContainsKey(name) ? null : Parent?.LookupBinding(name);
        public Dictionary<string, Dictionary<string, (long Val, ConstBits? Bits)>> IfaceInstParams = [];
        public SyntaxNode? DefaultClockingEvent;
        public ExpressionSyntax? DefaultDisableExpr;

        public SyntaxNode? LookupDefaultClockingEvent() =>
            DefaultClockingEvent ?? Parent?.LookupDefaultClockingEvent();

        public ExpressionSyntax? LookupDefaultDisableExpr() =>
            DefaultDisableExpr ?? Parent?.LookupDefaultDisableExpr();

        public long? LookupParam(string name)
        {
            if (Params.TryGetValue(name, out long v)) return v;
            if (Enums.TryGetValue(name, out var ec)) return ec.Value;
            return Parent?.LookupParam(name);
        }

        public bool TryLookupWideParam(string name, out ConstBits val)
        {
            if (WideParams.TryGetValue(name, out val)) return true;
            if (Enums.TryGetValue(name, out var ec)) { val = ec.Bits; return true; }
            if (Params.TryGetValue(name, out long v)) { val = ConstBits.FromI64(v, 32, true); return true; }
            if (Parent is not null) return Parent.TryLookupWideParam(name, out val);
            val = default;
            return false;
        }

        public ConstBits? LookupWideParam(string name) => TryLookupWideParam(name, out var v) ? v : null;

        public string? LookupStringParam(string name) =>
            StringParams.TryGetValue(name, out var s) ? s : Parent?.LookupStringParam(name);

        public LocalConstArray? LookupConstArray(string name) =>
            ConstArrays.TryGetValue(name, out var a) ? a : Parent?.LookupConstArray(name);

        public (long Left, long Right)[]? LookupParamPackedDims(string name) =>
            ParamPackedDims.TryGetValue(name, out var d) ? d : Parent?.LookupParamPackedDims(name);

        public Dictionary<string, ScopeContext> NamedBlockScopes = [];
        public Dictionary<string, UhdmNode> NamedBlocks = [];

        public UhdmNode? LookupDecl(string name) =>
            Decls.TryGetValue(name, out var d) ? d : Parent?.LookupDecl(name);

        public TypeInfo? LookupDeclType(string name) =>
            DeclTypes.TryGetValue(name, out var t) ? t : Parent?.LookupDeclType(name);

        public ScopeContext? LookupNamedBlockScope(string name) =>
            NamedBlockScopes.TryGetValue(name, out var s) ? s : Parent?.LookupNamedBlockScope(name);

        public UhdmNode? LookupNamedBlock(string name) =>
            NamedBlocks.TryGetValue(name, out var b) ? b : Parent?.LookupNamedBlock(name);

        private (ScopeContext? Scope, bool EnteredNamedBlock) ResolveNamedScopeRoot(string first)
        {
            if (LookupNamedBlockScope(first) is { } nb) return (nb, true);
            for (var s = this; s is not null; s = s.Parent)
            {
                if (string.Equals(s.ScopeNode?.GetFieldString("VpiName"), first, StringComparison.Ordinal))
                    return (s, false);
            }
            if (LookupChildScope(first) is { } cs &&
                cs.ScopeNode?.ObjectType is UhdmObjectType.GenScope or UhdmObjectType.ModuleInst or UhdmObjectType.InterfaceInst)
                return (cs, false);
            return (null, false);
        }

        public UhdmNode? ResolveNamedBlockDecl(IReadOnlyList<string> parts)
        {
            if (parts.Count < 2) return null;
            var (cur, enteredNamedBlock) = ResolveNamedScopeRoot(parts[0]);
            if (cur is null) return null;
            for (int i = 1; i + 1 < parts.Count; i++)
            {
                if (cur.NamedBlockScopes.TryGetValue(parts[i], out var nextNb))
                {
                    cur = nextNb;
                    enteredNamedBlock = true;
                }
                else if ((cur.ArrayChild(parts[i]) ?? cur.ChildScopes.GetValueOrDefault(parts[i])) is { } nextChild &&
                         nextChild.ScopeNode?.ObjectType == UhdmObjectType.GenScope)
                {
                    cur = nextChild;
                }
                else
                {
                    return null;
                }
            }
            if (!enteredNamedBlock) return null;
            return cur.Decls.TryGetValue(parts[^1], out var decl) ? decl : null;
        }

        public UhdmNode? LookupNamedBlockPath(IReadOnlyList<string> parts)
        {
            if (parts.Count == 0) return null;
            if (parts.Count == 1) return LookupNamedBlock(parts[0]) ?? LookupFunction(parts[0]);
            var (cur, _) = ResolveNamedScopeRoot(parts[0]);
            if (cur is null) return null;
            for (int i = 1; i + 1 < parts.Count; i++)
            {
                if (cur.NamedBlockScopes.TryGetValue(parts[i], out var nextNb))
                    cur = nextNb;
                else if ((cur.ArrayChild(parts[i]) ?? cur.ChildScopes.GetValueOrDefault(parts[i])) is { } nextChild &&
                         nextChild.ScopeNode?.ObjectType is UhdmObjectType.GenScope or UhdmObjectType.ModuleInst or UhdmObjectType.InterfaceInst)
                    cur = nextChild;
                else
                    return null;
            }
            string leaf = parts[^1];
            if (cur.NamedBlocks.TryGetValue(leaf, out var nb)) return nb;
            return cur.Functions.TryGetValue(leaf, out var fn) ? fn : null;
        }

        // Compilation-unit wildcard conflicts are errors only when the
        // identifier is used and a nearer declaration did not win.
        public Func<string,TypeInfo?>? UnitType;
        public TypeInfo? LookupTypedef(string name) =>
            Typedefs.TryGetValue(name, out var t) ? t : UnitType?.Invoke(name) ?? Parent?.LookupTypedef(name);

        public EnumConstInfo? LookupEnum(string name) =>
            Enums.TryGetValue(name, out var e) ? e : Parent?.LookupEnum(name);

        public UhdmNode? LookupFunction(string name) =>
            Functions.TryGetValue(name, out var f) ? f : Parent?.LookupFunction(name);

        public FunctionDeclarationSyntax? LookupFuncDecl(string name) =>
            FuncDecls.TryGetValue(name, out var f) ? f : Parent?.LookupFuncDecl(name);

        public PropertyDeclarationSyntax? LookupPropDecl(string name) =>
            PropDecls.TryGetValue(name, out var p) ? p : Parent?.LookupPropDecl(name);

        public SequenceDeclarationSyntax? LookupSeqDecl(string name) =>
            SeqDecls.TryGetValue(name, out var s) ? s : Parent?.LookupSeqDecl(name);

        public LetDeclarationSyntax? LookupLetDecl(string name) =>
            LetDecls.TryGetValue(name, out var l) ? l : Parent?.LookupLetDecl(name);

        public ArrayDimInfo? LookupArrayDims(string name) =>
            ArrayDims.TryGetValue(name, out var a) ? a : Parent?.LookupArrayDims(name);

        public bool HasChecker(string name) =>
            Checkers.Contains(name) || (Parent?.HasChecker(name) ?? false);

        public (string IfaceName, InterfaceShape Shape)? LookupIfaceArray(string name) =>
            IfaceArrays.TryGetValue(name, out var a) ? a : Parent?.LookupIfaceArray(name);

        public HashSet<string>? LookupIfacePortMpMembers(string name) =>
            IfacePortMpMembers.TryGetValue(name, out var m) ? m : Parent?.LookupIfacePortMpMembers(name);

        public Dictionary<string, (long Val, ConstBits? Bits)>? LookupIfaceInstParams(string name) =>
            IfaceInstParams.TryGetValue(name, out var p) ? p : Parent?.LookupIfaceInstParams(name);

        public readonly Dictionary<string, double> RealParams = [];

        public double? LookupRealParam(string name)
        {
            if (RealParams.TryGetValue(name, out var rv)) return rv;
            if (Params.ContainsKey(name) || WideParams.ContainsKey(name) || StringParams.ContainsKey(name) || Decls.ContainsKey(name))
                return null;
            return Parent?.LookupRealParam(name);
        }

        public bool LookupUnboundedParam(string name) =>
            UnboundedParams.Contains(name) ||
            (!Params.ContainsKey(name) && !WideParams.ContainsKey(name) && !Decls.ContainsKey(name) &&
             (Parent?.LookupUnboundedParam(name) ?? false));
    }

    // Ordinals identify positions. Keep each declaration direction so an
    // indexed slice can find its first physical instance without parsing names.
    private readonly record struct InterfaceAxis(long First,int Step,int Length)
    {
        public bool TryPosition(Int128 index,out int position)
        {
            Int128 distance=(index-First)*Step;
            position=0;
            if (distance<0 || distance>=Length) return false;
            position=(int)distance;
            return true;
        }
    }

    private sealed record InterfaceShape(InterfaceAxis[] Axes,string[] Suffixes)
    {
        public bool Matches(InterfaceShape actual) =>
            Axes.Select(x=>x.Length).SequenceEqual(actual.Axes.Select(x=>x.Length));
    }

    private sealed class IfacePortInfo(
        string ifaceName,
        InterfaceShape? shape,
        List<(int? Position, string[] MemberPath, UhdmNode Port)> expanded)
    {
        public string IfaceName { get; } = ifaceName;
        public InterfaceShape? Shape { get; } = shape;
        public List<(int? Position, string[] MemberPath, UhdmNode Port)> Expanded { get; } = expanded;
    }

    private readonly record struct LogicalPort(UhdmNode? ScalarPort, string? InterfaceName);
    private readonly record struct ModuleDef(ModuleDeclarationSyntax Syntax, SourceManager Sm,
        PackageImportDeclarationSyntax[]? UnitImports=null);
    private readonly record struct PendingNetInit(UhdmNode ScopeNode, UhdmNode NetNode, string Name, ExpressionSyntax RhsExpr, SourceManager Sm);
    private readonly record struct BindEntry(string TargetModule, string RawTarget, HierarchyInstantiationSyntax Instantiation, SourceManager Sm);

    private sealed partial class Impl(IReadOnlyList<SyntaxTree> trees, ElaborationOptions options)
    {
        private readonly UhdmDatabase db = new();
        private UhdmNode? designNode;
        private readonly List<string> moduleOrder = [];
        private readonly Dictionary<string, ModuleDef> modules = [];
        private readonly Dictionary<string, ModuleDef> packages = [];
        private readonly Dictionary<string, ModuleDef> interfaces = [];
        private readonly HashSet<string> knownNonModules = [];
        private readonly HashSet<string> elaboratedPackages = [];
        private readonly Dictionary<string, Dictionary<string, long>> pkgParams = [];
        private readonly Dictionary<string, Dictionary<string, ConstBits>> pkgWideParams = [];
        private readonly Dictionary<string, Dictionary<string, string>> pkgStringParams = [];
        private readonly Dictionary<string, Dictionary<string, (long Left, long Right)[]>> pkgParamPackedDims = [];
        private readonly Dictionary<string, Dictionary<string, LocalConstArray>> pkgConstArrays = [];
        private readonly Dictionary<string, Dictionary<string, TypeInfo>> pkgTypedefs = [];
        private readonly Dictionary<string, Dictionary<string, EnumConstInfo>> pkgEnums = [];
        private readonly Dictionary<string, Dictionary<string, FunctionDeclarationSyntax>> pkgFuncDecls = [];
        private readonly Dictionary<string, Dictionary<string, UhdmNode>> pkgFunctions = [];
        private readonly Dictionary<string, Dictionary<string, PropertyDeclarationSyntax>> pkgPropDecls = [];
        private readonly Dictionary<string, Dictionary<string, SequenceDeclarationSyntax>> pkgSeqDecls = [];
        private readonly Dictionary<string, Dictionary<string, LetDeclarationSyntax>> pkgLetDecls = [];
        private readonly Dictionary<string, HashSet<string>> pkgCheckers = [];
        private readonly Dictionary<string, HashSet<string>> pkgUnboundedParams = [];
        private readonly List<Dictionary<string, SyntaxNode>> letArgFrames = [];
        private int letDepth;
        private int evalConstDepth;
        private readonly Dictionary<UhdmNode, Dictionary<string, IfacePortInfo>> ifacePorts = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, Dictionary<string, (long Val, ConstBits? Bits)>> ifaceInstParamsByHier = [];
        private readonly Dictionary<UhdmNode, List<LogicalPort>> logicalPorts = new(ReferenceEqualityComparer.Instance);
        private readonly List<PendingNetInit> pendingNetInits = [];
        private readonly List<BindEntry> bindEntries = [];
        private readonly Dictionary<UhdmNode, (ExpressionSyntax Expr, SourceManager Sm)> portDefaults = [];
        private readonly Dictionary<UhdmNode, ScopeContext> preBuiltFnScopes = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, (FunctionDeclarationSyntax Fd, ScopeContext Scope, SourceManager Sm)> pendingFuncSigs = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, (ExpressionSyntax Expr, ScopeContext DefScope, SourceManager Sm)> formalDefaultAst = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<UhdmNode> sequenceFormals = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, UhdmNode> elemStructTsByTs = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, (long Left, long Right)[]> packedDimsByTs = new(ReferenceEqualityComparer.Instance);
        private readonly ScopeContext rootScope = new();
        // Class identities are needed for compilation-unit typedefs, but
        // method bodies also need the enclosing constants and functions.
        private List<(FunctionDeclarationSyntax Method, ScopeContext Scope, SourceManager Source)> classBodies=[];
        // Out-of-block definitions belong to the declaring class, not
        // to the compilation unit's free function table.
        private readonly Dictionary<string,(MemberSyntax Member,SourceManager Sm,string Where)> externalMembers=[];
        // Template bodies may be requested by specializations introduced
        // after the unit pass. Keep source syntax reusable and track which
        // declarations actually consumed a definition independently.
        private readonly HashSet<string> boundExternalMethods=new(StringComparer.Ordinal);
        private readonly Dictionary<UhdmNode,(FunctionPrototypeSyntax Prototype,SourceManager Sm)>
            externalSignatures=new(ReferenceEqualityComparer.Instance);
        private bool unitBound;
        private ulong genCounter;
        private UhdmNode? signedConstTs;
        private UhdmNode? unsignedConstTs;

        private void AddError(string message) => db.AddElaborationError(message);

        private UhdmNode GetSignedConstTs()
        {
            if (signedConstTs is not null) return signedConstTs;
            var ts = db.Create(UhdmObjectType.LogicTypespec);
            ts.SetBool("VpiSigned", true);
            signedConstTs = ts;
            return ts;
        }

        private UhdmNode GetUnsignedConstTs()
        {
            if (unsignedConstTs is not null) return unsignedConstTs;
            var ts = db.Create(UhdmObjectType.LogicTypespec);
            ts.SetBool("VpiSigned", false);
            unsignedConstTs = ts;
            return ts;
        }

        private readonly HashSet<string> attemptedLibNames = new(StringComparer.Ordinal);
        private readonly HashSet<string> cellDefineModules = new(StringComparer.Ordinal);

        private void RegisterCompilationUnitMembers(CompilationUnitSyntax cu, SourceManager sm)
        {
            // Each source unit starts with an empty list. Snapshot the
            // immutable prefix so a later import cannot affect a module.
            List<PackageImportDeclarationSyntax> imports = [];
            PackageImportDeclarationSyntax[]? prefix = null;
            foreach (var member in cu.Members.Items)
            {
                if (member is PackageImportDeclarationSyntax import)
                {
                    imports.Add(import);
                    prefix = null;
                }
                else if (member is ModuleDeclarationSyntax mod)
                {
                    string name = mod.Header.Name.ValueText;
                    if (name.Length == 0) continue;
                    if (mod.Kind is SyntaxKind.ModuleDeclaration or SyntaxKind.ProgramDeclaration)
                    {
                        if (!modules.ContainsKey(name)) moduleOrder.Add(name);
                        modules[name] = new ModuleDef(mod, sm, prefix ??= imports.ToArray());
                    }
                    else if (mod.Kind == SyntaxKind.PackageDeclaration)
                    {
                        packages[name] = new ModuleDef(mod, sm);
                    }
                    else if (mod.Kind == SyntaxKind.InterfaceDeclaration)
                    {
                        interfaces[name] = new ModuleDef(mod, sm);
                    }
                    else
                    {
                        knownNonModules.Add(name);
                    }
                }
                else if (member is UdpDeclarationSyntax udp)
                {
                    string name = udp.Name.ValueText;
                    if (name.Length > 0) knownNonModules.Add(name);
                }
                else if (member is CheckerDeclarationSyntax chk)
                {
                    string name = chk.Name.ValueText;
                    if (name.Length > 0) knownNonModules.Add(name);
                }
                else if (member is LetDeclarationSyntax ld)
                {
                    string name = ld.Identifier.ValueText;
                    if (name.Length > 0) rootScope.LetDecls[name] = ld;
                }
                else if (member is BindDirectiveSyntax bd)
                {
                    CollectBindDirective(bd, sm);
                }
            }
        }

        private bool TryLoadLibraryDefinition(string name)
        {
            if (name.Length == 0 || !attemptedLibNames.Add(name))
                return false;
            if (options.LibraryDirs is not { Count: > 0 } libDirs)
                return false;
            IReadOnlyList<string> exts = options.LibraryExtensions is { Count: > 0 } le ? le : [".v", ".sv"];
            foreach (var rawDir in libDirs)
            {
                if (string.IsNullOrEmpty(rawDir)) continue;
                foreach (var rawExt in exts)
                {
                    string ext = rawExt.StartsWith('.') ? rawExt : "." + rawExt;
                    string candidate = Path.Combine(rawDir, name + ext);
                    if (!File.Exists(candidate)) continue;
                    var libSm = new SourceManager();
                    if (options.IncludeDirs is { Count: > 0 } incDirs)
                        foreach (var inc in incDirs)
                            libSm.AddUserDirectory(inc);
                    libSm.AddUserDirectory(rawDir);
                    if (!libSm.TryReadSource(candidate).TryGetValue(out var buf, out _))
                        continue;
                    var tree = SyntaxTree.FromBuffer(buf, libSm, options.ParseOptions ?? new ParseOptions());
                    foreach (var cellMod in tree.Metadata.CellDefineModules)
                        cellDefineModules.Add(cellMod);
                    if (tree.Root is CompilationUnitSyntax cu)
                        RegisterCompilationUnitMembers(cu, libSm);
                    return modules.ContainsKey(name) || interfaces.ContainsKey(name) ||
                           packages.ContainsKey(name) || knownNonModules.Contains(name);
                }
            }
            return false;
        }

        private void LoadLibraryFiles()
        {
            if (options.LibraryFiles is not { Count: > 0 } libFiles)
                return;
            foreach (var rawPath in libFiles)
            {
                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                string resolved = rawPath;
                if (!Path.IsPathRooted(resolved) && !File.Exists(resolved) && options.IncludeDirs is { Count: > 0 } incDirs)
                {
                    foreach (var inc in incDirs)
                    {
                        if (string.IsNullOrEmpty(inc)) continue;
                        string cand = Path.Combine(inc, rawPath);
                        if (File.Exists(cand)) { resolved = cand; break; }
                    }
                }
                if (!File.Exists(resolved))
                {
                    AddError($"library file '{rawPath}' not found");
                    continue;
                }
                var libSm = new SourceManager();
                if (options.IncludeDirs is { Count: > 0 } inc2)
                    foreach (var inc in inc2) libSm.AddUserDirectory(inc);
                if (!libSm.TryReadSource(resolved).TryGetValue(out var buf, out _))
                    continue;
                var tree = SyntaxTree.FromBuffer(buf, libSm, options.ParseOptions ?? new ParseOptions());
                foreach (var cellMod in tree.Metadata.CellDefineModules)
                    cellDefineModules.Add(cellMod);
                if (tree.Root is CompilationUnitSyntax cu)
                {
                    foreach (var m in cu.Members.Items)
                    {
                        if (m is ModuleDeclarationSyntax md && md.Kind is SyntaxKind.ModuleDeclaration or SyntaxKind.ProgramDeclaration &&
                            md.Header.Name.ValueText.Length > 0)
                            cellDefineModules.Add(md.Header.Name.ValueText);
                    }
                    RegisterCompilationUnitMembers(cu, libSm);
                }
            }
        }

        public ElaborationResult Run()
        {
            LoadLibraryFiles();
            foreach (var tree in trees)
            {
                foreach (var cellMod in tree.Metadata.CellDefineModules)
                    cellDefineModules.Add(cellMod);
                if (tree.Root is not CompilationUnitSyntax cu) continue;
                RegisterCompilationUnitMembers(cu, tree.SourceManager);
            }

            var design = db.Create(UhdmObjectType.Design);
            designNode = design;
            design.SetString("VpiName", "design");
            design.SetBool("VpiElaborated", true);

            var unionCap = db.Create(UhdmObjectType.VoidTypespec);
            unionCap.SetString("VpiName", "velosim frontend capability: union tags v1");
            unionCap.Parent = design;
            design.AddListRef("Typespecs", unionCap);

            rootScope.ScopeNode = design;
            // Allocate canonical class identities first, including forward
            // references to bases that appear later in the same unit.
            var declaredClasses=DeclareClasses(rootScope,design);
            List<(FunctionDeclarationSyntax Fd, SourceManager Sm)> cuFuncs = [];
            List<(DataDeclarationSyntax Dd, SourceManager Sm)> cuVars = [];
            List<(NetDeclarationSyntax Nd, SourceManager Sm)> cuNets = [];
            List<(NetAliasSyntax Na, SourceManager Sm)> cuAliases = [];
            foreach (var tree in trees)
            {
                if (tree.Root is not CompilationUnitSyntax cu) continue;
                var sm = tree.SourceManager;
                foreach (var m in cu.Members.Items)
                {
                    NameSyntax? memberName=m switch {
                        FunctionDeclarationSyntax method=>method.Prototype.Name,
                        ConstraintDeclarationSyntax constraint=>constraint.Name,
                        _=>null
                    };
                    // Collect out-of-block definitions by their entire owner
                    // path. Registering an inner method as a free function
                    // would lose both its receiver and its lexical fields.
                    if (memberName is ScopedNameSyntax {Separator.Kind:TokenKind.DoubleColon,
                        Right:IdentifierNameSyntax or KeywordNameSyntax {Kind:SyntaxKind.ConstructorName}} methodPath &&
                        ExternalOwner(methodPath.Left) is { } owner && declaredClasses.ContainsKey(owner))
                    {
                        RegisterExternal("",methodPath,m,sm);
                        continue;
                    }
                    if (m is FunctionDeclarationSyntax fd)
                    {
                        string fname = ExtractNameText(fd.Prototype.Name);
                        if (fname.Length > 0)
                        {
                            bool isTask = fd.Kind == SyntaxKind.TaskDeclaration;
                            var tf = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
                            tf.Parent = design;
                            SetLoc(tf, fd, sm);
                            tf.SetString("VpiName", fname);
                            tf.SetString("VpiFullName", fname);
                            design.AddListRef("Task_funcs", tf);
                            rootScope.Functions[fname] = tf;
                            rootScope.FuncDecls[fname] = fd;
                            cuFuncs.Add((fd, sm));
                        }
                    }
                    else if (m is TypedefDeclarationSyntax td)
                    {
                        string tname = td.Name.ValueText;
                        // Use the same declaration-site shape and key binding
                        // as module aliases. Dropping unpacked dimensions here
                        // can make an array look like a scalar class formal.
                        var ti = ResolveAlias(td,rootScope,design,sm);
                        if (ti.VarKind!=UhdmObjectType.ClassVar && ti.Typespec is not null)
                        {
                            if (ti.Typespec.Name.Length==0) ti.Typespec.SetString("VpiName",tname);
                            design.AddListRef("Typespecs", ti.Typespec);
                        }
                        rootScope.Typedefs[tname] = ti;
                    }
                    else if (m is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd })
                    {
                        var explicitTypeInfo = ResolveExplicitParamType(pd.Type, rootScope);
                        (uint Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            if (explicitTypeInfo is { PackedDims.Length: >= 2 } eti2)
                                rootScope.ParamPackedDims[pname] = eti2.PackedDims;
                            if (EvalConstArrayParam(pd, decl, rootScope,sm) is { } carr)
                            {
                                rootScope.ConstArrays[pname] = carr;
                                continue;
                            }
                            if (decl.Initializer?.Expr is { } ie)
                            {
                                if (IsUnboundedExpr(ie, rootScope))
                                {
                                    rootScope.UnboundedParams.Add(pname);
                                    rootScope.Params[pname] = 0;
                                    if (explicitWs is (uint ewU, bool esU))
                                        rootScope.WideParams[pname] = ConstBits.FromI64(0, ewU, esU);
                                    continue;
                                }
                                if (EvalConstString(ie, rootScope) is string sv)
                                {
                                    rootScope.StringParams[pname] = sv;
                                    continue;
                                }
                                if (EvalConstStructParam(pd.Type, ie, rootScope) is { } stVal)
                                {
                                    rootScope.Params[pname] = stVal.Full.ToI64();
                                    rootScope.WideParams[pname] = stVal.Full;
                                    foreach (var (fname, fb) in stVal.Fields)
                                    {
                                        string fk = $"{pname}.{fname}";
                                        rootScope.Params[fk] = fb.ToI64();
                                        rootScope.WideParams[fk] = fb;
                                    }
                                    continue;
                                }
                                if (EvalConstBits(ie, rootScope, null, 0) is ConstBits bv)
                                {
                                    var cb = CoerceParamBits(ie, bv, explicitWs);
                                    rootScope.Params[pname] = cb.ToI64();
                                    rootScope.WideParams[pname] = cb;
                                    continue;
                                }
                            }
                            long val = decl.Initializer?.Expr is { } ie2 ? EvalConst(ie2, rootScope) ?? 0 : 0;
                            rootScope.Params[pname] = val;
                            if (explicitWs is (uint ew, bool es))
                                rootScope.WideParams[pname] = ConstBits.FromI64(val, ew, es);
                        }
                    }
                    else if (m is NetDeclarationSyntax cuNd)
                    {
                        cuNets.Add((cuNd, sm));
                    }
                    else if (m is DataDeclarationSyntax cuDd)
                    {
                        cuVars.Add((cuDd, sm));
                    }
                    else if (m is NetAliasSyntax cuNa)
                    {
                        cuAliases.Add((cuNa, sm));
                    }
                }
            }
            // Class identities are visible in unit declarations. Resolve their
            // fields only after the unit typedefs (including map keys) exist.
            PopulateClasses(rootScope,declaredClasses);
            foreach (var (cuFd, cuSm) in cuFuncs)
                PreElaborateFunctionSignature(cuFd, rootScope, cuSm);
            if (cuNets.Count > 0 || cuVars.Count > 0 || cuAliases.Count > 0)
            {
                var unitPkg = db.Create(UhdmObjectType.Package);
                unitPkg.Parent = design;
                unitPkg.SetString("VpiName", "$unit");
                unitPkg.SetString("VpiFullName", "$unit");
                unitPkg.SetBool("VpiUnit", true);
                design.AddListRef("AllPackages", unitPkg);
                foreach (var (nd, sm) in cuNets)
                {
                    var ti = ResolveDataType(nd.Type, rootScope, design, sm);
                    int netType = NetTypeFromToken(nd.NetType.Kind);
                    foreach (var decl in nd.Declarators.Nodes)
                    {
                        string name = decl.Name.ValueText;
                        var net = EmitSignalDecl(rootScope, unitPkg, name, ti, isNet: true, decl, isPort: false, sm, netType: netType);
                        AttachAttributes(net, nd.Attributes, rootScope, sm, out _, out _);
                        AttachDriverDelay(net, nd.Delay, rootScope, sm, true);
                        if (decl.Initializer?.Expr is { } ie)
                            pendingNetInits.Add(new PendingNetInit(unitPkg, net, name, ie, sm));
                        else if (netType is UhdmVpi.VpiSupply0 or UhdmVpi.VpiSupply1 && decl.Dimensions.Count == 0 && ti.FixedRow == null)
                            EmitSupplyDriver(unitPkg, net, name, ti, nd.NetType.Kind, decl, sm);
                    }
                }
                foreach (var (dd, sm) in cuVars)
                {
                    var ti = ResolveDataType(dd.Type, rootScope, design, sm);
                    foreach (var decl in dd.Declarators.Nodes)
                    {
                        var v = EmitSignalDecl(rootScope, unitPkg, decl.Name.ValueText, ti, isNet: false, decl, isPort: false, sm);
                        MarkConstant(v, dd);
                        AttachAttributes(v, dd.Attributes, rootScope, sm, out _, out _);
                    }
                }
                foreach (var (na, sm) in cuAliases)
                    LowerNetAlias(na, rootScope, unitPkg, sm);
                for (int i = 0; i < pendingNetInits.Count; i++)
                {
                    var pni = pendingNetInits[i];
                    if (!ReferenceEquals(pni.ScopeNode, unitPkg)) continue;
                    var ca = db.Create(UhdmObjectType.ContAssign);
                    ca.Parent = unitPkg;
                    ca.SetBool("VpiNetDeclAssign", true);
                    SetLoc(ca, pni.RhsExpr, pni.Sm);
                    ca.SetRef("Lhs", MakeRefObj(pni.Name, pni.NetNode, ca));
                    ca.SetRef("Rhs", LowerExpr(pni.RhsExpr, rootScope, ca, pni.Sm));
                    unitPkg.AddListRef("Instance_items", ca);
                }
                pendingNetInits.RemoveAll(p => ReferenceEquals(p.ScopeNode, unitPkg));
            }
            unitBound=true;
            BindClassBodies();
            foreach (var (cuFd, cuSm) in cuFuncs)
                ElaborateFunctionBody(cuFd, rootScope, cuSm);

            List<string> tops = [];
            List<string> bindWrappers = [];
            foreach (var name in moduleOrder)
            {
                var def = modules[name];
                CollectBindsInMembers(def.Syntax.Members.Items, def.Sm);
                if (options.AutoElaborateBindWrappers && IsPortlessBindWrapper(name, def.Syntax))
                {
                    bindWrappers.Add(name);
                }
            }

            if (options.TopModule.Length > 0)
            {
                if (!modules.ContainsKey(options.TopModule))
                {
                    AddError($"top module '{options.TopModule}' not found");
                    return new ElaborationResult(db, db.Errors);
                }
                tops.Add(options.TopModule);
            }
            else
            {
                var instantiated = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (_, def) in modules)
                    CollectInstantiated(def.Syntax.Members.Items, instantiated);
                foreach (var be in bindEntries)
                    instantiated.Add(be.Instantiation.Type.ValueText);
                List<string> uninst = [];
                foreach (var name in moduleOrder)
                    if (!instantiated.Contains(name) && !bindWrappers.Contains(name)) uninst.Add(name);
                List<string> nonCellUninst = [];
                foreach (var name in uninst)
                    if (!cellDefineModules.Contains(name)) nonCellUninst.Add(name);
                var topCandidates = nonCellUninst.Count > 0 ? nonCellUninst : uninst;
                foreach (var name in topCandidates)
                    if (!HasRequiredParam(modules[name].Syntax)) tops.Add(name);
                if (tops.Count == 0) tops.AddRange(topCandidates);
                if (tops.Count == 0 && moduleOrder.Count > 0)
                    tops.Add(moduleOrder[^1]);
            }

            IReadOnlyDictionary<string, long> topOverrides =
                options.ParamOverrides ?? (IReadOnlyDictionary<string, long>)new Dictionary<string, long>();
            foreach (var topName in tops)
            {
                var inst = ElaborateModule(modules[topName], topName, topName, isTop: true, design,
                    topOverrides, [], 0);
                if (inst is not null)
                {
                    design.AddListRef("TopModules", inst);
                    design.AddListRef("AllModules", inst);
                }
            }

            foreach (var bwName in bindWrappers)
            {
                if (tops.Contains(bwName)) continue;
                var bwInst = ElaborateModule(modules[bwName], bwName, bwName, isTop: false, design,
                    new Dictionary<string, long>(), [], 0);
                if (bwInst is not null)
                {
                    design.AddListRef("AllModules", bwInst);
                }
            }

            // Module types may force packages lazily. Check their external
            // definitions together with the original compilation-unit set.
            foreach (var (unbound,source) in externalMembers)
                if (!boundExternalMethods.Contains(unbound))
                    AddError($"VFE_UNBOUND_EXTERNAL_MEMBER {source.Where} {unbound} has no matching prototype");
            PublishClasses(design);
            ValidatePairedUses();
            return new ElaborationResult(db, db.Errors);
        }

        private static bool IsPortlessModule(ModuleDeclarationSyntax mod)
        {
            var ports = mod.Header.Ports;
            if (ports is null) return true;
            if (ports is AnsiPortListSyntax apl) return !apl.Ports.Nodes.Any();
            if (ports is NonAnsiPortListSyntax napl) return !napl.Ports.Nodes.Any();
            return false;
        }

        private static bool HasBindDirective(IReadOnlyList<MemberSyntax> members)
        {
            foreach (var m in members)
            {
                if (m is BindDirectiveSyntax) return true;
                if (m is GenerateRegionSyntax gr && HasBindDirective(gr.Members.Items)) return true;
                if (m is GenerateBlockSyntax gb && HasBindDirective(gb.Members.Items)) return true;
            }
            return false;
        }

        private static bool HasHierarchyInst(IReadOnlyList<MemberSyntax> members)
        {
            foreach (var m in members)
            {
                if (m is HierarchyInstantiationSyntax) return true;
                if (m is GenerateRegionSyntax gr && HasHierarchyInst(gr.Members.Items)) return true;
                if (m is GenerateBlockSyntax gb && HasHierarchyInst(gb.Members.Items)) return true;
            }
            return false;
        }

        private static bool IsPortlessBindWrapper(string name, ModuleDeclarationSyntax mod)
        {
            if (!IsPortlessModule(mod)) return false;
            if (name.EndsWith("_bind_fpv", StringComparison.Ordinal) || name.EndsWith("_bind", StringComparison.Ordinal))
                return true;
            return HasBindDirective(mod.Members.Items) && !HasHierarchyInst(mod.Members.Items);
        }

        private static bool HasRequiredParam(ModuleDeclarationSyntax mod)
        {
            if (mod.Header.Parameters is null) return false;
            foreach (var pnode in mod.Header.Parameters.Declarations.Nodes)
            {
                if (pnode is ParameterDeclarationSyntax pd)
                {
                    if (pd.Keyword.Kind == TokenKind.LocalParamKeyword) continue;
                    foreach (var d in pd.Declarators.Nodes)
                        if (d.Initializer is null) return true;
                }
                else if (pnode is TypeParameterDeclarationSyntax tpd)
                {
                    if (tpd.Keyword.Kind == TokenKind.LocalParamKeyword) continue;
                    foreach (var d in tpd.Declarators.Nodes)
                        if (d.Assignment is null) return true;
                }
            }
            return false;
        }

        private void CollectBindDirective(BindDirectiveSyntax bd, SourceManager sm)
        {
            if (bd.Instantiation is not HierarchyInstantiationSyntax hi) return;
            string raw = ExtractNameText(bd.Target);
            string tgt = raw;
            int dot = raw.LastIndexOf('.');
            if (dot >= 0) tgt = raw[(dot + 1)..];
            if (tgt.Length == 0) return;
            bindEntries.Add(new BindEntry(tgt, raw, hi, sm));
        }

        private void CollectBindsInMembers(IReadOnlyList<MemberSyntax> members, SourceManager sm)
        {
            foreach (var m in members)
            {
                if (m is BindDirectiveSyntax bd) CollectBindDirective(bd, sm);
                else if (m is GenerateRegionSyntax gr) CollectBindsInMembers(gr.Members.Items, sm);
                else if (m is GenerateBlockSyntax gb) CollectBindsInMembers(gb.Members.Items, sm);
            }
        }

        private static void CollectInstantiated(IReadOnlyList<MemberSyntax> members, HashSet<string> outSet)
        {
            foreach (var m in members)
            {
                switch (m)
                {
                    case HierarchyInstantiationSyntax hi:
                        outSet.Add(hi.Type.ValueText);
                        break;
                    case GenerateRegionSyntax gr:
                        CollectInstantiated(gr.Members.Items, outSet);
                        break;
                    case GenerateBlockSyntax gb:
                        CollectInstantiated(gb.Members.Items, outSet);
                        break;
                    case LoopGenerateSyntax lg:
                        CollectInstantiated([lg.Block], outSet);
                        break;
                    case IfGenerateSyntax ig:
                        CollectInstantiated([ig.Block], outSet);
                        if (ig.ElseClause?.Clause is MemberSyntax em) CollectInstantiated([em], outSet);
                        break;
                    case CaseGenerateSyntax cg:
                        foreach (var item in cg.Items.Items)
                        {
                            if (item is StandardCaseItemSyntax sci && sci.Clause is MemberSyntax cm) CollectInstantiated([cm], outSet);
                            else if (item is DefaultCaseItemSyntax dci && dci.Clause is MemberSyntax dm) CollectInstantiated([dm], outSet);
                        }
                        break;
                }
            }
        }

        private static void SetLoc(UhdmNode node, SyntaxNode? syn, SourceManager sm)
        {
            if (syn is null) return;
            if (syn.FirstToken() is { } first && first.Location.Valid)
            {
                node.File = sm.GetFileName(first.Location);
                node.LineNo = (uint)sm.GetLineNumber(first.Location);
                node.ColumnNo = (ushort)sm.GetColumnNumber(first.Location);
            }
            if (syn.LastToken() is { } last && last.Location.Valid)
            {
                node.EndLineNo = (uint)sm.GetLineNumber(last.Location);
                node.EndColumnNo = (ushort)(sm.GetColumnNumber(last.Location) + last.RawText.Length);
            }
        }

        private static void SetLoc(UhdmNode node, Token tok, SourceManager sm)
        {
            if (!tok.Location.Valid) return;
            node.File = sm.GetFileName(tok.Location);
            node.LineNo = (uint)sm.GetLineNumber(tok.Location);
            node.ColumnNo = (ushort)sm.GetColumnNumber(tok.Location);
            node.EndLineNo = node.LineNo;
            node.EndColumnNo = (ushort)(node.ColumnNo + tok.RawText.Length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long EvalClog2(long v) =>
            v <= 1 ? 0L : 64 - BitOperations.LeadingZeroCount((ulong)(v - 1));

        private static long? EvalPower(long baseVal, long exp)
        {
            if (exp == 0) return 1L;
            if (exp < 0)
            {
                if (baseVal == 1) return 1L;
                if (baseVal == -1) return (exp % 2 == 0) ? 1L : -1L;
                return 0L;
            }
            if (exp > 63 && baseVal is not (0 or 1 or -1)) return null;
            ulong result = 1;
            ulong b = unchecked((ulong)baseVal);
            ulong e = (ulong)exp;
            while (e > 0)
            {
                if ((e & 1UL) != 0) result *= b;
                e >>= 1;
                if (e > 0) b *= b;
            }
            return unchecked((long)result);
        }

        private void AttachAttributes(UhdmNode node, SyntaxList<AttributeInstanceSyntax> attrs, ScopeContext scope,
            SourceManager sm, out bool sawFullCase, out bool sawParallelCase)
        {
            sawFullCase = false;
            sawParallelCase = false;
            if (attrs.Items.Length == 0) return;
            foreach (var inst in attrs.Items)
            {
                foreach (var spec in inst.Specs.Nodes)
                {
                    string aname = spec.Name.ValueText;
                    if (aname.Length == 0) continue;
                    if (aname == "full_case") sawFullCase = true;
                    if (aname == "parallel_case") sawParallelCase = true;
                    var attr = db.Create(UhdmObjectType.Attribute);
                    attr.Parent = node;
                    SetLoc(attr, spec, sm);
                    attr.SetString("VpiName", aname);
                    if (spec.Value?.Expr is { } ve)
                    {
                        if (EvalConst(ve, scope) is long cv)
                            attr.SetString("VpiValue", "INT:" + cv.ToString(CultureInfo.InvariantCulture));
                        else
                            attr.SetString("VpiValue", new SyntaxPrinter().Print(ve).ToString());
                    }
                    node.AddListRef("Attributes", attr);
                }
            }
        }

        private static ExpressionSyntax? UnwrapPropExpr(PropertyExprSyntax? p) =>
            p is SimplePropertyExprSyntax { Expr: SimpleSequenceExprSyntax seq } ? seq.Expr : null;

    }
}
