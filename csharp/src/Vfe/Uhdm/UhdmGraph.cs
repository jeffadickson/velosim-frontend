using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using RailwayForge;
using Vfe.Diagnostics;

namespace Vfe.Uhdm;

/// <summary>
/// C# 15 type union representing any populated UHDM field value.
/// </summary>
public union UhdmFieldValue(
    bool,
    long,
    ulong,
    uint,
    ushort,
    string,
    UhdmNode,
    IReadOnlyList<UhdmNode>);

/// <summary>
/// Zero-boxing internal field storage slot, 16 bytes. A scalar lives in <see cref="Scalar"/>, and <see cref="Ref"/> then holds
/// a shared marker for its type. Otherwise <see cref="Ref"/> is the value, and its type is the tag.
/// </summary>
internal struct UhdmSlot
{
    public const byte Empty = 0;
    public const byte BoolTag = 1;
    public const byte Int64Tag = 2;
    public const byte UInt64Tag = 3;
    public const byte UInt32Tag = 4;
    public const byte UInt16Tag = 5;
    public const byte StringTag = 6;
    public const byte NodeTag = 7;
    public const byte ListTag = 8;

    public long Scalar;
    public object? Ref;

    private sealed class ScalarMark(byte tag) { public readonly byte Tag = tag; }
    private static readonly ScalarMark[] ScalarMarks =
        [new(Empty), new(BoolTag), new(Int64Tag), new(UInt64Tag), new(UInt32Tag), new(UInt16Tag)];

    /// <summary>
    /// Setting a string, node or list tag changes nothing, so assign <see cref="Ref"/> as well.
    /// </summary>
    public byte Tag
    {
        readonly get => Ref switch
        {
            null => Empty,
            ScalarMark mark => mark.Tag,
            string => StringTag,
            UhdmNode => NodeTag,
            _ => ListTag,
        };
        set
        {
            if (value == Empty) Ref = null;
            else if (value <= UInt16Tag) Ref = ScalarMarks[value];
        }
    }

    public readonly bool HasValue => Ref is not null;
}

/// <summary>
/// Clean-room .NET 11 UHDM node across all 208 concrete UHDM classes with zero-boxing flat storage,
/// O(1) FrozenDictionary VPI traversal, and ReadOnlySpan&lt;char&gt; field lookups.
/// </summary>
public sealed class UhdmNode
{
    private readonly UhdmClassSpec spec;

    // Only fields that have been set take a slot. A class has 14 fields on average and a node
    // sets about 3 of them. Bit i of present says field i is set, and the slots in use are in
    // field order.
    private static readonly UhdmSlot s_unset;
    private UInt128 present;
    private UhdmSlot[] slots = [];

    internal UhdmNode(UhdmClassSpec spec, ulong uhdmId)
    {
        this.spec = spec;
        UhdmId = uhdmId;
        if (spec.TotalFieldCount > MaxFields)
            throw new InvalidOperationException($"{spec.Name} has {spec.TotalFieldCount} fields, more than the {MaxFields} a node can track.");
    }

    internal UhdmClassSpec Spec => spec;

    private const int MaxFields = 128;

    /// <summary>Bit i says that field i has been set.</summary>
    internal UInt128 Present => present;

    /// <summary>The fields that have been set, in field order.</summary>
    internal ReadOnlySpan<UhdmSlot> SetSlots => slots.AsSpan(0, (int)UInt128.PopCount(present));

    internal Span<UhdmSlot> MutableSlots => slots.AsSpan(0, (int)UInt128.PopCount(present));

    /// <summary>The field's slot, or an empty one when the field was never set.</summary>
    internal ref readonly UhdmSlot GetSlot(int field)
    {
        var bit = UInt128.One << field;
        if ((present & bit) == UInt128.Zero) return ref s_unset;
        return ref slots[(int)UInt128.PopCount(present & (bit - UInt128.One))];
    }

    /// <summary>The field's slot, added if needed. Adding another field moves the slots, so don't hold on to it.</summary>
    internal ref UhdmSlot AddSlot(int field)
    {
        var bit = UInt128.One << field;
        int at = (int)UInt128.PopCount(present & (bit - UInt128.One));
        if ((present & bit) != UInt128.Zero) return ref slots[at];
        int count = (int)UInt128.PopCount(present);
        if (count == slots.Length)
        {
            // Reserve the common field count on first use. References and
            // operations dominate sparse graphs, while ports and logic
            // variables usually outgrow both the three and six slot arrays.
            int capacity = count != 0 ? count + Math.Max(count / 2, 3) : ObjectType switch
            {
                UhdmObjectType.RefTypespec or UhdmObjectType.Begin => 1,
                UhdmObjectType.RefObj or UhdmObjectType.Operation => 2,
                UhdmObjectType.Constant => 5,
                UhdmObjectType.LogicVar => 7,
                UhdmObjectType.Port => 8,
                _ => 3,
            };
            Array.Resize(ref slots, Math.Min(capacity, spec.TotalFieldCount));
        }
        Array.Copy(slots, at, slots, at + 1, count - at);
        slots[at] = default;
        present |= bit;
        return ref slots[at];
    }

    public UhdmObjectType ObjectType => (UhdmObjectType)spec.UhdmType;
    public int VpiType => spec.VpiType;
    public string ClassName => spec.Name;
    public ulong UhdmId { get; set; }
    public UhdmNode? Parent { get; set; }
    public string File { get; set; } = string.Empty;
    public uint LineNo { get; set; }
    public uint EndLineNo { get; set; }
    public ushort ColumnNo { get; set; }
    public ushort EndColumnNo { get; set; }

    /// <summary>The node's number in the file being written. See <see cref="UhdmSharing"/>.</summary>
    internal uint SaveIndex;

    public string Name => GetString(UhdmVpi.VpiName);
    public string DefName => GetString(UhdmVpi.VpiDefName);
    public string FullName => GetString(UhdmVpi.VpiFullName);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public UhdmNode? One(int vpiRelation)
    {
        if (vpiRelation == UhdmVpi.VpiParent) return Parent;
        if (spec.FlatVpiRelationSlot.TryGetValue(vpiRelation, out var pair) && pair.SingleSlot >= 0)
            return GetSlot(pair.SingleSlot).Ref as UhdmNode;
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IReadOnlyList<UhdmNode> Many(int vpiRelation)
    {
        if (spec.FlatVpiRelationSlot.TryGetValue(vpiRelation, out var pair) && pair.VectorSlot >= 0)
            return GetSlot(pair.VectorSlot).Ref as List<UhdmNode> ?? (IReadOnlyList<UhdmNode>)[];
        return [];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SlotToInt(in UhdmSlot slot) => slot.Tag switch
    {
        UhdmSlot.BoolTag or UhdmSlot.Int64Tag or UhdmSlot.UInt64Tag or UhdmSlot.UInt32Tag or UhdmSlot.UInt16Tag => slot.Scalar,
        _ => 0L,
    };

    public long GetInt(int vpiProperty)
    {
        switch (vpiProperty)
        {
            case UhdmVpi.VpiType: return VpiType;
            case UhdmVpi.VpiLineNo: return LineNo;
            case UhdmVpi.VpiColumnNo: return ColumnNo;
            case UhdmVpi.VpiEndLineNo: return EndLineNo;
            case UhdmVpi.VpiEndColumnNo: return EndColumnNo;
        }
        return spec.FlatVpiPropertySlot.TryGetValue(vpiProperty, out int slotIdx)
            ? SlotToInt(in GetSlot(slotIdx))
            : 0L;
    }

    public bool GetBool(int vpiProperty) => GetInt(vpiProperty) != 0;

    public string GetString(int vpiProperty)
    {
        if (vpiProperty == UhdmVpi.VpiFile) return File;
        if (spec.FlatVpiPropertySlot.TryGetValue(vpiProperty, out int slotIdx))
        {
            string value = GetSlot(slotIdx).Ref as string ?? string.Empty;
            if (vpiProperty == UhdmVpi.VpiFullName)
            {
                if (value.Length == 0) value = ComputeFullName();
                string localName = GetString(UhdmVpi.VpiName);
                return value.Length > 0 && value != localName ? value : string.Empty;
            }
            return value;
        }
        return string.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string GetFieldString(ReadOnlySpan<char> fieldName) =>
        spec.FlatFieldSpanLookup.TryGetValue(fieldName, out int slotIdx)
            ? GetSlot(slotIdx).Ref as string ?? string.Empty
            : string.Empty;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetFieldInt(ReadOnlySpan<char> fieldName) =>
        spec.FlatFieldSpanLookup.TryGetValue(fieldName, out int slotIdx)
            ? SlotToInt(in GetSlot(slotIdx))
            : 0L;

    public bool GetFieldBool(ReadOnlySpan<char> fieldName) => GetFieldInt(fieldName) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public UhdmNode? GetFieldRef(ReadOnlySpan<char> fieldName) =>
        spec.FlatFieldSpanLookup.TryGetValue(fieldName, out int slotIdx)
            ? GetSlot(slotIdx).Ref as UhdmNode
            : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IReadOnlyList<UhdmNode> GetFieldList(ReadOnlySpan<char> fieldName) =>
        spec.FlatFieldSpanLookup.TryGetValue(fieldName, out int slotIdx)
            ? GetSlot(slotIdx).Ref as List<UhdmNode> ?? (IReadOnlyList<UhdmNode>)[]
            : [];

    public bool TryGetFieldValue(ReadOnlySpan<char> fieldName, out UhdmFieldValue value)
    {
        if (spec.FlatFieldSpanLookup.TryGetValue(fieldName, out int slotIdx))
        {
            ref readonly var s = ref GetSlot(slotIdx);
            switch (s.Tag)
            {
                case UhdmSlot.BoolTag: value = s.Scalar != 0; return true;
                case UhdmSlot.Int64Tag: value = s.Scalar; return true;
                case UhdmSlot.UInt64Tag: value = unchecked((ulong)s.Scalar); return true;
                case UhdmSlot.UInt32Tag: value = unchecked((uint)s.Scalar); return true;
                case UhdmSlot.UInt16Tag: value = unchecked((ushort)s.Scalar); return true;
                case UhdmSlot.StringTag when s.Ref is string str: value = str; return true;
                case UhdmSlot.NodeTag when s.Ref is UhdmNode n: value = n; return true;
                case UhdmSlot.ListTag when s.Ref is List<UhdmNode> list: value = (IReadOnlyList<UhdmNode>)list; return true;
            }
        }
        value = default;
        return false;
    }

    public UhdmNode SetString(string fieldName, string value)
    {
        if (spec.FlatFieldIndexByName.TryGetValue(fieldName, out int slotIdx))
        {
            ref var s = ref AddSlot(slotIdx);
            s.Ref = value;
            s.Scalar = 0;
            s.Tag = UhdmSlot.StringTag;
            return this;
        }
        throw new ArgumentException($"UHDM class '{ClassName}' has no string field '{fieldName}'.", nameof(fieldName));
    }

    public UhdmNode SetInt(string fieldName, long value)
    {
        if (spec.FlatFieldIndexByName.TryGetValue(fieldName, out int slotIdx))
        {
            ref var s = ref AddSlot(slotIdx);
            s.Ref = null;
            switch (spec.FlatFieldKinds[slotIdx])
            {
                case UhdmFieldKind.Bool:
                    s.Scalar = value != 0 ? 1L : 0L;
                    s.Tag = UhdmSlot.BoolTag;
                    break;
                case UhdmFieldKind.UInt64:
                    s.Scalar = value;
                    s.Tag = UhdmSlot.UInt64Tag;
                    break;
                case UhdmFieldKind.UInt32:
                    s.Scalar = unchecked((uint)value);
                    s.Tag = UhdmSlot.UInt32Tag;
                    break;
                case UhdmFieldKind.UInt16:
                    s.Scalar = unchecked((ushort)value);
                    s.Tag = UhdmSlot.UInt16Tag;
                    break;
                default:
                    s.Scalar = value;
                    s.Tag = UhdmSlot.Int64Tag;
                    break;
            }
            return this;
        }
        throw new ArgumentException($"UHDM class '{ClassName}' has no integer field '{fieldName}'.", nameof(fieldName));
    }

    public UhdmNode SetBool(string fieldName, bool value) => SetInt(fieldName, value ? 1L : 0L);

    public UhdmNode SetRef(string fieldName, UhdmNode? target)
    {
        if (spec.FlatFieldIndexByName.TryGetValue(fieldName, out int slotIdx))
        {
            ref var s = ref AddSlot(slotIdx);
            s.Scalar = 0;
            if (target is null)
            {
                s.Ref = null;
                s.Tag = UhdmSlot.Empty;
            }
            else
            {
                s.Ref = target;
                s.Tag = UhdmSlot.NodeTag;
            }
            return this;
        }
        throw new ArgumentException($"UHDM class '{ClassName}' has no reference field '{fieldName}'.", nameof(fieldName));
    }

    public UhdmNode AddListRef(string fieldName, UhdmNode target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (spec.FlatFieldIndexByName.TryGetValue(fieldName, out int slotIdx))
        {
            ref var s = ref AddSlot(slotIdx);
            if (s.Ref is not List<UhdmNode> list)
            {
                // Most operations are unary or binary. Larger operand lists
                // grow normally, including concatenations and ternaries.
                list = ObjectType == UhdmObjectType.Operation && fieldName == "Operands"
                    ? new List<UhdmNode>(2) : [];
                s.Ref = list;
                s.Scalar = 0;
                s.Tag = UhdmSlot.ListTag;
            }
            list.Add(target);
            return this;
        }
        throw new ArgumentException($"UHDM class '{ClassName}' has no list reference field '{fieldName}'.", nameof(fieldName));
    }

    public bool RemoveListRef(string fieldName, UhdmNode target)
    {
        if (spec.FlatFieldIndexByName.TryGetValue(fieldName, out int slotIdx) &&
            GetSlot(slotIdx).Ref is List<UhdmNode> list)
        {
            return list.Remove(target);
        }
        return false;
    }

    internal string ComputeFullName()
    {
        if (ObjectType == UhdmObjectType.ModuleInst && Parent is { ObjectType: UhdmObjectType.ModuleInst })
            return DefName;
        List<string> names = [with(capacity: 8)];
        UhdmNode? cur = this;
        var visited = new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance);
        bool colon = false;
        while (cur is not null && visited.Add(cur) && visited.Count <= 128)
        {
            if (cur.ObjectType == UhdmObjectType.Design) break;
            if (cur.ObjectType is UhdmObjectType.Package or UhdmObjectType.ClassDefn) colon = true;
            string n = cur.Name.Length > 0 ? cur.Name : cur.DefName;
            bool skip = cur.ObjectType is UhdmObjectType.MethodFuncCall or UhdmObjectType.MethodTaskCall
                or UhdmObjectType.FuncCall or UhdmObjectType.TaskCall or UhdmObjectType.SysFuncCall or UhdmObjectType.SysTaskCall
                || cur.Parent?.ObjectType == UhdmObjectType.RefObj;
            if (n.Length > 0 && !skip) names.Add(n);
            cur = cur.Parent;
        }
        if (names.Count == 0) return string.Empty;
        names.Reverse();
        var sb = new StringBuilder();
        for (int i = 0; i < names.Count; i++)
        {
            if (i > 0) sb.Append(colon && i == 1 ? "::" : ".");
            sb.Append(names[i]);
        }
        return sb.ToString();
    }
}

/// <summary>
/// C# 15 extension blocks for ergonomic UHDM node and object type queries.
/// </summary>
public static class UhdmExtensions
{
    extension(UhdmNode node)
    {
        public UhdmNode? this[int vpiRelation] => node.One(vpiRelation);

        public bool IsScope => node.ObjectType is UhdmObjectType.Design or UhdmObjectType.ModuleInst
            or UhdmObjectType.GenScope or UhdmObjectType.GenScopeArray or UhdmObjectType.Package
            or UhdmObjectType.Begin or UhdmObjectType.NamedBegin or UhdmObjectType.Function or UhdmObjectType.Task;

        public bool IsSignal => node.ObjectType is UhdmObjectType.LogicNet or UhdmObjectType.LogicVar
            or UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or UhdmObjectType.BitVar
            or UhdmObjectType.ByteVar or UhdmObjectType.ShortIntVar or UhdmObjectType.LongIntVar
            or UhdmObjectType.ArrayNet or UhdmObjectType.ArrayVar or UhdmObjectType.StructVar
            or UhdmObjectType.EnumVar;
    }

    extension(UhdmObjectType type)
    {
        public bool IsConcrete => UhdmSchema.TryGetByUhdmType((uint)type) is not null;
        public string ClassName => UhdmSchema.TryGetByUhdmType((uint)type)?.Name ?? type.ToString();
    }
}

/// <summary>
/// Clean-room .NET 11 UHDM database container with wire-compatible Cap'n Proto .uhdm load/save.
/// </summary>
public sealed class UhdmDatabase
{
    private const string BadSymbol = "@@BAD_SYMBOL@@";
    private readonly Dictionary<uint, List<UhdmNode>> factories = [];
    private readonly List<string> elaborationErrors = [];
    private ulong nextObjectId;

    public uint Version { get; private set; } = UhdmVpi.FormatVersion;

    public IReadOnlyList<string> Errors => elaborationErrors;

    // These are elaboration events. Reopening a packed graph must not replay them.
    internal readonly List<int> ParameterDisplays = [];
    /// <summary>Signed integer displays emitted by completed constant calls in source execution order.</summary>
    public IReadOnlyList<int> ConstantDisplays => ParameterDisplays;

    internal readonly List<string> SeverityMessages = [];
    /// <summary>Messages of $info and $warning elaboration tasks (IEEE 1800-2023 20.11), in elaboration order.</summary>
    public IReadOnlyList<string> ElaborationMessages => SeverityMessages;

    public void AddElaborationError(string message) => elaborationErrors.Add(message);
    // For a second form of code that is already lowered. A form that cannot be built is left out.
    internal void DropElaborationErrors(int count) => elaborationErrors.RemoveRange(count, elaborationErrors.Count - count);

    public IReadOnlyList<UhdmNode> Designs =>
        factories.TryGetValue((uint)UhdmObjectType.Design, out var list) ? list : [];

    internal IReadOnlyList<UhdmNode> NodesOf(UhdmObjectType type) =>
        factories.TryGetValue((uint)type, out var list) ? list : [];

    public UhdmNode Create(UhdmObjectType type)
    {
        var spec = UhdmSchema.GetByUhdmType(type);
        var node = new UhdmNode(spec, ++nextObjectId);
        ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(factories, spec.UhdmType, out bool exists);
        if (!exists || list is null) list = [];
        list.Add(node);
        return node;
    }

    /// <summary>Puts other nodes in the place of some, wherever a field refers to them.</summary>
    internal void Replace(IReadOnlyDictionary<UhdmNode, UhdmNode> replaced)
    {
        foreach (var nodes in factories.Values)
            foreach (var node in nodes)
            {
                foreach (ref var slot in node.MutableSlots)
                {
                    if (slot.Ref is UhdmNode one && replaced.TryGetValue(one, out var other)) slot.Ref = other;
                    else if (slot.Ref is List<UhdmNode> list)
                        for (int i = 0; i < list.Count; i++)
                            if (replaced.TryGetValue(list[i], out var element)) list[i] = element;
                }
                if (node.Parent is { } parent && replaced.TryGetValue(parent, out var owner)) node.Parent = owner;
            }
    }

    public IReadOnlyList<UhdmNode> GetFactory(UhdmObjectType type) =>
        factories.TryGetValue((uint)type, out var list) ? list : [];

    /// <summary>
    /// Loads a Cap'n Proto packed UHDM database from disk as a RailwayForge <see cref="Result{T, TError}"/>.
    /// </summary>
    public static Result<UhdmDatabase, VfeError> TryLoad(string path, long? maxUnpackedBytes = null,
        long? traversalLimitWords = null, int nestingLimit = CapnpMessageReader.DefaultNestingLimit) =>
        Result.Try(
            () => File.ReadAllBytes(path),
            ex => (VfeError)new VfeError.SourceRead(path, ex.Message, ex.GetType().Name))
            .Bind((maxUnpackedBytes, traversalLimitWords, nestingLimit), static (bytes, s) =>
                TryLoad(bytes.AsSpan(), s.maxUnpackedBytes, s.traversalLimitWords, s.nestingLimit));

    /// <summary>
    /// Loads a Cap'n Proto packed UHDM database from bytes as a RailwayForge <see cref="Result{T, TError}"/>.
    /// </summary>
    public static Result<UhdmDatabase, VfeError> TryLoad(ReadOnlySpan<byte> packedBytes, long? maxUnpackedBytes = null,
        long? traversalLimitWords = null, int nestingLimit = CapnpMessageReader.DefaultNestingLimit)
    {
        var readerRes = CapnpMessageReader.TryFromPacked(packedBytes, maxUnpackedBytes, traversalLimitWords, nestingLimit);
        if (!readerRes.TryGetValue(out var reader, out var readErr))
            return readErr;

        return Result.Try(
            () => LoadFromReader(reader),
            static ex => ex is InvalidDataException && ex.Message.StartsWith("Cap'n Proto", StringComparison.Ordinal)
                ? (VfeError)new VfeError.CapnpFormat(ex.Message)
                : new VfeError.UhdmFormat(ex.Message));
    }

    public static UhdmDatabase Load(string path, long? maxUnpackedBytes = null,
        long? traversalLimitWords = null, int nestingLimit = CapnpMessageReader.DefaultNestingLimit) =>
        Load(File.ReadAllBytes(path), maxUnpackedBytes, traversalLimitWords, nestingLimit);

    public static UhdmDatabase Load(ReadOnlySpan<byte> packedBytes, long? maxUnpackedBytes = null,
        long? traversalLimitWords = null, int nestingLimit = CapnpMessageReader.DefaultNestingLimit) =>
        LoadFromReader(CapnpMessageReader.FromPacked(packedBytes, maxUnpackedBytes, traversalLimitWords, nestingLimit));

    private static UhdmDatabase LoadFromReader(CapnpMessageReader reader)
    {
        var root = reader.GetRootStruct();
        if (root.IsNull) throw new InvalidDataException("UHDM Cap'n Proto root struct is null.");

        uint version = root.ReadUInt32(0);
        if (version != UhdmVpi.FormatVersion)
            throw new InvalidDataException($"Unsupported UHDM binary version {version} (expected {UhdmVpi.FormatVersion}).");

        var db = new UhdmDatabase { Version = version, nextObjectId = root.ReadUInt32(4) };
        var symbolList = root.ReadList(UhdmSchema.RootSymbolsPointerSlot);
        var symbols = new string[symbolList.Count];
        for (int i = 0; i < symbolList.Count; i++) symbols[i] = symbolList.ReadText(i);

        List<(uint UhdmType, CapnpList CapList)> factoryLists = [with(capacity: 32)];
        foreach (var spec in UhdmSchema.ConcreteClasses)
        {
            if (spec.RootFactoryPointerSlot < 0) continue;
            var capList = root.ReadList(spec.RootFactoryPointerSlot);
            if (capList.Count == 0) continue;
            factoryLists.Add((spec.UhdmType, capList));
            List<UhdmNode> nodes = [with(capacity: capList.Count)];
            for (int i = 0; i < capList.Count; i++) nodes.Add(new UhdmNode(spec, 0));
            db.factories[spec.UhdmType] = nodes;
        }

        foreach (var (uhdmType, capList) in factoryLists)
        {
            var nodes = db.factories[uhdmType];
            for (int i = 0; i < capList.Count; i++)
                PopulateChain(db, symbols, nodes[i], capList.ReadStruct(i));
        }
        return db;
    }

    private static void PopulateChain(UhdmDatabase db, string[] symbols, UhdmNode node, CapnpStruct topStruct)
    {
        var cur = topStruct;
        var chain = node.Spec.Chain;
        var bases = node.Spec.ChainFieldBases;

        for (int level = 0; level < chain.Length; level++)
        {
            var spec = chain[level];
            int slotBase = bases[level];
            var fields = spec.Fields;
            for (int f = 0; f < fields.Length; f++)
            {
                var field = fields[f];
                UhdmSlot slot = default;
                switch (field.Kind)
                {
                    case UhdmFieldKind.Symbol:
                    {
                        string s = ResolveSymbol(symbols, cur.ReadUInt64(field.Offset));
                        if (s.Length > 0) { slot.Ref = s; slot.Tag = UhdmSlot.StringTag; }
                        break;
                    }
                    case UhdmFieldKind.Bool:
                        slot.Scalar = cur.ReadBool(field.Offset) ? 1L : 0L;
                        slot.Tag = UhdmSlot.BoolTag;
                        break;
                    case UhdmFieldKind.Int64:
                        slot.Scalar = cur.ReadInt64(field.Offset);
                        slot.Tag = UhdmSlot.Int64Tag;
                        break;
                    case UhdmFieldKind.UInt64:
                        slot.Scalar = unchecked((long)cur.ReadUInt64(field.Offset));
                        slot.Tag = UhdmSlot.UInt64Tag;
                        break;
                    case UhdmFieldKind.UInt32:
                        slot.Scalar = cur.ReadUInt32(field.Offset);
                        slot.Tag = UhdmSlot.UInt32Tag;
                        break;
                    case UhdmFieldKind.UInt16:
                        slot.Scalar = cur.ReadUInt16(field.Offset);
                        slot.Tag = UhdmSlot.UInt16Tag;
                        break;
                    case UhdmFieldKind.ObjRef:
                        if (ResolveObjIndex(db, cur.ReadStruct(field.Offset)) is { } objTarget)
                        {
                            slot.Ref = objTarget;
                            slot.Tag = UhdmSlot.NodeTag;
                        }
                        break;
                    case UhdmFieldKind.FactoryRef:
                        if (ResolveFactoryIndex(db, field.TargetUhdmType, cur.ReadUInt64(field.Offset)) is { } facTarget)
                        {
                            slot.Ref = facTarget;
                            slot.Tag = UhdmSlot.NodeTag;
                        }
                        break;
                    case UhdmFieldKind.ObjList:
                    {
                        var list = cur.ReadList(field.Offset);
                        if (list.Count > 0)
                        {
                            List<UhdmNode> result = [with(capacity: list.Count)];
                            for (int k = 0; k < list.Count; k++)
                                if (ResolveObjIndex(db, list.ReadStruct(k)) is { } target) result.Add(target);
                            if (result.Count > 0) { slot.Ref = result; slot.Tag = UhdmSlot.ListTag; }
                        }
                        break;
                    }
                    case UhdmFieldKind.FactoryList:
                    {
                        var list = cur.ReadList(field.Offset);
                        if (list.Count > 0)
                        {
                            List<UhdmNode> result = [with(capacity: list.Count)];
                            for (int k = 0; k < list.Count; k++)
                                if (ResolveFactoryIndex(db, field.TargetUhdmType, list.ReadUInt64(k)) is { } target) result.Add(target);
                            if (result.Count > 0) { slot.Ref = result; slot.Tag = UhdmSlot.ListTag; }
                        }
                        break;
                    }
                }
                if (slot.HasValue) node.AddSlot(slotBase + f) = slot;
            }
            cur = cur.ReadStruct(0);
        }

        if (!cur.IsNull)
        {
            node.UhdmId = cur.ReadUInt64(UhdmSchema.AnyUhdmIdByteOffset);
            node.Parent = ResolveObjIndex(db, cur.ReadStruct(UhdmSchema.AnyVpiParentPtrSlot));
            node.File = ResolveSymbol(symbols, cur.ReadUInt64(UhdmSchema.AnyVpiFileByteOffset));
            node.LineNo = cur.ReadUInt32(UhdmSchema.AnyVpiLineNoByteOffset);
            node.EndLineNo = cur.ReadUInt32(UhdmSchema.AnyVpiEndLineNoByteOffset);
            node.ColumnNo = cur.ReadUInt16(UhdmSchema.AnyVpiColumnNoByteOffset);
            node.EndColumnNo = cur.ReadUInt16(UhdmSchema.AnyVpiEndColumnNoByteOffset);
        }
    }

    private static string ResolveSymbol(string[] symbols, ulong rawId)
    {
        if (rawId == 0 || rawId >= (ulong)symbols.Length) return string.Empty;
        string s = symbols[(int)rawId];
        return s == BadSymbol ? string.Empty : s;
    }

    private static UhdmNode? ResolveObjIndex(UhdmDatabase db, CapnpStruct objIndex)
    {
        if (objIndex.IsNull) return null;
        ulong oneBased = objIndex.ReadUInt64(UhdmSchema.ObjIndexByteOffset);
        if (oneBased == 0) return null;
        return ResolveFactoryIndex(db, objIndex.ReadUInt32(UhdmSchema.ObjTypeByteOffset), oneBased);
    }

    private static UhdmNode? ResolveFactoryIndex(UhdmDatabase db, uint uhdmType, ulong oneBased)
    {
        if (oneBased == 0 || !db.factories.TryGetValue(uhdmType, out var list)) return null;
        ulong zeroBased = oneBased - 1;
        if (zeroBased >= (ulong)list.Count)
            throw new InvalidDataException($"UHDM reference index {oneBased} out of bounds for factory type {uhdmType}.");
        return list[(int)zeroBased];
    }

    /// <summary>
    /// Saves the UHDM database to disk as a RailwayForge <see cref="Result{TError}"/> without leaking IO exceptions.
    /// </summary>
    public Result<VfeError> TrySave(string path) =>
        Result.Try(
            () => Save(path),
            ex => (VfeError)new VfeError.IoWrite(path, ex.Message, ex.GetType().Name));

    public void Save(string path)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } dir)
            Directory.CreateDirectory(dir);
        var writer = Serialize(null);
        using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 0);
        writer.WritePacked(output);
    }

    /// <summary>
    /// Write a fresh protected graph. Never reuse a cache entry or overwrite
    /// an existing graph. Stage beside the destination for a single rename.
    /// </summary>
    public Result<VfeError> TrySaveProtected(string path,string key) =>
        Result.Try(() =>
        {
            var bytes=ToIdentifierProtectedBytes(key);
            string destination=Path.GetFullPath(path);
            var folder=Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(folder);
            var temporary=Path.Combine(folder,Path.GetRandomFileName());
            bool staged=false;
            try
            {
                using (var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    staged=true;
                    output.Write(bytes);
                }
                File.Move(temporary,destination);
                staged=false;
            }
            finally { if (staged) File.Delete(temporary); }
        },ex=>(VfeError)new VfeError.IoWrite(path,ex.Message,ex.GetType().Name));

    public byte[] ToPackedBytes() => Serialize(null).ToPackedBytes();

    /// <summary>
    /// Export a scalar-class graph under keyed identifiers without modifying
    /// the source database. Literal program output is deliberately preserved.
    /// Unsupported symbol payloads fail before a result is produced.
    /// </summary>
    public byte[] ToIdentifierProtectedBytes(string key) => Serialize(new ProtectedNames(key)).ToPackedBytes();

    private CapnpMessageWriter Serialize(ProtectedNames? protection)
    {
        try
        {
            return Serialize(protection, UhdmSharing.Number(factories));
        }
        finally
        {
            UhdmSharing.Clear(factories);
        }
    }

    private CapnpMessageWriter Serialize(ProtectedNames? protection, Dictionary<uint, int> counts)
    {
        var symbolMap = new Dictionary<string, ulong>(256, StringComparer.Ordinal) { [BadSymbol] = 0 };
        List<string> symbolList = [with(capacity: 256), BadSymbol];
        ulong Intern(string? value)
        {
            if (string.IsNullOrEmpty(value) || value == BadSymbol) return 0UL;
            ref ulong id = ref CollectionsMarshal.GetValueRefOrAddDefault(symbolMap, value, out bool exists);
            if (exists) return id;
            id = (ulong)symbolList.Count;
            symbolList.Add(value);
            return id;
        }

        // One delegate for the whole graph, not one per node.
        Func<string?, ulong> intern = Intern;
        var writer = new CapnpMessageWriter();
        int rootStart = writer.AllocateStruct(0, UhdmSchema.RootDataWords, UhdmSchema.RootPointerCount);
        writer.SetUInt32(rootStart, 0, Version);
        writer.SetUInt32(rootStart, 4, (uint)nextObjectId);

        // Root slot 0: designs (List(ObjIndexType)) for full cross-implementation UHDM compatibility
        if (factories.TryGetValue((uint)UhdmObjectType.Design, out var designList) && designList.Count > 0)
        {
            int dPtrWord = rootStart + UhdmSchema.RootDataWords + UhdmSchema.RootDesignsPointerSlot;
            int dElemStart = writer.AllocateCompositeStructList(dPtrWord, designList.Count,
                UhdmSchema.ObjIndexDataWords, UhdmSchema.ObjIndexPointerCount);
            for (int i = 0; i < designList.Count; i++)
                WriteObjIndex(writer, dElemStart + i * UhdmSchema.ObjIndexDataWords, designList[i]);
        }

        foreach (var spec in UhdmSchema.ConcreteClasses)
        {
            if (spec.RootFactoryPointerSlot < 0) continue;
            if (!factories.TryGetValue(spec.UhdmType, out var list) || counts[spec.UhdmType] == 0) continue;

            // The elements of a list all have the size that the fullest of them needs.
            UInt128 present = UInt128.Zero;
            foreach (var node in list)
                if (IsWritten(node)) present |= node.Present;
            var (dataWords, pointerCount) = LevelSize(spec, 0, present);

            int listPtrWord = rootStart + UhdmSchema.RootDataWords + spec.RootFactoryPointerSlot;
            int elemWord = writer.AllocateCompositeStructList(listPtrWord, counts[spec.UhdmType], dataWords, pointerCount);
            foreach (var node in list)
            {
                if (!IsWritten(node)) continue;
                WriteNodeChain(writer, node, elemWord, dataWords, intern, protection);
                elemWord += dataWords + pointerCount;
            }
        }

        int symPtrWord = rootStart + UhdmSchema.RootDataWords + UhdmSchema.RootSymbolsPointerSlot;
        int symListStart = writer.AllocatePointerList(symPtrWord, symbolList.Count);
        for (int i = 0; i < symbolList.Count; i++) writer.WriteText(symListStart + i, symbolList[i]);

        return writer;
    }

    private static bool IsWritten(UhdmNode node) => node.SaveIndex is not 0 and < UhdmSharing.Copy;

    /// <summary>The number under which a reader finds this node, or 0 when it is not in the file.</summary>
    private static ulong FileIndex(UhdmNode node) => node.SaveIndex & ~UhdmSharing.Copy;

    private static void WriteObjIndex(CapnpMessageWriter writer, int word, UhdmNode target)
    {
        writer.SetUInt64(word, UhdmSchema.ObjIndexByteOffset, FileIndex(target));
        writer.SetUInt32(word, UhdmSchema.ObjTypeByteOffset, target.Spec.UhdmType);
    }

    /// <summary>
    /// The words and pointers that one level of a node needs for the fields that are set. Cap'n Proto readers take
    /// whatever lies past the end of a struct as zero, so the rest is not stored.
    /// </summary>
    private static (int DataWords, int PointerCount) LevelSize(UhdmClassSpec node, int level, UInt128 present)
    {
        var fields = node.Chain[level].Fields;
        int dataWords = 0;
        int pointerCount = 1; // Pointer 0 leads to the next level.
        ulong set = (ulong)(present >> node.ChainFieldBases[level]);
        if (fields.Length < 64) set &= (1UL << fields.Length) - 1;
        for (; set != 0; set &= set - 1)
        {
            var field = fields[System.Numerics.BitOperations.TrailingZeroCount(set)];
            if (field.Kind is UhdmFieldKind.ObjRef or UhdmFieldKind.ObjList or UhdmFieldKind.FactoryList)
                pointerCount = Math.Max(pointerCount, field.Offset + 1);
            else
                dataWords = Math.Max(dataWords, (field.Kind == UhdmFieldKind.Bool ? field.Offset >> 6 : field.Offset >> 3) + 1);
        }
        return (dataWords, pointerCount);
    }

    private static void WriteNodeChain(CapnpMessageWriter writer, UhdmNode node, int curStart, int dataWords,
        Func<string?, ulong> intern, ProtectedNames? protection)
    {
        var chain = node.Spec.Chain;
        var bases = node.Spec.ChainFieldBases;
        Span<ulong> stackIndices = stackalloc ulong[64];

        for (int level = 0; level < chain.Length; level++)
        {
            int slotBase = bases[level];
            int ptrBase = curStart + dataWords;
            var fields = chain[level].Fields;

            for (int f = 0; f < fields.Length; f++)
            {
                ref readonly var slot = ref node.GetSlot(slotBase + f);
                if (!slot.HasValue) continue;
                var field = fields[f];

                switch (field.Kind)
                {
                    case UhdmFieldKind.Symbol:
                        if (slot.Ref is string s) writer.SetUInt64(curStart, field.Offset, intern(protection?.Symbol(node,field.Name,s) ?? s));
                        break;
                    case UhdmFieldKind.Bool:
                        writer.SetBool(curStart, field.Offset, slot.Scalar != 0);
                        break;
                    case UhdmFieldKind.Int64:
                        writer.SetInt64(curStart, field.Offset, slot.Scalar);
                        break;
                    case UhdmFieldKind.UInt64:
                        writer.SetUInt64(curStart, field.Offset, unchecked((ulong)slot.Scalar));
                        break;
                    case UhdmFieldKind.UInt32:
                        writer.SetUInt32(curStart, field.Offset, unchecked((uint)slot.Scalar));
                        break;
                    case UhdmFieldKind.UInt16:
                        writer.SetUInt16(curStart, field.Offset, unchecked((ushort)slot.Scalar));
                        break;
                    case UhdmFieldKind.ObjRef:
                    {
                        if (slot.Ref is UhdmNode target && FileIndex(target) != 0)
                            WriteObjIndex(writer, writer.AllocateStruct(ptrBase + field.Offset, UhdmSchema.ObjIndexDataWords,
                                UhdmSchema.ObjIndexPointerCount), target);
                        break;
                    }
                    case UhdmFieldKind.FactoryRef:
                    {
                        if (slot.Ref is UhdmNode target && FileIndex(target) is not 0 and var index)
                        {
                            RequireFactory(node, field, target);
                            writer.SetUInt64(curStart, field.Offset, index);
                        }
                        break;
                    }
                    case UhdmFieldKind.ObjList:
                    {
                        if (slot.Ref is List<UhdmNode> items && items.Count > 0)
                        {
                            int elemStart = writer.AllocateCompositeStructList(ptrBase + field.Offset, items.Count, UhdmSchema.ObjIndexDataWords, UhdmSchema.ObjIndexPointerCount);
                            for (int k = 0; k < items.Count; k++)
                                if (FileIndex(items[k]) != 0) WriteObjIndex(writer, elemStart + k * UhdmSchema.ObjIndexDataWords, items[k]);
                        }
                        break;
                    }
                    case UhdmFieldKind.FactoryList:
                    {
                        if (slot.Ref is List<UhdmNode> items && items.Count > 0)
                        {
                            Span<ulong> raw = items.Count <= stackIndices.Length
                                ? stackIndices.Slice(0, items.Count)
                                : new ulong[items.Count];
                            for (int k = 0; k < items.Count; k++)
                            {
                                raw[k] = FileIndex(items[k]);
                                if (raw[k] != 0) RequireFactory(node, field, items[k]);
                            }
                            writer.AllocateUInt64List(ptrBase + field.Offset, raw);
                        }
                        break;
                    }
                }
            }

            if (level + 1 < chain.Length)
            {
                (dataWords, int pointerCount) = LevelSize(node.Spec, level + 1, node.Present);
                curStart = writer.AllocateStruct(ptrBase, dataWords, pointerCount);
                continue;
            }
            int anyStart = writer.AllocateStruct(ptrBase, UhdmSchema.AnyDataWords, UhdmSchema.AnyPointerCount);
            writer.SetUInt64(anyStart, UhdmSchema.AnyUhdmIdByteOffset, node.UhdmId);
            writer.SetUInt64(anyStart, UhdmSchema.AnyVpiFileByteOffset, intern(protection?.Name(node.File) ?? node.File));
            writer.SetUInt32(anyStart, UhdmSchema.AnyVpiLineNoByteOffset, node.LineNo);
            writer.SetUInt32(anyStart, UhdmSchema.AnyVpiEndLineNoByteOffset, node.EndLineNo);
            writer.SetUInt16(anyStart, UhdmSchema.AnyVpiColumnNoByteOffset, node.ColumnNo);
            writer.SetUInt16(anyStart, UhdmSchema.AnyVpiEndColumnNoByteOffset, node.EndColumnNo);
            if (node.Parent is { } parent && FileIndex(parent) != 0)
                WriteObjIndex(writer, writer.AllocateStruct(anyStart + UhdmSchema.AnyDataWords + UhdmSchema.AnyVpiParentPtrSlot,
                    UhdmSchema.ObjIndexDataWords, UhdmSchema.ObjIndexPointerCount), parent);
        }
    }

    // Such a field stores an index alone. A node of another type would be read back as an unrelated object.
    private static void RequireFactory(UhdmNode node, UhdmFieldSpec field, UhdmNode target)
    {
        if (target.Spec.UhdmType != field.TargetUhdmType)
            throw new InvalidDataException($"{node.File}:{node.LineNo} {node.ClassName}.{field.Name} cannot refer to a {target.ClassName} ({target.Name})");
    }

    public string DumpSummary()
    {
        var sb = new StringBuilder();
        void DumpScope(UhdmNode scope, int indent)
        {
            string pad = new(' ', indent * 2);
            sb.Append(pad).Append(scope.ClassName).Append(' ').Append(scope.Name);
            if (scope.DefName.Length > 0) sb.Append(" (").Append(scope.DefName).Append(')');
            sb.Append('\n');
            foreach (var p in scope.Many(UhdmVpi.VpiParamAssign))
                sb.Append(pad).Append("  param ").Append(p.One(UhdmVpi.VpiLhs)?.Name ?? "?")
                  .Append(" = ").Append(p.One(UhdmVpi.VpiRhs)?.GetFieldString("VpiValue") ?? "?").Append('\n');
            foreach (var p in scope.Many(UhdmVpi.VpiPort))
            {
                string ds = p.GetInt(UhdmVpi.VpiDirection) switch
                {
                    UhdmVpi.VpiInput => "input",
                    UhdmVpi.VpiOutput => "output",
                    UhdmVpi.VpiInout => "inout",
                    _ => "port",
                };
                sb.Append(pad).Append("  ").Append(ds).Append(' ').Append(p.Name).Append('\n');
            }
            foreach (var n in scope.Many(UhdmVpi.VpiNet))
                sb.Append(pad).Append("  net ").Append(n.Name).Append(" [").Append(n.GetInt(UhdmVpi.VpiSize)).Append("]\n");
            foreach (var v in scope.Many(UhdmVpi.VpiVariables))
                sb.Append(pad).Append("  var ").Append(v.Name).Append(" (").Append(v.ClassName).Append(") [").Append(v.GetInt(UhdmVpi.VpiSize)).Append("]\n");
            foreach (var ca in scope.Many(UhdmVpi.VpiContAssign))
                sb.Append(pad).Append("  cont_assign (").Append(ca.LineNo).Append(")\n");
            foreach (var pr in scope.Many(UhdmVpi.VpiProcess))
                sb.Append(pad).Append("  process ").Append(pr.ClassName).Append(" (alwaysType=").Append(pr.GetInt(UhdmVpi.VpiAlwaysType)).Append(")\n");
            foreach (var tf in scope.Many(UhdmVpi.VpiTaskFunc))
                sb.Append(pad).Append("  ").Append(tf.ClassName).Append(' ').Append(tf.Name).Append('\n');
            foreach (var gsa in scope.Many(UhdmVpi.VpiGenScopeArray))
            {
                sb.Append(pad).Append("  gen_scope_array ").Append(gsa.Name).Append('\n');
                foreach (var gs in gsa.Many(UhdmVpi.VpiGenScope))
                    DumpScope(gs, indent + 2);
            }
            foreach (var child in scope.Many(UhdmVpi.VpiModule))
                DumpScope(child, indent + 1);
        }

        foreach (var d in Designs)
        {
            sb.Append("design ").Append(d.Name).Append(" (elaborated=")
              .Append(d.GetBool(UhdmVpi.VpiElaborated) ? "true" : "false").Append(")\n");
            foreach (var top in d.Many(UhdmVpi.UhdmtopModules))
                DumpScope(top, 1);
        }
        return sb.ToString();
    }
}
