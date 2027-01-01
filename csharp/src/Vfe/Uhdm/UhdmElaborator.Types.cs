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

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Names that one range of an enumeration, such as A[0:9], may declare.
        private const int MaxEnumNames = 1 << 20;

        private UhdmNode WrapRefTypespec(UhdmNode? actualTs, UhdmNode parent)
        {
            var rt = db.Create(UhdmObjectType.RefTypespec);
            rt.Parent = parent;
            if (actualTs is not null)
            {
                if (actualTs.Name.Length > 0) rt.SetString("VpiName", actualTs.Name);
                rt.SetRef("Actual_typespec", actualTs);
            }
            return rt;
        }

        private (long Left, long Right)? EvalDimRange(VariableDimensionSyntax dim, ScopeContext scope, bool allowZeroCount=true)
        {
            if (dim.Specifier is not RangeDimensionSpecifierSyntax rds) return null;
            if (rds.Selector is RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } rs)
            {
                if (EvalConst(rs.Left, scope) is long l && EvalConst(rs.Right, scope) is long r)
                    return (l, r);
            }
            else if (rds.Selector is BitSelectSyntax bs)
            {
                // Preserve the existing zero-count module graph compatibility
                // convention. Class storage requires a positive fixed count.
                if (EvalConst(bs.Expr,scope) is long sz && (sz>0 || allowZeroCount && sz==0))
                    return (0,Math.Max(0,sz-1));
            }
            return null;
        }

        // Without its range a vector would quietly be one bit wide.
        private (long Left, long Right)? PackedRange(VariableDimensionSyntax dim, ScopeContext scope, SourceManager? sm)
        {
            if (EvalDimRange(dim, scope) is { } range) return range;
            if (dim.Specifier is RangeDimensionSpecifierSyntax)
                AddError($"VFE_UNRESOLVED_RANGE {(sm is null ? "" : Place(dim, sm) + " ")}the range of a vector isn't constant, or takes too long to calculate");
            return null;
        }

        // A wholly unqualified struct has no per-member mode map.
        // Remember complete integral layouts separately so enum leaves
        // never enter the raw packed-bits sampler.
        private readonly HashSet<UhdmNode> plainStructures=new(ReferenceEqualityComparer.Instance);
        // Qualify only declarations whose members are all scalar strings.
        // The graph's nominal string width is never a storage layout.
        private readonly HashSet<UhdmNode> stringRecords=new(ReferenceEqualityComparer.Instance);

        private TypeInfo ResolveDataType(DataTypeSyntax? dt, ScopeContext scope, UhdmNode? owner, SourceManager sm)
        {
            var info = TypeInfo.Default;
            if (dt is null)
            {
                var ts = db.Create(UhdmObjectType.LogicTypespec);
                ts.Parent = owner;
                info.Typespec = ts;
                return info;
            }

            // A chandle is opaque. Keep its identity distinct from packed
            // integers even though the native runtime uses a 64-bit slot.
            if (dt.Kind==SyntaxKind.CHandleType)
            {
                var handle=db.Create(UhdmObjectType.ChandleTypespec);
                handle.Parent=owner;
                SetLoc(handle,dt,sm);
                return new TypeInfo {Typespec=handle,Width=64,IsTwoState=true,VarKind=UhdmObjectType.ChandleVar};
            }
            if (dt.Kind == SyntaxKind.VoidType)
            {
                var vts = db.Create(UhdmObjectType.VoidTypespec);
                vts.Parent = owner;
                SetLoc(vts, dt, sm);
                // Functions always get a return variable. The void typespec marks it
                // as valueless, but it still needs a real UHDM object kind.
                return new TypeInfo { Typespec = vts, Width = 0, IsTwoState = true, VarKind = UhdmObjectType.LogicVar };
            }
            if (dt.Kind==SyntaxKind.EventType)
            {
                var evTs=db.Create(UhdmObjectType.EventTypespec);
                evTs.Parent=owner;
                SetLoc(evTs,dt,sm);
                return new TypeInfo {Typespec=evTs,Width=64,IsTwoState=true,VarKind=UhdmObjectType.NamedEvent};
            }
            if (dt is TypeReferenceSyntax reference)
            {
                if (reference.Expr is DataTypeSyntax type)
                    return ResolveDataType(type, scope, owner, sm);
                if (TryInferExprType(reference.Expr, scope, owner, sm) is { Typespec: not null } resolved)
                    return resolved;
                var at = reference.TypeKeyword.Location;
                AddError($"VFE_UNSUPPORTED_TYPE_REFERENCE {sm.GetFileName(at)}:{sm.GetLineNumber(at)} expected a declared scalar or data type");
                return info;
            }

            if (dt.Kind == SyntaxKind.ShortRealType)
            {
                var ts = db.Create(UhdmObjectType.ShortRealTypespec);
                ts.Parent = owner;
                SetLoc(ts, dt, sm);
                return new TypeInfo { Typespec = ts, Width = 32, IsTwoState = true, IsSigned = true, VarKind = UhdmObjectType.ShortRealVar };
            }

            if (dt.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType)
            {
                var ts=db.Create(UhdmObjectType.RealTypespec);
                ts.Parent=owner;
                SetLoc(ts,dt,sm);
                return new TypeInfo {Typespec=ts,Width=64,IsTwoState=true,IsSigned=true,VarKind=UhdmObjectType.RealVar};
            }

            // A SystemVerilog string owns a variable-length byte sequence.
            // The nominal width is the graph's handle convention. Consumers
            // must select string operations from the type, never that width.
            if (dt.Kind==SyntaxKind.StringType)
            {
                var ts=db.Create(UhdmObjectType.StringTypespec);
                ts.Parent=owner;
                SetLoc(ts,dt,sm);
                return new TypeInfo {Typespec=ts,Width=64,IsTwoState=true,VarKind=UhdmObjectType.StringVar};
            }

            switch (dt)
            {
                case ImplicitTypeSyntax imp:
                {
                    info.IsSigned = imp.Signing.Kind == TokenKind.SignedKeyword;
                    var ts = db.Create(UhdmObjectType.LogicTypespec);
                    ts.Parent = owner;
                    ts.SetBool("VpiSigned", info.IsSigned);
                    ApplyPackedDims(imp.Dimensions.Items, scope, ts, ref info, sm);
                    info.Typespec = ts;
                    info.VarKind = UhdmObjectType.LogicVar;
                    return info;
                }
                case IntegerTypeSyntax it when it.Kind is SyntaxKind.LogicType or SyntaxKind.RegType or SyntaxKind.BitType:
                {
                    bool isBit = it.Kind == SyntaxKind.BitType;
                    info.IsSigned = it.Signing.Kind == TokenKind.SignedKeyword;
                    info.IsTwoState = isBit;
                    var ts = db.Create(isBit ? UhdmObjectType.BitTypespec : UhdmObjectType.LogicTypespec);
                    ts.Parent = owner;
                    SetLoc(ts, dt, sm);
                    ts.SetBool("VpiSigned", info.IsSigned);
                    ApplyPackedDims(it.Dimensions.Items, scope, ts, ref info, sm);
                    info.Typespec = ts;
                    info.VarKind = isBit ? UhdmObjectType.BitVar : UhdmObjectType.LogicVar;
                    return info;
                }
                case IntegerTypeSyntax it:
                {
                    bool isUnsigned = it.Signing.Kind == TokenKind.UnsignedKeyword;
                    UhdmObjectType tsKind;
                    switch (it.Kind)
                    {
                        case SyntaxKind.ByteType:     info.Width = 8;  info.IsTwoState = true;  info.IsSigned = !isUnsigned; tsKind = UhdmObjectType.ByteTypespec; info.VarKind = UhdmObjectType.ByteVar; break;
                        case SyntaxKind.ShortIntType: info.Width = 16; info.IsTwoState = true;  info.IsSigned = !isUnsigned; tsKind = UhdmObjectType.ShortIntTypespec; info.VarKind = UhdmObjectType.ShortIntVar; break;
                        case SyntaxKind.IntType:      info.Width = 32; info.IsTwoState = true;  info.IsSigned = !isUnsigned; tsKind = UhdmObjectType.IntTypespec; info.VarKind = UhdmObjectType.IntVar; break;
                        case SyntaxKind.LongIntType:  info.Width = 64; info.IsTwoState = true;  info.IsSigned = !isUnsigned; tsKind = UhdmObjectType.LongIntTypespec; info.VarKind = UhdmObjectType.LongIntVar; break;
                        case SyntaxKind.IntegerType:  info.Width = 32; info.IsTwoState = false; info.IsSigned = !isUnsigned; tsKind = UhdmObjectType.IntegerTypespec; info.VarKind = UhdmObjectType.IntegerVar; break;
                        default:                      info.Width = 64; info.IsTwoState = false; info.IsSigned = false; tsKind = UhdmObjectType.TimeTypespec; info.VarKind = UhdmObjectType.TimeVar; break;
                    }
                    var ts = db.Create(tsKind);
                    ts.Parent = owner;
                    SetLoc(ts, dt, sm);
                    if (tsKind != UhdmObjectType.TimeTypespec) ts.SetBool("VpiSigned", info.IsSigned);
                    info.Typespec = ts;
                    return info;
                }
                case StructUnionTypeSyntax su:
                {
                    bool isUnion = su.Kind == SyntaxKind.UnionType;
                    bool isTagged = isUnion && su.TaggedOrSoft.Kind == TokenKind.TaggedKeyword;
                    if (isTagged && su.Packed.IsEmpty) return ResolveUnpackedTagged(su, scope, owner, sm);
                    var ts = db.Create(isUnion ? UhdmObjectType.UnionTypespec : UhdmObjectType.StructTypespec);
                    ts.Parent = owner;
                    SetLoc(ts, dt, sm);
                    ts.SetBool("VpiPacked", !su.Packed.IsEmpty);
                    if (isTagged) ts.SetBool("VpiTagged", true);
                    bool plain=!isUnion && su.TaggedOrSoft.IsEmpty;
                    bool strings=plain && su.Packed.IsEmpty;
                    HashSet<string>? names=null;
                    bool fixedLayout=su.TaggedOrSoft.IsEmpty && (!isUnion || !su.Packed.IsEmpty);
                    long totalWidth = 0;
                    bool anyFour = false;
                    openRecords.Push(new(StringComparer.Ordinal));
                    foreach (var mem in su.Members.Items)
                    {
                        if (isTagged && mem.Type.Kind == SyntaxKind.VoidType) continue;
                        var mti = ResolveDataType(mem.Type, scope, ts, sm);
                        if (!mti.IsTwoState) anyFour = true;
                        foreach (var decl in mem.Declarators.Nodes)
                        {
                            var tm = db.Create(UhdmObjectType.TypespecMember);
                            tm.Parent = ts;
                            SetLoc(tm, decl, sm);
                            tm.SetString("VpiName", decl.Name.ValueText);
                            memberTypes[tm] = new MemberType(mti, decl);
                            // A field's packed dimensions are independent of
                            // the flattened bit offsets in its enclosing record.
                            if (decl.Dimensions.Count==0 && mti.AliasKind==null && (mti.HasExplicitRange || mti.PackedDims is {Length:>0}))
                                packedFieldAxes[tm]=mti.PackedDims ?? [(mti.Left,mti.Right)];
                            // Preserve qualifiers even if a future consumer
                            // must reject the full layout.
                            plain &= mem.RandomQualifier.IsEmpty && decl.Dimensions.Count==0 &&
                                decl.Initializer==null && mti.Typespec is { } fieldType &&
                                (fieldType.ObjectType is UhdmObjectType.BitTypespec or UhdmObjectType.LogicTypespec or
                                 UhdmObjectType.IntTypespec or UhdmObjectType.LongIntTypespec or
                                 UhdmObjectType.EnumTypespec || plainStructures.Contains(fieldType));
                            strings = strings && mti.VarKind==UhdmObjectType.StringVar && mti.AliasKind==null &&
                                mem.RandomQualifier.IsEmpty && decl.Initializer==null && decl.Dimensions.Count==0 &&
                                (names??=new(StringComparer.Ordinal)).Add(decl.Name.ValueText);
                            tm.SetBool("VpiRandType",mem.RandomQualifier.Kind==TokenKind.RandKeyword);
                            fixedLayout &= (mem.RandomQualifier.IsEmpty || mem.RandomQualifier.Kind==TokenKind.RandKeyword) &&
                                decl.Dimensions.Count==0 && decl.Initializer==null &&
                                (mem.Type is IntegerTypeSyntax {Kind:SyntaxKind.BitType or SyntaxKind.IntType or SyntaxKind.LogicType} ||
                                 (mti.Typespec!=null && scalarLayouts.Contains(mti.Typespec) && mti.Typespec.GetFieldBool("VpiPacked"))) &&
                                (!isUnion || totalWidth==0 || totalWidth==mti.Width);
                            if (decl.Dimensions.Count==1 && SingleArrayRecord(su,scope) &&
                                EvalDimRange(decl.Dimensions[0],scope,false) is { } extent)
                            {
                                var array=db.Create(UhdmObjectType.ArrayTypespec);
                                array.Parent=tm;
                                array.SetInt("VpiArrayType",UhdmVpi.VpiStaticArray);
                                array.AddListRef("Ranges",MakeRange(extent.Left,extent.Right,array));
                                array.SetRef("Elem_typespec",WrapRefTypespec(mti.Typespec,array));
                                tm.SetRef("Typespec",WrapRefTypespec(array,tm));
                                totalWidth+=mti.Width*extent.Right;
                                arrayRecords[ts]=(mti,decl);
                            }
                            else if (isUnion || !su.Packed.IsEmpty || !mem.RandomQualifier.IsEmpty ||
                                mem.Type is not IntegerTypeSyntax ||
                                !AddRecordArray(ts,tm,mti,decl,scope,ref totalWidth))
                            {
                                if (!isUnion && su.Packed.IsEmpty && MapMember(decl, mti, scope, tm, sm) is { } map)
                                {
                                    memberTypes[tm] = new MemberType(mti with { AliasKind = null, MapAlias = null }, decl, map);
                                }
                                else if (!isUnion && su.Packed.IsEmpty && mti.Typespec is not null &&
                                    decl.Dimensions.Count == 1 && decl.Dimensions[0].Specifier is null or QueueDimensionSpecifierSyntax &&
                                    mti.AliasKind is null)
                                {
                                    var arrTs = db.Create(UhdmObjectType.ArrayTypespec);
                                    arrTs.Parent = tm;
                                    SetLoc(arrTs, decl, sm);
                                    arrTs.SetInt("VpiArrayType", decl.Dimensions[0].Specifier is null ? UhdmVpi.VpiDynamicArray : UhdmVpi.VpiQueueArray);
                                    arrTs.SetRef("Elem_typespec", WrapRefTypespec(mti.Typespec, arrTs));
                                    tm.SetRef("Typespec", WrapRefTypespec(arrTs, tm));
                                }
                                else if (!isUnion && su.Packed.IsEmpty && mti.Typespec is not null &&
                                    (decl.Dimensions.Count > 0 || mti.AliasKind is UhdmVpi.VpiStaticArray or UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray))
                                {
                                    List<(long Left, long Right)>? dimRanges = new();
                                    foreach (var dim in decl.Dimensions.Items)
                                    {
                                        if (EvalDimRange(dim, scope, false) is { } dr) dimRanges.Add(dr);
                                        else { dimRanges = null; break; }
                                    }
                                    if (mti.AliasKind is UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray) dimRanges = null;
                                    if (dimRanges is not null && mti.AliasKind == UhdmVpi.VpiStaticArray)
                                    {
                                        if (mti.AliasDims is { Length: > 0 } aDims) dimRanges.AddRange(aDims);
                                        else if (mti.AliasRange is { } aRange) dimRanges.Add(aRange);
                                    }
                                    if (dimRanges is null && ResizableMember(tm, decl, mti, scope) is { } rows)
                                    {
                                        tm.SetRef("Typespec", WrapRefTypespec(rows, tm));
                                    }
                                    else if (dimRanges is { Count: > 0 })
                                    {
                                        UhdmNode curTs = mti.Typespec;
                                        long elemCount = 1;
                                        for (int di = dimRanges.Count - 1; di >= 0; di--)
                                        {
                                            var (dl, dr) = dimRanges[di];
                                            var arrTs = db.Create(UhdmObjectType.ArrayTypespec);
                                            arrTs.Parent = tm;
                                            arrTs.SetInt("VpiArrayType", UhdmVpi.VpiStaticArray);
                                            arrTs.AddListRef("Ranges", MakeRange(dl, dr, arrTs));
                                            if (!ReferenceEquals(curTs, mti.Typespec)) curTs.Parent = arrTs;
                                            arrTs.SetRef("Elem_typespec", WrapRefTypespec(curTs, arrTs));
                                            curTs = arrTs;
                                            long axisLen = Math.Max(1L, Math.Abs(dl - dr) + 1);
                                            elemCount = elemCount > 65536L / axisLen ? 65536L : elemCount * axisLen;
                                        }
                                        tm.SetRef("Typespec", WrapRefTypespec(curTs, tm));
                                        if (mti.VarKind is UhdmObjectType.LogicVar or UhdmObjectType.BitVar or UhdmObjectType.IntVar or
                                                UhdmObjectType.IntegerVar or UhdmObjectType.ByteVar or UhdmObjectType.ShortIntVar or UhdmObjectType.LongIntVar or
                                                UhdmObjectType.EnumVar || IsFlatRecord(mti.Typespec))
                                        {
                                            if (elemCount * mti.Width > 65536)
                                                AddError($"VFE_RECORD_ARRAY {tm.File}:{tm.LineNo} field {tm.Name} exceeds 65536 bits");
                                            else
                                            {
                                                var axes = new ArrayDim[dimRanges.Count];
                                                long stride = 1;
                                                for (int di = axes.Length - 1; di >= 0; di--)
                                                {
                                                    var (dl, dr) = dimRanges[di];
                                                    axes[di] = new ArrayDim(dl, dr, Math.Min(dl, dr), Math.Abs(dl - dr) + 1, stride);
                                                    stride *= axes[di].Length;
                                                }
                                                recordMatrices[curTs] = (axes, mti);
                                            }
                                        }
                                        long extra = Math.Max(0L, elemCount - 1) * Math.Max(1L, mti.Width);
                                        totalWidth += Math.Min(extra, 65536L);
                                    }
                                    else
                                    {
                                        tm.SetRef("Typespec", WrapRefTypespec(mti.Typespec, tm));
                                    }
                                }
                                else
                                {
                                    tm.SetRef("Typespec", WrapRefTypespec(mti.Typespec, tm));
                                }
                            }
                            ts.AddListRef("Members", tm);
                            if (decl.Dimensions.Count == 0 && mti.AliasKind is null) openRecords.Peek()[decl.Name.ValueText] = mti.Width;
                            totalWidth = isUnion ? Math.Max(totalWidth, mti.Width) : totalWidth + mti.Width;
                        }
                    }
                    openRecords.Pop();
                    if (isTagged) totalWidth = AddPackedTag(su, ts, totalWidth, !anyFour, sm);
                    info.Typespec = ts;
                    if (strings && names is {Count:>0}) stringRecords.Add(ts);
                    if (!isUnion && su.Packed.IsEmpty && su.TaggedOrSoft.IsEmpty && su.Members.Count==1 &&
                        su.Members[0] is {RandomQualifier.IsEmpty:true,Type.Kind:SyntaxKind.IntType,Declarators.Count:1} group &&
                        group.Declarators.FirstNode is {Dimensions.Count:1,Initializer:null} sub && UnsignedRowAxis(sub.Dimensions[0]))
                        sparseLayouts[ts]=su;
                    if (!isUnion && su.Packed.IsEmpty && su.TaggedOrSoft.IsEmpty && su.Members.Count>0 &&
                        su.Members.Items.All(m=>m.RandomQualifier.IsEmpty && m.Type.Kind==SyntaxKind.IntType &&
                            m.Declarators.Nodes.All(d=>d.Initializer==null && d.Dimensions.Count==2 &&
                                d.Dimensions.Items.All(axis=>EvalDimRange(axis,scope,false)!=null))))
                        matrixLayouts[ts]=su;
                    BindRecordDefaults(su,ts,scope,totalWidth);
                    if (plain && totalWidth>0) plainStructures.Add(ts);
                    if (fixedLayout && totalWidth>0) scalarLayouts.Add(ts);
                    if (!su.Packed.IsEmpty && su.Dimensions.Count > 0)
                    {
                        var allDims = new List<(long Left, long Right)>(su.Dimensions.Count + 1);
                        foreach (var dim in su.Dimensions.Items)
                            if (PackedRange(dim, scope, sm) is (long dl, long dr)) allDims.Add((dl, dr));
                        if (allDims.Count > 0)
                        {
                            long innerW = Math.Max(1L, totalWidth);
                            allDims.Add((innerW - 1, 0L));
                            long tw = 1;
                            foreach (var (dl, dr) in allDims) tw *= Math.Abs(dl - dr) + 1;
                            var pts = db.Create(UhdmObjectType.LogicTypespec);
                            pts.Parent = owner;
                            pts.SetBool("VpiVector", true);
                            foreach (var (dl, dr) in allDims)
                                pts.AddListRef("Ranges", MakeRange(dl, dr, pts));
                            info.Typespec = pts;
                            info.Width = Math.Max(1L, tw);
                            // IEEE 1800-2023 7.4.1: outer packed dimensions are unsigned.
                            info.IsSigned = false;
                            info.IsTwoState = !anyFour;
                            info.VarKind = UhdmObjectType.LogicVar;
                            info.ElemStructTs = ts;
                            info.PackedDims = [.. allDims];
                            elemStructTsByTs[pts] = ts;
                            packedDimsByTs[pts] = info.PackedDims;
                            return info;
                        }
                    }
                    info.Width = Math.Max(1, totalWidth);
                    info.IsSigned = su.Signing.Kind == TokenKind.SignedKeyword;
                    info.IsTwoState = !anyFour;
                    info.VarKind = isUnion ? UhdmObjectType.UnionVar : UhdmObjectType.StructVar;
                    return info;
                }
                case EnumTypeSyntax en:
                {
                    var ts = db.Create(UhdmObjectType.EnumTypespec);
                    ts.Parent = owner;
                    SetLoc(ts, dt, sm);
                    TypeInfo baseTi;
                    if (en.BaseType is not null)
                    {
                        baseTi = ResolveDataType(en.BaseType, scope, ts, sm);
                    }
                    else
                    {
                        baseTi = new TypeInfo { Width = 32, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.IntVar };
                        var bts = db.Create(UhdmObjectType.IntTypespec);
                        bts.Parent = ts;
                        bts.SetBool("VpiSigned", true);
                        baseTi.Typespec = bts;
                    }
                    ts.SetRef("Base_typespec", WrapRefTypespec(baseTi.Typespec, ts));
                    long nextVal = 0;
                    // Only legacy scalar consumers use nextVal for a wide label.
                    // Keep the declared bits through increments and serialization.
                    bool wide=baseTi.Width>64;
                    var wideNext=wide ? ConstBits.FromI64(0,(uint)baseTi.Width,baseTi.IsSigned) : default;
                    void AddEnumConst(string ename, DeclaratorSyntax decl, string? fourStateBin = null)
                    {
                        var ec = db.Create(UhdmObjectType.EnumConst);
                        ec.Parent = ts;
                        SetLoc(ec, decl, sm);
                        ec.SetString("VpiName", ename);
                        ec.SetInt("VpiSize", baseTi.Width);
                        var value = fourStateBin is not null
                            ? ParseTwoStateBitsFromBinStr(fourStateBin, baseTi.IsSigned)
                            : (wide ? wideNext : ConstBits.FromI64(nextVal, (uint)Math.Max(1L, baseTi.Width), baseTi.IsSigned));
                        if (fourStateBin is not null)
                        {
                            ec.SetString("VpiValue", "BIN:" + fourStateBin);
                            ec.SetString("VpiDecompile", FormattableString.Invariant($"{baseTi.Width}'b{fourStateBin}"));
                        }
                        else
                        {
                            string digits=wide ? value.ToHexString() : nextVal.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            ec.SetString("VpiValue", (wide ? "HEX:" : "UINT:")+digits);
                            ec.SetString("VpiDecompile", wide ? FormattableString.Invariant($"{baseTi.Width}'h{digits}") : digits);
                        }
                        ts.AddListRef("Enum_consts", ec);
                        scope.Enums[ename] = new EnumConstInfo(ename, wide || fourStateBin is not null ? value.ToI64() : nextVal, value, ec,
                            baseTi.PackedDims==null && (!baseTi.HasExplicitRange || baseTi.Right==0 && baseTi.Left==baseTi.Width-1));
                        scope.WideParams[ename] = value;
                        unknownLabels |= fourStateBin is not null;
                        if (wide) wideNext=ConstBits.Add(value,ConstBits.FromI64(1,value.Width,value.IsSigned));
                        else nextVal = fourStateBin is not null ? value.ToI64() + 1 : nextVal + 1;
                    }
                    foreach (var decl in en.Members.Nodes)
                    {
                        // An explicit but unresolved label must never become the
                        // next implicit ordinal. It would also change every later key.
                        string? rawFourStateBin = null;
                        if (decl.Initializer?.Expr is { } ie)
                        {
                            // Preserve self-determined concatenation widths and
                            // expand unbased fills to the enum base width.
                            if (wide)
                            {
                                if (EvalConstBits(ie,scope,null,0,(uint)baseTi.Width) is ConstBits raw)
                                    wideNext=CoerceParamBits(ie,raw,((uint)baseTi.Width,baseTi.IsSigned));
                                else if (TryEvalFourStateEnumInit(ie, scope, (int)Math.Clamp(baseTi.Width, 1L, 65536L)) is { } fsBin)
                                {
                                    rawFourStateBin = fsBin;
                                    wideNext = ParseTwoStateBitsFromBinStr(fsBin, baseTi.IsSigned);
                                }
                                else AddError($"VFE_UNRESOLVED_ENUM_VALUE {ts.File}:{sm.GetLineNumber(decl.Name.Location)} {decl.Name.ValueText}");
                            }
                            else if (baseTi.Width is >0 and <=64 &&
                                EvalConstBits(ie,scope,null,0,(uint)baseTi.Width) is ConstBits bits && bits.Width is >0 and <=64)
                                nextVal=CoerceParamBits(ie,bits,((uint)baseTi.Width,baseTi.IsSigned)).ToI64();
                            else if (EvalConst(ie,scope) is long ev) nextVal=ev;
                            else if (TryEvalFourStateEnumInit(ie, scope, (int)Math.Clamp(baseTi.Width, 1L, 64L)) is { } fsBin)
                            {
                                rawFourStateBin = fsBin;
                                nextVal = ParseTwoStateBitsFromBinStr(fsBin, baseTi.IsSigned).ToI64();
                            }
                            else AddError($"VFE_UNRESOLVED_ENUM_VALUE {ts.File}:{sm.GetLineNumber(decl.Name.Location)} {decl.Name.ValueText}");
                        }
                        string baseName = decl.Name.ValueText;
                        if (decl.Dimensions.Items.Length > 0 && EvalDimRange(decl.Dimensions.Items[0], scope) is (long sIdx, long eIdx))
                        {
                            long step = sIdx <= eIdx ? 1 : -1;
                            if ((Int128)Math.Max(sIdx, eIdx) - Math.Min(sIdx, eIdx) >= MaxEnumNames)
                            {
                                AddError($"VFE_ENUM_LIMIT {ts.File}:{sm.GetLineNumber(decl.Name.Location)} {decl.Name.ValueText} declares more than {MaxEnumNames} names");
                                continue;
                            }
                            for (long idx = sIdx; ; idx += step)
                            {
                                AddEnumConst(baseName + idx.ToString(System.Globalization.CultureInfo.InvariantCulture), decl, rawFourStateBin);
                                if (idx == eIdx) break;
                            }
                            continue;
                        }
                        AddEnumConst(baseName, decl, rawFourStateBin);
                    }
                    info.Typespec = ts;
                    info.Width = baseTi.Width;
                    info.IsSigned = baseTi.IsSigned;
                    info.IsTwoState = baseTi.IsTwoState;
                    info.VarKind = UhdmObjectType.EnumVar;
                    if (en.Dimensions.Count != 0)
                    {
                        // After the closing brace each axis indexes whole
                        // enum elements. Keep their type and label width on
                        // the element, and flatten only for storage offsets.
                        var packed = db.Create(UhdmObjectType.PackedArrayTypespec);
                        packed.Parent = owner;
                        SetLoc(packed, dt, sm);
                        ts.Parent = packed;
                        packed.SetRef("Elem_typespec", WrapRefTypespec(ts, packed));
                        packed.SetBool("VpiVector", true);
                        var axes = new List<(long Left, long Right)>();
                        long width = baseTi.Width;
                        foreach (var dimension in en.Dimensions.Items)
                        {
                            if (EvalDimRange(dimension, scope, false) is not (long left, long right) ||
                                left is < int.MinValue or > int.MaxValue || right is < int.MinValue or > int.MaxValue ||
                                width <= 0 || width > 65536 / (Math.Abs(left - right) + 1))
                            {
                                AddError($"VFE_UNSUPPORTED_PACKED_ENUM {ts.File}:{ts.LineNo} expected constant axes and total width in 1..65536");
                                return TypeInfo.Default;
                            }
                            width *= Math.Abs(left - right) + 1;
                            axes.Add((left, right));
                            packed.AddListRef("Ranges", MakeRange(left, right, packed));
                        }
                        if (baseTi.PackedDims is { Length: > 0 }) axes.AddRange(baseTi.PackedDims);
                        else axes.Add(baseTi.HasExplicitRange ? (baseTi.Left, baseTi.Right) : (baseTi.Width - 1, 0L));
                        info.Typespec = packed;
                        info.Width = width;
                        info.HasExplicitRange = true;
                        info.Left = width - 1;
                        info.Right = 0;
                        info.VarKind = info.IsTwoState ? UhdmObjectType.BitVar : UhdmObjectType.LogicVar;
                        info.PackedDims = [.. axes];
                        packedDimsByTs[packed] = info.PackedDims;
                    }
                    return info;
                }
                case NamedTypeSyntax nt:
                {
                    if (nt.Name is IdentifierNameSyntax builtin)
                    {
                        string bn = builtin.Identifier.ValueText;
                        if (scope.LookupTypedef(bn) == null)
                        {
                            if (bn == "process") return ProcessType();
                            if (bn == "semaphore") return SemaphoreType();
                            if (bn == "mailbox") return MailboxType(null);
                        }
                    }
                    if (nt.Name is ClassNameSyntax { Identifier.ValueText: "mailbox" } mbUse &&
                        scope.LookupTypedef("mailbox") == null &&
                        ResolveBuiltinMailbox(mbUse, scope, sm) is { } mbTi)
                        return mbTi;
                    if (nt.Name is ClassNameSyntax applied && scope.LookupTypedef(applied.Identifier.ValueText)?.Typespec?.GetFieldRef("Class_defn") is { } decl &&
                        typeTemplates.ContainsKey(decl))
                    {
                        if (ResolveClassUse(applied,scope,sm) is { } result) return result;
                        AddError($"VFE_UNSUPPORTED_CLASS_ARGUMENT {sm.GetFileName(applied.Identifier.Location)}:{sm.GetLineNumber(applied.Identifier.Location)} invalid or unsupported class type argument");
                        return TypeInfo.Default;
                    }
                    if (nt.Name is IdentifierNameSyntax bare && ValueClass(scope,bare.Identifier.ValueText) is {Default:null})
                    {
                        AddError($"VFE_UNSUPPORTED_CLASS_ARGUMENT {sm.GetFileName(bare.Identifier.Location)}:{sm.GetLineNumber(bare.Identifier.Location)} missing required argument");
                        return TypeInfo.Default;
                    }
                    if (nt.Name is ClassNameSyntax use && ValueClass(scope,use.Identifier.ValueText) is { } template)
                        return SpecializeClass(use,template,sm,scope);
                    if (nt.Name is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax { Identifier.ValueText: "std" } } stdScoped &&
                        scope.LookupTypedef("std") == null && !packages.ContainsKey("std"))
                    {
                        TypeInfo? stdResolved = stdScoped.Right switch
                        {
                            IdentifierNameSyntax { Identifier.ValueText: "process" } => ProcessType(),
                            IdentifierNameSyntax { Identifier.ValueText: "semaphore" } => SemaphoreType(),
                            IdentifierNameSyntax { Identifier.ValueText: "mailbox" } => MailboxType(null),
                            ClassNameSyntax { Identifier.ValueText: "mailbox" } mbCls => ResolveBuiltinMailbox(mbCls, scope, sm),
                            _ => null
                        };
                        if (stdResolved is { } sr) return sr;
                    }
                    if (nt.Name is ScopedNameSyntax packaged && PackageClassUse(packaged,scope,sm) is { } appliedPackage)
                        return appliedPackage;
                    if (nt.Name is ScopedNameSyntax qualified && ClassMemberType(qualified,scope,sm) is { } nested)
                        return nested;
                    IdentifierSelectNameSyntax? selName = null;
                    TypeInfo? btdSel = null;
                    if (nt.Name is ScopedNameSyntax { Separator.Kind: TokenKind.Dot } path)
                    {
                        if (InterfaceMemberType(path,scope,out selName) is not TypeInfo actual)
                        {
                            var missing=db.Create(UhdmObjectType.UnsupportedExpr);
                            SetLoc(missing,nt,sm);
                            AddError($"VFE_INTERFACE_TYPE {missing.File}:{missing.LineNo} cannot bind {new SyntaxPrinter().Print(nt.Name).ToString().Trim()} to an interface typedef");
                            return TypeInfo.Default;
                        }
                        if (selName==null) return actual;
                        btdSel=actual;
                    }
                    else if (nt.Name is IdentifierSelectNameSyntax isn)
                    {
                        selName = isn;
                        btdSel = scope.LookupTypedef(isn.Identifier.ValueText);
                    }
                    else if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax pkgId, Right: IdentifierSelectNameSyntax scIsn })
                    {
                        selName = scIsn;
                        btdSel = PackageTypedef(pkgId.Identifier.ValueText, scIsn.Identifier.ValueText);
                    }
                    if (selName is not null && btdSel is TypeInfo btd &&
                        WrapPackedTypeSelectors(btd, selName.Selectors.Items, scope, owner) is TypeInfo wrappedSel)
                        return wrappedSel;
                    string tname = ExtractNameText(nt.Name);
                    if (scope.LookupTypedef(tname) is TypeInfo td) return td;
                    if (nt.Name is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: var unitLeft, Right: IdentifierNameSyntax unitSym } &&
                        IsUnitScopeRef(unitLeft) && rootScope.LookupTypedef(unitSym.Identifier.ValueText) is TypeInfo utd)
                        return utd;
                    if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym })
                    {
                        // During package construction consult earlier local declarations
                        // directly. A parent scope cannot supply a qualified name.
                        if (owner is { ObjectType: UhdmObjectType.Package } && owner == scope.ScopeNode &&
                            owner.Name == pkg.Identifier.ValueText)
                        {
                            if (scope.Typedefs.TryGetValue(sym.Identifier.ValueText, out var earlier)) return earlier;
                            AddError($"VFE_PACKAGE_TYPE {owner.File}:{owner.LineNo} unknown package type {owner.Name}::{sym.Identifier.ValueText}");
                            return info;
                        }
                        if (PackageTypedef(pkg.Identifier.ValueText, sym.Identifier.ValueText) is TypeInfo td2) return td2;
                    }
                    if (tname == "wreal")
                    {
                        var rts = db.Create(UhdmObjectType.RealTypespec);
                        rts.Parent = owner;
                        rts.SetString("VpiName", "real");
                        info.Typespec = rts;
                        info.Width = 64;
                        info.IsTwoState = true;
                        info.VarKind = UhdmObjectType.RealVar;
                        return info;
                    }
                    var ts = db.Create(UhdmObjectType.LogicTypespec);
                    ts.Parent = owner;
                    ts.SetString("VpiName", tname);
                    info.Typespec = ts;
                    return info;
                }
                case VirtualInterfaceTypeSyntax vit:
                {
                    var ts = db.Create(UhdmObjectType.InterfaceTypespec);
                    ts.Parent = owner;
                    SetLoc(ts, dt, sm);
                    string ifcName = vit.Name.ValueText;
                    string specName = ifcName;
                    if (ifcName.Length > 0 && interfaces.TryGetValue(ifcName, out var idef) && InterfaceHasDeclaredParams(idef))
                    {
                        var namedOv = new Dictionary<string, long>(StringComparer.Ordinal);
                        var orderedOv = new List<long?>();
                        var namedBitsOv = new Dictionary<string, ConstBits>(StringComparer.Ordinal);
                        var orderedBitsOv = new List<ConstBits?>();
                        var namedTypeOv = new Dictionary<string, TypeInfo>(StringComparer.Ordinal);
                        var orderedTypeOv = new List<TypeInfo?>();
                        var namedStrOv = new Dictionary<string, string>(StringComparer.Ordinal);
                        var orderedStrOv = new List<string?>();
                        var namedRealOv = new Dictionary<string, double>(StringComparer.Ordinal);
                        var orderedRealOv = new List<double?>();
                        var namedPortOv = new Dictionary<string, (long Val, ConstBits? Bits)>(StringComparer.Ordinal);
                        if (vit.Parameters is not null)
                        {
                            foreach (var pa in vit.Parameters.Parameters.Nodes)
                            {
                                if (pa is NamedParamAssignmentSyntax npa)
                                {
                                    string pn = npa.Name.ValueText;
                                    if (EvalConstString(npa.Expr, scope) is string sv)
                                        namedStrOv[pn] = sv;
                                    else if (EvalConstReal(npa.Expr, scope) is double rv)
                                        namedRealOv[pn] = rv;
                                    else if (EvalConstBits(npa.Expr, scope, null, 0) is ConstBits bv)
                                    {
                                        namedBitsOv[pn] = bv;
                                        namedOv[pn] = bv.ToI64();
                                        namedPortOv[pn] = (bv.ToI64(), bv);
                                    }
                                    else if (EvalConst(npa.Expr, scope) is long nv)
                                    {
                                        namedOv[pn] = nv;
                                        namedPortOv[pn] = (nv, null);
                                    }
                                    else if (TryResolveTypeExpr(npa.Expr, scope, owner ?? ts, sm) is TypeInfo pti)
                                        namedTypeOv[pn] = pti;
                                }
                                else if (pa is OrderedParamAssignmentSyntax opa)
                                {
                                    if (EvalConstString(opa.Expr, scope) is string sv)
                                    { orderedOv.Add(null); orderedBitsOv.Add(null); orderedTypeOv.Add(null); orderedStrOv.Add(sv); orderedRealOv.Add(null); }
                                    else if (EvalConstReal(opa.Expr, scope) is double rv)
                                    { orderedOv.Add(null); orderedBitsOv.Add(null); orderedTypeOv.Add(null); orderedStrOv.Add(null); orderedRealOv.Add(rv); }
                                    else if (EvalConstBits(opa.Expr, scope, null, 0) is ConstBits bv)
                                    { orderedOv.Add(bv.ToI64()); orderedBitsOv.Add(bv); orderedTypeOv.Add(null); orderedStrOv.Add(null); orderedRealOv.Add(null); }
                                    else if (EvalConst(opa.Expr, scope) is long nv)
                                    { orderedOv.Add(nv); orderedBitsOv.Add(null); orderedTypeOv.Add(null); orderedStrOv.Add(null); orderedRealOv.Add(null); }
                                    else if (TryResolveTypeExpr(opa.Expr, scope, owner ?? ts, sm) is TypeInfo pti)
                                    { orderedOv.Add(null); orderedBitsOv.Add(null); orderedTypeOv.Add(pti); orderedStrOv.Add(null); orderedRealOv.Add(null); }
                                    else
                                    { orderedOv.Add(null); orderedBitsOv.Add(null); orderedTypeOv.Add(null); orderedStrOv.Add(null); orderedRealOv.Add(null); }
                                }
                            }
                        }
                        var iscope = EvalIfaceScopeParams(idef, namedPortOv.Count > 0 ? namedPortOv : null,
                            namedTypeOv, orderedOv, orderedBitsOv, orderedTypeOv,
                            namedStrOv, orderedStrOv, namedRealOv, orderedRealOv,
                            sm, owner ?? ts);
                        specName = FormatIfaceSpecName(ifcName, idef, iscope);
                        ifaceSpecOverrides.TryAdd(specName, new IfaceSpecOverride(
                            ifcName, namedOv, orderedOv, namedBitsOv, orderedBitsOv,
                            namedTypeOv, orderedTypeOv, namedStrOv, orderedStrOv, namedRealOv, orderedRealOv));
                    }
                    if (specName.Length > 0) referencedVifDefs.Add(specName);
                    ts.SetString("VpiDefName", specName);
                    if (vit.Modport is not null)
                    {
                        ts.SetBool("VpiIsModPort", true);
                        ts.SetString("VpiName", specName + "." + vit.Modport.Member.ValueText);
                    }
                    else
                    {
                        ts.SetString("VpiName", specName);
                    }
                    info.Typespec = ts;
                    info.Width = 64;
                    info.IsTwoState = true;
                    info.VarKind = UhdmObjectType.LogicVar;
                    return info;
                }
                default:
                {
                    var ts = db.Create(UhdmObjectType.LogicTypespec);
                    ts.Parent = owner;
                    info.Typespec = ts;
                    return info;
                }
            }
        }

        private void ApplyPackedDims(IReadOnlyList<VariableDimensionSyntax> dimensions, ScopeContext scope, UhdmNode ts, ref TypeInfo info, SourceManager sm)
        {
            if (dimensions.Count == 0) return;
            var dims = new List<(long Left, long Right)>(dimensions.Count);
            foreach (var dim in dimensions)
            {
                if (PackedRange(dim, scope, sm) is (long l, long r))
                    dims.Add((l, r));
            }
            if (dims.Count == 0) return;
            if (dims.Count == 1)
            {
                info.HasExplicitRange = true;
                info.Left = dims[0].Left;
                info.Right = dims[0].Right;
                info.Width = Math.Abs(dims[0].Left - dims[0].Right) + 1;
                ts.SetBool("VpiVector", true);
                ts.AddListRef("Ranges", MakeRange(dims[0].Left, dims[0].Right, ts));
                if (dims[0].Right != 0) shiftedAxisByTs[ts] = [dims[0]];
            }
            else
            {
                long totalWidth = 1;
                foreach (var (l, r) in dims) totalWidth *= Math.Abs(l - r) + 1;
                info.HasExplicitRange = true;
                info.Left = totalWidth - 1;
                info.Right = 0;
                info.Width = totalWidth;
                info.PackedDims = [.. dims];
                info.PackedLevelSigned = new bool[dims.Count];
                info.PackedLevelSigned[0] = info.IsSigned;
                packedDimsByTs[ts] = info.PackedDims;
                packedSignsByTs[ts] = info.PackedLevelSigned;
                ts.SetBool("VpiVector", true);
                // Keep the declared axes available to downstream UHDM readers.
                foreach (var (left, right) in dims)
                    ts.AddListRef("Ranges", MakeRange(left, right, ts));
            }
        }

        // The enumeration at the bottom of a packed type and how many indices lead to one value of it.
        private (UhdmNode Enum, int Indices)? PackedEnum(UhdmNode type)
        {
            if (packedEnumByTs.TryGetValue(type, out var known)) return known;
            int indices = type.ObjectType == UhdmObjectType.PackedArrayTypespec ? type.GetFieldList("Ranges").Count : 0;
            if (indices > 0) type = UnwrapRefTypespec(type.GetFieldRef("Elem_typespec")) ?? type;
            return type.ObjectType == UhdmObjectType.EnumTypespec ? (type, indices) : null;
        }

        private TypeInfo? WrapPackedTypeSelectors(TypeInfo btd, IReadOnlyList<ElementSelectSyntax> selectors,
            ScopeContext scope, UhdmNode? owner, bool requireConstSelectors = false)
        {
            if (selectors.Count == 0) return btd;
            long baseW = Math.Max(1, btd.Width);
            var allDims = new List<(long Left, long Right)>();
            foreach (var sel in selectors)
            {
                if (sel.Selector is RangeSelectSyntax rs)
                {
                    var lv = EvalConst(rs.Left, scope);
                    var rv = EvalConst(rs.Right, scope);
                    if (requireConstSelectors && (lv is null || rv is null)) return null;
                    allDims.Add((lv ?? 0, rv ?? 0));
                }
                else if (sel.Selector is BitSelectSyntax bs)
                {
                    var szv = EvalConst(bs.Expr, scope);
                    if (requireConstSelectors && szv is null) return null;
                    long sz = szv ?? 1;
                    allDims.Add((0, Math.Max(0, sz - 1)));
                }
                else if (requireConstSelectors)
                {
                    return null;
                }
            }
            if (btd.PackedDims is { Length: > 0 })
                allDims.AddRange(btd.PackedDims);
            else if (btd.HasExplicitRange)
                allDims.Add((btd.Left, btd.Right));
            else if (baseW > 1 || (btd.IsSigned && UnwrapToStructTypespec(btd.Typespec) is null)) // One signed bit needs a level to carry its sign
                allDims.Add((baseW - 1, 0));
            long tw = 1;
            foreach (var (l, r) in allDims) tw *= Math.Abs(l - r) + 1;
            var record = UnwrapToStructTypespec(btd.Typespec) ?? btd.ElemStructTs;
            bool bits = btd.IsTwoState && record is null;
            var pts = db.Create(bits ? UhdmObjectType.BitTypespec : UhdmObjectType.LogicTypespec);
            pts.Parent = owner;
            foreach (var (left, right) in allDims)
                pts.AddListRef("Ranges", MakeRange(left, right, pts));
            var wrapped = TypeInfo.Default;
            wrapped.Typespec = pts;
            wrapped.Width = tw;
            // IEEE 1800-2023 7.4.1: adding outer packed dimensions to a
            // typedef does not inherit signedness onto the outer vector.
            wrapped.IsSigned = false;
            wrapped.IsTwoState = btd.IsTwoState;
            if (bits) wrapped.VarKind = UhdmObjectType.BitVar;
            wrapped.ElemStructTs = record;
            wrapped.PackedDims = [.. allDims];
            var pls = new bool[allDims.Count];
            if (btd.PackedLevelSigned is { Length: > 0 } bpls)
            {
                for (int k = 0; k < bpls.Length && selectors.Count + k < pls.Length; k++)
                    pls[selectors.Count + k] = bpls[k];
            }
            else if (selectors.Count < pls.Length)
            {
                pls[selectors.Count] = btd.IsSigned;
            }
            wrapped.PackedLevelSigned = pls;
            packedSignsByTs[pts] = pls;
            if (btd.Typespec is { } inner && PackedEnum(inner) is { } labels)
                packedEnumByTs[pts] = (labels.Enum, labels.Indices + selectors.Count);
            if (Array.IndexOf(pls, true) >= 0) signedElements[wrapped.PackedDims] = pls;
            if (wrapped.ElemStructTs is not null)
            {
                elemStructTsByTs[pts] = wrapped.ElemStructTs;
                // The last range covers the bits of one element. Its members are only known from the type.
                pts.SetRef("Elem_typespec", WrapRefTypespec(wrapped.ElemStructTs, pts));
            }
            if (wrapped.PackedDims.Length >= 2 || (wrapped.ElemStructTs is not null && wrapped.PackedDims.Length >= 1))
                packedDimsByTs[pts] = wrapped.PackedDims;
            return wrapped;
        }

        private TypeInfo? TryResolveTypeExpr(ExpressionSyntax? expr, ScopeContext scope, UhdmNode? owner, SourceManager sm)
        {
            if (expr is null) return null;
            if (expr is IdentifierNameSyntax id)
                return scope.LookupTypedef(id.Identifier.ValueText);
            if (expr is IdentifierSelectNameSyntax isn &&
                scope.LookupTypedef(isn.Identifier.ValueText) is TypeInfo selTd)
                return WrapPackedTypeSelectors(selTd, isn.Selectors.Items, scope, owner, requireConstSelectors: true);
            if (expr is ElementSelectExpressionSyntax esel)
            {
                var selectors = new List<ElementSelectSyntax>();
                ExpressionSyntax cur = esel;
                while (cur is ElementSelectExpressionSyntax nested)
                {
                    selectors.Add(nested.Select);
                    cur = nested.Left;
                }
                selectors.Reverse();
                if (TryResolveTypeExpr(cur, scope, owner, sm) is TypeInfo baseTi)
                    return WrapPackedTypeSelectors(baseTi, selectors, scope, owner, requireConstSelectors: true);
                return null;
            }
            if (expr is ClassNameSyntax clsUse)
                return ResolveClassUse(clsUse, scope, sm);
            if (expr is ScopedNameSyntax path && ClassMemberType(path,scope,sm) is { } memberType)
                return memberType;
            if (expr is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: var unitLeft, Right: IdentifierNameSyntax unitSym } &&
                IsUnitScopeRef(unitLeft))
                return rootScope.LookupTypedef(unitSym.Identifier.ValueText);
            if (expr is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: var unitLeft2, Right: IdentifierSelectNameSyntax unitIsn } &&
                IsUnitScopeRef(unitLeft2) && rootScope.LookupTypedef(unitIsn.Identifier.ValueText) is TypeInfo unitSelTd)
                return WrapPackedTypeSelectors(unitSelTd, unitIsn.Selectors.Items, scope, owner, requireConstSelectors: true);
            if (expr is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym })
                return PackageTypedef(pkg.Identifier.ValueText, sym.Identifier.ValueText);
            if (expr is ScopedNameSyntax { Left: IdentifierNameSyntax pkg2, Right: IdentifierSelectNameSyntax scIsn } &&
                PackageTypedef(pkg2.Identifier.ValueText, scIsn.Identifier.ValueText) is TypeInfo pkgSelTd)
                return WrapPackedTypeSelectors(pkgSelTd, scIsn.Selectors.Items, scope, owner, requireConstSelectors: true);
            if (expr is DataTypeSyntax dt)
                return ResolveDataType(dt, scope, owner, sm);
            return null;
        }

        private static uint UnsizedVectorLiteralWidth(IntegerVectorExpressionSyntax vec)
        {
            if (!vec.Size.IsEmpty && ParseIntText(vec.Size.RawText) is long sv && sv > 0)
                return (uint)sv;
            char fmt = 'd';
            foreach (char ch in vec.Base.RawText)
            {
                char lc = char.ToLowerInvariant(ch);
                if (lc is 'b' or 'o' or 'd' or 'h') fmt = lc;
            }
            string clean = vec.Value.RawText.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
            if (clean.Length == 0 || clean.IndexOfAny(['x', 'z', '?']) >= 0) return 32u;
            string trimmed = clean.TrimStart('0');
            if (trimmed.Length == 0) return 32u;
            long bits = fmt switch
            {
                'b' => trimmed.Length,
                'o' => (long)trimmed.Length * 3L,
                'h' => (long)trimmed.Length * 4L,
                _ => System.Numerics.BigInteger.TryParse(
                        trimmed, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var big)
                    ? (long)big.GetBitLength()
                    : 32L,
            };
            return (uint)Math.Clamp(bits, 32L, 65536L);
        }

        private string? ResolveTypenameString(ExpressionSyntax? arg, ScopeContext scope, UhdmNode owner, SourceManager sm)
        {
            while (arg is ParenthesizedExpressionSyntax pe) arg = pe.Expression;
            if (arg is TypeReferenceSyntax tr) arg = tr.Expr;
            while (arg is ParenthesizedExpressionSyntax pe2) arg = pe2.Expression;
            if (arg is null) return null;

            string FormatTypeNode(TypeInfo ti, UhdmNode? declNode = null, ArrayDimInfo? dimsInfo = null, string? hierPrefix = null)
            {
                var ts = ti.Typespec;
                string core = ts?.ObjectType switch
                {
                    UhdmObjectType.RealTypespec => "real",
                    UhdmObjectType.ShortRealTypespec => "shortreal",
                    UhdmObjectType.StringTypespec => "string",
                    UhdmObjectType.ByteTypespec => "byte" + (ti.IsSigned ? "" : " unsigned"),
                    UhdmObjectType.ShortIntTypespec => "shortint" + (ti.IsSigned ? "" : " unsigned"),
                    UhdmObjectType.IntTypespec => "int" + (ti.IsSigned ? "" : " unsigned"),
                    UhdmObjectType.LongIntTypespec => "longint" + (ti.IsSigned ? "" : " unsigned"),
                    UhdmObjectType.IntegerTypespec => "integer" + (ti.IsSigned ? "" : " unsigned"),
                    UhdmObjectType.BitTypespec or UhdmObjectType.LogicTypespec => FormatVecCore(
                        ts.ObjectType == UhdmObjectType.BitTypespec ? "bit" : "logic", ti, ts),
                    UhdmObjectType.ClassTypespec => "class " + (ts.GetFieldRef("Class_defn")?.Name ?? (ts.Name.Length > 0 ? ts.Name : "object")),
                    UhdmObjectType.InterfaceTypespec => "virtual interface " + ts.Name,
                    UhdmObjectType.StructTypespec => FormatAggregate("struct", ts, hierPrefix),
                    UhdmObjectType.UnionTypespec => FormatAggregate("union", ts, hierPrefix),
                    UhdmObjectType.EnumTypespec => FormatEnum(ts, ti, hierPrefix ?? scope.HierPath),
                    _ => ti.VarKind switch
                    {
                        UhdmObjectType.RealVar => "real",
                        UhdmObjectType.ShortRealVar => "shortreal",
                        UhdmObjectType.StringVar => "string",
                        UhdmObjectType.IntVar => "int",
                        UhdmObjectType.BitVar => FormatVecCore("bit", ti, ts),
                        _ => FormatVecCore("logic", ti, ts),
                    },
                };
                if (ti.MapAlias is { } mapAlias)
                {
                    string keyStr = FormatTypeNode(mapAlias.Key);
                    return $"{core}$[{keyStr}]";
                }
                if (ti.AliasKind == UhdmVpi.VpiAssocArray ||
                    (declNode?.ObjectType == UhdmObjectType.ArrayVar && declNode.GetFieldInt("VpiArrayType") == UhdmVpi.VpiAssocArray))
                {
                    if (declNode != null && associativeKeys.TryGetValue(declNode, out var kt))
                        return $"{core}$[{FormatTypeNode(kt)}]";
                    return $"{core}$[*]";
                }
                if (ti.AliasKind == UhdmVpi.VpiDynamicArray ||
                    (declNode?.ObjectType == UhdmObjectType.ArrayVar && declNode.GetFieldInt("VpiArrayType") == UhdmVpi.VpiDynamicArray))
                    return $"{core}$[]";
                if (ti.AliasKind == UhdmVpi.VpiQueueArray ||
                    (declNode?.ObjectType == UhdmObjectType.ArrayVar && declNode.GetFieldInt("VpiArrayType") == UhdmVpi.VpiQueueArray))
                {
                    if (ti.AliasRange is (_, long maxIdx) && maxIdx >= 0 && maxIdx < int.MaxValue)
                        return $"{core}$[$:{maxIdx}]";
                    if (declNode?.ObjectType == UhdmObjectType.ArrayVar &&
                        declNode.GetFieldList("Ranges") is { Count: > 0 } qRngs &&
                        qRngs[0].GetFieldRef("Right_expr")?.GetFieldString("VpiDecompile") is { Length: > 0 } qMax &&
                        qMax != "2147483647")
                        return $"{core}$[$:{qMax}]";
                    return $"{core}$[$]";
                }
                if (ti.AliasKind == UhdmVpi.VpiStaticArray)
                {
                    if (ti.AliasDims is { Length: > 0 } adims)
                        return core + "$" + string.Concat(adims.Select(d => System.FormattableString.Invariant($"[{d.Left}:{d.Right}]")));
                    if (ti.AliasRange is (long l, long r))
                        return core + System.FormattableString.Invariant($"$[{l}:{r}]");
                }
                if (dimsInfo is { Dims.Length: > 0 } di)
                {
                    return core + "$" + string.Concat(di.Dims.Select(d => System.FormattableString.Invariant($"[{d.Left}:{d.Right}]")));
                }
                if (declNode?.ObjectType == UhdmObjectType.ArrayVar)
                {
                    var rngs = declNode.GetFieldList("Ranges");
                    if (rngs.Count > 0)
                    {
                        var sb = new System.Text.StringBuilder(core).Append('$');
                        foreach (var r in rngs)
                        {
                            if (r.GetFieldRef("Left_expr")?.GetFieldString("VpiDecompile") is { Length: > 0 } ls &&
                                r.GetFieldRef("Right_expr")?.GetFieldString("VpiDecompile") is { Length: > 0 } rs)
                                sb.Append('[').Append(ls).Append(':').Append(rs).Append(']');
                        }
                        if (sb.Length > core.Length + 1) return sb.ToString();
                    }
                }
                return core;
            }

            string FormatVecCore(string baseKw, TypeInfo ti, UhdmNode? ts)
            {
                string s = ti.IsSigned ? baseKw + " signed" : baseKw;
                if (ti.PackedDims is { Length: > 0 } pd)
                    return s + string.Concat(pd.Select(d => System.FormattableString.Invariant($"[{d.Left}:{d.Right}]")));
                if (ti.HasExplicitRange || ti.Width > 1)
                    return s + System.FormattableString.Invariant($"[{ti.Left}:{ti.Right}]");
                return s;
            }

            string FormatAggregate(string kw, UhdmNode ts, string? hierPrefix)
            {
                var sb = new System.Text.StringBuilder(kw).Append('{');
                foreach (var m in ts.GetFieldList("Members"))
                {
                    var mts = m.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
                    var mti = mts is not null ? TypeInfoFromTypespec(mts, owner) : TypeInfo.Default;
                    sb.Append(FormatTypeNode(mti)).Append(' ').Append(m.Name).Append(';');
                }
                sb.Append('}');
                if (!string.IsNullOrEmpty(ts.Name)) sb.Append(ts.Name);
                return sb.ToString();
            }

            string FormatEnum(UhdmNode ts, TypeInfo ti, string? scopeHier)
            {
                var sb = new System.Text.StringBuilder("enum{");
                bool first = true;
                foreach (var item in ts.GetFieldList("Enum_consts"))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(item.Name).Append('=');
                    // Plain labels are stored without a base. The standard writes them as sized decimals.
                    string value = item.GetFieldString("VpiDecompile") is { Length: > 0 } d ? d : "0";
                    if (!value.Contains('\'')) sb.Append(System.FormattableString.Invariant($"{item.GetFieldInt("VpiSize")}'{(ti.IsSigned ? "s" : "")}d"));
                    sb.Append(value);
                }
                sb.Append('}');
                if (!string.IsNullOrEmpty(ts.Name)) sb.Append(ts.Name);
                else if (!string.IsNullOrEmpty(scopeHier))
                    sb.Append(scopeHier.EndsWith("::", StringComparison.Ordinal) ? scopeHier : scopeHier + ".").Append("<unspecified>");
                return sb.ToString();
            }

            if (TryResolveTypeExpr(arg, scope, owner, sm) is TypeInfo directType)
                return FormatTypeNode(directType);

            if (arg is ScopedNameSyntax { Right: IdentifierNameSyntax symU } scUnit &&
                scUnit.Separator.Kind == TokenKind.DoubleColon && IsUnitScopeRef(scUnit.Left))
            {
                string sn = symU.Identifier.ValueText;
                if (rootScope.LookupTypedef(sn) is { } uti) return FormatTypeNode(uti, hierPrefix: "$unit::");
                if (rootScope.LookupDeclType(sn) is { } uvi) return FormatTypeNode(uvi, rootScope.LookupDecl(sn), rootScope.LookupArrayDims(sn), "$unit::");
                if (rootScope.LookupStringParam(sn) is not null) return "string";
                if (rootScope.LookupParam(sn) is not null) return "int";
            }

            if (arg is ScopedNameSyntax { Left: IdentifierNameSyntax pkgS, Right: IdentifierNameSyntax symS } scArg &&
                scArg.Separator.Kind == TokenKind.DoubleColon)
            {
                string pn = pkgS.Identifier.ValueText, sn = symS.Identifier.ValueText;
                EnsurePackageElaborated(pn);
                if (pkgTypedefs.TryGetValue(pn, out var ptd) && ptd.TryGetValue(sn, out var pti))
                    return FormatTypeNode(pti, hierPrefix: pn + "::");
                if (pkgDeclTypes.TryGetValue(pn, out var pdt) && pdt.TryGetValue(sn, out var pdv))
                {
                    UhdmNode? pdecl = pkgDecls.TryGetValue(pn, out var pdm) ? pdm.GetValueOrDefault(sn) : null;
                    ArrayDimInfo? pdims = pkgArrayDims.TryGetValue(pn, out var padm) ? padm.GetValueOrDefault(sn) : null;
                    return FormatTypeNode(pdv, pdecl, pdims, pn + "::");
                }
                if (pkgStringParams.TryGetValue(pn, out var psp) && psp.ContainsKey(sn))
                    return "string";
                if (pkgParams.TryGetValue(pn, out var pp) && pp.ContainsKey(sn))
                    return "int";
            }

            if (arg is IdentifierNameSyntax id)
            {
                string nm = id.Identifier.ValueText;
                if (scope.LookupDeclType(nm) is TypeInfo vti)
                    return FormatTypeNode(vti, scope.LookupDecl(nm), scope.LookupArrayDims(nm));
                if (scope.LookupStringParam(nm) is not null)
                    return "string";
                if (scope.LookupParam(nm) is not null)
                    return "int";
            }

            if (arg is MemberAccessExpressionSyntax mae &&
                mae.Left is IdentifierNameSyntax recId &&
                scope.LookupDeclType(recId.Identifier.ValueText) is { Typespec: { } recTs } &&
                recTs.ObjectType == UhdmObjectType.ClassTypespec &&
                recTs.GetFieldRef("Class_defn") is { } clsDef)
            {
                string mn = mae.Name.ValueText;
                if (clsDef.GetFieldList("Variables").FirstOrDefault(v => v.Name == mn) is { } fld)
                {
                    var fldTs = fld.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
                    return FormatTypeNode(fldTs is not null ? TypeInfoFromTypespec(fldTs, owner) : TypeInfo.Default, fld);
                }
                if (clsDef.GetFieldList("Parameters").FirstOrDefault(p => p.Name == mn) is { } cp)
                {
                    if (cp.GetFieldString("VpiValue").StartsWith("STRING:", StringComparison.Ordinal))
                        return "string";
                    var cpTs = cp.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
                    return FormatTypeNode(cpTs is not null ? TypeInfoFromTypespec(cpTs, owner) : new TypeInfo { VarKind = UhdmObjectType.IntVar, Width = 32, IsSigned = true });
                }
            }

            if (TryInferExprType(arg, scope, owner, sm) is TypeInfo exprTi)
                return FormatTypeNode(exprTi);
            return null;
        }

        private string? TryEvalFourStateEnumInit(ExpressionSyntax expr, ScopeContext scope, int targetWidth)
        {
            var part = TryEvalFourStatePart(expr, scope, targetWidth);
            if (part is not (string rawBin, bool hasXZ, bool isSigned, bool isUnsized) || !hasXZ || rawBin.Length == 0)
                return null;
            int w = Math.Max(1, targetWidth);
            if (rawBin.Length == w) return rawBin;
            if (rawBin.Length > w) return rawBin[^w..];
            char msb = rawBin[0];
            char pad = msb is 'x' or 'z' ? (isUnsized || isSigned ? msb : '0') : (isSigned && msb == '1' ? '1' : '0');
            return new string(pad, w - rawBin.Length) + rawBin;
        }

        private (string Bin, bool HasXZ, bool IsSigned, bool IsUnsized)? TryEvalFourStatePart(
            ExpressionSyntax? expr, ScopeContext scope, int? unsizedWidth)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            while (expr is MinTypMaxExpressionSyntax mtm) expr = mtm.Typ;
            if (expr is null) return null;

            if (expr is LiteralExpressionSyntax { Kind: SyntaxKind.UnbasedUnsizedLiteralExpression } lit)
            {
                char raw = lit.Literal.RawText.Length >= 2 ? char.ToLowerInvariant(lit.Literal.RawText[1]) : '0';
                char b = raw == '?' ? 'z' : raw;
                if (b is not ('0' or '1' or 'x' or 'z')) return null;
                int w = Math.Max(1, unsizedWidth ?? 1);
                return (new string(b, w), b is 'x' or 'z', false, true);
            }

            if (expr is IntegerVectorExpressionSyntax vec)
            {
                char fmt = 'd';
                bool isSigned = false;
                foreach (char ch in vec.Base.RawText)
                {
                    char lc = char.ToLowerInvariant(ch);
                    if (lc == 's') isSigned = true;
                    else if (lc is 'b' or 'o' or 'd' or 'h') fmt = lc;
                }
                string clean = vec.Value.RawText.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
                if (clean.Length == 0 || clean.IndexOfAny(['x', 'z', '?']) < 0)
                    return null;
                bool isUnsized = vec.Size.IsEmpty;
                int litW = !isUnsized && ParseIntText(vec.Size.RawText) is long sv && sv > 0
                    ? (int)Math.Min(sv, 65536)
                    : Math.Max(1, unsizedWidth ?? 32);

                string? expanded = null;
                if (fmt == 'd')
                {
                    if (clean.Length != 1) return null;
                    char dch = clean[0] == '?' ? 'z' : clean[0];
                    if (dch is not ('x' or 'z')) return null;
                    expanded = new string(dch, litW);
                }
                else
                {
                    var sb = new System.Text.StringBuilder(clean.Length * 4);
                    foreach (char rawCh in clean)
                    {
                        char ch = rawCh == '?' ? 'z' : rawCh;
                        if (fmt == 'b')
                        {
                            if (ch is not ('0' or '1' or 'x' or 'z')) return null;
                            sb.Append(ch);
                        }
                        else if (fmt == 'o')
                        {
                            if (ch is 'x' or 'z') sb.Append(ch, 3);
                            else if (ch is >= '0' and <= '7')
                            {
                                int v = ch - '0';
                                sb.Append((char)('0' + ((v >> 2) & 1)));
                                sb.Append((char)('0' + ((v >> 1) & 1)));
                                sb.Append((char)('0' + (v & 1)));
                            }
                            else return null;
                        }
                        else
                        {
                            if (ch is 'x' or 'z') sb.Append(ch, 4);
                            else if (ch is >= '0' and <= '9' or >= 'a' and <= 'f')
                            {
                                int v = ch <= '9' ? ch - '0' : ch - 'a' + 10;
                                for (int bit = 3; bit >= 0; bit--)
                                    sb.Append((char)('0' + ((v >> bit) & 1)));
                            }
                            else return null;
                        }
                    }
                    expanded = sb.ToString();
                }

                if (expanded.Length < litW)
                {
                    char pad = expanded[0] switch { 'x' => 'x', 'z' => 'z', _ => '0' };
                    expanded = new string(pad, litW - expanded.Length) + expanded;
                }
                else if (expanded.Length > litW)
                    expanded = expanded[^litW..];
                return (expanded, true, isSigned, isUnsized);
            }

            if (expr is ConcatenationExpressionSyntax cat)
            {
                var sb = new System.Text.StringBuilder();
                bool anyXZ = false;
                foreach (var item in cat.Expressions.Nodes)
                {
                    if (TryEvalFourStatePart(item, scope, null) is { } fsPart)
                    {
                        anyXZ |= fsPart.HasXZ;
                        sb.Append(fsPart.Bin);
                    }
                    else if (EvalConstBits(item, scope, null, 0) is ConstBits cb && cb.Width is > 0 and <= 65536)
                    {
                        for (int bit = (int)cb.Width - 1; bit >= 0; bit--)
                            sb.Append(cb.GetBit((uint)bit) ? '1' : '0');
                    }
                    else return null;
                }
                return anyXZ && sb.Length > 0 ? (sb.ToString(), true, false, false) : null;
            }

            if (expr is MultipleConcatenationExpressionSyntax repeated)
            {
                if (EvalConst(repeated.Expression, scope) is not (long count and > 0) || TryEvalFourStatePart(repeated.Concatenation, scope, null) is not { } unit ||
                    count > 65536 / unit.Bin.Length) return null;
                return (string.Concat(Enumerable.Repeat(unit.Bin, (int)count)), true, false, false);
            }

            if (expr is IdentifierNameSyntax id && scope.LookupDecl(id.Identifier.ValueText) is { ObjectType: UhdmObjectType.Parameter } parameter &&
                parameter.GetFieldRef("Expr") is { ObjectType: UhdmObjectType.Constant } value && value.GetFieldString("VpiValue") is { } text &&
                text.StartsWith("BIN:", StringComparison.Ordinal) && text.AsSpan(4).IndexOfAny('x', 'z') >= 0 && text.Length - 4 == value.GetFieldInt("VpiSize"))
                return (text[4..], true, parameter.GetFieldBool("VpiSigned"), false);

            if (expr is CastExpressionSyntax cast)
            {
                bool? isSigned = null;
                long? size;
                if (cast.Left is DataTypeSyntax type)
                {
                    // Other types are two-state or have a layout of their own.
                    if (type.Kind is not (SyntaxKind.LogicType or SyntaxKind.RegType or SyntaxKind.IntegerType)) return null;
                    (size, isSigned) = ResolveTypeWidthConst(type, scope);
                }
                else size = EvalConst(cast.Left, scope);
                if (size is not (> 0 and <= 65536) || TryEvalFourStatePart(cast.Right.Expression, scope, (int)size) is not { } operand ||
                    TryEvalFourStateEnumInit(cast.Right.Expression, scope, (int)size) is not { } resized) return null;
                return (resized, true, isSigned ?? operand.IsSigned, false);
            }

            if (expr is SignedCastExpressionSyntax reinterpreted)
                return TryEvalFourStatePart(reinterpreted.Inner.Expression, scope, null) is { } bits
                    ? (bits.Bin, bits.HasXZ, reinterpreted.Signing.Kind == TokenKind.SignedKeyword, false) : null;

            // A four-state function that never assigns its result returns X.
            if (expr is InvocationExpressionSyntax { Left: IdentifierNameSyntax callee } &&
                CalledFunction(callee, scope, out var home) is { Items.Items.Length: 0 } function &&
                ResolveDataType(function.Prototype.ReturnType, home, null, new SourceManager()) is
                    { IsTwoState: false, AliasKind: null, Width: > 0 and <= 65536, Typespec: { } returned } result && IsIntegralTypespec(returned))
                return (new string('x', (int)result.Width), true, result.IsSigned, false);

            return null;
        }

        private static ConstBits ParseTwoStateBitsFromBinStr(string bin, bool isSigned)
        {
            uint w = (uint)Math.Max(1, bin.Length);
            var cb = ConstBits.Zero(w, isSigned);
            for (int i = 0; i < bin.Length; i++)
                if (bin[i] == '1') cb.SetBit(w - 1 - (uint)i, true);
            cb.MaskTop();
            return cb;
        }

        private TypeInfo MakeVecType(long width, bool isSigned, bool isTwoState, UhdmNode? owner)
        {
            long w = Math.Max(1L, width);
            if (isTwoState && isSigned && w == 32)
            {
                var ts32 = db.Create(UhdmObjectType.IntTypespec);
                ts32.Parent = owner;
                ts32.SetBool("VpiSigned", true);
                return new TypeInfo { Typespec = ts32, Width = 32, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.IntVar };
            }
            var ts = db.Create(isTwoState ? UhdmObjectType.BitTypespec : UhdmObjectType.LogicTypespec);
            ts.Parent = owner;
            ts.SetBool("VpiSigned", isSigned);
            if (w > 1) ts.AddListRef("Ranges", MakeRange(w - 1, 0, ts));
            return new TypeInfo
            {
                Typespec = ts,
                Width = w,
                IsSigned = isSigned,
                IsTwoState = isTwoState,
                HasExplicitRange = w > 1,
                Left = w > 1 ? w - 1 : 0,
                Right = 0,
                VarKind = isTwoState ? UhdmObjectType.BitVar : UhdmObjectType.LogicVar
            };
        }

        private static long? ParseConstNodeInt(UhdmNode? c)
        {
            if (c is null) return null;
            string v = c.GetFieldString("VpiValue");
            if (v.StartsWith("INT:", StringComparison.Ordinal) &&
                long.TryParse(v.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv))
                return iv;
            if (v.StartsWith("UINT:", StringComparison.Ordinal) &&
                long.TryParse(v.AsSpan(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out long uv))
                return uv;
            return null;
        }

        private TypeInfo TypeInfoFromTypespec(UhdmNode? ts, UhdmNode? owner)
        {
            ts = UnwrapRefTypespec(ts);
            if (ts is null) return TypeInfo.Default;
            switch (ts.ObjectType)
            {
                case UhdmObjectType.ByteTypespec:
                    return new TypeInfo { Typespec = ts, Width = 8, IsSigned = ts.GetFieldBool("VpiSigned"), IsTwoState = true, VarKind = UhdmObjectType.ByteVar };
                case UhdmObjectType.ShortIntTypespec:
                    return new TypeInfo { Typespec = ts, Width = 16, IsSigned = ts.GetFieldBool("VpiSigned"), IsTwoState = true, VarKind = UhdmObjectType.ShortIntVar };
                case UhdmObjectType.IntTypespec:
                    return new TypeInfo { Typespec = ts, Width = 32, IsSigned = ts.GetFieldBool("VpiSigned"), IsTwoState = true, VarKind = UhdmObjectType.IntVar };
                case UhdmObjectType.IntegerTypespec:
                    return new TypeInfo { Typespec = ts, Width = 32, IsSigned = ts.GetFieldBool("VpiSigned"), IsTwoState = false, VarKind = UhdmObjectType.IntegerVar };
                case UhdmObjectType.LongIntTypespec:
                    return new TypeInfo { Typespec = ts, Width = 64, IsSigned = ts.GetFieldBool("VpiSigned"), IsTwoState = true, VarKind = UhdmObjectType.LongIntVar };
                case UhdmObjectType.TimeTypespec:
                    return new TypeInfo { Typespec = ts, Width = 64, IsSigned = false, IsTwoState = false, VarKind = UhdmObjectType.TimeVar };
                case UhdmObjectType.ShortRealTypespec:
                    return new TypeInfo { Typespec = ts, Width = 32, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.ShortRealVar };
                case UhdmObjectType.RealTypespec:
                    return new TypeInfo { Typespec = ts, Width = 64, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.RealVar };
                case UhdmObjectType.StringTypespec:
                    return new TypeInfo { Typespec = ts, Width = 64, IsTwoState = true, VarKind = UhdmObjectType.StringVar };
                case UhdmObjectType.ChandleTypespec:
                    return new TypeInfo { Typespec = ts, Width = 64, IsTwoState = true, VarKind = UhdmObjectType.ChandleVar };
                case UhdmObjectType.EventTypespec:
                    return new TypeInfo { Typespec = ts, Width = 64, IsTwoState = true, VarKind = UhdmObjectType.NamedEvent };
                case UhdmObjectType.ClassTypespec:
                    return new TypeInfo { Typespec = ts, Width = 64, IsTwoState = true, VarKind = UhdmObjectType.ClassVar };
                case UhdmObjectType.InterfaceTypespec:
                    return new TypeInfo { Typespec = ts, Width = 1, VarKind = UhdmObjectType.LogicVar };
                case UhdmObjectType.EnumTypespec:
                {
                    var baseTi = TypeInfoFromTypespec(ts.GetFieldRef("Base_typespec"), owner);
                    baseTi.Typespec = ts;
                    baseTi.VarKind = UhdmObjectType.EnumVar;
                    return baseTi;
                }
                case UhdmObjectType.StructTypespec:
                case UhdmObjectType.UnionTypespec:
                {
                    bool twoState = ts.GetFieldList("Members").All(m => TypeInfoFromTypespec(m.GetFieldRef("Typespec"), owner).IsTwoState);
                    return new TypeInfo
                    {
                        Typespec = ts,
                        Width = TypespecWidth(ts),
                        IsSigned = ts.GetFieldBool("VpiSigned"),
                        IsTwoState = twoState,
                        VarKind = ts.ObjectType == UhdmObjectType.UnionTypespec ? UhdmObjectType.UnionVar : UhdmObjectType.StructVar
                    };
                }
                case UhdmObjectType.ArrayTypespec:
                {
                    var elem = TypeInfoFromTypespec(ts.GetFieldRef("Elem_typespec"), owner);
                    int arrKind = (int)ts.GetFieldInt("VpiArrayType");
                    elem.AliasKind = arrKind == 0 ? UhdmVpi.VpiStaticArray : arrKind;
                    var ranges = ts.GetFieldList("Ranges");
                    if (elem.AliasKind == UhdmVpi.VpiStaticArray && ranges.Count > 0)
                    {
                        var dims = new (long Left, long Right)[ranges.Count];
                        for (int ri = 0; ri < ranges.Count; ri++)
                        {
                            long l = ParseConstNodeInt(ranges[ri].GetFieldRef("Left_expr")) ?? (ranges[ri].GetFieldInt("VpiSize") - 1);
                            long r = ParseConstNodeInt(ranges[ri].GetFieldRef("Right_expr")) ?? 0;
                            dims[ri] = (l, r);
                        }
                        elem.AliasDims = dims;
                        if (dims.Length == 1) elem.AliasRange = dims[0];
                    }
                    else if (elem.AliasKind == UhdmVpi.VpiAssocArray && ts.GetFieldRef("Index_typespec") is { } idxTs)
                        elem.MapAlias = new AssociativeAlias(TypeInfoFromTypespec(idxTs, owner));
                    return elem;
                }
                case UhdmObjectType.BitTypespec:
                case UhdmObjectType.LogicTypespec:
                {
                    bool two = ts.ObjectType == UhdmObjectType.BitTypespec;
                    var ranges = ts.GetFieldList("Ranges");
                    long w = TypespecWidth(ts);
                    long left = w > 1 ? w - 1 : 0, right = 0;
                    bool hasExplicit = ranges.Count > 0;
                    if (ranges.Count == 1)
                    {
                        left = ParseConstNodeInt(ranges[0].GetFieldRef("Left_expr")) ?? left;
                        right = ParseConstNodeInt(ranges[0].GetFieldRef("Right_expr")) ?? 0;
                    }
                    return new TypeInfo
                    {
                        Typespec = ts,
                        Width = w,
                        IsSigned = ts.GetFieldBool("VpiSigned"),
                        IsTwoState = two,
                        HasExplicitRange = hasExplicit,
                        Left = left,
                        Right = right,
                        VarKind = two ? UhdmObjectType.BitVar : UhdmObjectType.LogicVar
                    };
                }
                case UhdmObjectType.PackedArrayTypespec:
                {
                    var elem = TypeInfoFromTypespec(ts.GetFieldRef("Elem_typespec"), owner);
                    long total = TypespecWidth(ts);
                    elem.Typespec = ts;
                    elem.Width = total;
                    elem.HasExplicitRange = total > 1 || elem.HasExplicitRange;
                    return elem;
                }
                default:
                    return new TypeInfo { Typespec = ts, Width = TypespecWidth(ts), VarKind = UhdmObjectType.LogicVar };
            }
        }

        private TypeInfo? TryInferNamedType(string name, ScopeContext scope, UhdmNode? owner, SourceManager sm)
        {
            if (scope.LookupDecl(name) is { } decl)
            {
                if (nestedAxes.TryGetValue(decl, out var nested) && scope.LookupDeclType(name) is { } nestedLeaf)
                    return WithAxes(nestedLeaf, nested);
                if (decl.ObjectType == UhdmObjectType.ArrayVar)
                {
                    var elemTi = scope.LookupDeclType(name) ??
                        TypeInfoFromTypespec(decl.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Elem_typespec"), owner);
                    int arrType = (int)decl.GetFieldInt("VpiArrayType");
                    if (arrType == UhdmVpi.VpiStaticArray && scope.LookupArrayDims(name) is { } ad)
                    {
                        var dims = new (long Left, long Right)[ad.Dims.Length];
                        for (int i = 0; i < ad.Dims.Length; i++)
                            dims[i] = (ad.Dims[i].Left, ad.Dims[i].Right);
                        return elemTi with
                        {
                            AliasKind = UhdmVpi.VpiStaticArray,
                            AliasDims = dims,
                            AliasRange = dims.Length == 1 ? dims[0] : null
                        };
                    }
                    if (arrType is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray)
                        return elemTi with { AliasKind = arrType, AliasRange = null, AliasDims = null };
                    if (arrType == UhdmVpi.VpiAssocArray)
                        return elemTi with
                        {
                            AliasKind = UhdmVpi.VpiAssocArray,
                            AliasRange = null,
                            AliasDims = null,
                            MapAlias = associativeKeys.TryGetValue(decl, out var kt) ? new AssociativeAlias(kt) : null
                        };
                }
                if (scope.LookupDeclType(name) is { Typespec: not null } dtDecl)
                    return dtDecl;
                return TypeInfoFromTypespec(decl.GetFieldRef("Typespec"), owner);
            }
            if (scope.LookupTypedef(name) is { Typespec: not null } td) return td;
            if (scope.LookupEnum(name) is EnumConstInfo ec && ec.Node.Parent is not null)
                return TypeInfoFromTypespec(ec.Node.Parent, owner);
            if (scope.TryLookupWideParam(name, out var wb))
                return MakeVecType(wb.Width, wb.IsSigned, true, owner);
            if (scope.LookupParam(name) is not null)
                return MakeVecType(32, true, true, owner);
            if (scope.LookupStringParam(name) is not null)
            {
                var sts = db.Create(UhdmObjectType.StringTypespec);
                sts.Parent = owner;
                return new TypeInfo { Typespec = sts, Width = 64, IsTwoState = true, VarKind = UhdmObjectType.StringVar };
            }
            if (scope.LookupRealParam(name) is not null)
            {
                var rts = db.Create(UhdmObjectType.RealTypespec);
                rts.Parent = owner;
                return new TypeInfo { Typespec = rts, Width = 64, IsTwoState = true, IsSigned = true, VarKind = UhdmObjectType.RealVar };
            }
            return null;
        }

        private TypeInfo? ApplyElementSelectType(TypeInfo baseTi, ElementSelectSyntax sel, ScopeContext scope, UhdmNode? owner)
        {
            // The type of a field has its dimensions only in its declaration.
            if (baseTi.PackedDims is null && UnwrapRefTypespec(baseTi.Typespec) is { } declared && packedDimsByTs.TryGetValue(declared, out var known))
            {
                baseTi.PackedDims = known;
                baseTi.ElemStructTs ??= elemStructTsByTs.GetValueOrDefault(declared);
            }
            if (sel.Selector is RangeSelectSyntax rs)
            {
                if (EvalConst(rs.Right, scope) is not long rv) return null;
                // The start of an indexed part select may vary.
                long lv = 0;
                if (EvalConst(rs.Left, scope) is long left) lv = left;
                else if (rs.Kind == SyntaxKind.SimpleRangeSelect || baseTi.InnerAxes is not null) return null;
                long len = rs.Kind == SyntaxKind.SimpleRangeSelect ? Math.Abs(lv - rv) + 1 : rv;
                if (len <= 0) return null;
                if (baseTi.AliasKind is not null)
                {
                    var range = rs.Kind == SyntaxKind.SimpleRangeSelect ? (lv, rv) : (0L, len - 1);
                    return baseTi with { AliasRange = range, AliasDims = [range] };
                }
                return MakeVecType(len * PackedElementWidth(baseTi), false, baseTi.IsTwoState, owner);
            }
            if (sel.Selector is BitSelectSyntax)
            {
                if (baseTi.InnerAxes is { } rows) return WithAxes(baseTi, rows);
                if (baseTi.AliasDims is { Length: > 0 } adims)
                {
                    if (adims.Length == 1)
                        return baseTi with { AliasKind = null, AliasRange = null, AliasDims = null };
                    var rest = adims[1..];
                    return baseTi with { AliasKind = UhdmVpi.VpiStaticArray, AliasDims = rest, AliasRange = rest.Length == 1 ? rest[0] : null };
                }
                if (baseTi.AliasKind is not null)
                {
                    if (baseTi.FixedRow is { } row)
                        return baseTi with { AliasKind = UhdmVpi.VpiStaticArray, FixedRow = null, AliasRange = row, AliasDims = [row] };
                    return baseTi with { AliasKind = null, AliasRange = null, AliasDims = null, MapAlias = null };
                }
                if (baseTi.VarKind == UhdmObjectType.StringVar)
                {
                    var bts = db.Create(UhdmObjectType.ByteTypespec);
                    bts.Parent = owner;
                    bts.SetBool("VpiSigned", true);
                    return new TypeInfo { Typespec = bts, Width = 8, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.ByteVar };
                }
                long width = PackedElementWidth(baseTi);
                if (baseTi.PackedDims is not { Length: > 0 } dims || width == 1) return MakeVecType(width, false, baseTi.IsTwoState, owner);
                if (baseTi.ElemStructTs is { } record && PackedRecordAxes(baseTi) == 1)
                    return new TypeInfo { Typespec = record, Width = width, IsTwoState = baseTi.IsTwoState,
                        VarKind = record.ObjectType == UhdmObjectType.UnionTypespec ? UhdmObjectType.UnionVar : UhdmObjectType.StructVar };
                return MakeVecType(width, false, baseTi.IsTwoState, owner) with { PackedDims = dims[1..], ElemStructTs = baseTi.ElemStructTs };
            }
            return null;
        }

        // How many bits one index of a packed value selects: a row if it has more dimensions, one bit otherwise.
        private static long PackedElementWidth(in TypeInfo type)
        {
            if (type.PackedDims is not { Length: > 0 } dims) return 1;
            long count = Math.Abs(dims[0].Left - dims[0].Right) + 1;
            return type.Width > count && type.Width % count == 0 ? type.Width / count : 1;
        }

        private TypeInfo? TryInferExprType(ExpressionSyntax? expr, ScopeContext scope, UhdmNode? owner, SourceManager sm, int depth = 0)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            while (expr is MinTypMaxExpressionSyntax mtm) expr = mtm.Typ;
            if (expr is null || depth > 64) return null;

            switch (expr)
            {
                case DataTypeSyntax dt:
                    return ResolveDataType(dt, scope, owner, sm);

                case IdentifierNameSyntax id:
                    return TryInferNamedType(id.Identifier.ValueText, scope, owner, sm);

                case ScopedNameSyntax sc:
                {
                    if (sc.Separator.Kind == TokenKind.DoubleColon && sc.Right is IdentifierNameSyntax cmField &&
                        ClassReceiver(sc, scope, sm) is { } cmCls)
                    {
                        for (var cowner = cmCls; cowner != null; cowner = cowner.GetFieldRef("Extends")?
                            .GetFieldRef("Class_typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn"))
                        {
                            if (classEnvironments.TryGetValue(cowner, out var cenv) &&
                                cenv.DeclTypes.TryGetValue(cmField.Identifier.ValueText, out var cmVarTi))
                                return cmVarTi;
                        }
                    }
                    if ((ClassMemberType(sc, scope, sm, emitError: false) ?? QualifiedType(sc) ?? InterfaceMemberType(sc, scope, out _)) is { Typespec: not null } scoped)
                        return scoped;
                    if (sc.Separator.Kind == TokenKind.DoubleColon && IsUnitScopeRef(sc.Left) &&
                        sc.Right is IdentifierNameSyntax unitSym &&
                        TryInferNamedType(unitSym.Identifier.ValueText, rootScope, owner, sm) is { } unitVarTi)
                        return unitVarTi;
                    if (sc.Separator.Kind == TokenKind.DoubleColon &&
                        sc.Left is IdentifierNameSyntax pId && sc.Right is IdentifierNameSyntax mId)
                    {
                        string pn = pId.Identifier.ValueText, sn = mId.Identifier.ValueText;
                        EnsurePackageElaborated(pn);
                        if (pkgDeclTypes.TryGetValue(pn, out var pdt) && pdt.TryGetValue(sn, out var pvarTi))
                            return pvarTi;
                        if (pkgStringParams.TryGetValue(pn, out var psp) && psp.ContainsKey(sn))
                            return new TypeInfo { Typespec = CreateStringTs(owner), Width = 64, IsTwoState = true, VarKind = UhdmObjectType.StringVar };
                    }
                    if (QualifiedText(sc, scope, sm) is not null)
                        return new TypeInfo { Typespec = CreateStringTs(owner), Width = 64, IsTwoState = true, VarKind = UhdmObjectType.StringVar };
                    if (TryEvalConstBits(sc, scope, null, 0, out var scb) && scb.Width > 0)
                        return MakeVecType(scb.Width, scb.IsSigned, true, owner);
                    return null;
                }

                case MemberAccessExpressionSyntax ma:
                {
                    var parts = new List<string>();
                    if (CollectDottedPartsEval(expr, scope, parts) && parts.Count >= 2)
                    {
                        string dotted = string.Join('.', parts);
                        if (scope.LookupDeclType(dotted) is { Typespec: not null } dottedTi)
                            return dottedTi;
                        if (InterfaceReceiver(scope, parts, parts.Count - 1) is { } receiver)
                        {
                            string memberName = parts[^1];
                            if (receiver.Typedefs.TryGetValue(memberName, out var itype)) return itype;
                            if (receiver.DeclTypes.TryGetValue(memberName, out var idecl))
                            {
                                if (receiver.ArrayDims.TryGetValue(memberName, out var rdims))
                                {
                                    var adims = rdims.Dims.Select(d => (d.Left, d.Right)).ToArray();
                                    return idecl with { AliasKind = UhdmVpi.VpiStaticArray, AliasDims = adims, AliasRange = adims.Length == 1 ? adims[0] : null };
                                }
                                return idecl;
                            }
                        }
                    }
                    if (ResolveExprStructTypespec(ma.Left, scope) is { } sts)
                    {
                        var mem = sts.GetFieldList("Members").FirstOrDefault(m => m.Name == ma.Name.ValueText);
                        if (mem?.GetFieldRef("Typespec") is { } mts)
                            return TypeInfoFromTypespec(mts, owner);
                    }
                    if (TryInferExprType(ma.Left, scope, owner, sm, depth + 1) is { } leftTi)
                    {
                        var unwrapped = UnwrapRefTypespec(leftTi.Typespec);
                        if (unwrapped?.ObjectType is UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec)
                        {
                            var mem = unwrapped.GetFieldList("Members").FirstOrDefault(m => m.Name == ma.Name.ValueText);
                            if (mem?.GetFieldRef("Typespec") is { } mts)
                                return TypeInfoFromTypespec(mts, owner);
                        }
                        if (unwrapped?.GetFieldRef("Class_defn") is { } cls)
                        {
                            for (var cur = cls; cur != null; cur = cur.GetFieldRef("Extends")?.GetFieldRef("Class_typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn"))
                            {
                                var field = cur.GetFieldList("Variables").FirstOrDefault(v => v.Name == ma.Name.ValueText);
                                if (field is not null)
                                    return TypeInfoFromTypespec(field.GetFieldRef("Typespec"), owner);
                            }
                        }
                    }
                    return null;
                }

                case IdentifierSelectNameSyntax isn:
                {
                    if (TryInferNamedType(isn.Identifier.ValueText, scope, owner, sm) is not { } cur) return null;
                    foreach (var sel in isn.Selectors.Items)
                    {
                        if (ApplyElementSelectType(cur, sel, scope, owner) is not { } next) return null;
                        cur = next;
                    }
                    return cur;
                }

                case ElementSelectExpressionSyntax esel:
                {
                    if (QualifiedElement(esel, scope) is var (home, name))
                        return home.LookupDeclType(name) is { Typespec: not null, AliasKind: null, AliasDims: null, AliasRange: null } element ? element : null;
                    if (TryInferExprType(esel.Left, scope, owner, sm, depth + 1) is not { } cur) return null;
                    return ApplyElementSelectType(cur, esel.Select, scope, owner);
                }

                case LiteralExpressionSyntax lit:
                    return lit.Kind switch
                    {
                        SyntaxKind.IntegerLiteralExpression => MakeVecType(32, true, true, owner),
                        SyntaxKind.RealLiteralExpression or SyntaxKind.TimeLiteralExpression => CreateRealTypeInfo(owner),
                        SyntaxKind.StringLiteralExpression => new TypeInfo
                        {
                            Typespec = CreateStringTs(owner),
                            Width = 64,
                            IsTwoState = true,
                            VarKind = UhdmObjectType.StringVar
                        },
                        SyntaxKind.UnbasedUnsizedLiteralExpression => MakeVecType(1, false, false, owner),
                        _ => null
                    };

                case IntegerVectorExpressionSyntax vec:
                {
                    long vw = UnsizedVectorLiteralWidth(vec);
                    bool vsgn = vec.Base.RawText.IndexOfAny(['s', 'S']) >= 0;
                    return MakeVecType(vw, vsgn, false, owner);
                }

                case PrefixUnaryExpressionSyntax pu:
                {
                    if (pu.Kind is SyntaxKind.UnaryLogicalNotExpression or
                        SyntaxKind.UnaryBitwiseAndExpression or SyntaxKind.UnaryBitwiseNandExpression or
                        SyntaxKind.UnaryBitwiseOrExpression or SyntaxKind.UnaryBitwiseNorExpression or
                        SyntaxKind.UnaryBitwiseXorExpression or SyntaxKind.UnaryBitwiseXnorExpression)
                    {
                        var inner = TryInferExprType(pu.Operand, scope, owner, sm, depth + 1);
                        return MakeVecType(1, false, inner?.IsTwoState ?? false, owner);
                    }
                    return TryInferExprType(pu.Operand, scope, owner, sm, depth + 1);
                }

                case PostfixUnaryExpressionSyntax post:
                    return TryInferExprType(post.Operand, scope, owner, sm, depth + 1);

                case BinaryExpressionSyntax bin:
                {
                    if (bin.Kind is SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or
                        SyntaxKind.CaseEqualityExpression or SyntaxKind.CaseInequalityExpression or
                        SyntaxKind.WildcardEqualityExpression or SyntaxKind.WildcardInequalityExpression or
                        SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression or
                        SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression or
                        SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression or
                        SyntaxKind.LogicalImplicationExpression or SyntaxKind.LogicalEquivalenceExpression)
                    {
                        if (TryInferExprType(bin.Left, scope, owner, sm, depth + 1) is not { } lt ||
                            TryInferExprType(bin.Right, scope, owner, sm, depth + 1) is not { } rt)
                            return null;
                        return MakeVecType(1, false, lt.IsTwoState && rt.IsTwoState, owner);
                    }
                    var ltype = TryInferExprType(bin.Left, scope, owner, sm, depth + 1);
                    var rtype = TryInferExprType(bin.Right, scope, owner, sm, depth + 1);
                    if (ltype is null || rtype is null) return null;
                    if (bin.Kind is SyntaxKind.PowerExpression or
                        SyntaxKind.LogicalShiftLeftExpression or SyntaxKind.LogicalShiftRightExpression or
                        SyntaxKind.ArithmeticShiftLeftExpression or SyntaxKind.ArithmeticShiftRightExpression)
                        return ltype;
                    if (ltype.Value.VarKind == UhdmObjectType.RealVar || rtype.Value.VarKind == UhdmObjectType.RealVar)
                    {
                        var rts = db.Create(UhdmObjectType.RealTypespec);
                        rts.Parent = owner;
                        return new TypeInfo { Typespec = rts, Width = 64, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.RealVar };
                    }
                    if (ltype.Value.VarKind == UhdmObjectType.ShortRealVar || rtype.Value.VarKind == UhdmObjectType.ShortRealVar)
                    {
                        var srts = db.Create(UhdmObjectType.ShortRealTypespec);
                        srts.Parent = owner;
                        return new TypeInfo { Typespec = srts, Width = 32, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.ShortRealVar };
                    }
                    long maxW = Math.Max(ltype.Value.Width, rtype.Value.Width);
                    bool signed = ltype.Value.IsSigned && rtype.Value.IsSigned;
                    bool twoState = ltype.Value.IsTwoState && rtype.Value.IsTwoState;
                    return MakeVecType(maxW, signed, twoState, owner);
                }

                case ConditionalExpressionSyntax cond:
                {
                    if (cond.Predicate.Conditions.FirstNode?.Expr is { } pexpr &&
                        TryInferExprType(pexpr, scope, owner, sm, depth + 1) is null)
                        return null;
                    var tt = TryInferExprType(cond.Left, scope, owner, sm, depth + 1);
                    var ft = TryInferExprType(cond.Right, scope, owner, sm, depth + 1);
                    if (tt is null || ft is null) return null;
                    if (tt.Value.VarKind == ft.Value.VarKind && tt.Value.VarKind is UhdmObjectType.StringVar or UhdmObjectType.ClassVar or UhdmObjectType.StructVar or UhdmObjectType.UnionVar)
                        return tt;
                    if (tt.Value.VarKind == UhdmObjectType.RealVar || ft.Value.VarKind == UhdmObjectType.RealVar)
                    {
                        var rts = db.Create(UhdmObjectType.RealTypespec);
                        rts.Parent = owner;
                        return new TypeInfo { Typespec = rts, Width = 64, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.RealVar };
                    }
                    if (tt.Value.VarKind == UhdmObjectType.ShortRealVar || ft.Value.VarKind == UhdmObjectType.ShortRealVar)
                    {
                        var srts = db.Create(UhdmObjectType.ShortRealTypespec);
                        srts.Parent = owner;
                        return new TypeInfo { Typespec = srts, Width = 32, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.ShortRealVar };
                    }
                    return MakeVecType(Math.Max(tt.Value.Width, ft.Value.Width), tt.Value.IsSigned && ft.Value.IsSigned, tt.Value.IsTwoState && ft.Value.IsTwoState, owner);
                }

                case CastExpressionSyntax ce:
                {
                    if (TryResolveTypeExpr(ce.Left, scope, owner, sm) is { Typespec: not null } ctype)
                        return ctype;
                    if (EvalConst(ce.Left, scope) is long cw && cw > 0 &&
                        TryInferExprType(ce.Right.Expression, scope, owner, sm, depth + 1) is { } inner)
                        return MakeVecType(cw, inner.IsSigned, inner.IsTwoState, owner);
                    return null;
                }

                case SignedCastExpressionSyntax sce:
                {
                    if (TryInferExprType(sce.Inner.Expression, scope, owner, sm, depth + 1) is not { } inner)
                        return null;
                    bool sgn = sce.Signing.Kind == TokenKind.SignedKeyword;
                    return MakeVecType(inner.Width, sgn, inner.IsTwoState, owner);
                }

                case ConcatenationExpressionSyntax:
                case MultipleConcatenationExpressionSyntax:
                    return EvalBitsOfExpr(expr, scope) is long catW && catW > 0
                        ? MakeVecType(catW, false, false, owner) : null;

                case InvocationExpressionSyntax inv:
                {
                    if (inv.Left is SystemNameSyntax sys)
                    {
                        string sn = sys.SystemIdentifier.ValueText;
                        if (sn is "$countdrivers" or "$is_signed") return MakeVecType(1, false, true, owner);
                        if (sn == "$simtime") return MakeVecType(64, false, true, owner);
                        if (sn == "$simparam$str") return MakeVecType(1024, false, true, owner);
                        if (sn == "$sizeof") return MakeVecType(32, false, true, owner);
                        if (sn is "$mti_random" or "$mti_dist_uniform" or "$fopenr" or "$fopenw" or "$fopena" or "$fputc")
                            return MakeVecType(32, true, true, owner);
                        if (sn is "$bits" or "$clog2" or "$size" or "$left" or "$right" or "$low" or "$high" or
                            "$increment" or "$dimensions" or "$unpacked_dimensions" or "$rtoi" or "$urandom" or "$random")
                            return MakeVecType(32, sn != "$urandom", true, owner);
                        if (sn is "$itor" or "$bitstoreal" or "$realtime" or "$sin" or "$cos" or "$tan" or "$min" or "$max" or "$abstime" or "$simparam"
                            or "$abs" or "$sqrt" or "$ln" or "$log10" or "$exp" or "$floor" or "$ceil"
                            or "$asin" or "$asinh" or "$atan" or "$atan2" or "$atanh" or "$cosh" or "$hypot" or "$pow" or "$sinh" or "$tanh")
                        {
                            var rts = db.Create(UhdmObjectType.RealTypespec);
                            rts.Parent = owner;
                            return new TypeInfo { Typespec = rts, Width = 64, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.RealVar };
                        }
                        if (sn == "$bitstoshortreal")
                        {
                            var srts = db.Create(UhdmObjectType.ShortRealTypespec);
                            srts.Parent = owner;
                            return new TypeInfo { Typespec = srts, Width = 32, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.ShortRealVar };
                        }
                        if (sn is "$sformatf" or "$psprintf" or "$typename" or "$stacktrace")
                            return new TypeInfo { Typespec = CreateStringTs(owner), Width = 64, IsTwoState = true, VarKind = UhdmObjectType.StringVar };
                        if (sn is "$signed" or "$unsigned" && inv.Arguments?.Parameters.FirstNode is OrderedArgumentSyntax oa &&
                            UnwrapPropExpr(oa.Expr) is { } a0 &&
                            TryInferExprType(a0, scope, owner, sm, depth + 1) is { } inner)
                            return MakeVecType(inner.Width, sn == "$signed", inner.IsTwoState, owner);
                    }
                    else if (inv.Left is IdentifierNameSyntax fid)
                    {
                        if (scope.LookupFunction(fid.Identifier.ValueText)?.GetFieldRef("Return") is { } retNode)
                            return TypeInfoFromTypespec(retNode.GetFieldRef("Typespec"), owner);
                        if (scope.LookupDecl(fid.Identifier.ValueText) is null &&
                            fid.Identifier.ValueText is "asin" or "asinh" or "atan" or "atan2" or "atanh" or
                                "ceil" or "cos" or "cosh" or "exp" or "floor" or "hypot" or
                                "ln" or "log" or "pow" or "sin" or "sinh" or "sqrt" or "tan" or "tanh")
                        {
                            var rts = db.Create(UhdmObjectType.RealTypespec);
                            rts.Parent = owner;
                            return new TypeInfo { Typespec = rts, Width = 64, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.RealVar };
                        }
                    }
                    return null;
                }

                default:
                    return null;
            }
        }

        private UhdmNode CreateStringTs(UhdmNode? owner)
        {
            var sts = db.Create(UhdmObjectType.StringTypespec);
            sts.Parent = owner;
            return sts;
        }

        private TypeInfo CreateRealTypeInfo(UhdmNode? owner)
        {
            var rts = db.Create(UhdmObjectType.RealTypespec);
            rts.Parent = owner;
            return new TypeInfo { Typespec = rts, Width = 64, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.RealVar };
        }

        private static string ExtractNameText(NameSyntax? name) => name switch
        {
            { Kind: SyntaxKind.ConstructorName } => "new",
            { Kind: SyntaxKind.UnitScope } => "$unit",
            { Kind: SyntaxKind.RootScope } => "$root",
            IdentifierNameSyntax id => id.Identifier.ValueText,
            SystemNameSyntax sys => sys.SystemIdentifier.ValueText,
            ScopedNameSyntax sc => ExtractNameText(sc.Left) + (sc.Separator.Kind == TokenKind.Dot ? "." : "::") + ExtractNameText(sc.Right),
            _ => string.Empty,
        };

        // Import direct declarations, never the package's own wildcard
        // imports or synthetic names added by template specialization.
        private static IEnumerable<string> DeclaredTypeNames(MemberSyntax member)
        {
            switch (member)
            {
                case ClassDeclarationSyntax cls:
                    yield return cls.Name.ValueText;
                    break;
                case TypedefDeclarationSyntax alias:
                    yield return alias.Name.ValueText;
                    break;
                case ParameterDeclarationStatementSyntax { Parameter: TypeParameterDeclarationSyntax tpd }:
                    foreach (var td in tpd.Declarators.Nodes)
                        if (td.Name.ValueText.Length > 0)
                            yield return td.Name.ValueText;
                    break;
            }
        }

        // The array that a dotted name such as port.values[1][2] takes one element of. Its declared type is that of the elements.
        private (ScopeContext Home, string Name)? QualifiedElement(ElementSelectExpressionSyntax select, ScopeContext scope)
        {
            int selects = 0;
            ExpressionSyntax array = select;
            for (; array is ElementSelectExpressionSyntax element; selects++)
            {
                if (element.Select.Selector is not BitSelectSyntax) return null;
                array = StripParens(element.Left);
            }
            if (MemberHome(array, scope) is not var (home, name)) return null;
            int rank = home.LookupArrayDims(name)?.Dims.Length ??
                (home.LookupDecl(name) is { ObjectType: UhdmObjectType.ArrayVar or UhdmObjectType.ArrayNet } signal ? Math.Max(1, signal.GetFieldList("Ranges").Count) : 0);
            return rank > 0 && selects == rank ? (home, name) : null;
        }

        private TypeInfo? QualifiedType(ScopedNameSyntax path)
        {
            if (path is not {Separator.Kind:TokenKind.DoubleColon,Left:IdentifierNameSyntax pkg,Right:IdentifierNameSyntax type})
                return null;
            string source=pkg.Identifier.ValueText, name=type.Identifier.ValueText;
            if (!packages.TryGetValue(source,out var def)) return null;
            if (!packageTypeNames.TryGetValue(source,out var declared))
            {
                declared=new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in def.Syntax.Members.Items)
                    foreach (var declaredName in DeclaredTypeNames(member)) declared.Add(declaredName);
                packageTypeNames[source]=declared;
            }
            return declared.Contains(name) ? PackageTypedef(source,name) : null;
        }

        /// <summary>The type named <c>package::name</c>, including types the package imports.</summary>
        private TypeInfo? PackageTypedef(string package,string name)
        {
            EnsurePackageElaborated(package);
            return pkgTypedefs.TryGetValue(package,out var types) && types.TryGetValue(name,out var result) ? result : null;
        }

        // The scope of each package's functions. An import copies the function's name, not what its body refers to.
        private readonly Dictionary<FunctionDeclarationSyntax, ScopeContext> packageFunctionHomes = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// The function that a call names, as <c>name</c> or <c>package::name</c>, and the scope that its body sees: the one it
        /// is declared in, whatever the names mean where the call stands.
        /// </summary>
        private FunctionDeclarationSyntax? CalledFunction(ExpressionSyntax callee, ScopeContext scope, out ScopeContext home)
        {
            home = scope;
            FunctionDeclarationSyntax? function = null;
            if (callee is IdentifierNameSyntax id) function = scope.LookupFuncDecl(id.Identifier.ValueText, out home);
            else if (callee is ScopedNameSyntax { Left: IdentifierNameSyntax package, Right: IdentifierNameSyntax name })
            {
                string source = package.Identifier.ValueText;
                EnsurePackageElaborated(source);
                if (!pkgFuncDecls.TryGetValue(source, out var functions) || !functions.TryGetValue(name.Identifier.ValueText, out function))
                    function = rootScope.LookupFuncDecl(name.Identifier.ValueText, out home);
            }
            if (function != null && packageFunctionHomes.TryGetValue(function, out var declared)) home = declared;
            return function;
        }

        private ScopeContext ModuleTypeParent(ModuleDef def)
        {
            if (def.UnitImports is not {Length:>0} imports) return rootScope;
            // Keep imports out of the module's local table, where a
            // declaration can legally hide a wildcard candidate.
            foreach (var import in imports)
            foreach (var item in import.Items.Nodes)
                if (!packages.ContainsKey(item.Package.ValueText))
                    AddError($"VFE_PACKAGE_IMPORT {def.Sm.GetFileName(item.Package.Location)}:{def.Sm.GetLineNumber(item.Package.Location)} unknown package {item.Package.ValueText}");
            TypeInfo? Resolve(string name)
            {
                if (!UnitImportCandidates(imports).TryGetValue(name,out var entry) ||
                    !entry.Explicit && rootScope.Typedefs.ContainsKey(name)) return null;
                if (entry.Ambiguous)
                {
                    var token=def.Syntax.Header.Name;
                    AddError($"VFE_AMBIGUOUS_IMPORT {def.Sm.GetFileName(token.Location)}:{def.Sm.GetLineNumber(token.Location)} ambiguous unit type {name}");
                    return null;
                }
                EnsurePackageElaborated(entry.Package);
                return pkgTypedefs.TryGetValue(entry.Package,out var types) && types.TryGetValue(name,out var result) ? result : null;
            }
            var unitScope = new ScopeContext { ScopeNode = rootScope.ScopeNode, Parent = rootScope, UnitType = Resolve };
            ImportUnit(imports, unitScope);
            return unitScope;
        }

        /// <summary>
        /// The compilation unit as the declaration sees it, with the packages imported before it. They are read when a name
        /// isn't one of the unit's own, because a package can need earlier declarations of the unit.
        /// </summary>
        private ScopeContext UnitView(SyntaxNode declaration)
        {
            if (!importsBefore.TryGetValue(declaration, out var imports)) return rootScope;
            if (unitViews.TryGetValue(imports, out var view)) return view;
            ScopeContext? imported = null;
            return unitViews[imports] = new ScopeContext(rootScope, () =>
            {
                if (imported != null || !unitImportsReady) return imported;
                imported = new ScopeContext();
                ImportUnit(imports, imported);
                foreach (var (name, entry) in UnitImportCandidates(imports))
                    if (!entry.Ambiguous && pkgTypedefs.TryGetValue(entry.Package, out var types) && types.TryGetValue(name, out var type))
                        imported.Typedefs[name] = type;
                return imported;
            });
        }

        /// <summary>Copies what the imports name into the scope, except what the compilation unit declares itself.</summary>
        private void ImportUnit(PackageImportDeclarationSyntax[] imports, ScopeContext unitScope)
        {
            // Single names come last, so that they replace what a wildcard gave.
            foreach (var item in imports.SelectMany(import => import.Items.Nodes).OrderBy(item => item.Item.ValueText is not ("" or "*")))
            {
                string source = item.Package.ValueText, requested = item.Item.ValueText;
                if (!packages.ContainsKey(source)) continue;
                bool single = requested.Length != 0 && requested != "*";
                EnsurePackageElaborated(source);
                var given = packageExports.GetValueOrDefault(source);
                void CopyMap<T>(Dictionary<string, ScopeMap<T>> pkgMap, Func<ScopeContext, ScopeMap<T>> table)
                {
                    if ((given != null ? table(given) : pkgMap.GetValueOrDefault(source)) is not { } src) return;
                    var (dst, rootMap) = (table(unitScope), table(rootScope));
                    if (single)
                    {
                        if (src.TryGetValue(requested, out var value)) dst[requested] = value;
                        return;
                    }
                    if (!src.Overlaps(rootMap))
                    {
                        dst.Import(src);
                        return;
                    }
                    foreach (var (k, v) in src)
                        if (!rootMap.ContainsKey(k)) dst[k] = v;
                }
                CopyMap(pkgParams, static scope => scope.Params);
                CopyMap(pkgWideParams, static scope => scope.WideParams);
                if ((given?.UnboundedParams ?? pkgUnboundedParams.GetValueOrDefault(source)) is { } upm)
                    foreach (var u in upm)
                        if (single ? u == requested : !rootScope.UnboundedParams.Contains(u))
                            unitScope.UnboundedParams.Add(u);
                CopyMap(pkgStringParams, static scope => scope.StringParams);
                CopyMap(pkgRealParams, static scope => scope.RealParams);
                CopyMap(pkgParamPackedDims, static scope => scope.ParamPackedDims);
                CopyMap(pkgConstArrays, static scope => scope.ConstArrays);
                CopyMap(pkgStoredConstants, static scope => scope.StoredConstants);
                CopyMap(pkgDecls, static scope => scope.Decls);
                CopyMap(pkgDeclTypes, static scope => scope.DeclTypes);
                CopyMap(pkgArrayDims, static scope => scope.ArrayDims);
                CopyMap(pkgEnums, static scope => scope.Enums);
                CopyMap(pkgFuncDecls, static scope => scope.FuncDecls);
                CopyMap(pkgFunctions, static scope => scope.Functions);
                CopyMap(pkgPropDecls, static scope => scope.PropDecls);
                CopyMap(pkgSeqDecls, static scope => scope.SeqDecls);
                CopyMap(pkgLetDecls, static scope => scope.LetDecls);
                if ((given?.Checkers ?? pkgCheckers.GetValueOrDefault(source)) is { } cm)
                    foreach (var c in cm)
                        if (single ? c == requested : !rootScope.Checkers.Contains(c))
                            unitScope.Checkers.Add(c);
            }
        }

        /// <summary>The package that each imported type name comes from. The imports array is shared by every instance of a module.</summary>
        private Dictionary<string,(string Package,bool Explicit,bool Ambiguous)> UnitImportCandidates(PackageImportDeclarationSyntax[] imports)
        {
            if (unitImportCandidates.TryGetValue(imports,out var candidates)) return candidates;
            candidates=[];
            foreach (var import in imports)
            foreach (var item in import.Items.Nodes)
            {
                string source=item.Package.ValueText, requested=item.Item.ValueText;
                if (!packages.TryGetValue(source,out var package)) continue;
                bool single=requested.Length!=0 && requested!="*";
                foreach (var (name,origin) in GivenTypeNames(source,package,[]))
                {
                    if (single && requested!=name) continue;
                    if (!candidates.TryGetValue(name,out var prior) || single && !prior.Explicit)
                        candidates[name]=(origin,single,false);
                    else if (prior.Explicit==single && prior.Package!=origin)
                        candidates[name]=(prior.Package,single,true);
                }
            }
            return unitImportCandidates[imports]=candidates;
        }

        // The types that an import of the package can name, with the package that declares each: its own and those it exports.
        private IEnumerable<(string Name,string Origin)> GivenTypeNames(string source,ModuleDef package,HashSet<string> seen)
        {
            if (!seen.Add(source)) yield break;
            var members=package.Syntax.Members.Items;
            foreach (var member in members)
            foreach (var name in DeclaredTypeNames(member))
                yield return (name,source);
            var exports=members.OfType<PackageExportDeclarationSyntax>().SelectMany(export=>export.Items.Nodes);
            if (members.Any(member=>member is PackageExportAllDeclarationSyntax))
                exports=exports.Concat(package.Syntax.Header.Imports.Items.Concat(members.OfType<PackageImportDeclarationSyntax>()).SelectMany(import=>import.Items.Nodes));
            foreach (var item in exports)
                if (packages.TryGetValue(item.Package.ValueText,out var other))
                    foreach (var (name,origin) in GivenTypeNames(item.Package.ValueText,other,[.. seen]))
                        if (item.Item.ValueText is "" or "*" || item.Item.ValueText==name) yield return (name,origin);
        }

        private void EnsurePackageElaborated(string pkgName)
        {
            if (elaboratedPackages.Contains(pkgName) || !packages.TryGetValue(pkgName, out var def)) return;
            elaboratedPackages.Add(pkgName);

            var pnode = db.Create(UhdmObjectType.Package);
            pnode.Parent = designNode;
            SetLoc(pnode, def.Syntax, def.Sm);
            pnode.SetString("VpiName", pkgName);
            pnode.SetString("VpiFullName", pkgName);
            designNode?.AddListRef("AllPackages", pnode);

            var pscope = new ScopeContext { ScopeNode = pnode, Parent = ModuleTypeParent(def), HierPath = pkgName,
                AutomaticUnit = def.Syntax.Header.Lifetime.Kind == TokenKind.AutomaticKeyword };
            ExtractLocalTimeUnits(def.Syntax.Members.Items, out var pkgLocalTu, out var pkgLocalTp);
            var (pkgTu, pkgTp) = ResolveEffectiveTimeScale(pkgLocalTu, pkgLocalTp, def.CuUnitExp, def.CuPrecExp, def.DirUnitExp, def.DirPrecExp);
            if (pkgTu.HasValue || pkgTp.HasValue)
            {
                pscope.SetTimescale(pkgTu, pkgTp);
                AttachTimeScale(pnode, pkgTu, pkgTp, def.Sm, def.Syntax);
            }
            var pfuncs = new ScopeMap<FunctionDeclarationSyntax>();
            var pfuncNodes = new ScopeMap<UhdmNode>();
            var pprops = new ScopeMap<PropertyDeclarationSyntax>();
            var pseqs = new ScopeMap<SequenceDeclarationSyntax>();
            var plets = new ScopeMap<LetInfo>();
            var pcheckers = new HashSet<string>(StringComparer.Ordinal);
            var funcDeclList = new List<FunctionDeclarationSyntax>();
            var deferredData = new List<DataDeclarationSyntax>();
            var deferredNets = new List<NetDeclarationSyntax>();

            // The tables fill as the package is read, so that its own members can also name it: pkg::item.
            pkgParams[pkgName] = pscope.Params;
            pkgWideParams[pkgName] = pscope.WideParams;
            pkgStringParams[pkgName] = pscope.StringParams;
            pkgRealParams[pkgName] = pscope.RealParams;
            pkgParamPackedDims[pkgName] = pscope.ParamPackedDims;
            pkgConstArrays[pkgName] = pscope.ConstArrays;
            pkgStoredConstants[pkgName] = pscope.StoredConstants;
            pkgTypedefs[pkgName] = pscope.Typedefs;
            pkgDecls[pkgName] = pscope.Decls;
            pkgDeclTypes[pkgName] = pscope.DeclTypes;
            pkgArrayDims[pkgName] = pscope.ArrayDims;
            pkgEnums[pkgName] = pscope.Enums;
            pkgFuncDecls[pkgName] = pfuncs;
            pkgFunctions[pkgName] = pfuncNodes;
            pkgPropDecls[pkgName] = pprops;
            pkgSeqDecls[pkgName] = pseqs;
            pkgLetDecls[pkgName] = plets;
            pkgCheckers[pkgName] = pcheckers;
            pkgUnboundedParams[pkgName] = pscope.UnboundedParams;

            foreach (var imp in def.Syntax.Header.Imports.Items)
                Import(imp, pscope);

            // Make identities visible to qualified aliases inside the
            // package. Populate bodies after binding the package typedefs.
            var classes=DeclareScopedClasses(def.Syntax.Members.Items,pscope,pnode,def.Sm);
            pkgTypedefs[pkgName]=pscope.Typedefs;
            // Register definitions before any alias can specialize a class.
            foreach (var method in def.Syntax.Members.Items.OfType<FunctionDeclarationSyntax>())
                if (method.Prototype.Name is ScopedNameSyntax {Separator.Kind:TokenKind.DoubleColon} path)
                    RegisterExternal(pkgName+"::",path,method,def.Sm);
            // A constant function can be called before its declaration (IEEE 1800-2023 13.4.3).
            foreach (var function in def.Syntax.Members.Items.OfType<FunctionDeclarationSyntax>())
                if (function.Prototype.Name is not ScopedNameSyntax && ExtractNameText(function.Prototype.Name) is { Length: > 0 } functionName)
                {
                    pfuncs[functionName] = pscope.FuncDecls[functionName] = function;
                    packageFunctionHomes[function] = pscope;
                }
            foreach (var m in def.Syntax.Members.Items)
            {
                switch (m)
                {
                    case PackageImportDeclarationSyntax imp:
                        Import(imp, pscope);
                        break;
                    case PackageExportDeclarationSyntax export:
                        foreach (var item in export.Items.Nodes)
                            if (item.Item.ValueText is { Length: > 0 } single && single != "*")
                                Import(item.Package.ValueText, single, pscope);
                        break;
                    case ParameterDeclarationStatementSyntax { Parameter: TypeParameterDeclarationSyntax tpd }:
                    {
                        foreach (var td in tpd.Declarators.Nodes)
                        {
                            string tname = td.Name.ValueText;
                            if (tname.Length > 0 && td.Assignment?.Type is { } rhsType)
                                pscope.Typedefs[tname] = ResolveDataType(rhsType, pscope, pnode, def.Sm);
                        }
                        break;
                    }
                    case ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd }:
                    {
                        pd = WithBasicType(pd, pscope);
                        bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        var explicitTypeInfo = ResolveExplicitParamType(pd.Type, pscope);
                        (uint? Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            if (explicitTypeInfo is { PackedDims.Length: >= 1 } eti2)
                                pscope.ParamPackedDims[pname] = eti2.PackedDims;
                            if (StoreConstant(pd.Type, decl, null, null, pscope, pnode, def.Sm)) continue;
                            if (EvalConstArrayParam(pd, decl, pscope) is { } carr)
                            {
                                pscope.ConstArrays[pname] = carr;
                                carr.Declared = (pd.Type, decl, pscope, pnode, def.Sm);
                                continue;
                            }
                            if (pd.Type.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType)
                            {
                                double rval = RealParameterValue(decl, pname, pscope, def.Sm);
                                EmitRealParameter(pscope, pnode, pd.Type, decl, pname, rval, isLocal, false, def.Sm);
                                continue;
                            }
                            if (decl.Initializer?.Expr is { } ie)
                            {
                                if (IsUnboundedExpr(ie, pscope))
                                {
                                    pscope.UnboundedParams.Add(pname);
                                    ConstBits? cbOptU = explicitWs is (uint ewU, bool esU) ? ConstBits.FromI64(0, ewU, esU)
                                        : explicitWs is (null, bool esU2) ? ConstBits.FromI64(0, 32, esU2) : null;
                                    EmitParameter(pscope, pnode, pd.Type, decl, pname, 0, isLocal, false, def.Sm, cbOptU);
                                    continue;
                                }
                                if (EvalParamText(ie, pscope, pnode, def.Sm) is string sv)
                                {
                                    if (pd.Type.Kind == SyntaxKind.StringType) pscope.DynamicTextParameters.Add(pname);
                                    pscope.StringParams[pname] = sv;
                                    continue;
                                }
                                if (pd.Type is ImplicitTypeSyntax && explicitWs is null && EvalConstReal(ie, pscope) is double irv)
                                {
                                    EmitRealParameter(pscope, pnode, pd.Type, decl, pname, irv, isLocal, false, def.Sm);
                                    continue;
                                }
                                if (EvalConstReal(ie, pscope) is double irvInt && double.IsFinite(irvInt) &&
                                    explicitWs is not null)
                                {
                                    long riv = (long)Math.Round(irvInt, MidpointRounding.AwayFromZero);
                                    var cb = CoerceParamBits(ie, ConstBits.FromI64(riv, 64, true), explicitWs);
                                    EmitParameter(pscope, pnode, pd.Type, decl, pname, cb.ToI64(), isLocal, false, def.Sm, cb);
                                    continue;
                                }
                                if (EvalConstStructParam(pd.Type, ie, pscope) is { } stVal)
                                {
                                    if (pd.Type is not ImplicitTypeSyntax)
                                    {
                                        var pti = ResolveDataType(pd.Type, pscope, pnode, def.Sm);
                                        if (UnwrapToStructTypespec(pti.Typespec) is not null || pti.ElemStructTs is not null)
                                            pscope.DeclTypes[pname] = pti;
                                    }
                                    EmitParameter(pscope, pnode, pd.Type, decl, pname, stVal.Full.ToI64(), isLocal, false, def.Sm, stVal.Full);
                                    foreach (var (fname, fb) in stVal.Fields)
                                    {
                                        string fk = $"{pname}.{fname}";
                                        pscope.Params[fk] = fb.ToI64();
                                        pscope.WideParams[fk] = fb;
                                    }
                                    continue;
                                }
                                if (EvalParamBits(ie, pscope, explicitTypeInfo, pd.Type) is ConstBits bv)
                                {
                                    if (pd.Type is not ImplicitTypeSyntax && ResolveStructTypespecNode(pd.Type, pscope) is not null)
                                    {
                                        var pti = ResolveDataType(pd.Type, pscope, pnode, def.Sm);
                                        if (UnwrapToStructTypespec(pti.Typespec) is not null || pti.ElemStructTs is not null)
                                            pscope.DeclTypes[pname] = pti;
                                    }
                                    var cb = CoerceParamBits(ie, bv, explicitWs);
                                    EmitParameter(pscope, pnode, pd.Type, decl, pname, cb.ToI64(), isLocal, false, def.Sm, cb);
                                    continue;
                                }
                            }
                            if (pd.Type is not ImplicitTypeSyntax && ResolveStructTypespecNode(pd.Type, pscope) is not null)
                            {
                                var pti = ResolveDataType(pd.Type, pscope, pnode, def.Sm);
                                if (UnwrapToStructTypespec(pti.Typespec) is not null || pti.ElemStructTs is not null)
                                    pscope.DeclTypes[pname] = pti;
                            }
                            long? known = decl.Initializer?.Expr is { } ie2 ? EvalParamNumber(ie2, pscope, explicitTypeInfo, pd.Type) : null;
                            if (known is null && decl.Initializer?.Expr is { } wildcard &&
                                TryLowerFourStateParamConst(wildcard, pscope, pnode, explicitWs, def.Sm, pd.Type, explicitTypeInfo) is { } raw)
                            {
                                EmitParameter(pscope, pnode, pd.Type, decl, pname, 0, isLocal, false, def.Sm, null, raw);
                                continue;
                            }
                            long val = known ?? (decl.Initializer?.Expr is null ? 0 : ReportUnresolvedParameter(decl, pname, def.Sm));
                            ConstBits? cbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(val, ew, es)
                                : explicitWs is (null, bool es2) ? ConstBits.FromI64(val, 32, es2) : null;
                            EmitParameter(pscope, pnode, pd.Type, decl, pname, val, isLocal, false, def.Sm, cbOpt);
                        }
                        break;
                    }
                    case TypedefDeclarationSyntax td:
                    {
                        string tname = td.Name.ValueText;
                        // An import must retain the package's associative key,
                        // including when the consumer shadows its spelling.
                        // The alias can specialize a class before its siblings have members, so
                        // its method bodies wait until the package's classes are declared.
                        bool bindsBodies=unitBound;
                        unitBound=false;
                        TypeInfo ti;
                        try { ti = ResolveAlias(td,pscope,pnode,def.Sm); }
                        finally { unitBound=bindsBodies; }
                        if (ti.Typespec is not null)
                        {
                            // Adding an alias must not rename the shared typespec.
                            if (ti.Typespec.Name.Length == 0) ti.Typespec.SetString("VpiName", tname);
                            pnode.AddListRef("Typespecs", ti.Typespec);
                        }
                        pscope.Typedefs[tname] = ti;
                        break;
                    }
                    case DPIImportSyntax pkgDpiImp:
                    {
                        string impName = ExtractNameText(pkgDpiImp.Method.Name);
                        ElaborateDpiImport(pkgDpiImp, pscope, pnode, pkgName + "::", def.Sm);
                        if (impName.Length > 0 && pscope.Functions.TryGetValue(impName, out var impTf))
                            pfuncNodes[impName] = impTf;
                        break;
                    }
                    case DPIExportSyntax:
                        break;  // Applied below. The function may be declared after its export.
                    case FunctionDeclarationSyntax {Prototype.Name:ScopedNameSyntax {Separator.Kind:TokenKind.DoubleColon}}:
                        // An external definition is a class member, never a free function.
                        break;
                    case FunctionDeclarationSyntax fd:
                    {
                        string fname = ExtractNameText(fd.Prototype.Name);
                        if (fname.Length > 0)
                        {
                            pfuncs[fname] = fd;
                            pscope.FuncDecls[fname] = fd;
                            bool isTask = fd.Kind == SyntaxKind.TaskDeclaration;
                            var tf = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
                            tf.Parent = pnode;
                            SetLoc(tf, fd, def.Sm);
                            tf.SetString("VpiName", fname);
                            tf.SetString("VpiFullName", pkgName + "::" + fname);
                            pnode.AddListRef("Task_funcs", tf);
                            pscope.Functions[fname] = tf;
                            pfuncNodes[fname] = tf;
                            funcDeclList.Add(fd);
                            // Class bodies are bound first and may call this function.
                            pendingFuncSigs[tf] = (fd, pscope, def.Sm);
                        }
                        break;
                    }
                    case ForwardTypedefDeclarationSyntax:
                        break;
                    case DataDeclarationSyntax dd:
                        deferredData.Add(dd);
                        break;
                    case NetDeclarationSyntax nd:
                        deferredNets.Add(nd);
                        break;
                    case PropertyDeclarationSyntax propDecl:
                    {
                        string propName = propDecl.Name.ValueText;
                        if (propName.Length > 0) pprops[propName] = propDecl;
                        break;
                    }
                    case SequenceDeclarationSyntax seqDecl:
                    {
                        string seqName = seqDecl.Name.ValueText;
                        if (seqName.Length > 0) pseqs[seqName] = seqDecl;
                        break;
                    }
                    case LetDeclarationSyntax letDecl:
                    {
                        string letName = letDecl.Identifier.ValueText;
                        if (letName.Length > 0) pscope.LetDecls[letName] = plets[letName] = new LetInfo(letDecl, pscope);
                        break;
                    }
                    case CheckerDeclarationSyntax chkDecl:
                    {
                        string chkName = chkDecl.Name.ValueText;
                        if (chkName.Length > 0) pcheckers.Add(chkName);
                        break;
                    }
                }
            }

            // A class body can call a function of the package before its signature is built.
            foreach (var fd in funcDeclList)
                if (pscope.Functions.GetValueOrDefault(ExtractNameText(fd.Prototype.Name)) is { } early) pendingFuncSigs[early] = (fd, pscope, def.Sm);
            if (classes.Count!=0) PopulateClasses(pscope,classes);
            else if (unitBound) BindClassBodies();
            foreach (var fd in funcDeclList)
                PreElaborateFunctionSignature(fd, pscope, def.Sm);
            foreach (var export in def.Syntax.Members.Items.OfType<DPIExportSyntax>())
                ApplyDpiExport(export, pscope, def.Sm);
            foreach (var dd in deferredData)
            {
                var ti = ResolveDataType(dd.Type, pscope, pnode, def.Sm);
                foreach (var decl in dd.Declarators.Nodes)
                {
                    var v = EmitSignalDecl(pscope, pnode, decl.Name.ValueText, ti, isNet: false, decl, isPort: false, def.Sm);
                    MarkConstant(v, dd);
                    AttachAttributes(v, dd.Attributes, pscope, def.Sm);
                }
            }
            foreach (var nd in deferredNets)
            {
                var ti = ResolveDataType(nd.Type, pscope, pnode, def.Sm);
                int netType = NetTypeFromToken(nd.NetType.Kind);
                foreach (var decl in nd.Declarators.Nodes)
                {
                    string nname = decl.Name.ValueText;
                    var net = EmitSignalDecl(pscope, pnode, nname, ti, isNet: true, decl, isPort: false, def.Sm, netType: netType);
                    AttachAttributes(net, nd.Attributes, pscope, def.Sm);
                    AttachDriverDelay(net, nd.Delay, pscope, def.Sm, true);
                    AttachDriveStrength(net, nd.Strength);
                    if (decl.Initializer?.Expr is { } nie)
                        pendingNetInits.Add(new PendingNetInit(pnode, net, nname, nie, def.Sm));
                    else if (netType is UhdmVpi.VpiSupply0 or UhdmVpi.VpiSupply1 && decl.Dimensions.Count == 0 && ti.FixedRow == null)
                        EmitSupplyDriver(pnode, net, nname, ti, nd.NetType.Kind, decl, def.Sm);
                }
            }
            for (int i = 0; i < pendingNetInits.Count; i++)
            {
                var pni = pendingNetInits[i];
                if (!ReferenceEquals(pni.ScopeNode, pnode)) continue;
                var ca = db.Create(UhdmObjectType.ContAssign);
                ca.Parent = pnode;
                ca.SetBool("VpiNetDeclAssign", true);
                CopyDriveStrength(pni.NetNode, ca);
                SetLoc(ca, pni.RhsExpr, pni.Sm);
                ca.SetRef("Lhs", MakeRefObj(pni.Name, pni.NetNode, ca));
                ca.SetRef("Rhs", NetValue(pni.RhsExpr, pni.NetNode, pscope, ca, pni.Sm));
                pnode.AddListRef("Instance_items", ca);
            }
            pendingNetInits.RemoveAll(p => ReferenceEquals(p.ScopeNode, pnode));
            foreach (var fd in funcDeclList)
                ElaborateFunctionBody(fd, pscope, def.Sm);

            foreach (var (ename, einfo) in pscope.Enums)
            {
                pscope.Params[ename] = einfo.Value;
                pscope.WideParams[ename] = einfo.Bits;
            }

            DeclareRemainingParameters(pscope, pnode, def.Syntax.Members.Items, null, def.Sm);
            FinishPackage(pkgName, def, pscope);
        }

        // What a package gives to those who import it: its own names and those it exports, not all that it imports (IEEE 1800-2023 26.6).
        private readonly Dictionary<string, ScopeContext> packageExports = [];

        private void FinishPackage(string name, ModuleDef def, ScopeContext scope)
        {
            var imports = def.Syntax.Header.Imports.Items.Concat(def.Syntax.Members.Items.OfType<PackageImportDeclarationSyntax>()).ToArray();
            var exports = def.Syntax.Members.Items.OfType<PackageExportDeclarationSyntax>().SelectMany(export => export.Items.Nodes);
            if (def.Syntax.Members.Items.Any(member => member is PackageExportAllDeclarationSyntax))
                exports = exports.Concat(imports.SelectMany(import => import.Items.Nodes));
            var items = exports.ToArray();
            if (imports.Length == 0 && items.Length == 0) return;
            var given = new ScopeContext();
            // Single names come last, so that they replace what a wildcard gave.
            foreach (var item in items.OrderBy(item => item.Item.ValueText is not ("" or "*"))) ImportPackageInto(item.Package.ValueText, item.Item.ValueText, given);
            // package::name also finds what the package only imports.
            void Give<T>(Dictionary<string, ScopeMap<T>> tables, Func<ScopeContext, ScopeMap<T>> of)
            {
                var own = tables[name];
                of(given).Import(own);
                var all = new ScopeMap<T>();
                foreach (var imported in scope.ImportScopes) all.Import(of(imported));
                all.Import(own);
                tables[name] = all;
            }
            void GiveNames(Dictionary<string, HashSet<string>> tables, Func<ScopeContext, HashSet<string>> of)
            {
                of(given).UnionWith(tables[name]);
                tables[name] = [.. scope.ImportScopes.SelectMany(of), .. tables[name]];
            }
            Give(pkgParams, static scope => scope.Params);
            Give(pkgWideParams, static scope => scope.WideParams);
            GiveNames(pkgUnboundedParams, static scope => scope.UnboundedParams);
            Give(pkgStringParams, static scope => scope.StringParams);
            Give(pkgRealParams, static scope => scope.RealParams);
            Give(pkgParamPackedDims, static scope => scope.ParamPackedDims);
            Give(pkgConstArrays, static scope => scope.ConstArrays);
            Give(pkgStoredConstants, static scope => scope.StoredConstants);
            Give(pkgTypedefs, static scope => scope.Typedefs);
            Give(pkgDecls, static scope => scope.Decls);
            Give(pkgDeclTypes, static scope => scope.DeclTypes);
            Give(pkgArrayDims, static scope => scope.ArrayDims);
            Give(pkgEnums, static scope => scope.Enums);
            Give(pkgFuncDecls, static scope => scope.FuncDecls);
            Give(pkgFunctions, static scope => scope.Functions);
            Give(pkgPropDecls, static scope => scope.PropDecls);
            Give(pkgSeqDecls, static scope => scope.SeqDecls);
            Give(pkgLetDecls, static scope => scope.LetDecls);
            GiveNames(pkgCheckers, static scope => scope.Checkers);
            packageExports[name] = given;
        }

        private void ImportPackageInto(string pkgName, string itemName, ScopeContext target)
        {
            if (!packages.ContainsKey(pkgName)) return;
            EnsurePackageElaborated(pkgName);
            bool all = string.IsNullOrEmpty(itemName) || itemName == "*";
            var given = packageExports.GetValueOrDefault(pkgName);
            void Import<T>(Dictionary<string, ScopeMap<T>> source, Func<ScopeContext, ScopeMap<T>> into)
            {
                var from = given != null ? into(given) : source.GetValueOrDefault(pkgName);
                if (from is null || from.Count == 0) return;
                if (all) into(target).Import(from);
                else if (from.TryGetValue(itemName, out var value)) into(target)[itemName] = value;
            }
            void ImportNames(Dictionary<string, HashSet<string>> source, Func<ScopeContext, HashSet<string>> into)
            {
                var from = given != null ? into(given) : source.GetValueOrDefault(pkgName);
                if (from is null || from.Count == 0) return;
                if (all) into(target).UnionWith(from);
                else if (from.Contains(itemName)) into(target).Add(itemName);
            }

            Import(pkgParams, static scope => scope.Params);
            Import(pkgWideParams, static scope => scope.WideParams);
            ImportNames(pkgUnboundedParams, static scope => scope.UnboundedParams);
            Import(pkgStringParams, static scope => scope.StringParams);
            Import(pkgRealParams, static scope => scope.RealParams);
            Import(pkgParamPackedDims, static scope => scope.ParamPackedDims);
            Import(pkgConstArrays, static scope => scope.ConstArrays);
            Import(pkgStoredConstants, static scope => scope.StoredConstants);
            Import(pkgTypedefs, static scope => scope.Typedefs);
            Import(pkgDecls, static scope => scope.Decls);
            Import(pkgDeclTypes, static scope => scope.DeclTypes);
            Import(pkgArrayDims, static scope => scope.ArrayDims);
            Import(pkgEnums, static scope => scope.Enums);
            Import(pkgFuncDecls, static scope => scope.FuncDecls);
            Import(pkgFunctions, static scope => scope.Functions);
            Import(pkgPropDecls, static scope => scope.PropDecls);
            Import(pkgSeqDecls, static scope => scope.SeqDecls);
            Import(pkgLetDecls, static scope => scope.LetDecls);
            ImportNames(pkgCheckers, static scope => scope.Checkers);
        }

        private void Import(PackageImportDeclarationSyntax import, ScopeContext scope, SourceManager? sm = null)
        {
            foreach (var item in import.Items.Nodes)
            {
                if (sm != null && !packages.ContainsKey(item.Package.ValueText))
                    AddError($"VFE_PACKAGE_IMPORT {sm.GetFileName(item.Package.Location)}:{sm.GetLineNumber(item.Package.Location)} unknown package {item.Package.ValueText}");
                Import(item.Package.ValueText, item.Item.ValueText, scope);
            }
        }

        private void Import(string package, string item, ScopeContext scope) =>
            ImportPackageInto(package, item, scope.ImportScope(item is not ("" or "*")));

        private void EmitTypeParameter(ScopeContext scope, UhdmNode owner, TypeAssignmentSyntax decl,
            string pname, TypeInfo ti, bool isLocal, SourceManager sm)
        {
            scope.Typedefs[pname] = ti;
            var tp = db.Create(UhdmObjectType.TypeParameter);
            tp.Parent = owner;
            SetLoc(tp, decl, sm);
            tp.SetString("VpiName", pname);
            tp.SetString("VpiFullName", scope.HierPath + "." + pname);
            tp.SetBool("VpiLocalParam", isLocal);
            // A handle collection argument must retain its shape on the
            // type parameter as well as every instantiated property.
            if (ti.VarKind==UhdmObjectType.ClassVar && ti.AliasKind==UhdmVpi.VpiAssocArray &&
                ti.MapAlias?.Key is {VarKind:UhdmObjectType.StringVar} index)
                WriteMapType(tp,ti,"string",index.Typespec);
            else if (ti.VarKind==UhdmObjectType.ClassVar && ti.AliasKind==UhdmVpi.VpiQueueArray)
            {
                var sequence=db.Create(UhdmObjectType.ArrayTypespec);
                sequence.Parent=tp;
                sequence.SetInt("VpiArrayType",UhdmVpi.VpiQueueArray);
                sequence.SetRef("Elem_typespec",WrapRefTypespec(ti.Typespec,sequence));
                tp.SetRef("Typespec",WrapRefTypespec(sequence,tp));
            }
            else if (ti.Typespec is not null) tp.SetRef("Typespec", WrapRefTypespec(ti.Typespec, tp));
            owner.AddListRef("Parameters", tp);
        }

        private static bool InterfaceHasModport(ModuleDef idef, string mpName)
        {
            foreach (var mem in idef.Syntax.Members.Items)
            {
                if (mem is ModportDeclarationSyntax mpd)
                {
                    foreach (var item in mpd.Items.Nodes)
                        if (item.Name.ValueText == mpName) return true;
                }
            }
            return false;
        }

        private static Dictionary<string, TokenKind> ExtractModportDirs(ModuleDef idef, string? modportName)
        {
            var dirs = new Dictionary<string, TokenKind>(StringComparer.Ordinal);
            if (modportName is null) return dirs;
            foreach (var mem in idef.Syntax.Members.Items)
            {
                if (mem is ModportDeclarationSyntax mpd)
                {
                    foreach (var item in mpd.Items.Nodes)
                    {
                        if (item.Name.ValueText != modportName) continue;
                        foreach (var p in item.Ports.Ports.Nodes)
                        {
                            if (p is ModportSimplePortListSyntax spl)
                            {
                                var dir = spl.Direction.Kind;
                                foreach (var mp in spl.Ports.Nodes)
                                {
                                    if (mp is ModportNamedPortSyntax np) dirs[np.Name.ValueText] = dir;
                                    else if (mp is ModportExplicitPortSyntax ep) dirs[ep.Name.ValueText] = dir;
                                }
                            }
                        }
                    }
                }
            }
            return dirs;
        }

        private static HashSet<string> ExtractModportClockings(ModuleDef idef, string? modportName)
        {
            var cbs = new HashSet<string>(StringComparer.Ordinal);
            if (modportName is null) return cbs;
            foreach (var mem in idef.Syntax.Members.Items)
            {
                if (mem is ModportDeclarationSyntax mpd)
                {
                    foreach (var item in mpd.Items.Nodes)
                    {
                        if (item.Name.ValueText != modportName) continue;
                        foreach (var p in item.Ports.Ports.Nodes)
                            if (p is ModportClockingPortSyntax mcp && !mcp.Name.IsEmpty)
                                cbs.Add(mcp.Name.ValueText);
                    }
                }
            }
            return cbs;
        }

        private string? ExtractIfaceFromDataType(DataTypeSyntax? dt) =>
            dt is NamedTypeSyntax { Name: IdentifierNameSyntax id } && interfaces.ContainsKey(id.Identifier.ValueText)
                ? id.Identifier.ValueText : null;

        // Expand in declaration order with the rightmost dimension varying
        // fastest. The bound limits the entire instance fan-out, not each axis.
        private InterfaceShape? EvalUnpackedDimIndices(SyntaxList<VariableDimensionSyntax> dims, ScopeContext scope,
            UhdmNode owner, string name)
        {
            if (dims.Count==0) return null;
            const int maxInstances=4096;
            InterfaceShape? Invalid()
            {
                AddError($"VFE_INTERFACE_SHAPE {owner.File}:{owner.LineNo} {name} requires constant dimensions with 1..{maxInstances} total instances");
                return null;
            }
            var axes=new InterfaceAxis[dims.Count];
            string[] suffixes=[string.Empty];
            int axis=0;
            foreach (var dim in dims.Items)
            {
                SyntaxNode? inner=dim.Specifier is RangeDimensionSpecifierSyntax rds ? rds.Selector : dim.Specifier;
                long first,step;
                int length;
                if (inner is RangeSelectSyntax {Kind:SyntaxKind.SimpleRangeSelect} range &&
                    EvalConst(range.Left,scope) is long left && EvalConst(range.Right,scope) is long right)
                {
                    // Widen before subtraction to reject extreme bounds without overflow.
                    var distance=Int128.Abs((Int128)right-left);
                    if (distance>=maxInstances) return Invalid();
                    length=(int)distance+1;
                    step=left<=right ? 1 : -1;
                    first=left;
                }
                else if (inner is BitSelectSyntax bit && EvalConst(bit.Expr,scope) is long size &&
                    size is >=1 and <=maxInstances)
                {
                    first=0;
                    step=1;
                    length=(int)size;
                }
                else return Invalid();
                if (length>maxInstances/suffixes.Length) return Invalid();
                axes[axis++]=new(first,(int)step,length);
                var expanded=new string[suffixes.Length*length];
                int pos=0;
                foreach (var prefix in suffixes)
                    for (int k=0;k<length;k++) expanded[pos++]=$"{prefix}[{first+k*step}]";
                suffixes=expanded;
            }
            return new(axes,suffixes);
        }

        private ScopeContext EvalIfaceScopeParams(ModuleDef ifaceDef,
            IReadOnlyDictionary<string, (long Val, ConstBits? Bits)>? portParamOv = null,
            IReadOnlyDictionary<string, TypeInfo>? namedTypeOv = null,
            IReadOnlyList<long?>? orderedOv = null,
            IReadOnlyList<ConstBits?>? orderedBitsOv = null,
            IReadOnlyList<TypeInfo?>? orderedTypeOv = null,
            IReadOnlyDictionary<string, string>? namedStrOv = null,
            IReadOnlyList<string?>? orderedStrOv = null,
            IReadOnlyDictionary<string, double>? namedRealOv = null,
            IReadOnlyList<double?>? orderedRealOv = null,
            SourceManager? sm = null,
            UhdmNode? owner = null)
        {
            var ifaceScope = new ScopeContext { Parent = ModuleTypeParent(ifaceDef) };
            foreach (var import in ifaceDef.Syntax.Header.Imports.Items.Concat(ifaceDef.Syntax.Members.Items.OfType<PackageImportDeclarationSyntax>()))
                Import(import, ifaceScope);
            int paramPos = 0;
            void ProcessNode(SyntaxNode pnode, bool inHeader)
            {
                if (pnode is ParameterDeclarationSyntax pd)
                {
                    bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                    foreach (var decl in pd.Declarators.Nodes)
                    {
                        string k = decl.Name.ValueText;
                        bool overridden = false;
                        if (pd.Type.Kind == SyntaxKind.StringType) ifaceScope.DynamicTextParameters.Add(k);
                        if (!isLocal)
                        {
                            if (namedStrOv is not null && namedStrOv.TryGetValue(k, out var nsv))
                            {
                                ifaceScope.StringParams[k] = nsv;
                                overridden = true;
                            }
                            else if (namedRealOv is not null && namedRealOv.TryGetValue(k, out var nrv))
                            {
                                ifaceScope.RealParams[k] = nrv;
                                overridden = true;
                            }
                            else if (portParamOv is not null && portParamOv.TryGetValue(k, out var ov))
                            {
                                ifaceScope.Params[k] = ov.Val;
                                ifaceScope.WideParams[k] = ov.Bits ?? ConstBits.FromI64(ov.Val, 32, true);
                                // The members of a record parameter are separate values, such as cfg.WIDTH.
                                foreach (var (member, value) in portParamOv)
                                {
                                    if (!member.StartsWith(k, StringComparison.Ordinal) || member.Length <= k.Length || member[k.Length] != '.') continue;
                                    ifaceScope.Params[member] = value.Val;
                                    ifaceScope.WideParams[member] = value.Bits ?? ConstBits.FromI64(value.Val, 32, true);
                                }
                                overridden = true;
                            }
                            else if (orderedStrOv is not null && paramPos < orderedStrOv.Count && orderedStrOv[paramPos] is string osv)
                            {
                                ifaceScope.StringParams[k] = osv;
                                overridden = true;
                            }
                            else if (orderedRealOv is not null && paramPos < orderedRealOv.Count && orderedRealOv[paramPos] is double orv)
                            {
                                ifaceScope.RealParams[k] = orv;
                                overridden = true;
                            }
                            else if (orderedBitsOv is not null && paramPos < orderedBitsOv.Count && orderedBitsOv[paramPos] is ConstBits obv)
                            {
                                ifaceScope.Params[k] = obv.ToI64();
                                ifaceScope.WideParams[k] = obv;
                                overridden = true;
                            }
                            else if (orderedOv is not null && paramPos < orderedOv.Count && orderedOv[paramPos] is long olv)
                            {
                                ifaceScope.Params[k] = olv;
                                ifaceScope.WideParams[k] = ConstBits.FromI64(olv, 32, true);
                                overridden = true;
                            }
                            if (inHeader || ifaceDef.Syntax.Header.Parameters is null) paramPos++;
                        }
                        if (!overridden && decl.Initializer?.Expr is { } ie)
                        {
                            if (EvalConstString(ie, ifaceScope) is string sv)
                                ifaceScope.StringParams[k] = sv;
                            else if (EvalConstReal(ie, ifaceScope) is double rv)
                                ifaceScope.RealParams[k] = rv;
                            else if (EvalConstBits(ie, ifaceScope, null, 0) is ConstBits wb)
                            {
                                ifaceScope.Params[k] = wb.ToI64();
                                ifaceScope.WideParams[k] = wb;
                            }
                            else if (EvalConst(ie, ifaceScope) is long v)
                            {
                                ifaceScope.Params[k] = v;
                                ifaceScope.WideParams[k] = ConstBits.FromI64(v, 32, true);
                            }
                        }
                    }
                }
                else if (pnode is TypeParameterDeclarationSyntax tpd)
                {
                    bool isLocal = tpd.Keyword.Kind == TokenKind.LocalParamKeyword;
                    foreach (var decl in tpd.Declarators.Nodes)
                    {
                        string k = decl.Name.ValueText;
                        bool overridden = false;
                        if (!isLocal)
                        {
                            if (namedTypeOv is not null && namedTypeOv.TryGetValue(k, out var nti))
                            {
                                ifaceScope.Typedefs[k] = nti;
                                overridden = true;
                            }
                            else if (orderedTypeOv is not null && paramPos < orderedTypeOv.Count && orderedTypeOv[paramPos] is TypeInfo oti)
                            {
                                ifaceScope.Typedefs[k] = oti;
                                overridden = true;
                            }
                            if (inHeader || ifaceDef.Syntax.Header.Parameters is null) paramPos++;
                        }
                        if (!overridden && decl.Assignment?.Type is { } dt && sm is not null)
                        {
                            ifaceScope.Typedefs[k] = ResolveDataType(dt, ifaceScope, owner, sm);
                        }
                    }
                }
            }
            if (ifaceDef.Syntax.Header.Parameters is not null)
            {
                foreach (var pnode in ifaceDef.Syntax.Header.Parameters.Declarations.Nodes)
                    ProcessNode(pnode, inHeader: true);
            }
            foreach (var mem in ifaceDef.Syntax.Members.Items)
                if (mem is ParameterDeclarationStatementSyntax { Parameter: not null } pds) ProcessNode(pds.Parameter, inHeader: false);
            return ifaceScope;
        }

        private IfacePortInfo ElaborateInterfaceAnsiPort(
            string ifaceName,
            ModuleDef ifaceDef,
            string? modportName,
            string pname,
            SyntaxList<VariableDimensionSyntax> portDims,
            SyntaxNode locSyn,
            ScopeContext scope,
            UhdmNode modNode,
            ref long portIdx,
            SourceManager sm,
            IReadOnlyDictionary<string, (long Val, ConstBits? Bits)>? portParamOv = null,
            HashSet<string>? ancestors = null)
        {
            var ifaceScope = EvalIfaceScopeParams(ifaceDef, portParamOv);
            ifaceScope.ScopeNode = modNode;
            foreach (var (k, v) in ifaceScope.Params) scope.Params[$"{pname}.{k}"] = v;
            foreach (var (k, wb) in ifaceScope.WideParams) scope.WideParams[$"{pname}.{k}"] = wb;

            scope.IfaceBindings.TryAdd(pname,new InterfaceBinding(ifaceName,new Dictionary<string,UhdmNode>()));
            if (portParamOv!=null) scope.IfaceInstParams[pname]=new(portParamOv,StringComparer.Ordinal);
            var mpDirs = ExtractModportDirs(ifaceDef, modportName);
            var mpClockings = ExtractModportClockings(ifaceDef, modportName);
            // An explicit member has a name in the view and a separate path
            // in the interface. Never reinterpret an expression as a wire.
            var aliases=new Dictionary<string,string[]>(StringComparer.Ordinal);
            var slices=new Dictionary<string,(long Left,long Right)>(StringComparer.Ordinal);
            if (modportName!=null)
                foreach (var port in ifaceDef.Syntax.Members.Items.OfType<ModportDeclarationSyntax>()
                    .SelectMany(x=>x.Items.Nodes).Where(x=>x.Name.ValueText==modportName)
                    .SelectMany(x=>x.Ports.Ports.Nodes).OfType<ModportSimplePortListSyntax>()
                    .SelectMany(x=>x.Ports.Nodes).OfType<ModportExplicitPortSyntax>())
                {
                    var path=new List<string>();
                    var signal=StripParens(port.Expr!);
                    ElementSelectSyntax? select=null;
                    if (signal is ElementSelectExpressionSyntax element) (signal,select)=(element.Left,element.Select);
                    else if (signal is IdentifierSelectNameSyntax {Selectors.Count:1} selected)
                        (signal,select)=(new IdentifierNameSyntax(selected.Identifier),selected.Selectors[0]);
                    if (select!=null)
                    {
                        if (ConstantRange(select,ifaceScope) is { } range) slices[port.Name.ValueText]=range;
                        else signal=null;
                    }
                    if (!CollectInstancePath(signal,ifaceScope,path) || path.Count==0 || !aliases.TryAdd(port.Name.ValueText,path.ToArray()))
                        AddError($"VFE_MODPORT_ALIAS {modNode.File}:{modNode.LineNo} expected a unique signal path for {port.Name.ValueText}");
                }
            bool filterByMp = modportName is not null && (mpDirs.Count > 0 || mpClockings.Count > 0);
            if (filterByMp)
            {
                var mpMembers = new HashSet<string>(mpDirs.Keys, StringComparer.Ordinal);
                mpMembers.UnionWith(mpClockings);
                scope.IfacePortMpMembers[pname] = mpMembers;
            }
            var indices = EvalUnpackedDimIndices(portDims, scope, modNode, pname);
            var actual=scope.IfaceBindings[pname];
            if (indices is not null)
            {
                scope.IfaceArrays[pname] = (ifaceName, indices);
                if (actual.Elements is { } elements && elements.Count==indices.Suffixes.Length)
                    for (int i=0;i<elements.Count;i++)
                        scope.IfaceBindings[pname+indices.Suffixes[i]]=actual with { Instance=elements[i], Elements=null };
            }

            // Data port widths and aliases must use the same specialization.
            // All elements in a single interface declaration share parameters.
            var specialization=actual.Instance ?? actual.Elements?.FirstOrDefault();
            if (specialization!=null)
                foreach (var (key,type) in specialization.Typedefs) ifaceScope.Typedefs[key]=type;

            var expanded = new List<(int? Position, string[] MemberPath, UhdmNode Port)>();
            var prefixes = new List<(int? Position, string Prefix)>();
            if (indices is not null)
                for (int i=0;i<indices.Suffixes.Length;i++)
                    prefixes.Add((i,pname+indices.Suffixes[i]));
            else
                prefixes.Add((null, pname));

            var members=new List<MemberSyntax>();
            FlattenGenRegions(ifaceDef.Syntax.Members.Items,members);

            // Interface header nets and body signals share the same view.
            // Direction here is relative to the modport, not the declaration
            // that connects the interface instance to its enclosing module.
            void Expose(DeclaratorSyntax decl,TypeInfo ti,bool net,int? index,string prefix,ref long ordinal,int netType=UhdmVpi.VpiWire)
            {
                string name=decl.Name.ValueText;
                if (filterByMp && (!mpDirs.ContainsKey(name) || aliases.ContainsKey(name))) return;
                var direction=mpDirs.GetValueOrDefault(name,TokenKind.InOutKeyword);
                string flatName=$"{prefix}.{name}";
                var sig=EmitSignalDecl(scope,modNode,flatName,ti,net,decl,true,ifaceDef.Sm,netType:netType,dimScope:ifaceScope);
                var port=CreatePort(modNode,flatName,TokenToVpiDir(direction),sig,ti,ordinal++,locSyn,sm);
                if (direction==TokenKind.InputKeyword) modportInputs.Add(sig);
                expanded.Add((index,[name],port));
            }

            foreach (var (optIdx, pfx) in prefixes)
            {
                foreach (var (visible,path) in aliases)
                {
                    // Use the actual specialization for parameter widths and
                    // descend through interface instances only.
                    var owner=specialization;
                    for (int j=0;j<path.Length-1 && owner!=null;j++)
                        owner=owner.IfaceBindings.GetValueOrDefault(path[j])?.Instance;
                    if (owner==null || !owner.DeclTypes.TryGetValue(path[^1],out var ti) ||
                        !owner.Decls.TryGetValue(path[^1],out var raw) || raw.ObjectType==UhdmObjectType.ArrayVar ||
                        ti.AliasKind!=null || ti.VarKind==UhdmObjectType.ClassVar)
                    {
                        AddError($"VFE_MODPORT_ALIAS {modNode.File}:{modNode.LineNo} unresolved scalar storage for {visible}");
                        continue;
                    }
                    if (slices.TryGetValue(visible,out var slice))
                    {
                        long left=ti.HasExplicitRange ? ti.Left : ti.Width-1,right=ti.HasExplicitRange ? ti.Right : 0;
                        if (ti.PackedDims is {Length:>1} || slice.Left!=slice.Right && slice.Left<slice.Right!=left<right ||
                            Math.Min(slice.Left,slice.Right)<Math.Min(left,right) || Math.Max(slice.Left,slice.Right)>Math.Max(left,right))
                        {
                            AddError($"VFE_MODPORT_ALIAS {modNode.File}:{modNode.LineNo} unsupported or out-of-range select for {visible}");
                            continue;
                        }
                        ti=SliceType(Math.Abs(slice.Left-slice.Right)+1,ti.IsTwoState,modNode);
                    }
                    var dir=mpDirs[visible];
                    string flatName=pfx+"."+visible;
                    var sig=EmitSignalDecl(scope,modNode,flatName,ti,false,null,true,ifaceDef.Sm);
                    var port=CreatePort(modNode,flatName,TokenToVpiDir(dir),sig,ti,portIdx++,locSyn,sm);
                    if (dir==TokenKind.InputKeyword) modportInputs.Add(sig);
                    aliasViewNames[port]=visible;
                    if (slices.ContainsKey(visible)) aliasSlices[port]=slice;
                    expanded.Add((optIdx,path,port));
                }
                if (specialization!=null && ifaceDef.Syntax.Header.Ports is AnsiPortListSyntax header)
                    foreach (var item in header.Ports.Nodes)
                        if (item is ImplicitAnsiPortSyntax input &&
                            specialization.DeclTypes.TryGetValue(input.Declarator.Name.ValueText,out var portType))
                            Expose(input.Declarator,portType,input.Header is NetPortHeaderSyntax,optIdx,pfx,ref portIdx,
                                input.Header is NetPortHeaderSyntax ihNph ? NetTypeFromToken(ihNph.NetType.Kind) : UhdmVpi.VpiWire);
                foreach (var mem in members)
                {
                    if (mem is DataDeclarationSyntax dd)
                    {
                        var ti=ResolveDataType(dd.Type,ifaceScope,modNode,ifaceDef.Sm);
                        foreach (var decl in dd.Declarators.Nodes) Expose(decl,ti,false,optIdx,pfx,ref portIdx);
                    }
                    else if (mem is NetDeclarationSyntax nd)
                    {
                        var ti=ResolveDataType(nd.Type,ifaceScope,modNode,ifaceDef.Sm);
                        int netType=NetTypeFromToken(nd.NetType.Kind);
                        foreach (var decl in nd.Declarators.Nodes) Expose(decl,ti,true,optIdx,pfx,ref portIdx,netType);
                    }
                    else if (modportName==null && mem is HierarchyInstantiationSyntax hi &&
                        interfaces.TryGetValue(hi.Type.ValueText,out var childDef))
                    {
                        // The outer ordinal selects a cell. Keep each nested name
                        // as a separate path component when wiring that cell.
                        ancestors ??= new(StringComparer.Ordinal);
                        if (ancestors.Count>=options.MaxDepth || !ancestors.Add(ifaceName))
                        {
                            AddError($"VFE_INTERFACE_SHAPE {modNode.File}:{modNode.LineNo} recursive interface expansion for {pfx}");
                            continue;
                        }
                        var parameters=ResolveHiParamMap(hi,childDef,ifaceScope);
                        foreach (var child in hi.Instances.Nodes)
                        {
                            if (child.Decl is not { } instance || instance.Dimensions.Count!=0)
                            {
                                AddError($"VFE_INTERFACE_SHAPE {modNode.File}:{modNode.LineNo} expected a scalar nested interface under {pfx}");
                                continue;
                            }
                            string name=instance.Name.ValueText;
                            var nested=ElaborateInterfaceAnsiPort(hi.Type.ValueText,childDef,null,pfx+"."+name,
                                instance.Dimensions,locSyn,scope,modNode,ref portIdx,sm,parameters,ancestors);
                            foreach (var (_,member,port) in nested.Expanded)
                                expanded.Add((optIdx,[name,..member],port));
                        }
                        ancestors.Remove(ifaceName);
                    }
                }
            }
            if (modportName is not null && (mpClockings.Count > 0 || expanded.Count == 0))
            {
                foreach (var (optIdx, pfx) in prefixes)
                {
                    var scopePort = db.Create(UhdmObjectType.Port);
                    scopePort.Parent = modNode;
                    SetLoc(scopePort, locSyn, sm);
                    scopePort.SetString("VpiName", pfx);
                    scopePort.SetInt("VpiDirection", UhdmVpi.VpiRef);
                    var refLow = db.Create(UhdmObjectType.RefObj);
                    refLow.Parent = scopePort;
                    refLow.SetString("VpiName", pfx);
                    scopePort.SetRef("Low_conn", refLow);
                    modNode.AddListRef("Ports", scopePort);
                    portIdx++;
                    expanded.Add((optIdx, [], scopePort));
                }
            }
            return new IfacePortInfo(ifaceName, indices, expanded);
        }

        // Check declaration identity after lowering so a local with the same
        // spelling as an interface member remains writable.
        private readonly Dictionary<UhdmNode,(long Left,long Right)> aliasSlices=new(ReferenceEqualityComparer.Instance);

        // Like CollectDottedParts, but a constant index may pick an instance
        // of an array on the way, as in ch[0].wr.
        private bool CollectInstancePath(ExpressionSyntax? expr,ScopeContext scope,List<string> path)
        {
            while (expr is ParenthesizedExpressionSyntax nested) expr=nested.Expression;
            bool Select(ElementSelectSyntax select)
            {
                if (path.Count==0 || select.Selector is not BitSelectSyntax || ConstantRange(select,scope) is not { } index) return false;
                path[^1]+=$"[{index.Left}]";
                return true;
            }
            switch (expr)
            {
                case ElementSelectExpressionSyntax element:
                    return CollectInstancePath(element.Left,scope,path) && Select(element.Select);
                case IdentifierSelectNameSyntax name:
                    path.Add(name.Identifier.ValueText);
                    return name.Selectors.Items.All(Select);
                case MemberAccessExpressionSyntax member:
                    if (!CollectInstancePath(member.Left,scope,path)) return false;
                    path.Add(member.Name.ValueText);
                    return true;
                case ScopedNameSyntax scoped when scoped.Separator.Kind==TokenKind.Dot:
                    return CollectInstancePath(scoped.Left,scope,path) && CollectInstancePath(scoped.Right,scope,path);
                default:
                    return CollectDottedParts(expr,path);
            }
        }

        private (long Left,long Right)? ConstantRange(ElementSelectSyntax select,ScopeContext scope)
        {
            if (select.Selector is BitSelectSyntax bit && EvalConst(bit.Expr,scope) is long index) return (index,index);
            if (select.Selector is not RangeSelectSyntax range || EvalConst(range.Left,scope) is not long left ||
                EvalConst(range.Right,scope) is not long right) return null;
            if (range.Kind==SyntaxKind.SimpleRangeSelect) return (left,right);
            if (right<=0) return null;
            return range.Kind==SyntaxKind.AscendingRangeSelect ? (left+right-1,left) : (left,left-right+1);
        }

        private TypeInfo SliceType(long width,bool twoState,UhdmNode owner)
        {
            var type=db.Create(twoState ? UhdmObjectType.BitTypespec : UhdmObjectType.LogicTypespec);
            type.Parent=owner;
            type.AddListRef("Ranges",MakeRange(width-1,0,type));
            return new TypeInfo {Typespec=type,Width=width,Left=width-1,Right=0,HasExplicitRange=true,IsTwoState=twoState,
                VarKind=twoState ? UhdmObjectType.BitVar : UhdmObjectType.LogicVar};
        }

        private readonly Dictionary<UhdmNode,string> aliasViewNames=new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<UhdmNode> modportInputs=new(ReferenceEqualityComparer.Instance);
        private void CheckModportWrite(UhdmNode lhs)
        {
            if (lhs.GetFieldRef("Actual_group") is { } signal && modportInputs.Contains(signal))
                AddError($"VFE_MODPORT_INPUT_WRITE {lhs.File}:{lhs.LineNo} cannot drive {signal.Name}");
        }

        // An element of an array that can be resized, and for a continuous assignment a member of an
        // object, may be gone when the value arrives (6.21). The whole array may be assigned.
        private void CheckLifetime(UhdmNode target,bool continuous)
        {
            if (target.ObjectType==UhdmObjectType.HierPath && target.GetFieldList("Path_elems") is { Count: >0 } path) target=path[^1];
            if (target.GetFieldRef("Actual_group") is not { } storage) return;
            bool element=storage.ObjectType==UhdmObjectType.ArrayVar &&
                target.ObjectType is UhdmObjectType.BitSelect or UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect &&
                storage.GetFieldInt("VpiArrayType") is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray or UhdmVpi.VpiAssocArray;
            if (element || continuous && storage.Parent?.ObjectType==UhdmObjectType.ClassDefn && storage.GetFieldBool("VpiAutomatic"))
                AddError($"VFE_AUTOMATIC_WRITE {target.File}:{target.LineNo} {storage.Name} cannot be written by a {(continuous ? "continuous" : "nonblocking")} assignment");
        }

        // A range selects an array view, even when the requested width
        // is one. A fully subscripted element still uses its own binding.
        private static IdentifierSelectNameSyntax? InterfaceView(ExpressionSyntax? expr,ScopeContext scope)
        {
            while (expr is ParenthesizedExpressionSyntax group) expr=group.Expression;
            if (expr is not IdentifierSelectNameSyntax selected ||
                scope.LookupIfaceArray(selected.Identifier.ValueText) is not { } array) return null;
            if (selected.Selectors.Count<array.Shape.Axes.Length) return selected;
            foreach (var part in selected.Selectors.Items)
                if (part.Selector is RangeSelectSyntax) return selected;
            return null;
        }

        // Suffixes are stored in row-major declaration order. Fixed prefix
        // subscripts followed by at most one interval name a contiguous view.
        // Evaluate subscripts in the caller (including generate variables).
        private InterfaceShape? SelectInterfaceView(IdentifierSelectNameSyntax view,
            InterfaceShape actual,ScopeContext scope)
        {
            int offset=0,extent=actual.Suffixes.Length,axisIndex=0;
            foreach (var selector in view.Selectors.Items)
            {
                if (axisIndex>=actual.Axes.Length) return null;
                var axis=actual.Axes[axisIndex++];
                extent/=axis.Length;
                if (selector.Selector is BitSelectSyntax single)
                {
                    if (EvalConst(single.Expr,scope) is not long index || !axis.TryPosition(index,out int row))
                        return null;
                    offset+=row*extent;
                    continue;
                }
                if (axisIndex!=view.Selectors.Count || selector.Selector is not RangeSelectSyntax range ||
                    EvalConst(range.Left,scope) is not long left || EvalConst(range.Right,scope) is not long right)
                    return null;

                // The sign of +: or -: chooses the anchor, never the
                // enumeration direction. Widen before computing the other end.
                Int128 first=left,last=right;
                if (range.Kind!=SyntaxKind.SimpleRangeSelect)
                {
                    if (right<=0 || right>axis.Length) return null;
                    Int128 low=range.Kind==SyntaxKind.AscendingRangeSelect ? left : (Int128)left-right+1;
                    Int128 high=low+right-1;
                    first=axis.Step>0 ? low : high;
                    last=axis.Step>0 ? high : low;
                }
                if (!axis.TryPosition(first,out int start) || !axis.TryPosition(last,out int end))
                    return null;
                if (end<start)
                {
                    if (range.Kind!=SyntaxKind.SimpleRangeSelect) return null;
                    int revLen=start-end+1;
                    var reversed=new string[revLen*extent];
                    for (int k=0; k<revLen; k++)
                        Array.Copy(actual.Suffixes, offset+(start-k)*extent, reversed, k*extent, extent);
                    var revRemaining=actual.Axes[(axisIndex-1)..];
                    revRemaining[0]=new((long)first, -axis.Step, revLen);
                    return new(revRemaining, reversed);
                }
                int length=end-start+1;
                offset+=start*extent;
                extent*=length;
                var remaining=actual.Axes[(axisIndex-1)..];
                remaining[0]=new((long)first,axis.Step,length);
                return new(remaining,actual.Suffixes[offset..(offset+extent)]);
            }
            return new(actual.Axes[axisIndex..],actual.Suffixes[offset..(offset+extent)]);
        }

        private static bool HasArrayPort(ModuleDef def,string port) =>
            def.Syntax.Header.Ports is AnsiPortListSyntax header && header.Ports.Nodes.OfType<ImplicitAnsiPortSyntax>()
                .Any(x=>x.Declarator.Name.ValueText==port && x.Declarator.Dimensions.Count!=0);

        // IEEE 1800-2023 23.3.3.5. An array of instances takes one element each from an
        // interface array of the same size. A single interface connects to all of them.
        private string? InterfaceLane(ExpressionSyntax? actual,string port,IdentifierSelectNameSyntax? view,
            ScopeContext scope,int position,int count)
        {
            string? name=actual==null ? port : view!=null ? view.Identifier.ValueText : (StripParens(actual) as IdentifierNameSyntax)?.Identifier.ValueText;
            if (name==null || scope.LookupIfaceArray(name) is not { } array) return null;
            var shape=view==null ? array.Shape : SelectInterfaceView(view,array.Shape,scope);
            if (shape?.Suffixes.Length==count) return name+shape.Suffixes[position];
            if (position==0)
                AddError($"VFE_INTERFACE_SHAPE {scope.ScopeNode?.File}:{scope.ScopeNode?.LineNo} {port} needs {count} elements of {name}");
            return null;
        }

        // Rebuild the source form of an elaborated path such as "bus[1]", "data".
        private static ExpressionSyntax PathExpression(IReadOnlyList<string> path,SourceLocation location)
        {
            ExpressionSyntax? result=null;
            foreach (string part in path)
            {
                int bracket=part.EndsWith(']') ? part.IndexOf('[') : -1;
                string name=bracket<0 ? part : part[..bracket];
                result=result==null ? new IdentifierNameSyntax(MakeToken(TokenKind.Identifier,name,location)) : SelectMember(result,name,location);
                if (bracket<0) continue;
                var selectors=part[(bracket+1)..^1].Split("][").Select(x=>new ElementSelectSyntax(
                    MakeToken(TokenKind.OpenBracket,"[",location),
                    new BitSelectSyntax(MakeInteger(long.Parse(x,System.Globalization.CultureInfo.InvariantCulture),location)),
                    MakeToken(TokenKind.CloseBracket,"]",location))).ToArray();
                if (result is IdentifierNameSyntax root)
                    result=new IdentifierSelectNameSyntax(root.Identifier,new SyntaxList<ElementSelectSyntax>(selectors));
                else foreach (var selector in selectors) result=new ElementSelectExpressionSyntax(result,selector);
            }
            return result!;
        }

        private void WireInterfacePortConn(
            IfacePortInfo ifinfo,
            PropertyExprSyntax? actualPropExpr,
            string fallbackName,
            ScopeContext scope,
            SourceManager sm,
            int instance,
            int instances)
        {
            var baseParts = new List<string>();
            ExpressionSyntax? innerExpr = actualPropExpr is not null ? UnwrapPropExpr(actualPropExpr) : null;
            var view=InterfaceView(innerExpr,scope);
            if (instances>0 && ifinfo.Shape==null &&
                InterfaceLane(innerExpr,fallbackName,view,scope,instance,instances) is { } lane)
            {
                baseParts.Add(lane);
                view=null;
            }
            else if (view!=null) baseParts.Add(view.Identifier.ValueText);
            else if (innerExpr is not null)
            {
                if (!CollectDottedPartsEval(innerExpr, scope, baseParts) || baseParts.Count == 0)
                {
                    baseParts.Clear();
                    string s = new SyntaxPrinter().Print(innerExpr).ToString().Trim();
                    if (s.Length > 0)
                        foreach (var part in s.Split('.')) baseParts.Add(part.Trim());
                }
            }
            else if (fallbackName.Length > 0)
            {
                baseParts.Add(fallbackName);
            }
            if (baseParts.Count == 0) return;

            // Strip trailing modport qualifier (e.g. `u_tl.dev` -> `u_tl`) when it matches a modport on the interface
            if (baseParts.Count >= 2 && interfaces.TryGetValue(ifinfo.IfaceName, out var idef))
            {
                if (InterfaceHasModport(idef, baseParts[^1]))
                    baseParts.RemoveAt(baseParts.Count - 1);
            }
            InterfaceShape? actualShape=baseParts.Count==1 ? scope.LookupIfaceArray(baseParts[0])?.Shape : null;
            if (view!=null)
            {
                actualShape=SelectInterfaceView(view,actualShape!,scope);
                if (actualShape==null || ifinfo.Shape==null || !ifinfo.Shape.Matches(actualShape))
                {
                    var location=view.Identifier.Location;
                    AddError($"VFE_INTERFACE_SHAPE {sm.GetFileName(location)}:{sm.GetLineNumber(location)} invalid or incompatible interface slice for {baseParts[0]}");
                    return;
                }
            }
            else if (ifinfo.Shape is { } formal &&
                (actualShape==null || !formal.Matches(actualShape)))
            {
                var port=ifinfo.Expanded.FirstOrDefault().Port;
                AddError($"VFE_INTERFACE_SHAPE {port?.File}:{port?.LineNo} incompatible dimensions for {baseParts[0]}");
                return;
            }
            HashSet<string>? allowedMpMembers = null;
            if (baseParts.Count == 1)
            {
                int br = baseParts[0].IndexOf('[');
                string baseRoot = br >= 0 ? baseParts[0][..br] : baseParts[0];
                allowedMpMembers = scope.LookupIfacePortMpMembers(baseRoot);
            }

            foreach (var (optFidx, memberPath, pid) in ifinfo.Expanded)
            {
                if (memberPath.Length == 0)
                {
                    var scopeParts = new List<string>(baseParts);
                    if (optFidx is int sPos && actualShape != null)
                        scopeParts[^1] += actualShape.Suffixes[sPos];
                    if (scopeParts.Count == 1)
                    {
                        pid.SetRef("High_conn", MakeRefObj(scopeParts[0], scope.LookupDecl(scopeParts[0]), pid));
                    }
                    else
                    {
                        var hpScope = db.Create(UhdmObjectType.HierPath);
                        hpScope.Parent = pid;
                        if (innerExpr is not null) SetLoc(hpScope, innerExpr, sm);
                        hpScope.SetString("VpiFullName", string.Join('.', scopeParts));
                        for (int i = 0; i < scopeParts.Count; i++)
                            hpScope.AddListRef("Path_elems", MakeRefObj(scopeParts[i], i == 0 ? scope.LookupDecl(scopeParts[0]) : null, hpScope));
                        pid.SetRef("High_conn", hpScope);
                    }
                    continue;
                }
                // A restricted parent already exposes the alias, whereas an
                // actual interface instance exposes the physical path.
                var target=memberPath;
                if (allowedMpMembers!=null)
                {
                    if (aliasViewNames.TryGetValue(pid,out var forwarded) && allowedMpMembers.Contains(forwarded))
                        target=[forwarded];
                    else if (!allowedMpMembers.Contains(memberPath[0])) continue;
                }
                var fullParts = new List<string>(baseParts.Count + 1);
                fullParts.AddRange(baseParts);
                if (optFidx is int position && actualShape!=null)
                    fullParts[^1]+=actualShape.Suffixes[position];
                // Escaped identifiers can contain dots. Keep the original components.
                fullParts.AddRange(target);
                if (aliasSlices.TryGetValue(pid,out var slice) && ReferenceEquals(target,memberPath))
                {
                    var location=innerExpr?.FirstToken()?.Location ?? default;
                    var storage=PathExpression(fullParts.GetRange(0,fullParts.Count-1),location);
                    pid.SetRef("High_conn",LowerExpr(SelectMember(storage,fullParts[^1],location,slice),scope,pid,sm));
                    continue;
                }
                var hp = db.Create(UhdmObjectType.HierPath);
                hp.Parent = pid;
                if (innerExpr is not null) SetLoc(hp, innerExpr, sm);
                hp.SetString("VpiFullName", string.Join('.', fullParts));
                for (int i = 0; i < fullParts.Count; i++)
                {
                    var decl = i == 0 ? scope.LookupDecl(fullParts[i]) : null;
                    hp.AddListRef("Path_elems", MakeRefObj(fullParts[i], decl, hp));
                }
                pid.SetRef("High_conn", hp);
            }
        }
    }
}
