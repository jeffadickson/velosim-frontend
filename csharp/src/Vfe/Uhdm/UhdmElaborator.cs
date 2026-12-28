using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using RailwayForge;
using Vfe.Diagnostics;
using Vfe.Numeric;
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
    /// <summary>Default maximum constant replication count from VFE_REPLICATION_LIMIT or 65536.</summary>
    public static int DefaultReplicationLimit =>
        int.TryParse(Environment.GetEnvironmentVariable("VFE_REPLICATION_LIMIT"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v >= 0 ? v : 65536;
    /// <summary>Maximum constant replication count in multiple concatenations.</summary>
    public int ReplicationLimit { get; init; } = DefaultReplicationLimit;
    /// <summary>Optional compatibility formatter. Exceeding the limit always fails elaboration.</summary>
    public Func<ReductionLimitDiagnostic,string>? FormatReductionLimit { get; init; }
    public string TopModule { get; init; } = string.Empty;
    /// <summary>
    /// Also declare parameters that the design uses only as folded constants (text, arrays) and packages that nothing uses,
    /// for a reader that lets VPI applications look them up.
    /// </summary>
    public bool DeclareAllParameters { get; init; }
    /// <summary>
    /// Keep every digit of a time literal, as Verilator does. IEEE 1800-2023 5.8 rounds it to the time precision, which is the default.
    /// </summary>
    public bool UnroundedTimeLiterals { get; init; }
    /// <summary>
    /// Time unit and precision, as powers of ten of a second, for code without a timescale directive or time unit declaration.
    /// Time literals become numbers here, so a reader's own default comes too late for them.
    /// </summary>
    public (int Unit, int Precision)? DefaultTimeScale { get; init; }
    /// <summary>Time unit and precision that replace every one in the source.</summary>
    public (int Unit, int Precision)? TimeScaleOverride { get; init; }
    /// <summary>
    /// Subroutines and their last formals that take a format string and its values, as $sformatf does. The source can ask
    /// for the same with Verilator's <c>/*verilator sformat*/</c> comment after the formal.
    /// </summary>
    public IReadOnlySet<(string Subroutine, string Formal)> FormatArguments { get; init; } = new HashSet<(string, string)>();
    /// <summary>Refuse constructs that suspend a process, for models built without timing support.</summary>
    public bool NoTiming { get; init; }
    /// <summary>Case statements to check as if they carried a synthesis pragma (.vlt full_case and parallel_case).</summary>
    public IReadOnlyList<CaseDirective>? CaseDirectives { get; init; }
    /// <summary>Report code that is legal but easily misread, in Verilator's warning codes. A warning fails elaboration.</summary>
    public bool Lint { get; init; }
    public int MaxDepth { get; init; } = 64;
    /// <summary>Default maximum rounds of one generate loop from VFE_GENERATE_LIMIT or 262144.</summary>
    public static int DefaultGenerateLimit =>
        int.TryParse(Environment.GetEnvironmentVariable("VFE_GENERATE_LIMIT"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v > 0 ? v : 262144;
    /// <summary>Maximum rounds of one generate loop. A longer loop fails elaboration.</summary>
    public int MaxGenerateIterations { get; init; } = DefaultGenerateLimit;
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
    /// <summary>Optional mapping from source file paths to logical library names (--work).</summary>
    public IReadOnlyDictionary<string, string>? SourceLibraries { get; init; }
    /// <summary>Optional library name of each tree, in the order of the trees. It tells apart one file compiled into several libraries.</summary>
    public IReadOnlyList<string?>? UnitLibraries { get; init; }
    /// <summary>Optional IEEE 1800 §33 library mapping files (-libmap).</summary>
    public IReadOnlyList<string>? LibMapFiles { get; init; }
    /// <summary>Source lines whose delays are off or on (.vlt timing_off and timing_on).</summary>
    public IReadOnlyList<TimingDirective>? TimingDirectives { get; init; }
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
    public static ElaborationResult Elaborate(SyntaxTree tree, ElaborationOptions? options = null) =>
        Elaborate([tree], options);

    public static ElaborationResult Elaborate(IReadOnlyList<SyntaxTree> trees, ElaborationOptions? options = null) =>
        DeepStack.Run(() => new Impl(trees, options ?? new ElaborationOptions()).RunGuarded());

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
        public bool[]? PackedLevelSigned;
        // Unpacked extent belongs to the alias, not to the class identity.
        public (long Left,long Right)[]? AliasDims;
        public (long L,long R)? AliasRange;
        // A sequence typedef may wrap a fixed row. Keep its domain separate
        // so the outer queue does not acquire a spurious capacity.
        public (long Left,long Right)? FixedRow;
        public int? AliasKind;
        public AssociativeAlias? MapAlias;
        // Dimensions inside the one the alias fields describe, outermost first.
        public NestedAxis[]? InnerAxes;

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
        // Without this the dimensions are packed, and the whole is one vector.
        public bool Unpacked { get; init; }
        // Packed dimensions of one element, only when a select on its bits needs them.
        public (long Left, long Right)[]? ElemDims { get; init; }
        public readonly ArrayDim[] Dims;
        public readonly ConstBits[] Elems;
        // Its declaration, unless it belongs to a constant function. A use of the whole array needs it.
        public (DataTypeSyntax Type, DeclaratorSyntax Name, ScopeContext Scope, UhdmNode Owner, SourceManager Sm)? Declared { get; set; }
        // The bits of each element that a constant function hasn't stored yet. Null: none.
        public ConstBits[]? Unset;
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

    /// <summary>A let declaration and the scope it stands in, where the names in its body are looked up.</summary>
    private sealed record LetInfo(LetDeclarationSyntax Syntax, ScopeContext Scope);

    private sealed class ScopeContext
    {
        // Inherited by sequential blocks. Static class methods also have
        // automatic locals, independently of their receiver convention.
        public bool AutomaticLocals;
        // Set on the scope of a module, interface, program or package declared automatic.
        public bool AutomaticUnit;
        // Methods an interface declares as extern. A connected module gives the bodies.
        public Dictionary<string, UhdmNode>? ExternMethods;
        public UhdmNode? ScopeNode;
        public SourceManager? ParameterSource;
        private ScopeContext? parent;
        public ScopeContext? Parent
        {
            get => parent ?? imports?.Invoke();
            set
            {
                if ((wildcards ?? singles) is { } outermost) outermost.parent = value;
                else parent = value;
            }
        }
        // What this scope imports by name and with package::*. These scopes lie around it, in this order, because its own names go
        // before single imports, those before wildcards, and those before the names outside (IEEE 1800-2023 26.3).
        private ScopeContext? singles;
        private ScopeContext? wildcards;

        /// <summary>The scope that takes the names of an import, a single one or package::*.</summary>
        public ScopeContext ImportScope(bool single)
        {
            ScopeContext Around(ScopeContext inner) => inner.parent = new ScopeContext { Parent = inner.parent, HierPath = HierPath, AutomaticLocals = AutomaticLocals };
            return single ? singles ??= Around(this) : wildcards ??= Around(singles ?? this);
        }

        public IEnumerable<ScopeContext> ImportScopes => new[] { wildcards, singles }.OfType<ScopeContext>();

        /// <summary>Forgets what the scope imported itself.</summary>
        public void DropImports()
        {
            var outside = (wildcards ?? singles)?.parent ?? parent;
            singles = wildcards = null;
            parent = outside;
        }
        // Set on a view of the compilation unit: the unit, and what gives the scope of its imports.
        private readonly ScopeContext? unit;
        private readonly Func<ScopeContext?>? imports;

        public ScopeContext() { }

        /// <summary>
        /// The compilation unit as its declarations after some imports see it. The tables are those of the unit itself,
        /// so it can be filled through every view. A name that isn't in them is looked up in the imports.
        /// </summary>
        public ScopeContext(ScopeContext unit, Func<ScopeContext?> imports)
        {
            this.unit = unit;
            this.imports = imports;
            ScopeNode = unit.ScopeNode;
            HierPath = unit.HierPath;
            RealParams = unit.RealParams;
            _params = unit.Params;
            _wideParams = unit.WideParams;
            _unboundedParams = unit.UnboundedParams;
            _stringParams = unit.StringParams;
            _dynamicTextParameters = unit.DynamicTextParameters;
            _constArrays = unit.ConstArrays;
            _formatParams = unit.FormatParams;
            _textArrays = unit.TextArrays;
            _storedConstants = unit.StoredConstants;
            _paramPackedDims = unit.ParamPackedDims;
            _decls = unit.Decls;
            _declTypes = unit.DeclTypes;
            _typedefs = unit.Typedefs;
            _enums = unit.Enums;
            _functions = unit.Functions;
            _funcDecls = unit.FuncDecls;
            _propDecls = unit.PropDecls;
            _seqDecls = unit.SeqDecls;
            _letDecls = unit.LetDecls;
            _arrayDims = unit.ArrayDims;
            _childScopes = unit.ChildScopes;
            _moduleArrays = unit.ModuleArrays;
            _checkers = unit.Checkers;
            _ifaceArrays = unit.IfaceArrays;
            _ifacePortMpMembers = unit.IfacePortMpMembers;
            _ifaceBindings = unit.IfaceBindings;
            _ifaceInstParams = unit.IfaceInstParams;
            _namedBlockScopes = unit.NamedBlockScopes;
            _namedBlocks = unit.NamedBlocks;
        }

        /// <summary>Whether this is the given compilation unit or a view of it.</summary>
        public bool Is(ScopeContext unit) => this == unit || this.unit == unit;
        public string HierPath = string.Empty;
        // The source of a module or a generate block.
        public IReadOnlyList<MemberSyntax>? Body;
        public int? TimeUnitExp;
        public int? TimePrecExp;

        public int? DeclaredTimeUnitExp() => TimeUnitExp ?? unit?.TimeUnitExp ?? Parent?.DeclaredTimeUnitExp();
        public int? DeclaredTimePrecExp() => TimePrecExp ?? unit?.TimePrecExp ?? Parent?.DeclaredTimePrecExp();
        public void SetTimescale(int? unitExp, int? precExp)
        {
            if (unitExp is int ue) TimeUnitExp = ue;
            if (precExp is int pe) TimePrecExp = pe;
        }
        // Tables are created on first use: most scopes need only a few of them.
        private ScopeMap<long>? _params;
        public ScopeMap<long> Params => _params ??= new();
        private ScopeMap<ConstBits>? _wideParams;
        public ScopeMap<ConstBits> WideParams => _wideParams ??= new();
        private HashSet<string>? _unboundedParams;
        public HashSet<string> UnboundedParams => _unboundedParams ??= new(StringComparer.Ordinal);
        private ScopeMap<string>? _stringParams;
        public ScopeMap<string> StringParams => _stringParams ??= new();
        private HashSet<string>? _dynamicTextParameters;
        public HashSet<string> DynamicTextParameters => _dynamicTextParameters ??= new(StringComparer.Ordinal);

        // Stop at the nearest binding, even when an untyped parameter
        // shadows an explicitly declared string in an enclosing scope.
        public bool IsPackedTextParameter(string name) => _stringParams.Has(name)
            ? _dynamicTextParameters?.Contains(name) != true : Parent?.IsPackedTextParameter(name) ?? false;

        public long? TextParameterWidth(string name) =>
            _stringParams.Find(name,out var text)
                ? 8L*(_dynamicTextParameters?.Contains(name) == true ? text.Length : Math.Max(1,text.Length))
                : Parent?.TextParameterWidth(name);
        private ScopeMap<LocalConstArray>? _constArrays;
        public ScopeMap<LocalConstArray> ConstArrays => _constArrays ??= new();
        private ScopeMap<string>? _formatParams;
        public ScopeMap<string> FormatParams => _formatParams ??= new();
        public string? LookupFormatParam(string name) =>
            _formatParams.Find(name, out var s) ? s :
            _decls.Has(name) || _constArrays.Has(name) || _params.Has(name) ? null :
            Parent?.LookupFormatParam(name);
        private ScopeMap<StoredConstant>? _storedConstants;
        public ScopeMap<StoredConstant> StoredConstants => _storedConstants ??= new();
        public StoredConstant? LookupStoredConstant(string name) =>
            _storedConstants.Find(name, out var value) ? value :
            _decls.Has(name) || _constArrays.Has(name) || _params.Has(name) || _stringParams.Has(name) ? null : Parent?.LookupStoredConstant(name);
        private ScopeMap<TextArray>? _textArrays;
        public ScopeMap<TextArray> TextArrays => _textArrays ??= new();
        public TextArray? LookupTextArray(string name) =>
            _textArrays.Find(name,out var value) ? value :
            _decls.Has(name) || _constArrays.Has(name) || _params.Has(name) ? null : Parent?.LookupTextArray(name);
        private ScopeMap<(long Left, long Right)[]>? _paramPackedDims;
        public ScopeMap<(long Left, long Right)[]> ParamPackedDims => _paramPackedDims ??= new();
        private ScopeMap<UhdmNode>? _decls;
        public ScopeMap<UhdmNode> Decls => _decls ??= new();
        private ScopeMap<TypeInfo>? _declTypes;
        public ScopeMap<TypeInfo> DeclTypes => _declTypes ??= new();
        private ScopeMap<TypeInfo>? _typedefs;
        public ScopeMap<TypeInfo> Typedefs => _typedefs ??= new();
        private ScopeMap<EnumConstInfo>? _enums;
        public ScopeMap<EnumConstInfo> Enums => _enums ??= new();
        private ScopeMap<UhdmNode>? _functions;
        public ScopeMap<UhdmNode> Functions => _functions ??= new();
        private ScopeMap<FunctionDeclarationSyntax>? _funcDecls;
        public ScopeMap<FunctionDeclarationSyntax> FuncDecls => _funcDecls ??= new();
        private ScopeMap<PropertyDeclarationSyntax>? _propDecls;
        public ScopeMap<PropertyDeclarationSyntax> PropDecls => _propDecls ??= new();
        private ScopeMap<SequenceDeclarationSyntax>? _seqDecls;
        public ScopeMap<SequenceDeclarationSyntax> SeqDecls => _seqDecls ??= new();
        private ScopeMap<LetInfo>? _letDecls;
        public ScopeMap<LetInfo> LetDecls => _letDecls ??= new();
        private ScopeMap<ArrayDimInfo>? _arrayDims;
        public ScopeMap<ArrayDimInfo> ArrayDims => _arrayDims ??= new();
        // The first component obeys lexical lookup. After entering an
        // instance, only direct children of that instance are visible.
        private ScopeMap<ScopeContext>? _childScopes;
        public ScopeMap<ScopeContext> ChildScopes => _childScopes ??= new();
        private HashSet<string>? _moduleArrays;
        public HashSet<string> ModuleArrays => _moduleArrays ??= new(StringComparer.Ordinal);
        public ulong GenBlockCounter;
        public bool TracingOff;
        public bool TimingOff;
        public string Library = "work";
        public IReadOnlyList<string>? ActiveLiblist;
        // Compatibility lookup never contributes extra physical children.
        public Dictionary<string,ScopeContext?>? WrappedLoops;
        public ScopeContext? ArrayChild(string part)
        {
            if (_childScopes.Find(part,out var child)) return child;
            int bracket=part.IndexOf('[');
            if (bracket<=0 || WrappedLoops==null) return null;
            string name=part[..bracket];
            if (_moduleArrays?.Contains(name) == true || _ifaceArrays.Has(name) ||
                _decls.Has(name) || _childScopes.Has(name)) return null;
            return WrappedLoops.GetValueOrDefault(name)?.ChildScopes.GetValueOrDefault(part);
        }
        public bool HasModuleArray(string name) =>
            _moduleArrays?.Contains(name) == true || (!_decls.Has(name) && Parent?.HasModuleArray(name)==true);
        public ScopeContext? LookupChildScope(string name) =>
            _childScopes.Find(name,out var child) ? child :
                _decls.Has(name) ? null : Parent?.LookupChildScope(name);
        // Set on the scope of a module instance.
        public string? Instance, Definition;
        public ScopeContext? Caller;
        // A name that is not found inside this module may name an enclosing instance, its module,
        // or a scope beside one of them (IEEE 1800-2023 23.8).
        public ScopeContext? LookupInstanceScope(string name)
        {
            for (var from=this;from!=null;)
            {
                if (from.LookupChildScope(name) is { } child) return child;
                var unit=from;
                while (unit!=null && unit.Instance==null) unit=unit.Parent;
                if (unit is { Caller: null } && name=="$root."+unit.Instance) return unit;
                if (unit==null || from.LookupDecl(name)!=null) return null;
                if (unit.Instance==name || unit.Definition==name) return unit;
                from=unit.Caller;
            }
            return null;
        }
        private HashSet<string>? _checkers;
        public HashSet<string> Checkers => _checkers ??= new(StringComparer.Ordinal);
        private ScopeMap<(string IfaceName, InterfaceShape Shape)>? _ifaceArrays;
        public ScopeMap<(string IfaceName, InterfaceShape Shape)> IfaceArrays => _ifaceArrays ??= new();
        private ScopeMap<HashSet<string>>? _ifacePortMpMembers;
        public ScopeMap<HashSet<string>> IfacePortMpMembers => _ifacePortMpMembers ??= new();
        // Concrete definitions belong to instances, including forwarded formals.
        private ScopeMap<InterfaceBinding>? _ifaceBindings;
        public ScopeMap<InterfaceBinding> IfaceBindings => _ifaceBindings ??= new();
        // A syntax node can recur in different parameter specializations.
        public HashSet<HierarchyInstantiationSyntax>? EarlyInterfaces;
        public InterfaceBinding? LookupBinding(string name) =>
            _ifaceBindings.Find(name,out var binding) ? binding :
                _decls.Has(name) ? null : Parent?.LookupBinding(name);
        private ScopeMap<Dictionary<string, (long Val, ConstBits? Bits)>>? _ifaceInstParams;
        public ScopeMap<Dictionary<string, (long Val, ConstBits? Bits)>> IfaceInstParams => _ifaceInstParams ??= new();
        public SyntaxNode? DefaultClockingEvent;
        public GlobalClock? GlobalClock;
        public ExpressionSyntax? DefaultDisableExpr;
        public ScopeContext? DefaultDisableScope;

        public SyntaxNode? LookupDefaultClockingEvent() =>
            DefaultClockingEvent ?? Parent?.LookupDefaultClockingEvent();

        public ExpressionSyntax? LookupDefaultDisableExpr() =>
            DefaultDisableExpr ?? Parent?.LookupDefaultDisableExpr();

        public (ExpressionSyntax Expr, ScopeContext Scope)? LookupDefaultDisable() =>
            DefaultDisableExpr is not null ? (DefaultDisableExpr, DefaultDisableScope ?? this) : Parent?.LookupDefaultDisable();

        /// <summary>
        /// The scope around this one, unless this one has a variable, a constant or a label of the name. That hides whatever the
        /// name means outside, even of another kind (IEEE 1800-2023 23.9).
        /// </summary>
        private ScopeContext? Outside(string name) =>
            _decls.Has(name) || _params.Has(name) || _wideParams.Has(name) || _stringParams.Has(name) || RealParams.ContainsKey(name) ||
            _constArrays.Has(name) || _enums.Has(name) ? null : Parent;

        public long? LookupParam(string name)
        {
            if (_params.Find(name, out long v)) return v;
            if (_enums.Find(name, out var ec)) return ec.Value;
            return Outside(name)?.LookupParam(name);
        }

        public bool TryLookupWideParam(string name, out ConstBits val)
        {
            if (_wideParams.Find(name, out val)) return true;
            if (_enums.Find(name, out var ec)) { val = ec.Bits; return true; }
            if (_params.Find(name, out long v)) { val = ConstBits.FromI64(v, 32, true); return true; }
            if (Outside(name) is { } outside) return outside.TryLookupWideParam(name, out val);
            val = default;
            return false;
        }

        public ConstBits? LookupWideParam(string name) => TryLookupWideParam(name, out var v) ? v : null;

        public string? LookupStringParam(string name) =>
            _stringParams.Find(name, out var s) ? s : Outside(name)?.LookupStringParam(name);

        public LocalConstArray? LookupConstArray(string name) =>
            _constArrays.Find(name, out var a) ? a : Outside(name)?.LookupConstArray(name);

        public (long Left, long Right)[]? LookupParamPackedDims(string name) =>
            _paramPackedDims.Find(name, out var d) ? d : Outside(name)?.LookupParamPackedDims(name);

        private ScopeMap<ScopeContext>? _namedBlockScopes;
        public ScopeMap<ScopeContext> NamedBlockScopes => _namedBlockScopes ??= new();
        private ScopeMap<UhdmNode>? _namedBlocks;
        public ScopeMap<UhdmNode> NamedBlocks => _namedBlocks ??= new();

        public UhdmNode? LookupDecl(string name) =>
            _decls.Find(name, out var d) ? d : Outside(name)?.LookupDecl(name);

        public TypeInfo? LookupDeclType(string name) =>
            _declTypes.Find(name, out var t) ? t : Outside(name)?.LookupDeclType(name);

        public ScopeContext? LookupNamedBlockScope(string name) =>
            _namedBlockScopes.Find(name, out var s) ? s : Parent?.LookupNamedBlockScope(name);

        public UhdmNode? LookupNamedBlock(string name) =>
            _namedBlocks.Find(name, out var b) ? b : Parent?.LookupNamedBlock(name);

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
                if (cur._namedBlockScopes.Find(parts[i], out var nextNb))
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
            return cur._decls.Find(parts[^1], out var decl) ? decl : null;
        }

        public UhdmNode? LookupNamedBlockPath(IReadOnlyList<string> parts)
        {
            if (parts.Count == 0) return null;
            if (parts.Count == 1) return LookupNamedBlock(parts[0]) ?? LookupFunction(parts[0]);
            var (cur, _) = ResolveNamedScopeRoot(parts[0]);
            if (cur is null) return null;
            for (int i = 1; i + 1 < parts.Count; i++)
            {
                if (cur._namedBlockScopes.Find(parts[i], out var nextNb))
                    cur = nextNb;
                else if ((cur.ArrayChild(parts[i]) ?? cur.ChildScopes.GetValueOrDefault(parts[i])) is { } nextChild &&
                         nextChild.ScopeNode?.ObjectType is UhdmObjectType.GenScope or UhdmObjectType.ModuleInst or UhdmObjectType.InterfaceInst)
                    cur = nextChild;
                else
                    return null;
            }
            string leaf = parts[^1];
            if (cur._namedBlocks.Find(leaf, out var nb)) return nb;
            return cur._functions.Find(leaf, out var fn) ? fn : null;
        }

        // Compilation-unit wildcard conflicts are errors only when the
        // identifier is used and a nearer declaration did not win.
        public Func<string,TypeInfo?>? UnitType;
        public TypeInfo? LookupTypedef(string name) =>
            _typedefs.Find(name, out var t) ? t : UnitType?.Invoke(name) ?? Parent?.LookupTypedef(name);

        public EnumConstInfo? LookupEnum(string name) =>
            _enums.Find(name, out var e) ? e : Outside(name)?.LookupEnum(name);

        public UhdmNode? LookupFunction(string name) =>
            _functions.Find(name, out var f) ? f : Parent?.LookupFunction(name);

        // A method or DPI import has no declaration here. It still hides an outer function of the same name.
        public FunctionDeclarationSyntax? LookupFuncDecl(string name) =>
            LookupFuncDecl(name, out _);

        /// <summary>The function and the scope that declares or imports it.</summary>
        public FunctionDeclarationSyntax? LookupFuncDecl(string name, out ScopeContext home)
        {
            home = this;
            for (ScopeContext? at = this; at != null; at = at.Parent)
            {
                if (at._funcDecls.Find(name, out var function))
                {
                    home = at;
                    return function;
                }
                if (at._functions.Has(name)) return null;
            }
            return null;
        }

        public PropertyDeclarationSyntax? LookupPropDecl(string name) =>
            _propDecls.Find(name, out var p) ? p : Parent?.LookupPropDecl(name);

        public SequenceDeclarationSyntax? LookupSeqDecl(string name) =>
            _seqDecls.Find(name, out var s) ? s : Parent?.LookupSeqDecl(name);

        public LetInfo? LookupLetDecl(string name) =>
            _letDecls.Find(name, out var l) ? l : Parent?.LookupLetDecl(name);

        public ArrayDimInfo? LookupArrayDims(string name) =>
            _arrayDims.Find(name, out var a) ? a : Outside(name)?.LookupArrayDims(name);

        public bool HasChecker(string name) =>
            _checkers?.Contains(name) == true || (Parent?.HasChecker(name) ?? false);

        public (string IfaceName, InterfaceShape Shape)? LookupIfaceArray(string name) =>
            _ifaceArrays.Find(name, out var a) ? a : Parent?.LookupIfaceArray(name);

        public HashSet<string>? LookupIfacePortMpMembers(string name) =>
            _ifacePortMpMembers.Find(name, out var m) ? m : Parent?.LookupIfacePortMpMembers(name);

        public Dictionary<string, (long Val, ConstBits? Bits)>? LookupIfaceInstParams(string name) =>
            _ifaceInstParams.Find(name, out var p) ? p : Parent?.LookupIfaceInstParams(name);

        public readonly ScopeMap<double> RealParams = new();

        public double? LookupRealParam(string name)
        {
            // A variable hides a constant that an import brought in.
            if (RealParams.TryGetValue(name, out var rv) && !(_decls.Find(name, out var hiding) && hiding.ObjectType != UhdmObjectType.Parameter)) return rv;
            return Outside(name)?.LookupRealParam(name);
        }

        public bool LookupUnboundedParam(string name) =>
            _unboundedParams?.Contains(name) == true ||
            (!_params.Has(name) && !_wideParams.Has(name) && !_decls.Has(name) &&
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
        PackageImportDeclarationSyntax[]? UnitImports=null,
        int? CuUnitExp=null, int? CuPrecExp=null, int? DirUnitExp=null, int? DirPrecExp=null,
        TokenKind UnconnectedDrive=TokenKind.Unknown, string Library="work");
    private readonly record struct PendingNetInit(UhdmNode ScopeNode, UhdmNode NetNode, string Name, ExpressionSyntax RhsExpr, SourceManager Sm);
    // Instance is a listed instance, looked up from the module that holds the directive (null for the compilation unit).
    private sealed record BindEntry(string TargetModule, string RawTarget, string? Instance, string? Within, HierarchyInstantiationSyntax Instantiation, SourceManager Sm)
    {
        public bool Used;
    }

    private sealed partial class Impl(IReadOnlyList<SyntaxTree> trees, ElaborationOptions options)
    {
        private readonly UhdmDatabase db = new();
        private UhdmNode? designNode;
        private readonly List<string> moduleOrder = [];
        private readonly Dictionary<string, ModuleDef> modules = [];
        private readonly Dictionary<(string Lib, string Name), ModuleDef> modulesByLib = [];
        private readonly Dictionary<string, ModuleDef> packages = [];
        private readonly Dictionary<string, ModuleDef> interfaces = [];
        private readonly List<(string Library, string Pattern, string BaseDir)> libMapRules = [];
        private IReadOnlyList<string>? configDefaultLiblist;
        private readonly Dictionary<string, (IReadOnlyList<string>? Liblist, string? UseLib, string? UseCell)> configInstRules = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Lib, string Cell), (IReadOnlyList<string>? Liblist, string? UseLib, string? UseCell)> configCellRules = [];
        private readonly Dictionary<UhdmNode, TokenKind> unconnectedDriveByInst = [];
        private sealed record CheckerDef(CheckerDeclarationSyntax Syntax, SourceManager Sm, int? CuUnitExp, int? CuPrecExp, int? DirUnitExp, int? DirPrecExp);
        private sealed record IfaceSpecOverride(
            string BaseName,
            Dictionary<string, long> NamedOv,
            List<long?> OrderedOv,
            Dictionary<string, ConstBits> NamedBitsOv,
            List<ConstBits?> OrderedBitsOv,
            Dictionary<string, TypeInfo> NamedTypeOv,
            List<TypeInfo?> OrderedTypeOv,
            Dictionary<string, string> NamedStrOv,
            List<string?> OrderedStrOv,
            Dictionary<string, double> NamedRealOv,
            List<double?> OrderedRealOv);
        private readonly HashSet<string> referencedVifDefs = new(StringComparer.Ordinal);
        private readonly HashSet<string> elaboratedIfaceDefs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CheckerDef> checkers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, ConstBits>> ifaceSpecParams = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IfaceSpecOverride> ifaceSpecOverrides = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ConfigDeclarationSyntax> configs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SourceManager> configSources = new(StringComparer.Ordinal);
        private readonly HashSet<string> knownNonModules = [];
        private readonly HashSet<string> elaboratedPackages = [];
        // Type names each package declares itself, filled on the first qualified lookup.
        private readonly Dictionary<string, HashSet<string>> packageTypeNames = [];
        private readonly Dictionary<PackageImportDeclarationSyntax[], Dictionary<string, (string Package, bool Explicit, bool Ambiguous)>> unitImportCandidates = [];
        private readonly Dictionary<string, ScopeMap<long>> pkgParams = [];
        private readonly Dictionary<string, ScopeMap<ConstBits>> pkgWideParams = [];
        private readonly Dictionary<string, ScopeMap<string>> pkgStringParams = [];
        private readonly Dictionary<string, ScopeMap<double>> pkgRealParams = [];
        private readonly Dictionary<string, ScopeMap<(long Left, long Right)[]>> pkgParamPackedDims = [];
        private readonly Dictionary<string, ScopeMap<LocalConstArray>> pkgConstArrays = [];
        private readonly Dictionary<string, ScopeMap<TypeInfo>> pkgTypedefs = [];
        private readonly Dictionary<string, ScopeMap<UhdmNode>> pkgDecls = [];
        private readonly Dictionary<string, ScopeMap<TypeInfo>> pkgDeclTypes = [];
        private readonly Dictionary<string, ScopeMap<ArrayDimInfo>> pkgArrayDims = [];
        private readonly Dictionary<string, (UdpDeclarationSyntax Syntax, SourceManager Sm)> udps = [];
        private readonly Dictionary<string, UhdmNode> udpDefnNodes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ScopeMap<EnumConstInfo>> pkgEnums = [];
        private readonly Dictionary<string, ScopeMap<FunctionDeclarationSyntax>> pkgFuncDecls = [];
        private readonly Dictionary<string, ScopeMap<UhdmNode>> pkgFunctions = [];
        private readonly Dictionary<string, ScopeMap<PropertyDeclarationSyntax>> pkgPropDecls = [];
        private readonly Dictionary<string, ScopeMap<SequenceDeclarationSyntax>> pkgSeqDecls = [];
        private readonly Dictionary<string, ScopeMap<LetInfo>> pkgLetDecls = [];
        private readonly Dictionary<string, HashSet<string>> pkgCheckers = [];
        private readonly Dictionary<string, HashSet<string>> pkgUnboundedParams = [];
        private readonly List<Dictionary<string, SyntaxNode>> letArgFrames = [];
        private int letDepth;
        private bool letTooDeep;
        private const int MaxLetDepth = 128;

        // Whether another let, sequence or property can be written out in place. A let that uses itself would never end.
        private bool CanExpand()
        {
            if (letTooDeep) return false;
            if (letDepth < MaxLetDepth) return true;
            letTooDeep = true;
            AddError($"VFE_EXPANSION_DEPTH let declarations, sequences or properties use each other more than {MaxLetDepth} levels deep");
            return false;
        }
        private int evalConstDepth;
        private bool ignoresWidths; // While EvalConst calculates what the bit evaluator could not
        private ExpressionSyntax? sizedNow; // The expression that EvalConst has given to the bit evaluator
        private readonly Dictionary<UhdmNode, Dictionary<string, IfacePortInfo>> ifacePorts = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, Dictionary<string, (long Val, ConstBits? Bits)>> ifaceInstParamsByHier = [];
        private readonly Dictionary<UhdmNode, List<LogicalPort>> logicalPorts = new(ReferenceEqualityComparer.Instance);
        private readonly List<PendingNetInit> pendingNetInits = [];
        private readonly List<BindEntry> bindEntries = [];
        private readonly Dictionary<UhdmNode, (ExpressionSyntax Expr, SourceManager Sm)> portDefaults = [];
        private readonly Dictionary<UhdmNode, ScopeContext> preBuiltFnScopes = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, (FunctionDeclarationSyntax Fd, ScopeContext Scope, SourceManager Sm)> pendingFuncSigs = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, (DPIImportSyntax Dpi, ScopeContext Scope, SourceManager Sm)> pendingDpiSigs = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, (ExpressionSyntax Expr, ScopeContext DefScope, SourceManager Sm)> formalDefaultAst = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<UhdmNode> sequenceFormals = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, UhdmNode> elemStructTsByTs = new(ReferenceEqualityComparer.Instance);
        // Vectors with one packed dimension that isn't [n-1:0].
        private readonly Dictionary<UhdmNode, (long Left, long Right)[]> shiftedAxisByTs = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, (long Left, long Right)[]> packedDimsByTs = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, bool[]> packedSignsByTs = new(ReferenceEqualityComparer.Instance);
        // Packed arrays of an enumeration: how many indices select one element.
        private readonly Dictionary<UhdmNode, (UhdmNode Enum, int Indices)> packedEnumByTs = new(ReferenceEqualityComparer.Instance);
        // Which levels of an array of a named type are signed (7.4.1), by the list of its packed dimensions.
        private readonly Dictionary<(long Left, long Right)[], bool[]> signedElements = new(ReferenceEqualityComparer.Instance);
        private readonly ScopeContext rootScope = new();
        // The imports in front of a declaration of the compilation unit, and the unit as such declarations see it.
        private readonly Dictionary<SyntaxNode, PackageImportDeclarationSyntax[]> importsBefore = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<PackageImportDeclarationSyntax[], ScopeContext> unitViews = new(ReferenceEqualityComparer.Instance);
        private bool unitImportsReady; // Packages can be elaborated
        // Class identities are needed for compilation-unit typedefs, but
        // method bodies also need the enclosing constants and functions.
        private readonly Queue<Action> classInitializers=new();
        private Queue<(FunctionDeclarationSyntax Method, ScopeContext Scope, SourceManager Source)> classBodies=new();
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
        private UhdmNode? signedConstTs;
        private UhdmNode? unsignedConstTs;

        private void AddError(string message) => db.AddElaborationError(message);

        // The parser bounds each tree, but nested instances and generate blocks multiply those
        // bounds. Running out of stack must still be an error report and not a dead process.
        public ElaborationResult RunGuarded()
        {
            try { return Run(); }
            catch (InsufficientExecutionStackException)
            {
                AddError("VFE_NESTING_TOO_DEEP design is nested too deeply to elaborate");
                return new ElaborationResult(db, db.Errors);
            }
        }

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

        private static int TimeScaleValueToExp(TimeScaleValue v) =>
            -3 * (int)v.Unit + (v.Magnitude switch
            {
                TimeScaleMagnitude.Ten => 1,
                TimeScaleMagnitude.Hundred => 2,
                _ => 0,
            });

        private static bool TryParseTimeScaleTokenExp(Token tok, out int exp)
        {
            if (tok.Value is TimeTokenValue tv && TimeScaleValue.FromLiteral(tv.Value, tv.Unit) is { } tsv)
            {
                exp = TimeScaleValueToExp(tsv);
                return true;
            }
            exp = -12;
            return false;
        }

        private static void ApplyDirectivesFromToken(Token? tok, ref int? dirUnit, ref int? dirPrec, ref TokenKind unconnectedDrive)
        {
            if (tok is null || tok.TriviaList.Length == 0) return;
            foreach (var tr in tok.TriviaList)
            {
                if (tr.Kind != TriviaKind.Directive || tr.Syntax is null) continue;
                if (tr.Syntax is TimeScaleDirectiveSyntax tsd)
                {
                    if (TryParseTimeScaleTokenExp(tsd.TimeUnit, out int u) &&
                        TryParseTimeScaleTokenExp(tsd.TimePrecision, out int p))
                    {
                        dirUnit = u;
                        dirPrec = Math.Min(u, p);
                    }
                }
                else if (tr.Syntax is UnconnectedDriveDirectiveSyntax udd)
                {
                    if (udd.Strength.Kind is TokenKind.Pull0Keyword or TokenKind.Pull1Keyword)
                        unconnectedDrive = udd.Strength.Kind;
                }
                else if (tr.Syntax is SimpleDirectiveSyntax { Kind: SyntaxKind.NoUnconnectedDriveDirective })
                {
                    unconnectedDrive = TokenKind.Unknown;
                }
                else if (tr.Syntax is SimpleDirectiveSyntax { Kind: SyntaxKind.ResetAllDirective })
                {
                    dirUnit = null;
                    dirPrec = null;
                    unconnectedDrive = TokenKind.Unknown;
                }
            }
        }

        private static void ScanDirectivesInNode(SyntaxNode node, ref int? dirUnit, ref int? dirPrec, ref TokenKind unconnectedDrive)
        {
            int? u = dirUnit;
            int? p = dirPrec;
            TokenKind ud = unconnectedDrive;
            SyntaxPrinter.VisitTokens(node, tok => ApplyDirectivesFromToken(tok, ref u, ref p, ref ud));
            dirUnit = u;
            dirPrec = p;
            unconnectedDrive = ud;
        }

        private static void ScanTracingPragmasFromToken(Token tok, ref bool tracingOff)
        {
            if (tok.IsEmpty || tok.TriviaList.Length == 0) return;
            foreach (var tr in tok.TriviaList)
            {
                if (tr.Kind is not (TriviaKind.LineComment or TriviaKind.BlockComment)) continue;
                if (tr.Payload is not RawTextTrivia rt) continue;
                string text = rt.Text;
                if (text.Contains("verilator", StringComparison.OrdinalIgnoreCase))
                {
                    if (text.Contains("tracing_off", StringComparison.OrdinalIgnoreCase)) tracingOff = true;
                    else if (text.Contains("tracing_on", StringComparison.OrdinalIgnoreCase)) tracingOff = false;
                }
            }
        }

        private static void ScanTracingPragmas(SyntaxNode? node, ref bool tracingOff)
        {
            if (node is null) return;
            bool cur = tracingOff;
            SyntaxPrinter.VisitTokens(node, tok => ScanTracingPragmasFromToken(tok, ref cur));
            tracingOff = cur;
        }

        private static void ReadTimingPragmas(Token tok, ref bool timingOff)
        {
            if (tok.IsEmpty || tok.TriviaList.Length == 0) return;
            foreach (var tr in tok.TriviaList)
            {
                if (tr.Kind is not (TriviaKind.LineComment or TriviaKind.BlockComment)) continue;
                if (tr.Payload is not RawTextTrivia rt) continue;
                string text = rt.Text;
                if (text.Contains("verilator", StringComparison.OrdinalIgnoreCase))
                {
                    if (text.Contains("timing_off", StringComparison.OrdinalIgnoreCase)) timingOff = true;
                    else if (text.Contains("timing_on", StringComparison.OrdinalIgnoreCase)) timingOff = false;
                }
            }
        }

        private void ScanTimingPragmas(SyntaxNode? node, SourceManager sm, ref bool timingOff)
        {
            if (node is null) return;
            bool cur = timingOff;
            SyntaxPrinter.VisitTokens(node, tok => ScanTimingPragmasFromToken(tok, sm, ref cur));
            timingOff = cur;
        }

        private static void ExtractLocalTimeUnits(IReadOnlyList<MemberSyntax> members, out int? unitExp, out int? precExp)
        {
            unitExp = null;
            precExp = null;
            foreach (var m in members)
            {
                if (m is not TimeUnitsDeclarationSyntax tud) continue;
                if (tud.Keyword.Kind == TokenKind.TimeUnitKeyword)
                {
                    if (TryParseTimeScaleTokenExp(tud.Time, out int u)) unitExp = u;
                    if (tud.Divider is { Value: var dt } && TryParseTimeScaleTokenExp(dt, out int p)) precExp = p;
                }
                else if (tud.Keyword.Kind == TokenKind.TimePrecisionKeyword)
                {
                    if (TryParseTimeScaleTokenExp(tud.Time, out int p)) precExp = p;
                }
            }
        }

        private (int? UnitExp, int? PrecExp) ResolveEffectiveTimeScale(
            int? localUnit, int? localPrec,
            int? cuUnit, int? cuPrec,
            int? dirUnit, int? dirPrec)
        {
            int? u = localUnit ?? cuUnit ?? dirUnit;
            int? p = localPrec ?? cuPrec ?? dirPrec;
            if (u.HasValue && p.HasValue && p.Value > u.Value)
                AddError($"VFE_TIMESCALE: timeprecision (1e{p.Value}s) cannot be coarser than timeunit (1e{u.Value}s)");
            if (options.TimeScaleOverride is var (overrideUnit, overridePrecision)) return (overrideUnit, overridePrecision);
            if (options.DefaultTimeScale is var (defaultUnit, defaultPrecision))
            {
                u ??= defaultUnit;
                p ??= defaultPrecision;
            }
            if (u is null && p is null) return (null, null);
            int effU = u ?? Math.Max(-12, p!.Value);
            int effP = Math.Min(effU, p ?? -12);
            return (effU, effP);
        }

        private void AttachTimeScale(UhdmNode node, int? unitExp, int? precExp, SourceManager sm, SyntaxNode? locNode)
        {
            if (unitExp is null && precExp is null) return;
            int effU = unitExp ?? Math.Max(-12, precExp!.Value);
            int effP = Math.Min(effU, precExp ?? -12);
            if (node.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.InterfaceInst
                or UhdmObjectType.Program or UhdmObjectType.Package)
            {
                node.SetInt("VpiTimeUnit", effU);
                node.SetInt("VpiTimePrecision", effP);
            }
            var attr = db.Create(UhdmObjectType.Attribute);
            attr.Parent = node;
            if (locNode is not null) SetLoc(attr, locNode, sm);
            attr.SetString("VpiName", "vfe.timescale.1");
            attr.SetString("VpiValue", FormattableString.Invariant($"{effU}/{effP}"));
            node.AddListRef("Attributes", attr);
        }

        // The scales that time literals were converted with. A reader told to use another one can't correct the numbers.
        private readonly SortedSet<string> timeLiteralScales = new(StringComparer.Ordinal);

        private void NoteTimeLiteralScales(UhdmNode design)
        {
            var tops = design.GetFieldList("TopModules");
            if (timeLiteralScales.Count == 0 || tops.Count == 0) return;
            var note = db.Create(UhdmObjectType.Attribute);
            note.Parent = tops[0];
            note.SetString("VpiName", "vfe.time_literals.1");
            note.SetString("VpiValue", string.Join(' ', timeLiteralScales));
            tops[0].AddListRef("Attributes", note);
        }

        private double? EvalTimeLiteral(Token tok, ScopeContext scope)
        {
            if (tok.Value is not TimeTokenValue tv || !double.IsFinite(tv.Value)) return null;
            int litExp = -3 * (int)tv.Unit;
            var fallback = options.TimeScaleOverride ?? options.DefaultTimeScale;
            int? declaredUnit = scope.DeclaredTimeUnitExp() ?? fallback?.Unit;
            int scopeU = declaredUnit ?? -12;
            int scopeP = scope.DeclaredTimePrecExp() ?? fallback?.Precision ?? -12;
            timeLiteralScales.Add(declaredUnit is null ? "default" : FormattableString.Invariant($"{scopeU}/{scopeP}"));
            // Negative powers of ten are inexact, so divide by the positive one.
            double inUnits = litExp < scopeU ? tv.Value / Math.Pow(10.0, scopeU - litExp) : tv.Value * Math.Pow(10.0, litExp - scopeU);
            double precSteps = Math.Pow(10.0, scopeU - scopeP);
            if (!double.IsFinite(inUnits) || !double.IsFinite(precSteps) || precSteps <= 0.0) return null;
            if (options.UnroundedTimeLiterals) return inUnits;
            return Math.Round(inUnits * precSteps, MidpointRounding.AwayFromZero) / precSteps;
        }

        private readonly HashSet<string> attemptedLibNames = new(StringComparer.Ordinal);
        private readonly HashSet<string> cellDefineModules = new(StringComparer.Ordinal);

        private static readonly System.Text.RegularExpressions.Regex libMapConfigs = new(@"(?<![\w$./\\*?])config\s.*?\bendconfig\b(\s*:\s*\w+)?",
            System.Text.RegularExpressions.RegexOptions.Singleline);

        private static string StripLibMapComments(string text)
        {
            var sb = new System.Text.StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                // IEEE 1800-2023 33.3.1: "./*.v" is a path, not the start of a comment.
                bool starts = i == 0 || char.IsWhiteSpace(text[i - 1]) || text[i - 1] is ';' or ',' or '/';
                if (!starts) sb.Append(text[i]);
                else if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n') i++;
                    sb.Append('\n');
                }
                else if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/'))
                    {
                        if (text[i] == '\n') sb.Append('\n');
                        i++;
                    }
                    i++;
                }
                else sb.Append(text[i]);
            }
            return sb.ToString();
        }

        private void LoadLibMapFiles()
        {
            if (options.LibMapFiles is not { Count: > 0 } files) return;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            void LoadOne(string rawPath, string baseDir)
            {
                string path = rawPath.Trim().Trim('"');
                if (path.Length == 0) return;
                if (!Path.IsPathRooted(path) && !File.Exists(path) && baseDir.Length > 0)
                {
                    string cand = Path.Combine(baseDir, path);
                    if (File.Exists(cand)) path = cand;
                }
                if (!File.Exists(path)) return;
                string full = Path.GetFullPath(path);
                if (!visited.Add(full)) return;
                string dir = Path.GetDirectoryName(full) ?? "";
                string content = StripLibMapComments(File.ReadAllText(full));
                // A library map may also declare configurations (IEEE 1800-2023 33.3).
                content = libMapConfigs.Replace(content, match =>
                {
                    string text = new string('\n', content.AsSpan(0, match.Index).Count('\n')) + match.Value;
                    var tree = SyntaxTree.FromText(text, path, options.ParseOptions);
                    foreach (var error in tree.Diagnostics.Items.Where(d => d.IsError))
                        AddError($"VFE_LIBMAP_CONFIG {path}:{tree.SourceManager.GetLineNumber(error.Location)} {error.Code}");
                    if (tree.Root is CompilationUnitSyntax unit) RegisterCompilationUnitMembers(unit, tree.SourceManager, tree.SourceName);
                    return string.Empty;
                });
                foreach (var rawStmt in content.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var toks = rawStmt.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (toks.Length < 2) continue;
                    if (toks[0] == "include")
                    {
                        LoadOne(toks[1], dir);
                    }
                    else if (toks[0] == "library")
                    {
                        var rest = toks[1].Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (rest.Length < 2) continue;
                        string libName = rest[0];
                        foreach (var rawPat in rest[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            if (rawPat.Length == 0 || rawPat.StartsWith('-')) continue;
                            libMapRules.Add((libName, rawPat.Replace('\\', '/'), dir));
                        }
                    }
                }
            }
            foreach (var f in files) LoadOne(f, "");
        }

        private static bool MatchLibGlob(string pattern, string candidate)
        {
            if (pattern.EndsWith('/'))
            {
                string dirPfx = pattern.TrimEnd('/');
                return candidate.Contains(dirPfx + "/", StringComparison.Ordinal) ||
                       candidate.StartsWith(dirPfx + "/", StringComparison.Ordinal);
            }
            string regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return System.Text.RegularExpressions.Regex.IsMatch(candidate, regex);
        }

        private string ResolveSourceLibrary(SourceManager sm, string unitName)
        {
            // The unit's own source decides first. In-memory sources have no loaded path.
            foreach (var loaded in sm.LoadedFilePaths.Prepend(unitName))
            {
                if (string.IsNullOrEmpty(loaded)) continue;
                string norm = loaded.Replace('\\', '/');
                string leaf = Path.GetFileName(norm);
                if (options.SourceLibraries is { Count: > 0 } sl)
                {
                    if (sl.TryGetValue(loaded, out var lib0)) return lib0;
                    if (sl.TryGetValue(norm, out var lib1)) return lib1;
                    if (sl.TryGetValue(leaf, out var lib2)) return lib2;
                    foreach (var (k, v) in sl)
                    {
                        string kn = k.Replace('\\', '/');
                        if (kn == norm || Path.GetFileName(kn) == leaf ||
                            norm.EndsWith("/" + kn.TrimStart('.','/'), StringComparison.Ordinal))
                            return v;
                    }
                }
                // IEEE 1800-2023 33.3.1.1: an explicit file name wins over one with
                // wildcards, and that wins over a directory.
                foreach (var (libName, pat, baseDir) in libMapRules.OrderBy(r => r.Pattern.EndsWith('/') ? 2 : r.Pattern.AsSpan().IndexOfAny('*', '?') >= 0 ? 1 : 0))
                {
                    string target = !Path.IsPathRooted(pat) && !pat.Contains('/') ? leaf : norm;
                    if (MatchLibGlob(pat, target)) return libName;
                    if (!string.IsNullOrEmpty(baseDir) && !Path.IsPathRooted(pat))
                    {
                        string fullPat = Path.GetFullPath(Path.Combine(baseDir, pat)).Replace('\\', '/');
                        if (MatchLibGlob(fullPat, norm)) return libName;
                    }
                }
            }
            return "work";
        }

        private void CompileActiveConfig(ConfigDeclarationSyntax cfg)
        {
            configDefaultLiblist = null;
            configInstRules.Clear();
            configCellRules.Clear();
            foreach (var rule in cfg.Rules.Items)
            {
                switch (rule)
                {
                    case DefaultConfigRuleSyntax def:
                    {
                        var libs = def.Liblist.Libraries.Tokens.Select(t => t.ValueText).Where(s => s.Length > 0).ToArray();
                        if (libs.Length > 0) configDefaultLiblist = libs;
                        break;
                    }
                    case InstanceConfigRuleSyntax ir:
                    {
                        var parts = new List<string> { ir.TopModule.ValueText };
                        foreach (var seg in ir.InstanceNames.Items)
                            if (seg.Name.ValueText.Length > 0) parts.Add(seg.Name.ValueText);
                        string hier = string.Join('.', parts);
                        if (ir.RuleClause is ConfigLiblistSyntax ll)
                            configInstRules[hier] = (ll.Libraries.Tokens.Select(t => t.ValueText).Where(s => s.Length > 0).ToArray(), null, null);
                        else if (ir.RuleClause is ConfigUseClauseSyntax use && use.Name is not null)
                            configInstRules[hier] = (null, use.Name.Library.ValueText.Length > 0 ? use.Name.Library.ValueText : null, use.Name.Cell.ValueText);
                        break;
                    }
                    case CellConfigRuleSyntax cr:
                    {
                        string cLib = cr.Name.Library.ValueText;
                        string cCell = cr.Name.Cell.ValueText;
                        if (cr.RuleClause is ConfigLiblistSyntax ll)
                            configCellRules[(cLib, cCell)] = (ll.Libraries.Tokens.Select(t => t.ValueText).Where(s => s.Length > 0).ToArray(), null, null);
                        else if (cr.RuleClause is ConfigUseClauseSyntax use && use.Name is not null)
                            configCellRules[(cLib, cCell)] = (null, use.Name.Library.ValueText.Length > 0 ? use.Name.Library.ValueText : null, use.Name.Cell.ValueText);
                        break;
                    }
                }
            }
        }

        private bool ResolveConfiguredModule(string instHierPath, string modType, ScopeContext parent,
            out ModuleDef def, out IReadOnlyList<string>? nextLiblist)
        {
            nextLiblist = parent.ActiveLiblist;
            string parentLib = string.IsNullOrEmpty(parent.Library) ? "work" : parent.Library;
            string? useLib = null;
            string targetCell = modType;
            IReadOnlyList<string>? liblist = null;
            if (configInstRules.TryGetValue(instHierPath, out var ir))
            {
                if (ir.UseCell is { Length: > 0 } uc) { useLib = ir.UseLib; targetCell = uc; }
                else if (ir.Liblist is { Count: > 0 } ill) { liblist = ill; nextLiblist = ill; }
            }
            else if (configCellRules.TryGetValue((parentLib, modType), out var cr) ||
                     configCellRules.TryGetValue(("", modType), out cr))
            {
                if (cr.UseCell is { Length: > 0 } uc) { useLib = cr.UseLib; targetCell = uc; }
                else if (cr.Liblist is { Count: > 0 } cll) { liblist = cll; nextLiblist = cll; }
            }
            if (useLib is { Length: > 0 } && modulesByLib.TryGetValue((useLib, targetCell), out def))
                return true;
            var searchLibs = liblist ?? parent.ActiveLiblist ?? configDefaultLiblist;
            if (searchLibs is { Count: > 0 })
            {
                foreach (var lib in searchLibs)
                    if (modulesByLib.TryGetValue((lib, targetCell), out def)) return true;
            }
            if (modulesByLib.TryGetValue((parentLib, targetCell), out def)) return true;
            if (modulesByLib.TryGetValue(("work", targetCell), out def)) return true;
            if (modules.TryGetValue(targetCell, out def)) return true;
            def = default;
            return false;
        }

        private void RegisterCompilationUnitMembers(CompilationUnitSyntax cu, SourceManager sm, string sourceName, string? library = null)
        {
            string cuLib = library ?? ResolveSourceLibrary(sm, sourceName);
            // Each source unit starts with an empty list. Snapshot the
            // immutable prefix so a later import cannot affect a module.
            List<PackageImportDeclarationSyntax> imports = [];
            PackageImportDeclarationSyntax[]? prefix = null;
            int? cuUnitExp = null;
            int? cuPrecExp = null;
            int? dirUnitExp = null;
            int? dirPrecExp = null;
            TokenKind dirUnconnectedDrive = TokenKind.Unknown;
            foreach (var member in UnitMembers(cu, sm))
            {
                if (imports.Count > 0 && member is not (PackageImportDeclarationSyntax or ModuleDeclarationSyntax))
                    importsBefore[member] = prefix ??= imports.ToArray();
                if (member is TimeUnitsDeclarationSyntax tud)
                {
                    ScanDirectivesInNode(tud, ref dirUnitExp, ref dirPrecExp, ref dirUnconnectedDrive);
                    if (tud.Keyword.Kind == TokenKind.TimeUnitKeyword)
                    {
                        if (TryParseTimeScaleTokenExp(tud.Time, out int u)) cuUnitExp = u;
                        if (tud.Divider is { Value: var dt } && TryParseTimeScaleTokenExp(dt, out int p)) cuPrecExp = p;
                    }
                    else if (tud.Keyword.Kind == TokenKind.TimePrecisionKeyword)
                    {
                        if (TryParseTimeScaleTokenExp(tud.Time, out int p)) cuPrecExp = p;
                    }
                }
                else if (member is PackageImportDeclarationSyntax import)
                {
                    ScanDirectivesInNode(import, ref dirUnitExp, ref dirPrecExp, ref dirUnconnectedDrive);
                    imports.Add(import);
                    prefix = null;
                }
                else if (member is ModuleDeclarationSyntax mod)
                {
                    ApplyDirectivesFromToken(mod.FirstToken(), ref dirUnitExp, ref dirPrecExp, ref dirUnconnectedDrive);
                    string name = mod.Header.Name.ValueText;
                    if (name.Length > 0)
                    {
                        if (mod.Kind is SyntaxKind.ModuleDeclaration or SyntaxKind.ProgramDeclaration)
                        {
                            var mdef = new ModuleDef(LowerCovergroups(PackNetArrays(mod), sm), sm, prefix ??= imports.ToArray(), cuUnitExp, cuPrecExp, dirUnitExp, dirPrecExp, dirUnconnectedDrive, cuLib);
                            if (!modules.ContainsKey(name)) moduleOrder.Add(name);
                            modulesByLib[(cuLib, name)] = mdef;
                            if (cuLib == "work" || !modules.ContainsKey(name)) modules[name] = mdef;
                        }
                        else if (mod.Kind == SyntaxKind.PackageDeclaration)
                        {
                            packages[name] = new ModuleDef(LowerCovergroups(mod, sm), sm, prefix ??= imports.ToArray(), cuUnitExp, cuPrecExp, dirUnitExp, dirPrecExp, Library: cuLib);
                        }
                        else if (mod.Kind == SyntaxKind.InterfaceDeclaration)
                        {
                            interfaces[name] = new ModuleDef(LowerCovergroups(mod, sm), sm, prefix ??= imports.ToArray(), cuUnitExp, cuPrecExp, dirUnitExp, dirPrecExp, Library: cuLib);
                        }
                        else
                        {
                            knownNonModules.Add(name);
                        }
                    }
                    ScanDirectivesInNode(mod, ref dirUnitExp, ref dirPrecExp, ref dirUnconnectedDrive);
                }
                else
                {
                    ScanDirectivesInNode(member, ref dirUnitExp, ref dirPrecExp, ref dirUnconnectedDrive);
                    if (member is ClassDeclarationSyntax cls)
                    {
                        string name = cls.Name.ValueText;
                        if (name.Length > 0) knownNonModules.Add(name);
                    }
                    else if (member is UdpDeclarationSyntax udp)
                    {
                        string name = udp.Name.ValueText;
                        if (name.Length > 0)
                        {
                            knownNonModules.Add(name);
                            udps[name] = (udp, sm);
                        }
                    }
                    else if (member is CheckerDeclarationSyntax chk)
                    {
                        string name = chk.Name.ValueText;
                        if (name.Length > 0)
                        {
                            knownNonModules.Add(name);
                            checkers[name] = new CheckerDef(chk, sm, cuUnitExp, cuPrecExp, dirUnitExp, dirPrecExp);
                        }
                    }
                    else if (member is LetDeclarationSyntax ld)
                    {
                        string name = ld.Identifier.ValueText;
                        if (name.Length > 0) rootScope.LetDecls[name] = new LetInfo(ld, UnitView(ld));
                    }
                    else if (member is BindDirectiveSyntax bd)
                    {
                        CollectBindDirective(bd, null, sm);
                    }
                    else if (member is ConfigDeclarationSyntax cfg)
                    {
                        string cname = cfg.Name.ValueText;
                        if (cname.Length > 0) { configs[cname] = cfg; configSources[cname] = sm; }
                    }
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
                    var tree = SyntaxTree.FromBuffer(buf, libSm, (options.ParseOptions ?? new ParseOptions()).ForFile(candidate));
                    foreach (var cellMod in tree.Metadata.CellDefineModules)
                        cellDefineModules.Add(cellMod);
                    if (tree.Root is CompilationUnitSyntax cu)
                        RegisterCompilationUnitMembers(cu, libSm, tree.SourceName);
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
                var tree = SyntaxTree.FromBuffer(buf, libSm, (options.ParseOptions ?? new ParseOptions()).ForFile(resolved));
                foreach (var cellMod in tree.Metadata.CellDefineModules)
                    cellDefineModules.Add(cellMod);
                if (tree.Root is CompilationUnitSyntax cu)
                {
                    foreach (var m in UnitMembers(cu, libSm))
                    {
                        if (m is ModuleDeclarationSyntax md && md.Kind is SyntaxKind.ModuleDeclaration or SyntaxKind.ProgramDeclaration &&
                            md.Header.Name.ValueText.Length > 0)
                            cellDefineModules.Add(md.Header.Name.ValueText);
                    }
                    RegisterCompilationUnitMembers(cu, libSm, tree.SourceName);
                }
            }
        }

        public ElaborationResult Run()
        {
            LoadLibMapFiles();
            LoadLibraryFiles();
            for (int i = 0; i < trees.Count; i++)
            {
                var tree = trees[i];
                foreach (var cellMod in tree.Metadata.CellDefineModules)
                    cellDefineModules.Add(cellMod);
                if (tree.Root is not CompilationUnitSyntax cu) continue;
                RegisterCompilationUnitMembers(cu, tree.SourceManager, tree.SourceName, options.UnitLibraries?.ElementAtOrDefault(i));
                NumberUnnamedBlocks(cu.Members.Items);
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
            List<(FunctionDeclarationSyntax Fd, UhdmNode FnNode, SourceManager Sm, int? UnitExp, int? PrecExp)> cuFuncs = [];
            List<(DPIExportSyntax Exp, SourceManager Sm)> cuDpiExports = [];
            List<(DataDeclarationSyntax Dd, SourceManager Sm)> cuVars = [];
            List<(NetDeclarationSyntax Nd, SourceManager Sm)> cuNets = [];
            List<(ParameterDeclarationSyntax Pd, DeclaratorSyntax Decl, ConstBits Value, SourceManager Sm)> cuParams = [];
            List<(NetAliasSyntax Na, SourceManager Sm)> cuAliases = [];
            int? unitPkgTu = null;
            int? unitPkgTp = null;
            unitImportsReady = true;
            foreach (var tree in trees)
            {
                if (tree.Root is not CompilationUnitSyntax cu) continue;
                var sm = tree.SourceManager;
                int? cuUnitExp = null;
                int? cuPrecExp = null;
                int? dirUnitExp = null;
                int? dirPrecExp = null;
                TokenKind dirUnconnectedDrive = TokenKind.Unknown;
                rootScope.TimeUnitExp = null;
                rootScope.TimePrecExp = null;
                try
                {
                    foreach (var m in UnitMembers(cu, sm))
                    {
                        if (m is TimeUnitsDeclarationSyntax tud)
                        {
                            ScanDirectivesInNode(tud, ref dirUnitExp, ref dirPrecExp, ref dirUnconnectedDrive);
                            if (tud.Keyword.Kind == TokenKind.TimeUnitKeyword)
                            {
                                if (TryParseTimeScaleTokenExp(tud.Time, out int u)) cuUnitExp = u;
                                if (tud.Divider is { Value: var dt } && TryParseTimeScaleTokenExp(dt, out int p)) cuPrecExp = p;
                            }
                            else if (tud.Keyword.Kind == TokenKind.TimePrecisionKeyword)
                            {
                                if (TryParseTimeScaleTokenExp(tud.Time, out int p)) cuPrecExp = p;
                            }
                            var (tu, tp) = ResolveEffectiveTimeScale(cuUnitExp, cuPrecExp, null, null, dirUnitExp, dirPrecExp);
                            rootScope.TimeUnitExp = tu;
                            rootScope.TimePrecExp = tp;
                            if (tu.HasValue) unitPkgTu = tu;
                            if (tp.HasValue) unitPkgTp = tp;
                            continue;
                        }
                        if (m is ModuleDeclarationSyntax modDecl)
                        {
                            ApplyDirectivesFromToken(modDecl.FirstToken(), ref dirUnitExp, ref dirPrecExp, ref dirUnconnectedDrive);
                            ScanDirectivesInNode(modDecl, ref dirUnitExp, ref dirPrecExp, ref dirUnconnectedDrive);
                            continue;
                        }
                        ScanDirectivesInNode(m, ref dirUnitExp, ref dirPrecExp, ref dirUnconnectedDrive);
                        var (effTu, effTp) = ResolveEffectiveTimeScale(cuUnitExp, cuPrecExp, null, null, dirUnitExp, dirPrecExp);
                        rootScope.TimeUnitExp = effTu;
                        rootScope.TimePrecExp = effTp;
                        var unit = UnitView(m);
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
                        if (m is DPIImportSyntax cuDpiImp)
                        {
                            ElaborateDpiImport(cuDpiImp, unit, design, "", sm);
                            if (effTu.HasValue) unitPkgTu ??= effTu;
                            if (effTp.HasValue) unitPkgTp ??= effTp;
                        }
                        else if (m is DPIExportSyntax cuDpiExp)
                        {
                            cuDpiExports.Add((cuDpiExp, sm));
                        }
                        else if (m is FunctionDeclarationSyntax fd)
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
                                unit.Functions[fname] = tf;
                                unit.FuncDecls[fname] = fd;
                                cuFuncs.Add((fd, tf, sm, effTu, effTp));
                                if (effTu.HasValue) unitPkgTu ??= effTu;
                                if (effTp.HasValue) unitPkgTp ??= effTp;
                            }
                        }
                        else if (m is TypedefDeclarationSyntax td)
                        {
                            string tname = td.Name.ValueText;
                            // Use the same declaration-site shape and key binding
                            // as module aliases. Dropping unpacked dimensions here
                            // can make an array look like a scalar class formal.
                            var ti = ResolveAlias(td,unit,design,sm);
                            if (ti.VarKind!=UhdmObjectType.ClassVar && ti.Typespec is not null)
                            {
                                if (ti.Typespec.Name.Length==0) ti.Typespec.SetString("VpiName",tname);
                                design.AddListRef("Typespecs", ti.Typespec);
                            }
                            unit.Typedefs[tname] = ti;
                        }
                        else if (m is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd })
                        {
                            pd = WithBasicType(pd, unit);
                            var explicitTypeInfo = ResolveExplicitParamType(pd.Type, unit);
                            (uint? Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
                            foreach (var decl in pd.Declarators.Nodes)
                            {
                                string pname = decl.Name.ValueText;
                                if (explicitTypeInfo is { PackedDims.Length: >= 1 } eti2)
                                    unit.ParamPackedDims[pname] = eti2.PackedDims;
                                if (StoredType(pd.Type, decl, unit, design, sm) is { } stored)
                                {
                                    RememberConstant(stored, decl, unit);
                                    cuVars.Add((ConstantVariable(pd.Type, decl), sm));
                                    continue;
                                }
                                if (EvalConstArrayParam(pd, decl, unit,sm) is { } carr)
                                {
                                    unit.ConstArrays[pname] = carr;
                                    continue;
                                }
                                if (TryEvalConstFormatParam(pd.Type, decl, unit) is string fmtVal)
                                {
                                    unit.FormatParams[pname] = fmtVal;
                                    if (!HasPackedParamValue(decl, pd.Type, unit)) continue;
                                }
                                if (pd.Type.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType ||
                                    pd.Type is ImplicitTypeSyntax && explicitWs is null && EvalConstReal(decl.Initializer?.Expr, unit) is not null)
                                {
                                    double number = RealParameterValue(decl, pname, unit, sm);
                                    unit.RealParams[pname] = pd.Type.Kind == SyntaxKind.ShortRealType ? (float)number : number;
                                    continue;
                                }
                                if (decl.Initializer?.Expr is { } ie)
                                {
                                    if (IsUnboundedExpr(ie, unit))
                                    {
                                        unit.UnboundedParams.Add(pname);
                                        unit.Params[pname] = 0;
                                        if (explicitWs is (uint ewU, bool esU))
                                            unit.WideParams[pname] = ConstBits.FromI64(0, ewU, esU);
                                        else if (explicitWs is (null, bool esU2))
                                            unit.WideParams[pname] = ConstBits.FromI64(0, 32, esU2);
                                        continue;
                                    }
                                    if (EvalParamText(ie, unit, design, sm) is string sv)
                                    {
                                        if (pd.Type.Kind == SyntaxKind.StringType) unit.DynamicTextParameters.Add(pname);
                                        unit.StringParams[pname] = sv;
                                        continue;
                                    }
                                    if (EvalConstStructParam(pd.Type, ie, unit) is { } stVal)
                                    {
                                        unit.Params[pname] = stVal.Full.ToI64();
                                        unit.WideParams[pname] = stVal.Full;
                                        foreach (var (fname, fb) in stVal.Fields)
                                        {
                                            string fk = $"{pname}.{fname}";
                                            unit.Params[fk] = fb.ToI64();
                                            unit.WideParams[fk] = fb;
                                        }
                                        continue;
                                    }
                                    if (EvalParamBits(ie, unit, explicitTypeInfo, pd.Type) is ConstBits bv)
                                    {
                                        var cb = CoerceParamBits(ie, bv, explicitWs);
                                        unit.Params[pname] = cb.ToI64();
                                        unit.WideParams[pname] = cb;
                                        cuParams.Add((pd, decl, cb, sm));
                                        continue;
                                    }
                                }
                                long val = decl.Initializer?.Expr is { } ie2 ? EvalConst(ie2, unit) ?? ReportUnresolvedParameter(decl, pname, sm) : 0;
                                unit.Params[pname] = val;
                                if (explicitWs is (uint ew, bool es))
                                    unit.WideParams[pname] = ConstBits.FromI64(val, ew, es);
                                else if (explicitWs is (null, bool es2))
                                    unit.WideParams[pname] = ConstBits.FromI64(val, 32, es2);
                            }
                        }
                        else if (m is NetDeclarationSyntax cuNd)
                        {
                            cuNets.Add((cuNd, sm));
                            if (effTu.HasValue) unitPkgTu ??= effTu;
                            if (effTp.HasValue) unitPkgTp ??= effTp;
                        }
                        else if (m is DataDeclarationSyntax cuDd)
                        {
                            cuVars.Add((cuDd, sm));
                            if (effTu.HasValue) unitPkgTu ??= effTu;
                            if (effTp.HasValue) unitPkgTp ??= effTp;
                        }
                        else if (m is NetAliasSyntax cuNa)
                        {
                            cuAliases.Add((cuNa, sm));
                            if (effTu.HasValue) unitPkgTu ??= effTu;
                            if (effTp.HasValue) unitPkgTp ??= effTp;
                        }
                    }
                }
                finally
                {
                    rootScope.TimeUnitExp = null;
                    rootScope.TimePrecExp = null;
                }
            }
            // Class identities are visible in unit declarations. Resolve their
            // fields only after the unit typedefs (including map keys) exist.
            PopulateClasses(rootScope,declaredClasses);
            foreach (var (cuFd, _, cuSm, fnTu, fnTp) in cuFuncs)
            {
                rootScope.TimeUnitExp = fnTu;
                rootScope.TimePrecExp = fnTp;
                try { PreElaborateFunctionSignature(cuFd, UnitView(cuFd), cuSm); }
                finally { rootScope.TimeUnitExp = null; rootScope.TimePrecExp = null; }
            }
            foreach (var (cuExp, cuExpSm) in cuDpiExports)
                ApplyDpiExport(cuExp, rootScope, cuExpSm);
            bool needUnitPkg = cuParams.Count > 0 || cuNets.Count > 0 || cuVars.Count > 0 || cuAliases.Count > 0 ||
                (cuFuncs.Count > 0 && (unitPkgTu.HasValue || unitPkgTp.HasValue));
            if (needUnitPkg)
            {
                var unitPkg = db.Create(UhdmObjectType.Package);
                unitPkg.Parent = design;
                unitPkg.SetString("VpiName", "$unit");
                unitPkg.SetString("VpiFullName", "$unit");
                unitPkg.SetBool("VpiUnit", true);
                design.AddListRef("AllPackages", unitPkg);
                if (unitPkgTu.HasValue || unitPkgTp.HasValue)
                    AttachTimeScale(unitPkg, unitPkgTu, unitPkgTp, trees.Count > 0 ? trees[0].SourceManager : cuFuncs[0].Sm, trees.Count > 0 ? trees[0].Root : null);
                foreach (var (_, fnNode, _, fnTu, fnTp) in cuFuncs)
                {
                    if (fnTu.HasValue || fnTp.HasValue)
                        fnNode.SetRef("Instance", unitPkg);
                }
                foreach (var (pd, decl, value, sm) in cuParams)
                {
                    // Listed for waveforms and VPI only. The design keeps using the constant value.
                    string name = decl.Name.ValueText;
                    var declared = rootScope.Decls.GetValueOrDefault(name);
                    bool typed = rootScope.DeclTypes.TryGetValue(name, out var declaredType);
                    EmitParameter(rootScope, unitPkg, pd.Type, decl, name, value.ToI64(), true, false, sm, value);
                    if (declared is null) rootScope.Decls.Remove(name); else rootScope.Decls[name] = declared;
                    if (typed) rootScope.DeclTypes[name] = declaredType; else rootScope.DeclTypes.Remove(name);
                }
                rootScope.TimeUnitExp = unitPkgTu;
                rootScope.TimePrecExp = unitPkgTp;
                try
                {
                    foreach (var (nd, sm) in cuNets)
                    {
                        var unit = UnitView(nd);
                        var ti = ResolveDataType(nd.Type, unit, design, sm);
                        int netType = NetTypeFromToken(nd.NetType.Kind);
                        foreach (var decl in nd.Declarators.Nodes)
                        {
                            string name = decl.Name.ValueText;
                            var net = EmitSignalDecl(unit, unitPkg, name, ti, isNet: true, decl, isPort: false, sm, netType: netType);
                            AttachAttributes(net, nd.Attributes, unit, sm);
                            AttachDriverDelay(net, nd.Delay, unit, sm, true);
                            AttachDriveStrength(net, nd.Strength);
                            if (decl.Initializer?.Expr is { } ie)
                                pendingNetInits.Add(new PendingNetInit(unitPkg, net, name, ie, sm));
                            else if (netType is UhdmVpi.VpiSupply0 or UhdmVpi.VpiSupply1 && decl.Dimensions.Count == 0 && ti.FixedRow == null)
                                EmitSupplyDriver(unitPkg, net, name, ti, nd.NetType.Kind, decl, sm);
                        }
                    }
                    foreach (var (dd, sm) in cuVars)
                    {
                        var unit = UnitView(dd);
                        var ti = ResolveDataType(dd.Type, unit, design, sm);
                        foreach (var decl in dd.Declarators.Nodes)
                        {
                            var v = EmitSignalDecl(unit, unitPkg, decl.Name.ValueText, ti, isNet: false, decl, isPort: false, sm);
                            MarkConstant(v, dd);
                            AttachAttributes(v, dd.Attributes, unit, sm);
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
                        CopyDriveStrength(pni.NetNode, ca);
                        SetLoc(ca, pni.RhsExpr, pni.Sm);
                        ca.SetRef("Lhs", MakeRefObj(pni.Name, pni.NetNode, ca));
                        ca.SetRef("Rhs", NetValue(pni.RhsExpr, pni.NetNode, rootScope, ca, pni.Sm));
                        unitPkg.AddListRef("Instance_items", ca);
                    }
                    pendingNetInits.RemoveAll(p => ReferenceEquals(p.ScopeNode, unitPkg));
                }
                finally
                {
                    rootScope.TimeUnitExp = null;
                    rootScope.TimePrecExp = null;
                }
            }
            unitBound=true;
            BindClassBodies();
            foreach (var (cuFd, _, cuSm, fnTu, fnTp) in cuFuncs)
            {
                rootScope.TimeUnitExp = fnTu;
                rootScope.TimePrecExp = fnTp;
                try { ElaborateFunctionBody(cuFd, UnitView(cuFd), cuSm); }
                finally { rootScope.TimeUnitExp = null; rootScope.TimePrecExp = null; }
            }

            ElaborateUdpDefinitions(design);

            List<string> tops = [];
            List<string> bindWrappers = [];
            foreach (var name in moduleOrder)
            {
                var def = modules[name];
                CollectBindsInMembers(def.Syntax.Members.Items, def.Syntax.Header.Name.ValueText, def.Sm);
                if (options.AutoElaborateBindWrappers && IsPortlessBindWrapper(name, def.Syntax))
                {
                    bindWrappers.Add(name);
                }
            }

            if (options.TopModule.Length > 0)
            {
                if (modules.ContainsKey(options.TopModule))
                {
                    tops.Add(options.TopModule);
                }
                else if (configs.TryGetValue(options.TopModule, out var cfg))
                {
                    CompileActiveConfig(cfg);
                    var seenTops = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var cell in cfg.TopCells.Items)
                    {
                        string libName = cell.Library.ValueText;
                        string cellName = cell.Cell.ValueText;
                        if (cellName.Length == 0) continue;
                        if (libName.Length > 0 && modulesByLib.TryGetValue((libName, cellName), out var libDef))
                        {
                            modules[cellName] = libDef;
                        }
                        else if (!modules.ContainsKey(cellName) && !TryLoadLibraryDefinition(cellName))
                        {
                            AddError($"top module '{(libName.Length > 0 ? libName + "." : "")}{cellName}' not found");
                            return new ElaborationResult(db, db.Errors);
                        }
                        if (seenTops.Add(cellName)) tops.Add(cellName);
                    }
                    CheckConfigInstances(cfg, seenTops, configSources[options.TopModule]);
                    if (tops.Count == 0)
                    {
                        AddError($"top module '{options.TopModule}' not found");
                        return new ElaborationResult(db, db.Errors);
                    }
                }
                else if (udps.ContainsKey(options.TopModule))
                {
                    ElaborateUdpDefinitions(design);
                    if (udpDefnNodes.TryGetValue(options.TopModule, out var udpTopDef))
                    {
                        var topWrap = SynthesizeTopUdpModule(options.TopModule, udpTopDef, design);
                        design.AddListRef("TopModules", topWrap);
                        design.AddListRef("AllModules", topWrap);
                        return new ElaborationResult(db, db.Errors);
                    }
                    AddError($"top module '{options.TopModule}' not found");
                    return new ElaborationResult(db, db.Errors);
                }
                else
                {
                    AddError($"top module '{options.TopModule}' not found");
                    return new ElaborationResult(db, db.Errors);
                }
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

            if (tops.Count == 0 && modules.Count == 0 && udps.Count > 0)
            {
                ElaborateUdpDefinitions(design);
                string uname = udps.Keys.First();
                if (udpDefnNodes.TryGetValue(uname, out var udpTopDef))
                {
                    var topWrap = SynthesizeTopUdpModule(uname, udpTopDef, design);
                    design.AddListRef("TopModules", topWrap);
                    design.AddListRef("AllModules", topWrap);
                }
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
            CheckProceduralAssigns();
            CheckBindInstances();
            DeclareAllPackages(design);
            PublishClasses(design);
            if (tops.Count == 0 && modules.Count == 0 && udps.Count == 0 && db.Errors.Count == 0 &&
                string.IsNullOrEmpty(options.TopModule) &&
                (design.GetFieldList("AllClasses").Count > 0 || design.GetFieldList("AllPackages").Count > 0))
            {
                var unitTop = db.Create(UhdmObjectType.ModuleInst);
                unitTop.Parent = design;
                unitTop.SetString("VpiDefName", "__vfe_unit_top");
                unitTop.SetString("VpiName", "__vfe_unit_top");
                unitTop.SetString("VpiFullName", "__vfe_unit_top");
                unitTop.SetBool("VpiTopModule", true);
                design.AddListRef("TopModules", unitTop);
                design.AddListRef("AllModules", unitTop);
            }
            var emittedVifProtos = new HashSet<string>(StringComparer.Ordinal);
            var vifProtoQueue = new Queue<string>(referencedVifDefs);
            while (vifProtoQueue.Count > 0)
            {
                string ifcName = vifProtoQueue.Dequeue();
                if (!emittedVifProtos.Add(ifcName) || elaboratedIfaceDefs.Contains(ifcName)) continue;
                IfaceSpecOverride? specOv = null;
                bool foundIdef = ifaceSpecOverrides.TryGetValue(ifcName, out specOv)
                    ? interfaces.TryGetValue(specOv.BaseName, out var idef)
                    : interfaces.TryGetValue(ifcName, out idef);
                if (!foundIdef) continue;
                int prevCount = referencedVifDefs.Count;
                var proto = EmitInterfacePrototype(ifcName, idef, design, specOv);
                if (proto is not null) design.AddListRef("AllInterfaces", proto);
                if (referencedVifDefs.Count > prevCount)
                {
                    foreach (var added in referencedVifDefs)
                        if (!emittedVifProtos.Contains(added)) vifProtoQueue.Enqueue(added);
                }
            }
            PassLateArguments();
            NoteTimeLiteralScales(design);
            PublishCoveragePragmas(design);
            ResolvePendingDisables();
            ResolveLateSelects();
            ValidatePairedUses();
            ReportLint();
            return new ElaborationResult(db, db.Errors);
        }

        private static bool InterfaceHasDeclaredParams(ModuleDef idef)
        {
            if (idef.Syntax.Header.Parameters is not null)
            {
                foreach (var pnode in idef.Syntax.Header.Parameters.Declarations.Nodes)
                {
                    if (pnode is ParameterDeclarationSyntax pd && pd.Keyword.Kind != TokenKind.LocalParamKeyword)
                        return true;
                    if (pnode is TypeParameterDeclarationSyntax tpd && tpd.Keyword.Kind != TokenKind.LocalParamKeyword)
                        return true;
                }
            }
            foreach (var mem in idef.Syntax.Members.Items)
            {
                if (mem is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd } &&
                    pd.Keyword.Kind != TokenKind.LocalParamKeyword)
                    return true;
                if (mem is ParameterDeclarationStatementSyntax { Parameter: TypeParameterDeclarationSyntax tpd } &&
                    tpd.Keyword.Kind != TokenKind.LocalParamKeyword)
                    return true;
            }
            return false;
        }

        private static string SanitizeSpecToken(string raw)
        {
            var sb = new System.Text.StringBuilder(raw.Length);
            foreach (char ch in raw)
                sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
            return sb.Length == 0 ? "0" : sb.ToString();
        }

        private string FormatIfaceSpecName(string baseName, ModuleDef idef, ScopeContext iscope)
        {
            var parts = new List<string>();
            Token? lastKw = null;
            void AddValueParam(string pname)
            {
                if (iscope.StringParams.TryGetValue(pname, out string? sv))
                    parts.Add($"{SanitizeSpecToken(pname)}_S_{SanitizeSpecToken(sv)}");
                else if (iscope.RealParams.TryGetValue(pname, out double rv))
                    parts.Add($"{SanitizeSpecToken(pname)}_R_{SanitizeSpecToken(rv.ToString("R", System.Globalization.CultureInfo.InvariantCulture))}");
                else if (iscope.WideParams.TryGetValue(pname, out var wb))
                    parts.Add(wb.Width <= 64
                        ? $"{SanitizeSpecToken(pname)}_{SanitizeSpecToken(wb.ToI64().ToString(System.Globalization.CultureInfo.InvariantCulture))}"
                        : $"{SanitizeSpecToken(pname)}_{wb.Width}_{SanitizeSpecToken(wb.ToHexString())}");
                else if (iscope.Params.TryGetValue(pname, out long lv))
                    parts.Add($"{SanitizeSpecToken(pname)}_{SanitizeSpecToken(lv.ToString(System.Globalization.CultureInfo.InvariantCulture))}");
                else
                    parts.Add($"{SanitizeSpecToken(pname)}_U");
            }
            void AddTypeParam(string pname)
            {
                if (iscope.Typedefs.TryGetValue(pname, out var ti))
                {
                    var uts = UnwrapRefTypespec(ti.Typespec);
                    string tnm = uts?.Name ?? string.Empty;
                    if (tnm.Length == 0) tnm = uts?.ObjectType.ToString() ?? "logic";
                    string sgn = ti.IsSigned ? "s" : "u";
                    parts.Add($"{SanitizeSpecToken(pname)}_T_{SanitizeSpecToken(tnm)}_{ti.Width}_{sgn}");
                }
                else
                {
                    parts.Add($"{SanitizeSpecToken(pname)}_T_U");
                }
            }
            void VisitParamNode(SyntaxNode pnode, bool allowBodyParams)
            {
                if (pnode is ParameterDeclarationSyntax pd)
                {
                    if (!pd.Keyword.IsEmpty) lastKw = pd.Keyword;
                    var kw = pd.Keyword.IsEmpty ? lastKw : pd.Keyword;
                    bool isLocal = kw?.Kind == TokenKind.LocalParamKeyword;
                    if (isLocal) return;
                    if (allowBodyParams && idef.Syntax.Header.Parameters is not null) return;
                    foreach (var d in pd.Declarators.Nodes)
                        AddValueParam(d.Name.ValueText);
                }
                else if (pnode is TypeParameterDeclarationSyntax tpd)
                {
                    if (!tpd.Keyword.IsEmpty) lastKw = tpd.Keyword;
                    var kw = tpd.Keyword.IsEmpty ? lastKw : tpd.Keyword;
                    bool isLocal = kw?.Kind == TokenKind.LocalParamKeyword;
                    if (isLocal) return;
                    if (allowBodyParams && idef.Syntax.Header.Parameters is not null) return;
                    foreach (var d in tpd.Declarators.Nodes)
                        AddTypeParam(d.Name.ValueText);
                }
            }
            if (idef.Syntax.Header.Parameters is not null)
            {
                foreach (var pnode in idef.Syntax.Header.Parameters.Declarations.Nodes)
                    VisitParamNode(pnode, allowBodyParams: false);
            }
            lastKw = null;
            foreach (var mem in idef.Syntax.Members.Items)
            {
                if (mem is ParameterDeclarationStatementSyntax pds && pds.Parameter is not null)
                    VisitParamNode(pds.Parameter, allowBodyParams: true);
            }
            string specName = parts.Count == 0 ? baseName : $"{baseName}__{string.Join('_', parts)}";
            var map = new Dictionary<string, ConstBits>(StringComparer.Ordinal);
            foreach (var (k, v) in iscope.Params)
                map[k] = ConstBits.FromI64(v, 32, true);
            foreach (var (k, wb) in iscope.WideParams)
                map[k] = wb;
            ifaceSpecParams[specName] = map;
            return specName;
        }

        private bool TryVifTypeParam(ExpressionSyntax left, string memberName, ScopeContext scope, SourceManager? sm, out ConstBits value)
        {
            value = default;
            if (memberName.Length == 0 || ifaceSpecParams.Count == 0) return false;
            UhdmNode? rawTs = left is IdentifierNameSyntax lId
                ? UnwrapRefTypespec(scope.LookupDeclType(lId.Identifier.ValueText)?.Typespec ?? scope.LookupDecl(lId.Identifier.ValueText)?.GetFieldRef("Typespec"))
                : (sm is not null ? UnwrapRefTypespec(TryInferExprType(left, scope, null, sm)?.Typespec) : null);
            if (rawTs is not { ObjectType: UhdmObjectType.InterfaceTypespec } vifTs) return false;
            string defName = vifTs.GetFieldString("VpiDefName");
            if (defName.Length == 0) defName = vifTs.Name;
            int dot = defName.IndexOf('.');
            if (dot >= 0) defName = defName[..dot];
            if (ifaceSpecParams.TryGetValue(defName, out var pmap) && pmap.TryGetValue(memberName, out value))
                return true;
            return false;
        }

        private UhdmNode? EmitInterfacePrototype(string ifcName, ModuleDef idef, UhdmNode design, IfaceSpecOverride? specOv = null)
        {
            var mod = idef.Syntax;
            var sm = idef.Sm;
            var proto = db.Create(UhdmObjectType.InterfaceInst);
            proto.Parent = design;
            SetLoc(proto, mod, sm);
            proto.SetString("VpiDefName", "work@" + ifcName);
            proto.SetString("VpiName", ifcName);
            proto.SetString("VpiFullName", ifcName);
            var protoAttr = db.Create(UhdmObjectType.Attribute);
            protoAttr.Parent = proto;
            protoAttr.SetString("VpiName", "vfe.vif_proto.1");
            protoAttr.SetString("VpiValue", "1");
            proto.AddListRef("Attributes", protoAttr);

            Dictionary<string, (long Val, ConstBits? Bits)>? namedPortOv = null;
            if (specOv is not null && (specOv.NamedOv.Count > 0 || specOv.NamedBitsOv.Count > 0))
            {
                namedPortOv = new(StringComparer.Ordinal);
                foreach (var (k, v) in specOv.NamedOv)
                    namedPortOv[k] = (v, specOv.NamedBitsOv.TryGetValue(k, out var b) ? b : null);
                foreach (var (k, b) in specOv.NamedBitsOv)
                    namedPortOv[k] = (b.ToI64(), b);
            }
            var scope = EvalIfaceScopeParams(idef, namedPortOv,
                specOv?.NamedTypeOv, specOv?.OrderedOv, specOv?.OrderedBitsOv, specOv?.OrderedTypeOv,
                specOv?.NamedStrOv, specOv?.OrderedStrOv, specOv?.NamedRealOv, specOv?.OrderedRealOv,
                sm, proto);
            scope.ScopeNode = proto;
            scope.Parent = rootScope;
            scope.HierPath = ifcName;

            foreach (var imp in mod.Header.Imports.Items)
                Import(imp, scope);

            var flatMembers = new List<MemberSyntax>();
            FlattenGenRegions(mod.Members.Items, flatMembers);
            var protoFuncs = new List<FunctionDeclarationSyntax>();
            var protoDpiExports = new List<DPIExportSyntax>();
            foreach (var m in flatMembers)
            {
                if (m is PackageImportDeclarationSyntax imp)
                {
                    Import(imp, scope);
                }
                else if (m is DPIImportSyntax dpiImp)
                {
                    ElaborateDpiImport(dpiImp, scope, proto, ifcName + ".", sm, deferSignature: true);
                }
                else if (m is DPIExportSyntax dpiExp)
                {
                    protoDpiExports.Add(dpiExp);
                }
                else if (m is FunctionDeclarationSyntax fd)
                {
                    string fname = ExtractNameText(fd.Prototype.Name);
                    if (fname.Length == 0) continue;
                    scope.FuncDecls[fname] = fd;
                    bool isTask = fd.Kind == SyntaxKind.TaskDeclaration;
                    var tf = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
                    tf.Parent = proto;
                    SetLoc(tf, fd, sm);
                    tf.SetString("VpiName", fname);
                    tf.SetString("VpiFullName", ifcName + "." + fname);
                    proto.AddListRef("Task_funcs", tf);
                    scope.Functions[fname] = tf;
                    protoFuncs.Add(fd);
                    pendingFuncSigs[tf] = (fd, scope, sm);
                }
            }
            foreach (var dpiExp in protoDpiExports)
                ApplyDpiExport(dpiExp, scope, sm);

            if (mod.Header.Parameters is not null)
            {
                foreach (var pbase in mod.Header.Parameters.Declarations.Nodes)
                {
                    if (pbase is not ParameterDeclarationSyntax pd) continue;
                    bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                    foreach (var decl in pd.Declarators.Nodes)
                    {
                        string pname = decl.Name.ValueText;
                        if (scope.Params.TryGetValue(pname, out long pval))
                        {
                            scope.WideParams.TryGetValue(pname, out var wb);
                            EmitParameter(scope, proto, pd.Type, decl, pname, pval, isLocal, false, sm,
                                scope.WideParams.ContainsKey(pname) ? wb : null);
                        }
                    }
                }
            }

            if (mod.Header.Ports is AnsiPortListSyntax apl)
            {
                bool curIsNet = false;
                var curTi = TypeInfo.Default;
                foreach (var pm in apl.Ports.Nodes)
                {
                    if (pm is not ImplicitAnsiPortSyntax iap) continue;
                    DataTypeSyntax? dt = null;
                    if (iap.Header is VariablePortHeaderSyntax vph)
                    {
                        bool isEmptyImplicit = vph.DataType is ImplicitTypeSyntax imp
                            && imp.Signing.IsEmpty && imp.Dimensions.Count == 0;
                        if (!(vph.Direction.IsEmpty && vph.VarKeyword.IsEmpty && isEmptyImplicit))
                        {
                            curIsNet = false;
                            dt = vph.DataType;
                        }
                    }
                    else if (iap.Header is NetPortHeaderSyntax nph)
                    {
                        curIsNet = true;
                        dt = nph.DataType;
                    }
                    if (dt is not null) curTi = ResolveDataType(dt, scope, proto, sm);
                    string pname = iap.Declarator.Name.ValueText;
                    if (pname.Length > 0)
                        EmitSignalDecl(scope, proto, pname, curTi, curIsNet, iap.Declarator, isPort: true, sm);
                }
            }

            foreach (var m in flatMembers)
            {
                switch (m)
                {
                    case TypedefDeclarationSyntax td:
                    {
                        string tname = td.Name.ValueText;
                        var ti = ResolveAlias(td, scope, proto, sm);
                        if (ti.Typespec is not null && ti.VarKind != UhdmObjectType.ClassVar)
                        {
                            ti.Typespec.SetString("VpiName", tname);
                            proto.AddListRef("Typespecs", ti.Typespec);
                        }
                        scope.Typedefs[tname] = ti;
                        break;
                    }
                    case ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd }:
                    {
                        bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            if (scope.Params.TryGetValue(pname, out long pval))
                            {
                                scope.WideParams.TryGetValue(pname, out var wb);
                                EmitParameter(scope, proto, pd.Type, decl, pname, pval, isLocal, false, sm,
                                    scope.WideParams.ContainsKey(pname) ? wb : null);
                            }
                        }
                        break;
                    }
                    case NetDeclarationSyntax nd:
                    {
                        var ti = ResolveDataType(nd.Type, scope, proto, sm);
                        int netType = NetTypeFromToken(nd.NetType.Kind);
                        foreach (var decl in nd.Declarators.Nodes)
                        {
                            string name = decl.Name.ValueText;
                            if (name.Length > 0)
                                EmitSignalDecl(scope, proto, name, ti, isNet: true, decl, isPort: false, sm, netType: netType);
                        }
                        break;
                    }
                    case DataDeclarationSyntax dd:
                    {
                        var ti = ResolveDataType(dd.Type, scope, proto, sm);
                        foreach (var decl in dd.Declarators.Nodes)
                        {
                            string name = decl.Name.ValueText;
                            if (name.Length > 0)
                                EmitSignalDecl(scope, proto, name, ti, isNet: false, decl, isPort: false, sm);
                        }
                        break;
                    }
                    case HierarchyInstantiationSyntax hi:
                    {
                        string subDefName = hi.Type.ValueText;
                        if (interfaces.ContainsKey(subDefName))
                        {
                            referencedVifDefs.Add(subDefName);
                            foreach (var hiInst in hi.Instances.Nodes)
                            {
                                string subName = hiInst.Decl?.Name.ValueText ?? "";
                                if (subName.Length == 0) continue;
                                var subNode = db.Create(UhdmObjectType.InterfaceInst);
                                subNode.Parent = proto;
                                SetLoc(subNode, hiInst, sm);
                                subNode.SetString("VpiDefName", "work@" + subDefName);
                                subNode.SetString("VpiName", subName);
                                subNode.SetString("VpiFullName", ifcName + "." + subName);
                                // InterfaceInst has no Modules relation; nested interfaces belong here.
                                proto.AddListRef("Interfaces", subNode);
                            }
                        }
                        break;
                    }
                }
            }

            foreach (var fd in protoFuncs)
                PreElaborateFunctionSignature(fd, scope, sm);
            foreach (var dpi in flatMembers.OfType<DPIImportSyntax>())
                EnsureFunctionSignature(scope.Functions.GetValueOrDefault(ExtractNameText(dpi.Method.Name)));
            foreach (var fd in protoFuncs)
                ElaborateFunctionBody(fd, scope, sm);

            return proto;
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

        private void CollectBindDirective(BindDirectiveSyntax bd, string? within, SourceManager sm)
        {
            if (bd.Instantiation is not HierarchyInstantiationSyntax hi) return;
            string raw = ExtractNameText(bd.Target);
            string tgt = raw;
            int dot = raw.LastIndexOf('.');
            if (dot >= 0) tgt = raw[(dot + 1)..];
            if (tgt.Length == 0) return;
            if (bd.TargetInstances is not { } listed) bindEntries.Add(new BindEntry(tgt, raw, null, within, hi, sm));
            else
                foreach (var name in listed.Targets.Nodes)
                    bindEntries.Add(new BindEntry(tgt, raw, InstancePath(name), within, hi, sm));
        }

        private static string InstancePath(NameSyntax name)
        {
            string path = string.Concat(CovergroupWriter.Text(name).Split(' '));
            return path.StartsWith("$root.", StringComparison.Ordinal) ? path["$root.".Length..] : path;
        }

        private void CollectBindsInMembers(IReadOnlyList<MemberSyntax> members, string? within, SourceManager sm)
        {
            foreach (var m in members)
            {
                if (m is BindDirectiveSyntax bd) CollectBindDirective(bd, within, sm);
                else if (m is GenerateRegionSyntax gr) CollectBindsInMembers(gr.Members.Items, within, sm);
                else if (m is GenerateBlockSyntax gb) CollectBindsInMembers(gb.Members.Items, within, sm);
            }
        }

        // The module of every instance elaborated so far, by path.
        private readonly Dictionary<string, string> moduleOfInstance = new(StringComparer.Ordinal);

        // A listed name is a path from the top, or from the instance or generate block that holds the directive.
        private bool BindsInstance(BindEntry entry, string path)
        {
            if (entry.Instance == path) return true;
            if (entry.Within is null || entry.Instance is null || !path.EndsWith("." + entry.Instance, StringComparison.Ordinal)) return false;
            string from = path[..^(entry.Instance.Length + 1)];
            string? module;
            while (!moduleOfInstance.TryGetValue(from, out module) && from.LastIndexOf('.') is > 0 and var dot) from = from[..dot];
            return module == entry.Within;
        }

        private void CheckBindInstances()
        {
            foreach (var entry in bindEntries)
                if (entry is { Instance: not null, Used: false })
                    AddError($"VFE_BIND {Place(entry.Instantiation, entry.Sm)} bind lists {entry.Instance}, but there is no instance of {entry.RawTarget} with that name");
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
            SourceManager sm)
        {
            if (attrs.Items.Length == 0) return;
            foreach (var inst in attrs.Items)
            {
                foreach (var spec in inst.Specs.Nodes)
                {
                    string aname = spec.Name.ValueText;
                    if (aname.Length == 0) continue;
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

        private static bool IsUnitScopeRef(NameSyntax? name) => name switch
        {
            KeywordNameSyntax { Kind: SyntaxKind.UnitScope } => true,
            SystemNameSyntax { SystemIdentifier.ValueText: "$unit" } => true,
            _ => false,
        };

        private static string FormatUdpField(UdpFieldBaseSyntax? field) => field switch
        {
            UdpSimpleFieldSyntax sf => sf.Field.RawText,
            UdpEdgeFieldSyntax ef => "(" + ef.First.RawText + ef.Second.RawText + ")",
            _ => string.Empty,
        };

        private void ElaborateUdpDefinitions(UhdmNode design)
        {
            foreach (var (uname, (syntax, sm)) in udps)
            {
                var defn = db.Create(UhdmObjectType.UdpDefn);
                defn.Parent = design;
                SetLoc(defn, syntax, sm);
                defn.SetString("VpiDefName", uname);

                var portOrder = new List<(string Name, bool IsOutput, bool IsReg, EqualsValueClauseSyntax? Init)>();
                var body = syntax.Body;
                if (syntax.PortList is AnsiUdpPortListSyntax ansi)
                {
                    foreach (var decl in ansi.Ports.Nodes)
                    {
                        if (decl is UdpOutputPortDeclSyntax outDecl)
                        {
                            portOrder.Add((outDecl.Name.ValueText, true, !outDecl.Reg.IsEmpty, outDecl.Initializer));
                        }
                        else if (decl is UdpInputPortDeclSyntax inDecl)
                        {
                            foreach (var id in inDecl.Names.Nodes)
                                portOrder.Add((id.Identifier.ValueText, false, false, null));
                        }
                    }
                }
                else if (syntax.PortList is NonAnsiUdpPortListSyntax nonAnsi)
                {
                    var declInfo = new Dictionary<string, (bool IsOutput, bool IsReg, EqualsValueClauseSyntax? Init)>(StringComparer.Ordinal);
                    foreach (var decl in body.PortDecls.Nodes)
                    {
                        if (decl is UdpOutputPortDeclSyntax outDecl)
                            declInfo[outDecl.Name.ValueText] = (true, !outDecl.Reg.IsEmpty, outDecl.Initializer);
                        else if (decl is UdpInputPortDeclSyntax inDecl)
                            foreach (var id in inDecl.Names.Nodes)
                                declInfo[id.Identifier.ValueText] = (false, false, null);
                    }
                    foreach (var pid in nonAnsi.Ports.Nodes)
                    {
                        string pname = pid.Identifier.ValueText;
                        if (declInfo.TryGetValue(pname, out var info))
                            portOrder.Add((pname, info.IsOutput, info.IsReg, info.Init));
                        else
                            portOrder.Add((pname, portOrder.Count == 0, false, null));
                    }
                }

                UhdmNode? outIo = null;
                bool outIsReg = false;
                EqualsValueClauseSyntax? outInit = null;
                foreach (var (pname, isOutput, isReg, initClause) in portOrder)
                {
                    var io = db.Create(UhdmObjectType.IoDecl);
                    io.Parent = defn;
                    io.SetString("VpiName", pname);
                    io.SetInt("VpiDirection", isOutput ? UhdmVpi.VpiOutput : UhdmVpi.VpiInput);
                    defn.AddListRef("Io_decls", io);
                    if (isOutput)
                    {
                        outIo ??= io;
                        outIsReg |= isReg;
                        outInit ??= initClause;
                    }
                }

                bool hasEdgeOrState = outIsReg || body.InitialStmt != null || outInit != null ||
                    body.Entries.Items.Any(e => e.Current != null || e.Inputs.Items.Any(f =>
                        f is UdpEdgeFieldSyntax ||
                        (f is UdpSimpleFieldSyntax sf && sf.Field.RawText is "r" or "f" or "p" or "n" or "*" or "R" or "F" or "P" or "N")));
                defn.SetInt("VpiPrimType", hasEdgeOrState ? 2 : 1);

                var initExpr = body.InitialStmt?.Value ?? outInit?.Expr;
                string? initTarget = body.InitialStmt is { } initS && !initS.Name.IsEmpty
                    ? initS.Name.ValueText
                    : outIo?.Name;
                if (initExpr is not null)
                {
                    var initNode = db.Create(UhdmObjectType.Initial);
                    initNode.Parent = defn;
                    if (body.InitialStmt is not null) SetLoc(initNode, body.InitialStmt, sm);
                    else SetLoc(initNode, initExpr, sm);
                    var assign = db.Create(UhdmObjectType.Assignment);
                    assign.Parent = initNode;
                    SetLoc(assign, initExpr, sm);
                    assign.SetBool("VpiBlocking", true);
                    assign.SetRef("Lhs", MakeRefObj(initTarget ?? string.Empty, outIo, assign));
                    assign.SetRef("Rhs", LowerExpr(initExpr, rootScope, assign, sm));
                    initNode.SetRef("Stmt", assign);
                    defn.SetRef("Initial", initNode);
                }

                foreach (var entry in body.Entries.Items)
                {
                    var row = db.Create(UhdmObjectType.TableEntry);
                    row.Parent = defn;
                    SetLoc(row, entry, sm);
                    string ins = string.Join(',', entry.Inputs.Items.Select(FormatUdpField));
                    string nextVal = FormatUdpField(entry.Next);
                    string val = entry.Current is not null
                        ? $"{ins}:{FormatUdpField(entry.Current)}:{nextVal}"
                        : $"{ins}:{nextVal}";
                    row.SetString("VpiValue", val);
                    row.SetInt("VpiSize", entry.Inputs.Items.Length);
                    defn.AddListRef("Table_entrys", row);
                }

                design.AddListRef("AllUdps", defn);
                udpDefnNodes[uname] = defn;
            }
        }

        private UhdmNode SynthesizeTopUdpModule(string uname, UhdmNode udpDef, UhdmNode design)
        {
            var top = db.Create(UhdmObjectType.ModuleInst);
            top.Parent = design;
            top.SetString("VpiDefName", uname);
            top.SetString("VpiName", uname);
            top.SetString("VpiFullName", uname);
            top.SetBool("VpiTopModule", true);

            var udp = db.Create(UhdmObjectType.Udp);
            udp.Parent = top;
            udp.SetString("VpiDefName", uname);
            udp.SetString("VpiName", "_udp_" + uname);
            udp.SetString("VpiFullName", uname + "._udp_" + uname);
            udp.SetRef("Udp_defn", udpDef);

            int idx = 0;
            foreach (var ioDef in udpDef.GetFieldList("Io_decls"))
            {
                string pname = ioDef.Name;
                long dir = ioDef.GetFieldInt("VpiDirection");
                var net = db.Create(UhdmObjectType.LogicNet);
                net.Parent = top;
                net.SetString("VpiName", pname);
                net.SetString("VpiFullName", uname + "." + pname);
                net.SetInt("VpiSize", 1);
                net.SetInt("VpiNetType", UhdmVpi.VpiWire);
                top.AddListRef("Nets", net);

                var port = db.Create(UhdmObjectType.Port);
                port.Parent = top;
                port.SetString("VpiName", pname);
                port.SetInt("VpiDirection", dir);
                port.SetInt("VpiSize", 1);
                port.SetInt("VpiPortIndex", idx + 1);
                port.SetRef("Low_conn", MakeRefObj(pname, net, port));
                top.AddListRef("Ports", port);

                var term = db.Create(UhdmObjectType.PrimTerm);
                term.Parent = udp;
                term.SetInt("VpiTermIndex", idx);
                term.SetInt("VpiDirection", dir);
                term.SetRef("Expr", MakeRefObj(pname, net, term));
                udp.AddListRef("Prim_terms", term);
                idx++;
            }

            top.AddListRef("Primitives", udp);
            return top;
        }

    }
}
