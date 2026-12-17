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
            if (dt is TypeReferenceSyntax reference)
            {
                if (reference.Expr is IdentifierNameSyntax id)
                {
                    string name=id.Identifier.ValueText;
                    if (scope.LookupDecl(name)?.ObjectType!=UhdmObjectType.ArrayVar &&
                        (scope.LookupDeclType(name) ?? scope.LookupTypedef(name)) is {AliasKind:null,Typespec:not null} resolved)
                        return resolved;
                }
                else if (reference.Expr is DataTypeSyntax type)
                    return ResolveDataType(type,scope,owner,sm);
                var at=reference.TypeKeyword.Location;
                AddError($"VFE_UNSUPPORTED_TYPE_REFERENCE {sm.GetFileName(at)}:{sm.GetLineNumber(at)} expected a declared scalar or data type");
                return info;
            }

            // The two-state runtime stores binary64 by its bit pattern. A
            // shortreal requires its own binary32 conversions and storage.
            if (dt.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType)
            {
                var ts=db.Create(UhdmObjectType.RealTypespec);
                ts.Parent=owner;
                SetLoc(ts,dt,sm);
                if (dt.Kind==SyntaxKind.ShortRealType)
                    AddError($"VFE_UNSUPPORTED_SHORTREAL {ts.File}:{ts.LineNo} expected binary32 storage");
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
                    ApplyPackedDims(imp.Dimensions.Items, scope, ts, ref info);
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
                    ApplyPackedDims(it.Dimensions.Items, scope, ts, ref info);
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
                    var ts = db.Create(isUnion ? UhdmObjectType.UnionTypespec : UhdmObjectType.StructTypespec);
                    ts.Parent = owner;
                    SetLoc(ts, dt, sm);
                    ts.SetBool("VpiPacked", !su.Packed.IsEmpty);
                    if (isUnion && su.TaggedOrSoft.Kind == TokenKind.TaggedKeyword) ts.SetBool("VpiTagged", true);
                    bool plain=!isUnion && su.TaggedOrSoft.IsEmpty;
                    bool strings=plain && su.Packed.IsEmpty;
                    HashSet<string>? names=null;
                    bool fixedLayout=su.TaggedOrSoft.IsEmpty && (!isUnion || !su.Packed.IsEmpty);
                    long totalWidth = 0;
                    bool anyFour = false;
                    foreach (var mem in su.Members.Items)
                    {
                        var mti = ResolveDataType(mem.Type, scope, ts, sm);
                        if (!mti.IsTwoState) anyFour = true;
                        foreach (var decl in mem.Declarators.Nodes)
                        {
                            var tm = db.Create(UhdmObjectType.TypespecMember);
                            tm.Parent = ts;
                            SetLoc(tm, decl, sm);
                            tm.SetString("VpiName", decl.Name.ValueText);
                            // A field's packed dimensions are independent of
                            // the flattened bit offsets in its enclosing record.
                            if (!su.Packed.IsEmpty && decl.Dimensions.Count==0 && mti.HasExplicitRange)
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
                                tm.SetRef("Typespec", WrapRefTypespec(mti.Typespec, tm));
                            ts.AddListRef("Members", tm);
                            totalWidth = isUnion ? Math.Max(totalWidth, mti.Width) : totalWidth + mti.Width;
                        }
                    }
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
                    void AddEnumConst(string ename, DeclaratorSyntax decl)
                    {
                        var ec = db.Create(UhdmObjectType.EnumConst);
                        ec.Parent = ts;
                        SetLoc(ec, decl, sm);
                        ec.SetString("VpiName", ename);
                        ec.SetInt("VpiSize", baseTi.Width);
                        var value=wide ? wideNext : ConstBits.FromI64(nextVal,(uint)Math.Max(1L,baseTi.Width),baseTi.IsSigned);
                        string digits=wide ? value.ToHexString() : nextVal.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        ec.SetString("VpiValue", (wide ? "HEX:" : "UINT:")+digits);
                        ec.SetString("VpiDecompile", wide ? FormattableString.Invariant($"{baseTi.Width}'h{digits}") : digits);
                        ts.AddListRef("Enum_consts", ec);
                        scope.Enums[ename] = new EnumConstInfo(ename, wide ? value.ToI64() : nextVal, value, ec,
                            baseTi.PackedDims==null && (!baseTi.HasExplicitRange || baseTi.Right==0 && baseTi.Left==baseTi.Width-1));
                        scope.WideParams[ename] = value;
                        if (wide) wideNext=ConstBits.Add(value,ConstBits.FromI64(1,value.Width,value.IsSigned));
                        else nextVal++;
                    }
                    foreach (var decl in en.Members.Nodes)
                    {
                        // An explicit but unresolved label must never become the
                        // next implicit ordinal. It would also change every later key.
                        if (decl.Initializer?.Expr is { } ie)
                        {
                            // Preserve self-determined concatenation widths and
                            // expand unbased fills to the enum base width.
                            if (wide)
                            {
                                if (EvalConstBits(ie,scope,null,0) is ConstBits raw)
                                    wideNext=CoerceParamBits(ie,raw,((uint)baseTi.Width,baseTi.IsSigned));
                                else AddError($"VFE_UNRESOLVED_ENUM_VALUE {ts.File}:{sm.GetLineNumber(decl.Name.Location)} {decl.Name.ValueText}");
                            }
                            else if (baseTi.Width is >0 and <=64 &&
                                EvalConstBits(ie,scope,null,0) is ConstBits bits && bits.Width is >0 and <=64)
                                nextVal=CoerceParamBits(ie,bits,((uint)baseTi.Width,baseTi.IsSigned)).ToI64();
                            else if (EvalConst(ie,scope) is long ev) nextVal=ev;
                            else AddError($"VFE_UNRESOLVED_ENUM_VALUE {ts.File}:{sm.GetLineNumber(decl.Name.Location)} {decl.Name.ValueText}");
                        }
                        string baseName = decl.Name.ValueText;
                        if (decl.Dimensions.Items.Length > 0 && EvalDimRange(decl.Dimensions.Items[0], scope) is (long sIdx, long eIdx))
                        {
                            long step = sIdx <= eIdx ? 1 : -1;
                            int count = 0;
                            for (long idx = sIdx; count < 1024; idx += step, count++)
                            {
                                AddEnumConst(baseName + idx.ToString(System.Globalization.CultureInfo.InvariantCulture), decl);
                                if (idx == eIdx) break;
                            }
                            continue;
                        }
                        AddEnumConst(baseName, decl);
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
                    if (nt.Name is IdentifierNameSyntax builtin && builtin.Identifier.ValueText=="process" &&
                        scope.LookupTypedef("process")==null) return ProcessType();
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
                        var pkgTmp = new ScopeContext();
                        ImportPackageInto(pkgId.Identifier.ValueText, "*", pkgTmp);
                        btdSel = pkgTmp.LookupTypedef(scIsn.Identifier.ValueText);
                    }
                    if (selName is not null && btdSel is TypeInfo btd)
                    {
                        long baseW = Math.Max(1, btd.Width);
                        var allDims = new List<(long Left, long Right)>();
                        foreach (var sel in selName.Selectors.Items)
                        {
                            if (sel.Selector is RangeSelectSyntax rs)
                            {
                                long l = EvalConst(rs.Left, scope) ?? 0;
                                long r = EvalConst(rs.Right, scope) ?? 0;
                                allDims.Add((l, r));
                            }
                            else if (sel.Selector is BitSelectSyntax bs)
                            {
                                long sz = EvalConst(bs.Expr, scope) ?? 1;
                                allDims.Add((0, Math.Max(0, sz - 1)));
                            }
                        }
                        if (btd.PackedDims is { Length: > 0 })
                            allDims.AddRange(btd.PackedDims);
                        else if (btd.HasExplicitRange)
                            allDims.Add((btd.Left, btd.Right));
                        else if (baseW > 1)
                            allDims.Add((baseW - 1, 0));
                        long tw = 1;
                        foreach (var (l, r) in allDims) tw *= Math.Abs(l - r) + 1;
                        var pts = db.Create(UhdmObjectType.LogicTypespec);
                        pts.Parent = owner;
                        foreach (var (left, right) in allDims)
                            pts.AddListRef("Ranges", MakeRange(left, right, pts));
                        info.Typespec = pts;
                        info.Width = tw;
                        info.IsSigned = btd.IsSigned;
                        info.IsTwoState = btd.IsTwoState;
                        info.ElemStructTs = UnwrapToStructTypespec(btd.Typespec) ?? btd.ElemStructTs;
                        info.PackedDims = [.. allDims];
                        if (info.ElemStructTs is not null) elemStructTsByTs[pts] = info.ElemStructTs;
                        if (info.PackedDims.Length >= 2) packedDimsByTs[pts] = info.PackedDims;
                        return info;
                    }
                    string tname = ExtractNameText(nt.Name);
                    if (scope.LookupTypedef(tname) is TypeInfo td) return td;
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
                        var tmp = new ScopeContext();
                        ImportPackageInto(pkg.Identifier.ValueText, "*", tmp);
                        if (tmp.LookupTypedef(sym.Identifier.ValueText) is TypeInfo td2) return td2;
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
                    ts.SetString("VpiName", vit.Name.ValueText);
                    info.Typespec = ts;
                    info.Width = 1;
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

        private void ApplyPackedDims(IReadOnlyList<VariableDimensionSyntax> dimensions, ScopeContext scope, UhdmNode ts, ref TypeInfo info)
        {
            if (dimensions.Count == 0) return;
            var dims = new List<(long Left, long Right)>(dimensions.Count);
            foreach (var dim in dimensions)
            {
                if (EvalDimRange(dim, scope) is (long l, long r))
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
                packedDimsByTs[ts] = info.PackedDims;
                ts.SetBool("VpiVector", true);
                // Keep the declared axes available to downstream UHDM readers.
                foreach (var (left, right) in dims)
                    ts.AddListRef("Ranges", MakeRange(left, right, ts));
            }
        }

        private TypeInfo? TryResolveTypeExpr(ExpressionSyntax? expr, ScopeContext scope, UhdmNode? owner, SourceManager sm)
        {
            if (expr is null) return null;
            if (expr is IdentifierNameSyntax id)
                return scope.LookupTypedef(id.Identifier.ValueText);
            if (expr is ScopedNameSyntax path && ClassMemberType(path,scope,sm) is { } memberType)
                return memberType;
            if (expr is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym })
            {
                var tmp = new ScopeContext();
                ImportPackageInto(pkg.Identifier.ValueText, "*", tmp);
                return tmp.LookupTypedef(sym.Identifier.ValueText);
            }
            if (expr is DataTypeSyntax dt)
                return ResolveDataType(dt, scope, owner, sm);
            return null;
        }

        private static string ExtractNameText(NameSyntax? name) => name switch
        {
            { Kind: SyntaxKind.ConstructorName } => "new",
            IdentifierNameSyntax id => id.Identifier.ValueText,
            ScopedNameSyntax sc => ExtractNameText(sc.Left) + "::" + ExtractNameText(sc.Right),
            _ => string.Empty,
        };

        // Import direct declarations, never the package's own wildcard
        // imports or synthetic names added by template specialization.
        private static string? DeclaredTypeName(MemberSyntax member) => member switch
        {
            ClassDeclarationSyntax cls=>cls.Name.ValueText,
            TypedefDeclarationSyntax alias=>alias.Name.ValueText,
            _=>null
        };

        private TypeInfo? QualifiedType(ScopedNameSyntax path)
        {
            if (path is not {Separator.Kind:TokenKind.DoubleColon,Left:IdentifierNameSyntax pkg,Right:IdentifierNameSyntax type})
                return null;
            string source=pkg.Identifier.ValueText, name=type.Identifier.ValueText;
            if (!packages.TryGetValue(source,out var def) ||
                !def.Syntax.Members.Items.Any(m=>DeclaredTypeName(m)==name)) return null;
            EnsurePackageElaborated(source);
            return pkgTypedefs.TryGetValue(source,out var types) && types.TryGetValue(name,out var result) ? result : null;
        }

        private ScopeContext ModuleTypeParent(ModuleDef def)
        {
            if (def.UnitImports is not {Length:>0} imports) return rootScope;
            // Keep imports out of the module's local table, where a
            // declaration can legally hide a wildcard candidate.
            Dictionary<string,(string Package,bool Explicit,bool Ambiguous)> candidates=[];
            foreach (var import in imports)
            foreach (var item in import.Items.Nodes)
            {
                string source=item.Package.ValueText, requested=item.Item.ValueText;
                if (!packages.TryGetValue(source,out var package))
                {
                    AddError($"VFE_PACKAGE_IMPORT {def.Sm.GetFileName(item.Package.Location)}:{def.Sm.GetLineNumber(item.Package.Location)} unknown package {source}");
                    continue;
                }
                bool single=requested.Length!=0 && requested!="*";
                foreach (var member in package.Syntax.Members.Items)
                {
                    if (DeclaredTypeName(member) is not { } name || single && requested!=name) continue;
                    if (!candidates.TryGetValue(name,out var prior) || single && !prior.Explicit)
                        candidates[name]=(source,single,false);
                    else if (prior.Explicit==single && prior.Package!=source)
                        candidates[name]=(prior.Package,single,true);
                }
            }
            TypeInfo? Resolve(string name)
            {
                if (!candidates.TryGetValue(name,out var entry) ||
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
            return new ScopeContext {ScopeNode=rootScope.ScopeNode,Parent=rootScope,UnitType=Resolve};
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

            var pscope = new ScopeContext { ScopeNode = pnode, Parent = rootScope, HierPath = pkgName };
            var pfuncs = new Dictionary<string, FunctionDeclarationSyntax>(StringComparer.Ordinal);
            var pfuncNodes = new Dictionary<string, UhdmNode>(StringComparer.Ordinal);
            var pprops = new Dictionary<string, PropertyDeclarationSyntax>(StringComparer.Ordinal);
            var pseqs = new Dictionary<string, SequenceDeclarationSyntax>(StringComparer.Ordinal);
            var plets = new Dictionary<string, LetDeclarationSyntax>(StringComparer.Ordinal);
            var pcheckers = new HashSet<string>(StringComparer.Ordinal);
            var funcDeclList = new List<FunctionDeclarationSyntax>();

            foreach (var imp in def.Syntax.Header.Imports.Items)
                foreach (var item in imp.Items.Nodes)
                    ImportPackageInto(item.Package.ValueText, item.Item.ValueText, pscope);

            // Make identities visible to qualified aliases inside the
            // package. Populate bodies after binding the package typedefs.
            var classes=DeclareScopedClasses(def.Syntax.Members.Items,pscope,pnode,def.Sm);
            pkgTypedefs[pkgName]=pscope.Typedefs;
            // Register definitions before any alias can specialize a class.
            foreach (var method in def.Syntax.Members.Items.OfType<FunctionDeclarationSyntax>())
                if (method.Prototype.Name is ScopedNameSyntax {Separator.Kind:TokenKind.DoubleColon} path)
                    RegisterExternal(pkgName+"::",path,method,def.Sm);
            foreach (var m in def.Syntax.Members.Items)
            {
                switch (m)
                {
                    case PackageImportDeclarationSyntax imp:
                        foreach (var item in imp.Items.Nodes)
                            ImportPackageInto(item.Package.ValueText, item.Item.ValueText, pscope);
                        break;
                    case ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd }:
                    {
                        bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        var explicitTypeInfo = ResolveExplicitParamType(pd.Type, pscope);
                        (uint Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            if (explicitTypeInfo is { PackedDims.Length: >= 2 } eti2)
                                pscope.ParamPackedDims[pname] = eti2.PackedDims;
                            if (EvalConstArrayParam(pd, decl, pscope) is { } carr)
                            {
                                pscope.ConstArrays[pname] = carr;
                                continue;
                            }
                            if (decl.Initializer?.Expr is { } ie)
                            {
                                if (IsUnboundedExpr(ie, pscope))
                                {
                                    pscope.UnboundedParams.Add(pname);
                                    ConstBits? cbOptU = explicitWs is (uint ewU, bool esU) ? ConstBits.FromI64(0, ewU, esU) : null;
                                    EmitParameter(pscope, pnode, pd.Type, decl, pname, 0, isLocal, false, def.Sm, cbOptU);
                                    continue;
                                }
                                if (EvalConstString(ie, pscope) is string sv)
                                {
                                    pscope.StringParams[pname] = sv;
                                    continue;
                                }
                                if (EvalConstStructParam(pd.Type, ie, pscope) is { } stVal)
                                {
                                    EmitParameter(pscope, pnode, pd.Type, decl, pname, stVal.Full.ToI64(), isLocal, false, def.Sm, stVal.Full);
                                    foreach (var (fname, fb) in stVal.Fields)
                                    {
                                        string fk = $"{pname}.{fname}";
                                        pscope.Params[fk] = fb.ToI64();
                                        pscope.WideParams[fk] = fb;
                                    }
                                    continue;
                                }
                                if (EvalConstBits(ie, pscope, null, 0) is ConstBits bv)
                                {
                                    var cb = CoerceParamBits(ie, bv, explicitWs);
                                    EmitParameter(pscope, pnode, pd.Type, decl, pname, cb.ToI64(), isLocal, false, def.Sm, cb);
                                    continue;
                                }
                            }
                            long val = decl.Initializer?.Expr is { } ie2 ? EvalConst(ie2, pscope) ?? 0 : 0;
                            ConstBits? cbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(val, ew, es) : null;
                            EmitParameter(pscope, pnode, pd.Type, decl, pname, val, isLocal, false, def.Sm, cbOpt);
                        }
                        break;
                    }
                    case TypedefDeclarationSyntax td:
                    {
                        string tname = td.Name.ValueText;
                        // An import must retain the package's associative key,
                        // including when the consumer shadows its spelling.
                        var ti = ResolveAlias(td,pscope,pnode,def.Sm);
                        if (ti.Typespec is not null)
                        {
                            // Adding an alias must not rename the shared typespec.
                            if (ti.Typespec.Name.Length == 0) ti.Typespec.SetString("VpiName", tname);
                            pnode.AddListRef("Typespecs", ti.Typespec);
                        }
                        pscope.Typedefs[tname] = ti;
                        break;
                    }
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
                        }
                        break;
                    }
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
                        if (letName.Length > 0) plets[letName] = letDecl;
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

            if (classes.Count!=0) PopulateClasses(pscope,classes);
            foreach (var fd in funcDeclList)
                PreElaborateFunctionSignature(fd, pscope, def.Sm);
            foreach (var fd in funcDeclList)
                ElaborateFunctionBody(fd, pscope, def.Sm);

            foreach (var (ename, einfo) in pscope.Enums)
            {
                pscope.Params[ename] = einfo.Value;
                pscope.WideParams[ename] = einfo.Bits;
            }

            pkgParams[pkgName] = pscope.Params;
            pkgWideParams[pkgName] = pscope.WideParams;
            pkgStringParams[pkgName] = pscope.StringParams;
            pkgParamPackedDims[pkgName] = pscope.ParamPackedDims;
            pkgConstArrays[pkgName] = pscope.ConstArrays;
            pkgEnums[pkgName] = pscope.Enums;
            pkgFuncDecls[pkgName] = pfuncs;
            pkgFunctions[pkgName] = pfuncNodes;
            pkgPropDecls[pkgName] = pprops;
            pkgSeqDecls[pkgName] = pseqs;
            pkgLetDecls[pkgName] = plets;
            pkgCheckers[pkgName] = pcheckers;
            pkgUnboundedParams[pkgName] = pscope.UnboundedParams;
        }

        private void ImportPackageInto(string pkgName, string itemName, ScopeContext target)
        {
            if (!packages.ContainsKey(pkgName)) return;
            EnsurePackageElaborated(pkgName);
            bool all = string.IsNullOrEmpty(itemName) || itemName == "*";

            if (pkgParams.TryGetValue(pkgName, out var pm))
                foreach (var (k, v) in pm)
                    if (all || k == itemName) target.Params[k] = v;
            if (pkgWideParams.TryGetValue(pkgName, out var wm))
                foreach (var (k, v) in wm)
                    if (all || k == itemName) target.WideParams[k] = v;
            if (pkgUnboundedParams.TryGetValue(pkgName, out var upm))
                foreach (var u in upm)
                    if (all || u == itemName) target.UnboundedParams.Add(u);
            if (pkgStringParams.TryGetValue(pkgName, out var sm))
                foreach (var (k, v) in sm)
                    if (all || k == itemName) target.StringParams[k] = v;
            if (pkgParamPackedDims.TryGetValue(pkgName, out var pdm))
                foreach (var (k, v) in pdm)
                    if (all || k == itemName) target.ParamPackedDims[k] = v;
            if (pkgConstArrays.TryGetValue(pkgName, out var cam))
                foreach (var (k, v) in cam)
                    if (all || k == itemName) target.ConstArrays[k] = v;
            if (pkgTypedefs.TryGetValue(pkgName, out var tm))
                foreach (var (k, v) in tm)
                    if (all || k == itemName) target.Typedefs[k] = v;
            if (pkgEnums.TryGetValue(pkgName, out var em))
                foreach (var (k, v) in em)
                    if (all || k == itemName) target.Enums[k] = v;
            if (pkgFuncDecls.TryGetValue(pkgName, out var fdm))
                foreach (var (k, v) in fdm)
                    if (all || k == itemName) target.FuncDecls[k] = v;
            if (pkgFunctions.TryGetValue(pkgName, out var fm))
                foreach (var (k, v) in fm)
                    if (all || k == itemName) target.Functions[k] = v;
            if (pkgPropDecls.TryGetValue(pkgName, out var prm))
                foreach (var (k, v) in prm)
                    if (all || k == itemName) target.PropDecls[k] = v;
            if (pkgSeqDecls.TryGetValue(pkgName, out var sqm))
                foreach (var (k, v) in sqm)
                    if (all || k == itemName) target.SeqDecls[k] = v;
            if (pkgLetDecls.TryGetValue(pkgName, out var lm))
                foreach (var (k, v) in lm)
                    if (all || k == itemName) target.LetDecls[k] = v;
            if (pkgCheckers.TryGetValue(pkgName, out var cm))
                foreach (var c in cm)
                    if (all || c == itemName) target.Checkers.Add(c);
        }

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
            IReadOnlyDictionary<string, (long Val, ConstBits? Bits)>? portParamOv = null)
        {
            var ifaceScope = new ScopeContext { Parent = rootScope };
            void ProcessPd(ParameterDeclarationSyntax pd)
            {
                bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                foreach (var decl in pd.Declarators.Nodes)
                {
                    string k = decl.Name.ValueText;
                    if (!isLocal && portParamOv is not null && portParamOv.TryGetValue(k, out var ov))
                    {
                        ifaceScope.Params[k] = ov.Val;
                        ifaceScope.WideParams[k] = ov.Bits ?? ConstBits.FromI64(ov.Val, 32, true);
                        continue;
                    }
                    if (decl.Initializer?.Expr is { } ie)
                    {
                        if (EvalConstBits(ie, ifaceScope, null, 0) is ConstBits wb)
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
            if (ifaceDef.Syntax.Header.Parameters is not null)
            {
                foreach (var pnode in ifaceDef.Syntax.Header.Parameters.Declarations.Nodes)
                    if (pnode is ParameterDeclarationSyntax pd) ProcessPd(pd);
            }
            foreach (var mem in ifaceDef.Syntax.Members.Items)
                if (mem is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd }) ProcessPd(pd);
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
            // An explicit member has a name in the view and a separate path
            // in the interface. Never reinterpret an expression as a wire.
            var aliases=new Dictionary<string,string[]>(StringComparer.Ordinal);
            if (modportName!=null)
                foreach (var port in ifaceDef.Syntax.Members.Items.OfType<ModportDeclarationSyntax>()
                    .SelectMany(x=>x.Items.Nodes).Where(x=>x.Name.ValueText==modportName)
                    .SelectMany(x=>x.Ports.Ports.Nodes).OfType<ModportSimplePortListSyntax>()
                    .SelectMany(x=>x.Ports.Nodes).OfType<ModportExplicitPortSyntax>())
                {
                    var path=new List<string>();
                    if (!CollectDottedParts(port.Expr,path) || path.Count==0 || !aliases.TryAdd(port.Name.ValueText,path.ToArray()))
                        AddError($"VFE_MODPORT_ALIAS {modNode.File}:{modNode.LineNo} expected a unique signal path for {port.Name.ValueText}");
                }
            bool filterByMp = modportName is not null && mpDirs.Count > 0;
            if (filterByMp)
                scope.IfacePortMpMembers[pname] = new HashSet<string>(mpDirs.Keys, StringComparer.Ordinal);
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
                var sig=EmitSignalDecl(scope,modNode,flatName,ti,net,decl,true,ifaceDef.Sm,netType:netType);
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
                    var dir=mpDirs[visible];
                    string flatName=pfx+"."+visible;
                    var sig=EmitSignalDecl(scope,modNode,flatName,ti,false,null,true,ifaceDef.Sm);
                    var port=CreatePort(modNode,flatName,TokenToVpiDir(dir),sig,ti,portIdx++,locSyn,sm);
                    if (dir==TokenKind.InputKeyword) modportInputs.Add(sig);
                    aliasViewNames[port]=visible;
                    expanded.Add((optIdx,path,port));
                }
                if (specialization!=null && ifaceDef.Syntax.Header.Ports is AnsiPortListSyntax header)
                    foreach (var item in header.Ports.Nodes)
                        if (item is ImplicitAnsiPortSyntax input &&
                            specialization.DeclTypes.TryGetValue(input.Declarator.Name.ValueText,out var portType))
                            Expose(input.Declarator,portType,input.Header is NetPortHeaderSyntax,optIdx,pfx,ref portIdx);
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
            return new IfacePortInfo(ifaceName, indices, expanded);
        }

        // Check declaration identity after lowering so a local with the same
        // spelling as an interface member remains writable.
        private readonly Dictionary<UhdmNode,string> aliasViewNames=new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<UhdmNode> modportInputs=new(ReferenceEqualityComparer.Instance);
        private void CheckModportWrite(UhdmNode lhs)
        {
            if (lhs.GetFieldRef("Actual_group") is { } signal && modportInputs.Contains(signal))
                AddError($"VFE_MODPORT_INPUT_WRITE {lhs.File}:{lhs.LineNo} cannot drive {signal.Name}");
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
                if (!axis.TryPosition(first,out int start) || !axis.TryPosition(last,out int end) || end<start)
                    return null;
                int length=end-start+1;
                offset+=start*extent;
                extent*=length;
                var remaining=actual.Axes[(axisIndex-1)..];
                remaining[0]=new((long)first,axis.Step,length);
                return new(remaining,actual.Suffixes[offset..(offset+extent)]);
            }
            return new(actual.Axes[axisIndex..],actual.Suffixes[offset..(offset+extent)]);
        }

        private void WireInterfacePortConn(
            IfacePortInfo ifinfo,
            PropertyExprSyntax? actualPropExpr,
            string fallbackName,
            ScopeContext scope,
            SourceManager sm)
        {
            var baseParts = new List<string>();
            ExpressionSyntax? innerExpr = actualPropExpr is not null ? UnwrapPropExpr(actualPropExpr) : null;
            var view=InterfaceView(innerExpr,scope);
            if (view!=null) baseParts.Add(view.Identifier.ValueText);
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
