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
        // Macros that build on each other nest a parenthesis or an operator per step, so
        // register and field positions can be a hundred levels deep.
        private const int MaxConstExprDepth = 512;

        private long? EvalConst(ExpressionSyntax? expr, ScopeContext scope)
        {
            if (expr is null || evalConstDepth > MaxConstExprDepth) return null;
            evalConstDepth++;
            bool outer = ignoresWidths;
            var outerSized = sizedNow;
            try
            {
                if (!outer && DependsOnWidth(expr) && !ReferenceEquals(expr, sizedNow))   // which asks here for some calls
                {
                    sizedNow = expr;
                    bool seen = unknownSeen;
                    unknownSeen = false;
                    bool known = TryEvalConstBits(expr, scope, null, 0, out var sized), unknown = !known && unknownSeen;
                    unknownSeen |= seen;
                    if (unknown) return null;
                    if (known)
                    {
                        // `N - 1` of an unsigned 32-bit parameter N that is 0 means -1 where it is a bound or an index.
                        if (sized is not { Width: 32, IsSigned: false } || sized.ToI64() <= int.MaxValue) return sized.ToI64();
                        ignoresWidths = true;
                        return EvalConstInner(expr, scope) is long wrapped && wrapped < 0 ? wrapped : sized.ToI64();
                    }
                    ignoresWidths = true;
                }
                return EvalConstInner(expr, scope);
            }
            finally
            {
                ignoresWidths = outer;
                sizedNow = outerSized;
                evalConstDepth--;
            }
        }

        // Whether widths and signs can change the value: 4'd15 + 4'd1 is 0 and 1'sb1 is -1. EvalConstInner
        // calculates with 64 bits, so it is only for what the bit evaluator can't work out.
        private static bool DependsOnWidth(ExpressionSyntax expr) => expr switch
        {
            BinaryExpressionSyntax or ConditionalExpressionSyntax or PrefixUnaryExpressionSyntax or SignedCastExpressionSyntax => true,
            InsideExpressionSyntax => true,
            InvocationExpressionSyntax { Left: SystemNameSyntax name } => name.SystemIdentifier.ValueText is "$signed" or "$unsigned" or
                "$countones" or "$countbits" or "$onehot" or "$onehot0" or "$clog2",
            IntegerVectorExpressionSyntax vector => vector.Base.RawText.AsSpan().IndexOfAny('s', 'S') >= 0,
            _ => false,
        };

        // The value of a constant index, or a number outside every variable if it has too many bits for one.
        private long? EvalConstIndex(ExpressionSyntax expr, ScopeContext scope)
        {
            if (EvalConst(expr, scope) is not long value) return null;
            if (TryEvalConstBits(expr, scope, null, 0, out var bits))
            {
                if (bits.Width == 32) return (int)value;   // as in a model: 32'd2 - 32'd3 is one place before 0
                for (uint i = 63; bits.Width > 64 && i < bits.Width; i++)
                    if (bits.GetBit(i) != bits.SignBit) return bits.SignBit ? int.MinValue : int.MaxValue;
            }
            return Math.Clamp(value, int.MinValue, int.MaxValue);
        }

        // Inverted bits depend on the width of the whole expression, which the 64-bit
        // evaluator doesn't know: 4'h6 == ~4'h9 is true.
        private static bool InvertsBits(ExpressionSyntax? expr) => expr switch
        {
            ParenthesizedExpressionSyntax paren => InvertsBits(paren.Expression),
            PrefixUnaryExpressionSyntax unary => unary.Kind == SyntaxKind.UnaryBitwiseNotExpression || InvertsBits(unary.Operand),
            BinaryExpressionSyntax binary => binary.Kind == SyntaxKind.BinaryXnorExpression || InvertsBits(binary.Left) || InvertsBits(binary.Right),
            ConditionalExpressionSyntax conditional => InvertsBits(conditional.Left) || InvertsBits(conditional.Right),
            _ => false,
        };

        private long? EvalConstInner(ExpressionSyntax expr, ScopeContext scope)
        {
            if (expr is MemberAccessExpressionSyntax or InvocationExpressionSyntax &&
                EnumOrder(expr,scope) is { } order) return order.Value.ToI64();
            switch (expr)
            {
                case ParenthesizedExpressionSyntax pe:
                    return EvalConst(pe.Expression, scope);
                case MinTypMaxExpressionSyntax mtm:
                    return EvalConst(mtm.Typ, scope);
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.IntegerLiteralExpression:
                    if (lit.Literal.IntValue?.AsUInt64() is ulong u) return unchecked((long)u);
                    return ParseIntText(lit.Literal.RawText);
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.TimeLiteralExpression:
                    if (EvalTimeLiteral(lit.Literal, scope) is double dt && double.IsFinite(dt) && dt >= long.MinValue && dt <= long.MaxValue)
                        return (long)Math.Round(dt, MidpointRounding.AwayFromZero);
                    return null;
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.UnbasedUnsizedLiteralExpression:
                    return lit.Literal.RawText switch { "'0" => 0L, "'1" => 1L, _ => null };
                case IntegerVectorExpressionSyntax vec:
                    return ParseVectorLiteral(vec);
                case IdentifierNameSyntax id:
                {
                    string nm = id.Identifier.ValueText;
                    if (TryLookupLetArgPop(nm, out var subst, out var tail))
                    {
                        letDepth++;
                        long? outV = subst is ExpressionSyntax se ? EvalConst(se, ScopeOfArgument(nm, tail, scope)) : null;
                        letDepth--;
                        RestoreLetArgFrames(tail);
                        return outV;
                    }
                    if (scope.LookupDecl(nm) is { } decl && decl.ObjectType != UhdmObjectType.Parameter)
                        return null;
                    return unknownLabels && UnknownLabelDigits(scope.LookupEnum(nm)) is not null ? null : scope.LookupParam(nm);
                }
                case ElementSelectExpressionSyntax:
                case IdentifierSelectNameSyntax:
                    return EvalConstBits(expr, scope, null, 0) is ConstBits sb ? sb.ToI64() : null;
                case MemberAccessExpressionSyntax:
                    return EvalConstBits(expr, scope, null, 0) is ConstBits mb ? mb.ToI64() : null;
                case ScopedNameSyntax { Right: IdentifierNameSyntax uSym } unitName when IsUnitScopeRef(unitName.Left):
                    return rootScope.LookupParam(uSym.Identifier.ValueText);
                case ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym }:
                {
                    if (NamesClass(pkg, scope)) return EvalConstBits(expr, scope, null, 0) is ConstBits member ? member.ToI64() : null;
                    string pn = pkg.Identifier.ValueText, sn = sym.Identifier.ValueText;
                    EnsurePackageElaborated(pn);
                    if (unknownLabels && UnknownLabelDigits(PackageLabel(pn, sn)) is not null) return null;
                    if (pkgParams.TryGetValue(pn, out var pm) && pm.TryGetValue(sn, out long pv)) return pv;
                    return null;
                }
                case ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierSelectNameSyntax }:
                    return EvalConstBits(expr, scope, null, 0) is ConstBits ssb ? ssb.ToI64() : null;
                case ScopedNameSyntax { Left: ClassNameSyntax or ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon } }:
                    return EvalConstBits(expr, scope, null, 0) is ConstBits specialized ? specialized.ToI64() : null;
                case ScopedNameSyntax:
                    return null;
                case SystemNameSyntax sn when sn.SystemIdentifier.ValueText == "$inferred_disable":
                    return scope.LookupDefaultDisable() is var (defDis, defDisScope) ? EvalConst(defDis, defDisScope) : 0L;
                case CastExpressionSyntax castE:
                    // The cast's own type gives the width, and a real operand rounds.
                    return EvalConstBits(expr, scope, null, 0) is ConstBits castBits ? castBits.ToI64() : EvalConst(castE.Right.Expression, scope);
                case SignedCastExpressionSyntax scastE:
                    return EvalConst(scastE.Inner.Expression, scope);
                case PrefixUnaryExpressionSyntax { Kind: SyntaxKind.UnaryBitwiseAndExpression or SyntaxKind.UnaryBitwiseNandExpression
                    or SyntaxKind.UnaryBitwiseOrExpression or SyntaxKind.UnaryBitwiseNorExpression
                    or SyntaxKind.UnaryBitwiseXorExpression or SyntaxKind.UnaryBitwiseXnorExpression }:
                    // A reduction depends on the operand's width, which only the bit evaluator keeps.
                    return EvalConstBits(expr, scope, null, 0) is ConstBits reduced ? reduced.ToI64() : null;
                case PrefixUnaryExpressionSyntax un:
                    if (InvertsBits(un) && EvalConstBits(un, scope, null, 0) is ConstBits inverted) return inverted.ToI64();
                    if (EvalConst(un.Operand, scope) is not long uv) return null;
                    return un.Kind switch
                    {
                        SyntaxKind.UnaryPlusExpression => uv,
                        SyntaxKind.UnaryMinusExpression => unchecked(-uv),
                        SyntaxKind.UnaryLogicalNotExpression => uv == 0 ? 1L : 0L,
                        SyntaxKind.UnaryBitwiseNotExpression => ~uv,
                        _ => null,
                    };
                case BinaryExpressionSyntax b:
                    if (b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or SyntaxKind.CaseEqualityExpression or SyntaxKind.CaseInequalityExpression)
                    {
                        if (TryCompareTypeRefs(b.Left, b.Right, scope, out bool typeEq))
                        {
                            bool isEq = b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.CaseEqualityExpression;
                            return (isEq ? typeEq : !typeEq) ? 1L : 0L;
                        }
                        if (EvalConstString(b.Left, scope) is string ls && EvalConstString(b.Right, scope) is string rs)
                        {
                            bool eq = EqualConstantText(b,scope,ls,rs);
                            bool isEq = b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.CaseEqualityExpression;
                            return (isEq ? eq : !eq) ? 1L : 0L;
                        }
                    }
                    if (b.Kind is SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression
                        or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression
                        or SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression
                        or SyntaxKind.CaseEqualityExpression or SyntaxKind.CaseInequalityExpression)
                    {
                        double? drl = EvalConstReal(b.Left, scope);
                        double? drr = EvalConstReal(b.Right, scope);
                        if (drl is not null || drr is not null)
                        {
                            double? lvR = drl ?? (EvalConst(b.Left, scope) is long liR ? (double)liR : null);
                            double? rvR = drr ?? (EvalConst(b.Right, scope) is long riR ? (double)riR : null);
                            if (lvR is double dl && rvR is double dr)
                            {
                                bool rres = b.Kind switch
                                {
                                    SyntaxKind.LessThanExpression => dl < dr,
                                    SyntaxKind.LessThanEqualExpression => dl <= dr,
                                    SyntaxKind.GreaterThanExpression => dl > dr,
                                    SyntaxKind.GreaterThanEqualExpression => dl >= dr,
                                    SyntaxKind.EqualityExpression or SyntaxKind.CaseEqualityExpression => dl == dr,
                                    SyntaxKind.InequalityExpression or SyntaxKind.CaseInequalityExpression => dl != dr,
                                    _ => false,
                                };
                                return rres ? 1L : 0L;
                            }
                            return null;
                        }
                    }
                    if (InvertsBits(b) && EvalConstBits(b, scope, null, 0) is ConstBits sized) return sized.ToI64();
                    if (EvalConst(b.Left, scope) is not long l) return null;
                    if (b.Kind == SyntaxKind.LogicalAndExpression && l == 0) return 0L;
                    if (b.Kind == SyntaxKind.LogicalOrExpression && l != 0) return 1L;
                    if (EvalConst(b.Right, scope) is not long r) return null;
                    return b.Kind switch
                    {
                        SyntaxKind.AddExpression => unchecked(l + r),
                        SyntaxKind.SubtractExpression => unchecked(l - r),
                        SyntaxKind.MultiplyExpression => unchecked(l * r),
                        SyntaxKind.DivideExpression => r != 0 ? (l == long.MinValue && r == -1 ? long.MinValue : l / r) : null,
                        SyntaxKind.ModExpression => r != 0 ? (l == long.MinValue && r == -1 ? 0L : l % r) : null,
                        SyntaxKind.PowerExpression => EvalPower(l, r),
                        SyntaxKind.BinaryAndExpression => l & r,
                        SyntaxKind.BinaryOrExpression => l | r,
                        SyntaxKind.BinaryXorExpression => l ^ r,
                        SyntaxKind.BinaryXnorExpression => ~(l ^ r),
                        SyntaxKind.LogicalAndExpression => (l != 0 && r != 0) ? 1L : 0L,
                        SyntaxKind.LogicalOrExpression => (l != 0 || r != 0) ? 1L : 0L,
                        SyntaxKind.LogicalImplicationExpression => (l == 0 || r != 0) ? 1L : 0L,
                        SyntaxKind.LogicalEquivalenceExpression => ((l != 0) == (r != 0)) ? 1L : 0L,
                        SyntaxKind.EqualityExpression or SyntaxKind.CaseEqualityExpression => l == r ? 1L : 0L,
                        SyntaxKind.InequalityExpression or SyntaxKind.CaseInequalityExpression => l != r ? 1L : 0L,
                        SyntaxKind.LessThanExpression => l < r ? 1L : 0L,
                        SyntaxKind.LessThanEqualExpression => l <= r ? 1L : 0L,
                        SyntaxKind.GreaterThanExpression => l > r ? 1L : 0L,
                        SyntaxKind.GreaterThanEqualExpression => l >= r ? 1L : 0L,
                        SyntaxKind.LogicalShiftLeftExpression or SyntaxKind.ArithmeticShiftLeftExpression when r is >= 0 and < 64 =>
                            unchecked((long)((ulong)l << (int)r)),
                        SyntaxKind.LogicalShiftRightExpression when r is >= 0 and < 64 =>
                            unchecked((long)((ulong)l >> (int)r)),
                        SyntaxKind.ArithmeticShiftRightExpression when r is >= 0 and < 64 => l >> (int)r,
                        _ => null,
                    };
                case ConditionalExpressionSyntax cond:
                    if (InvertsBits(cond) && EvalConstBits(cond, scope, null, 0) is ConstBits chosen) return chosen.ToI64();
                    var c0 = cond.Predicate.Conditions.FirstNode;
                    if (c0 is not { MatchesClause: null } || cond.Predicate.Conditions.Count != 1 || EvalConst(c0.Expr, scope) is not long cv) return null;
                    return cv != 0 ? EvalConst(cond.Left, scope) : EvalConst(cond.Right, scope);
                case InvocationExpressionSyntax inv:
                {
                    if (inv.Left is ScopedNameSyntax { Left: IdentifierNameSyntax, Right: IdentifierNameSyntax })
                        return TryFoldConstCall(inv, scope, null, 0)?.ToI64();
                    string fn = inv.Left switch
                    {
                        SystemNameSyntax sn2 => sn2.SystemIdentifier.ValueText,
                        IdentifierNameSyntax id2 => id2.Identifier.ValueText,
                        _ => string.Empty,
                    };
                    var arg0 = inv.Arguments?.Parameters.FirstNode;
                    var inner0 = arg0 is OrderedArgumentSyntax oa ? UnwrapPropExpr(oa.Expr) : null;
                    if (fn == "$clog2" && inner0 is not null)
                        return TryEvalConstBits(inner0, scope, null, 0, out var logOf) ? logOf.Clog2() :
                            EvalConst(inner0, scope) is long cv2 ? EvalClog2(cv2) : null;
                    if (fn is "$is_signed" or "$sizeof" && inv.Arguments?.Parameters.Count != 1) return null;
                    if (fn == "$is_signed" && inner0 is not null && QuerySigned(inner0, scope, null, 0) is bool argSigned)
                        return argSigned ? 1 : 0;
                    if (fn is "$bits" or "$sizeof" && inner0 is not null)
                        return EvalBitsOfExpr(inner0, scope);
                    if (fn is "$left" or "$right" or "$high" or "$low" or "$size" or "$increment" or "$dimensions" or "$unpacked_dimensions"
                        && inner0 is not null)
                    {
                        long dimIdx = 1;
                        var arg1 = inv.Arguments?.Parameters.Nodes.Skip(1).FirstOrDefault();
                        bool isDimCount = fn is "$dimensions" or "$unpacked_dimensions";
                        if (arg1 is not null && !isDimCount)
                        {
                            if (arg1 is not OrderedArgumentSyntax oaDim ||
                                EvalConst(UnwrapPropExpr(oaDim.Expr), scope) is not long dVal ||
                                dVal < 1)
                                return null;
                            dimIdx = dVal;
                        }
                        if (NestedTarget(inner0, scope) is { } nestedArray) return NestedBound(fn, nestedArray, dimIdx);
                        if (inner0 is IdentifierNameSyntax idQ)
                        {
                            string nm = idQ.Identifier.ValueText;
                            // A runtime unpacked dimension precedes the packed
                            // element. A bounded queue's range is a maximum and
                            // never provides its live size or final index.
                            if (scope.LookupDecl(nm) is { ObjectType:UhdmObjectType.ArrayVar } container &&
                                (container.GetFieldInt("VpiArrayType") is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray or UhdmVpi.VpiAssocArray ||
                                 isDimCount && sequenceAxes.ContainsKey(container)) &&
                                scope.LookupDeclType(nm) is TypeInfo element)
                            {
                                bool nested=sequenceAxes.TryGetValue(container,out var axes);
                                int unpacked=nested ? 2 : 1;
                                int packed=element.PackedDims?.Length ?? (element.HasExplicitRange || element.Width>1 ? 1 : 0);
                                if (fn=="$dimensions") return unpacked+packed;
                                if (fn=="$unpacked_dimensions") return unpacked;
                                if (arg1!=null && (arg1 is not OrderedArgumentSyntax index ||
                                    EvalConst(UnwrapPropExpr(index.Expr),scope) is not >=1)) return null;
                                if (dimIdx==1) return container.GetFieldInt("VpiArrayType")==UhdmVpi.VpiAssocArray ? null : fn switch
                                {
                                    "$left" or "$low" => 0,
                                    "$increment" => -1,
                                    _ => null,
                                };
                                if (dimIdx>unpacked+packed) return null;
                                (long l,long r) axis;
                                if (nested && dimIdx==2)
                                {
                                    if (axes.Inner is not { } fixedRow) return null;
                                    axis=fixedRow;
                                }
                                else if (element.PackedDims is { Length:>0 } ranges)
                                    axis=ranges[(int)dimIdx-unpacked-1];
                                else axis=element.HasExplicitRange ? (element.Left,element.Right) : (element.Width-1,0);
                                return EvalAxisQuery(fn, axis.l, axis.r);
                            }
                            if (scope.LookupConstArray(nm) is { } carr && carr.Dims.Length > 0)
                            {
                                if (fn == "$unpacked_dimensions") return carr.Dims.Length;
                                if (fn == "$dimensions") return carr.Dims.Length + (carr.ElemWidth > 1 ? 1 : 0);
                                if (dimIdx >= 1 && dimIdx <= carr.Dims.Length)
                                {
                                    var d = carr.Dims[dimIdx - 1];
                                    return EvalAxisQuery(fn, d.Left, d.Right);
                                }
                            }
                            if (scope.LookupArrayDims(nm) is ArrayDimInfo adi && adi.Dims.Length > 0)
                            {
                                TypeInfo? dtiOpt = scope.LookupDeclType(nm);
                                int packedCount = dtiOpt is TypeInfo d0
                                    ? (d0.PackedDims is { Length: > 0 } epds0 ? epds0.Length
                                    : (d0.HasExplicitRange || d0.Width > 1 ? 1 : 0))
                                    : 0;
                                if (fn == "$unpacked_dimensions") return adi.Dims.Length;
                                if (fn == "$dimensions") return adi.Dims.Length + packedCount;
                                if (dimIdx >= 1 && dimIdx <= adi.Dims.Length)
                                {
                                    var d = adi.Dims[dimIdx - 1];
                                    return EvalAxisQuery(fn, d.Left, d.Right);
                                }
                                if (dtiOpt is TypeInfo dti2 && dimIdx > adi.Dims.Length)
                                {
                                    int pIdx = (int)(dimIdx - adi.Dims.Length - 1);
                                    if (dti2.PackedDims is { Length: > 0 } epds && pIdx < epds.Length)
                                        return EvalAxisQuery(fn, epds[pIdx].Left, epds[pIdx].Right);
                                    if (pIdx == 0 && (dti2.HasExplicitRange || dti2.Width > 1))
                                    {
                                        long pl = dti2.HasExplicitRange ? dti2.Left : Math.Max(0, dti2.Width - 1);
                                        long pr = dti2.HasExplicitRange ? dti2.Right : 0;
                                        return EvalAxisQuery(fn, pl, pr);
                                    }
                                }
                                return null;
                            }
                            if ((scope.LookupDeclType(nm) ?? scope.LookupTypedef(nm)) is TypeInfo { AliasKind: null, AliasDims: null, AliasRange: null } ti)
                            {
                                if (fn == "$unpacked_dimensions") return 0L;
                                if (fn == "$dimensions") return ti.PackedDims is { Length: > 0 } ? ti.PackedDims.Length : (ti.Width > 1 ? 1L : 0L);
                                long ql = ti.HasExplicitRange ? ti.Left : Math.Max(0, ti.Width - 1);
                                long qr = ti.HasExplicitRange ? ti.Right : 0;
                                if (ti.PackedDims is { Length: > 0 } pds && dimIdx >= 1 && dimIdx <= pds.Length)
                                {
                                    ql = pds[dimIdx - 1].Left;
                                    qr = pds[dimIdx - 1].Right;
                                }
                                return EvalAxisQuery(fn, ql, qr);
                            }
                        }
                        if (TryResolveStaticQueryAxes(inner0, scope, out var qUnpacked, out var qPacked, out _))
                        {
                            if (fn == "$unpacked_dimensions") return qUnpacked.Count;
                            if (fn == "$dimensions") return qUnpacked.Count + qPacked.Count;
                            int idx0 = (int)(dimIdx - 1);
                            if (idx0 >= 0 && idx0 < qUnpacked.Count)
                                return EvalAxisQuery(fn, qUnpacked[idx0].Left, qUnpacked[idx0].Right);
                            idx0 -= qUnpacked.Count;
                            if (idx0 >= 0 && idx0 < qPacked.Count)
                                return EvalAxisQuery(fn, qPacked[idx0].Left, qPacked[idx0].Right);
                        }
                    }
                    if (fn is "$signed" or "$unsigned" && inner0 is not null)
                        return EvalConst(inner0, scope);
                    if (fn == "$rtoi")
                        return EvalConstBits(expr, scope, null, 0)?.ToI64();
                    if (fn == "$countones" && inner0 is not null && EvalConst(inner0, scope) is long coVal)
                        return System.Numerics.BitOperations.PopCount(unchecked((ulong)coVal));
                    if (fn == "$onehot" && inner0 is not null && EvalConst(inner0, scope) is long ohVal)
                        return System.Numerics.BitOperations.PopCount(unchecked((ulong)ohVal)) == 1 ? 1L : 0L;
                    if (fn == "$onehot0" && inner0 is not null && EvalConst(inner0, scope) is long oh0Val)
                        return System.Numerics.BitOperations.PopCount(unchecked((ulong)oh0Val)) <= 1 ? 1L : 0L;
                    if (fn.Length > 0 && fn[0] != '$' && scope.LookupFuncDecl(fn) is not null)
                        return TryFoldConstCall(inv, scope, null, 0)?.ToI64();
                    return null;
                }
                case ConcatenationExpressionSyntax or MultipleConcatenationExpressionSyntax:
                    return EvalConstBits(expr, scope, null, 0) is ConstBits { Width: <= 64 } joined ? joined.ToI64() : null;
                default:
                    return null;
            }
        }

        // Query the declared type without executing a function or reading the variable.
        private bool? QuerySigned(ExpressionSyntax expr, ScopeContext scope, ConstEvalFrame? frame, int depth)
        {
            var operand = StripConstWrappers(expr);
            if (operand is IdentifierNameSyntax id)
            {
                string name = id.Identifier.ValueText;
                if (frame != null && frame.Vars.TryGetValue(name, out var local)) return local.IsSigned;
                if (scope.LookupDeclType(name) is TypeInfo decl) return decl.IsSigned;
            }
            if (operand is LiteralExpressionSyntax { Kind: SyntaxKind.RealLiteralExpression }) return true;
            return TryGetConstOperandType(operand, scope, frame, depth, out _, out bool signed) ? signed : null;
        }

        // $bits or a dimension query (20.6.2, 20.7) of a variable or formal of the constant function that runs.
        private long? LocalQuery(string fn, string name, InvocationExpressionSyntax query, ScopeContext scope, ConstEvalFrame frame, int depth)
        {
            if (fn is not ("$sizeof" or "$bits" or "$left" or "$right" or "$high" or "$low" or "$size" or "$increment" or "$dimensions" or "$unpacked_dimensions")) return null;
            var array = frame.Arrays.GetValueOrDefault(name);
            uint width;
            if (array is not null) width = array.ElemWidth;
            else if (frame.Vars.TryGetValue(name, out var value)) width = value.Width;
            else return null;
            if (fn is "$bits" or "$sizeof") return width * (array?.Elems.LongLength ?? 1);
            List<(long Left, long Right)> axes = [.. (array?.Dims ?? []).Select(d => (d.Left, d.Right))];
            if (fn == "$unpacked_dimensions") return axes.Count;
            if (array?.ElemDims is { } known) axes.AddRange(known);
            else if (frame.DeclaredTypes?.GetValueOrDefault(name) is not { } type)
            {
                // The element type of an array from outside isn't known here.
                if (width > 1 && array is null) axes.Add((width - 1L, 0));
            }
            else
            {
                if (PackedAxes(type, scope) is not { } packed) return null;
                axes.AddRange(packed);
                if (packed.Count == 0 && width > 1) axes.Add((width - 1L, 0));
            }
            if (fn == "$dimensions") return axes.Count;
            long axis = 1;
            if (query.Arguments!.Parameters.Nodes.Skip(1).FirstOrDefault() is { } second)
            {
                if (second is not OrderedArgumentSyntax { Expr: { } chosen } || EvalConstBits(UnwrapPropExpr(chosen), scope, frame, depth + 1) is not ConstBits number) return null;
                axis = number.ToI64();
            }
            return axis >= 1 && axis <= axes.Count ? EvalAxisQuery(fn, axes[(int)axis - 1].Left, axes[(int)axis - 1].Right) : null;
        }

        // The packed dimensions that a type declares, outermost first. Null when they can't be told.
        private List<(long Left, long Right)>? PackedAxes(DataTypeSyntax type, ScopeContext scope)
        {
            if (type is NamedTypeSyntax named)
            {
                if (NamedType(named, scope) is not { AliasKind: null, AliasRange: null, AliasDims: null } known) return null;
                if (known.PackedDims is { Length: > 0 } dims) return [.. dims];
                return known.HasExplicitRange ? [(known.Left, known.Right)] : [];
            }
            var dimensions = type switch
            {
                IntegerTypeSyntax vector => vector.Dimensions,
                ImplicitTypeSyntax vector => vector.Dimensions,
                _ => default(SyntaxList<VariableDimensionSyntax>?)
            };
            List<(long Left, long Right)> axes = [];
            if (dimensions is { } listed)
                foreach (var dimension in listed.Items)
                    if (EvalDimRange(dimension, scope) is (long left, long right)) axes.Add((left, right));
                    else return null;
            return axes;
        }

        private static long? EvalAxisQuery(string fn, long left, long right) => fn switch
        {
            "$left" => left,
            "$right" => right,
            "$high" => Math.Max(left, right),
            "$low" => Math.Min(left, right),
            "$size" => Math.Abs(left - right) + 1,
            "$increment" => left >= right ? 1L : -1L,
            _ => null,
        };

        private static bool TryReadRangeBounds(UhdmNode range, out (long Left, long Right) bounds)
        {
            bounds = default;
            static bool TryReadConstI64(UhdmNode? node, out long value)
            {
                value = 0;
                if (node is null) return false;
                string raw = node.GetFieldString("VpiValue");
                if (raw.StartsWith("UINT:", StringComparison.Ordinal) || raw.StartsWith("INT:", StringComparison.Ordinal))
                {
                    int colon = raw.IndexOf(':');
                    return long.TryParse(raw.AsSpan(colon + 1), System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out value);
                }
                return false;
            }
            if (TryReadConstI64(range.GetFieldRef("Left_expr"), out long l) &&
                TryReadConstI64(range.GetFieldRef("Right_expr"), out long r))
            {
                bounds = (l, r);
                return true;
            }
            long sz = range.GetFieldInt("VpiSize");
            if (sz > 0)
            {
                bounds = (sz - 1, 0);
                return true;
            }
            return false;
        }

        private bool TryResolveStaticQueryAxes(ExpressionSyntax? expr, ScopeContext scope,
            out List<(long Left, long Right)> unpackedAxes,
            out List<(long Left, long Right)> packedAxes,
            out long leafBits)
        {
            unpackedAxes = [];
            packedAxes = [];
            leafBits = 1;
            if (expr is null) return false;
            while (expr is ParenthesizedExpressionSyntax pex) expr = pex.Expression;
            bool ApplySelector(ElementSelectSyntax sel, List<(long Left, long Right)> unpacked, List<(long Left, long Right)> packed)
            {
                var target = unpacked.Count > 0 ? unpacked : packed;
                if (target.Count == 0) return false;
                if (sel.Selector is BitSelectSyntax)
                {
                    target.RemoveAt(0);
                    return true;
                }
                if (sel.Selector is RangeSelectSyntax rs &&
                    EvalConst(rs.Left, scope) is long lv &&
                    EvalConst(rs.Right, scope) is long rv)
                {
                    var (l0, r0) = target[0];
                    if (rs.Kind == SyntaxKind.SimpleRangeSelect)
                        target[0] = (lv, rv);
                    else if (rs.Kind == SyntaxKind.AscendingRangeSelect && rv > 0)
                        target[0] = l0 >= r0 ? (lv + rv - 1, lv) : (lv, lv + rv - 1);
                    else if (rs.Kind == SyntaxKind.DescendingRangeSelect && rv > 0)
                        target[0] = l0 >= r0 ? (lv, lv - rv + 1) : (lv - rv + 1, lv);
                    else return false;
                    return true;
                }
                return false;
            }
            bool AddTypespecPacked(UhdmNode? rawTs, List<(long Left, long Right)> packed, out long leaf)
            {
                leaf = 1;
                var ts = UnwrapRefTypespec(rawTs);
                if (ts is null) return false;
                if (ts.ObjectType == UhdmObjectType.StringTypespec) return false;
                if (packedDimsByTs.TryGetValue(ts, out var pdims) && pdims.Length > 0)
                {
                    packed.AddRange(pdims);
                    leaf = 1;
                    return true;
                }
                if (ts.GetFieldList("Ranges") is { Count: > 0 } ranges)
                {
                    foreach (var rng in ranges)
                    {
                        if (!TryReadRangeBounds(rng, out var b)) return false;
                        packed.Add(b);
                    }
                    leaf = 1;
                    return true;
                }
                long w = TypespecWidth(ts);
                if (w > 1)
                {
                    packed.Add((w - 1, 0));
                    leaf = 1;
                }
                else
                {
                    leaf = Math.Max(1L, w);
                }
                return true;
            }
            static bool AddType(TypeInfo ti, List<(long Left, long Right)> unpacked, List<(long Left, long Right)> packed)
            {
                if (ti.VarKind == UhdmObjectType.StringVar) return false;
                if (ti.AliasKind is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray or UhdmVpi.VpiAssocArray)
                    return false;
                if (ti.AliasKind == UhdmVpi.VpiStaticArray)
                {
                    if (ti.AliasDims is { Length: > 0 } adims) unpacked.AddRange(adims);
                    else if (ti.AliasRange is { } ar) unpacked.Add(ar);
                }
                if (ti.PackedDims is { Length: > 0 } pds) packed.AddRange(pds);
                else if (ti.HasExplicitRange) packed.Add((ti.Left, ti.Right));
                else if (ti.Width > 1) packed.Add((ti.Width - 1, 0));
                return unpacked.Count > 0 || packed.Count > 0 || ti.Width == 1;
            }
            if (expr is IdentifierNameSyntax id)
            {
                string nm = id.Identifier.ValueText;
                if (scope.LookupDecl(nm) is { ObjectType: UhdmObjectType.ArrayVar } av &&
                    av.GetFieldInt("VpiArrayType") is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray or UhdmVpi.VpiAssocArray)
                    return false;
                if (scope.LookupConstArray(nm) is { } carr && carr.Dims.Length > 0)
                {
                    foreach (var d in carr.Dims) unpackedAxes.Add((d.Left, d.Right));
                    if (carr.ElemWidth > 1) packedAxes.Add((carr.ElemWidth - 1, 0));
                    leafBits = 1;
                    return true;
                }
                if (scope.LookupArrayDims(nm) is ArrayDimInfo adi && adi.Dims.Length > 0)
                {
                    foreach (var d in adi.Dims) unpackedAxes.Add((d.Left, d.Right));
                    if (scope.LookupDeclType(nm) is TypeInfo eti)
                    {
                        if (eti.VarKind == UhdmObjectType.StringVar) return false;
                        if (eti.PackedDims is { Length: > 0 } epds) packedAxes.AddRange(epds);
                        else if (eti.HasExplicitRange) packedAxes.Add((eti.Left, eti.Right));
                        else if (eti.Width > 1) packedAxes.Add((eti.Width - 1, 0));
                        leafBits = 1;
                    }
                    return true;
                }
                return (scope.LookupDeclType(nm) ?? scope.LookupTypedef(nm)) is TypeInfo named && AddType(named, unpackedAxes, packedAxes);
            }
            if (expr is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax package, Right: IdentifierNameSyntax item })
            {
                string owner = package.Identifier.ValueText, name = item.Identifier.ValueText;
                var type = PackageTypedef(owner, name) ??
                    (pkgDeclTypes.TryGetValue(owner, out var items) && items.TryGetValue(name, out var declared) ? declared : null);
                return type is TypeInfo known && !(pkgConstArrays.TryGetValue(owner, out var arrays) && arrays.ContainsKey(name)) &&
                    AddType(known, unpackedAxes, packedAxes);
            }
            if ((expr as MemberAccessExpressionSyntax ?? MemberOfElement(expr, scope)) is MemberAccessExpressionSyntax ma &&
                ResolveExprStructTypespec(ma.Left, scope) is { } sts &&
                FindStructMemberTypespec(sts, ma.Name.ValueText) is { } rawMts)
            {
                var mts = UnwrapRefTypespec(rawMts);
                while (mts is { ObjectType: UhdmObjectType.ArrayTypespec })
                {
                    if (mts.GetFieldInt("VpiArrayType") is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray or UhdmVpi.VpiAssocArray)
                        return false;
                    var ranges = mts.GetFieldList("Ranges");
                    if (ranges.Count == 0) return false;
                    foreach (var rng in ranges)
                    {
                        if (!TryReadRangeBounds(rng, out var b)) return false;
                        unpackedAxes.Add(b);
                    }
                    mts = UnwrapRefTypespec(mts.GetFieldRef("Elem_typespec"));
                }
                if (!AddTypespecPacked(mts, packedAxes, out leafBits)) return false;
                return unpackedAxes.Count > 0 || packedAxes.Count > 0 || leafBits >= 1;
            }
            if (expr is IdentifierSelectNameSyntax isel)
            {
                // A row of a fixed array may be a queue or dynamic array, whose size is not constant.
                if (scope.LookupDecl(isel.Identifier.ValueText) is { } rows && sequenceAxes.ContainsKey(rows)) return false;
                var idBase = new IdentifierNameSyntax(isel.Identifier);
                if (!TryResolveStaticQueryAxes(idBase, scope, out unpackedAxes, out packedAxes, out leafBits))
                    return false;
                foreach (var sel in isel.Selectors.Items)
                    if (!ApplySelector(sel, unpackedAxes, packedAxes)) return false;
                return true;
            }
            if (expr is ElementSelectExpressionSyntax esel)
            {
                if (!TryResolveStaticQueryAxes(esel.Left, scope, out unpackedAxes, out packedAxes, out leafBits))
                    return false;
                return ApplySelector(esel.Select, unpackedAxes, packedAxes);
            }
            // A field of an object or of a virtual interface, a variable of another instance.
            if (MemberAxes(expr, scope) is var (outer, bits) && outer.Length + bits.Length > 0)
            {
                foreach (var axis in outer) unpackedAxes.Add((axis.Left, axis.Right));
                packedAxes.AddRange(bits);
                return true;
            }
            return false;
        }

        private readonly Stack<Dictionary<string, long>> openRecords = [];

        private long? EvalBitsOfExpr(ExpressionSyntax? expr, ScopeContext scope)
        {
            if (expr is null || NestedTarget(expr, scope) is not null) return null; // Such an array changes its size.
            if (expr is InvocationExpressionSyntax { Left: SystemNameSyntax sysBits } &&
                sysBits.SystemIdentifier.ValueText is "$isunbounded" or "$onehot" or "$onehot0")
                return 1L;
            // Concatenation has self-determined operands. Width is independent
            // of whether the selected interface data can be constant-folded.
            if (expr is ConcatenationExpressionSyntax concat)
            {
                long sum=0;
                foreach (var item in concat.Expressions.Nodes)
                {
                    if (EvalBitsOfExpr(item,scope) is not long width || width<1 || width>long.MaxValue-sum)
                        return null;
                    sum+=width;
                }
                return sum>0 ? sum : null;
            }
            if (expr is MultipleConcatenationExpressionSyntax repeated)
                return EvalConst(repeated.Expression, scope) is long count and > 0 &&
                    EvalBitsOfExpr(repeated.Concatenation, scope) is long once && once <= long.MaxValue / count ? count * once : null;
            if (expr is IdentifierNameSyntax id)
            {
                string nm = id.Identifier.ValueText;
                // An earlier member of the structure that is being declared.
                if (openRecords.TryPeek(out var earlier) && earlier.TryGetValue(nm, out long memberWidth) &&
                    scope.LookupDecl(nm) is null && scope.LookupTypedef(nm) is null && EvalConst(id, scope) is null) return memberWidth;
                if (scope.LookupDecl(nm) is { } dn)
                {
                    if (dn.ObjectType == UhdmObjectType.StringVar) return null;
                    if (dn.ObjectType == UhdmObjectType.ArrayVar &&
                        dn.GetFieldInt("VpiArrayType") is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray or UhdmVpi.VpiAssocArray)
                        return null;
                }
                if (scope.LookupConstArray(nm) is { } carr)
                    return (long)carr.ElemWidth * carr.Elems.Length;
                if (scope.LookupArrayDims(nm) is ArrayDimInfo ad)
                {
                    long ew = scope.LookupDeclType(nm) is TypeInfo dti0 ? dti0.Width : 1;
                    return ew * ad.TotalDepth;
                }
                if (scope.LookupDeclType(nm) is TypeInfo dti)
                {
                    if (dti.VarKind == UhdmObjectType.StringVar) return null;
                    return dti.Width;
                }
                if (scope.LookupTypedef(nm) is TypeInfo tdi)
                {
                    if (tdi.VarKind == UhdmObjectType.StringVar) return null;
                    if (tdi.AliasKind == UhdmVpi.VpiStaticArray)
                    {
                        if (tdi.AliasDims is { Length: > 0 } adims)
                        {
                            long total = tdi.Width;
                            foreach (var (l, r) in adims)
                            {
                                long len = Math.Abs(l - r) + 1;
                                if (total > long.MaxValue / len) return null;
                                total *= len;
                            }
                            return total;
                        }
                        if (tdi.AliasRange is (long al, long ar))
                        {
                            long len = Math.Abs(al - ar) + 1;
                            return tdi.Width <= long.MaxValue / len ? tdi.Width * len : null;
                        }
                        return null;
                    }
                    if (tdi.AliasKind != null) return null;
                    return tdi.Width;
                }
                if (scope.LookupWideParam(nm) is ConstBits wb) return wb.Width;
                if (scope.LookupParam(nm) is not null) return 32L;
                return scope.TextParameterWidth(nm);
            }
            long? ApplySelectBits(SyntaxNode? selector, long elemW)
            {
                if (elemW <= 0 || selector is null) return null;
                if (selector is BitSelectSyntax) return elemW;
                if (selector is RangeSelectSyntax rs && EvalConst(rs.Right, scope) is long rv)
                {
                    // The start of an indexed part select, as in [i +: 8], may vary.
                    long? size = rs.Kind != SyntaxKind.SimpleRangeSelect ? rv : EvalConst(rs.Left, scope) is long lv ? Math.Abs(lv - rv) + 1 : null;
                    if (size is not long cnt) return null;
                    if (cnt <= 0 || elemW > long.MaxValue / cnt) return null;
                    return cnt * elemW;
                }
                return null;
            }
            if (expr is IdentifierSelectNameSyntax isel)
            {
                if (isel.Selectors.Count == 1)
                {
                    var s0 = isel.Selectors[0].Selector;
                    string idName = isel.Identifier.ValueText;
                    long? elemW = null;
                    if (scope.LookupArrayDims(idName) is ArrayDimInfo ad)
                    {
                        long w = scope.LookupDeclType(idName) is TypeInfo eti ? eti.Width : 1L;
                        for (int di = 1; di < ad.Dims.Length; di++)
                        {
                            long dlen = ad.Dims[di].Length;
                            if (dlen <= 0 || w > long.MaxValue / dlen) { w = 0; break; }
                            w *= dlen;
                        }
                        if (w > 0) elemW = w;
                    }
                    else if (scope.LookupConstArray(idName) is { } ca)
                    {
                        long w = ca.ElemWidth;
                        for (int di = 1; di < ca.Dims.Length; di++)
                        {
                            long dlen = ca.Dims[di].Length;
                            if (dlen <= 0 || w > long.MaxValue / dlen) { w = 0; break; }
                            w *= dlen;
                        }
                        if (w > 0) elemW = w;
                    }
                    else if (scope.LookupDecl(idName)?.ObjectType == UhdmObjectType.StringVar ||
                             scope.LookupDecl(idName) is null && scope.LookupStringParam(idName) is not null && !scope.IsPackedTextParameter(idName))
                    {
                        elemW = 8;
                    }
                    else if (scope.LookupDecl(idName) is { ObjectType: UhdmObjectType.ArrayVar } container)
                    {
                        // An element of a queue, dynamic or associative array has a fixed width, unlike a part of it.
                        elemW = s0 is BitSelectSyntax && !sequenceAxes.ContainsKey(container) &&
                            scope.LookupDeclType(idName) is { AliasKind: null, Width: > 0, VarKind: not UhdmObjectType.StringVar } element ? element.Width : null;
                    }
                    else if (scope.LookupDeclType(idName) is { PackedDims: { Length: > 1 } pd })
                    {
                        long prod = 1;
                        for (int di = 1; di < pd.Length; di++)
                        {
                            long dlen = Math.Abs(pd[di].Left - pd[di].Right) + 1;
                            if (prod > long.MaxValue / dlen) { prod = 0; break; }
                            prod *= dlen;
                        }
                        if (prod > 0) elemW = prod;
                    }
                    else if (scope.LookupDeclType(idName)?.Typespec is { } tts &&
                             packedDimsByTs.TryGetValue(tts, out var pdims) && pdims.Length > 1)
                    {
                        long prod = 1;
                        for (int di = 1; di < pdims.Length; di++)
                        {
                            long dlen = Math.Abs(pdims[di].Left - pdims[di].Right) + 1;
                            if (prod > long.MaxValue / dlen) { prod = 0; break; }
                            prod *= dlen;
                        }
                        if (prod > 0) elemW = prod;
                    }
                    else
                    {
                        elemW = 1L;
                    }
                    if (elemW is long ew) return ApplySelectBits(s0, ew);
                    return null;
                }
            }
            if (expr is ElementSelectExpressionSyntax esel)
            {
                var sel = esel.Select.Selector;
                if (RecordFieldAxis(esel.Left, scope) is { } raxis)
                    return ApplySelectBits(sel, (long)raxis.Width);
                if (esel.Left is MemberAccessExpressionSyntax cma &&
                    cma.Left is IdentifierNameSyntax cid &&
                    scope.LookupDeclType(cid.Identifier.ValueText)?.Typespec?.GetFieldRef("Class_defn") is { } cdefn &&
                    cdefn.GetFieldList("Variables").FirstOrDefault(v => v.Name == cma.Name.ValueText) is { ObjectType: UhdmObjectType.ArrayVar } cvar &&
                    UnwrapRefTypespec(cvar.GetFieldRef("Typespec")) is { ObjectType: UhdmObjectType.ArrayTypespec } cats &&
                    sel is BitSelectSyntax)
                {
                    long ew = TypespecWidth(UnwrapRefTypespec(cats.GetFieldRef("Elem_typespec")));
                    if (ew > 0) return ew;
                }
                if (esel.Left is MemberAccessExpressionSyntax sma &&
                    ResolveExprStructTypespec(sma.Left, scope) is { } sts &&
                    FindStructMemberRange(sts, sma.Name.ValueText) is (_, _, { } rawMts))
                {
                    var mts = UnwrapRefTypespec(rawMts) ?? rawMts;
                    if (mts.ObjectType == UhdmObjectType.ArrayTypespec)
                    {
                        long w = TypespecWidth(UnwrapRefTypespec(mts.GetFieldRef("Elem_typespec")));
                        if (w <= 0) return null;
                        if (mts.GetFieldList("Ranges") is { Count: > 1 } mrs)
                        {
                            for (int ri = 1; ri < mrs.Count; ri++)
                            {
                                long rsz = mrs[ri].GetFieldInt("VpiSize");
                                if (rsz <= 0 || w > long.MaxValue / rsz) return null;
                                w *= rsz;
                            }
                        }
                        return ApplySelectBits(sel, w);
                    }
                    if (packedDimsByTs.TryGetValue(mts, out var pdims) && pdims.Length > 1)
                    {
                        long prod = 1;
                        for (int di = 1; di < pdims.Length; di++)
                        {
                            long dlen = Math.Abs(pdims[di].Left - pdims[di].Right) + 1;
                            if (prod > long.MaxValue / dlen) return null;
                            prod *= dlen;
                        }
                        return ApplySelectBits(sel, prod);
                    }
                    return ApplySelectBits(sel, 1L);
                }
                if (esel.Left is ElementSelectExpressionSyntax inner &&
                    RecordFieldAxis(inner.Left, scope) is not null &&
                    inner.Select.Selector is BitSelectSyntax)
                {
                    return ApplySelectBits(sel, 1L);
                }
                if (esel.Left is MemberAccessExpressionSyntax or ScopedNameSyntax { Separator.Kind: TokenKind.Dot })
                {
                    var path = new List<string>();
                    if (CollectDottedPartsEval(esel.Left, scope, path) && path.Count >= 2 &&
                        InterfaceReceiver(scope, path, path.Count - 1) is { } receiver)
                    {
                        string name = path[^1];
                        if (receiver.DeclTypes.TryGetValue(name, out var signal) &&
                            signal.AliasKind == null && signal.Width > 0)
                        {
                            if (receiver.ArrayDims.TryGetValue(name, out var idims))
                            {
                                long w = signal.Width;
                                for (int di = 1; di < idims.Dims.Length; di++)
                                {
                                    long dlen = idims.Dims[di].Length;
                                    if (dlen <= 0 || w > long.MaxValue / dlen) return null;
                                    w *= dlen;
                                }
                                return ApplySelectBits(sel, w);
                            }
                            if (receiver.Decls.GetValueOrDefault(name)?.ObjectType != UhdmObjectType.ArrayVar)
                            {
                                var rows = signal.PackedDims ?? (signal.Typespec is { } packed ? packedDimsByTs.GetValueOrDefault(packed) : null);
                                long w = 1;
                                for (int di = 1; di < (rows?.Length ?? 0); di++)
                                {
                                    long dlen = Math.Abs(rows![di].Left - rows[di].Right) + 1;
                                    if (w > long.MaxValue / dlen) return null;
                                    w *= dlen;
                                }
                                return ApplySelectBits(sel, w);
                            }
                        }
                    }
                    return null;
                }
                if (esel.Left is IdentifierSelectNameSyntax or ElementSelectExpressionSyntax)
                    return null;
                return ApplySelectBits(sel, 1L);
            }
            if (expr is PrefixUnaryExpressionSyntax pu)
            {
                if (pu.Kind is SyntaxKind.UnaryBitwiseAndExpression or SyntaxKind.UnaryBitwiseNandExpression or
                    SyntaxKind.UnaryBitwiseOrExpression or SyntaxKind.UnaryBitwiseNorExpression or
                    SyntaxKind.UnaryBitwiseXorExpression or SyntaxKind.UnaryBitwiseXnorExpression or
                    SyntaxKind.UnaryLogicalNotExpression)
                    return 1L;
                return EvalBitsOfExpr(pu.Operand, scope);
            }
            if (expr is BinaryExpressionSyntax bin)
            {
                if (bin.Kind is SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or
                    SyntaxKind.CaseEqualityExpression or SyntaxKind.CaseInequalityExpression or
                    SyntaxKind.WildcardEqualityExpression or SyntaxKind.WildcardInequalityExpression or
                    SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression or
                    SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression or
                    SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression or
                    SyntaxKind.LogicalImplicationExpression or SyntaxKind.LogicalEquivalenceExpression)
                    return 1L;
                if (bin.Kind is SyntaxKind.PowerExpression or
                    SyntaxKind.LogicalShiftLeftExpression or SyntaxKind.LogicalShiftRightExpression or
                    SyntaxKind.ArithmeticShiftLeftExpression or SyntaxKind.ArithmeticShiftRightExpression)
                    return EvalBitsOfExpr(bin.Left, scope);
                if (EvalBitsOfExpr(bin.Left, scope) is long lw && lw > 0 &&
                    EvalBitsOfExpr(bin.Right, scope) is long rw && rw > 0)
                    return Math.Max(lw, rw);
            }
            if (expr is ConditionalExpressionSyntax condExpr &&
                EvalBitsOfExpr(condExpr.Left, scope) is long tw && tw > 0 &&
                EvalBitsOfExpr(condExpr.Right, scope) is long fw && fw > 0)
                return Math.Max(tw, fw);
            // A fixed field's width is a property of its declaration. No
            // handle dereference or constructed instance is required by $bits.
            if (expr is MemberAccessExpressionSyntax or ScopedNameSyntax {Separator.Kind:TokenKind.Dot})
            {
                var path=new List<string>();
                bool resolved=CollectDottedPartsEval(expr,scope,path);
                // A type has no runtime storage. Query the same instance
                // used by a typedef import, including an indexed receiver.
                if (resolved && path.Count>=2 &&
                    InterfaceReceiver(scope,path,path.Count-1) is { } receiver)
                {
                    string name=path[^1];
                    if (receiver.Typedefs.TryGetValue(name,out var member) &&
                        member.AliasKind==null && member.Width>0) return member.Width;
                    // A signal's unpacked extent belongs to its declaration
                    // in this specialization, never to the calling scope.
                    if (receiver.DeclTypes.TryGetValue(name,out var signal) &&
                        signal.AliasKind==null && signal.Width>0)
                    {
                        if (receiver.ArrayDims.TryGetValue(name,out var dims))
                            return dims.TotalDepth>0 && signal.Width<=long.MaxValue/dims.TotalDepth
                                ? signal.Width*dims.TotalDepth : null;
                        if (receiver.Decls.GetValueOrDefault(name)?.ObjectType!=UhdmObjectType.ArrayVar)
                            return signal.Width;
                    }
                }
                if (resolved && InterfaceFieldWidth(scope,path) is long fieldWidth) return fieldWidth;
                if (resolved && LaterSignalWidth(scope, path) is long laterWidth) return laterWidth;
                if (resolved && path.Count==2 &&
                    scope.LookupDeclType(path[0])?.Typespec?.GetFieldRef("Class_defn") is { } cls &&
                    cls.GetFieldList("Variables").FirstOrDefault(v=>v.Name==path[1]) is { } field &&
                    field.ObjectType is UhdmObjectType.BitVar or UhdmObjectType.LogicVar or UhdmObjectType.IntVar or
                        UhdmObjectType.IntegerVar or UhdmObjectType.ByteVar or UhdmObjectType.ShortIntVar or UhdmObjectType.LongIntVar &&
                    field.GetFieldInt("VpiSize") is long width && width>0)
                    return width;
            }
            // A type of a class. Its size comes from the specialization that the name selects.
            if (expr is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon } ofClass &&
                NamesClass(ofClass.Left, scope) &&
                ClassMemberType(ofClass, scope, scope.ParameterSource ?? new SourceManager(), emitError: false) is { AliasKind: null, Width: > 0 } classType &&
                classType.VarKind != UhdmObjectType.StringVar) return classType.Width;
            if (expr is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym })
            {
                string pn = pkg.Identifier.ValueText, sn = sym.Identifier.ValueText;
                EnsurePackageElaborated(pn);
                if (pkgTypedefs.TryGetValue(pn, out var tm) && tm.TryGetValue(sn, out var td2)) return td2.Width;
                if (pkgConstArrays.TryGetValue(pn, out var cm) && cm.TryGetValue(sn, out var ca2))
                    return (long)ca2.ElemWidth * ca2.Elems.Length;
                if (pkgWideParams.TryGetValue(pn, out var wm) && wm.TryGetValue(sn, out var wb2)) return wb2.Width;
                if (pkgParams.TryGetValue(pn, out var pm) && pm.ContainsKey(sn)) return 32L;
                return TryEvalConstBits(expr, scope, null, 0, out var scb) ? scb.Width : null;
            }
            if (expr is DataTypeSyntax dt)
            {
                var tmpScope = new ScopeContext { Parent = scope };
                var ti = ResolveDataType(dt, tmpScope, null, new SourceManager());
                if (ti.AliasKind == UhdmVpi.VpiStaticArray)
                {
                    if (ti.AliasDims is { Length: > 0 } adims)
                    {
                        long total = ti.Width;
                        foreach (var (l, r) in adims)
                        {
                            long len = Math.Abs(l - r) + 1;
                            if (total > long.MaxValue / len) return null;
                            total *= len;
                        }
                        return total;
                    }
                    if (ti.AliasRange is (long al, long ar))
                    {
                        long len = Math.Abs(al - ar) + 1;
                        return ti.Width <= long.MaxValue / len ? ti.Width * len : null;
                    }
                    return null;
                }
                if (ti.AliasKind != null) return null;
                return ti.Width;
            }
            if (expr is ParenthesizedExpressionSyntax pe)
                return EvalBitsOfExpr(pe.Expression, scope);
            if (expr is CastExpressionSyntax ce)
            {
                if (EvalConst(ce.Left, scope) is long cw && cw > 0) return cw;
                return EvalBitsOfExpr(ce.Left, scope);
            }
            if (expr is MemberAccessExpressionSyntax ma)
            {
                var parts = new List<string>();
                if (CollectDottedPartsEval(expr, scope, parts) && parts.Count >= 2)
                {
                    string dotted = string.Join('.', parts);
                    if (scope.LookupDeclType(dotted) is TypeInfo dti) return dti.Width;
                    if (TryInterfaceConstant(scope,parts,out var value)) return value.Width;
                    if (scope.TryLookupWideParam(dotted, out var wb)) return wb.Width;
                }
                if (TryResolveStaticQueryAxes(ma, scope, out var maUnpacked, out var maPacked, out long maLeaf) &&
                    maUnpacked.Count > 0)
                {
                    long total = Math.Max(1L, maLeaf);
                    foreach (var (dl, dr) in maPacked)
                    {
                        long len = Math.Abs(dl - dr) + 1;
                        if (len <= 0 || total > long.MaxValue / len) return null;
                        total *= len;
                    }
                    foreach (var (dl, dr) in maUnpacked)
                    {
                        long len = Math.Abs(dl - dr) + 1;
                        if (len <= 0 || total > long.MaxValue / len) return null;
                        total *= len;
                    }
                    return total > 0 ? total : null;
                }
                if (ResolveExprStructTypespec(ma.Left, scope) is { } ts &&
                    FindStructMemberRange(ts, ma.Name.ValueText) is (uint hi, uint lo, _))
                {
                    return (long)(hi - lo + 1);
                }
                // An array behind a virtual interface.
                if (MemberHome(ma, scope) is var (home, member) && home.LookupArrayDims(member) is { TotalDepth: > 0 } extent &&
                    home.LookupDeclType(member) is { AliasKind: null, Width: > 0 } each && each.Width <= long.MaxValue / extent.TotalDepth)
                    return each.Width * extent.TotalDepth;
                return null;
            }
            if (TryResolveStaticQueryAxes(expr, scope, out var bUnpacked, out var bPacked, out long bLeaf))
            {
                long total = Math.Max(1L, bLeaf);
                bool ok = true;
                foreach (var (dl, dr) in bPacked)
                {
                    long len = Math.Abs(dl - dr) + 1;
                    if (len <= 0 || total > long.MaxValue / len) { ok = false; break; }
                    total *= len;
                }
                if (ok)
                {
                    foreach (var (dl, dr) in bUnpacked)
                    {
                        long len = Math.Abs(dl - dr) + 1;
                        if (len <= 0 || total > long.MaxValue / len) { ok = false; break; }
                        total *= len;
                    }
                }
                if (ok && total > 0) return total;
            }
            if (TryEvalConstBits(expr, scope, null, 0, out var cb)) return cb.Width;
            return expr is InvocationExpressionSyntax or SystemNameSyntax ? ResultWidth(expr, scope) : null;
        }

        // A function frame stores bits for arithmetic. Enum operations also
        // need the nominal type, including across a chain of navigation calls.
        private readonly record struct EnumResult(ConstBits Value, TypeInfo? Domain, string? Text=null);

        // An enumeration method whose receiver is a parameter has a constant result.
        private EnumResult? ParameterEnum(ExpressionSyntax expr,ScopeContext scope)
        {
            var root=expr;
            int methods=0;
            while (true)
            {
                if (root is ParenthesizedExpressionSyntax paren) root=paren.Expression;
                else if ((root is InvocationExpressionSyntax call ? call.Left : root) is MemberAccessExpressionSyntax
                    {Name.ValueText:"first" or "last" or "num" or "name" or "next" or "prev"} member)
                {
                    root=member.Left;
                    methods++;
                }
                else break;
            }
            if (methods==0 || root is not IdentifierNameSyntax id ||
                scope.LookupDecl(id.Identifier.ValueText) is not {ObjectType:UhdmObjectType.Parameter} parameter ||
                UnwrapRefTypespec(parameter.GetFieldRef("Typespec")) is not {ObjectType:UhdmObjectType.EnumTypespec} type ||
                EvalConstBits(id,scope,null,0) is not { } value) return null;
            var domain=new TypeInfo {Typespec=type,VarKind=UhdmObjectType.EnumVar,Width=value.Width,IsSigned=value.IsSigned,
                IsTwoState=true};
            var frame=new ConstEvalFrame {EnumTypes=new(StringComparer.Ordinal) {[id.Identifier.ValueText]=domain}};
            frame.Vars[id.Identifier.ValueText]=value;
            return FrameEnum(expr,scope,frame,0);
        }

        private EnumResult? FrameEnum(ExpressionSyntax expr,ScopeContext scope,ConstEvalFrame frame,int depth)
        {
            if (depth>64 || frame.EnumTypes==null) return null;
            if (expr is ParenthesizedExpressionSyntax paren) return FrameEnum(paren.Expression,scope,frame,depth+1);
            if (expr is IdentifierNameSyntax id)
            {
                string key=id.Identifier.ValueText;
                return frame.EnumTypes.TryGetValue(key,out var type) && frame.Vars.TryGetValue(key,out var bits) && IsSet(frame,key)
                    ? new(bits,type) : null;
            }

            var invocation=expr as InvocationExpressionSyntax;
            if ((invocation?.Left ?? expr) is not MemberAccessExpressionSyntax method ||
                FrameEnum(method.Left,scope,frame,depth+1) is not { Domain:{ } domain } receiver ||
                domain.Typespec is not { } ts) return null;
            var labels=ts.GetFieldList("Enum_consts");
            string name=method.Name.ValueText;
            int count=invocation?.Arguments?.Parameters.Count ?? 0;
            if (labels.Count==0 || invocation?.Attributes.Count>0 || count>1 ||
                count!=0 && name is not ("next" or "prev"))
            {
                AddError($"VFE_ENUM_METHOD {ts.File}:{ts.LineNo} invalid constant enum invocation {name}");
                return null;
            }
            if (name=="num") return new(ConstBits.FromI64(labels.Count,32,true),null);
            if (domain.Width is <1 or >64)
            {
                AddError($"VFE_ENUM_METHOD {ts.File}:{ts.LineNo} constant navigation requires a 1..64 bit enum");
                return null;
            }

            ConstBits? At(int index)
            {
                var raw=labels[index].GetFieldString("VpiValue");
                if (!raw.StartsWith("UINT:",StringComparison.Ordinal) ||
                    !long.TryParse(raw.AsSpan(5),NumberStyles.Integer,CultureInfo.InvariantCulture,out var value)) return null;
                return ConstBits.FromI64(value,(uint)domain.Width,domain.IsSigned);
            }

            int pos=name=="first" ? 0 : labels.Count-1;
            if (name is not ("first" or "last"))
            {
                if (name is not ("next" or "prev" or "name")) return null;
                long step=1;
                if (count==1)
                {
                    if (invocation!.Arguments!.Parameters.FirstNode is not OrderedArgumentSyntax argument ||
                        EvalConstBits(UnwrapPropExpr(argument.Expr),scope,frame,depth+1) is not { } amount)
                    {
                        AddError($"VFE_ENUM_METHOD {ts.File}:{ts.LineNo} expected a constant step for {name}");
                        return null;
                    }
                    // The LRM step parameter is an unsigned int. Reduce it
                    // before adding it to the ordinal, including for prev().
                    step=(long)(uint)amount.Resize(32,false).Lo % labels.Count;
                }
                pos=0;
                for (;pos<labels.Count;pos++)
                {
                    if (At(pos) is not { } member) return null;
                    if (member.Lo==receiver.Value.Lo) break;
                }
                if (name=="name") return new(default,null,pos==labels.Count ? "" : labels[pos].Name);
                if (pos==labels.Count)
                {
                    // Invalid two-state codes return the type's default.
                    // Unknown four-state values cannot be represented here.
                    if (domain.IsTwoState) return new(ConstBits.Zero((uint)domain.Width,domain.IsSigned),domain);
                    AddError($"VFE_ENUM_METHOD {ts.File}:{ts.LineNo} unlisted four-state code in {name}");
                    return null;
                }
                pos=(int)((pos+(name=="prev" ? -step : step)+labels.Count)%labels.Count);
            }
            return At(pos) is { } selected ? new(selected,domain) : null;
        }

        // A string value has its own length, including zero. Only publish
        // a result after the whole invocation has completed successfully.
        private string? TryFoldStringResult(InvocationExpressionSyntax call,ScopeContext scope,ConstEvalFrame? caller,int depth)
        {
            if (evalConstDepth>=16 || depth>16) return null;
            evalConstDepth++;
            try
            {
                string? result=null;
                TryFoldConstCall(call,scope,caller,depth,text=>result=text);
                return result;
            }
            finally { evalConstDepth--; }
        }

        private static bool IsStringCall(ExpressionSyntax expr,ScopeContext scope)
        {
            while (expr is ParenthesizedExpressionSyntax p) expr=p.Expression;
            return expr is InvocationExpressionSyntax inv && (inv.Left is SystemNameSyntax sys &&
                sys.SystemIdentifier.ValueText=="$sformatf" || inv.Left is IdentifierNameSyntax fn &&
                scope.LookupFuncDecl(fn.Identifier.ValueText)?.Prototype.ReturnType?.Kind==SyntaxKind.StringType);
        }

        // A few loop iterations can double a string past any memory limit, and appending
        // to a long one copies it every time. Bound both the length of one folded string
        // and the characters one constant function call may copy.
        private const int MaxConstTextChars = 1 << 20;
        private const long MaxConstTextWork = 1L << 28;
        private long constTextWork;

        // Each constant function call has its own step limit, so calls inside a loop multiply.
        // This bounds the steps of one call together with everything it calls.
        private const long MaxNestedConstSteps = 50_000_000;
        private long constStepsTotal;

        // $typename needs declaration types, so parameter binding supplies the
        // owner and source that ordinary constant evaluation does not have.
        private string? EvalParamText(ExpressionSyntax expr, ScopeContext scope, UhdmNode owner, SourceManager sm)
        {
            var call = expr;
            while (call is ParenthesizedExpressionSyntax p) call = p.Expression;
            if (call is InvocationExpressionSyntax { Left: SystemNameSyntax { SystemIdentifier.ValueText: "$typename" } } query)
                return query.Arguments?.Parameters is { Count: 1 } args && args.FirstNode is OrderedArgumentSyntax arg
                    ? ResolveTypenameString(UnwrapPropExpr(arg.Expr), scope, owner, sm) : null;
            var saved = scope.ParameterSource;
            scope.ParameterSource = sm;
            try { return EvalConstString(expr, scope); }
            finally { scope.ParameterSource = saved; }
        }

        private string? EvalConstString(ExpressionSyntax? expr,ScopeContext scope,ConstEvalFrame? frame=null,int depth=0)
        {
            if (expr==null || depth>32) return null;
            if (StoredText(expr, scope, frame, depth) is { } stored) return stored;
            switch (expr)
            {
                case ParenthesizedExpressionSyntax p:
                    return EvalConstString(p.Expression,scope,frame,depth+1);
                case MinTypMaxExpressionSyntax mtm:
                    return EvalConstString(mtm.Typ,scope,frame,depth+1);
                case LiteralExpressionSyntax {Kind:SyntaxKind.StringLiteralExpression} lit:
                    return lit.Literal.ValueText;
                case IdentifierNameSyntax id:
                    string key=id.Identifier.ValueText;
                    if (frame?.Vars.ContainsKey(key)==true) return null;
                    return frame?.Strings?.GetValueOrDefault(key) ?? scope.LookupStringParam(key);
                case ScopedNameSyntax path:
                    return QualifiedText(path,scope,scope.ParameterSource);
                case ConditionalExpressionSyntax cond when cond.Predicate.Conditions.FirstNode is { } predicate:
                    if (frame==null && EvalConst(predicate.Expr,scope) is long value)
                        return EvalConstString(value!=0 ? cond.Left : cond.Right,scope,null,depth+1);
                    return EvalConstBits(predicate.Expr,scope,frame,depth+1) is { } test
                        ? EvalConstString(test.IsNonZero ? cond.Left : cond.Right,scope,frame,depth+1) : null;
                case InvocationExpressionSyntax call when IsStringCall(call,scope):
                    return call.Left is SystemNameSyntax
                        ? FormatConstText(call,scope,frame,depth+1)
                        : TryFoldStringResult(call,scope,frame,depth+1);
                case ConcatenationExpressionSyntax concat:
                {
                    var sb = new StringBuilder();
                    foreach (var item in concat.Expressions.Nodes)
                    {
                        if (EvalConstString(item, scope, frame, depth + 1) is not string part ||
                            part.Length > MaxConstTextChars - sb.Length) return null;
                        sb.Append(part);
                    }
                    constTextWork += sb.Length;
                    return sb.ToString();
                }
                default:
                    return (frame?.EnumTypes!=null ? FrameEnum(expr,scope,frame,depth+1) : ParameterEnum(expr,scope))?.Text;
            }
        }

        private double? EvalConstReal(ExpressionSyntax? expr, ScopeContext scope, int depth = 0, Dictionary<string, double>? realLocals = null, ConstEvalFrame? frame = null)
        {
            if (expr is null || depth > 32) return null;
            if (StoredReal(expr, scope, frame, depth) is { } stored) return stored;
            switch (expr)
            {
                case ParenthesizedExpressionSyntax p:
                    return EvalConstReal(p.Expression, scope, depth + 1, realLocals, frame);
                case MinTypMaxExpressionSyntax mtm:
                    return EvalConstReal(mtm.Typ, scope, depth + 1, realLocals, frame);
                case LiteralExpressionSyntax { Kind: SyntaxKind.RealLiteralExpression } rlit:
                    return rlit.Literal.RealValue is double rv && double.IsFinite(rv) ? rv : null;
                case LiteralExpressionSyntax { Kind: SyntaxKind.TimeLiteralExpression } tlit:
                    return EvalTimeLiteral(tlit.Literal, scope);
                case IdentifierNameSyntax id:
                {
                    string nm = id.Identifier.ValueText;
                    if (realLocals is not null && realLocals.TryGetValue(nm, out double lv)) return lv;
                    return scope.LookupRealParam(nm);
                }
                case ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Right: IdentifierNameSyntax constant } path:
                {
                    if (path.Left is IdentifierNameSyntax owner && scope.LookupTypedef(owner.Identifier.ValueText) is null)
                    {
                        if (owner.Identifier.ValueText == "$unit") return rootScope.LookupRealParam(constant.Identifier.ValueText);
                        EnsurePackageElaborated(owner.Identifier.ValueText);
                        return pkgRealParams.TryGetValue(owner.Identifier.ValueText, out var numbers) && numbers.TryGetValue(constant.Identifier.ValueText, out double held) ? held : null;
                    }
                    if (scope.ParameterSource is not { } source) return null;
                    for (var holder = ClassReceiver(path, scope, source); holder is not null; holder = BaseClass(holder))
                    {
                        PopulateLocalClass(holder);
                        if (!classEnvironments.TryGetValue(holder, out var body)) return null;
                        if (body.RealParams.TryGetValue(constant.Identifier.ValueText, out double value)) return value;
                        if (body.Decls.ContainsKey(constant.Identifier.ValueText) || body.Params.ContainsKey(constant.Identifier.ValueText)) return null;
                    }
                    return null;
                }
                case MemberAccessExpressionSyntax mae:
                {
                    var parts = new List<string>();
                    if (CollectDottedParts(mae, parts) && parts.Count >= 2)
                    {
                        ScopeContext? cur = scope;
                        for (int i = 0; i < parts.Count - 1 && cur is not null; i++)
                        {
                            if (cur.ChildScopes.TryGetValue(parts[i], out var next)) cur = next;
                            else { cur = null; break; }
                        }
                        if (cur is not null && cur.RealParams.TryGetValue(parts[^1], out double hrv))
                            return hrv;
                    }
                    return null;
                }
                case PrefixUnaryExpressionSyntax pu when pu.Kind is SyntaxKind.UnaryPlusExpression or SyntaxKind.UnaryMinusExpression:
                    return EvalConstReal(pu.Operand, scope, depth + 1, realLocals, frame) is double uv
                        ? (pu.Kind == SyntaxKind.UnaryMinusExpression ? -uv : uv)
                        : null;
                case ConditionalExpressionSyntax cond:
                {
                    var c0 = cond.Predicate.Conditions.FirstNode;
                    if (c0 is not { MatchesClause: null } || cond.Predicate.Conditions.Count != 1 || !TryEvalConstRealBool(c0.Expr, scope, depth + 1, realLocals, frame, out bool btake))
                        return null;
                    double? lr = EvalConstReal(cond.Left, scope, depth + 1, realLocals, frame);
                    double? rr = EvalConstReal(cond.Right, scope, depth + 1, realLocals, frame);
                    if (lr is null && rr is null) return null;
                    if ((btake ? lr : rr) is double ar) return ar;
                    ExpressionSyntax arm = btake ? cond.Left : cond.Right;
                    if (EvalConstBits(arm, scope, frame, depth + 1) is ConstBits ab) return ab.ToDouble();
                    return EvalConst(arm, scope) is long al ? al : null;
                }
                case CastExpressionSyntax castE:
                {
                    if (CastType(castE.Left, scope) is { Kind: SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType } cdt)
                    {
                        double? val = EvalConstReal(castE.Right.Expression, scope, depth + 1, realLocals, frame)
                            ?? (EvalConstBits(castE.Right.Expression, scope, frame, depth + 1) is ConstBits cb
                                ? cb.ToDouble()
                                : (EvalConst(castE.Right.Expression, scope) is long li ? (double)li : null));
                        if (val is not double dv || !double.IsFinite(dv)) return null;
                        return cdt.Kind == SyntaxKind.ShortRealType ? (float)dv : dv;
                    }
                    return null;
                }
                case BinaryExpressionSyntax bin:
                {
                    double? rl = EvalConstReal(bin.Left, scope, depth + 1, realLocals, frame);
                    double? rr = EvalConstReal(bin.Right, scope, depth + 1, realLocals, frame);
                    if (rl is null && rr is null) return null;
                    double? lv = rl ?? (EvalConstBits(bin.Left, scope, frame, depth + 1) is ConstBits lcb
                        ? lcb.ToDouble()
                        : (EvalConst(bin.Left, scope) is long li ? (double)li : null));
                    double? rv2 = rr ?? (EvalConstBits(bin.Right, scope, frame, depth + 1) is ConstBits rcb
                        ? rcb.ToDouble()
                        : (EvalConst(bin.Right, scope) is long ri ? (double)ri : null));
                    if (lv is null || rv2 is null) return null;
                    double res = bin.Kind switch
                    {
                        SyntaxKind.AddExpression => lv.Value + rv2.Value,
                        SyntaxKind.SubtractExpression => lv.Value - rv2.Value,
                        SyntaxKind.MultiplyExpression => lv.Value * rv2.Value,
                        SyntaxKind.DivideExpression when rv2.Value != 0.0 => lv.Value / rv2.Value,
                        SyntaxKind.PowerExpression => Math.Pow(lv.Value, rv2.Value),
                        _ => double.NaN
                    };
                    return double.IsFinite(res) ? res : null;
                }
                case InvocationExpressionSyntax inv:
                {
                    if (inv.Left is SystemNameSyntax sysSn)
                    {
                        string sfn = sysSn.SystemIdentifier.ValueText;
                        var arg0 = inv.Arguments?.Parameters.FirstNode;
                        var inner0 = arg0 is OrderedArgumentSyntax oa ? UnwrapPropExpr(oa.Expr) : null;
                        if (inner0 is not null)
                        {
                            if (sfn == "$itor")
                            {
                                if (EvalConstBits(inner0, scope, frame, depth + 1) is ConstBits ib)
                                    return ib.ToDouble();
                                return EvalConst(inner0, scope) is long il ? il : null;
                            }
                            if (sfn == "$bitstoreal" && EvalConstBits(inner0, scope, frame, depth + 1) is ConstBits bb)
                            {
                                double br = BitConverter.UInt64BitsToDouble(bb.ToU64());
                                return double.IsFinite(br) ? br : null;
                            }
                            // IEEE 1800-2023 20.8.2. An integral argument is converted to real.
                            double? Argument(ExpressionSyntax? value) => value is null ? null :
                                EvalConstReal(value, scope, depth + 1, realLocals, frame)
                                    ?? (EvalConstBits(value, scope, frame, depth + 1) is ConstBits ab ? ab.ToDouble() : null);
                            if (sfn is "$min" or "$max" or "$pow" or "$atan2" or "$hypot")
                            {
                                if (inv.Arguments!.Parameters.Nodes.Count() != 2) return null;
                                var arg1 = inv.Arguments!.Parameters.Nodes.ElementAtOrDefault(1) is OrderedArgumentSyntax second ? UnwrapPropExpr(second.Expr) : null;
                                if (Argument(inner0) is not double x || Argument(arg1) is not double y) return null;
                                double pair = sfn switch { "$min" => x < y ? x : y, "$max" => x > y ? x : y,
                                    "$pow" => Math.Pow(x, y), "$atan2" => Math.Atan2(x, y), _ => Hypotenuse(x, y) };
                                return double.IsFinite(pair) ? pair : null;
                            }
                            if (sfn == "$abs" && inv.Arguments!.Parameters.Nodes.Count() != 1) return null;
                            if (RealFunction(sfn) is { } apply && Argument(inner0) is double operand)
                            {
                                double folded = apply(operand);
                                return double.IsFinite(folded) ? folded : null;
                            }
                        }
                        return null;
                    }
                    return TryFoldConstRealCall(inv, scope, frame, depth + 1, realLocals);
                }
                default:
                    return null;
            }
        }

        // Scaling keeps large sides from overflowing when they are squared.
        private static double Hypotenuse(double x, double y)
        {
            double large = Math.Max(Math.Abs(x), Math.Abs(y)), small = Math.Min(Math.Abs(x), Math.Abs(y));
            return large == 0.0 ? 0.0 : large * Math.Sqrt(1.0 + small / large * (small / large));
        }

        private static Func<double, double>? RealFunction(string name) => name switch
        {
            "$abs" => Math.Abs, "$floor" => Math.Floor, "$ceil" => Math.Ceiling, "$sqrt" => Math.Sqrt,
            "$ln" => Math.Log, "$log10" => Math.Log10, "$exp" => Math.Exp,
            "$sin" => Math.Sin, "$cos" => Math.Cos, "$tan" => Math.Tan,
            "$asin" => Math.Asin, "$acos" => Math.Acos, "$atan" => Math.Atan,
            "$sinh" => Math.Sinh, "$cosh" => Math.Cosh, "$tanh" => Math.Tanh,
            "$asinh" => Math.Asinh, "$acosh" => Math.Acosh, "$atanh" => Math.Atanh,
            _ => null,
        };

        private bool TryEvalConstRealBool(ExpressionSyntax e, ScopeContext scope, int depth, Dictionary<string, double>? realLocals, ConstEvalFrame? frame, out bool truth)
        {
            truth = false;
            if (depth > 64) return false;
            while (e is ParenthesizedExpressionSyntax pe) e = pe.Expression;
            if (e is PrefixUnaryExpressionSyntax { Kind: SyntaxKind.UnaryLogicalNotExpression } notE)
            {
                if (!TryEvalConstRealBool(notE.Operand, scope, depth + 1, realLocals, frame, out bool inner)) return false;
                truth = !inner;
                return true;
            }
            if (e is BinaryExpressionSyntax logBin && logBin.Kind is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression)
            {
                if (!TryEvalConstRealBool(logBin.Left, scope, depth + 1, realLocals, frame, out bool lb)) return false;
                if (logBin.Kind == SyntaxKind.LogicalAndExpression)
                {
                    if (!lb) { truth = false; return true; }
                    return TryEvalConstRealBool(logBin.Right, scope, depth + 1, realLocals, frame, out truth);
                }
                if (lb) { truth = true; return true; }
                return TryEvalConstRealBool(logBin.Right, scope, depth + 1, realLocals, frame, out truth);
            }
            if (e is BinaryExpressionSyntax bin &&
                bin.Kind is SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression
                    or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression
                    or SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression)
            {
                double? rl = EvalConstReal(bin.Left, scope, depth + 1, realLocals, frame);
                double? rr = EvalConstReal(bin.Right, scope, depth + 1, realLocals, frame);
                if (rl is not null || rr is not null)
                {
                    double? lv = rl ?? (EvalConstBits(bin.Left, scope, frame, depth + 1) is ConstBits lcb
                        ? RealOf(in lcb)
                        : (EvalConst(bin.Left, scope) is long li ? li : null));
                    double? rv = rr ?? (EvalConstBits(bin.Right, scope, frame, depth + 1) is ConstBits rcb
                        ? RealOf(in rcb)
                        : (EvalConst(bin.Right, scope) is long ri ? ri : null));
                    if (lv is not double dl || rv is not double dr) return false;
                    truth = bin.Kind switch
                    {
                        SyntaxKind.LessThanExpression => dl < dr,
                        SyntaxKind.LessThanEqualExpression => dl <= dr,
                        SyntaxKind.GreaterThanExpression => dl > dr,
                        SyntaxKind.GreaterThanEqualExpression => dl >= dr,
                        SyntaxKind.EqualityExpression => dl == dr,
                        SyntaxKind.InequalityExpression => dl != dr,
                        _ => false,
                    };
                    return true;
                }
            }
            if (EvalConstReal(e, scope, depth + 1, realLocals, frame) is double rd) { truth = rd != 0.0; return true; }
            if (EvalConstBits(e, scope, frame, depth + 1) is ConstBits bcb) { truth = IsTrue(in bcb); return true; }
            if (EvalConst(e, scope) is long cl) { truth = cl != 0; return true; }
            return false;
        }

        private double? TryFoldConstRealCall(InvocationExpressionSyntax inv, ScopeContext scope, ConstEvalFrame? frame, int depth, Dictionary<string, double>? callerReals)
        {
            if (depth > 64 || constCallDepth >= 64) return null;
            var fdecl = CalledFunction(inv.Left, scope, out var fnOuter);
            if (fdecl is null || fdecl.Kind != SyntaxKind.FunctionDeclaration) return null;
            var returned = fdecl.Prototype.ReturnType is { } written ? BasicType(written, fnOuter) : null;
            if (returned?.Kind is not (SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType))
                return null;
            bool isShort = returned.Kind == SyntaxKind.ShortRealType;
            string fname = ExtractNameText(fdecl.Prototype.Name);

            var formals = new List<(string Name, DataTypeSyntax? Dt, ExpressionSyntax? Default)>();
            var nonAnsiRefinements = new Dictionary<string, DataTypeSyntax>(StringComparer.Ordinal);
            if (fdecl.Prototype.PortList is not null)
            {
                DataTypeSyntax? lastDt = null;
                foreach (var pb in fdecl.Prototype.PortList.Ports.Nodes)
                {
                    if (pb is FunctionPortSyntax { Declarator: { } decl } fp)
                    {
                        if (fp.Direction.Kind is TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword)
                            return null;
                        bool isPlainImplicit = fp.DataType is null ||
                            (fp.DataType is ImplicitTypeSyntax imp && imp.Dimensions.Items.Length == 0 && imp.Signing.IsEmpty);
                        var effDt = isPlainImplicit && formals.Count > 0 ? lastDt : fp.DataType;
                        lastDt = effDt;
                        formals.Add((decl.Name.ValueText, effDt, decl.Initializer?.Expr));
                    }
                }
            }
            else
            {
                foreach (var item in fdecl.Items.Items)
                {
                    if (item is PortDeclarationSyntax pd)
                    {
                        if (pd.Header is VariablePortHeaderSyntax { Direction.Kind: TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword }
                            or NetPortHeaderSyntax { Direction.Kind: TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword })
                            return null;
                        DataTypeSyntax? dt = pd.Header is VariablePortHeaderSyntax vph ? vph.DataType
                            : pd.Header is NetPortHeaderSyntax nph ? nph.DataType : null;
                        foreach (var decl in pd.Declarators.Nodes)
                            formals.Add((decl.Name.ValueText, dt, decl.Initializer?.Expr));
                    }
                    else if (item is DataDeclarationSyntax dd)
                    {
                        foreach (var decl in dd.Declarators.Nodes)
                            nonAnsiRefinements[decl.Name.ValueText] = dd.Type;
                    }
                }
            }

            var boundExpr = new ExpressionSyntax?[formals.Count];
            var boundAssigned = new bool[formals.Count];
            if (inv.Arguments is not null)
            {
                int posIdx = 0;
                bool sawNamed = false;
                foreach (var a in inv.Arguments.Parameters.Nodes)
                {
                    switch (a)
                    {
                        case OrderedArgumentSyntax oa:
                            if (sawNamed || posIdx >= formals.Count) return null;
                            boundExpr[posIdx] = UnwrapPropExpr(oa.Expr);
                            if (boundExpr[posIdx] is null) return null;
                            boundAssigned[posIdx++] = true;
                            break;
                        case NamedArgumentSyntax na:
                            sawNamed = true;
                            int idx = formals.FindIndex(f => f.Name == na.Name.ValueText);
                            if (idx < 0 || boundAssigned[idx]) return null;
                            boundAssigned[idx] = true;
                            boundExpr[idx] = UnwrapPropExpr(na.Expr);
                            break;
                        default:
                            return null;
                    }
                }
            }

            var fnFrame = new ConstEvalFrame();
            var rlocals = new Dictionary<string, double>(StringComparer.Ordinal) { [fname] = 0.0 };
            for (int i = 0; i < formals.Count; i++)
            {
                var (pname, pdt, pdef) = formals[i];
                if ((pdt is null || (pdt is ImplicitTypeSyntax imp && imp.Dimensions.Items.Length == 0 && imp.Signing.IsEmpty)) &&
                    nonAnsiRefinements.TryGetValue(pname, out var refinedDt))
                    pdt = refinedDt;
                if (pdt is not null) pdt = BasicType(pdt, fnOuter);
                var aexpr = boundExpr[i] ?? pdef;
                if (aexpr is null) return null;
                var evalScope = boundExpr[i] is not null ? scope : fnOuter;
                var evalFrame = boundExpr[i] is not null ? frame : null;
                var evalReals = boundExpr[i] is not null ? callerReals : null;
                if (pdt?.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType)
                {
                    double? argR = EvalConstReal(aexpr, evalScope, depth + 1, evalReals, evalFrame)
                        ?? (EvalConstBits(aexpr, evalScope, evalFrame, depth + 1) is ConstBits acb
                            ? (acb.IsSigned ? acb.ToI64() : acb.ToU64())
                            : (EvalConst(aexpr, evalScope) is long ali ? ali : null));
                    if (argR is not double drv || !double.IsFinite(drv)) return null;
                    rlocals[pname] = pdt.Kind == SyntaxKind.ShortRealType ? (float)drv : drv;
                }
                else
                {
                    var (pw, ps) = ResolveTypeWidthConst(pdt, fnOuter);
                    if (EvalConstBits(aexpr, evalScope, evalFrame, depth + 1) is not ConstBits av) return null;
                    fnFrame.Vars[pname] = av.Resize(pw, ps);
                }
            }

            double? EvalRealExpr(ExpressionSyntax e) =>
                EvalConstReal(e, fnOuter, depth + 1, rlocals, fnFrame)
                ?? (EvalConstBits(e, fnOuter, fnFrame, depth + 1) is ConstBits cb
                    ? (cb.IsSigned ? cb.ToI64() : cb.ToU64())
                    : null);

            double? retVal = null;
            bool aborted = false;
            ConstFlow ExecReal(SyntaxNode? item)
            {
                if (item is null) return ConstFlow.Normal;
                switch (item)
                {
                    case PortDeclarationSyntax:
                        return ConstFlow.Normal;
                    case DataDeclarationSyntax dd:
                        var written = BasicType(dd.Type, fnOuter);
                        foreach (var d in dd.Declarators.Nodes)
                        {
                            string vn = d.Name.ValueText;
                            if (rlocals.ContainsKey(vn) || fnFrame.Vars.ContainsKey(vn)) continue;
                            if (written.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType)
                            {
                                double iv = d.Initializer?.Expr is { } ie ? (EvalRealExpr(ie) ?? double.NaN) : 0.0;
                                if (!double.IsFinite(iv)) { aborted = true; return ConstFlow.Abort; }
                                rlocals[vn] = written.Kind == SyntaxKind.ShortRealType ? (float)iv : iv;
                            }
                            else
                            {
                                var (vw, vs) = ResolveTypeWidthConst(dd.Type, fnOuter);
                                if (dd.Type is { } declared) (fnFrame.DeclaredTypes ??= new(StringComparer.Ordinal))[vn] = declared;
                                var iv = d.Initializer?.Expr is { } ie ? EvalConstBits(ie, fnOuter, fnFrame, depth + 1, vw) : StartValue(fnFrame, vn, fnOuter, vw, vs);
                                if (iv is not ConstBits cb) { aborted = true; return ConstFlow.Abort; }
                                fnFrame.Vars[vn] = cb.Resize(vw, vs);
                            }
                        }
                        return ConstFlow.Normal;
                    case PackageImportDeclarationSyntax import:
                        fnOuter = new ScopeContext { Parent = fnOuter };
                        Import(import, fnOuter);
                        return ConstFlow.Normal;
                    case BlockStatementSyntax blk:
                    {
                        var outside = fnOuter;
                        var flow = ConstFlow.Normal;
                        foreach (var sub in blk.Items.Items)
                            if ((flow = ExecReal(sub)) != ConstFlow.Normal) break;
                        fnOuter = outside;
                        return flow;
                    }
                    case ReturnStatementSyntax rs:
                        if (rs.ReturnValue is not null)
                        {
                            if (EvalRealExpr(rs.ReturnValue) is not double rv || !double.IsFinite(rv)) { aborted = true; return ConstFlow.Abort; }
                            retVal = rv;
                        }
                        else retVal = rlocals[fname];
                        return ConstFlow.Return;
                    case ConditionalStatementSyntax cs:
                    {
                        var c0 = cs.Predicate.Conditions.FirstNode;
                        if (c0 is not { MatchesClause: null } || cs.Predicate.Conditions.Count != 1 || !TryEvalConstRealBool(c0.Expr, fnOuter, depth + 1, rlocals, fnFrame, out bool truth)) { aborted = true; return ConstFlow.Abort; }
                        return truth ? ExecReal(cs.Statement) : (cs.ElseClause?.Clause is { } ec ? ExecReal(ec) : ConstFlow.Normal);
                    }
                    case ExpressionStatementSyntax es when es.Expr is BinaryExpressionSyntax { Kind: SyntaxKind.AssignmentExpression, Left: IdentifierNameSyntax lhsId } assign:
                    {
                        string ln = lhsId.Identifier.ValueText;
                        if (rlocals.ContainsKey(ln))
                        {
                            if (EvalRealExpr(assign.Right) is not double rv || !double.IsFinite(rv)) { aborted = true; return ConstFlow.Abort; }
                            rlocals[ln] = rv;
                            return ConstFlow.Normal;
                        }
                        if (fnFrame.Vars.TryGetValue(ln, out var cur))
                        {
                            if (EvalConstBits(assign.Right, fnOuter, fnFrame, depth + 1, cur.Width) is not ConstBits cv) { aborted = true; return ConstFlow.Abort; }
                            fnFrame.Vars[ln] = cv.Resize(cur.Width, cur.IsSigned);
                            fnFrame.Unset?.Remove(ln);
                            return ConstFlow.Normal;
                        }
                        aborted = true;
                        return ConstFlow.Abort;
                    }
                    default:
                        aborted = true;
                        return ConstFlow.Abort;
                }
            }

            constCallDepth++;
            try
            {
                foreach (var item in fdecl.Items.Items)
                {
                    var fl = ExecReal(item);
                    if (fl == ConstFlow.Abort) return null;
                    if (fl == ConstFlow.Return) break;
                }
                if (aborted) return null;
                double res = retVal ?? rlocals[fname];
                if (!double.IsFinite(res)) return null;
                return isShort ? (float)res : res;
            }
            finally
            {
                constCallDepth--;
            }
        }

        private bool TryCompareTypeRefs(ExpressionSyntax lhs, ExpressionSyntax rhs, ScopeContext scope, out bool equal)
        {
            equal = false;
            static ExpressionSyntax Unwrap(ExpressionSyntax e)
            {
                while (e is ParenthesizedExpressionSyntax pe) e = pe.Expression;
                return e;
            }
            var l = Unwrap(lhs);
            var r = Unwrap(rhs);
            if (l is not TypeReferenceSyntax ltr || r is not TypeReferenceSyntax rtr)
                return false;
            var owner = scope.ScopeNode;
            var sm = new SourceManager();
            TypeInfo? ResolveOne(TypeReferenceSyntax tr) => tr.Expr is DataTypeSyntax dt
                ? ResolveDataType(dt, scope, owner, sm)
                : TryInferExprType(tr.Expr, scope, owner, sm);
            if (ResolveOne(ltr) is not { } lt || ResolveOne(rtr) is not { } rt)
                return false;
            equal = TypesMatch(lt, rt);
            return true;
        }

        private static bool TypesMatch(TypeInfo a, TypeInfo b)
        {
            if (a.VarKind != b.VarKind || a.IsSigned != b.IsSigned || a.IsTwoState != b.IsTwoState || a.Width != b.Width)
                return false;
            if (a.VarKind is UhdmObjectType.RealVar or UhdmObjectType.ShortRealVar or UhdmObjectType.StringVar or UhdmObjectType.ChandleVar)
                return true;
            if (a.VarKind is UhdmObjectType.StructVar or UhdmObjectType.UnionVar or UhdmObjectType.EnumVar or UhdmObjectType.ClassVar)
            {
                var ta = UnwrapRefTypespec(a.Typespec);
                var tb = UnwrapRefTypespec(b.Typespec);
                return ta is not null && ReferenceEquals(ta, tb);
            }
            static (long L, long R)[] NormPacked(TypeInfo t)
            {
                if (t.PackedDims is { Length: > 0 } p) return p;
                if (t.HasExplicitRange) return [(t.Left, t.Right)];
                return t.Width > 1 ? [(t.Width - 1, 0)] : [];
            }
            var pa = NormPacked(a);
            var pb = NormPacked(b);
            if (pa.Length != pb.Length) return false;
            for (int i = 0; i < pa.Length; i++)
                if (pa[i].L != pb[i].L || pa[i].R != pb[i].R) return false;
            if (a.AliasKind != b.AliasKind || a.AliasRange != b.AliasRange) return false;
            return true;
        }

        /// <summary>The label that an enumeration gives to a value. Null for other types, and for a value without a label.</summary>
        private static string? LabelOf(UhdmNode? type, in ConstBits value)
        {
            type = UnwrapRefTypespec(type);
            if (type?.ObjectType != UhdmObjectType.EnumTypespec || value.Width is < 1 or > 64) return null;
            ulong mask = ulong.MaxValue >> (int)(64 - value.Width), wanted = value.ToU64() & mask;
            foreach (var label in type.GetFieldList("Enum_consts"))
                if (label.GetFieldString("VpiValue") is { } text && text.StartsWith("UINT:", StringComparison.Ordinal) &&
                    long.TryParse(text.AsSpan(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out long number) && ((ulong)number & mask) == wanted)
                    return label.Name;
            return null;
        }

        /// <summary>The enumeration that a constant expression has: a label, a parameter, a local variable, a cast or a call.</summary>
        private UhdmNode? ConstantEnum(ExpressionSyntax value, ScopeContext scope, ConstEvalFrame? frame)
        {
            switch (StripParens(value))
            {
                case IdentifierNameSyntax { Identifier.ValueText: var name }:
                    if (frame is not null && frame.Vars.ContainsKey(name)) return frame.EnumTypes is { } known && known.TryGetValue(name, out var local) ? local.Typespec : null;
                    return scope.LookupDecl(name) is { ObjectType: UhdmObjectType.Parameter } parameter ? parameter.GetFieldRef("Typespec")
                        : scope.LookupEnum(name)?.Node.Parent;
                case ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax package, Right: IdentifierNameSyntax member }:
                    EnsurePackageElaborated(package.Identifier.ValueText);
                    if (pkgEnums.TryGetValue(package.Identifier.ValueText, out var labels) && labels.TryGetValue(member.Identifier.ValueText, out var label))
                        return label.Node.Parent;
                    return pkgDeclTypes.TryGetValue(package.Identifier.ValueText, out var types) && types.TryGetValue(member.Identifier.ValueText, out var type)
                        ? type.Typespec : null;
                case CastExpressionSyntax { Left: NamedTypeSyntax target }: return NamedType(target, scope)?.Typespec;
                case CastExpressionSyntax { Left: IdentifierNameSyntax target }: return scope.LookupTypedef(target.Identifier.ValueText)?.Typespec;
                case InvocationExpressionSyntax call: return CalledEnum(call, scope);
                default: return null;
            }
        }

        // Constant subset of $sformatf. Require exact argument consumption
        // and preserve the operand width when computing decimal padding.
        private string? FormatConstText(InvocationExpressionSyntax call,ScopeContext scope,ConstEvalFrame? frame,int depth)
        {
            if (call.Arguments==null) return null;
            List<ExpressionSyntax> operands=[];
            foreach (var arg in call.Arguments.Parameters.Nodes)
            {
                if (arg is not OrderedArgumentSyntax oa || UnwrapPropExpr(oa.Expr) is not { } operand) return null;
                operands.Add(operand);
            }
            return FormatConstText(operands,scope,frame,depth);
        }

        private string? FormatConstText(List<ExpressionSyntax> operands,ScopeContext scope,ConstEvalFrame? frame,int depth,
            bool scopeNames=false)
        {
            const int MaxChars=MaxConstTextChars;
            if (operands.Count==0 || EvalConstString(operands[0],scope,frame,depth) is not string format ||
                format.Length>MaxChars) return null;
            var output=new StringBuilder();
            int next=1;
            for (int i=0;i<format.Length;i++)
            {
                if (output.Length>=MaxChars) return null;
                if (format[i]!='%') { output.Append(format[i]); continue; }
                if (++i==format.Length) return null;
                if (format[i]=='%') { output.Append('%'); continue; }
                if (scopeNames && format[i] is ('m' or 'M')) { output.Append(scope.HierPath); continue; }
                // An optional width, as in %5d, %-8s or %0h. A zero before more digits is left to the simulation.
                bool left=format[i]=='-';
                if (left && ++i==format.Length) return null;
                int first=i;
                while (i<format.Length && char.IsAsciiDigit(format[i])) i++;
                if (i==format.Length || i-first>4 || i-first>1 && format[first]=='0' || left && i==first || next==operands.Count) return null;
                bool minimal=i>first;
                int field=minimal ? int.Parse(format.AsSpan(first,i-first),CultureInfo.InvariantCulture) : 0;
                var arg=operands[next++];
                bool Append(string text,char fill=' ')
                {
                    text=left ? text.PadRight(field) : text.PadLeft(field,fill);
                    if (text.Length>MaxChars-output.Length) return false;
                    output.Append(text);
                    return true;
                }
                if (format[i] is 's' or 'S')
                {
                    if (EvalConstString(arg,scope,frame,depth) is not string text || !Append(text)) return null;
                }
                else if (format[i] is 'd' or 'D' && EvalConstBits(arg,scope,frame,depth) is {Width:>0 and <=64} bits)
                {
                    var culture=CultureInfo.InvariantCulture;
                    string digits=bits.IsSigned ? bits.ToI64().ToString(culture) : bits.ToU64().ToString(culture);
                    if (!minimal)
                    {
                        int width=(int)bits.Width;
                        ulong limit=bits.IsSigned ? 1UL<<(width-1) : ulong.MaxValue>>(64-width);
                        digits=digits.PadLeft(limit.ToString(culture).Length+(bits.IsSigned ? 1 : 0));
                    }
                    if (!Append(digits)) return null;
                }
                else if (char.ToLowerInvariant(format[i]) is 'b' or 'o' or 'h' or 'x' && StripParens(arg).Kind!=SyntaxKind.StringLiteralExpression &&
                    EvalConstBits(arg,scope,frame,depth) is {Width:>0} pattern)
                {
                    int digit=char.ToLowerInvariant(format[i]) switch { 'b' => 1, 'o' => 3, _ => 4 };
                    int count=(int)((pattern.Width+digit-1)/digit);
                    if (count>MaxChars-output.Length) return null;
                    var digits=new char[count];
                    for (int k=0;k<count;k++)
                    {
                        int value=0;
                        for (int b=0;b<digit && k*digit+b<pattern.Width;b++)
                            if (pattern.GetBit((uint)(k*digit+b))) value|=1<<b;
                        digits[count-1-k]="0123456789abcdef"[value];
                    }
                    string text=new(digits);
                    if (minimal) text=text.TrimStart('0') is { Length:>0 } shorter ? shorter : "0";
                    if (!Append(text,left ? ' ' : '0')) return null;
                }
                else if (format[i]=='p')
                {
                    var culture = CultureInfo.InvariantCulture;
                    if (EvalConstString(arg, scope, frame, depth) is string stext)
                    {
                        string quoted = "\"" + stext + "\"";
                        if (quoted.Length > MaxChars - output.Length) return null;
                        output.Append(quoted);
                    }
                    else if (arg is IdentifierNameSyntax fpId && scope.LookupFormatParam(fpId.Identifier.ValueText) is string fptext)
                    {
                        if (fptext.Length > MaxChars - output.Length) return null;
                        output.Append(fptext);
                    }
                    else if (arg is IdentifierNameSyntax arrId && scope.LookupConstArray(arrId.Identifier.ValueText) is { } carr)
                    {
                        // Every dimension has braces of its own. The elements are in declaration order.
                        List<long> spans = [carr.Elems.Length];
                        foreach (var dim in carr.Dims.Skip(1).Reverse())
                            spans.Insert(1, (spans.Count > 1 ? spans[1] : 1) * (Math.Abs(dim.Left - dim.Right) + 1));
                        if (spans.Any(span => span <= 0 || carr.Elems.Length % span != 0)) return null;
                        for (int idx = 0; idx < carr.Elems.Length; idx++)
                        {
                            if (idx > 0) output.Append(", ");
                            foreach (long span in spans) if (idx % span == 0) output.Append("'{");
                            output.Append("'h").Append(carr.Elems[idx].ToHexString());
                            foreach (long span in spans) if ((idx + 1) % span == 0) output.Append('}');
                            if (output.Length >= MaxChars) return null;
                        }
                    }
                    else if (arg is IdentifierNameSyntax stId &&
                        UnwrapToStructTypespec(scope.LookupDecl(stId.Identifier.ValueText)?.GetFieldRef("Typespec")) is { } structTs &&
                        structTs.GetFieldList("Members") is { Count: > 0 } members &&
                        members.All(m => m.Name.Length > 0 && scope.TryLookupWideParam(stId.Identifier.ValueText + "." + m.Name, out _)))
                    {
                        output.Append("'{");
                        for (int mi = 0; mi < members.Count; mi++)
                        {
                            if (mi > 0) output.Append(", ");
                            string mn = members[mi].Name;
                            scope.TryLookupWideParam(stId.Identifier.ValueText + "." + mn, out var fbits);
                            output.Append(mn).Append(':');
                            if (fbits.Width <= 64)
                                output.Append(fbits.IsSigned ? fbits.ToI64().ToString(culture) : fbits.ToU64().ToString(culture));
                            else
                                output.Append("'h").Append(fbits.ToHexString());
                            if (output.Length >= MaxChars) return null;
                        }
                        output.Append('}');
                    }
                    else if (EvalConstReal(arg, scope, depth) is double rv)
                    {
                        output.Append(rv.ToString("G", culture));
                    }
                    else if (EvalConstBits(arg, scope, frame, depth) is { Width: > 0 } pbits)
                    {
                        if (LabelOf(ConstantEnum(arg, scope, frame), pbits) is { } label) output.Append(label);
                        else if (pbits.Width <= 64)
                            output.Append(pbits.IsSigned ? pbits.ToI64().ToString(culture) : pbits.ToU64().ToString(culture));
                        else
                        {
                            output.Append("'h");
                            output.Append(pbits.ToHexString());
                        }
                    }
                    else return null;
                }
                else return null;
            }
            constTextWork+=output.Length;
            return next==operands.Count && output.Length<=MaxChars ? output.ToString() : null;
        }

        private static ConstBits? ParseVectorLiteralBits(IntegerVectorExpressionSyntax vec)
        {
            uint width = UnsizedVectorLiteralWidth(vec);
            bool isSigned = false;
            int radix = 10;
            foreach (char ch in vec.Base.RawText)
            {
                char lc = char.ToLowerInvariant(ch);
                if (lc == 's') isSigned = true;
                else if (lc == 'b') radix = 2;
                else if (lc == 'o') radix = 8;
                else if (lc == 'd') radix = 10;
                else if (lc == 'h') radix = 16;
            }
            var acc = ConstBits.Zero(width, isSigned);
            var rad = ConstBits.FromU64((ulong)radix, width, false);
            foreach (char ch in vec.Value.RawText)
            {
                if (ch == '_') continue;
                char lc = char.ToLowerInvariant(ch);
                int d = lc is >= '0' and <= '9' ? lc - '0' : lc is >= 'a' and <= 'f' ? lc - 'a' + 10 : -1;
                if (d < 0 || d >= radix) return null;
                if (radix == 2)
                {
                    acc = acc.Shl(1);
                    if (d != 0) acc.SetBit(0, true);
                }
                else if (radix == 8)
                {
                    acc = acc.Shl(3);
                    if (acc.Nw > 0) acc = ConstBits.BitOr(acc, ConstBits.FromU64((ulong)d, width, isSigned));
                }
                else if (radix == 16)
                {
                    acc = acc.Shl(4);
                    if (acc.Nw > 0) acc = ConstBits.BitOr(acc, ConstBits.FromU64((ulong)d, width, isSigned));
                }
                else
                {
                    var dBits = ConstBits.FromU64((ulong)d, width, false);
                    var prod = ConstBits.Mul(acc, rad);
                    acc = ConstBits.Add(prod, dBits);
                }
            }
            acc.IsSigned = isSigned;
            acc.MaskTop();
            return acc;
        }

        private sealed class ConstEvalFrame
        {
            public readonly Dictionary<string, ConstBits> Vars = [];
            public Dictionary<string,TypeInfo>? EnumTypes;
            // How the function's own variables and formals are declared, for $bits and the dimension queries.
            public Dictionary<string,DataTypeSyntax>? DeclaredTypes;
            public Dictionary<DataTypeSyntax, bool>? TwoState;
            // The bits of the function's own four-state variables that haven't been stored yet.
            public Dictionary<string, ConstBits>? Unset;
            public Dictionary<string,string>? Strings;
            public readonly Dictionary<string, LocalConstArray> Arrays = [];
            // Array results are committed only after the complete function
            // body terminates normally. A partial frame is never a value.
            public bool ArrayComplete;
            public bool[]? ResultWritten;
            public string? DisabledBlock;
            public bool AllowNonLocalScalars;
        }

        private enum ConstFlow { Normal, Return, Break, Continue, Disable, Abort }

        // An enumeration has the sign of its base type, which is int if none is written (6.19).
        private static bool IsSignedType(UhdmNode? type)
        {
            type = UnwrapRefTypespec(type);
            if (type is not { ObjectType: UhdmObjectType.EnumTypespec }) return type?.GetFieldBool("VpiSigned") ?? false;
            return UnwrapRefTypespec(type.GetFieldRef("Base_typespec"))?.GetFieldBool("VpiSigned") ?? true;
        }

        private (uint Width, bool IsSigned) ResolveTypeWidthConst(DataTypeSyntax? dt, ScopeContext scope) => dt switch
        {
            null => (1u, false),
            IntegerTypeSyntax { Kind: SyntaxKind.IntegerType or SyntaxKind.IntType } it =>
                (32u, it.Signing.Kind != TokenKind.UnsignedKeyword),
            IntegerTypeSyntax { Kind: SyntaxKind.ByteType } it =>
                (8u, it.Signing.Kind != TokenKind.UnsignedKeyword),
            IntegerTypeSyntax { Kind: SyntaxKind.ShortIntType } it =>
                (16u, it.Signing.Kind != TokenKind.UnsignedKeyword),
            IntegerTypeSyntax { Kind: SyntaxKind.LongIntType } it =>
                (64u, it.Signing.Kind != TokenKind.UnsignedKeyword),
            IntegerTypeSyntax { Kind: SyntaxKind.TimeType } it =>
                (64u, it.Signing.Kind == TokenKind.SignedKeyword),
            IntegerTypeSyntax ivt => ComputePackedDimsWidth(ivt.Dimensions, ivt.Signing.Kind == TokenKind.SignedKeyword, scope),
            ImplicitTypeSyntax imp => imp.Dimensions.Items.Length == 0
                ? (1u, imp.Signing.Kind == TokenKind.SignedKeyword)
                : ComputePackedDimsWidth(imp.Dimensions, imp.Signing.Kind == TokenKind.SignedKeyword, scope),
            NamedTypeSyntax nt => ResolveNamedTypeWidthConst(nt, scope),
            StructUnionTypeSyntax su => ResolveStructUnionWidthConst(su, scope),
            _ => (32u, false),
        };

        // Null when a select on the value counts bits from zero, as in [n-1:0].
        private (long Left, long Right)[]? SelectAxes(DataTypeSyntax type, ScopeContext scope) =>
            SimpleAxes(type, scope) is { } axes && (axes.Length > 1 || axes[0].Right != 0) ? axes : null;

        // The packed dimensions of a vector or integer type, outermost first. Null for other types.
        private (long Left, long Right)[]? SimpleAxes(DataTypeSyntax type, ScopeContext scope)
        {
            var written = type switch
            {
                IntegerTypeSyntax integer => integer.Dimensions,
                ImplicitTypeSyntax bare => bare.Dimensions,
                _ => default
            };
            if (type is IntegerTypeSyntax or ImplicitTypeSyntax && written.Count > 0)
            {
                var axes = new (long Left, long Right)[written.Count];
                for (int i = 0; i < axes.Length; i++)
                {
                    if (EvalDimRange(written[i], scope, false) is not { } range) return null;
                    axes[i] = range;
                }
                return axes;
            }
            if (type is NamedTypeSyntax && ResolveDataType(type, scope, null, null) is { AliasKind: null, AliasRange: null } alias &&
                (alias.HasExplicitRange || alias.PackedDims is not null))
            {
                var axes = alias.PackedDims ?? [(alias.Left, alias.Right)];
                if (alias.ElemStructTs is not { } record) return axes;
                // The bits of a structure follow the dimensions of the packed array that holds it.
                if (PackedRecordAxes(new TypeInfo { ElemStructTs = record, PackedDims = axes, Width = alias.Width }) is > 0 and var count)
                    return [.. axes[..count], (TypespecWidth(record) - 1, 0L)];
            }
            var (width, _) = ResolveTypeWidthConst(type, scope);
            return type is IntegerTypeSyntax && width > 0 ? [(width - 1L, 0)] : null;
        }

        private (uint Width, bool IsSigned) ResolveStructUnionWidthConst(StructUnionTypeSyntax su, ScopeContext scope)
        {
            bool isUnion = su.Kind == SyntaxKind.UnionType;
            long total = 0;
            foreach (var mem in su.Members.Items)
            {
                var (mw, _) = ResolveTypeWidthConst(mem.Type, scope);
                foreach (var decl in mem.Declarators.Nodes)
                {
                    long elemCnt = 1;
                    foreach (var dim in decl.Dimensions.Items)
                        if (EvalDimRange(dim, scope, false) is (long dl, long dr))
                            elemCnt *= Math.Max(1L, Math.Abs(dl - dr) + 1);
                    long w = Math.Max(1L, mw) * elemCnt;
                    total = isUnion ? Math.Max(total, w) : total + w;
                }
            }
            if (!su.Packed.IsEmpty && su.Dimensions.Count > 0)
            {
                long outer = 1;
                foreach (var dim in su.Dimensions.Items)
                    if (EvalDimRange(dim, scope) is (long dl, long dr))
                        outer *= Math.Max(1L, Math.Abs(dl - dr) + 1);
                return ((uint)Math.Max(1L, Math.Max(1L, total) * outer), false);
            }
            bool isSigned = !su.Packed.IsEmpty && su.Signing.Kind == TokenKind.SignedKeyword;
            return ((uint)Math.Max(1L, total), isSigned);
        }

        // Packed dimensions written after a type name, as in `byte_t [3:0]`, belong to the name in the syntax.
        private TypeInfo? ArrayOfNamedType(NamedTypeSyntax type, ScopeContext scope) =>
            type.Name is IdentifierSelectNameSyntax { Selectors.Count: > 0 } or ScopedNameSyntax { Right: IdentifierSelectNameSyntax { Selectors.Count: > 0 } } &&
            ResolveDataType(type, scope, null, scope.ParameterSource ?? new SourceManager()) is { AliasKind: null, AliasRange: null, AliasDims: null, PackedDims.Length: > 0 } array ? array : null;

        private bool[]? ElementSigns((long Left, long Right)[]? dims) => dims is null ? null : signedElements.GetValueOrDefault(dims);

        private (uint Width, bool IsSigned) ResolveNamedTypeWidthConst(NamedTypeSyntax nt, ScopeContext scope)
        {
            if (ArrayOfNamedType(nt, scope) is { } array) return ((uint)Math.Max(1L, array.Width), array.IsSigned);
            if (scope.LookupTypedef(ExtractNameText(nt.Name)) is TypeInfo td)
                return ((uint)Math.Max(1L, td.Width), td.IsSigned);
            if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym })
            {
                string pn = pkg.Identifier.ValueText, sn = sym.Identifier.ValueText;
                EnsurePackageElaborated(pn);
                if (pkgTypedefs.TryGetValue(pn, out var tm) && tm.TryGetValue(sn, out var ptd))
                    return ((uint)Math.Max(1L, ptd.Width), ptd.IsSigned);
            }
            return (32u, false);
        }

        private (uint Width, bool IsSigned) ComputePackedDimsWidth(SyntaxList<VariableDimensionSyntax> dims, bool isSigned, ScopeContext scope)
        {
            long w = 1;
            foreach (var dim in dims.Items)
            {
                if (EvalDimRange(dim, scope) is (long l, long r))
                    w *= Math.Abs(l - r) + 1;
            }
            return ((uint)Math.Max(1L, w), isSigned);
        }

        // A literal or implicit text parameter in an integral comparison
        // is zero-extended on the left. A string operand instead converts
        // both sides to dynamic strings, where zero bytes are discarded.
        private bool EqualConstantText(BinaryExpressionSyntax expr,ScopeContext scope,string left,string right)
        {
            bool Packed(ExpressionSyntax operand) => operand switch
            {
                LiteralExpressionSyntax {Kind:SyntaxKind.StringLiteralExpression} => true,
                IdentifierNameSyntax id => scope.IsPackedTextParameter(id.Identifier.ValueText),
                ParenthesizedExpressionSyntax paren => Packed(paren.Expression),
                _ => false
            };
            return Packed(expr.Left) && Packed(expr.Right)
                ? left.AsSpan().TrimStart('\0').SequenceEqual(right.AsSpan().TrimStart('\0'))
                : left.Replace("\0",string.Empty)==right.Replace("\0",string.Empty);
        }

        private static ConstBits StringToConstBits(string s)
        {
            var bytes = TextBytes.Get(s);
            uint width = (uint)Math.Max(bytes.Length * 8, 8);
            var acc = ConstBits.Zero(width, false);
            foreach (byte b in bytes)
            {
                acc = acc.Shl(8);
                acc.OrLowBits(b);
            }
            return acc;
        }

        // Dotted instance selections use the receiver's declaration, but
        // the subscripts themselves are constant expressions in the caller.
        private bool IsInstanceArrayPath(ScopeContext scope,List<string> parts,int prefixLength,string name)
        {
            int bracket=name.IndexOf('[');
            if (bracket>=0) name=name[..bracket];
            if (prefixLength==0) return scope.LookupIfaceArray(name)!=null || scope.HasModuleArray(name) ||
                scope.LookupDecl(name)==null && IsLaterArray(scope,[],name);
            var receiver=scope.LookupChildScope(parts[0]) ?? scope.LookupBinding(parts[0])?.Instance ?? scope.LookupInstanceScope(parts[0]);
            for (int i=1;receiver!=null && i<prefixLength;i++)
                receiver=receiver.ChildScopes.GetValueOrDefault(parts[i]);
            return receiver!=null && (receiver.IfaceArrays.ContainsKey(name) || receiver.ModuleArrays.Contains(name) ||
                receiver.WrappedLoops?.GetValueOrDefault(name)!=null) ||
                receiver?.Decls.ContainsKey(name)!=true && IsLaterArray(scope,parts.Take(prefixLength),name);
        }

        // `$root.top` is one part, which LookupInstanceScope() knows.
        private static void AddPart(List<string> parts, string name)
        {
            if (parts is ["$root"]) parts[0] += "." + name;
            else parts.Add(name);
        }

        private bool CollectDottedPartsEval(ExpressionSyntax? expr, ScopeContext scope, List<string> parts)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            switch (expr)
            {
                case SystemNameSyntax rootSn when rootSn.SystemIdentifier.ValueText == "$root":
                    parts.Add("$root");
                    return true;
                case KeywordNameSyntax { Kind: SyntaxKind.RootScope }:
                    parts.Add("$root");
                    return true;
                case IdentifierNameSyntax id:
                    AddPart(parts, id.Identifier.ValueText);
                    return true;
                case IdentifierSelectNameSyntax isn:
                {
                    string name = isn.Identifier.ValueText;
                    if (!IsInstanceArrayPath(scope,parts,parts.Count,name)) return false;
                    foreach (var sel in isn.Selectors.Items)
                    {
                        if (sel.Selector is BitSelectSyntax bs && EvalConst(bs.Expr, scope) is long idx)
                        {
                            name += $"[{idx}]";
                            continue;
                        }
                        return false;
                    }
                    AddPart(parts, name);
                    return true;
                }
                case ElementSelectExpressionSyntax es:
                {
                    if (!CollectDottedPartsEval(es.Left, scope, parts) || parts.Count == 0) return false;
                    if (!IsInstanceArrayPath(scope,parts,parts.Count-1,parts[^1])) return false;
                    if (es.Select.Selector is BitSelectSyntax bs && EvalConst(bs.Expr, scope) is long idx)
                    {
                        parts[^1] += $"[{idx}]";
                        return true;
                    }
                    return false;
                }
                case MemberAccessExpressionSyntax ma:
                    if (!CollectDottedPartsEval(ma.Left, scope, parts)) return false;
                    AddPart(parts, ma.Name.ValueText);
                    return true;
                case ScopedNameSyntax sc when sc.Separator.Kind == TokenKind.Dot:
                    if (!CollectDottedPartsEval(sc.Left, scope, parts)) return false;
                    return CollectDottedPartsEval(sc.Right, scope, parts);
                default:
                    return false;
            }
        }

        private static bool CollectDottedParts(ExpressionSyntax? expr, List<string> parts)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            switch (expr)
            {
                case SystemNameSyntax rootSn when rootSn.SystemIdentifier.ValueText == "$root":
                    parts.Add("$root");
                    return true;
                case KeywordNameSyntax { Kind: SyntaxKind.RootScope }:
                    parts.Add("$root");
                    return true;
                case IdentifierNameSyntax id:
                    parts.Add(id.Identifier.ValueText);
                    return true;
                case MemberAccessExpressionSyntax ma:
                    if (!CollectDottedParts(ma.Left, parts)) return false;
                    parts.Add(ma.Name.ValueText);
                    return true;
                case ScopedNameSyntax sc when sc.Separator.Kind == TokenKind.Dot:
                    if (!CollectDottedParts(sc.Left, parts)) return false;
                    return CollectDottedParts(sc.Right, parts);
                default:
                    return false;
            }
        }

        // An element of a constant array. Only its type gives a pattern a value.
        private ConstBits? EvalElement(ExpressionSyntax value, uint width, in PackedShape? shape, ScopeContext scope, ConstEvalFrame? frame = null, int depth = 0) =>
            shape is { } packed && StripParens(value) is AssignmentPatternExpressionSyntax { Type: null } pattern
                ? TryEvalPackedPattern(pattern, width, packed.Axes, 0, scope, frame, depth, out var bits, packed.Record, packed.Record is null ? 0 : packed.Axes.Length, quiet: true) ? bits : null
                : EvalConstBits(value, scope, frame, depth, width);

        private bool FillConstArrayPattern(ExpressionSyntax expr, uint elemW, bool elemS, UhdmNode? elemStructTs, ArrayDim[] dims,
            int dimIdx, int baseOff, ConstBits[] elems, ScopeContext scope, bool exact=false, ConstEvalFrame? frame=null, int depth=0, PackedShape? shape=null)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            if (dimIdx >= dims.Length)
            {
                if (elemStructTs is not null && EvalConstStructByTs(elemStructTs, expr, scope, 0,exact) is { } stVal)
                {
                    if (baseOff >= 0 && baseOff < elems.Length)
                        elems[baseOff] = stVal.Full.Resize(elemW, elemS);
                    return true;
                }
                if (EvalElement(expr, elemW, shape, scope, frame, depth) is ConstBits bv)
                {
                    if (baseOff >= 0 && baseOff < elems.Length)
                        elems[baseOff] = CoerceParamBits(expr,bv,(elemW,elemS));
                    return true;
                }
                return false;
            }
            int dimLen = (int)Math.Max(1L, dims[dimIdx].Length);
            int stride = (int)dims[dimIdx].Stride;
            if (expr is AssignmentPatternExpressionSyntax ap)
            {
                if (exact && ap.Type!=null) return false;
                if (ap.Pattern is SimpleAssignmentPatternSyntax sap)
                {
                    bool ok = true;
                    int i = 0;
                    foreach (var item in sap.Items.Nodes)
                    {
                        if (i >= dimLen) return !exact && ok;
                        if (!FillConstArrayPattern(item, elemW, elemS, elemStructTs, dims, dimIdx + 1, baseOff + i * stride, elems, scope, exact, frame, depth, shape))
                            ok = false;
                        i++;
                    }
                    return ok && (!exact || i==dimLen);
                }
                if (ap.Pattern is ReplicatedAssignmentPatternSyntax rap)
                {
                    long cntL = EvalConst(rap.CountExpr, scope) ?? 0;
                    int cnt = (int)Math.Max(0L, cntL);
                    var items = rap.Items.Nodes.ToList();
                    if (items.Count == 0 || exact && (cntL<1 || cntL>dimLen || cntL*items.Count!=dimLen)) return false;
                    int idx = 0;
                    bool ok = true;
                    for (int c = 0; c < cnt && idx < dimLen; c++)
                    {
                        foreach (var item in items)
                        {
                            if (idx >= dimLen) break;
                            if (!FillConstArrayPattern(item, elemW, elemS, elemStructTs, dims, dimIdx + 1, baseOff + idx * stride, elems, scope, exact, frame, depth, shape))
                                ok = false;
                            idx++;
                        }
                    }
                    return ok;
                }
                if (ap.Pattern is StructuredAssignmentPatternSyntax keyed)
                {
                    var slots = new ExpressionSyntax?[dimLen];
                    ExpressionSyntax? fallback = null;
                    var axis = dims[dimIdx];
                    foreach (var item in keyed.Items.Nodes)
                    {
                        if (item.Key.Kind == SyntaxKind.DefaultPatternKeyExpression) fallback = item.Expr;
                        else if (EvalConst(item.Key, scope) is long key && key >= axis.Low && key <= Math.Max(axis.Left, axis.Right))
                            slots[Math.Abs(key - axis.Left)] = item.Expr;
                        else return false;
                    }
                    for (int i = 0; i < dimLen; i++)
                    {
                        // A default reaches every element below it, whatever the rank.
                        if (slots[i] is { } value
                            ? !FillConstArrayPattern(value, elemW, elemS, elemStructTs, dims, dimIdx + 1, baseOff + i * stride, elems, scope, exact, frame, depth, shape)
                            : fallback is null || !Broadcast(fallback, dimIdx + 1, baseOff + i * stride)) return false;
                    }
                    return true;
                }
            }
            return false;

            bool Broadcast(ExpressionSyntax value, int level, int offset)
            {
                if (level >= dims.Length || value is AssignmentPatternExpressionSyntax)
                    return FillConstArrayPattern(value, elemW, elemS, elemStructTs, dims, level, offset, elems, scope, exact, frame, depth, shape);
                for (int i = 0; i < dims[level].Length; i++)
                    if (!Broadcast(value, level + 1, offset + i * (int)dims[level].Stride)) return false;
                return true;
            }
        }

        private (UhdmNode StructTs, uint ElemW, bool ElemS, List<(long L, long R)> Dims)? ResolvePackedStructArrayInfo(
            DataTypeSyntax? dt, ScopeContext scope)
        {
            if (dt is not NamedTypeSyntax nt) return null;
            UhdmNode? baseTs = null;
            SyntaxList<ElementSelectSyntax> sels = default;
            bool hasSels = false;
            if (nt.Name is IdentifierSelectNameSyntax isn)
            {
                if (scope.LookupTypedef(isn.Identifier.ValueText) is TypeInfo td)
                {
                    baseTs = td.Typespec;
                    sels = isn.Selectors;
                    hasSels = true;
                }
            }
            else if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierSelectNameSyntax isn2 })
            {
                string pn = pkg.Identifier.ValueText, sn = isn2.Identifier.ValueText;
                EnsurePackageElaborated(pn);
                if (pkgTypedefs.TryGetValue(pn, out var tm) && tm.TryGetValue(sn, out var td2))
                {
                    baseTs = td2.Typespec;
                    sels = isn2.Selectors;
                    hasSels = true;
                }
            }
            if (!hasSels || sels.Items.Length == 0 || UnwrapToStructTypespec(baseTs) is not { } sts) return null;
            uint ew = (uint)Math.Clamp(TypespecWidth(sts), 1L, 65536L);
            bool es = sts.GetFieldBool("VpiSigned");
            var dims = new List<(long L, long R)>(sels.Items.Length);
            foreach (var sel in sels.Items)
            {
                if (sel.Selector is RangeSelectSyntax rs)
                {
                    if (EvalConst(rs.Left, scope) is not long l || EvalConst(rs.Right, scope) is not long r) return null;
                    dims.Add((l, r));
                }
                else if (sel.Selector is BitSelectSyntax bs)
                {
                    if (EvalConst(bs.Expr, scope) is not long sz) return null;
                    dims.Add((0, Math.Max(0L, sz - 1)));
                }
                else return null;
            }
            return dims.Count > 0 ? (sts, ew, es, dims) : null;
        }

        // Bind unpacked arguments by declaration order. A dynamic formal
        // receives the leftmost element at zero, regardless of actual range.
        private bool FoldArrayCall(InvocationExpressionSyntax call, FunctionDeclarationSyntax function,
            TypeInfo resultType, LocalConstArray result, ScopeContext scope)
        {
            if (resultType.AliasRange is not { } bounds || result.Dims.Length!=1 ||
                resultType.VarKind is not (UhdmObjectType.IntVar or UhdmObjectType.BitVar or UhdmObjectType.LogicVar) ||
                resultType.Width!=result.ElemWidth ||
                resultType.IsSigned!=result.IsSigned || result.ElemStructTs!=null ||
                Math.Abs((decimal)bounds.L-bounds.R)+1!=result.Elems.Length ||
                call.Arguments==null) return false;
            // A missing ANSI port list can mean either zero arguments or
            // old-style body ports. Never invent values for the latter.
            foreach (var item in function.Items.Items)
                if (item is PortDeclarationSyntax) return false;
            var ports=function.Prototype.PortList?.Ports.Nodes.ToArray() ?? [];
            var arguments=call.Arguments.Parameters.Nodes.ToArray();
            if (ports.Length!=arguments.Length) return false;
            CalledFunction(call.Left,scope,out var home);
            var frame=new ConstEvalFrame {ResultWritten=new bool[result.Elems.Length]};
            string name=ExtractNameText(function.Prototype.Name);
            frame.Arrays[name]=new LocalConstArray(result.ElemWidth,result.IsSigned,
                [new ArrayDim(bounds.L,bounds.R,Math.Min(bounds.L,bounds.R),result.Elems.Length,1)],result.Elems)
                { ElemDims=result.ElemDims };
            int i=0;
            foreach (var port in ports)
            {
                if (port is not FunctionPortSyntax {Declarator:{ } decl,DataType:IntegerTypeSyntax {Kind:SyntaxKind.IntType}} fp ||
                    fp.Direction.Kind is TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword ||
                    arguments[i++] is not OrderedArgumentSyntax arg ||
                    UnwrapPropExpr(arg.Expr) is not { } expr) return false;
                var (width,signed)=ResolveTypeWidthConst(fp.DataType,home);
                string key=decl.Name.ValueText;
                if (decl.Dimensions.Count==0)
                {
                    if (EvalConstBits(expr,scope,null,0) is not ConstBits bits) return false;
                    frame.Vars[key]=bits.Resize(width,signed);
                    continue;
                }
                if (decl.Dimensions.Count!=1 || expr is not IdentifierNameSyntax actual ||
                    scope.LookupConstArray(actual.Identifier.ValueText) is not {Dims.Length:1} src ||
                    src.ElemStructTs!=null || src.ElemWidth!=width || src.IsSigned!=signed) return false;
                long left=0,right=src.Elems.Length-1;
                if (decl.Dimensions[0].Specifier!=null)
                {
                    if (EvalDimRange(decl.Dimensions[0],home,false) is not { } range ||
                        Math.Abs((decimal)range.Left-range.Right)+1!=src.Elems.Length) return false;
                    (left,right)=range;
                }
                frame.Arrays[key]=new LocalConstArray(width,signed,
                    [new ArrayDim(left,right,Math.Min(left,right),src.Elems.Length,1)],(ConstBits[])src.Elems.Clone());
            }
            EvalConstFuncBits(function,[],home,1,frame);
            return frame.ArrayComplete;
        }

        // Const-array storage follows the declaration's left end, so equal
        // ordinal positions compare directly even on differently ranged arrays.
        private static bool? EqualIntArrays(BinaryExpressionSyntax b,ScopeContext scope)
        {
            if (b.Left is not IdentifierNameSyntax l || b.Right is not IdentifierNameSyntax r ||
                scope.LookupDecl(l.Identifier.ValueText)!=null || scope.LookupDecl(r.Identifier.ValueText)!=null ||
                scope.LookupConstArray(l.Identifier.ValueText) is not {IntElements:true,Dims.Length:1} a ||
                scope.LookupConstArray(r.Identifier.ValueText) is not {IntElements:true,Dims.Length:1} other ||
                a.IsSigned!=other.IsSigned || a.Elems.Length!=other.Elems.Length) return null;
            for (int i=0;i<a.Elems.Length;i++)
                if (ConstBits.Cmp(in a.Elems[i],in other.Elems[i])!=0) return false;
            return true;
        }

        // A %p rendering supplements an evaluable struct parameter. Its value and
        // graph node are still required; array parameters have neither.
        private bool HasPackedParamValue(DeclaratorSyntax decl, DataTypeSyntax type, ScopeContext scope) =>
            decl.Dimensions.Items.Length == 0 && decl.Initializer?.Expr is { } init &&
            EvalConstStructParam(type, init, scope) is not null;

        private string? TryEvalConstFormatParam(DataTypeSyntax declared, DeclaratorSyntax decl,
            ScopeContext scope)
        {
            if (decl.Initializer?.Expr is not { } initExpr) return null;
            var culture = CultureInfo.InvariantCulture;
            string? FormatElem(ExpressionSyntax e)
            {
                if (EvalConstString(e, scope) is string sv) return "\"" + sv + "\"";
                if (EvalConstReal(e, scope) is double rv) return rv.ToString("G", culture);
                if (EvalConstBits(e, scope, null, 0) is { Width: > 0 } bv)
                    return bv.Width <= 64
                        ? (bv.IsSigned ? bv.ToI64().ToString(culture) : bv.ToU64().ToString(culture))
                        : ("'h" + bv.ToHexString());
                return null;
            }
            if (decl.Dimensions.Items.Length == 1 &&
                (decl.Dimensions.Items[0].Specifier is null or QueueDimensionSpecifierSyntax or WildcardDimensionSpecifierSyntax ||
                 (decl.Dimensions.Items[0].Specifier is RangeDimensionSpecifierSyntax { Selector: BitSelectSyntax } &&
                  EvalDimRange(decl.Dimensions.Items[0], scope, false) is null)))
            {
                if (initExpr is AssignmentPatternExpressionSyntax { Pattern: SimpleAssignmentPatternSyntax simple })
                {
                    var sb = new StringBuilder("'{");
                    bool first = true;
                    foreach (var item in simple.Items.Nodes)
                    {
                        if (FormatElem(item) is not string fv) return null;
                        if (!first) sb.Append(", ");
                        first = false;
                        sb.Append(fv);
                    }
                    return sb.Append('}').ToString();
                }
                if (initExpr is AssignmentPatternExpressionSyntax { Pattern: StructuredAssignmentPatternSyntax keyed })
                {
                    var sb = new StringBuilder("'{");
                    bool first = true;
                    foreach (var item in keyed.Items.Nodes)
                    {
                        if (item.Key.Kind == SyntaxKind.DefaultPatternKeyExpression) return null;
                        if (FormatElem(item.Key) is not string kv || FormatElem(item.Expr) is not string vv) return null;
                        if (!first) sb.Append(", ");
                        first = false;
                        sb.Append(kv).Append(':').Append(vv);
                    }
                    return sb.Append('}').ToString();
                }
                return null;
            }
            if (decl.Dimensions.Items.Length == 0 &&
                declared is NamedTypeSyntax { Name: IdentifierNameSyntax stName } &&
                scope.LookupTypedef(stName.Identifier.ValueText) is { Typespec: { } stTs } &&
                UnwrapToStructTypespec(stTs) is { } layout &&
                initExpr is AssignmentPatternExpressionSyntax { Pattern: StructuredAssignmentPatternSyntax sKeyed })
            {
                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var item in sKeyed.Items.Nodes)
                    if (item.Key is not IdentifierNameSyntax fn || FormatElem(item.Expr) is not string fv ||
                        !values.TryAdd(fn.Identifier.ValueText, fv)) return null;
                // Print every member in declaration order. An omitted member takes
                // a default that this text does not model.
                var sb = new StringBuilder("'{");
                bool first = true;
                foreach (var member in layout.GetFieldList("Members"))
                {
                    if (!values.TryGetValue(member.Name, out var fv)) return null;
                    if (!first) sb.Append(", ");
                    first = false;
                    sb.Append(member.Name).Append(':').Append(fv);
                }
                return sb.Append('}').ToString();
            }
            return null;
        }

        // The packed dimensions of the elements of a named array type, if an index has to be translated.
        private static (long Left, long Right)[]? RowAxes(in TypeInfo array) =>
            array.PackedDims is { Length: > 1 } rows ? rows : array.HasExplicitRange && array.Right != 0 ? [(array.Left, array.Right)] : null;

        private LocalConstArray? EvalConstArrayParam(ParameterDeclarationSyntax pd, DeclaratorSyntax decl, ScopeContext scope,
            SourceManager? source=null, DataTypeSyntax? overrideType=null)
        {
            if (decl.Initializer?.Expr is not { } initExpr) return null;
            if (decl.Dimensions.Count > 0) initExpr = SelectedArm(initExpr, scope);
            var effType = overrideType ?? pd.Type;
            uint ew;
            bool es;
            UhdmNode? elemStructTs;
            List<(long L, long R)> rngs;
            (long Left, long Right)[]? rowAxes = null;
            UhdmNode? elementType = null;
            bool unpacked = decl.Dimensions.Count > 0;
            if (unpacked)
            {
                (ew, es) = ResolveTypeWidthConst(effType, scope);
                elemStructTs = ResolveStructTypespecNode(effType, scope);
                // Each element can be a packed array of structures.
                if (elemStructTs is not null && TypespecWidth(elemStructTs) is { } fields && fields != ew) elemStructTs = null;
                rngs = new List<(long L, long R)>(decl.Dimensions.Items.Length);
                foreach (var dim in decl.Dimensions.Items)
                {
                    if (EvalDimRange(dim, scope) is (long l, long r)) rngs.Add((l, r));
                    else return null;
                }
            }
            else if (effType is NamedTypeSyntax {Name:IdentifierNameSyntax aliasType} &&
                scope.LookupTypedef(aliasType.Identifier.ValueText) is TypeInfo {AliasRange:{ } axis} arrayType &&
                arrayType.VarKind is UhdmObjectType.IntVar or UhdmObjectType.BitVar or UhdmObjectType.LogicVar &&
                arrayType.Width is >0 and <=64 && arrayType.ElemStructTs==null &&
                Math.Abs((decimal)axis.L-axis.R)<131072)
            {
                ew=(uint)arrayType.Width;
                es=arrayType.IsSigned;
                elemStructTs=null;
                rngs=[axis];
                rowAxes=RowAxes(arrayType);
                elementType=arrayType.Typespec;
            }
            else if (effType is NamedTypeSyntax named && NamedType(named, scope) is { AliasKind: null or UhdmVpi.VpiStaticArray, InnerAxes: null, MapAlias: null } records &&
                (records.AliasDims ?? (records.AliasRange is { } only ? [only] : null)) is { Length: > 0 } extents &&
                UnwrapRefTypespec(records.Typespec) is { } record && (record.ObjectType == UhdmObjectType.StructTypespec || IsIntegralTypespec(record)) &&
                TypespecWidth(record) is > 0 and <= 65536 and var recordWidth)
            {
                elemStructTs = record.ObjectType == UhdmObjectType.StructTypespec ? record : null;
                elementType = record;
                ew = (uint)recordWidth;
                es = records.IsSigned;
                rngs = [.. extents];
                rowAxes = elemStructTs is null ? RowAxes(records) : null;
                if (rngs.Any(range => Math.Abs((decimal)range.L - range.R) >= 131072)) return null;
                unpacked = true;
                initExpr = SelectedArm(initExpr, scope);
            }
            else if (ResolvePackedStructArrayInfo(effType, scope) is { } psa)
            {
                elemStructTs = psa.StructTs;
                ew = psa.ElemW;
                es = psa.ElemS;
                rngs = psa.Dims;
            }
            else
            {
                return null;
            }
            var dims = new ArrayDim[rngs.Count];
            long stride = 1;
            for (int i = rngs.Count - 1; i >= 0; i--)
            {
                long l = rngs[i].L, r = rngs[i].R;
                long len = Math.Abs(l - r) + 1;
                dims[i] = new ArrayDim(l, r, Math.Min(l, r), len, stride);
                stride *= len;
                if (stride > 131072) return null;
            }
            var elems = new ConstBits[stride];
            Array.Fill(elems, ConstBits.Zero(ew, es));
            var arr = new LocalConstArray(ew, es, dims, elems, elemStructTs)
            {
                Unpacked=unpacked || rowAxes != null || effType is NamedTypeSyntax && NamedType((NamedTypeSyntax)effType, scope)?.AliasRange != null,
                IntElements=effType is IntegerTypeSyntax {Kind:SyntaxKind.IntType},
                ElemDims=elemStructTs==null ? rowAxes ?? SelectAxes(effType,scope) : null
            };
            PackedShape? shape = elemStructTs is null && initExpr is AssignmentPatternExpressionSyntax ? ShapeOf(elementType ?? ResolveDataType(effType, scope, null, source ?? new SourceManager()).Typespec) : null;
            var input = PatternSource(initExpr, scope, out var slice);
            if (input is not null && slice is null && unpacked)
            {
                if (CopyWholeArray(input, dims, ew, es, elemStructTs) is not { } copied) return null;
                copied.CopyTo(elems, 0);
                return arr;
            }
            if (dims.Length==1 && input is not null && slice!=null)
            {
                if (CopyArraySlice(input,slice,scope,ew,es,elemStructTs,elems)) return arr;
                long? line=source==null ? scope.ScopeNode?.LineNo : source.GetLineNumber(decl.Name.Location);
                AddError($"VFE_CONST_ARRAY_SLICE {scope.ScopeNode?.File}:{line} {decl.Name.ValueText}: incompatible slice bounds, extent or element type");
                return null;
            }
            if (ArrayFunction(initExpr,scope) is var (call,function,result))
            {
                if (FoldArrayCall(call,function,result,arr,scope)) return arr;
                long? line=source==null ? scope.ScopeNode?.LineNo : source.GetLineNumber(decl.Name.Location);
                AddError($"VFE_CONST_ARRAY_CALL {scope.ScopeNode?.File}:{line} cannot evaluate {ExtractNameText(function.Prototype.Name)} for {decl.Name.ValueText}");
                return null;
            }
            // Keep ordinary positional patterns on the existing evaluator.
            // Once a key or splice requires placement, never retry it as a
            // scalar pattern after a bad bound, overlap or unresolved value.
            if (dims.Length==1 && elemStructTs==null &&
                initExpr is AssignmentPatternExpressionSyntax {Type:null} pattern &&
                (pattern.Pattern is StructuredAssignmentPatternSyntax ||
                 pattern.Pattern is SimpleAssignmentPatternSyntax list &&
                 list.Items.Nodes.Any(item=>PatternSource(item,scope,out _)!=null)))
            {
                if (PlaceConstantPattern(pattern.Pattern,arr,shape,scope,out var reason)) return arr;
                long? line=source==null ? scope.ScopeNode?.LineNo : source.GetLineNumber(decl.Name.Location);
                AddError($"VFE_CONST_ARRAY_PATTERN {scope.ScopeNode?.File}:{line} {decl.Name.ValueText}: {reason}");
                return null;
            }
            // Never publish zero-filled tails or discard excess values in a positional array.
            if (dims.Length==1 && elemStructTs==null &&
                initExpr is AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax or ReplicatedAssignmentPatternSyntax})
            {
                if (FillConstArrayPattern(initExpr,ew,es,null,dims,0,0,arr.Elems,scope,exact:true,shape:shape)) return arr;
                AddError($"VFE_CONST_ARRAY_PATTERN {source?.GetFileName(decl.Name.Location)}:{source?.GetLineNumber(decl.Name.Location)} {decl.Name.ValueText}: expected {stride} constant elements");
                return null;
            }
            // {last, ..., first} for a packed array that is wider than one constant can be.
            if (decl.Dimensions.Count == 0 && dims.Length == 1 && stride * ew > 65536 &&
                initExpr is ConcatenationExpressionSyntax or MultipleConcatenationExpressionSyntax)
            {
                int next = 0;
                if (Join(initExpr))
                {
                    // A shorter value is extended with zeros on the left.
                    Array.Copy(elems, 0, elems, elems.Length - next, next);
                    Array.Fill(elems, ConstBits.Zero(ew, es), 0, elems.Length - next);
                    return arr;
                }
                AddError($"VFE_CONST_ARRAY_PATTERN {scope.ScopeNode?.File}:{(source is null ? scope.ScopeNode?.LineNo : source.GetLineNumber(decl.Name.Location))} {decl.Name.ValueText}: expected at most {stride} constant elements of {ew} bits");
                return arr;

                bool Join(ExpressionSyntax value)
                {
                    if (value is ConcatenationExpressionSyntax list) return list.Expressions.Nodes.All(Join);
                    if (value is MultipleConcatenationExpressionSyntax repeated)
                    {
                        if (EvalConst(repeated.Expression, scope) is not (long count and > 0) || count > elems.Length) return false;
                        while (count-- > 0)
                            if (!Join(repeated.Concatenation)) return false;
                        return true;
                    }
                    if (next == elems.Length || EvalConstBits(value, scope, null, 0) is not ConstBits part || part.Width != ew) return false;
                    elems[next++] = part.Resize(ew, es);
                    return true;
                }
            }
            return FillConstArrayPattern(initExpr, ew, es, elemStructTs, dims, 0, 0, arr.Elems, scope, shape: shape) ? arr : null;
        }

        private (uint? Width, bool IsSigned, (long Left, long Right)[] PackedDims)? ResolveExplicitParamType(DataTypeSyntax? dt, ScopeContext scope)
        {
            switch (dt)
            {
                case null:
                case ImplicitTypeSyntax imp0 when imp0.Dimensions.Items.Length == 0 && imp0.Signing.IsEmpty:
                    return null;
                case IntegerTypeSyntax it:
                {
                    var (w, sg) = ResolveTypeWidthConst(dt, scope);
                    var pdims = new List<(long Left, long Right)>(it.Dimensions.Items.Length);
                    foreach (var d in it.Dimensions.Items)
                        if (EvalDimRange(d, scope) is (long l, long r)) pdims.Add((l, r));
                    return (w, sg, [.. pdims]);
                }
                case ImplicitTypeSyntax imp:
                {
                    if (imp.Dimensions.Items.Length == 0 && !imp.Signing.IsEmpty)
                        return (null, imp.Signing.Kind == TokenKind.SignedKeyword, []);
                    var (w, sg) = ResolveTypeWidthConst(dt, scope);
                    var pdims = new List<(long Left, long Right)>(imp.Dimensions.Items.Length);
                    foreach (var d in imp.Dimensions.Items)
                        if (EvalDimRange(d, scope) is (long l, long r)) pdims.Add((l, r));
                    return (w, sg, [.. pdims]);
                }
                case NamedTypeSyntax nt:
                {
                    TypeInfo? td = null;
                    if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym })
                    {
                        string pn = pkg.Identifier.ValueText, sn = sym.Identifier.ValueText;
                        EnsurePackageElaborated(pn);
                        if (pkgTypedefs.TryGetValue(pn, out var m) && m.TryGetValue(sn, out var ptd)) td = ptd;
                    }
                    else
                    {
                        td = scope.LookupTypedef(ExtractNameText(nt.Name));
                    }
                    if (ArrayOfNamedType(nt, scope) is { Width: <= 65536 } array) return ((uint)array.Width, false, array.PackedDims!);
                    if (td is not TypeInfo t) return null;
                    uint w = (uint)Math.Clamp(t.Width, 1L, 65536L);
                    // The range matters to a select unless it is [n-1:0].
                    bool shifted = t is { AliasKind: null, AliasRange: null, ElemStructTs: null, HasExplicitRange: true } && t.Right != 0;
                    return (w, t.IsSigned, t.PackedDims ?? (shifted ? [(t.Left, t.Right)] : []));
                }
                default:
                    return null;
            }
        }

        // A fill literal takes its width from the destination. An explicitly
        // sized 1'b1 instead follows the normal signed/unsigned resize rules.
        private static ConstBits CoerceParamBits(ExpressionSyntax? expr, ConstBits bv, (uint? Width, bool IsSigned)? explicitTy)
        {
            if (explicitTy is not (var maybeTw, bool ts)) return bv;
            if (maybeTw is not uint tw) return bv.Resize(bv.Width, ts);
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            if (expr is LiteralExpressionSyntax { Kind: SyntaxKind.UnbasedUnsizedLiteralExpression } lit && lit.Literal.RawText == "'1")
                return ConstBits.Ones(tw, ts);
            return bv.Resize(tw, ts);
        }

        private static UhdmNode? UnwrapRefTypespec(UhdmNode? ts)
        {
            for (int i = 0; i < 8 && ts is not null; i++)
            {
                if (ts.ObjectType == UhdmObjectType.RefTypespec)
                    ts = ts.GetFieldRef("Actual_typespec");
                else
                    break;
            }
            return ts;
        }

        private static long TypespecWidth(UhdmNode? ts)
        {
            ts = UnwrapRefTypespec(ts);
            if (ts is null) return 1;
            switch (ts.ObjectType)
            {
                case UhdmObjectType.ByteTypespec: return 8;
                case UhdmObjectType.ShortIntTypespec: return 16;
                case UhdmObjectType.IntTypespec:
                case UhdmObjectType.IntegerTypespec:
                case UhdmObjectType.ShortRealTypespec: return 32;
                case UhdmObjectType.LongIntTypespec:
                case UhdmObjectType.RealTypespec:
                case UhdmObjectType.TimeTypespec: return 64;
                case UhdmObjectType.EnumTypespec:
                    return TypespecWidth(ts.GetFieldRef("Base_typespec"));
                case UhdmObjectType.StructTypespec:
                {
                    long total = 0;
                    foreach (var m in ts.GetFieldList("Members"))
                        total += TypespecWidth(m.GetFieldRef("Typespec"));
                    return Math.Max(1, total);
                }
                case UhdmObjectType.UnionTypespec:
                {
                    long maxW = 0;
                    foreach (var m in ts.GetFieldList("Members"))
                        maxW = Math.Max(maxW, TypespecWidth(m.GetFieldRef("Typespec")));
                    return Math.Max(1, maxW);
                }
                case UhdmObjectType.ArrayTypespec:
                {
                    long elemW = TypespecWidth(ts.GetFieldRef("Elem_typespec"));
                    long cnt = 1;
                    foreach (var r in ts.GetFieldList("Ranges"))
                    {
                        long sz = r.GetFieldInt("VpiSize");
                        if (sz > 0) cnt *= sz;
                    }
                    return Math.Max(1, elemW * cnt);
                }
                default:
                {
                    var ranges = ts.GetFieldList("Ranges");
                    if (ranges.Count == 0) return 1;
                    long total = 1;
                    foreach (var r in ranges)
                    {
                        long sz = r.GetFieldInt("VpiSize");
                        if (sz > 0) total *= sz;
                    }
                    return Math.Max(1, total);
                }
            }
        }

        private UhdmNode? UnwrapToStructTypespec(UhdmNode? ts)
        {
            for (int i = 0; i < 8 && ts is not null; i++)
            {
                ts = UnwrapRefTypespec(ts);
                if (ts is null) return null;
                if (ts.ObjectType is UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec) return ts;
                if (ts.ObjectType == UhdmObjectType.ArrayTypespec)
                {
                    if (ts.GetFieldRef("Elem_typespec") is { } et) { ts = et; continue; }
                    return elemStructTsByTs.TryGetValue(ts, out var ests) ? ests : null;
                }
                if (ts.GetFieldRef("Base_typespec") is { } bt)
                {
                    ts = bt;
                    continue;
                }
                return elemStructTsByTs.TryGetValue(ts, out var bsts) ? bsts : null;
            }
            return null;
        }

        private UhdmNode? ResolveStructTypespecNode(DataTypeSyntax? dt, ScopeContext scope)
        {
            UhdmNode? ts = null;
            if (dt is NamedTypeSyntax nt)
            {
                if (nt.Name is IdentifierNameSyntax id)
                    ts = scope.LookupTypedef(id.Identifier.ValueText)?.Typespec;
                else if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax p, Right: IdentifierNameSyntax s })
                {
                    string pn = p.Identifier.ValueText, sn = s.Identifier.ValueText;
                    EnsurePackageElaborated(pn);
                    if (pkgTypedefs.TryGetValue(pn, out var m) && m.TryGetValue(sn, out var td)) ts = td.Typespec;
                }
            }
            else if (dt is StructUnionTypeSyntax { Kind: SyntaxKind.StructType } su)
            {
                ts = ResolveDataType(su, scope, null, new SourceManager()).Typespec;
            }
            return UnwrapToStructTypespec(ts);
        }

        private (ConstBits Full, List<(string Field, ConstBits Value)> Fields)? EvalConstStructByTs(
            UhdmNode tsNode, ExpressionSyntax initExpr, ScopeContext scope, int depth,bool exact=false,
            ConstEvalFrame? frame=null,bool quiet=false)
        {
            if (depth > 8) return null;
            void Report(string error)
            {
                if (!quiet) AddError(error);
            }
            ExpressionSyntax curExpr = initExpr;
            while (curExpr is ParenthesizedExpressionSyntax pe) curExpr = pe.Expression;
            bool isUnion = tsNode.ObjectType == UhdmObjectType.UnionTypespec;
            var members = tsNode.GetFieldList("Members");
            if (members.Count == 0) return null;

            var memInfo = new List<(string Name, uint Width, bool Signed, UhdmNode? Typespec)>(members.Count);
            uint totalW = 0;
            foreach (var m in members)
            {
                string mname = m.GetFieldString("VpiName");
                var mts = UnwrapRefTypespec(m.GetFieldRef("Typespec"));
                uint mw = mts is not null ? (uint)Math.Clamp(TypespecWidth(mts), 1L, 65536L) : 1u;
                bool msg = IsSignedType(mts);
                if (isUnion) totalW = Math.Max(totalW, mw);
                else totalW += mw;
                memInfo.Add((mname, mw, msg, mts));
            }
            if (totalW == 0 || totalW > 65536) return null;

            var fields = new List<(string Field, ConstBits Value)>();
            if (curExpr is AssignmentPatternExpressionSyntax ap)
            {
                var namedMap = new Dictionary<string, ExpressionSyntax>(StringComparer.Ordinal);
                var posList = new List<ExpressionSyntax>();
                ExpressionSyntax? defExpr = null;
                bool typedKeys=false;
                if (ap.Pattern is StructuredAssignmentPatternSyntax sap)
                {
                    if (!isUnion && sap.Items.Nodes.Any(item=>item.Key is IntegerTypeSyntax ||
                        item.Key is IdentifierNameSyntax key && !members.Any(m=>m.Name==key.Identifier.ValueText) &&
                        scope.LookupTypedef(key.Identifier.ValueText)!=null))
                    {
                        typedKeys=true;
                        if (!BindAtomKeys(sap,tsNode,scope,namedMap,out defExpr,out var error) ||
                            defExpr==null && namedMap.Count!=members.Count)
                        {
                            Report($"VFE_PACKED_RECORD {tsNode.File}:{tsNode.LineNo} {error ?? "missing field"}");
                            return null;
                        }
                    }
                    else foreach (var item in sap.Items.Nodes)
                    {
                        if (item.Key is IdentifierNameSyntax kid)
                            namedMap[kid.Identifier.ValueText] = item.Expr;
                        else
                            defExpr = item.Expr;
                    }
                }
                else if (ap.Pattern is SimpleAssignmentPatternSyntax smp)
                {
                    if (!ExpandPatternItems(smp.Items.Nodes, scope, posList, members.Count)) return null;
                }
                else return null;

                if (!isUnion && (exact || constantRecordLayouts.Contains(tsNode)) &&
                    (posList.Count!=0 ? posList.Count!=members.Count :
                        namedMap.Keys.Any(k=>!members.Any(m=>m.Name==k)) ||
                        defExpr==null && namedMap.Count!=members.Count))
                {
                    Report($"VFE_RECORD_ARRAY {tsNode.File}:{tsNode.LineNo} assignment pattern does not match record members");
                    return null;
                }
                var full = ConstBits.Zero(totalW, false);
                if (isUnion)
                {
                    (string Name, uint Width, bool Signed, UhdmNode? Typespec)? chosenMi = null;
                    ExpressionSyntax? chosenExpr = null;
                    foreach (var mi in memInfo)
                    {
                        if (mi.Name.Length > 0 && namedMap.TryGetValue(mi.Name, out var ne))
                        {
                            chosenMi = mi;
                            chosenExpr = ne;
                            break;
                        }
                    }
                    if (chosenMi is null && memInfo.Count > 0)
                    {
                        var e = posList.Count > 0 ? posList[0] : defExpr;
                        if (e is not null) { chosenMi = memInfo[0]; chosenExpr = e; }
                    }
                    if (chosenMi is { } cm && chosenExpr is not null)
                    {
                        var subTs = UnwrapToStructTypespec(cm.Typespec);
                        ConstBits mbits;
                        if (subTs is not null && EvalConstStructByTs(subTs, chosenExpr, scope, depth + 1, exact, frame, quiet) is { } subRes)
                        {
                            mbits = subRes.Full.Resize(cm.Width, cm.Signed);
                        }
                        else
                        {
                            if (EvalConstBits(chosenExpr, scope, frame, 0, cm.Width) is not ConstBits bv) return null;
                            mbits = CoerceParamBits(chosenExpr, bv, (cm.Width, cm.Signed));
                        }
                        for (uint b = 0; b < cm.Width; b++)
                            if (mbits.GetBit(b)) full.SetBit(b, true);
                    }
                    foreach (var (mname, mw, msg, mts) in memInfo)
                    {
                        var mbits = ConstBits.Zero(mw, msg);
                        for (uint b = 0; b < mw; b++)
                            if (full.GetBit(b)) mbits.SetBit(b, true);
                        if (mname.Length > 0)
                        {
                            if (UnwrapToStructTypespec(mts) is { } subTs)
                                CollectStructSubfields(subTs, in mbits, mname, fields, depth + 1);
                            fields.Add((mname, mbits));
                        }
                    }
                    return (full, fields);
                }
                uint hi = totalW;
                for (int idx = 0; idx < memInfo.Count; idx++)
                {
                    var (mname, mw, msg, mts) = memInfo[idx];
                    uint lo = hi - mw;
                    ExpressionSyntax? exprOpt = null;
                    if (mname.Length > 0 && namedMap.TryGetValue(mname, out var ne)) exprOpt = ne;
                    else if (idx < posList.Count) exprOpt = posList[idx];
                    else exprOpt = defExpr;

                    bool fromDefault = ReferenceEquals(exprOpt, defExpr) && !(mname.Length > 0 && namedMap.ContainsKey(mname)) && idx >= posList.Count;
                    // A packed array of structures is indexed first. Its elements have the fields.
                    var elementTs = mts is not null && packedDimsByTs.ContainsKey(mts) ? elemStructTsByTs.GetValueOrDefault(mts) : null;
                    var subTs = elementTs is null ? UnwrapToStructTypespec(mts) : null;
                    ConstBits mbits;
                    // A default and the types of a pattern reach the members of a structure inside it (10.9.2).
                    if (fromDefault && !isUnion && subTs is { ObjectType: UhdmObjectType.StructTypespec } && ap.Pattern is StructuredAssignmentPatternSyntax whole &&
                        (typedKeys || exprOpt is not null && StripParens(exprOpt) is not AssignmentPatternExpressionSyntax && !HasRecordType(exprOpt, subTs, scope)))
                        exprOpt = WithoutFields(whole, tsNode, scope);
                    if (subTs is not null && exprOpt is not null && EvalConstStructByTs(subTs, exprOpt, scope, depth + 1, exact, frame, quiet) is { } subRes)
                    {
                        foreach (var (sf, sfb) in subRes.Fields)
                            if (mname.Length > 0) fields.Add(($"{mname}.{sf}", sfb));
                        mbits = subRes.Full.Resize(mw, msg);
                    }
                    else if (exprOpt is not null && StripParens(exprOpt) is AssignmentPatternExpressionSyntax { Type: null } lanes &&
                        packedFieldAxes.TryGetValue(members[idx],out var axes) && axes.Length>=2)
                    {
                        // Each item fills one outer packed lane, with the first
                        // item occupying the most significant slice.
                        int recordAxes = elementTs is null ? 0 : PackedRecordAxes(new TypeInfo { ElemStructTs = elementTs, PackedDims = axes, Width = mw });
                        if (!TryEvalPackedPattern(lanes, mw, axes, 0, scope, frame, 0, out mbits, elementTs, recordAxes, quiet)) return null;
                        mbits = mbits.Resize(mw, msg);
                    }
                    else if (mts!=null && recordAxes.TryGetValue(mts,out var shape))
                    {
                        var elems=new ConstBits[shape.Axis.Length];
                        if (exprOpt==null || !FillConstArrayPattern(exprOpt,shape.Width,shape.Signed,null,
                            [shape.Axis],0,0,elems,scope,exact:true))
                        {
                            var field=members[idx];
                            Report($"VFE_RECORD_ARRAY {field.File}:{field.LineNo} expected {elems.Length} constant elements for {mname}");
                            return null;
                        }
                        mbits=ConstBits.Concat(elems);
                    }
                    else if (mts!=null && exprOpt!=null && recordMatrices.TryGetValue(mts,out var matrix))
                    {
                        // A default for the structure reaches every element.
                        bool written=mname.Length>0 && namedMap.ContainsKey(mname) || idx<posList.Count;
                        if (ConstMatrix(exprOpt,matrix.Axes,matrix.Element,!written,scope,frame,exact,quiet) is not { } elems) return null;
                        mbits=ConstBits.Concat(elems);
                    }
                    else if (exprOpt is not null)
                    {
                        // One written packed dimension or none leaves single bits as elements.
                        ConstBits? bv = StripParens(exprOpt) is AssignmentPatternExpressionSyntax { Type: null } bitPattern && subTs is null
                            ? TryEvalPackedPattern(bitPattern, mw, packedFieldAxes.GetValueOrDefault(members[idx]) ?? [], 0, scope, frame, 0, out var packed, quiet: quiet) ? packed : null
                            : EvalConstBits(exprOpt, scope, frame, 0, mw);
                        if (exact && bv==null) return null;
                        if (bv==null && typedKeys)
                        {
                            Report($"VFE_PACKED_RECORD {tsNode.File}:{tsNode.LineNo} expected a constant value for {mname}");
                            return null;
                        }
                        if (bv==null && recordDefaults.ContainsKey(tsNode))
                        {
                            var field=members[idx];
                            Report($"VFE_RECORD_DEFAULT {field.File}:{field.LineNo} expected a constant value for {mname}");
                            return null;
                        }
                        if (bv==null && constantRecordLayouts.Contains(tsNode))
                        {
                            var field=members[idx];
                            Report($"VFE_RECORD_ARRAY {field.File}:{field.LineNo} expected a constant value for {mname}");
                            return null;
                        }
                        if (bv==null) return null;
                        mbits = CoerceParamBits(exprOpt, bv ?? ConstBits.Zero(mw,msg), (mw, msg));
                    }
                    else if (memberDefaults.TryGetValue(members[idx],out var initial))
                    {
                        // Verilator permits a partial named constant when a
                        // field supplies its own default. Explicit keys win.
                        mbits=initial;
                    }
                    else
                    {
                        mbits = ConstBits.Zero(mw, msg);
                    }
                    for (uint b = 0; b < mw; b++)
                        if (mbits.GetBit(b)) full.SetBit(lo + b, true);
                    if (mname.Length > 0) fields.Add((mname, mbits));
                    hi = lo;
                }
                return (full, fields);
            }

            if (EvalConstBits(curExpr, scope, frame, 0, totalW) is not ConstBits raw) return null;
            var fullScalar = CoerceParamBits(curExpr, raw, (totalW, false));
            uint hiS = totalW;
            foreach (var (mname, mw, msg, mts) in memInfo)
            {
                uint lo = isUnion ? 0u : (hiS - mw);
                var mbits = ConstBits.Zero(mw, msg);
                for (uint b = 0; b < mw; b++)
                    if (fullScalar.GetBit(lo + b)) mbits.SetBit(b, true);
                if (mname.Length > 0)
                {
                    if (UnwrapToStructTypespec(mts) is { } subTs)
                        CollectStructSubfields(subTs, in mbits, mname, fields, depth + 1);
                    fields.Add((mname, mbits));
                }
                if (!isUnion) hiS = lo;
            }
            return (fullScalar, fields);
        }

        // The elements of a member with unpacked dimensions, row by row. An element can be a structure or have packed dimensions.
        private ConstBits[]? ConstMatrix(ExpressionSyntax value,ArrayDim[] axes,TypeInfo element,bool toEach,ScopeContext scope,
            ConstEvalFrame? frame,bool exact,bool quiet)
        {
            var elems=new ConstBits[axes[0].Length*axes[0].Stride];
            uint width=(uint)element.Width;
            return Fill(value,0,0,toEach) ? elems : null;

            bool Fill(ExpressionSyntax item,int level,long at,bool each)
            {
                item=StripParens(item);
                if (level==axes.Length)
                {
                    if (Leaf(item) is not { } bits) return false;
                    elems[at]=bits.Resize(width,element.IsSigned);
                    return true;
                }
                var axis=axes[level];
                var slots=new ExpressionSyntax?[axis.Length];
                ExpressionSyntax? fallback=null;
                switch ((item as AssignmentPatternExpressionSyntax)?.Pattern)
                {
                    case SimpleAssignmentPatternSyntax list when list.Items.Nodes.Count()==slots.Length:
                        list.Items.Nodes.ToArray().CopyTo(slots,0);
                        break;
                    case ReplicatedAssignmentPatternSyntax repeat:
                        var values=repeat.Items.Nodes.ToArray();
                        if (values.Length==0 || EvalConst(repeat.CountExpr,scope) is not long times || times*(Int128)values.Length!=slots.Length) return false;
                        for (int i=0;i<slots.Length;i++) slots[i]=values[i%values.Length];
                        break;
                    case StructuredAssignmentPatternSyntax keyed:
                        foreach (var entry in keyed.Items.Nodes)
                        {
                            if (entry.Key.Kind==SyntaxKind.DefaultPatternKeyExpression) { fallback=entry.Expr; continue; }
                            if (EvalConst(entry.Key,scope) is not long key || key<axis.Low || key>Math.Max(axis.Left,axis.Right)) return false;
                            slots[Math.Abs(key-axis.Left)]=entry.Expr;
                        }
                        break;
                    case null when each: fallback=item; break;
                    default: return false;
                }
                for (int i=0;i<slots.Length;i++)
                    if ((slots[i] ?? fallback) is not { } next || !Fill(next,level+1,at+i*axis.Stride,slots[i]==null)) return false;
                return true;
            }

            ConstBits? Leaf(ExpressionSyntax item)
            {
                var type=UnwrapRefTypespec(element.Typespec);
                var lanes=element.PackedDims is { Length: >0 } written ? written : type is null ? null : packedDimsByTs.GetValueOrDefault(type);
                var laneRecord=lanes is null || type is null ? null : element.ElemStructTs ?? elemStructTsByTs.GetValueOrDefault(type);
                if (lanes is null && UnwrapToStructTypespec(type) is { } record) return EvalConstStructByTs(record,item,scope,0,exact,frame,quiet)?.Full;
                if (item is AssignmentPatternExpressionSyntax {Type:null} pattern)
                {
                    lanes??=ElementAxes(element);
                    int recordAxes=laneRecord is null ? 0 : PackedRecordAxes(new TypeInfo { ElemStructTs=laneRecord, PackedDims=lanes, Width=width });
                    return TryEvalPackedPattern(pattern,width,lanes,0,scope,frame,0,out var packed,laneRecord,recordAxes,quiet) ? packed : null;
                }
                return EvalConstBits(item,scope,frame,0,width) is { } bits ? CoerceParamBits(item,bits,(width,element.IsSigned)) : null;
            }
        }

        // The value of an assignment pattern for a target of an assignment.
        private ConstBits? EvalPatternFor(ExpressionSyntax target, AssignmentPatternExpressionSyntax value, uint width, ScopeContext scope, ConstEvalFrame? frame, int depth)
        {
            if (!HasSelect(target))
                return TypeOfOperand(target, scope)?.Type is { } type ? EvalPattern(value, type, width, scope, frame, depth) : null;
            if (ShapeOfTarget(target, scope) is { } shape)
                return TryEvalPackedPattern(value, width, shape.Axes, 0, scope, frame, depth, out var lanes, shape.Record,
                    shape.Record is null ? 0 : shape.Axes.Length, quiet: true) ? lanes : null;
            return ShapeOfTarget(target, scope, holder: true) is { Axes.Length: 1, Record: { } record } &&
                EvalConstStructByTs(record, value, scope, 0, exact: true, frame, quiet: true) is { } fields && fields.Full.Width == width ? fields.Full : null;
        }

        // The value of an assignment pattern for a variable, argument or member of the given type.
        // It isn't an error when a value isn't constant: the caller may only be trying.
        private ConstBits? EvalPattern(ExpressionSyntax value, in TypeInfo type, uint width, ScopeContext scope, ConstEvalFrame? frame, int depth)
        {
            if (StripParens(value) is not AssignmentPatternExpressionSyntax { Type: null } pattern) return null;
            if (ShapeOf(type) is { } shape)
                return TryEvalPackedPattern(pattern, width, shape.Axes, 0, scope, frame, depth, out var lanes, shape.Record,
                    shape.Record is null ? 0 : shape.Axes.Length, quiet: true) ? lanes : null;
            return type is { PackedDims: null, AliasKind: null, AliasDims: null } && UnwrapToStructTypespec(type.Typespec) is { } record &&
                EvalConstStructByTs(record, pattern, scope, 0, exact: true, frame, quiet: true) is { } fields && fields.Full.Width == width ? fields.Full : null;
        }

        private void CollectStructSubfields(UhdmNode tsNode, in ConstBits val, string prefix,
            List<(string Field, ConstBits Value)> outFields, int depth)
        {
            if (depth > 8) return;
            bool isUnion = tsNode.ObjectType == UhdmObjectType.UnionTypespec;
            var members = tsNode.GetFieldList("Members");
            var infos = new List<(string Name, uint Width, bool Signed, UhdmNode? Ts)>(members.Count);
            uint totalW = 0;
            foreach (var m in members)
            {
                string mname = m.GetFieldString("VpiName");
                var mts = UnwrapRefTypespec(m.GetFieldRef("Typespec"));
                uint mw = mts is not null ? (uint)Math.Clamp(TypespecWidth(mts), 1L, 65536L) : 1u;
                bool msg = IsSignedType(mts);
                if (isUnion) totalW = Math.Max(totalW, mw);
                else totalW += mw;
                infos.Add((mname, mw, msg, mts));
            }
            uint hi = totalW;
            foreach (var (mname, mw, msg, mts) in infos)
            {
                if (!isUnion && hi < mw) break;
                uint lo = isUnion ? 0u : (hi - mw);
                var mb = ConstBits.Zero(mw, msg);
                for (uint b = 0; b < mw; b++)
                    if (val.GetBit(lo + b)) mb.SetBit(b, true);
                if (mname.Length > 0)
                {
                    string fullName = $"{prefix}.{mname}";
                    if (UnwrapToStructTypespec(mts) is { } subTs)
                        CollectStructSubfields(subTs, in mb, fullName, outFields, depth + 1);
                    outFields.Add((fullName, mb));
                }
                if (!isUnion) hi = lo;
            }
        }

        private (ConstBits Full, List<(string Field, ConstBits Value)> Fields)? EvalConstStructParam(
            DataTypeSyntax? dt, ExpressionSyntax initExpr, ScopeContext scope)
        {
            if (dt is NamedTypeSyntax nt)
            {
                if (nt.Name is IdentifierNameSyntax id && scope.LookupTypedef(id.Identifier.ValueText) is { ElemStructTs: not null })
                    return null;
                if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax p, Right: IdentifierNameSyntax s })
                {
                    EnsurePackageElaborated(p.Identifier.ValueText);
                    if (pkgTypedefs.TryGetValue(p.Identifier.ValueText, out var pm) &&
                        pm.TryGetValue(s.Identifier.ValueText, out var ptd) && ptd.ElemStructTs is not null)
                        return null;
                }
            }
            var tsNode = ResolveStructTypespecNode(dt, scope);
            return tsNode is not null ? EvalConstStructByTs(tsNode, initExpr, scope, 0) : null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryEvalSelectChainBits(string bname, ExpressionSyntax? baseExpr, ReadOnlySpan<ElementSelectSyntax> sels,
            ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits val)
        {
            val = default;
            int selIdx = 0;
            (long Left, long Right)[]? packedDimsForBase = null;
            ConstBits? unset = null;
            if (bname.Length > 0)
            {
                bool nowhere = false;
                if (frame is not null && frame.Arrays.TryGetValue(bname, out var arr))
                {
                    int nd = arr.Dims.Length;
                    if (sels.Length < nd) return false;
                    Span<long> idxs = nd <= 8 ? stackalloc long[nd] : new long[nd];
                    for (int i = 0; i < nd; i++)
                    {
                        if (sels[i].Selector is not BitSelectSyntax bs) return false;
                        if (!TryEvalConstBits(bs.Expr, scope, frame, depth + 1, out var idxB)) return false;
                        nowhere |= IsUnknown(in idxB);
                        idxs[i] = idxB.ToIndex();
                    }
                    int? lin = nowhere ? null : arr.LinearIndex(idxs);
                    if (lin is not null)
                    {
                        val = ReadLocal(frame, bname, scope, in arr.Elems[lin.Value]);
                        if (arr.Unset is not null && arr.Unset[lin.Value] is { IsNonZero: true } missing) unset = missing;
                    }
                    else if (!TryMissing(arr.ElemWidth, arr.IsSigned, bname, scope, frame, out val)) return false;
                    packedDimsForBase = arr.ElemDims;
                    selIdx = nd;
                }
                else if (frame?.Vars.ContainsKey(bname) != true &&
                    (frame?.Strings?.GetValueOrDefault(bname) ?? scope.LookupStringParam(bname)) is string text)
                {
                    if (frame?.Strings?.ContainsKey(bname) != true && scope.IsPackedTextParameter(bname)) val = StringToConstBits(text);
                    else
                    {
                        // A character of a string. One that isn't there reads as 0 (6.16).
                        if (sels[0].Selector is not BitSelectSyntax character ||
                            !TryEvalConstBits(character.Expr, scope, frame, depth + 1, out var place)) return false;
                        TraceUnknown(in place);
                        long at = place.ToI64();
                        var bytes = TextBytes.Get(text);
                        val = ConstBits.FromU64(at >= 0 && at < bytes.Length ? bytes[at] : 0UL, 8, false);
                        selIdx = 1;
                    }
                }
                else if (scope.LookupConstArray(bname) is { } carr)
                {
                    if (!TryElement(carr, sels, out val)) return false;
                }
                else if (frame is not null && !Unsafe.IsNullRef(ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, bname)))
                {
                    val = ReadLocal(frame, bname, scope, frame.Vars[bname]);
                    if (frame.Unset is { Count: > 0 } && frame.Unset.TryGetValue(bname, out var missing)) unset = missing;
                    if (scope.LookupDeclType(bname) is { } localDt)
                    {
                        if (localDt.PackedDims is { Length: >= 1 } lpd)
                            packedDimsForBase = lpd;
                        else if (localDt.Typespec is { } lts && packedDimsByTs.TryGetValue(lts, out var tpd) && tpd.Length >= 1)
                            packedDimsForBase = tpd;
                    }
                }
                else if (scope.TryLookupWideParam(bname, out val) || TryUnknownParameter(scope.LookupDecl(bname), out val))
                {
                    if (scope.LookupParamPackedDims(bname) is { Length: >= 1 } pd)
                        packedDimsForBase = pd;
                }
                else return false;
            }
            else if (baseExpr is MemberAccessExpressionSyntax && RecordArrayValue(baseExpr, scope, matrices: true) is { } field)
            {
                if (!TryElement(field, sels, out val)) return false;
            }
            else
            {
                if (baseExpr is ScopedNameSyntax { Left: IdentifierNameSyntax p, Right: IdentifierNameSyntax s })
                {
                    string pn = p.Identifier.ValueText, snm = s.Identifier.ValueText;
                    EnsurePackageElaborated(pn);
                    if (pkgParamPackedDims.TryGetValue(pn, out var pm) && pm.TryGetValue(snm, out var pd) && pd.Length >= 1)
                        packedDimsForBase = pd;
                }
                if (packedDimsForBase is null && ResolveExprPackedDims(baseExpr, scope) is { Length: >= 1 } rpd)
                    packedDimsForBase = rpd;
                if (!TryEvalConstBits(baseExpr, scope, frame, depth + 1, out val)) return false;
            }
            // The same part of the bits that haven't been stored tells whether this one has a value.
            if (unset is { } start && (!TrySelectBits(ref start, packedDimsForBase, sels[selIdx..], scope, frame, depth, bname) || start.IsNonZero))
            {
                unknownSeen = true;
                return false;
            }
            return TrySelectBits(ref val, packedDimsForBase, sels[selIdx..], scope, frame, depth, bname);

            bool TryElement(LocalConstArray array, ReadOnlySpan<ElementSelectSyntax> selects, out ConstBits element)
            {
                element = default;
                int nd = array.Dims.Length;
                if (selects.Length < nd) return false;
                bool unknown = false;
                Span<long> idxs = nd <= 8 ? stackalloc long[nd] : new long[nd];
                for (int i = 0; i < nd; i++)
                {
                    if (selects[i].Selector is not BitSelectSyntax bs) return false;
                    if (!TryEvalConstBits(bs.Expr, scope, frame, depth + 1, out var idxB)) return false;
                    unknown |= IsUnknown(in idxB);
                    idxs[i] = idxB.ToIndex();
                }
                int? lin = unknown ? null : array.LinearIndex(idxs);
                if (lin is not null) element = array.Elems[lin.Value];
                else if (!TryMissing(array.ElemWidth, array.IsSigned, bname, scope, frame, out element)) return false;
                packedDimsForBase = array.ElemDims;
                selIdx = nd;
                return true;
            }
        }

        // Applies selects to a packed value with the given dimensions.
        private bool TrySelectBits(ref ConstBits val, (long Left, long Right)[]? packedDimsForBase, ReadOnlySpan<ElementSelectSyntax> sels,
            ScopeContext scope, ConstEvalFrame? frame, int depth, string name = "")
        {
            int selIdx = 0;
            var signs = ElementSigns(packedDimsForBase);
            // Slice multi-dimensional packed parameters (e.g. `localparam logic [1:0][7:0] P; P[k]`)
            if (packedDimsForBase is { Length: >= 2 } pdims)
            {
                int dimI = 0;
                while (dimI + 1 < pdims.Length && selIdx < sels.Length)
                {
                    if (sels[selIdx].Selector is not BitSelectSyntax bs) break;
                    if (!TryEvalConstBits(bs.Expr, scope, frame, depth + 1, out var idxB)) return false;
                    bool nowhere = IsUnknown(in idxB);
                    long idx = idxB.ToIndex();
                    long elemW = 1;
                    for (int d = dimI + 1; d < pdims.Length; d++)
                        elemW *= Math.Abs(pdims[d].Left - pdims[d].Right) + 1;
                    var (dl, dr) = pdims[dimI];
                    long off = dl >= dr ? (idx - dr) : (dr - idx);
                    long lo = off * elemW;
                    long hi = lo + elemW - 1;
                    if (nowhere ? !TryMissing((uint)elemW, false, name, scope, frame, out val) : !TryPart(ref val, lo, hi, name, scope, frame)) return false;
                    selIdx++;
                    dimI++;
                }
                if (selIdx == sels.Length && signs?[dimI] == true) val = val.Resize(val.Width, true);
                if (dimI + 1 == pdims.Length)
                    packedDimsForBase = [pdims[^1]];
                else if (selIdx < sels.Length)
                {
                    // A range of a dimension that isn't the last one selects whole elements.
                    if (selIdx + 1 != sels.Length || sels[selIdx].Selector is not RangeSelectSyntax range ||
                        !TryEvalConstBits(range.Left, scope, frame, depth + 1, out var first) ||
                        !TryEvalConstBits(range.Right, scope, frame, depth + 1, out var second)) return false;
                    TraceUnknown(in first);
                    TraceUnknown(in second);
                    long from = first.ToIndex(), to = second.ToIndex();
                    if (range.Kind == SyntaxKind.AscendingRangeSelect) to = from + to - 1;
                    else if (range.Kind == SyntaxKind.DescendingRangeSelect) to = from - to + 1;
                    long elemW = 1;
                    for (int d = dimI + 1; d < pdims.Length; d++) elemW *= Math.Abs(pdims[d].Left - pdims[d].Right) + 1;
                    var (dl, dr) = pdims[dimI];
                    if (dl < dr) (from, to) = (dr - from, dr - to);
                    else (from, to) = (from - dr, to - dr);
                    long low = Math.Min(from, to), high = Math.Max(from, to);
                    if (low < 0 || high >= val.Width / elemW) return false;
                    val = val.Slice((uint)((high + 1) * elemW - 1), (uint)(low * elemW));
                    return true;
                }
            }

            for (; selIdx < sels.Length; selIdx++)
            {
                var sel = sels[selIdx].Selector;
                (long Left, long Right)? dim1 = packedDimsForBase is { Length: 1 } d1 ? d1[0] : null;
                packedDimsForBase = null;
                if (sel is BitSelectSyntax bs)
                {
                    if (!TryEvalConstBits(bs.Expr, scope, frame, depth + 1, out var idxB)) return false;
                    bool nowhere = IsUnknown(in idxB);
                    long idx = idxB.ToIndex();
                    long bitPos = dim1 is { } d ? (d.Left >= d.Right ? (idx - d.Right) : (d.Right - idx)) : idx;
                    if (!nowhere && bitPos >= 0 && bitPos < val.Width) val = OneBit(val.GetBit((uint)bitPos));
                    else if (!TryMissing(1, false, name, scope, frame, out val)) return false;
                }
                else if (sel is RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } srs)
                {
                    if (!TryEvalConstBits(srs.Left, scope, frame, depth + 1, out var lv) ||
                        !TryEvalConstBits(srs.Right, scope, frame, depth + 1, out var rv)) return false;
                    TraceUnknown(in lv);
                    TraceUnknown(in rv);
                    long lvi = lv.ToIndex(), rvi = rv.ToIndex();
                    long lp = dim1 is { } d ? (d.Left >= d.Right ? (lvi - d.Right) : (d.Right - lvi)) : lvi;
                    long rp = dim1 is { } d2 ? (d2.Left >= d2.Right ? (rvi - d2.Right) : (d2.Right - rvi)) : rvi;
                    long hi = Math.Max(lp, rp), lo = Math.Min(lp, rp);
                    if (!TryPart(ref val, lo, hi, name, scope, frame)) return false;
                }
                else if (sel is RangeSelectSyntax { Kind: SyntaxKind.AscendingRangeSelect or SyntaxKind.DescendingRangeSelect } irs)
                {
                    if (!TryEvalConstBits(irs.Left, scope, frame, depth + 1, out var bv) ||
                        !TryEvalConstBits(irs.Right, scope, frame, depth + 1, out var wv) || wv.ToI64() <= 0) return false;
                    TraceUnknown(in wv);
                    bool nowhere = IsUnknown(in bv);
                    long b0 = bv.ToIndex(), sw = wv.ToI64();
                    long lo, hi;
                    if (dim1 is { } d && d.Left < d.Right)
                    {
                        long startI = irs.Kind == SyntaxKind.AscendingRangeSelect ? b0 : (b0 - sw + 1);
                        long endI = irs.Kind == SyntaxKind.AscendingRangeSelect ? (b0 + sw - 1) : b0;
                        lo = d.Right - endI;
                        hi = d.Right - startI;
                    }
                    else
                    {
                        long dr = dim1?.Right ?? 0;
                        lo = (irs.Kind == SyntaxKind.AscendingRangeSelect ? b0 : (b0 - sw + 1)) - dr;
                        hi = lo + sw - 1;
                    }
                    if (nowhere ? !TryMissing((uint)Math.Min(sw, uint.MaxValue), false, name, scope, frame, out val) : !TryPart(ref val, lo, hi, name, scope, frame)) return false;
                }
                else return false;
            }
            return true;
        }

        private static bool NamesClass(ExpressionSyntax owner, ScopeContext scope) => owner is ClassNameSyntax ||
            owner is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Right: IdentifierNameSyntax or ClassNameSyntax } ||
            owner is IdentifierNameSyntax id && scope.LookupTypedef(id.Identifier.ValueText) is { VarKind: UhdmObjectType.ClassVar };

        // A parameter or enumeration label of a class or one of its bases, as in `logic [settings::WIDTH-1:0] data`.
        // Says nothing when there is none: the caller may be trying whether an expression is constant.
        private bool TryMemberConstant(ScopedNameSyntax path, string name, ScopeContext scope, out ConstBits result)
        {
            result = default;
            for (var cls = ClassReceiver(path, scope, scope.ParameterSource ?? new SourceManager()); cls is not null;
                 cls = cls.GetFieldRef("Extends")?.GetFieldRef("Class_typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn"))
            {
                PopulateLocalClass(cls);
                if (!classEnvironments.TryGetValue(cls, out var members)) return false;
                if (members.WideParams.TryGetValue(name, out result)) return true;
                if (members.Params.TryGetValue(name, out long number))
                {
                    result = ConstBits.FromI64(number, 32, true);
                    return true;
                }
                if (members.Enums.TryGetValue(name, out var label))
                {
                    result = label.Bits;
                    return true;
                }
                if (members.Decls.ContainsKey(name) || members.Functions.ContainsKey(name) || members.Typedefs.ContainsKey(name)) return false;
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ConstBits? EvalConstBits(ExpressionSyntax? expr, ScopeContext scope, ConstEvalFrame? frame, int depth = 0, uint contextWidth = 0) =>
            TryEvalConstBits(expr, scope, frame, depth, out var r, contextWidth) ? r : null;

        private bool TryEvalConstBits(ExpressionSyntax? expr, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result, uint contextWidth = 0) =>
            depth == 0 && frame is null && unknownFill == UnknownFill.None
                ? TryEvalWholeBits(expr, scope, out result, contextWidth)
                : TryEvalPartBits(expr, scope, frame, depth, out result, contextWidth);

        // Operands with X and Z digits can still give a known value, as in 4'b1x1 === 4'b1x1.
        private bool TryEvalWholeBits(ExpressionSyntax? expr, ScopeContext scope, out ConstBits result, uint contextWidth)
        {
            bool seen = unknownSeen;
            unknownSeen = false;
            bool known = TryEvalPartBits(expr, scope, null, 0, out result, contextWidth);
            if (!known && unknownSeen &&
                EvalUnknownBits(() => TryEvalPartBits(expr, scope, null, 0, out var bits, contextWidth) ? bits : null) is { HasXZ: false } value)
            {
                result = FromDigits(value.Bin, value.IsSigned);
                known = true;
            }
            unknownSeen = seen || !known && unknownSeen;
            return known;
        }

        private bool TryEvalPartBits(ExpressionSyntax? expr, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result, uint contextWidth)
        {
            while (expr is not null)
            {
                if (expr.Kind == SyntaxKind.ParenthesizedExpression)
                    expr = Unsafe.As<ParenthesizedExpressionSyntax>(expr).Expression;
                else if (expr.Kind == SyntaxKind.MinTypMaxExpression)
                    expr = Unsafe.As<MinTypMaxExpressionSyntax>(expr).Typ;
                else
                    break;
            }
            if (expr is null || depth > 256) { result = default; return false; }
            if (StoredBits(expr, scope, frame, depth) is { } stored)
            {
                result = stored;
                return true;
            }
            if (frame==null && scope.ParameterSource is { } sm &&
                expr is ScopedNameSyntax or InvocationExpressionSyntax &&
                ClassConstant(expr,scope,sm) is ConstBits classBits)
            {
                result=classBits;
                return true;
            }
            if (frame?.EnumTypes!=null && expr is MemberAccessExpressionSyntax or InvocationExpressionSyntax &&
                FrameEnum(expr,scope,frame,depth) is {Text:null} query)
            {
                result=query.Value;
                return true;
            }
            if (frame==null && expr is MemberAccessExpressionSyntax or InvocationExpressionSyntax &&
                (EnumOrder(expr,scope)?.Value ?? (ParameterEnum(expr,scope) is {Text:null} step ? step.Value : null)) is { } order)
            {
                result=order;
                return true;
            }
            switch (expr.Kind)
            {
                case SyntaxKind.IdentifierName:
                {
                    string nm = Unsafe.As<IdentifierNameSyntax>(expr).Identifier.ValueText;
                    if (letArgFrames.Count > 0 && TryLookupLetArgPop(nm, out var subst, out var tail))
                    {
                        letDepth++;
                        result = default;
                        bool ok = subst is ExpressionSyntax se && TryEvalConstBits(se, ScopeOfArgument(nm, tail, scope), frame, depth + 1, out result, contextWidth);
                        if (!ok) result = default;
                        letDepth--;
                        RestoreLetArgFrames(tail);
                        return ok;
                    }
                    if (frame is not null && frame.Vars.TryGetValue(nm, out result))
                    {
                        result = ReadLocal(frame, nm, scope, in result);
                        return IsSet(frame, nm);
                    }
                    if (frame is { AllowNonLocalScalars: true } && scope.LookupDeclType(nm) is TypeInfo gti &&
                        gti.AliasKind == null && gti.Width is > 0 and <= 64 &&
                        gti.VarKind is UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or
                            UhdmObjectType.LogicVar or UhdmObjectType.BitVar or
                            UhdmObjectType.ByteVar or UhdmObjectType.ShortIntVar or UhdmObjectType.LongIntVar)
                    {
                        result = ConstBits.Zero((uint)gti.Width, gti.IsSigned);
                        frame.Vars[nm] = result;
                        return true;
                    }
                    if (frame?.Strings?.TryGetValue(nm,out var localString)==true)
                    {
                        result=StringToConstBits(localString);
                        return true;
                    }
                    if (frame is null && scope.LookupDecl(nm) is { } decl && decl.ObjectType != UhdmObjectType.Parameter)
                    {
                        result = default;
                        return false;
                    }
                    if (unknownLabels && UnknownLabelDigits(scope.LookupEnum(nm)) is { } digits) return TryFillUnknown(digits, out result);
                    if (scope.WideParams.TryGetValue(nm, out result)) return true;
                    if (scope.LookupStringParam(nm) is string sv) { result = StringToConstBits(sv); return true; }
                    return scope.TryLookupWideParam(nm, out result) || TryUnknownParameter(scope.LookupDecl(nm), out result);
                }
                case SyntaxKind.IntegerLiteralExpression:
                {
                    var lit = Unsafe.As<LiteralExpressionSyntax>(expr);
                    string raw = lit.Literal.RawText;
                    if (raw.Length == 1)
                    {
                        uint d = (uint)(raw[0] - '0');
                        if (d <= 9u) { result = ConstBits.FromI64(d, 32, true); return true; }
                    }
                    return TryEvalIntLiteralSlow(lit, out result);
                }
                case SyntaxKind.TimeLiteralExpression:
                {
                    var lit = Unsafe.As<LiteralExpressionSyntax>(expr);
                    if (EvalTimeLiteral(lit.Literal, scope) is double dt && double.IsFinite(dt) &&
                        dt >= long.MinValue && dt <= long.MaxValue)
                    {
                        long lv = (long)Math.Round(dt, MidpointRounding.AwayFromZero);
                        result = ConstBits.FromI64(lv, 64, false);
                        return true;
                    }
                    result = default;
                    return false;
                }
                case SyntaxKind.IdentifierSelectName:
                {
                    var isn = Unsafe.As<IdentifierSelectNameSyntax>(expr);
                    var items = isn.Selectors.Items;
                    if (items.Length == 1 && frame is not null && items[0].Selector is { Kind: SyntaxKind.BitSelect } sel0)
                    {
                        string bname = isn.Identifier.ValueText;
                        if (frame.Arrays.TryGetValue(bname, out var arr) && arr.Dims.Length == 1)
                        {
                            var bs = Unsafe.As<BitSelectSyntax>(sel0);
                            if (!TryEvalConstBits(bs.Expr, scope, frame, depth + 1, out var idxB)) { result = default; return false; }
                            int? li = IsUnknown(in idxB) ? null : arr.LinearIndex1D(idxB.ToIndex());
                            if (li is not int i) return TryMissing(arr.ElemWidth, arr.IsSigned, bname, scope, frame, out result);
                            result = ReadLocal(frame, bname, scope, in arr.Elems[i]);
                            return IsSet(arr, i);
                        }
                    }
                    return TryEvalSelectChainBits(isn.Identifier.ValueText, null, items.AsSpan(), scope, frame, depth, out result);
                }
                case SyntaxKind.ElementSelectExpression:
                {
                    var ese = Unsafe.As<ElementSelectExpressionSyntax>(expr);
                    if (frame is not null && ese.Left.Kind == SyntaxKind.IdentifierName && ese.Select.Selector is { Kind: SyntaxKind.BitSelect } sel0)
                    {
                        string bname = Unsafe.As<IdentifierNameSyntax>(ese.Left).Identifier.ValueText;
                        if (frame.Arrays.TryGetValue(bname, out var arr) && arr.Dims.Length == 1)
                        {
                            var bs = Unsafe.As<BitSelectSyntax>(sel0);
                            if (!TryEvalConstBits(bs.Expr, scope, frame, depth + 1, out var idxB)) { result = default; return false; }
                            int? li = IsUnknown(in idxB) ? null : arr.LinearIndex1D(idxB.ToIndex());
                            if (li is not int i) return TryMissing(arr.ElemWidth, arr.IsSigned, bname, scope, frame, out result);
                            result = ReadLocal(frame, bname, scope, in arr.Elems[i]);
                            return IsSet(arr, i);
                        }
                    }
                    if (RecordArrayValue(ese.Left,scope) is { } field)
                    {
                        result=default;
                        if (ese.Select.Selector is not BitSelectSyntax index ||
                            !TryEvalConstBits(index.Expr,scope,frame,depth+1,out var subscript) ||
                            field.LinearIndex1D(subscript.ToIndex()) is not int offset) return false;
                        TraceUnknown(in subscript);
                        result=field.Elems[offset];
                        return true;
                    }
                    return TryEvalElementSelectBits(expr, scope, frame, depth, out result);
                }
                case SyntaxKind.AddExpression:
                case SyntaxKind.SubtractExpression:
                case SyntaxKind.MultiplyExpression:
                case SyntaxKind.DivideExpression:
                case SyntaxKind.ModExpression:
                case SyntaxKind.PowerExpression:
                case SyntaxKind.BinaryAndExpression:
                case SyntaxKind.BinaryOrExpression:
                case SyntaxKind.BinaryXorExpression:
                case SyntaxKind.BinaryXnorExpression:
                case SyntaxKind.LessThanExpression:
                case SyntaxKind.LessThanEqualExpression:
                case SyntaxKind.GreaterThanExpression:
                case SyntaxKind.GreaterThanEqualExpression:
                case SyntaxKind.LogicalShiftLeftExpression:
                case SyntaxKind.ArithmeticShiftLeftExpression:
                case SyntaxKind.LogicalShiftRightExpression:
                case SyntaxKind.ArithmeticShiftRightExpression:
                    return TryEvalBinaryBits(Unsafe.As<BinaryExpressionSyntax>(expr), scope, frame, depth, out result, contextWidth);
                default:
                    return TryEvalConstBitsSlow(expr, scope, frame, depth, out result, contextWidth);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryEvalIntLiteralSlow(LiteralExpressionSyntax lit, out ConstBits result)
        {
            if (TryWideIntLiteral(lit, out result)) return true;
            if (lit.Literal.IntValue?.AsUInt64() is ulong iu) { result = ConstBits.FromI64(unchecked((long)iu), 32, true); return true; }
            if (ParseIntText(lit.Literal.RawText) is long iv) { result = ConstBits.FromI64(iv, 32, true); return true; }
            return false;
        }

        // An unsized decimal is at least 32 bits (IEEE 1800-2023 5.7.1).
        // One that needs more than 64 keeps every bit, plus a clear sign bit.
        private static bool TryWideIntLiteral(LiteralExpressionSyntax lit, out ConstBits result)
        {
            if (lit.Literal.IntValue is not { BitWidth: > 64 and < 65536 } value) { result = default; return false; }
            var words = new ulong[value.BitWidth / 64 + 1];
            for (uint i = 0; i < value.BitWidth; i++)
                if (value.GetBit(i) == Vfe.Numeric.Logic.One) words[i / 64] |= 1UL << (int)(i % 64);
            result = ConstBits.FromWords(words, value.BitWidth + 1, true);
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryEvalElementSelectBits(ExpressionSyntax expr, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result)
        {
            InlineSelects8 stk = default;
            int count = 0;
            List<ElementSelectSyntax>? overflow = null;
            ExpressionSyntax? cur = expr;
            while (cur is not null && cur.Kind == SyntaxKind.ElementSelectExpression)
            {
                var ese = Unsafe.As<ElementSelectExpressionSyntax>(cur);
                if (overflow is not null) overflow.Add(ese.Select);
                else if (count < 8) stk[count++] = ese.Select;
                else
                {
                    overflow = [with(capacity: 16)];
                    for (int i = 0; i < count; i++) overflow.Add(stk[i]!);
                    overflow.Add(ese.Select);
                }
                cur = ese.Left;
            }
            string bname = cur is not null && cur.Kind == SyntaxKind.IdentifierName
                ? Unsafe.As<IdentifierNameSyntax>(cur).Identifier.ValueText : string.Empty;
            if (overflow is not null)
            {
                overflow.Reverse();
                return TryEvalSelectChainBits(bname, cur, CollectionsMarshal.AsSpan(overflow), scope, frame, depth, out result);
            }
            Span<ElementSelectSyntax> span = MemoryMarshal.CreateSpan(ref stk[0]!, count);
            span.Reverse();
            return TryEvalSelectChainBits(bname, cur, span, scope, frame, depth, out result);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryEvalBinaryBits(BinaryExpressionSyntax b, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result, uint contextWidth = 0)
        {
            if (b.Kind is SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression
                or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression)
            {
                if (frame is null)
                {
                    double? drl = EvalConstReal(b.Left, scope, depth + 1);
                    double? drr = EvalConstReal(b.Right, scope, depth + 1);
                    if (drl is not null || drr is not null)
                    {
                        double? lvR = drl ?? (TryEvalConstBits(b.Left, scope, frame, depth + 1, out var lcb)
                            ? RealOf(in lcb)
                            : (EvalConst(b.Left, scope) is long liR ? liR : null));
                        double? rvR = drr ?? (TryEvalConstBits(b.Right, scope, frame, depth + 1, out var rcb)
                            ? RealOf(in rcb)
                            : (EvalConst(b.Right, scope) is long riR ? riR : null));
                        if (lvR is double dl && rvR is double dr)
                        {
                            bool rres = b.Kind switch
                            {
                                SyntaxKind.LessThanExpression => dl < dr,
                                SyntaxKind.LessThanEqualExpression => dl <= dr,
                                SyntaxKind.GreaterThanExpression => dl > dr,
                                SyntaxKind.GreaterThanEqualExpression => dl >= dr,
                                _ => false,
                            };
                            result = ConstBits.FromU64(rres ? 1UL : 0UL, 1, false);
                            return true;
                        }
                        result = default;
                        return false;
                    }
                }
                if (!TryEvalOperandPair(b.Left, b.Right, scope, frame, depth, out var rl, out var rr))
                {
                    result = default;
                    return false;
                }
                int order = ConstBits.Cmp(in rl, in rr);
                result = Ordered(in rl, in rr, b.Kind switch
                {
                    SyntaxKind.LessThanExpression => order < 0,
                    SyntaxKind.LessThanEqualExpression => order <= 0,
                    SyntaxKind.GreaterThanExpression => order > 0,
                    _ => order >= 0,
                });
                return true;
            }
            return TryEvalContextBits(b, scope, frame, depth, contextWidth, out result);
        }

        private double RealOf(in ConstBits value)
        {
            TraceUnknown(in value);
            return value.IsSigned ? value.ToI64() : value.ToU64();
        }

        private static bool TryLookupHierarchicalParam(ScopeContext startScope, IReadOnlyList<string> parts,
            out ConstBits bits, out double? realVal, out string? strVal)
        {
            bits = default;
            realVal = null;
            strVal = null;
            if (parts.Count < 2) return false;
            ScopeContext? firstChild = null;
            for (ScopeContext? anchor = startScope; anchor is not null; anchor = anchor.Parent)
            {
                if (anchor.ChildScopes.TryGetValue(parts[0], out firstChild))
                    break;
            }
            if (firstChild is null) return false;
            ScopeContext cur = firstChild;
            int pi = 1;
            while (pi < parts.Count - 1 && cur.ChildScopes.TryGetValue(parts[pi], out var next))
            {
                cur = next;
                pi++;
            }
            if (cur.Decls.TryGetValue(parts[pi], out var existingDecl) &&
                existingDecl.ObjectType is not (UhdmObjectType.Parameter or UhdmObjectType.TypeParameter))
                return false;
            string tail = pi == parts.Count - 1 ? parts[pi] : string.Join('.', parts.Skip(pi));
            if (cur.WideParams.TryGetValue(tail, out bits)) return true;
            if (cur.Params.TryGetValue(tail, out long pv))
            {
                bits = ConstBits.FromI64(pv, 32, true);
                return true;
            }
            if (pi == parts.Count - 1 && cur.RealParams.TryGetValue(tail, out double rv))
            {
                realVal = rv;
                return true;
            }
            if (pi == parts.Count - 1 && cur.StringParams.TryGetValue(tail, out string? sv))
            {
                strVal = sv;
                return true;
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryEvalConstBitsSlow(ExpressionSyntax expr, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result, uint contextWidth = 0)
        {
            result = default;
            switch (expr.Kind)
            {
                case SyntaxKind.IntegerVectorExpression:
                    if (ParseVectorLiteralBits(Unsafe.As<IntegerVectorExpressionSyntax>(expr)) is ConstBits vb) { result = vb; return true; }
                    return TryUnknownLiteral(expr, scope, contextWidth, out result);
                case SyntaxKind.UnbasedUnsizedLiteralExpression:
                {
                    var lit = Unsafe.As<LiteralExpressionSyntax>(expr);
                    uint w = contextWidth > 0 ? contextWidth : 1u;
                    if (lit.Literal.RawText == "'0") { result = ConstBits.Zero(w, false); return true; }
                    if (lit.Literal.RawText == "'1") { result = ConstBits.Ones(w, false); return true; }
                    return TryUnknownLiteral(expr, scope, contextWidth, out result);
                }
                case SyntaxKind.StringLiteralExpression:
                {
                    var lit = Unsafe.As<LiteralExpressionSyntax>(expr);
                    result = StringToConstBits(lit.Literal.ValueText);
                    return true;
                }
                case SyntaxKind.MemberAccessExpression:
                {
                    var ma = Unsafe.As<MemberAccessExpressionSyntax>(expr);
                    if (TryVifTypeParam(ma.Left, ma.Name.ValueText, scope, null, out result)) return true;
                    var parts = new List<string>(4);
                    if (CollectDottedPartsEval(expr, scope, parts) && parts.Count >= 2)
                    {
                        string dotted = string.Join('.', parts);
                        if (TryInterfaceConstant(scope,parts,out result)) return true;
                        if (scope.TryLookupWideParam(dotted, out result)) return true;
                        if (TryLookupHierarchicalParam(scope, parts, out var hBits, out var hReal, out var hStr) &&
                            hReal is null && hStr is null)
                        {
                            result = hBits;
                            return true;
                        }
                    }
                    if (!TryEvalConstBits(ma.Left, scope, frame, depth + 1, out var baseBits)) return false;
                    if (ResolveExprStructTypespec(ma.Left, scope) is not { } sts) return false;
                    if (FindStructMemberRange(sts, ma.Name.ValueText) is not (uint hi, uint lo, var mts)) return false;
                    if (hi < lo) return false;
                    uint mw = hi - lo + 1;
                    bool msg = IsSignedType(mts);
                    var mb = ConstBits.Zero(mw, msg);
                    for (uint b = 0; b < mw; b++)
                        if (baseBits.GetBit(lo + b)) mb.SetBit(b, true);
                    // A two-state member of a four-state structure has no X when it is read (7.2.1).
                    result = unknownFill != UnknownFill.None && IsTwoStateTypespec(mts) ? DropUnknown(in mb) : mb;
                    return true;
                }
                case SyntaxKind.ScopedName:
                {
                    var sn = Unsafe.As<ScopedNameSyntax>(expr);
                    if (sn.Separator.Kind == TokenKind.Dot && sn.Right is IdentifierNameSyntax vifSym &&
                        TryVifTypeParam(sn.Left, vifSym.Identifier.ValueText, scope, null, out result))
                        return true;
                    if (sn is { Separator.Kind: TokenKind.DoubleColon, Right: IdentifierNameSyntax constant } && NamesClass(sn.Left, scope))
                        return TryMemberConstant(sn, constant.Identifier.ValueText, scope, out result);
                    if (IsUnitScopeRef(sn.Left) &&
                        sn.Right is IdentifierNameSyntax uSym)
                    {
                        string unm = uSym.Identifier.ValueText;
                        if (rootScope.LookupWideParam(unm) is ConstBits uwb) { result = uwb; return true; }
                        if (rootScope.LookupParam(unm) is long upv) { result = ConstBits.FromI64(upv, 32, true); return true; }
                        return false;
                    }
                    if (sn.Left is IdentifierNameSyntax pkg && sn.Right is IdentifierSelectNameSyntax isn)
                    {
                        string pn = pkg.Identifier.ValueText;
                        string sname = isn.Identifier.ValueText;
                        EnsurePackageElaborated(pn);
                        var tmp = new ScopeContext { Parent = scope };
                        if (pkgWideParams.TryGetValue(pn, out var wm) && wm.TryGetValue(sname, out var wb))
                            tmp.WideParams[sname] = wb;
                        if (pkgParams.TryGetValue(pn, out var pm) && pm.TryGetValue(sname, out long pv))
                            tmp.Params[sname] = pv;
                        if (pkgParamPackedDims.TryGetValue(pn, out var pdm) && pdm.TryGetValue(sname, out var pd))
                            tmp.ParamPackedDims[sname] = pd;
                        if (pkgConstArrays.TryGetValue(pn, out var cam) && cam.TryGetValue(sname, out var ca))
                            tmp.ConstArrays[sname] = ca;
                        if (PackageDeclaration(pn, sname) is { } declaration && UnknownParameterDigits(declaration) is not null)
                            tmp.Decls[sname] = declaration;
                        return TryEvalSelectChainBits(sname, null, isn.Selectors.Items.AsSpan(), tmp, frame, depth, out result);
                    }
                    if (sn.Left is IdentifierNameSyntax pkg2 && sn.Right is IdentifierNameSyntax sym2)
                    {
                        string pn = pkg2.Identifier.ValueText;
                        string sname = sym2.Identifier.ValueText;
                        EnsurePackageElaborated(pn);
                        if (unknownLabels && UnknownLabelDigits(PackageLabel(pn, sname)) is { } digits) return TryFillUnknown(digits, out result);
                        if (pkgWideParams.TryGetValue(pn, out var wm) && wm.TryGetValue(sname, out result)) return true;
                        if (pkgEnums.TryGetValue(pn, out var em) && em.TryGetValue(sname, out var ec))
                        {
                            result = ec.Bits;
                            return true;
                        }
                        if (pkgStringParams.TryGetValue(pn, out var sm2) && sm2.TryGetValue(sname, out var sv2))
                        {
                            result = StringToConstBits(sv2);
                            return true;
                        }
                        if (pkgParams.TryGetValue(pn, out var pm) && pm.TryGetValue(sname, out long pv))
                        {
                            result = ConstBits.FromI64(pv, 32, true);
                            return true;
                        }
                        return TryUnknownParameter(PackageDeclaration(pn, sname), out result);
                    }
                    return false;
                }
                case SyntaxKind.ConcatenationExpression:
                {
                    var ce = Unsafe.As<ConcatenationExpressionSyntax>(expr);
                    List<ConstBits> parts = [with(capacity: 4)];
                    ulong total = 0;
                    foreach (var e in ce.Expressions.Nodes)
                    {
                        if (!TryEvalConstBits(e, scope, frame, depth + 1, out var pv) || (total += pv.Width) > ConstBits.MaxWidth) return false;
                        if (pv.Width > 0) parts.Add(pv);
                    }
                    result = ConstBits.Concat(CollectionsMarshal.AsSpan(parts));
                    return true;
                }
                case SyntaxKind.MultipleConcatenationExpression:
                {
                    var mce = Unsafe.As<MultipleConcatenationExpressionSyntax>(expr);
                    if (!TryEvalConstBits(mce.Expression, scope, frame, depth + 1, out var cntB)) return false;
                    TraceUnknown(in cntB);
                    long c = cntB.ToI64();
                    if (c < 0) return false;
                    if (options.ReplicationLimit > 0 && c > options.ReplicationLimit)
                    {
                        AddError($"VFE_REPLICATION_LIMIT replication count {c} exceeds limit {options.ReplicationLimit}");
                        return false;
                    }
                    if (c == 0) { result = ConstBits.Zero(0, false); return true; }
                    if (!TryEvalConstBits(mce.Concatenation, scope, frame, depth + 1, out var body) ||
                        (ulong)c * body.Width > ConstBits.MaxWidth) return false;
                    result = ConstBits.Replicate((uint)c, in body);
                    return true;
                }
                case SyntaxKind.UnaryPlusExpression:
                case SyntaxKind.UnaryMinusExpression:
                case SyntaxKind.UnaryBitwiseNotExpression:
                    return TryEvalContextBits(expr, scope, frame, depth, contextWidth, out result);
                case SyntaxKind.UnaryLogicalNotExpression:
                case SyntaxKind.UnaryBitwiseAndExpression:
                case SyntaxKind.UnaryBitwiseNandExpression:
                case SyntaxKind.UnaryBitwiseOrExpression:
                case SyntaxKind.UnaryBitwiseNorExpression:
                case SyntaxKind.UnaryBitwiseXorExpression:
                case SyntaxKind.UnaryBitwiseXnorExpression:
                {
                    var un = Unsafe.As<PrefixUnaryExpressionSyntax>(expr);
                    if (!TryEvalConstBits(un.Operand, scope, frame, depth + 1, out var v)) return false;
                    uint ones = v.PopCount();
                    result = expr.Kind switch
                    {
                        SyntaxKind.UnaryLogicalNotExpression or SyntaxKind.UnaryBitwiseOrExpression or SyntaxKind.UnaryBitwiseNorExpression => Truth(in v),
                        SyntaxKind.UnaryBitwiseAndExpression or SyntaxKind.UnaryBitwiseNandExpression =>
                            Settle(UnknownRule.ReduceAnd, in v, in v, OneBit(ones == v.Width)),
                        _ => Settle(UnknownRule.ReduceXor, in v, in v, OneBit((ones & 1u) != 0)),
                    };
                    if (expr.Kind is SyntaxKind.UnaryLogicalNotExpression or SyntaxKind.UnaryBitwiseNandExpression or
                        SyntaxKind.UnaryBitwiseNorExpression or SyntaxKind.UnaryBitwiseXnorExpression) result = Invert(in result);
                    return true;
                }
                case SyntaxKind.EqualityExpression:
                case SyntaxKind.InequalityExpression:
                case SyntaxKind.CaseEqualityExpression:
                case SyntaxKind.CaseInequalityExpression:
                case SyntaxKind.WildcardEqualityExpression:
                case SyntaxKind.WildcardInequalityExpression:
                {
                    var b = Unsafe.As<BinaryExpressionSyntax>(expr);
                    bool isEq = b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.CaseEqualityExpression or SyntaxKind.WildcardEqualityExpression;
                    if (b.Kind is not (SyntaxKind.WildcardEqualityExpression or SyntaxKind.WildcardInequalityExpression) &&
                        TryCompareTypeRefs(b.Left, b.Right, scope, out bool typeEq))
                    {
                        result = ConstBits.FromU64((isEq ? typeEq : !typeEq) ? 1UL : 0UL, 1, false);
                        return true;
                    }
                    if (frame==null && b.Kind is not (SyntaxKind.WildcardEqualityExpression or SyntaxKind.WildcardInequalityExpression)
                        && EqualIntArrays(b,scope) is bool same)
                    {
                        result=ConstBits.FromU64(isEq==same ? 1UL : 0UL,1,false);
                        return true;
                    }
                    if (frame is null)
                    {
                        double? drl = EvalConstReal(b.Left, scope, depth + 1);
                        double? drr = EvalConstReal(b.Right, scope, depth + 1);
                        if (drl is not null || drr is not null)
                        {
                            double? lvR = drl ?? (TryEvalConstBits(b.Left, scope, frame, depth + 1, out var lcb)
                                ? RealOf(in lcb)
                                : (EvalConst(b.Left, scope) is long liR ? liR : null));
                            double? rvR = drr ?? (TryEvalConstBits(b.Right, scope, frame, depth + 1, out var rcb)
                                ? RealOf(in rcb)
                                : (EvalConst(b.Right, scope) is long riR ? riR : null));
                            if (lvR is double dl && rvR is double dr)
                            {
                                bool req = dl == dr;
                                result = ConstBits.FromU64((isEq ? req : !req) ? 1UL : 0UL, 1, false);
                                return true;
                            }
                            return false;
                        }
                    }
                    if (b.Left.Kind != SyntaxKind.IntegerLiteralExpression && b.Right.Kind != SyntaxKind.IntegerLiteralExpression &&
                        EvalConstString(b.Left, scope, frame, depth+1) is string ls && EvalConstString(b.Right, scope, frame, depth+1) is string rs)
                    {
                        bool eq = EqualConstantText(b,scope,ls,rs);
                        result = ConstBits.FromU64((isEq ? eq : !eq) ? 1UL : 0UL, 1, false);
                        return true;
                    }
                    if (!TryEvalOperandPair(b.Left, b.Right, scope, frame, depth, out var bl, out var br))
                    {
                        if (b.Kind is not (SyntaxKind.WildcardEqualityExpression or SyntaxKind.WildcardInequalityExpression) ||
                            !TryEvalConstBits(b.Left, scope, frame, depth + 1, out bl) ||
                            unknownFill != UnknownFill.None || !TryMatchUnknown(in bl, b.Right, scope, frame, depth, WildcardRule.All, out bool holds, b.Left)) return false;
                        result = ConstBits.FromU64(isEq == holds ? 1UL : 0UL, 1, false);
                        return true;
                    }
                    result = Matched(b.Kind switch
                    {
                        SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression => UnknownRule.Equal,
                        SyntaxKind.CaseEqualityExpression or SyntaxKind.CaseInequalityExpression => UnknownRule.Same,
                        _ => UnknownRule.Wildcard,
                    }, in bl, in br);
                    if (!isEq) result = Invert(in result);
                    return true;
                }
                case SyntaxKind.LogicalAndExpression:
                case SyntaxKind.LogicalOrExpression:
                case SyntaxKind.LogicalImplicationExpression:
                case SyntaxKind.LogicalEquivalenceExpression:
                {
                    var b = Unsafe.As<BinaryExpressionSyntax>(expr);
                    if (!TryEvalConstBits(b.Left, scope, frame, depth + 1, out var bl)) return false;
                    // The right side doesn't have to be constant if the left one decides.
                    var left = Truth(in bl);
                    if (b.Kind == SyntaxKind.LogicalImplicationExpression) left = Invert(in left);
                    if (b.Kind != SyntaxKind.LogicalEquivalenceExpression && !IsUnknown(in left) &&
                        left.IsNonZero == (b.Kind != SyntaxKind.LogicalAndExpression)) { result = left; return true; }
                    if (!TryEvalConstBits(b.Right, scope, frame, depth + 1, out var br)) return false;
                    var right = Truth(in br);
                    result = b.Kind switch
                    {
                        SyntaxKind.LogicalAndExpression => Both(in left, in right),
                        SyntaxKind.LogicalEquivalenceExpression => Matched(UnknownRule.Equal, in left, in right),
                        _ => Either(in left, in right),
                    };
                    return true;
                }
                case SyntaxKind.ConditionalExpression:
                    return TryEvalContextBits(expr, scope, frame, depth, contextWidth, out result);
                case SyntaxKind.InsideExpression:
                    return TryEvalInsideBits(Unsafe.As<InsideExpressionSyntax>(expr), scope, frame, depth, out result);
                case SyntaxKind.StreamingConcatenationExpression:
                    return TryEvalStreamBits(Unsafe.As<StreamingConcatenationExpressionSyntax>(expr), scope, frame, depth, contextWidth, out result);
                case SyntaxKind.CastExpression:
                {
                    var castE = Unsafe.As<CastExpressionSyntax>(expr);
                    // A type reference can denote a handle or string. Leave
                    // these to typed lowering rather than folding to 32 bits.
                    if (castE.Left is TypeReferenceSyntax reference)
                    {
                        if (reference.Expr is not IdentifierNameSyntax id ||
                            scope.LookupDecl(id.Identifier.ValueText)?.ObjectType==UhdmObjectType.ArrayVar ||
                            (scope.LookupDeclType(id.Identifier.ValueText) ?? scope.LookupTypedef(id.Identifier.ValueText))
                            is not {AliasKind:null,Width:>=1 and <=65536} target ||
                            target.VarKind is UhdmObjectType.ChandleVar or UhdmObjectType.ClassVar or
                                UhdmObjectType.StringVar or UhdmObjectType.RealVar or UhdmObjectType.ShortRealVar ||
                            !TryEvalConstBits(castE.Right.Expression,scope,frame,depth+1,out var value,(uint)target.Width)) return false;
                        result=CoerceParamBits(castE.Right.Expression,value,((uint)target.Width,target.IsSigned));
                        if (target.IsTwoState) result=DropUnknown(in result);
                        return true;
                    }
                    // IEEE 1800 6.24.1: cast target width propagates as contextWidth into the operand.
                    if (TryEvalConstBits(castE.Left, scope, frame, depth + 1, out var wv) && wv.ToI64() > 0)
                    {
                        TraceUnknown(in wv);
                        uint tw = (uint)Math.Clamp(wv.ToI64(), 1L, 65536L);
                        if (!TryEvalConstBits(castE.Right.Expression, scope, frame, depth + 1, out var innerW, tw)) return false;
                        result = CoerceParamBits(castE.Right.Expression, innerW, (tw, innerW.IsSigned));
                        return true;
                    }
                    if (CastType(castE.Left, scope) is { } dts)
                    {
                        if (dts.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType
                            or SyntaxKind.StringType or SyntaxKind.CHandleType or SyntaxKind.EventType)
                            return false;
                        if (dts is not NamedTypeSyntax)
                        {
                            var (w, s) = ResolveTypeWidthConst(dts, scope);
                            if (!TryEvalConstBits(castE.Right.Expression, scope, frame, depth + 1, out var innerD, w) &&
                                !TryEvalRealToBits(castE.Right.Expression, scope, frame, depth + 1, out innerD)) return false;
                            result = CoerceParamBits(castE.Right.Expression, innerD, (w, s));
                            if (dts.Kind is SyntaxKind.BitType or SyntaxKind.ByteType or SyntaxKind.ShortIntType or SyntaxKind.IntType or SyntaxKind.LongIntType)
                                result = DropUnknown(in result);
                            return true;
                        }
                    }
                    if (TryResolveTypeExpr(castE.Left, scope, null, new SourceManager()) is TypeInfo ti)
                    {
                        if (ti.AliasKind is not null || ti.VarKind is UhdmObjectType.StringVar or UhdmObjectType.RealVar or
                            UhdmObjectType.ShortRealVar or UhdmObjectType.ClassVar or UhdmObjectType.ChandleVar or UhdmObjectType.NamedEvent ||
                            (UnwrapToStructTypespec(ti.Typespec) is { ObjectType: UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec } st &&
                             !st.GetFieldBool("VpiPacked"))) return false;
                        uint tw = (uint)Math.Clamp(ti.Width, 1L, 65536L);
                        if (!TryEvalConstBits(castE.Right.Expression, scope, frame, depth + 1, out var innerT, tw) &&
                                !TryEvalRealToBits(castE.Right.Expression, scope, frame, depth + 1, out innerT)) return false;
                        result = CoerceParamBits(castE.Right.Expression, innerT, (tw, ti.IsSigned));
                        if (ti.IsTwoState) result = DropUnknown(in result);
                        return true;
                    }
                    if (castE.Left is NamedTypeSyntax) return false;
                    if (!TryEvalConstBits(castE.Right.Expression, scope, frame, depth + 1, out var inner)) return false;
                    result = inner;
                    return true;
                }
                case SyntaxKind.SignedCastExpression:
                {
                    var scastE = Unsafe.As<SignedCastExpressionSyntax>(expr);
                    if (!TryEvalConstBits(scastE.Inner.Expression, scope, frame, depth + 1, out var inner)) return false;
                    inner.IsSigned = scastE.Signing.Kind == TokenKind.SignedKeyword;
                    result = inner;
                    return true;
                }
                case SyntaxKind.InvocationExpression:
                {
                    var inv = Unsafe.As<InvocationExpressionSyntax>(expr);
                    if (inv.Left is SystemNameSyntax sysSn)
                    {
                        string sfn = sysSn.SystemIdentifier.ValueText;
                        var arg0 = inv.Arguments?.Parameters.FirstNode;
                        var inner0 = arg0 is OrderedArgumentSyntax oa ? UnwrapPropExpr(oa.Expr) : null;
                        if (inner0 is not null)
                        {
                            if (frame is not null && inner0 is IdentifierNameSyntax local && LocalQuery(sfn, local.Identifier.ValueText, inv, scope, frame, depth) is long answer)
                            {
                                result = ConstBits.FromI64(answer, 32, sfn != "$sizeof");
                                return true;
                            }
                            if (sfn is "$signed" or "$unsigned" && TryEvalConstBits(inner0, scope, frame, depth + 1, out var sv))
                            {
                                sv.IsSigned = sfn == "$signed";
                                result = sv;
                                return true;
                            }
                            if (sfn == "$clog2" && TryEvalConstBits(inner0, scope, frame, depth + 1, out var cv))
                            {
                                result = Settle(UnknownRule.Arithmetic, in cv, in cv, ConstBits.FromI64(cv.Clog2(), 32, true));
                                return true;
                            }
                            // Truncation toward zero (20.5), unlike a cast or an assignment, which round.
                            if (sfn == "$rtoi" && EvalConstReal(inner0, scope, depth + 1, null, frame) is double whole && Math.Abs(whole) < 9.2e18)
                            {
                                result = ConstBits.FromI64((int)(long)whole, 32, true);
                                return true;
                            }
                            if (sfn == "$countones" && TryEvalConstBits(inner0, scope, frame, depth + 1, out var cov))
                            {
                                result = ConstBits.FromI64(DropUnknown(in cov).PopCount(), 32, true);
                                return true;
                            }
                            if (sfn == "$countbits") return TryEvalCountBits(inv, scope, frame, depth, out result);
                            if (sfn == "$onehot" && TryEvalConstBits(inner0, scope, frame, depth + 1, out var ohv))
                            {
                                result = OneBit(DropUnknown(in ohv).PopCount() == 1);
                                return true;
                            }
                            if (sfn == "$onehot0" && TryEvalConstBits(inner0, scope, frame, depth + 1, out var oh0v))
                            {
                                result = OneBit(DropUnknown(in oh0v).PopCount() <= 1);
                                return true;
                            }
                            if (sfn == "$isunknown" && TryEvalConstBits(inner0, scope, frame, depth + 1, out var asked))
                            {
                                result = OneBit(IsUnknown(in asked));
                                return true;
                            }
                            if (sfn == "$isunbounded")
                            {
                                bool locallyShadowed = frame != null && inner0 is IdentifierNameSyntax idUnb &&
                                    frame.Vars.ContainsKey(idUnb.Identifier.ValueText);
                                bool isUnb = !locallyShadowed && IsUnboundedExpr(inner0, scope);
                                result = ConstBits.FromU64(isUnb ? 1UL : 0UL, 1, false);
                                return true;
                            }
                            if (sfn is "$is_signed" or "$sizeof" && inv.Arguments?.Parameters.Count != 1) return false;
                            if (sfn == "$is_signed" && QuerySigned(inner0, scope, frame, depth + 1) is bool argSigned)
                            {
                                result = ConstBits.FromU64(argSigned ? 1UL : 0UL, 1, false);
                                return true;
                            }
                            if (sfn is "$bits" or "$sizeof")
                            {
                                // The scope doesn't know the variables of the function that is being evaluated.
                                if (frame is not null && inner0 is not DataTypeSyntax &&
                                    TryGetConstOperandType(inner0, scope, frame, depth + 1, out uint operandWidth, out _))
                                {
                                    result = ConstBits.FromI64(operandWidth, 32, sfn == "$bits");
                                    return true;
                                }
                                if (EvalBitsOfExpr(inner0, scope) is long bw)
                                {
                                    result = ConstBits.FromI64(bw, 32, sfn == "$bits");
                                    return true;
                                }
                                if (TryEvalConstBits(inner0, scope, frame, depth + 1, out var bvBits))
                                {
                                    result = ConstBits.FromI64(bvBits.Width, 32, sfn == "$bits");
                                    return true;
                                }
                                return false;
                            }
                        }
                    }
                    // Buffer observations only for the outer parameter calculation.
                    // Failed or speculative folds must not print partial traces.
                    List<int>? displays=depth==0 && frame==null && scope.ParameterSource!=null ? [] : null;
                    if (TryFoldConstCall(inv, scope, frame, depth + 1,displays:displays) is ConstBits folded)
                    {
                        if (displays is {Count:>0}) db.ParameterDisplays.AddRange(displays);
                        result = folded;
                        return true;
                    }
                    if (frame is null && !unknownSeen && (inv.Left is SystemNameSyntax || depth == 0 && evalConstDepth == 0) && EvalConst(expr, scope) is long iv2)
                    {
                        result = ConstBits.FromI64(iv2, 32, true);
                        TraceUnknown(in result);
                        return true;
                    }
                    return false;
                }
                default:
                    return false;
            }
        }

        private int runtimeOpportunisticFold;
        private int constCallDepth;
        // Deep enough for ordinary recursion. The stack check covers calls inside tall expressions.
        private const int MaxConstCallDepth = 4096;
        private bool CanNestConstCall => constCallDepth < MaxConstCallDepth && RuntimeHelpers.TryEnsureSufficientExecutionStack();
        // ConstBits has no x or z, so folding a run-time call with such an argument
        // would treat it as 0. The simulator knows its own value set.
        private bool HasUnknownBits(ExpressionSyntax expr, ScopeContext scope) =>
            expr is IdentifierNameSyntax id && scope.LookupEnum(id.Identifier.ValueText) is { } constant
                ? constant.Node.GetFieldString("VpiValue") is { } text && text.StartsWith("BIN:", StringComparison.Ordinal) &&
                    text.AsSpan(4).IndexOfAny('x', 'z') >= 0
                : TryEvalFourStatePart(expr, scope, null) is { HasXZ: true };
        private ConstBits? TryFoldConstCall(InvocationExpressionSyntax inv, ScopeContext scope, ConstEvalFrame? frame, int depth,Action<string>? capture=null,List<int>? displays=null)
        {
            if (depth > 256 || !CanNestConstCall || constCallSuppression > 0 || inv.Left is SystemNameSyntax) return null;
            var fdecl = CalledFunction(inv.Left, scope, out var fnOuter);
            if (fdecl is null || fdecl.Kind != SyntaxKind.FunctionDeclaration) return null;
            if (capture!=null && fdecl.Prototype.ReturnType?.Kind!=SyntaxKind.StringType) return null;
            var formals = new List<(string Name, ExpressionSyntax? Default)>();
            if (fdecl.Prototype.PortList is not null)
            {
                foreach (var pb in fdecl.Prototype.PortList.Ports.Nodes)
                    if (pb is FunctionPortSyntax { Declarator: { } decl })
                        formals.Add((decl.Name.ValueText, decl.Initializer?.Expr));
            }
            else
            {
                foreach (var item in fdecl.Items.Items)
                    if (item is PortDeclarationSyntax pd)
                        foreach (var decl in pd.Declarators.Nodes)
                            formals.Add((decl.Name.ValueText, decl.Initializer?.Expr));
            }
            int formalCount = formals.Count;
            var boundExpr = new ExpressionSyntax?[formalCount];
            var boundAssigned = new bool[formalCount];
            var explicitDefault = new bool[formalCount];
            if (inv.Arguments is not null)
            {
                int posIdx = 0;
                bool sawNamed = false;
                foreach (var a in inv.Arguments.Parameters.Nodes)
                {
                    switch (a)
                    {
                        case OrderedArgumentSyntax oa:
                            if (sawNamed || posIdx >= formalCount) return null;
                            boundExpr[posIdx] = UnwrapPropExpr(oa.Expr);
                            if (boundExpr[posIdx] is null) return null;
                            boundAssigned[posIdx] = true;
                            posIdx++;
                            break;
                        case EmptyArgumentSyntax:
                            if (sawNamed || posIdx >= formalCount) return null;
                            explicitDefault[posIdx] = true;
                            boundAssigned[posIdx] = true;
                            posIdx++;
                            break;
                        case NamedArgumentSyntax na:
                            sawNamed = true;
                            int idx = -1;
                            string fname = na.Name.ValueText;
                            for (int k = 0; k < formalCount; k++)
                                if (formals[k].Name == fname) { idx = k; break; }
                            if (idx < 0 || boundAssigned[idx]) return null;
                            boundAssigned[idx] = true;
                            if (UnwrapPropExpr(na.Expr) is { } ne) boundExpr[idx] = ne;
                            else explicitDefault[idx] = true;
                            break;
                        default:
                            return null;
                    }
                }
            }
            int lastProvided = -1;
            for (int i = formalCount - 1; i >= 0; i--)
                if (boundAssigned[i]) { lastProvided = i; break; }
            List<ConstBits> args = [with(capacity: formalCount)];
            Dictionary<string, LocalConstArray>? arrayArgs = null;
            for (int i = 0; i < formalCount; i++)
            {
                if (boundExpr[i] is { } ae)
                {
                    if (ae is IdentifierNameSyntax arrActual &&
                        scope.LookupConstArray(arrActual.Identifier.ValueText) is { Dims.Length: 1, ElemStructTs: null } srcArr)
                    {
                        if (GetFormalDeclarator(fdecl, i) is var (fDt, fDecl) && fDecl.Dimensions.Count == 1)
                        {
                            long fLeft = 0, fRight = srcArr.Elems.Length - 1;
                            if (fDecl.Dimensions[0].Specifier is not null)
                            {
                                if (EvalDimRange(fDecl.Dimensions[0], fnOuter, false) is not { } fRange ||
                                    Math.Abs((decimal)fRange.Left - fRange.Right) + 1 != srcArr.Elems.Length)
                                    return null;
                                (fLeft, fRight) = fRange;
                            }
                            var (fw, fs) = ResolveTypeWidthConst(fDt, fnOuter);
                            var copied = new ConstBits[srcArr.Elems.Length];
                            // IEEE 1800-2023 7.6: LocalConstArray stores Elems[0] at Dim0Left (left-to-right).
                            for (int k = 0; k < srcArr.Elems.Length; k++)
                                copied[k] = srcArr.Elems[k].Resize(fw, fs);
                            (arrayArgs ??= new(StringComparer.Ordinal))[formals[i].Name] = new LocalConstArray(
                                fw, fs, [new ArrayDim(fLeft, fRight, Math.Min(fLeft, fRight), copied.Length, 1)], copied)
                                { ElemDims = SelectAxes(fDt, fnOuter) };
                            args.Add(ConstBits.Zero(1, false));
                            continue;
                        }
                    }
                    var declared = GetFormalDeclarator(fdecl, i);
                    // The items of a pattern for an array are its elements, not members of the element type.
                    if (declared is var (elementType, array) && StripParens(ae) is AssignmentPatternExpressionSyntax && ArrayFormal(elementType, array, fnOuter, out var formal, out var shape))
                    {
                        if (formal is null || !FillLocalArray(ae, formal, scope, frame ?? new ConstEvalFrame(), depth, shape)) return null;
                        (arrayArgs ??= new(StringComparer.Ordinal))[formals[i].Name] = formal;
                        args.Add(ConstBits.Zero(1, false));
                        continue;
                    }
                    var formalType = declared?.DataType;
                    uint formalW = formalType is not null ? ResolveTypeWidthConst(formalType, fnOuter).Width : 0;
                    if (runtimeOpportunisticFold > 0 && frame is null && HasUnknownBits(ae, scope)) return null;
                    var written = formalType is not null && StripParens(ae) is AssignmentPatternExpressionSyntax { Type: null }
                        ? EvalPattern(ae, ResolveDataType(formalType, fnOuter, null, scope.ParameterSource ?? new SourceManager()), formalW, scope, frame, depth + 1) : null;
                    if ((written ?? EvalConstBits(ae, scope, frame, depth + 1, formalW)) is not ConstBits av) return null;
                    args.Add(av);
                }
                else if (formals[i].Default is { } defExpr)
                {
                    if (runtimeOpportunisticFold > 0 && HasUnknownBits(defExpr, fnOuter)) return null;
                    if (EvalConstBits(defExpr, fnOuter, null, depth + 1) is not ConstBits dv) return null;
                    args.Add(dv);
                }
                else
                {
                    return null;
                }
            }
            constCallDepth++;
            try
            {
                return EvalConstFuncBits(fdecl, args, fnOuter, 1, capture: capture, displays: displays, arrayArgs: arrayArgs);
            }
            finally
            {
                constCallDepth--;
            }
        }

        // Whether an argument is an unpacked array, and an empty array of its shape. There is none for elements that are structures.
        private bool ArrayFormal(DataTypeSyntax? type, DeclaratorSyntax declarator, ScopeContext scope, out LocalConstArray? formal, out PackedShape? shape)
        {
            formal = null;
            shape = null;
            List<(long L, long R)> ranges = [];
            var alias = type is null ? default : ResolveDataType(type, scope, null, scope.ParameterSource ?? new SourceManager());
            var inherited = alias.AliasDims ?? (alias.AliasRange is { } only ? [only] : alias.AliasKind is null ? null : []);
            if (declarator.Dimensions.Count == 0 && inherited is null) return false;
            foreach (var dimension in declarator.Dimensions.Items)
            {
                if (EvalDimRange(dimension, scope, false) is not { } range) return true;
                ranges.Add((range.Left, range.Right));
            }
            if (inherited is { Length: 0 } || type is null || ResolveStructTypespecNode(type, scope) is not null) return true;
            if (inherited is not null) ranges.AddRange(inherited);
            var (width, signed) = ResolveTypeWidthConst(type, scope);
            var dims = new ArrayDim[ranges.Count];
            decimal stride = 1;
            for (int i = dims.Length - 1; i >= 0; i--)
            {
                var (left, right) = ranges[i];
                decimal length = Math.Abs((decimal)left - right) + 1;
                if (length * stride > 65536) return true;
                dims[i] = new ArrayDim(left, right, Math.Min(left, right), (long)length, (long)stride);
                stride *= length;
            }
            var elements = new ConstBits[(int)stride];
            Array.Fill(elements, ConstBits.Zero(width, signed));
            shape = ShapeOf(alias.Typespec);
            formal = new LocalConstArray(width, signed, dims, elements) { ElemDims = inherited is null ? SelectAxes(type, scope) : null };
            return true;
        }

        private static (DataTypeSyntax? DataType, DeclaratorSyntax Declarator)? GetFormalDeclarator(FunctionDeclarationSyntax fdecl, int index)
        {
            int cur = 0;
            if (fdecl.Prototype.PortList is not null)
            {
                DataTypeSyntax? lastDt = null;
                foreach (var pb in fdecl.Prototype.PortList.Ports.Nodes)
                {
                    if (pb is FunctionPortSyntax { Declarator: { } decl } fp)
                    {
                        bool plainImplicit = fp.DataType is null ||
                            (fp.DataType is ImplicitTypeSyntax imp && imp.Dimensions.Items.Length == 0 && imp.Signing.Kind == TokenKind.Unknown);
                        var effDt = plainImplicit && cur > 0 ? lastDt : fp.DataType;
                        if (!plainImplicit || cur == 0) lastDt = fp.DataType;
                        if (cur == index) return (effDt, decl);
                        cur++;
                    }
                }
            }
            else
            {
                foreach (var item in fdecl.Items.Items)
                    if (item is PortDeclarationSyntax pd)
                    {
                        DataTypeSyntax? dt = pd.Header switch
                        {
                            VariablePortHeaderSyntax vph => vph.DataType,
                            NetPortHeaderSyntax nph => nph.DataType,
                            _ => null
                        };
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            if (cur == index) return (dt, decl);
                            cur++;
                        }
                    }
            }
            return null;
        }

        // A static function's locals keep their values between calls (13.4.2), so a run-time call that may read or
        // leave such a value has to happen. Only a local that is assigned as a whole before any other use is safe.
        private enum LocalUse { None, Stores, Other }
        private readonly Dictionary<(FunctionDeclarationSyntax, ScopeContext), bool> keepsLocals = [];
        private bool KeepsLocals(FunctionDeclarationSyntax fd, ScopeContext outer)
        {
            if (fd.Prototype.Lifetime.Kind == TokenKind.AutomaticKeyword || fd.Prototype.Lifetime.IsEmpty &&
                (outer.AutomaticLocals || outer.ScopeNode?.ObjectType == UhdmObjectType.ClassDefn)) return false;
            if (keepsLocals.TryGetValue((fd, outer), out bool known)) return known;
            return keepsLocals[(fd, outer)] = KeepsAny(fd.Items.Items);

            static bool Mentions(SyntaxNode? node, string name)
            {
                if (node == null) return false;
                string text = new SyntaxPrinter().Print(node).ToString();
                for (int at = text.IndexOf(name, StringComparison.Ordinal); at >= 0; at = text.IndexOf(name, at + 1, StringComparison.Ordinal))
                    if ((at == 0 || !IsNameCharacter(text[at - 1])) &&
                        (at + name.Length == text.Length || !IsNameCharacter(text[at + name.Length]))) return true;
                return false;
            }

            static bool IsNameCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '$';

            static bool Assigns(SyntaxNode? node, string name) =>
                node is BinaryExpressionSyntax { Kind: SyntaxKind.AssignmentExpression, Left: IdentifierNameSyntax target } store &&
                target.Identifier.ValueText == name && !Mentions(store.Right, name);

            // What the statement does first with the variable: nothing (or not on every path), store a whole new
            // value, or anything else.
            LocalUse FirstUse(SyntaxNode? node, string name, (long Left, long Right)? range)
            {
                if (!Mentions(node, name)) return LocalUse.None;
                switch (node)
                {
                    case ExpressionStatementSyntax statement when Assigns(statement.Expr, name):
                        return LocalUse.Stores;
                    case BlockStatementSyntax block:
                        return FirstOf(block.Items.Items, name, range);
                    case ForLoopStatementSyntax loop:
                        if (loop.Initializers.Nodes.FirstOrDefault(item => Mentions(item, name)) is { } start)
                            return Assigns(start, name) ? LocalUse.Stores : LocalUse.Other;
                        if (range is { } elements && StoresEvery(loop, name, elements)) return LocalUse.Stores;
                        return Mentions(loop.StopExpr, name) || loop.Steps.Nodes.Any(step => Mentions(step, name)) ||
                            FirstUse(loop.Statement, name, null) == LocalUse.Other ? LocalUse.Other : LocalUse.None;
                    case ConditionalStatementSyntax choice when !Mentions(choice.Predicate, name):
                        var (taken, skipped) = (FirstUse(choice.Statement, name, range), FirstUse(choice.ElseClause?.Clause, name, range));
                        return taken == LocalUse.Other || skipped == LocalUse.Other ? LocalUse.Other :
                            taken == skipped ? taken : LocalUse.None;
                    default:
                        return LocalUse.Other;
                }
            }

            // The bounds of a variable with one dimension, packed or unpacked.
            (long Left, long Right)? OnlyRange(DataTypeSyntax type, DeclaratorSyntax variable)
            {
                if (variable.Dimensions.Items.Length > 0)
                    return variable.Dimensions.Items is [var elements] ? EvalDimRange(elements, outer) : null;
                return type is IntegerTypeSyntax { Dimensions.Items: [var bits] } ? EvalDimRange(bits, outer) : null;
            }

            // `for (i = 0; i < N; i = i + 1) begin a[i] = 0; ... end` stores every element of `a` before any use.
            bool StoresEvery(ForLoopStatementSyntax loop, string name, (long Left, long Right) range)
            {
                if (loop.Initializers.Nodes.ToArray() is not [BinaryExpressionSyntax
                        { Kind: SyntaxKind.AssignmentExpression, Left: IdentifierNameSyntax counter } start] ||
                    loop.StopExpr is not BinaryExpressionSyntax { Left: IdentifierNameSyntax tested } stop ||
                    loop.Steps.Nodes.ToArray() is not [var step]) return false;
                string index = counter.Identifier.ValueText;
                static string Compact(SyntaxNode node) => string.Concat(new SyntaxPrinter().Print(node).ToString().Where(c => !char.IsWhiteSpace(c)));
                string change = Compact(step);
                bool up = change == $"{index}={index}+1" || change == $"{index}++" || change == $"++{index}" || change == $"{index}+=1";
                bool down = change == $"{index}={index}-1" || change == $"{index}--" || change == $"--{index}" || change == $"{index}-=1";
                if (tested.Identifier.ValueText != index || EvalConst(start.Right, outer) is not long first ||
                    EvalConst(stop.Right, outer) is not long bound) return false;
                var (low, high) = stop.Kind switch
                {
                    SyntaxKind.LessThanExpression when up => (first, bound - 1),
                    SyntaxKind.LessThanEqualExpression when up => (first, bound),
                    SyntaxKind.GreaterThanExpression when down => (bound + 1, first),
                    SyntaxKind.GreaterThanEqualExpression when down => (bound, first),
                    _ => (0L, -1L)
                };
                if (low > Math.Min(range.Left, range.Right) || high < Math.Max(range.Left, range.Right)) return false;
                if (new[] { "break", "continue", "return", "disable" }.Any(word => Mentions(loop.Statement, word))) return false;
                IReadOnlyList<SyntaxNode> body = loop.Statement is BlockStatementSyntax block ? block.Items.Items : [loop.Statement];
                if (body.FirstOrDefault(item => Mentions(item, name)) is not ExpressionStatementSyntax
                        { Expr: BinaryExpressionSyntax { Kind: SyntaxKind.AssignmentExpression } store } ||
                    Compact(store.Left) != $"{name}[{index}]" || Mentions(store.Right, name)) return false;
                // Another element may not have a value yet.
                string text = Compact(loop.Statement);
                for (int at = text.IndexOf(name, StringComparison.Ordinal); at >= 0; at = text.IndexOf(name, at + 1, StringComparison.Ordinal))
                    if ((at == 0 || !IsNameCharacter(text[at - 1])) && !text.AsSpan(at + name.Length).StartsWith($"[{index}]") &&
                        (at + name.Length == text.Length || !IsNameCharacter(text[at + name.Length]))) return false;
                return true;
            }

            LocalUse FirstOf(IEnumerable<SyntaxNode> items, string name, (long Left, long Right)? range)
            {
                foreach (var item in items)
                    if (FirstUse(item, name, range) is not LocalUse.None and var use) return use;
                return LocalUse.None;
            }

            bool KeepsAny(IReadOnlyList<SyntaxNode> items)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i] is DataDeclarationSyntax declaration)
                    {
                        if (declaration.Modifiers.Tokens.Any(m => m.Kind == TokenKind.AutomaticKeyword)) continue;
                        foreach (var variable in declaration.Declarators.Nodes)
                            if (FirstOf(items.Skip(i + 1), variable.Name.ValueText, OnlyRange(declaration.Type, variable)) == LocalUse.Other) return true;
                    }
                    else if (KeepsInside(items[i])) return true;
                }
                return false;
            }

            bool KeepsInside(SyntaxNode? node) => node switch
            {
                BlockStatementSyntax block => KeepsAny(block.Items.Items),
                ForLoopStatementSyntax loop => KeepsInside(loop.Statement),
                ConditionalStatementSyntax choice => KeepsInside(choice.Statement) || KeepsInside(choice.ElseClause?.Clause),
                _ => false
            };
        }

        private ConstBits? EvalConstFuncBits(FunctionDeclarationSyntax fd, List<ConstBits> args, ScopeContext outerScope, int depth, ConstEvalFrame? arrayCall=null,Action<string>? capture=null,List<int>? displays=null, Dictionary<string, LocalConstArray>? arrayArgs=null)
        {
            if (depth > 256 || evalConstDepth > 64 || constCallDepth > MaxConstCallDepth) return null;
            // Persistent implicit results can depend on earlier invocations.
            // Retain runtime calls instead of replaying a zeroed result slot.
            if (arrayCall==null && runtimeOpportunisticFold > 0 && fd.Prototype.Lifetime.Kind==TokenKind.StaticKeyword) return null;
            if (arrayCall==null && runtimeOpportunisticFold > 0 && KeepsLocals(fd, outerScope)) return null;
            // An unpacked result cannot be interpreted as a single
            // scalar slot, even when its first element happens to fit.
            if (arrayCall==null && fd.Prototype.ReturnType is NamedTypeSyntax {Name:IdentifierNameSyntax arrayAlias} &&
                outerScope.LookupTypedef(arrayAlias.Identifier.ValueText) is {AliasKind:not null} or {AliasRange:not null}) return null;
            // A real value has no bit-vector form here. Its folded result would lose the type.
            if (IsRealDataType(fd.Prototype.ReturnType, outerScope)) return null;
            string fname = ExtractNameText(fd.Prototype.Name);
            // Lazily allocate a child scope only if the function declares local parameters
            ScopeContext fscope = outerScope;
            bool hasChildScope = false;
            var frame = arrayCall ?? new ConstEvalFrame();
            if (arrayArgs is not null)
            {
                foreach (var (ak, av) in arrayArgs)
                    frame.Arrays[ak] = av;
            }
            void BindLocalType(string nm, DataTypeSyntax? dt)
            {
                if (dt is null) return;
                (frame.DeclaredTypes??=new(StringComparer.Ordinal))[nm]=dt;
                var array = dt is NamedTypeSyntax listed ? ArrayOfNamedType(listed, fscope) : null;
                if (array is null && dt is NamedTypeSyntax named && fscope.LookupTypedef(ExtractNameText(named.Name)) is
                    { VarKind:UhdmObjectType.EnumVar,AliasKind:null,PackedDims:null,Typespec.ObjectType:UhdmObjectType.EnumTypespec } domain)
                {
                    (frame.EnumTypes??=new(StringComparer.Ordinal))[nm]=domain;
                    return;
                }
                if (dt is NamedTypeSyntax namedTd)
                {
                    TypeInfo? tdInfo = array;
                    if (array is not null) { }
                    else if (namedTd.Name is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax pkgId, Right: IdentifierNameSyntax symId })
                    {
                        string pn = pkgId.Identifier.ValueText, sn = symId.Identifier.ValueText;
                        EnsurePackageElaborated(pn);
                        if (pkgTypedefs.TryGetValue(pn, out var pm) && pm.TryGetValue(sn, out var ptd)) tdInfo = ptd;
                    }
                    else
                    {
                        tdInfo = fscope.LookupTypedef(ExtractNameText(namedTd.Name));
                    }
                    if (tdInfo is { Typespec: not null } td &&
                        (td.ElemStructTs is not null || UnwrapToStructTypespec(td.Typespec) is not null || td.PackedDims is { Length: >= 1 }))
                    {
                        if (!hasChildScope)
                        {
                            fscope = new ScopeContext { Parent = outerScope };
                            hasChildScope = true;
                        }
                        fscope.DeclTypes[nm] = td;
                        return;
                    }
                }
                // Selects on bits need the declared range unless it is [n-1:0]. A name that an
                // outer declaration also uses must not take the outer range.
                if (SimpleAxes(dt, fscope) is { } axes && (axes.Length > 1 || axes[0].Right != 0 || fscope.LookupDeclType(nm) is not null))
                {
                    if (!hasChildScope)
                    {
                        fscope = new ScopeContext { Parent = outerScope };
                        hasChildScope = true;
                    }
                    var (width, signed) = ResolveTypeWidthConst(dt, fscope);
                    fscope.DeclTypes[nm] = new TypeInfo { Width = width, IsSigned = signed, VarKind = UhdmObjectType.LogicVar, PackedDims = axes };
                    return;
                }
                if (ResolveStructTypespecNode(dt, fscope) is { } ts)
                {
                    if (!hasChildScope)
                    {
                        fscope = new ScopeContext { Parent = outerScope };
                        hasChildScope = true;
                    }
                    fscope.DeclTypes[nm] = new TypeInfo { Typespec = ts };
                    return;
                }
                BindLocalRange(nm, dt);
            }
            // Selects of a vector count from its declared bounds, which `logic [7:4] y` or `logic [1:1] y`
            // doesn't start at 0. The local also hides an outer declaration of the same name.
            void BindLocalRange(string nm, DataTypeSyntax dt)
            {
                if (dt is not (NamedTypeSyntax or IntegerTypeSyntax or ImplicitTypeSyntax) || PackedAxes(dt, fscope) is not { } axes) return;
                bool signed = dt is NamedTypeSyntax named && NamedType(named, fscope)?.IsSigned == true;
                var (width, isSigned) = ResolveTypeWidthConst(dt, fscope);
                bool fromZero = axes.Count == 0 || axes.Count == 1 && axes[0].Right == 0 && axes[0].Left >= 0;
                if (fromZero && fscope.LookupDeclType(nm) is null) return;
                if (axes.Count == 0) axes.Add((width - 1L, 0));
                if (!hasChildScope)
                {
                    fscope = new ScopeContext { Parent = outerScope };
                    hasChildScope = true;
                }
                fscope.DeclTypes[nm] = new TypeInfo
                {
                    Width = width, IsSigned = isSigned || signed, VarKind = UhdmObjectType.LogicVar, HasExplicitRange = axes.Count == 1,
                    Left = axes[0].Left, Right = axes[0].Right, PackedDims = [.. axes]
                };
            }
            var (retW, retS) = ResolveTypeWidthConst(fd.Prototype.ReturnType, fscope);
            BindLocalType(fname, fd.Prototype.ReturnType);
            if (fd.Prototype.ReturnType?.Kind==SyntaxKind.StringType)
            {
                if (capture==null) return null;
                frame.Strings=new(StringComparer.Ordinal) { [fname]=string.Empty };
            }
            else frame.Vars[fname] = StartValue(frame, fname, fscope, retW, retS);
            frame.AllowNonLocalScalars = arrayCall == null && runtimeOpportunisticFold == 0 && capture != null;
            bool TryEnsureNonLocalScalar(string nm)
            {
                if (!frame.AllowNonLocalScalars || frame.Vars.ContainsKey(nm)) return false;
                if (fscope.LookupDeclType(nm) is TypeInfo sti && sti.AliasKind == null && sti.Width is > 0 and <= 64 &&
                    sti.VarKind is UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or
                        UhdmObjectType.LogicVar or UhdmObjectType.BitVar or
                        UhdmObjectType.ByteVar or UhdmObjectType.ShortIntVar or UhdmObjectType.LongIntVar)
                {
                    frame.Vars[nm] = ConstBits.Zero((uint)sti.Width, sti.IsSigned);
                    return true;
                }
                return false;
            }
            Dictionary<string,DataTypeSyntax>? localTypes=null;
            int argIdx = 0;
            if (arrayCall==null && fd.Prototype.PortList is not null)
            {
                uint lastW = 32;
                bool lastS = false;
                DataTypeSyntax? lastDt = null;
                foreach (var fpBase in fd.Prototype.PortList.Ports.Nodes)
                {
                    if (fpBase is FunctionPortSyntax { Declarator: { } decl } fp)
                    {
                        if (fp.Direction.Kind is TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword)
                            return null;
                        var (pw, ps) = ResolveTypeWidthConst(fp.DataType, fscope);
                        bool isPlainImplicit = fp.DataType is null ||
                            (fp.DataType is ImplicitTypeSyntax imp && imp.Dimensions.Items.Length == 0 && imp.Signing.Kind == TokenKind.Unknown);
                        uint effW;
                        bool effS;
                        DataTypeSyntax? effDt;
                        if (isPlainImplicit && argIdx > 0)
                        {
                            effW = lastW; effS = lastS; effDt = lastDt;
                        }
                        else
                        {
                            effW = lastW = pw; effS = lastS = ps; effDt = lastDt = fp.DataType;
                        }
                        if (IsRealDataType(effDt, fscope)) return null;
                        string pname = decl.Name.ValueText;
                        if (arrayArgs is not null && arrayArgs.ContainsKey(pname))
                        {
                            if (effDt is not null) (frame.DeclaredTypes ??= new(StringComparer.Ordinal))[pname] = effDt;
                            argIdx++;
                            continue;
                        }
                        BindLocalType(pname, effDt);
                        ConstBits val;
                        if (argIdx < args.Count) val = args[argIdx].Resize(effW, effS);
                        else if (decl.Initializer?.Expr is { } ie && EvalConstBits(ie, fscope, frame, depth + 1, effW) is ConstBits dv)
                            val = dv.Resize(effW, effS);
                        else return null;
                        frame.Vars[pname] = val;
                        argIdx++;
                    }
                }
            }
            else if (arrayCall == null)
            {
                foreach (var item in fd.Items.Items)
                {
                    if (item is not PortDeclarationSyntax pd) continue;
                    if (pd.Header is VariablePortHeaderSyntax { Direction.Kind: TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword } ||
                        pd.Header is NetPortHeaderSyntax { Direction.Kind: TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword })
                        return null;
                    DataTypeSyntax? dt = pd.Header switch
                    {
                        VariablePortHeaderSyntax vph => vph.DataType,
                        NetPortHeaderSyntax nph => nph.DataType,
                        _ => null
                    };
                    if (IsRealDataType(dt, fscope)) return null;
                    var (pw, ps) = ResolveTypeWidthConst(dt, fscope);
                    foreach (var decl in pd.Declarators.Nodes)
                    {
                        string pname = decl.Name.ValueText;
                        if (arrayArgs is not null && arrayArgs.ContainsKey(pname))
                        {
                            argIdx++;
                            continue;
                        }
                        BindLocalType(pname, dt);
                        ConstBits val;
                        if (argIdx < args.Count) val = args[argIdx].Resize(pw, ps);
                        else if (decl.Initializer?.Expr is { } ie && EvalConstBits(ie, fscope, frame, depth + 1, pw) is ConstBits dv)
                            val = dv.Resize(pw, ps);
                        else return null;
                        frame.Vars[pname] = val;
                        argIdx++;
                    }
                }
            }

            const int MaxSteps = 500_000;
            int steps = 0;
            long nestedStepLimit = constStepsTotal + MaxNestedConstSteps;
            long textWorkLimit = constTextWork + MaxConstTextWork;
            ConstBits? retVal = null;
            bool aborted = false;

            // Both index syntax forms have fast paths. Track the same
            // destinations as the general selector writer.
            void StoreElement(LocalConstArray array,string name,int index,ConstBits value,bool whole=true)
            {
                array.Elems[index]=value;
                if (whole && array.Unset is { } unset) unset[index]=ConstBits.Zero(array.ElemWidth);
                if (whole && frame.ResultWritten is { } written && name==fname &&
                    ReferenceEquals(frame.Arrays[fname],array)) written[index]=true;
            }

            bool StoreArray(ExpressionSyntax value,LocalConstArray array,string name)
            {
                if (!FillLocalArray(value,array,fscope,frame,depth)) return false;
                if (frame.ResultWritten is { } written && name==fname) Array.Fill(written,true);
                return true;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            ConstBits ApplyCompound(SyntaxKind k, in ConstBits lv, in ConstBits rv)
            {
                bool shift = k is SyntaxKind.LogicalLeftShiftAssignmentExpression or SyntaxKind.ArithmeticLeftShiftAssignmentExpression or
                    SyntaxKind.LogicalRightShiftAssignmentExpression or SyntaxKind.ArithmeticRightShiftAssignmentExpression;
                uint width = Math.Max(lv.Width, rv.Width);
                bool signed = lv.IsSigned && rv.IsSigned;
                ConstBits l = shift ? lv : lv.ResizeWithExt(width, signed, signed), r = shift ? rv : rv.ResizeWithExt(width, signed, signed);
                switch (k)
                {
                    case SyntaxKind.AddAssignmentExpression: return Settle(UnknownRule.Arithmetic, in l, in r, ConstBits.Add(in l, in r));
                    case SyntaxKind.SubtractAssignmentExpression: return Settle(UnknownRule.Arithmetic, in l, in r, ConstBits.Sub(in l, in r));
                    case SyntaxKind.MultiplyAssignmentExpression: return Settle(UnknownRule.Arithmetic, in l, in r, ConstBits.Mul(in l, in r));
                    case SyntaxKind.DivideAssignmentExpression:
                    case SyntaxKind.ModAssignmentExpression:
                        if (TryDivide(in l, in r, k == SyntaxKind.ModAssignmentExpression, out var value)) return value;
                        aborted = true;
                        return lv;
                    case SyntaxKind.AndAssignmentExpression: return Both(in l, in r);
                    case SyntaxKind.OrAssignmentExpression: return Either(in l, in r);
                    case SyntaxKind.XorAssignmentExpression: return Settle(UnknownRule.Xor, in l, in r, ConstBits.BitXor(in l, in r));
                    case SyntaxKind.LogicalRightShiftAssignmentExpression: return Settle(UnknownRule.Shift, in l, in r, l.Shr(r.ToShiftAmount()));
                    case SyntaxKind.ArithmeticRightShiftAssignmentExpression: return Settle(UnknownRule.Shift, in l, in r, l.Shr(r.ToShiftAmount(), true));
                    default: return shift ? Settle(UnknownRule.Shift, in l, in r, l.Shl(r.ToShiftAmount())) : r;
                }
            }

            // The bits that the last store to a part of a variable wrote.
            (uint Low, uint High)? stored = null;

            // Stores to the bits from low to high. Bits outside of the variable, or of its element, are lost (11.5.1).
            bool StoreRange(ref ConstBits target, long low, long high, long first, long end, string name, SyntaxKind kind, in ConstBits value)
            {
                long from = Math.Max(low, first), to = Math.Min(high, Math.Min(end, target.Width) - 1);
                if (from > to || high - low >= ConstBits.MaxWidth) return true;
                var part = value;
                if (kind != SyntaxKind.AssignmentExpression)
                {
                    var old = target.Slice((uint)(first + (end - first) - 1), (uint)first);
                    if (!TryPart(ref old, low - first, high - first, name, fscope, frame)) return false;
                    part = ApplyCompound(kind, in old, in value);
                }
                part = part.Resize((uint)(high - low + 1), false).Slice((uint)(to - low), (uint)(from - low));
                target.SetSlice((uint)to, (uint)from, in part);
                stored = ((uint)from, (uint)to);
                return true;
            }

            bool ExecSelectAssign(string bname, ReadOnlySpan<ElementSelectSyntax> sels, SyntaxKind opKind, in ConstBits rv)
            {
                stored = null;
                LocalConstArray? targetArr = null;
                int targetArrIdx = -1;
                ConstBits targetVal;
                int selIdx = 0;
                (long Left, long Right)[]? packedDims = null;
                long bitOffset = 0;
                long curWidth = 0;
                // The width of what one index of a range selects.
                long lane = 1;
                // A store at an unknown index changes nothing.
                bool nowhere = false;
                if (frame.Arrays.TryGetValue(bname, out var arr))
                {
                    int nd = arr.Dims.Length;
                    if (sels.Length < nd) return false;
                    Span<long> idxs = nd <= 8 ? stackalloc long[nd] : new long[nd];
                    for (int i = 0; i < nd; i++)
                    {
                        if (sels[i].Selector is not BitSelectSyntax bs) return false;
                        if (EvalConstBits(bs.Expr, fscope, frame, depth + 1) is not ConstBits iv) return false;
                        nowhere |= IsUnknown(in iv);
                        idxs[i] = iv.ToIndex();
                    }
                    int? lin = arr.LinearIndex(idxs);
                    if (nowhere || lin is null) return true;
                    if (opKind != SyntaxKind.AssignmentExpression && !IsSet(arr, lin.Value)) return false;
                    targetArr = arr;
                    targetArrIdx = lin.Value;
                    targetVal = ReadLocal(frame, bname, fscope, in arr.Elems[targetArrIdx]);
                    curWidth = targetVal.Width;
                    packedDims = arr.ElemDims;
                    selIdx = nd;
                }
                else
                {
                    ref var curV = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, bname);
                    if (Unsafe.IsNullRef(ref curV) || opKind != SyntaxKind.AssignmentExpression && !IsSet(frame, bname)) return false;
                    targetVal = ReadLocal(frame, bname, fscope, in curV);
                    curWidth = targetVal.Width;
                    if (fscope.LookupDeclType(bname) is { } localDt)
                    {
                        if (localDt.PackedDims is { Length: >= 1 } lpd)
                            packedDims = lpd;
                        else if (localDt.Typespec is { } lts && packedDimsByTs.TryGetValue(lts, out var tpd) && tpd.Length >= 1)
                            packedDims = tpd;
                    }
                }
                {
                    if (packedDims is { Length: >= 2 } pdims)
                    {
                        int dimI = 0;
                        while (dimI + 1 < pdims.Length && selIdx < sels.Length)
                        {
                            if (sels[selIdx].Selector is not BitSelectSyntax bsP) break;
                            if (EvalConstBits(bsP.Expr, fscope, frame, depth + 1) is not ConstBits idxB) return false;
                            if (IsUnknown(in idxB)) return true;
                            long idx = idxB.ToIndex();
                            long elemW = 1;
                            for (int d = dimI + 1; d < pdims.Length; d++)
                                elemW *= Math.Abs(pdims[d].Left - pdims[d].Right) + 1;
                            var (dl, dr) = pdims[dimI];
                            long off = dl >= dr ? (idx - dr) : (dr - idx);
                            long dimLen = Math.Abs(dl - dr) + 1;
                            if (off < 0 || off >= dimLen) return true;
                            bitOffset += off * elemW;
                            curWidth = elemW;
                            selIdx++;
                            dimI++;
                        }
                        packedDims = [pdims[dimI]];
                        for (int d = dimI + 1; d < pdims.Length; d++)
                            lane *= Math.Abs(pdims[d].Left - pdims[d].Right) + 1;
                    }
                }

                if (selIdx == sels.Length)
                {
                    if (targetArr is not null && curWidth == targetVal.Width)
                    {
                        var nv = opKind == SyntaxKind.AssignmentExpression ? rv : ApplyCompound(opKind, targetVal, rv);
                        targetVal = nv.Resize(targetVal.Width, targetVal.IsSigned);
                    }
                    else if (curWidth > 0 && bitOffset >= 0 && (uint)bitOffset < targetVal.Width)
                    {
                        uint lo = (uint)bitOffset;
                        uint hi = (uint)(bitOffset + curWidth - 1);
                        var curSlice = targetVal.Slice(hi, lo);
                        var nv = opKind == SyntaxKind.AssignmentExpression ? rv : ApplyCompound(opKind, in curSlice, in rv);
                        var resized = nv.Resize((uint)curWidth, false);
                        targetVal.SetSlice(hi, lo, in resized);
                        stored = (lo, hi);
                    }
                }
                else if (selIdx + 1 == sels.Length)
                {
                    var sel = sels[selIdx].Selector;
                    (long Left, long Right)? dim1 = packedDims is { Length: 1 } d1 ? d1[0] : null;
                    if (sel is BitSelectSyntax bs)
                    {
                        if (EvalConstBits(bs.Expr, fscope, frame, depth + 1) is not ConstBits iv) return false;
                        if (IsUnknown(in iv)) return true;
                        long idx = iv.ToIndex();
                        long localBit = dim1 is { } d ? (d.Left >= d.Right ? (idx - d.Right) : (d.Right - idx)) : idx;
                        long bitPos = bitOffset + localBit;
                        if (localBit >= 0 && localBit < curWidth && bitPos >= 0 && (uint)bitPos < targetVal.Width)
                        {
                            var curB = ConstBits.FromU64(targetVal.GetBit((uint)bitPos) ? 1UL : 0UL, 1, false);
                            var nv = opKind == SyntaxKind.AssignmentExpression ? rv : ApplyCompound(opKind, curB, rv);
                            targetVal.SetBit((uint)bitPos, nv.GetBit(0));
                            stored = ((uint)bitPos, (uint)bitPos);
                        }
                    }
                    else if (sel is RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } srs)
                    {
                        if (EvalConstBits(srs.Left, fscope, frame, depth + 1) is not ConstBits lv ||
                            EvalConstBits(srs.Right, fscope, frame, depth + 1) is not ConstBits rrv) return false;
                        TraceUnknown(in lv);
                        TraceUnknown(in rrv);
                        long lvi = lv.ToIndex(), rvi = rrv.ToIndex();
                        long lp = dim1 is { } d ? (d.Left >= d.Right ? (lvi - d.Right) : (d.Right - lvi)) : lvi;
                        long rp = dim1 is { } d2 ? (d2.Left >= d2.Right ? (rvi - d2.Right) : (d2.Right - rvi)) : rvi;
                        long hiL = (Math.Max(lp, rp) + 1) * lane - 1, loL = Math.Min(lp, rp) * lane;
                        long lo = bitOffset + loL, hi = bitOffset + hiL;
                        if (!StoreRange(ref targetVal, lo, hi, bitOffset, bitOffset + curWidth, bname, opKind, in rv)) return false;
                    }
                    else if (sel is RangeSelectSyntax { Kind: SyntaxKind.AscendingRangeSelect or SyntaxKind.DescendingRangeSelect } irs)
                    {
                        if (EvalConstBits(irs.Left, fscope, frame, depth + 1) is not ConstBits bv ||
                            EvalConstBits(irs.Right, fscope, frame, depth + 1) is not ConstBits wv || wv.ToI64() <= 0) return false;
                        TraceUnknown(in wv);
                        if (IsUnknown(in bv)) return true;
                        long b0 = bv.ToIndex(), sw = wv.ToI64();
                        long loL, hiL;
                        if (dim1 is { } d && d.Left < d.Right)
                        {
                            long startI = irs.Kind == SyntaxKind.AscendingRangeSelect ? b0 : (b0 - sw + 1);
                            long endI = irs.Kind == SyntaxKind.AscendingRangeSelect ? (b0 + sw - 1) : b0;
                            loL = d.Right - endI;
                            hiL = d.Right - startI;
                        }
                        else
                        {
                            long dr = dim1?.Right ?? 0;
                            loL = (irs.Kind == SyntaxKind.AscendingRangeSelect ? b0 : (b0 - sw + 1)) - dr;
                            hiL = loL + sw - 1;
                        }
                        (loL, hiL) = (loL * lane, (hiL + 1) * lane - 1);
                        long lo = bitOffset + loL, hi = bitOffset + hiL;
                        if (!StoreRange(ref targetVal, lo, hi, bitOffset, bitOffset + curWidth, bname, opKind, in rv)) return false;
                    }
                    else return false;
                }
                else return false;

                if (targetArr is not null)
                {
                    StoreElement(targetArr,bname,targetArrIdx,targetVal,selIdx==sels.Length);
                    if (targetArr.Unset is { } unset && stored is var (low, high)) unset[targetArrIdx].SetSlice(high, low, ConstBits.Zero(high - low + 1));
                }
                else
                {
                    if (stored is var (low, high)) MarkSet(frame, bname, low, high);
                    ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, bname);
                    if (!Unsafe.IsNullRef(ref slot)) slot = targetVal;
                    else frame.Vars[bname] = targetVal;
                }
                return true;
            }

            (long Left, long Right)[]? pendingAxes = null;
            UhdmNode? pendingRecord = null;
            bool ApplyConstStructSelector(ElementSelectSyntax elSel, ref uint curLo, ref uint curW, ref bool curS, ref UhdmNode? curTs)
            {
                // A select on a value with several packed dimensions uses up the first one.
                var axes = pendingAxes;
                UhdmNode? record = pendingRecord;
                if (axes is null && UnwrapRefTypespec(curTs) is { } type)
                {
                    axes = packedDimsByTs.GetValueOrDefault(type) ?? shiftedAxisByTs.GetValueOrDefault(type);
                    elemStructTsByTs.TryGetValue(type, out record);
                }
                pendingAxes = null;
                pendingRecord = null;
                if (axes is not { Length: > 0 }) axes = [(curW - 1L, 0L)];
                // The recorded dimensions can end with the structure's own bits.
                if (record is not null && PackedRecordAxes(new TypeInfo { ElemStructTs = record, PackedDims = axes, Width = curW }) is > 0 and var outer) axes = axes[..outer];
                var (dl, dr) = axes[0];
                long elemW = record is not null ? Math.Max(1L, TypespecWidth(record)) : 1;
                for (int di = 1; di < axes.Length; di++) elemW *= Math.Abs(axes[di].Left - axes[di].Right) + 1;
                long first, last;
                var sel = elSel.Selector;
                if (sel is BitSelectSyntax bs)
                {
                    if (!TryEvalConstBits(bs.Expr, fscope, frame, depth + 1, out var iv)) return false;
                    TraceUnknown(in iv);
                    first = last = iv.ToIndex();
                    if (axes.Length > 1)
                    {
                        pendingAxes = axes[1..];
                        pendingRecord = record;
                    }
                    curTs = axes.Length == 1 ? record : null;
                }
                else if (sel is RangeSelectSyntax rs)
                {
                    if (!TryEvalConstBits(rs.Left, fscope, frame, depth + 1, out var lv) ||
                        !TryEvalConstBits(rs.Right, fscope, frame, depth + 1, out var rrv)) return false;
                    TraceUnknown(in lv);
                    TraceUnknown(in rrv);
                    long l = lv.ToIndex(), r = rrv.ToIndex();
                    (first, last) = rs.Kind switch
                    {
                        SyntaxKind.SimpleRangeSelect => (l, r),
                        SyntaxKind.AscendingRangeSelect => (l, l + r - 1),
                        _ => (l - r + 1, l)
                    };
                    if (rs.Kind != SyntaxKind.SimpleRangeSelect && r <= 0) return false;
                    curTs = null;
                }
                else return false;
                if (dl >= dr) (first, last) = (first - dr, last - dr);
                else (first, last) = (dr - first, dr - last);
                long low = Math.Min(first, last) * elemW, high = (Math.Max(first, last) + 1) * elemW - 1;
                if (low < 0 || high >= curW) return false;
                curLo += (uint)low;
                curW = (uint)(high - low + 1);
                curS = false;
                return true;
            }
            // The array whose element the last resolved target is a part of. The index is negative outside of the array.
            (LocalConstArray Array, int Index)? targetElement = null;
            // A target such as rows[i].valid starts at an element of an array of structures.
            bool ResolveRecordElement(string name, ReadOnlySpan<ElementSelectSyntax> selects, out uint lo, out uint mw, out bool ms, out UhdmNode? tsOut)
            {
                (lo, mw, ms, tsOut) = (0, 1, false, null);
                if (!frame.Arrays.TryGetValue(name, out var array) || array.ElemStructTs is not { } record ||
                    selects.Length < array.Dims.Length || TypespecWidth(record) != array.ElemWidth) return false;
                var place = new long[array.Dims.Length];
                for (int i = 0; i < place.Length; i++)
                {
                    if (selects[i].Selector is not BitSelectSyntax select || !TryEvalConstBits(select.Expr, fscope, frame, depth + 1, out var number)) return false;
                    TraceUnknown(in number);
                    place[i] = number.ToI64();
                }
                targetElement = (array, array.LinearIndex(place) ?? -1);
                (mw, ms, tsOut) = (array.ElemWidth, array.IsSigned, record);
                foreach (var select in selects[place.Length..])
                    if (!ApplyConstStructSelector(select, ref lo, ref mw, ref ms, ref tsOut)) return false;
                return true;
            }
            bool ResolveConstStructLhs(ExpressionSyntax? expr, out string bname, out uint lo, out uint mw, out bool ms, out UhdmNode? tsOut)
            {
                pendingAxes = null;
                pendingRecord = null;
                targetElement = null;
                bname = string.Empty;
                lo = 0;
                mw = 1;
                ms = false;
                tsOut = null;
                while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
                if (expr is IdentifierNameSyntax id)
                {
                    string nm = id.Identifier.ValueText;
                    ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, nm);
                    if (Unsafe.IsNullRef(ref slot)) return false;
                    bname = nm;
                    mw = slot.Width;
                    ms = slot.IsSigned;
                    tsOut = fscope.LookupDeclType(nm)?.Typespec;
                    return true;
                }
                if (expr is MemberAccessExpressionSyntax ma)
                {
                    if (!ResolveConstStructLhs(ma.Left, out bname, out uint blo, out _, out _, out var bts))
                        return false;
                    var tsId = UnwrapToStructTypespec(bts);
                    if (tsId is null && bts is not null)
                        elemStructTsByTs.TryGetValue(bts, out tsId);
                    if (tsId is null) return false;
                    if (FindStructMemberRange(tsId, ma.Name.ValueText) is not (uint mhi, uint mlo, var mts))
                        return false;
                    lo = blo + mlo;
                    mw = mhi >= mlo ? (mhi - mlo + 1) : 1u;
                    ms = IsSignedType(mts);
                    tsOut = mts;
                    return true;
                }
                if (expr is IdentifierSelectNameSyntax isn)
                {
                    string nm = isn.Identifier.ValueText;
                    ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, nm);
                    if (Unsafe.IsNullRef(ref slot)) return ResolveRecordElement(bname = nm, isn.Selectors.Items.AsSpan(), out lo, out mw, out ms, out tsOut);
                    bname = nm;
                    lo = 0;
                    mw = slot.Width;
                    ms = slot.IsSigned;
                    tsOut = fscope.LookupDeclType(nm)?.Typespec;
                    foreach (var elSel in isn.Selectors.Items)
                        if (!ApplyConstStructSelector(elSel, ref lo, ref mw, ref ms, ref tsOut)) return false;
                    return true;
                }
                if (expr is ElementSelectExpressionSyntax ese)
                {
                    List<ElementSelectSyntax> chain = [];
                    ExpressionSyntax? root = ese;
                    for (; root is ElementSelectExpressionSyntax part; root = part.Left) chain.Insert(0, part.Select);
                    if (root is IdentifierNameSyntax whole && frame.Arrays.ContainsKey(whole.Identifier.ValueText))
                        return ResolveRecordElement(bname = whole.Identifier.ValueText, CollectionsMarshal.AsSpan(chain), out lo, out mw, out ms, out tsOut);
                    if (!ResolveConstStructLhs(ese.Left, out bname, out lo, out mw, out ms, out tsOut))
                        return false;
                    return ApplyConstStructSelector(ese.Select, ref lo, ref mw, ref ms, ref tsOut);
                }
                return false;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            bool ExecConstStructAssign(ExpressionSyntax lhs, SyntaxKind opKind, in ConstBits rv)
            {
                if (!ResolveConstStructLhs(lhs, out string bname, out uint lo, out uint mw, out bool ms, out var member))
                    return false;
                // A store outside of an array changes nothing.
                if (targetElement is { Index: < 0 }) return true;
                ref var slot = ref targetElement is var (cells, index) ? ref cells.Elems[index] : ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, bname);
                if (Unsafe.IsNullRef(ref slot)) return false;
                bool compound = opKind != SyntaxKind.AssignmentExpression;
                if (compound && !(targetElement is var (read, at) ? IsSet(read, at) : IsSet(frame, bname))) return false;
                uint hi = lo + (mw > 0 ? mw - 1 : 0);
                var curSlice = ReadLocal(frame, bname, fscope, slot.Slice(hi, lo).Resize(mw, ms));
                if (compound && unknownFill != UnknownFill.None && IsTwoStateTypespec(member)) curSlice = DropUnknown(in curSlice);
                var nv = opKind == SyntaxKind.AssignmentExpression ? rv : ApplyCompound(opKind, in curSlice, in rv);
                var resized = nv.Resize(mw, ms);
                slot.SetSlice(hi, lo, in resized);
                if (targetElement is not var (array, place)) MarkSet(frame, bname, lo, hi);
                else if (array.Unset is { } unset) unset[place].SetSlice(hi, lo, ConstBits.Zero(hi - lo + 1));
                return true;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            bool ExecElementSelectAssign(ExpressionSyntax lhs, SyntaxKind opKind, in ConstBits rv)
            {
                InlineSelects8 stk = default;
                int count = 0;
                List<ElementSelectSyntax>? overflow = null;
                ExpressionSyntax? cur = lhs;
                while (cur is not null && cur.Kind == SyntaxKind.ElementSelectExpression)
                {
                    var ese = Unsafe.As<ElementSelectExpressionSyntax>(cur);
                    if (overflow is not null) overflow.Add(ese.Select);
                    else if (count < 8) stk[count++] = ese.Select;
                    else
                    {
                        overflow = [with(capacity: 16)];
                        for (int i = 0; i < count; i++) overflow.Add(stk[i]!);
                        overflow.Add(ese.Select);
                    }
                    cur = ese.Left;
                }
                if (cur is null || cur.Kind != SyntaxKind.IdentifierName)
                    return ExecConstStructAssign(lhs, opKind, in rv);
                string bname = Unsafe.As<IdentifierNameSyntax>(cur).Identifier.ValueText;
                if (overflow is not null)
                {
                    overflow.Reverse();
                    return ExecSelectAssign(bname, CollectionsMarshal.AsSpan(overflow), opKind, in rv);
                }
                Span<ElementSelectSyntax> span = MemoryMarshal.CreateSpan(ref stk[0]!, count);
                span.Reverse();
                return ExecSelectAssign(bname, span, opKind, in rv);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            bool ExecAssignExprCold(ExpressionSyntax e)
            {
                if (e is PostfixUnaryExpressionSyntax post &&
                    post.Kind is SyntaxKind.PostincrementExpression or SyntaxKind.PostdecrementExpression &&
                    post.Operand is IdentifierNameSyntax id1)
                {
                    ref var cur = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, id1.Identifier.ValueText);
                    if (Unsafe.IsNullRef(ref cur))
                    {
                        if (!TryEnsureNonLocalScalar(id1.Identifier.ValueText)) return false;
                        cur = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, id1.Identifier.ValueText);
                    }
                    if (!IsSet(frame, id1.Identifier.ValueText)) return false;
                    cur = ReadLocal(frame, id1.Identifier.ValueText, fscope, in cur);
                    cur = ApplyCompound(post.Kind == SyntaxKind.PostincrementExpression ? SyntaxKind.AddAssignmentExpression : SyntaxKind.SubtractAssignmentExpression,
                        in cur, ConstBits.FromU64(1, cur.Width, cur.IsSigned));
                    return true;
                }
                if (e is PrefixUnaryExpressionSyntax pre &&
                    pre.Kind is SyntaxKind.UnaryPreincrementExpression or SyntaxKind.UnaryPredecrementExpression &&
                    pre.Operand is IdentifierNameSyntax id2)
                {
                    ref var cur = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, id2.Identifier.ValueText);
                    if (Unsafe.IsNullRef(ref cur))
                    {
                        if (!TryEnsureNonLocalScalar(id2.Identifier.ValueText)) return false;
                        cur = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, id2.Identifier.ValueText);
                    }
                    if (!IsSet(frame, id2.Identifier.ValueText)) return false;
                    cur = ReadLocal(frame, id2.Identifier.ValueText, fscope, in cur);
                    cur = ApplyCompound(pre.Kind == SyntaxKind.UnaryPreincrementExpression ? SyntaxKind.AddAssignmentExpression : SyntaxKind.SubtractAssignmentExpression,
                        in cur, ConstBits.FromU64(1, cur.Width, cur.IsSigned));
                    return true;
                }
                // Unknown expression statements can have observable effects.
                // Keep the original call when the interpreter cannot execute one.
                return false;
            }

            bool ExecAssignExpr(ExpressionSyntax? e)
            {
                if (e is null) return true;
                if (displays!=null && e is InvocationExpressionSyntax {Left:SystemNameSyntax system,Arguments:{ } argsList} &&
                    system.SystemIdentifier.ValueText=="$display" && argsList.Parameters.Nodes.Count()==1 &&
                    argsList.Parameters.FirstNode is OrderedArgumentSyntax arg && UnwrapPropExpr(arg.Expr) is { } operand &&
                    TryEvalConstBits(operand,fscope,frame,depth+1,out var number) && number.Width==32 && number.IsSigned)
                {
                    displays.Add((int)number.ToI64());
                    return true;
                }
                SyntaxKind ek = e.Kind;
                if (ek == SyntaxKind.AssignmentExpression || CompoundAssignOp(ek) != 0)
                {
                    var bin = Unsafe.As<BinaryExpressionSyntax>(e);
                    if (ek==SyntaxKind.AssignmentExpression && bin.Left is IdentifierNameSyntax target &&
                        bin.Right is AssignmentPatternExpressionSyntax &&
                        frame.Arrays.TryGetValue(target.Identifier.ValueText,out var array) && array.ElemStructTs!=null)
                    {
                        // Fill a temporary image in declaration order. An incomplete
                        // pattern must never partially update the constant frame.
                        var next=new ConstBits[array.Elems.Length];
                        if (!FillConstArrayPattern(bin.Right,array.ElemWidth,array.IsSigned,array.ElemStructTs,
                            array.Dims,0,0,next,fscope,exact:true)) return false;
                        next.CopyTo(array.Elems,0);
                        array.Unset=null;
                        return true;
                    }
                    if (ek==SyntaxKind.AssignmentExpression && bin.Left is IdentifierNameSyntax whole &&
                        frame.Arrays.TryGetValue(whole.Identifier.ValueText,out var cells) &&
                        (cells.ElemStructTs==null || StripParens(bin.Right) is IdentifierNameSyntax))
                        return StoreArray(bin.Right,cells,whole.Identifier.ValueText);
                    if (ek==SyntaxKind.AssignmentExpression && bin.Left is IdentifierNameSyntax vector &&
                        StripParens(bin.Right) is AssignmentPatternExpressionSyntax {Type:null} lanes &&
                        frame.Vars.TryGetValue(vector.Identifier.ValueText,out var previous) &&
                        frame.EnumTypes?.ContainsKey(vector.Identifier.ValueText)!=true &&
                        // A local variable without a recorded type is declared [n-1:0].
                        (fscope.LookupDeclType(vector.Identifier.ValueText) is { } vectorType ? ShapeOf(vectorType) :
                            new PackedShape([(previous.Width-1L,0L)],null)) is {Record:null} shape)
                    {
                        if (!TryEvalPackedPattern(lanes,previous.Width,shape.Axes,0,fscope,frame,depth+1,out var filled)) return false;
                        frame.Vars[vector.Identifier.ValueText]=filled.Resize(previous.Width,previous.IsSigned);
                        frame.Unset?.Remove(vector.Identifier.ValueText);
                        return true;
                    }
                    if (bin.Left is IdentifierNameSyntax dest && frame.Strings?.ContainsKey(dest.Identifier.ValueText)==true)
                    {
                        if (ek!=SyntaxKind.AssignmentExpression ||
                            EvalConstString(bin.Right,fscope,frame,depth+1) is not string assigned) return false;
                        frame.Strings[dest.Identifier.ValueText]=assigned;
                        return true;
                    }
                    // The width that an index selects after the leading ones, and that a range counts in.
                    uint PackedLane(string nm, int leadingBitSelects)
                    {
                        (long Left, long Right)[]? pdims = null;
                        if (frame.Arrays.TryGetValue(nm, out var array))
                        {
                            pdims = array.ElemDims;
                            leadingBitSelects -= array.Dims.Length;
                        }
                        else if (frame.Vars.ContainsKey(nm) && fscope.LookupDeclType(nm) is { } localDt)
                        {
                            if (localDt.PackedDims is { Length: >= 2 } lpd) pdims = lpd;
                            else if (localDt.Typespec is { } lts && packedDimsByTs.TryGetValue(lts, out var tpd) && tpd.Length >= 2) pdims = tpd;
                        }
                        long prod = 1;
                        for (int d = leadingBitSelects + 1; pdims is not null && leadingBitSelects >= 0 && d < pdims.Length; d++)
                            prod *= Math.Abs(pdims[d].Left - pdims[d].Right) + 1;
                        return (uint)prod;
                    }
                    bool TryGetLhsWidth(ExpressionSyntax lhsExpr, out uint w)
                    {
                        w = 0;
                        while (lhsExpr is ParenthesizedExpressionSyntax pe) lhsExpr = pe.Expression;
                        switch (lhsExpr)
                        {
                            case IdentifierNameSyntax idw:
                            {
                                ref var slotW = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, idw.Identifier.ValueText);
                                if (Unsafe.IsNullRef(ref slotW))
                                {
                                    if (!TryEnsureNonLocalScalar(idw.Identifier.ValueText)) return false;
                                    slotW = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, idw.Identifier.ValueText);
                                }
                                w = slotW.Width;
                                return true;
                            }
                            case MemberAccessExpressionSyntax or ScopedNameSyntax:
                                return ResolveConstStructLhs(lhsExpr, out _, out _, out w, out _, out _);
                            case ElementSelectExpressionSyntax esew:
                            {
                                if (ResolveConstStructLhs(esew, out _, out _, out w, out _, out _)) return true;
                                if (esew.Left is IdentifierNameSyntax arrId && frame.Arrays.TryGetValue(arrId.Identifier.ValueText, out var arrW))
                                {
                                    w = arrW.ElemWidth;
                                    return true;
                                }
                                int leadBits = 0;
                                ExpressionSyntax? curSel = esew.Left;
                                while (curSel is ElementSelectExpressionSyntax { Select.Selector: BitSelectSyntax } chain)
                                {
                                    leadBits++;
                                    curSel = chain.Left;
                                }
                                uint laneE = curSel is IdentifierNameSyntax baseId ? PackedLane(baseId.Identifier.ValueText, leadBits) : 1;
                                return esew.Select.Selector switch
                                {
                                    BitSelectSyntax => (w = laneE) >= 1,
                                    RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } srsW
                                        when TryEvalConstBits(srsW.Left, fscope, frame, depth + 1, out var lvW) &&
                                             TryEvalConstBits(srsW.Right, fscope, frame, depth + 1, out var rvW)
                                        => (w = laneE * (uint)(Math.Abs(lvW.ToI64() - rvW.ToI64()) + 1)) > 0,
                                    RangeSelectSyntax { Kind: SyntaxKind.AscendingRangeSelect or SyntaxKind.DescendingRangeSelect } irsW
                                        when TryEvalConstBits(irsW.Right, fscope, frame, depth + 1, out var wvW) && wvW.ToI64() > 0
                                        => (w = laneE * (uint)wvW.ToI64()) > 0,
                                    _ => false,
                                };
                            }
                            case IdentifierSelectNameSyntax isnw:
                            {
                                if (frame.Arrays.TryGetValue(isnw.Identifier.ValueText, out var arrW) && isnw.Selectors.Count == arrW.Dims.Length)
                                {
                                    w = arrW.ElemWidth;
                                    return true;
                                }
                                if (isnw.Selectors.Count == 0) return false;
                                uint laneN = PackedLane(isnw.Identifier.ValueText, isnw.Selectors.Count - 1);
                                return isnw.Selectors[^1].Selector switch
                                {
                                    BitSelectSyntax => (w = laneN) >= 1,
                                    RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } srsW
                                        when TryEvalConstBits(srsW.Left, fscope, frame, depth + 1, out var lvW) &&
                                             TryEvalConstBits(srsW.Right, fscope, frame, depth + 1, out var rvW)
                                        => (w = laneN * (uint)(Math.Abs(lvW.ToI64() - rvW.ToI64()) + 1)) > 0,
                                    RangeSelectSyntax { Kind: SyntaxKind.AscendingRangeSelect or SyntaxKind.DescendingRangeSelect } irsW
                                        when TryEvalConstBits(irsW.Right, fscope, frame, depth + 1, out var wvW) && wvW.ToI64() > 0
                                        => (w = laneN * (uint)wvW.ToI64()) > 0,
                                    _ => false,
                                };
                            }
                            case ConcatenationExpressionSyntax ceW:
                            {
                                uint total = 0;
                                foreach (var sub in ceW.Expressions.Nodes)
                                {
                                    if (!TryGetLhsWidth(sub, out uint sw)) return false;
                                    total += sw;
                                }
                                w = total;
                                return true;
                            }
                            default:
                                return false;
                        }
                    }
                    uint assignCtxW = bin.Left.Kind == SyntaxKind.IdentifierName
                        ? (frame.Vars.TryGetValue(Unsafe.As<IdentifierNameSyntax>(bin.Left).Identifier.ValueText, out var lhsSlot) ? lhsSlot.Width : 0u)
                        : TryGetLhsWidth(bin.Left, out uint lhsSelW) ? lhsSelW : 0u;
                    bool ExecLhsAssign(ExpressionSyntax lhsExpr, SyntaxKind opKind, in ConstBits val)
                    {
                        while (lhsExpr is ParenthesizedExpressionSyntax pe) lhsExpr = pe.Expression;
                        SyntaxKind lk = lhsExpr.Kind;
                        if (lk == SyntaxKind.IdentifierName)
                        {
                            var id3 = Unsafe.As<IdentifierNameSyntax>(lhsExpr);
                            // Never create a shadow local for a nonlocal write
                            // unless evaluating compile-time string/param logic.
                            ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, id3.Identifier.ValueText);
                            if (Unsafe.IsNullRef(ref slot))
                            {
                                if (!TryEnsureNonLocalScalar(id3.Identifier.ValueText)) return false;
                                slot = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, id3.Identifier.ValueText);
                            }
                            if (opKind == SyntaxKind.AssignmentExpression)
                            {
                                slot = val.Resize(slot.Width, slot.IsSigned);
                                frame.Unset?.Remove(id3.Identifier.ValueText);
                            }
                            else if (!IsSet(frame, id3.Identifier.ValueText)) return false;
                            else
                                slot = ApplyCompound(opKind, ReadLocal(frame, id3.Identifier.ValueText, fscope, in slot), in val).Resize(slot.Width, slot.IsSigned);
                            return true;
                        }
                        if (lk == SyntaxKind.ElementSelectExpression)
                        {
                            var ese = Unsafe.As<ElementSelectExpressionSyntax>(lhsExpr);
                            if (opKind == SyntaxKind.AssignmentExpression && ese.Left.Kind == SyntaxKind.IdentifierName && ese.Select.Selector is { Kind: SyntaxKind.BitSelect } sel0)
                            {
                                string bname = Unsafe.As<IdentifierNameSyntax>(ese.Left).Identifier.ValueText;
                                if (frame.Arrays.TryGetValue(bname, out var arr) && arr.Dims.Length == 1)
                                {
                                    var bs = Unsafe.As<BitSelectSyntax>(sel0);
                                    if (!TryEvalConstBits(bs.Expr, fscope, frame, depth + 1, out var iv)) return false;
                                    if (!IsUnknown(in iv) && arr.LinearIndex1D(iv.ToIndex()) is int li)
                                        StoreElement(arr,bname,li,val.Resize(arr.ElemWidth, arr.IsSigned));
                                    return true;
                                }
                            }
                            return ExecElementSelectAssign(lhsExpr, opKind, in val);
                        }
                        if (lk == SyntaxKind.MemberAccessExpression)
                        {
                            return ExecConstStructAssign(lhsExpr, opKind, in val);
                        }
                        if (lk == SyntaxKind.IdentifierSelectName)
                        {
                            var isn = Unsafe.As<IdentifierSelectNameSyntax>(lhsExpr);
                            var items = isn.Selectors.Items;
                            if (opKind == SyntaxKind.AssignmentExpression && items.Length == 1 && items[0].Selector is { Kind: SyntaxKind.BitSelect } sel0)
                            {
                                string bname = isn.Identifier.ValueText;
                                if (frame.Arrays.TryGetValue(bname, out var arr) && arr.Dims.Length == 1)
                                {
                                    var bs = Unsafe.As<BitSelectSyntax>(sel0);
                                    if (!TryEvalConstBits(bs.Expr, fscope, frame, depth + 1, out var iv)) return false;
                                    if (!IsUnknown(in iv) && arr.LinearIndex1D(iv.ToIndex()) is int li)
                                        StoreElement(arr,bname,li,val.Resize(arr.ElemWidth, arr.IsSigned));
                                    return true;
                                }
                            }
                            return ExecSelectAssign(isn.Identifier.ValueText, items.AsSpan(), opKind, in val);
                        }
                        return false;
                    }
                    if (ek == SyntaxKind.AssignmentExpression && bin.Left is ConcatenationExpressionSyntax concatLhs)
                    {
                        List<(ExpressionSyntax Target, uint Width)> flat = [];
                        bool FlattenConcat(ExpressionSyntax node)
                        {
                            while (node is ParenthesizedExpressionSyntax pe) node = pe.Expression;
                            if (node is ConcatenationExpressionSyntax nested)
                            {
                                foreach (var sub in nested.Expressions.Nodes)
                                    if (!FlattenConcat(sub)) return false;
                                return true;
                            }
                            if (!TryGetLhsWidth(node, out uint itemW)) return false;
                            flat.Add((node, itemW));
                            return true;
                        }
                        if (!FlattenConcat(concatLhs)) return false;
                        uint totalLhsW = 0;
                        foreach (var (_, iw) in flat) totalLhsW += iw;
                        if (!TryEvalConstBits(bin.Right, fscope, frame, depth + 1, out var rvCat, totalLhsW)) return false;
                        var padded = rvCat.Resize(Math.Max(rvCat.Width, totalLhsW), false);
                        uint bitOff = 0;
                        for (int fi = flat.Count - 1; fi >= 0; fi--)
                        {
                            var (lhsTarget, itemW) = flat[fi];
                            var part = itemW > 0 ? padded.Slice(bitOff + itemW - 1, bitOff) : ConstBits.Zero(1, false);
                            if (!ExecLhsAssign(lhsTarget, SyntaxKind.AssignmentExpression, in part)) return false;
                            bitOff += itemW;
                        }
                        return true;
                    }
                    if (ek == SyntaxKind.AssignmentExpression && StripParens(bin.Right) is AssignmentPatternExpressionSyntax { Type: null } pattern &&
                        TryGetLhsWidth(bin.Left, out uint leftW) && EvalPatternFor(bin.Left, pattern, leftW, fscope, frame, depth + 1) is ConstBits written)
                        return ExecLhsAssign(bin.Left, ek, in written);
                    if (ek is SyntaxKind.LogicalLeftShiftAssignmentExpression or SyntaxKind.ArithmeticLeftShiftAssignmentExpression or
                        SyntaxKind.LogicalRightShiftAssignmentExpression or SyntaxKind.ArithmeticRightShiftAssignmentExpression) assignCtxW = 0;
                    // a += b is a = a + b, so the size and sign of a matter to b.
                    else if (ek != SyntaxKind.AssignmentExpression && TryEvalOperandPair(bin.Left, bin.Right, fscope, frame, depth, out _, out var addend))
                        return ExecLhsAssign(bin.Left, ek, in addend);
                    if (!TryEvalConstBits(bin.Right, fscope, frame, depth + 1, out var rv, assignCtxW)) return false;
                    return ExecLhsAssign(bin.Left, ek, in rv);
                }
                return ExecAssignExprCold(e);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            int EvalCondBool(ExpressionSyntax? expr)
            {
                if (!TryEvalConstBits(expr, fscope, frame, depth + 1, out var cv)) return -1;
                return IsTrue(in cv) ? 1 : 0;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            void ExecForVarDecl(ForVariableDeclarationSyntax fvd, ref DataTypeSyntax? lastType)
            {
                var dt = fvd.Type is not null ? (lastType = fvd.Type) : lastType;
                var (vw, vs) = ResolveTypeWidthConst(dt, fscope);
                var v = ConstBits.Zero(vw, vs);
                if (fvd.Declarator.Initializer?.Expr is { } ie && TryEvalConstBits(ie, fscope, frame, depth + 1, out var iv, vw))
                    v = iv.Resize(vw, vs);
                else if (fvd.Declarator.Initializer!=null) aborted=true;
                if (dt is not null) (frame.DeclaredTypes ??= new(StringComparer.Ordinal))[fvd.Declarator.Name.ValueText] = dt;
                frame.Vars[fvd.Declarator.Name.ValueText] = v;
                frame.Unset?.Remove(fvd.Declarator.Name.ValueText);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            // Constant calls can inspect fixed declaration bounds without reading
            // the array value. In Verilator compatibility mode this includes the
            // declared shape of module storage. Never read runtime elements here.
            ConstFlow ExecForeach(ForeachLoopStatementSyntax loop)
            {
                List<(long Left,long Right)> bounds=[];
                string name=loop.LoopList.ArrayName is IdentifierNameSyntax id ? id.Identifier.ValueText : "";
                if (name.Length==0)
                {
                    if (PackedForeachAxes(loop.LoopList.ArrayName,fscope,null,frame) is not { } member)
                        return ConstFlow.Abort;
                    bounds.AddRange(member);
                }
                else if (frame.Strings!=null && frame.Strings.TryGetValue(name,out var content))
                {
                    int bytes=TextBytes.Count(content);
                    if (loop.LoopList.LoopVariables.Nodes.Count()!=1) return ConstFlow.Abort;
                    if (bytes==0) return ConstFlow.Normal;
                    bounds.Add((0,bytes-1));
                }
                else if (frame.Arrays.TryGetValue(name,out var local))
                {
                    foreach (var dim in local.Dims) bounds.Add((dim.Left,dim.Right));
                    if (localTypes?.GetValueOrDefault(name) is IntegerTypeSyntax element)
                    {
                        foreach (var dim in element.Dimensions.Items)
                        {
                            if (EvalDimRange(dim,fscope,false) is not { } range) return ConstFlow.Abort;
                            bounds.Add(range);
                        }
                    }
                }
                else if (frame.Vars.TryGetValue(name,out var packed))
                {
                    if (fscope.LookupDeclType(name) is { PackedDims: { } declared }) bounds.AddRange(declared);
                    else if (fscope.LookupDeclType(name)?.Typespec is { } known && UnwrapToStructTypespec(known) is not null) return ConstFlow.Abort;
                    else bounds.Add((packed.Width-1L,0));
                }
                else if (fscope.LookupDeclType(name) is TypeInfo type &&
                    fscope.LookupDecl(name)?.GetFieldInt("VpiArrayType") is 0 or UhdmVpi.VpiStaticArray)
                {
                    if (fscope.LookupArrayDims(name) is ArrayDimInfo shape)
                        foreach (var dim in shape.Dims) bounds.Add((dim.Left,dim.Right));
                    if (type.PackedDims!=null) bounds.AddRange(type.PackedDims);
                    else if (type.HasExplicitRange) bounds.Add((type.Left,type.Right));
                }
                var slots=loop.LoopList.LoopVariables.Nodes.ToArray();
                // Bound recursion independently of the interpreter's statement budget.
                if (slots.Length==0 || slots.Length>bounds.Count || slots.Length>64) return ConstFlow.Abort;
                List<(string Key,long Left,long Right)> axes=[];
                for (int pos=0;pos<slots.Length;pos++)
                {
                    if (slots[pos] is EmptyIdentifierNameSyntax) continue;
                    if (slots[pos] is not IdentifierNameSyntax variable) return ConstFlow.Abort;
                    string key=variable.Identifier.ValueText;
                    var (left,right)=bounds[pos];
                    if (key.Length==0 || key==name || axes.Any(a=>a.Key==key) ||
                        left is <int.MinValue or >int.MaxValue || right is <int.MinValue or >int.MaxValue)
                        return ConstFlow.Abort;
                    axes.Add((key,left,right));
                }
                if (axes.Count==0) return ConstFlow.Normal;
                var outcome=Visit(0);
                return outcome==ConstFlow.Break ? ConstFlow.Normal : outcome;

                ConstFlow Visit(int level)
                {
                    var (key,left,right)=axes[level];
                    bool shadowed=frame.Vars.TryGetValue(key,out var previous);
                    ConstBits? unset=null;
                    if (frame.Unset!=null && frame.Unset.Remove(key,out var missing)) unset=missing;
                    try
                    {
                        for (long i=left;;i+=left<=right ? 1 : -1)
                        {
                            if (++steps>MaxSteps) return ConstFlow.Abort;
                            frame.Vars[key]=ConstBits.FromI64(i,32,true);
                            var flow=level+1==axes.Count ? Exec(loop.Statement) : Visit(level+1);
                            if (flow is not (ConstFlow.Normal or ConstFlow.Continue)) return flow;
                            if (i==right) return ConstFlow.Normal;
                        }
                    }
                    finally
                    {
                        if (shadowed) frame.Vars[key]=previous;
                        else frame.Vars.Remove(key);
                        if (unset is { } bits) frame.Unset![key]=bits;
                    }
                }
            }

            ConstFlow ExecCold(SyntaxNode item)
            {
                switch (item.Kind)
                {
                    case SyntaxKind.PortDeclaration:
                    {
                        // Scalar calls bind non-ANSI formals before the body runs.
                        // Binding again here would overwrite them with defaults.
                        if (arrayCall==null) return ConstFlow.Normal;
                        var pd = Unsafe.As<PortDeclarationSyntax>(item);
                        if (pd.Header is VariablePortHeaderSyntax { Direction.Kind: TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword }
                            or NetPortHeaderSyntax { Direction.Kind: TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword })
                        {
                            aborted = true;
                            return ConstFlow.Abort;
                        }
                        DataTypeSyntax? dt = pd.Header is VariablePortHeaderSyntax vph ? vph.DataType
                            : pd.Header is NetPortHeaderSyntax nph ? nph.DataType : null;
                        var (pw, ps) = ResolveTypeWidthConst(dt, fscope);
                        foreach (var d in pd.Declarators.Nodes)
                        {
                            string pname = d.Name.ValueText;
                            BindLocalType(pname, dt);
                            ConstBits val;
                            if (argIdx < args.Count) val = args[argIdx].Resize(pw, ps);
                            else if (d.Initializer?.Expr is { } ie && EvalConstBits(ie, fscope, frame, depth + 1, pw) is ConstBits dv)
                                val = dv.Resize(pw, ps);
                            else { aborted = true; return ConstFlow.Abort; }
                            frame.Vars[pname] = val;
                            argIdx++;
                        }
                        return ConstFlow.Normal;
                    }
                    case SyntaxKind.DataDeclaration:
                    {
                        var dd = Unsafe.As<DataDeclarationSyntax>(item);
                        // A runtime call with persistent state cannot be folded
                        // by evaluating its body with a fresh constant frame.
                        // Locals of a static subroutine are static unless declared
                        // automatic, so their initial value is not stored again.
                        if (arrayCall==null && runtimeOpportunisticFold > 0 &&
                            (dd.Modifiers.Tokens.Any(m=>m.Kind==TokenKind.StaticKeyword) ||
                             dd.Declarators.Nodes.Any(d=>d.Initializer!=null) &&
                             fd.Prototype.Lifetime.IsEmpty && !outerScope.AutomaticLocals &&
                             outerScope.ScopeNode?.ObjectType!=UhdmObjectType.ClassDefn &&
                             !dd.Modifiers.Tokens.Any(m=>m.Kind==TokenKind.AutomaticKeyword)))
                            return ConstFlow.Abort;
                        if (IsRealDataType(dd.Type, fscope)) { aborted = true; return ConstFlow.Abort; }
                        var (vw, vs) = ResolveTypeWidthConst(dd.Type, fscope);
                        (long L,long R)? aliasAxis=dd.Type is NamedTypeSyntax {Name:IdentifierNameSyntax local} &&
                            fscope.LookupTypedef(local.Identifier.ValueText) is {AliasRange:{ } bounds,ElemStructTs:null} arrayType &&
                            arrayType.VarKind is UhdmObjectType.IntVar or UhdmObjectType.BitVar or UhdmObjectType.LogicVar ? bounds : null;
                        foreach (var d in dd.Declarators.Nodes)
                        {
                            string vname = d.Name.ValueText;
                            if (d.Dimensions.Items.Length > 0 || aliasAxis!=null)
                            {
                                List<(long L, long R)> rngs = [with(capacity: d.Dimensions.Items.Length + 1)];
                                foreach (var dim in d.Dimensions.Items)
                                {
                                    if (EvalDimRange(dim, fscope) is (long l, long r)) rngs.Add((l, r));
                                    else { aborted = true; return ConstFlow.Abort; }
                                }
                                if (aliasAxis is { } axis) rngs.Add(axis);
                                var dims = new ArrayDim[rngs.Count];
                                long stride = 1;
                                for (int i = rngs.Count - 1; i >= 0; i--)
                                {
                                    long l = rngs[i].L, r = rngs[i].R;
                                    long len = Math.Abs(l - r) + 1;
                                    dims[i] = new ArrayDim(l, r, Math.Min(l, r), len, stride);
                                    stride *= len;
                                    if (stride > 65536) { aborted = true; return ConstFlow.Abort; }
                                }
                                var elems = new ConstBits[stride];
                                Array.Fill(elems, ConstBits.Zero(vw, vs));
                                var record=ResolveStructTypespecNode(dd.Type,fscope);
                                if (record!=null)
                                {
                                    BindLocalType(vname,dd.Type);
                                    fscope.ArrayDims[vname]=new ArrayDimInfo(dims,stride);
                                }
                                var cells = new LocalConstArray(vw, vs, dims, elems,record) { ElemDims = record==null ? SelectAxes(dd.Type,fscope) : null };
                                // Losing an initial value would fold the call to a wrong result.
                                if (d.Initializer?.Expr is { } initial && !(record!=null && TypespecWidth(record)!=vw ? false : record==null ? FillLocalArray(initial,cells,fscope,frame,depth,ShapeOf(ResolveDataType(dd.Type,fscope,null,fscope.ParameterSource ?? new SourceManager()).Typespec)) :
                                        FillConstArrayPattern(initial,vw,vs,record,dims,0,0,elems,fscope,exact:true,frame,depth+1)))
                                {
                                    aborted = true;
                                    return ConstFlow.Abort;
                                }
                                frame.Arrays[vname] = cells;
                                (frame.DeclaredTypes??=new(StringComparer.Ordinal))[vname]=dd.Type;
                                if (d.Initializer==null && !IsTwoStateLocal(frame,vname,fscope))
                                {
                                    if (unknownFill!=UnknownFill.None) Array.Fill(elems,FillUnknown(new string('x',(int)vw),vs));
                                    else Array.Fill(cells.Unset=new ConstBits[elems.Length],ConstBits.Ones(vw));
                                }
                                (localTypes??=new(StringComparer.Ordinal))[vname]=dd.Type;
                            }
                            else
                            {
                                BindLocalType(vname, dd.Type);
                                if (dd.Type.Kind==SyntaxKind.StringType)
                                {
                                    var text=d.Initializer==null ? string.Empty : EvalConstString(d.Initializer.Expr,fscope,frame,depth+1);
                                    if (text==null) return ConstFlow.Abort;
                                    (frame.Strings??=new(StringComparer.Ordinal))[vname]=text;
                                    continue;
                                }
                                var initV = d.Initializer is null ? StartValue(frame, vname, fscope, vw, vs) : ConstBits.Zero(vw, vs);
                                // Static initializers run at simulation startup. Each
                                // constant invocation uses fresh default storage instead.
                                if (arrayCall!=null && d.Initializer!=null)
                                {
                                    bool isStatic=dd.Modifiers.Tokens.Any(m=>m.Kind==TokenKind.StaticKeyword) ||
                                        fd.Prototype.Lifetime.Kind==TokenKind.StaticKeyword &&
                                        !dd.Modifiers.Tokens.Any(m=>m.Kind==TokenKind.AutomaticKeyword);
                                    if (isStatic)
                                    {
                                        if (dd.Type.Kind!=SyntaxKind.IntType) return ConstFlow.Abort;
                                    }
                                    else if (EvalConstBits(d.Initializer.Expr,fscope,frame,depth+1,vw) is ConstBits value)
                                        initV=value.Resize(vw,vs);
                                    else return ConstFlow.Abort;
                                }
                                else if (d.Initializer?.Expr is { } ie)
                                {
                                    var written = StripParens(ie) is AssignmentPatternExpressionSyntax { Type: null } && dd.Type is not null
                                        ? EvalPattern(ie, ResolveDataType(dd.Type, fscope, null, fscope.ParameterSource ?? new SourceManager()), vw, fscope, frame, depth + 1) : null;
                                    if ((written ?? EvalConstBits(ie, fscope, frame, depth + 1, vw)) is not ConstBits iv) { aborted = true; return ConstFlow.Abort; }
                                    initV = CoerceParamBits(ie, iv, (vw, vs));
                                }
                                frame.Vars[vname] = initV;
                                if (d.Initializer is not null) frame.Unset?.Remove(vname);
                            }
                        }
                        return ConstFlow.Normal;
                    }
                    case SyntaxKind.ParameterDeclarationStatement:
                    {
                        var pds = Unsafe.As<ParameterDeclarationStatementSyntax>(item);
                        if (pds.Parameter is ParameterDeclarationSyntax pd)
                        {
                            if (!hasChildScope)
                            {
                                fscope = new ScopeContext { Parent = outerScope };
                                hasChildScope = true;
                            }
                            (uint? Width, bool IsSigned)? localWs = ResolveExplicitParamType(pd.Type, fscope) is { } lpt ? (lpt.Width, lpt.IsSigned) : null;
                            foreach (var d in pd.Declarators.Nodes)
                            {
                                if (d.Initializer?.Expr is { } ie)
                                {
                                    string pn = d.Name.ValueText;
                                    if (EvalConstString(ie, fscope) is string sv)
                                    {
                                        if (pd.Type.Kind == SyntaxKind.StringType) fscope.DynamicTextParameters.Add(pn);
                                        fscope.StringParams[pn] = sv;
                                    }
                                    else if (EvalConstForTarget(ie, fscope, localWs, frame, depth + 1) is ConstBits iv)
                                    {
                                        var kept = unknownFill != UnknownFill.None && pd.Type is not ImplicitTypeSyntax &&
                                            ResolveDataType(pd.Type, fscope, null, fscope.ParameterSource ?? new SourceManager()).IsTwoState ? DropUnknown(in iv) : iv;
                                        fscope.Params[pn] = kept.ToI64();
                                        fscope.WideParams[pn] = kept;
                                    }
                                }
                            }
                        }
                        return ConstFlow.Normal;
                    }
                    case SyntaxKind.PackageImportDeclaration:
                    {
                        if (!hasChildScope)
                        {
                            fscope = new ScopeContext { Parent = outerScope };
                            hasChildScope = true;
                        }
                        Import(Unsafe.As<PackageImportDeclarationSyntax>(item), fscope);
                        return ConstFlow.Normal;
                    }
                    case SyntaxKind.ReturnStatement:
                    {
                        var rs = Unsafe.As<ReturnStatementSyntax>(item);
                        if (rs.ReturnValue is not null)
                        {
                            if (capture!=null)
                            {
                                if (EvalConstString(rs.ReturnValue,fscope,frame,depth+1) is not { } text)
                                    return ConstFlow.Abort;
                                frame.Strings![fname]=text;
                                return ConstFlow.Return;
                            }
                            if (arrayCall!=null)
                                return StoreArray(rs.ReturnValue,frame.Arrays[fname],fname) ? ConstFlow.Return : ConstFlow.Abort;
                            var written = StripParens(rs.ReturnValue) is AssignmentPatternExpressionSyntax { Type: null } && fd.Prototype.ReturnType is { } returned
                                ? EvalPattern(rs.ReturnValue, ResolveDataType(returned, fscope, null, fscope.ParameterSource ?? new SourceManager()), retW, fscope, frame, depth + 1) : null;
                            if ((written ?? EvalConstBits(rs.ReturnValue, fscope, frame, depth + 1, retW)) is not ConstBits rv) { aborted = true; return ConstFlow.Abort; }
                            retVal = rv.Resize(retW, retS);
                        }
                        return ConstFlow.Return;
                    }
                    case SyntaxKind.CaseStatement:
                    {
                        var cs = Unsafe.As<CaseStatementSyntax>(item);
                        if (!TryChooseCase(cs, fscope, frame, depth, out var clause)) { aborted = true; return ConstFlow.Abort; }
                        return clause is not null ? Exec(clause) : ConstFlow.Normal;
                    }
                    case SyntaxKind.LoopStatement:
                    {
                        var lp = Unsafe.As<LoopStatementSyntax>(item);
                        if (lp.RepeatOrWhile.Kind == TokenKind.WhileKeyword)
                        {
                            while (steps < MaxSteps)
                            {
                                int c = EvalCondBool(lp.Expr);
                                if (c < 0) { aborted = true; return ConstFlow.Abort; }
                                if (c == 0) break;
                                var bf = Exec(lp.Statement);
                                if (bf == ConstFlow.Abort) return ConstFlow.Abort;
                                if (bf == ConstFlow.Return) return ConstFlow.Return;
                                if (bf == ConstFlow.Disable) return ConstFlow.Disable;
                                if (bf == ConstFlow.Break) break;
                            }
                        }
                        else if (EvalConstBits(lp.Expr, fscope, frame, depth + 1) is ConstBits cntB)
                        {
                            long cnt = IsUnknown(in cntB) ? 0 : cntB.ToI64();
                            for (long k = 0; k < cnt && steps < MaxSteps; k++)
                            {
                                var bf = Exec(lp.Statement);
                                if (bf == ConstFlow.Abort) return ConstFlow.Abort;
                                if (bf == ConstFlow.Return) return ConstFlow.Return;
                                if (bf == ConstFlow.Disable) return ConstFlow.Disable;
                                if (bf == ConstFlow.Break) break;
                            }
                        }
                        else aborted = true;
                        return aborted ? ConstFlow.Abort : ConstFlow.Normal;
                    }
                    case SyntaxKind.DoWhileStatement:
                    {
                        var dw = Unsafe.As<DoWhileStatementSyntax>(item);
                        while (steps < MaxSteps)
                        {
                            var bf = Exec(dw.Statement);
                            if (bf == ConstFlow.Abort) return ConstFlow.Abort;
                            if (bf == ConstFlow.Return) return ConstFlow.Return;
                            if (bf == ConstFlow.Disable) return ConstFlow.Disable;
                            if (bf == ConstFlow.Break) break;
                            int again = EvalCondBool(dw.Expr);
                            aborted |= again < 0;
                            if (again <= 0) break;
                        }
                        return aborted ? ConstFlow.Abort : ConstFlow.Normal;
                    }
                    case SyntaxKind.DisableStatement:
                    {
                        var ds = Unsafe.As<DisableStatementSyntax>(item);
                        frame.DisabledBlock = ExtractNameText(ds.Name);
                        return ConstFlow.Disable;
                    }
                    default:
                        // An unmodeled statement can write a local, draw a
                        // random choice or exit the function. Decline folding
                        // instead of returning the unchanged constant frame.
                        aborted=true;
                        return ConstFlow.Abort;
                }
            }

            ConstFlow Exec(SyntaxNode? item)
            {
                if (item is null) return ConstFlow.Normal;
                if (++steps > MaxSteps || ++constStepsTotal > nestedStepLimit || constTextWork > textWorkLimit) { aborted = true; return ConstFlow.Abort; }
                switch (item.Kind)
                {
                    case SyntaxKind.SequentialBlockStatement:
                    case SyntaxKind.ParallelBlockStatement:
                    {
                        var blk = Unsafe.As<BlockStatementSyntax>(item);
                        var (outside, ownScope) = (fscope, hasChildScope);
                        bool ownNames = blk.Items.Items.Any(static sub => sub is PackageImportDeclarationSyntax or ParameterDeclarationStatementSyntax);
                        if (ownNames)
                        {
                            fscope = new ScopeContext { Parent = fscope };
                            hasChildScope = true;
                        }
                        List<(string Name, bool HadVar, ConstBits OldVar, bool HasStr, bool HadStr, string? OldStr, ConstBits? Unset)>? shadowed = null;
                        foreach (var sub in blk.Items.Items)
                        {
                            if (sub is DataDeclarationSyntax dd &&
                                !dd.Modifiers.Tokens.Any(m => m.Kind == TokenKind.StaticKeyword))
                            {
                                bool isStr = dd.Type.Kind == SyntaxKind.StringType;
                                foreach (var d in dd.Declarators.Nodes)
                                {
                                    if (d.Dimensions.Items.Length > 0) continue;
                                    string vn = d.Name.ValueText;
                                    if (isStr)
                                    {
                                        string? oldS = null;
                                        bool hadS = frame.Strings != null && frame.Strings.TryGetValue(vn, out oldS);
                                        (shadowed ??= []).Add((vn, false, default, true, hadS, oldS, null));
                                    }
                                    else
                                    {
                                        bool hadV = frame.Vars.TryGetValue(vn, out var oldV);
                                        ConstBits? unset = frame.Unset is not null && frame.Unset.TryGetValue(vn, out var missing) ? missing : null;
                                        (shadowed ??= []).Add((vn, hadV, oldV, false, false, null, unset));
                                    }
                                }
                            }
                        }
                        try
                        {
                            foreach (var sub in blk.Items.Items)
                            {
                                var fl = Exec(sub);
                                if (fl == ConstFlow.Disable)
                                {
                                    string? bname = blk.BlockName?.Name.ValueText ?? blk.Label?.Name.ValueText;
                                    if (!string.IsNullOrEmpty(bname) && bname == frame.DisabledBlock)
                                    {
                                        frame.DisabledBlock = null;
                                        return ConstFlow.Normal;
                                    }
                                    return ConstFlow.Disable;
                                }
                                if (fl != ConstFlow.Normal) return fl;
                            }
                            return ConstFlow.Normal;
                        }
                        finally
                        {
                            if (ownNames) (fscope, hasChildScope) = (outside, ownScope);
                            if (shadowed is not null)
                            {
                                for (int idx = shadowed.Count - 1; idx >= 0; idx--)
                                {
                                    var s = shadowed[idx];
                                    if (s.HasStr)
                                    {
                                        if (frame.Strings is not null)
                                        {
                                            if (s.HadStr) frame.Strings[s.Name] = s.OldStr!;
                                            else frame.Strings.Remove(s.Name);
                                        }
                                    }
                                    else
                                    {
                                        if (s.HadVar) frame.Vars[s.Name] = s.OldVar;
                                        else frame.Vars.Remove(s.Name);
                                        frame.Unset?.Remove(s.Name);
                                        if (s.Unset is { } bits) (frame.Unset ??= new(StringComparer.Ordinal))[s.Name] = bits;
                                    }
                                }
                            }
                        }
                    }
                    case SyntaxKind.ExpressionStatement:
                    {
                        var es = Unsafe.As<ExpressionStatementSyntax>(item);
                        if (es.Expr is InvocationExpressionSyntax { Left: SystemNameSyntax sys } &&
                            sys.SystemIdentifier.ValueText is "$info" or "$warning")
                            return ConstFlow.Normal;
                        if (es.Expr is InvocationExpressionSyntax { Left: SystemNameSyntax { SystemIdentifier.ValueText: "$fatal" } } fatalCall)
                            constantFatal = (ExtractNameText(fd.Prototype.Name), SeverityText(fatalCall.Arguments, true, fscope, frame, depth + 1));
                        if (!ExecAssignExpr(es.Expr)) { aborted = true; return ConstFlow.Abort; }
                        return ConstFlow.Normal;
                    }
                    case SyntaxKind.ConditionalStatement:
                    {
                        var cs = Unsafe.As<ConditionalStatementSyntax>(item);
                        if (!TryEvalConstPredicate(cs.Predicate, fscope, frame, depth + 1, out bool holds)) { aborted = true; return ConstFlow.Abort; }
                        if (holds) return Exec(cs.Statement);
                        return cs.ElseClause?.Clause is { } ec ? Exec(ec) : ConstFlow.Normal;
                    }
                    case SyntaxKind.ForLoopStatement:
                    {
                        var fl = Unsafe.As<ForLoopStatementSyntax>(item);
                        DataTypeSyntax? lastForType = null;
                        foreach (var initN in fl.Initializers.Nodes)
                        {
                            if (initN is ForVariableDeclarationSyntax fvd)
                            {
                                ExecForVarDecl(fvd, ref lastForType);
                                if (aborted) return ConstFlow.Abort;
                            }
                            else if (initN is ExpressionSyntax ie && !ExecAssignExpr(ie)) { aborted = true; return ConstFlow.Abort; }
                        }
                        while (steps < MaxSteps)
                        {
                            if (fl.StopExpr is not null)
                            {
                                int c = EvalCondBool(fl.StopExpr);
                                if (c < 0) { aborted = true; return ConstFlow.Abort; }
                                if (c == 0) break;
                            }
                            var bf = Exec(fl.Statement);
                            if (bf == ConstFlow.Abort) return ConstFlow.Abort;
                            if (bf == ConstFlow.Return) return ConstFlow.Return;
                            if (bf == ConstFlow.Disable) return ConstFlow.Disable;
                            if (bf == ConstFlow.Break) break;
                            foreach (var st in fl.Steps.Nodes)
                                if (!ExecAssignExpr(st)) { aborted = true; return ConstFlow.Abort; }
                        }
                        if (arrayCall!=null && steps>=MaxSteps) return ConstFlow.Abort;
                        return aborted ? ConstFlow.Abort : ConstFlow.Normal;
                    }
                    case SyntaxKind.ForeachLoopStatement:
                        return ExecForeach(Unsafe.As<ForeachLoopStatementSyntax>(item));
                    case SyntaxKind.EmptyStatement:
                        return ConstFlow.Normal;
                    case SyntaxKind.JumpStatement:
                    {
                        var js = Unsafe.As<JumpStatementSyntax>(item);
                        return js.BreakOrContinue.Kind == TokenKind.BreakKeyword ? ConstFlow.Break : ConstFlow.Continue;
                    }
                    default:
                        return ExecCold(item);
                }
            }

            foreach (var item in fd.Items.Items)
            {
                var fl = Exec(item);
                if (fl==ConstFlow.Abort) return null;
                if (fl==ConstFlow.Disable)
                {
                    if (frame.DisabledBlock == fname) { frame.DisabledBlock = null; break; }
                    return null;
                }
                if (fl==ConstFlow.Return) break;
            }
            // A loop that stops at the step limit leaves a half-computed value behind.
            if (aborted || steps>=MaxSteps) return null;
            if (capture!=null)
            {
                capture(frame.Strings![fname]);
                return null;
            }
            if (arrayCall!=null)
            {
                // This subset accepts whole-element writes to the named
                // result. Never present an unwritten scratch lane as data.
                frame.ArrayComplete=retVal==null && frame.ResultWritten!.All(w=>w);
                return null;
            }
            if (retVal is null && !IsSet(frame, fname)) return null;
            return ReadLocal(frame, fname, fscope, retVal ?? frame.Vars[fname].Resize(retW, retS));
        }

        private long? EvalConstFunc(FunctionDeclarationSyntax fd, List<long> args, ScopeContext outerScope, int depth)
        {
            var bargs = new List<ConstBits>(args.Count);
            foreach (long a in args) bargs.Add(ConstBits.FromI64(a, 32, true));
            return EvalConstFuncBits(fd, bargs, outerScope, depth) is ConstBits r ? r.ToI64() : null;
        }

        private UhdmNode MakeBitsConst(in ConstBits bv)
        {
            UhdmNode? signedTs = bv.IsSigned ? GetSignedConstTs() : null;
            var c = db.Create(UhdmObjectType.Constant);
            c.SetInt("VpiSize", bv.Width);
            if (signedTs is not null) c.SetRef("Typespec", signedTs);
            if (bv.Width <= 32 && bv.IsSigned)
            {
                long v = bv.ToI64();
                c.SetInt("VpiConstType", UhdmVpi.VpiIntConst);
                string digits = v.ToString(CultureInfo.InvariantCulture);
                c.SetString("VpiValue", "INT:" + digits);
                c.SetString("VpiDecompile", digits);
            }
            else
            {
                string hx = bv.ToHexString();
                c.SetInt("VpiConstType", UhdmVpi.VpiHexConst);
                c.SetString("VpiValue", "HEX:" + hx);
                c.SetString("VpiDecompile", $"{bv.Width}'h{hx}");
            }
            return c;
        }

        private static long PowInt(long b, long e)
        {
            long res = 1;
            for (long i = 0; i < e; i++) res *= b;
            return res;
        }

        private static long? ParseIntText(string s)
        {
            long acc = 0;
            bool any = false;
            foreach (char c in s)
            {
                if (c == '_') continue;
                if (c is >= '0' and <= '9') { acc = acc * 10 + (c - '0'); any = true; }
                else return null;
            }
            return any ? acc : null;
        }

        private static long? ParseVectorLiteral(IntegerVectorExpressionSyntax vec)
        {
            int radix = 10;
            foreach (char c in vec.Base.RawText)
            {
                char lc = char.ToLowerInvariant(c);
                if (lc == 'b') radix = 2;
                else if (lc == 'o') radix = 8;
                else if (lc == 'd') radix = 10;
                else if (lc == 'h') radix = 16;
            }
            ulong acc = 0;
            foreach (char c in vec.Value.RawText)
            {
                if (c == '_') continue;
                char lc = char.ToLowerInvariant(c);
                int d = lc is >= '0' and <= '9' ? lc - '0' : lc is >= 'a' and <= 'f' ? lc - 'a' + 10 : -1;
                if (d < 0 || d >= radix) return null;
                acc = acc * (ulong)radix + (ulong)d;
            }
            return unchecked((long)acc);
        }

        private UhdmNode MakeUIntConst(long value, long sizeBits = 32, bool isSigned = false)
        {
            var c = db.Create(UhdmObjectType.Constant);
            c.SetInt("VpiSize", sizeBits);
            c.SetInt("VpiConstType", isSigned ? UhdmVpi.VpiIntConst : 9 /* vpiUIntConst */);
            string digits = value.ToString(CultureInfo.InvariantCulture);
            c.SetString("VpiValue", (isSigned ? "INT:" : "UINT:") + digits);
            c.SetString("VpiDecompile", digits);
            return c;
        }

        private UhdmNode MakeRange(long left, long right, UhdmNode parent)
        {
            var r = db.Create(UhdmObjectType.Range);
            r.Parent = parent;
            r.SetInt("VpiSize", Math.Abs(left - right) + 1);
            var l = MakeUIntConst(left, 32, left < 0);
            var ri = MakeUIntConst(right, 32, right < 0);
            l.Parent = r;
            ri.Parent = r;
            r.SetRef("Left_expr", l);
            r.SetRef("Right_expr", ri);
            return r;
        }
    }
}
