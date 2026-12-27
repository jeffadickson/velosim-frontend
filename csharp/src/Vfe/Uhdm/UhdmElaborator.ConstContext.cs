using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private partial struct ConstBits
    {
        /// <summary>
        /// Integer division and remainder. Both operands must already have the
        /// width and sign of the result. Returns false for a zero divisor.
        /// </summary>
        public static bool DivRem(in ConstBits a, in ConstBits b, bool wantRemainder, out ConstBits result)
        {
            uint w = a.Width;
            bool s = a.IsSigned && b.IsSigned;
            if (!b.IsNonZero) { result = default; return false; }
            if (w <= 64)
            {
                if (s)
                {
                    long l = a.ToI64(), r = b.ToI64();
                    // The quotient of the minimum value and -1 wraps to itself.
                    long v = r == -1 ? (wantRemainder ? 0L : unchecked(-l)) : wantRemainder ? l % r : l / r;
                    result = FromI64(v, w, true);
                }
                else
                {
                    ulong v = wantRemainder ? a.ToU64() % b.ToU64() : a.ToU64() / b.ToU64();
                    result = FromU64(v, w, false);
                }
                return true;
            }
            BigInteger n = a.ToBigInteger(s), d = b.ToBigInteger(s);
            result = FromBigInteger(wantRemainder ? BigInteger.Remainder(n, d) : BigInteger.Divide(n, d), w, s);
            return true;
        }

        private readonly BigInteger ToBigInteger(bool signed)
        {
            var words = new ulong[NumWords(Width)];
            for (uint i = 0; i < words.Length; i++) words[i] = GetWord(i);
            var value = new BigInteger(MemoryMarshal.AsBytes(words.AsSpan()), isUnsigned: true);
            return signed && GetBit(Width - 1) ? value - (BigInteger.One << (int)Width) : value;
        }

        private static ConstBits FromBigInteger(BigInteger value, uint w, bool s)
        {
            if (value.Sign < 0) value += BigInteger.One << (int)w;
            var words = new ulong[NumWords(w)];
            value.TryWriteBytes(MemoryMarshal.AsBytes(words.AsSpan()), out _, isUnsigned: true);
            return FromWords(words, w, s);
        }

        /// <summary>
        /// A shift distance. Distances that do not fit 64 bits shift out every bit.
        /// </summary>
        public readonly ulong ToShiftAmount()
        {
            for (uint i = 1; i < Nw; i++)
                if (GetWord(i) != 0) return ulong.MaxValue;
            return Lo;
        }
    }

    private sealed partial class Impl
    {
        // IEEE 1800-2023 11.6 and 11.8. The width and sign of an expression come
        // from its operands and its assignment context together, and then apply to
        // every context-determined operand before any operator is evaluated.
        // GatherOperands evaluates the self-determined operands once, left to
        // right, and reports the type of the expression. ApplyContext replays
        // those values at the final type. Evaluating operands only once also
        // keeps recursive constant functions linear.
        private List<ConstBits> constOperands = [];
        private int constCallSuppression;

        private static ExpressionSyntax? StripConstWrappers(ExpressionSyntax? expr)
        {
            while (true)
            {
                if (expr is ParenthesizedExpressionSyntax paren) expr = paren.Expression;
                else if (expr is MinTypMaxExpressionSyntax delay) expr = delay.Typ;
                else return expr;
            }
        }

        private static bool IsUnbasedFill(ExpressionSyntax? expr) =>
            StripConstWrappers(expr) is LiteralExpressionSyntax { Kind: SyntaxKind.UnbasedUnsizedLiteralExpression };

        // Extends one self-determined operand to the type of its context.
        private static ConstBits ExtendOperand(ExpressionSyntax? expr, in ConstBits value, uint width, bool signed)
        {
            if (IsUnbasedFill(expr))
                return value.IsNonZero ? ConstBits.Ones(width, signed) : ConstBits.Zero(width, signed);
            return value.ResizeWithExt(width, signed, signed);
        }

        private bool TryEvalContextBits(ExpressionSyntax expr, ScopeContext scope, ConstEvalFrame? frame, int depth,
            uint contextWidth, out ConstBits result)
        {
            int mark = constOperands.Count;
            try
            {
                if (!GatherOperands(expr, scope, frame, depth, out uint width, out bool signed))
                {
                    result = default;
                    return false;
                }
                int next = mark;
                return ApplyContext(expr, Math.Max(width, contextWidth), signed, ref next, out result);
            }
            finally
            {
                constOperands.RemoveRange(mark, constOperands.Count - mark);
            }
        }

        // Operands of a comparison take the larger width of the two, and are
        // signed only when both are, regardless of the surrounding expression.
        private bool TryEvalOperandPair(ExpressionSyntax left, ExpressionSyntax right, ScopeContext scope,
            ConstEvalFrame? frame, int depth, out ConstBits l, out ConstBits r)
        {
            int mark = constOperands.Count;
            l = r = default;
            try
            {
                if (!GatherOperands(left, scope, frame, depth, out uint lw, out bool ls) ||
                    !GatherOperands(right, scope, frame, depth, out uint rw, out bool rs)) return false;
                uint width = Math.Max(lw, rw);
                int next = mark;
                return ApplyContext(left, width, ls && rs, ref next, out l) &&
                    ApplyContext(right, width, ls && rs, ref next, out r);
            }
            finally
            {
                constOperands.RemoveRange(mark, constOperands.Count - mark);
            }
        }

        // The statement that a case statement runs, null for none. IEEE 1800-2023 12.5: the selector and all items take the
        // width of the widest, and are signed only if all are.
        private bool TryChooseCase(CaseStatementSyntax choice, ScopeContext scope, ConstEvalFrame? frame, int depth, out SyntaxNode? clause)
        {
            clause = null;
            foreach (var item in choice.Items.Items)
                if (item is DefaultCaseItemSyntax other) clause = other.Clause;
            bool inside = choice.MatchesOrInside.Kind == TokenKind.InsideKeyword;
            var wildcards = choice.CaseKeyword.Kind switch
            {
                _ when inside => WildcardRule.All,
                TokenKind.CaseXKeyword => WildcardRule.All,
                TokenKind.CaseZKeyword => WildcardRule.OnlyZ,
                _ => WildcardRule.None,
            };
            var rule = inside ? UnknownRule.Wildcard : wildcards switch
            {
                WildcardRule.All => UnknownRule.MatchAny,
                WildcardRule.OnlyZ => UnknownRule.MatchZ,
                _ => UnknownRule.Same,
            };
            int mark = constOperands.Count;
            try
            {
                if (!GatherOperands(choice.Expr, scope, frame, depth, out uint width, out bool signed)) return false;
                List<(ExpressionSyntax Value, SyntaxNode Clause, bool Known)> items = [];
                bool Gather(ExpressionSyntax? value)
                {
                    if (!GatherOperands(value, scope, frame, depth, out uint itemWidth, out bool itemSigned)) return false;
                    width = Math.Max(width, itemWidth);
                    signed &= itemSigned;
                    return true;
                }
                foreach (var item in choice.Items.Items)
                {
                    if (item is not StandardCaseItemSyntax listed) continue;
                    foreach (var value in listed.Expressions.Nodes)
                    {
                        int before = constOperands.Count;
                        bool known;
                        if (inside && value is ValueRangeExpressionSyntax range)
                        {
                            if (range.Op.Kind != TokenKind.Colon) return false;
                            known = (IsUnboundedExpr(range.Left, scope) || Gather(range.Left)) && (IsUnboundedExpr(range.Right, scope) || Gather(range.Right));
                            if (!known) return false;
                        }
                        else known = Gather(value);
                        if (!known)
                        {
                            constOperands.RemoveRange(before, constOperands.Count - before);
                            if (unknownFill == UnknownFill.None && EvalUnknownBits(() => EvalConstBits(value, scope, frame, depth + 1)) is { } pattern)
                            {
                                width = Math.Max(width, (uint)pattern.Bin.Length);
                                signed &= pattern.IsSigned;
                            }
                            else if (!inside) return false;
                        }
                        items.Add((value, listed.Clause, known));
                    }
                }
                bool MatchesArray(ExpressionSyntax value, out bool found)
                {
                    var bit = OneBit(false);
                    bool constant = TryMatchItem(choice.Expr, value, scope, frame, depth, ref bit);
                    found = IsTrue(in bit);
                    return constant;
                }
                int next = mark;
                if (!ApplyContext(choice.Expr, width, signed, ref next, out var selector)) return false;
                foreach (var (value, statement, known) in items)
                {
                    bool hit = false;
                    if (inside && value is ValueRangeExpressionSyntax range)
                    {
                        hit = true;
                        if (!IsUnboundedExpr(range.Left, scope))
                        {
                            if (!ApplyContext(range.Left, width, signed, ref next, out var low)) return false;
                            hit = IsTrue(Ordered(in selector, in low, ConstBits.Cmp(in selector, in low) >= 0));
                        }
                        if (!IsUnboundedExpr(range.Right, scope))
                        {
                            if (!ApplyContext(range.Right, width, signed, ref next, out var high)) return false;
                            hit &= IsTrue(Ordered(in selector, in high, ConstBits.Cmp(in selector, in high) <= 0));
                        }
                    }
                    else if (known)
                    {
                        if (!ApplyContext(value, width, signed, ref next, out var bits)) return false;
                        hit = IsTrue(Matched(rule, in selector, in bits));
                    }
                    else if (!(unknownFill == UnknownFill.None && TryMatchUnknown(in selector, value, scope, frame, depth, wildcards, out hit)) &&
                        !(inside && MatchesArray(value, out hit))) return false;
                    if (!hit) continue;
                    clause = statement;
                    break;
                }
                return true;
            }
            finally
            {
                constOperands.RemoveRange(mark, constOperands.Count - mark);
            }
        }

        private bool GatherOperands(ExpressionSyntax? expr, ScopeContext scope, ConstEvalFrame? frame, int depth,
            out uint width, out bool signed)
        {
            width = 0;
            signed = false;
            expr = StripConstWrappers(expr);
            if (expr is null || depth > 256) return false;
            switch (expr.Kind)
            {
                case SyntaxKind.UnaryPlusExpression:
                case SyntaxKind.UnaryMinusExpression:
                case SyntaxKind.UnaryBitwiseNotExpression:
                    return GatherOperands(Unsafe.As<PrefixUnaryExpressionSyntax>(expr).Operand, scope, frame, depth + 1, out width, out signed);
                case SyntaxKind.AddExpression:
                case SyntaxKind.SubtractExpression:
                case SyntaxKind.MultiplyExpression:
                case SyntaxKind.DivideExpression:
                case SyntaxKind.ModExpression:
                case SyntaxKind.BinaryAndExpression:
                case SyntaxKind.BinaryOrExpression:
                case SyntaxKind.BinaryXorExpression:
                case SyntaxKind.BinaryXnorExpression:
                {
                    var b = Unsafe.As<BinaryExpressionSyntax>(expr);
                    if (!GatherOperands(b.Left, scope, frame, depth + 1, out uint lw, out bool ls) ||
                        !GatherOperands(b.Right, scope, frame, depth + 1, out uint rw, out bool rs)) return false;
                    width = Math.Max(lw, rw);
                    signed = ls && rs;
                    return true;
                }
                case SyntaxKind.LogicalShiftLeftExpression:
                case SyntaxKind.ArithmeticShiftLeftExpression:
                case SyntaxKind.LogicalShiftRightExpression:
                case SyntaxKind.ArithmeticShiftRightExpression:
                case SyntaxKind.PowerExpression:
                {
                    var b = Unsafe.As<BinaryExpressionSyntax>(expr);
                    if (!GatherOperands(b.Left, scope, frame, depth + 1, out width, out signed) ||
                        !TryEvalConstBits(b.Right, scope, frame, depth + 1, out var amount)) return false;
                    constOperands.Add(amount);
                    return true;
                }
                case SyntaxKind.ConditionalExpression:
                {
                    var cond = Unsafe.As<ConditionalExpressionSyntax>(expr);
                    if (!TryEvalConstPredicate(cond.Predicate, scope, frame, depth + 1, out bool take, out bool either)) return false;
                    constOperands.Add(ConstBits.FromU64(either ? 2UL : take ? 1UL : 0UL, 2));
                    if (either)   // both arms count
                    {
                        if (!GatherOperands(cond.Left, scope, frame, depth + 1, out uint tw, out bool ts) ||
                            !GatherOperands(cond.Right, scope, frame, depth + 1, out uint fw, out bool fs)) return false;
                        width = Math.Max(tw, fw);
                        signed = ts && fs;
                        return true;
                    }
                    if (!GatherOperands(take ? cond.Left : cond.Right, scope, frame, depth + 1, out width, out signed)) return false;
                    // The branch not taken still contributes its type. It must not
                    // be evaluated, because it can hold the recursive call that the
                    // condition is there to stop.
                    var other = take ? cond.Right : cond.Left;
                    bool seen = unknownSeen;
                    unknownSeen = false;
                    if (TryGetConstOperandType(other, scope, frame, depth + 1, out uint otherW, out bool otherS) ||
                        frame is null && TryGetVariableType(other, scope, depth + 1, out otherW, out otherS))
                    {
                        width = Math.Max(width, otherW);
                        signed &= otherS;
                    }
                    else if (frame is null && NamesVariable(other, scope)) return false; // Its width may matter, so this waits for run time.
                    else if (unknownSeen) return false;   // An evaluation with X gives its width.
                    unknownSeen = seen;
                    return true;
                }
                default:
                    if (!TryEvalConstBits(expr, scope, frame, depth + 1, out var value)) return false;
                    constOperands.Add(value);
                    width = value.Width;
                    signed = value.IsSigned;
                    return true;
            }
        }

        private bool ApplyContext(ExpressionSyntax? expr, uint width, bool signed, ref int next, out ConstBits result)
        {
            expr = StripConstWrappers(expr);
            result = default;
            switch (expr!.Kind)
            {
                case SyntaxKind.UnaryPlusExpression:
                case SyntaxKind.UnaryMinusExpression:
                case SyntaxKind.UnaryBitwiseNotExpression:
                    if (!ApplyContext(Unsafe.As<PrefixUnaryExpressionSyntax>(expr).Operand, width, signed, ref next, out var v)) return false;
                    result = expr.Kind switch
                    {
                        SyntaxKind.UnaryMinusExpression => Settle(UnknownRule.Arithmetic, in v, in v, v.Neg()),
                        SyntaxKind.UnaryBitwiseNotExpression => Invert(in v),
                        _ => v,
                    };
                    return true;
                case SyntaxKind.AddExpression:
                case SyntaxKind.SubtractExpression:
                case SyntaxKind.MultiplyExpression:
                case SyntaxKind.DivideExpression:
                case SyntaxKind.ModExpression:
                case SyntaxKind.BinaryAndExpression:
                case SyntaxKind.BinaryOrExpression:
                case SyntaxKind.BinaryXorExpression:
                case SyntaxKind.BinaryXnorExpression:
                {
                    var b = Unsafe.As<BinaryExpressionSyntax>(expr);
                    if (!ApplyContext(b.Left, width, signed, ref next, out var l) ||
                        !ApplyContext(b.Right, width, signed, ref next, out var r)) return false;
                    switch (expr.Kind)
                    {
                        case SyntaxKind.AddExpression: result = Settle(UnknownRule.Arithmetic, in l, in r, ConstBits.Add(in l, in r)); return true;
                        case SyntaxKind.SubtractExpression: result = Settle(UnknownRule.Arithmetic, in l, in r, ConstBits.Sub(in l, in r)); return true;
                        case SyntaxKind.MultiplyExpression: result = Settle(UnknownRule.Arithmetic, in l, in r, ConstBits.Mul(in l, in r)); return true;
                        case SyntaxKind.DivideExpression: return TryDivide(in l, in r, false, out result);
                        case SyntaxKind.ModExpression: return TryDivide(in l, in r, true, out result);
                        case SyntaxKind.BinaryAndExpression: result = Both(in l, in r); return true;
                        case SyntaxKind.BinaryOrExpression: result = Either(in l, in r); return true;
                        case SyntaxKind.BinaryXorExpression: result = Settle(UnknownRule.Xor, in l, in r, ConstBits.BitXor(in l, in r)); return true;
                        default: result = Invert(Settle(UnknownRule.Xor, in l, in r, ConstBits.BitXor(in l, in r))); return true;
                    }
                }
                case SyntaxKind.LogicalShiftLeftExpression:
                case SyntaxKind.ArithmeticShiftLeftExpression:
                case SyntaxKind.LogicalShiftRightExpression:
                case SyntaxKind.ArithmeticShiftRightExpression:
                case SyntaxKind.PowerExpression:
                {
                    if (!ApplyContext(Unsafe.As<BinaryExpressionSyntax>(expr).Left, width, signed, ref next, out var l)) return false;
                    var amount = constOperands[next++];
                    if (expr.Kind == SyntaxKind.PowerExpression && !l.IsNonZero && amount.SignBit && unknownFill == UnknownFill.None)
                    {
                        unknownSeen = true;   // 0 to a negative power is X (table 11-4).
                        return false;
                    }
                    result = expr.Kind switch
                    {
                        SyntaxKind.LogicalShiftRightExpression => l.Shr(amount.ToShiftAmount()),
                        SyntaxKind.ArithmeticShiftRightExpression => l.Shr(amount.ToShiftAmount(), true),
                        SyntaxKind.PowerExpression => ConstBits.Pow(in l, in amount),
                        _ => l.Shl(amount.ToShiftAmount()),
                    };
                    result = Settle(expr.Kind == SyntaxKind.PowerExpression ? UnknownRule.Power : UnknownRule.Shift, in l, in amount, in result);
                    return true;
                }
                case SyntaxKind.ConditionalExpression:
                {
                    var cond = Unsafe.As<ConditionalExpressionSyntax>(expr);
                    ulong choice = constOperands[next++].ToU64();
                    if (choice < 2) return ApplyContext(choice == 1 ? cond.Left : cond.Right, width, signed, ref next, out result);
                    if (!ApplyContext(cond.Left, width, signed, ref next, out var yes) ||
                        !ApplyContext(cond.Right, width, signed, ref next, out var no)) return false;
                    result = Settle(UnknownRule.Merge, in yes, in no, in yes);
                    return true;
                }
                default:
                    result = ExtendOperand(expr, constOperands[next++], width, signed);
                    return true;
            }
        }

        // Division by zero has no two-state value.
        private bool TryDivide(in ConstBits left, in ConstBits right, bool remainder, out ConstBits result)
        {
            if (!ConstBits.DivRem(in left, in right, remainder, out result))
            {
                if (unknownFill == UnknownFill.None) { unknownSeen = true; return false; }
                result = ConstBits.Zero(left.Width, left.IsSigned);
            }
            result = Settle(UnknownRule.Divide, in left, in right, in result);
            return true;
        }

        private bool TryEvalConstPredicate(ConditionalPredicateSyntax predicate, ScopeContext scope, ConstEvalFrame? frame,
            int depth, out bool holds) => TryEvalConstPredicate(predicate, scope, frame, depth, out holds, out _);

        // An unknown condition doesn't hold, but `?:` takes something of both arms then.
        private bool TryEvalConstPredicate(ConditionalPredicateSyntax predicate, ScopeContext scope, ConstEvalFrame? frame,
            int depth, out bool holds, out bool unknown)
        {
            holds = unknown = false;
            bool any = false;
            foreach (var condition in predicate.Conditions.Nodes)
            {
                any = true;
                if (condition.MatchesClause is not null ||
                    !TryEvalConstBits(condition.Expr, scope, frame, depth, out var value)) return false;
                var truth = Truth(in value);
                if (IsUnknown(in truth)) unknown = true;
                else if (!truth.IsNonZero) { unknown = false; return true; }
            }
            holds = any && !unknown;
            return any;
        }

        // The type of an operand that reads variables.
        // Whether an expression is a variable, or a part of one.
        private static bool NamesVariable(ExpressionSyntax expr, ScopeContext scope)
        {
            for (ExpressionSyntax? e = StripConstWrappers(expr);;)
                switch (e)
                {
                    case ElementSelectExpressionSyntax select: e = select.Left; break;
                    case MemberAccessExpressionSyntax member: e = member.Left; break;
                    case ScopedNameSyntax { Separator.Kind: TokenKind.Dot } path: e = path.Left; break;
                    case IdentifierSelectNameSyntax select: return scope.LookupDecl(select.Identifier.ValueText) is not null;
                    case IdentifierNameSyntax name: return scope.LookupDecl(name.Identifier.ValueText) is not null;
                    default: return false;
                }
        }

        private bool TryGetVariableType(ExpressionSyntax expr, ScopeContext scope, int depth, out uint width, out bool signed)
        {
            (width, signed) = (0, false);
            if (TryInferExprType(expr, scope, null, new SourceManager(), depth) is not { AliasKind: null, Width: > 0 and <= uint.MaxValue, Typespec: { } typespec } type ||
                UnwrapRefTypespec(typespec) is not { } layout ||
                !IsIntegralTypespec(layout) && layout.ObjectType != UhdmObjectType.PackedArrayTypespec && !layout.GetFieldBool("VpiPacked")) return false;
            (width, signed) = ((uint)type.Width, type.IsSigned);
            return true;
        }

        // The type of an operand that is not evaluated. User functions report
        // their declared return type without being called.
        private bool TryGetConstOperandType(ExpressionSyntax? expr, ScopeContext scope, ConstEvalFrame? frame, int depth,
            out uint width, out bool signed)
        {
            width = 0;
            signed = false;
            expr = StripConstWrappers(expr);
            if (expr is null || depth > 256) return false;
            switch (expr)
            {
                case PrefixUnaryExpressionSyntax { Kind: SyntaxKind.UnaryPlusExpression or SyntaxKind.UnaryMinusExpression or
                    SyntaxKind.UnaryBitwiseNotExpression } unary:
                    return TryGetConstOperandType(unary.Operand, scope, frame, depth + 1, out width, out signed);
                case BinaryExpressionSyntax { Kind: SyntaxKind.AddExpression or SyntaxKind.SubtractExpression or
                    SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression or SyntaxKind.ModExpression or
                    SyntaxKind.BinaryAndExpression or SyntaxKind.BinaryOrExpression or SyntaxKind.BinaryXorExpression or
                    SyntaxKind.BinaryXnorExpression } binary:
                    if (!TryGetConstOperandType(binary.Left, scope, frame, depth + 1, out uint lw, out bool ls) ||
                        !TryGetConstOperandType(binary.Right, scope, frame, depth + 1, out uint rw, out bool rs)) return false;
                    width = Math.Max(lw, rw);
                    signed = ls && rs;
                    return true;
                case BinaryExpressionSyntax { Kind: SyntaxKind.LogicalShiftLeftExpression or SyntaxKind.ArithmeticShiftLeftExpression or
                    SyntaxKind.LogicalShiftRightExpression or SyntaxKind.ArithmeticShiftRightExpression or
                    SyntaxKind.PowerExpression } shift:
                    return TryGetConstOperandType(shift.Left, scope, frame, depth + 1, out width, out signed);
                case BinaryExpressionSyntax:
                case InsideExpressionSyntax:
                case PrefixUnaryExpressionSyntax:
                    width = 1;
                    return true;
                case ConditionalExpressionSyntax cond:
                    if (!TryGetConstOperandType(cond.Left, scope, frame, depth + 1, out uint tw, out bool ts) ||
                        !TryGetConstOperandType(cond.Right, scope, frame, depth + 1, out uint fw, out bool fs)) return false;
                    width = Math.Max(tw, fw);
                    signed = ts && fs;
                    return true;
                case InvocationExpressionSyntax { Left: IdentifierNameSyntax name } when
                    scope.LookupFuncDecl(name.Identifier.ValueText) is { Kind: SyntaxKind.FunctionDeclaration } function:
                    if (function.Prototype.ReturnType is { Kind: SyntaxKind.StringType or SyntaxKind.RealType or
                        SyntaxKind.RealTimeType or SyntaxKind.ShortRealType or SyntaxKind.VoidType }) return false;
                    (width, signed) = ResolveTypeWidthConst(function.Prototype.ReturnType, scope);
                    return true;
                default:
                    constCallSuppression++;
                    try
                    {
                        if (!TryEvalConstBits(expr, scope, frame, depth + 1, out var value)) return false;
                        width = value.Width;
                        signed = value.IsSigned;
                        return true;
                    }
                    finally { constCallSuppression--; }
            }
        }

        // Evaluates an initializer in the context of its declared type.
        private ConstBits? EvalConstForTarget(ExpressionSyntax? expr, ScopeContext scope, (uint? Width, bool IsSigned)? target,
            ConstEvalFrame? frame = null, int depth = 0) =>
            EvalConstBits(expr, scope, frame, depth, target?.Width ?? 0) is ConstBits value ? CoerceParamBits(expr, value, target) : null;

        private static bool IsRealDataType(DataTypeSyntax? type, ScopeContext scope) =>
            type?.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType ||
            type is NamedTypeSyntax named && scope.LookupTypedef(ExtractNameText(named.Name)) is
                { AliasKind: null, VarKind: UhdmObjectType.RealVar or UhdmObjectType.ShortRealVar };

        /// <summary>The keyword for a name that stands for a real or a string, so that its constants are what the name means.</summary>
        private DataTypeSyntax BasicType(DataTypeSyntax type, ScopeContext scope)
        {
            if (type is not NamedTypeSyntax named || NamedType(named, scope) is not { AliasKind: null, AliasRange: null, AliasDims: null, InnerAxes: null, FixedRow: null } known) return type;
            var (kind, word, text) = known.VarKind switch
            {
                UhdmObjectType.RealVar => (SyntaxKind.RealType, TokenKind.RealKeyword, "real"),
                UhdmObjectType.ShortRealVar => (SyntaxKind.ShortRealType, TokenKind.ShortRealKeyword, "shortreal"),
                UhdmObjectType.StringVar => (SyntaxKind.StringType, TokenKind.StringKeyword, "string"),
                _ => default
            };
            return text is null ? type : new KeywordTypeSyntax(kind, MakeToken(word, text, type.FirstToken()?.Location ?? default));
        }

        private DataTypeSyntax? CastType(ExpressionSyntax target, ScopeContext scope) => target switch
        {
            DataTypeSyntax type => BasicType(type, scope),
            NameSyntax name when BasicType(new NamedTypeSyntax(name), scope) is KeywordTypeSyntax type => type,
            _ => null
        };

        private ParameterDeclarationSyntax WithBasicType(ParameterDeclarationSyntax declaration, ScopeContext scope) =>
            BasicType(declaration.Type, scope) is var type && ReferenceEquals(type, declaration.Type) ? declaration
                : new ParameterDeclarationSyntax(declaration.Keyword, type, declaration.Declarators);

        // An assignment pattern has no type of its own, so a parameter initializer
        // needs the declared packed dimensions and not only the total width.
        private ConstBits? EvalParamBits(ExpressionSyntax expr, ScopeContext scope,
            (uint? Width, bool IsSigned, (long Left, long Right)[] PackedDims)? type, DataTypeSyntax? declared = null)
        {
            if (StripParens(expr) is AssignmentPatternExpressionSyntax pattern)
            {
                if (pattern.Type is not null)
                {
                    if (EvalConstStructParam(pattern.Type, pattern, scope) is { } record) return record.Full;
                    declared = pattern.Type;
                    type = ResolveExplicitParamType(pattern.Type, scope);
                }
                if (type is not (uint width, bool signed, var dims)) return null;
                // A type name can stand for a packed array of structures.
                var element = declared switch
                {
                    NamedTypeSyntax { Name: ScopedNameSyntax { Left: IdentifierNameSyntax package, Right: IdentifierNameSyntax name } } =>
                        PackageTypedef(package.Identifier.ValueText, name.Identifier.ValueText)?.ElemStructTs,
                    NamedTypeSyntax { Name: IdentifierNameSyntax name } => scope.LookupTypedef(name.Identifier.ValueText)?.ElemStructTs,
                    _ => null,
                };
                int recordAxes = element is null ? 0 : PackedRecordAxes(new TypeInfo { ElemStructTs = element, PackedDims = dims, Width = width });
                return TryEvalPackedPattern(pattern, width, dims, 0, scope, null, 0, out var value, element, recordAxes) ? value.Resize(width, signed) : null;
            }
            return EvalConstBits(expr, scope, null, 0, type?.Width ?? 0);
        }

        // A value that EvalParamBits can't give. 1'bx << 1 is 0 in one bit, but not in the width of a wider parameter.
        private long? EvalParamNumber(ExpressionSyntax expr, ScopeContext scope,
            (uint? Width, bool IsSigned, (long Left, long Right)[] PackedDims)? type, DataTypeSyntax? declared)
        {
            unknownSeen = false;
            return EvalParamBits(expr, scope, type, declared) is null && unknownSeen ? null : EvalConst(expr, scope);
        }

        private static ExpressionSyntax StripParens(ExpressionSyntax expr)
        {
            while (expr is ParenthesizedExpressionSyntax paren) expr = paren.Expression;
            return expr;
        }

        // IEEE 1800-2023 10.9.1. Items fill the outermost remaining dimension from its
        // left bound. A vector without written dimensions is indexed [width-1:0].
        // The items of dimension recordAxes are values of the structure record.
        private bool TryEvalPackedPattern(AssignmentPatternExpressionSyntax pattern, uint width, (long Left, long Right)[] dims, int dim,
            ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result, UhdmNode? record = null, int recordAxes = 0,
            bool quiet = false)
        {
            result = default;
            if (depth > 256 || width is 0 or > 65536) return false;
            var (left, right) = dim < dims.Length ? dims[dim] : (width - 1L, 0L);
            Int128 extent = Int128.Abs((Int128)left - right) + 1;
            if (extent > width || width % (uint)extent != 0) return false;
            int count = (int)extent;
            uint laneWidth = width / (uint)count;
            var lanes = new ConstBits[count];

            bool Lane(ExpressionSyntax expr, out ConstBits lane)
            {
                if (record is not null && dim + 1 == recordAxes && StripParens(expr) is AssignmentPatternExpressionSyntax)
                {
                    lane = default;
                    if (EvalConstStructByTs(record, expr, scope, 0, quiet, frame, quiet) is not { } fields) return false;
                    lane = fields.Full.Resize(laneWidth, false);
                    return true;
                }
                if (StripParens(expr) is AssignmentPatternExpressionSyntax { Type: null } nested)
                    return TryEvalPackedPattern(nested, laneWidth, dims, dim + 1, scope, frame, depth + 1, out lane, record, recordAxes, quiet);
                if (!TryEvalConstBits(expr, scope, frame, depth + 1, out lane, laneWidth)) return false;
                lane = CoerceParamBits(expr, lane, (laneWidth, false));
                return true;
            }

            switch (pattern.Pattern)
            {
                case SimpleAssignmentPatternSyntax simple:
                    if (simple.Items.Nodes.Count() != count) return false;
                    int position = 0;
                    foreach (var item in simple.Items.Nodes)
                        if (!Lane(item, out lanes[position++])) return false;
                    break;
                case ReplicatedAssignmentPatternSyntax replicated:
                {
                    int period = replicated.Items.Nodes.Count();
                    if (period == 0 || EvalConst(replicated.CountExpr, scope) is not long repeat || repeat < 1 ||
                        (Int128)repeat * period != count) return false;
                    int index = 0;
                    foreach (var item in replicated.Items.Nodes)
                        if (!Lane(item, out lanes[index++])) return false;
                    for (; index < count; index++) lanes[index] = lanes[index - period];
                    break;
                }
                case StructuredAssignmentPatternSyntax keyed:
                {
                    var bound = new bool[count];
                    ExpressionSyntax? fallback = null;
                    foreach (var item in keyed.Items.Nodes)
                    {
                        if (item.Key.Kind == SyntaxKind.DefaultPatternKeyExpression)
                        {
                            if (fallback is not null) return false;
                            fallback = item.Expr;
                            continue;
                        }
                        if (EvalConst(item.Key, scope) is not long key || key < Math.Min(left, right) || key > Math.Max(left, right)) return false;
                        int slot = (int)Math.Abs(key - left);
                        if (bound[slot] || !Lane(item.Expr, out lanes[slot])) return false;
                        bound[slot] = true;
                    }
                    if (bound.Contains(false))
                    {
                        if (fallback is null || !Lane(fallback, out var fill)) return false;
                        for (int i = 0; i < count; i++)
                            if (!bound[i]) lanes[i] = fill;
                    }
                    break;
                }
                default:
                    return false;
            }
            result = ConstBits.Concat(lanes);
            return true;
        }

        // Some actuals have a value only in the type of the formal: assignment patterns,
        // $, and constants with X or Z bits. Using the default instead of an actual that
        // cannot be evaluated would silently change the design.
        private bool BindParameterActual(ExpressionSyntax? actual, ScopeContext? caller, ScopeContext scope, UhdmNode inst, DataTypeSyntax type,
            (uint? Width, bool IsSigned, (long Left, long Right)[] PackedDims)? typeInfo, DeclaratorSyntax decl, SourceManager sm)
        {
            if (actual is null || caller is null) return false;
            string name = decl.Name.ValueText;
            (uint? Width, bool IsSigned)? target = typeInfo is { } info ? (info.Width, info.IsSigned) : null;
            // A type parameter can make the formal an unpacked array. Elements are matched
            // in declaration order.
            if (StripParens(actual) is IdentifierNameSyntax source && caller.LookupConstArray(source.Identifier.ValueText) is { } elements &&
                type is NamedTypeSyntax named && scope.LookupTypedef(ExtractNameText(named.Name)) is { } alias &&
                (alias.AliasDims ?? (alias.AliasRange is { } only ? [only] : null)) is { Length: > 0 } ranges)
            {
                if (elements.Dims.Length == ranges.Length && elements.ElemWidth == alias.Width && elements.IsSigned == alias.IsSigned &&
                    elements.Dims.Zip(ranges).All(axis => axis.First.Length == Int128.Abs((Int128)axis.Second.Left - axis.Second.Right) + 1))
                {
                    scope.ConstArrays[name] = new LocalConstArray(elements.ElemWidth, elements.IsSigned,
                        [.. elements.Dims.Zip(ranges, (axis, range) => axis with { Left = range.Left, Right = range.Right, Low = Math.Min(range.Left, range.Right) })],
                        (ConstBits[])elements.Elems.Clone(), elements.ElemStructTs) { IntElements = elements.IntElements, ElemDims = elements.ElemDims };
                    return true;
                }
            }
            if (IsUnboundedExpr(actual, caller))
            {
                scope.UnboundedParams.Add(name);
                EmitParameter(scope, inst, type, decl, name, 0, false, true, sm,
                    target is { } unbounded ? ConstBits.FromI64(0, unbounded.Width ?? 32, unbounded.IsSigned) : null);
                return true;
            }
            if (ResolveStructTypespecNode(type, scope) is { } record)
            {
                if (EvalConstStructByTs(record, actual, caller, 0) is { } fields)
                {
                    EmitParameter(scope, inst, type, decl, name, fields.Full.ToI64(), false, true, sm, fields.Full);
                    foreach (var (field, bits) in fields.Fields)
                    {
                        scope.Params[$"{name}.{field}"] = bits.ToI64();
                        scope.WideParams[$"{name}.{field}"] = bits;
                    }
                    return true;
                }
            }
            else if (EvalParamBits(actual, caller, typeInfo, type) is ConstBits value)
            {
                value = CoerceParamBits(actual, value, target);
                EmitParameter(scope, inst, type, decl, name, value.ToI64(), false, true, sm, value);
                return true;
            }
            if (TryLowerFourStateParamConst(actual, caller, inst, target, sm, type, typeInfo, scope) is { } fourState)
            {
                EmitParameter(scope, inst, type, decl, name, 0, false, true, sm, null, fourState);
                return true;
            }
            var location = actual.FirstToken()?.Location ?? decl.Name.Location;
            AddError($"VFE_UNRESOLVED_PARAMETER {sm.GetFileName(location)}:{sm.GetLineNumber(location)} cannot evaluate the value given to {name}");
            return true;
        }

        // A parameter without a value has no safe substitute. Report it and return a
        // placeholder that only lets elaboration continue to later errors.
        private UhdmNode RealConstant(double value, SyntaxNode at, UhdmNode parent, SourceManager sm)
        {
            var constant = db.Create(UhdmObjectType.Constant);
            constant.Parent = parent;
            SetLoc(constant, at, sm);
            constant.SetInt("VpiConstType", UhdmVpi.VpiRealConst);
            constant.SetString("VpiValue", "REAL:" + value.ToString("R", CultureInfo.InvariantCulture));
            constant.SetString("VpiDecompile", value.ToString("G", CultureInfo.InvariantCulture));
            constant.SetInt("VpiSize", 64);
            var type = db.Create(UhdmObjectType.RealTypespec);
            type.Parent = constant;
            constant.SetRef("Typespec", WrapRefTypespec(type, constant));
            return constant;
        }

        private double RealParameterValue(DeclaratorSyntax decl, string name, ScopeContext scope, SourceManager sm)
        {
            if (decl.Initializer?.Expr is not { } value) return 0;
            var saved = scope.ParameterSource;
            scope.ParameterSource = sm;
            try
            {
                return EvalConstReal(value, scope) ?? EvalConstBits(value, scope, null)?.ToDouble() ?? EvalConst(value, scope) ?? ReportUnresolvedParameter(decl, name, sm);
            }
            finally { scope.ParameterSource = saved; }
        }

        private long ReportUnresolvedParameter(DeclaratorSyntax decl, string name, SourceManager sm)
        {
            if (ReportConstantFatal(decl, sm)) return 0;
            AddError($"VFE_UNRESOLVED_PARAMETER {sm.GetFileName(decl.Name.Location)}:{sm.GetLineNumber(decl.Name.Location)} cannot evaluate the value of {name}");
            return 0;
        }

        private UhdmNode UnsupportedExpr(ExpressionSyntax expr, SourceManager sm)
        {
            var location = expr.FirstToken()?.Location ?? default;
            AddError($"VFE_UNSUPPORTED_EXPR {sm.GetFileName(location)}:{sm.GetLineNumber(location)} unsupported expression {expr.Kind}");
            return MakeUIntConst(0);
        }

        // Terms joined by &&& hold when all of them do, evaluated left to right,
        // which is the logical-and operator. An expression has no place to declare the
        // variables a pattern binds, so later terms and the first arm of a conditional
        // operator read the matched members instead. The caller removes their frame.
        private UhdmNode LowerPredicate(ConditionalPredicateSyntax predicate, ScopeContext scope, UhdmNode parent, SourceManager sm,
            out Dictionary<string, SyntaxNode>? bound)
        {
            bound = null;
            UhdmNode? result = null;
            foreach (var condition in predicate.Conditions.Nodes)
            {
                var term = condition.Expr;
                if (bound is not null) RejectBoundSelects(term, bound, sm);
                if (condition.MatchesClause is { } matches)
                {
                    List<ExpressionSyntax> tests = [];
                    List<PatternBinding> bindings = [];
                    string? reason = !IsRepeatable(term) ? "the matched value is not a variable"
                        : bound is not null && StripParens(term) is IdentifierNameSyntax earlier && bound.ContainsKey(earlier.Identifier.ValueText)
                            ? MatchPattern((ExpressionSyntax)bound[earlier.Identifier.ValueText], matches.Pattern, false, scope, tests, bindings)
                            : MatchPattern(term, matches.Pattern, false, scope, tests, bindings);
                    if (reason is not null) ReportPattern(reason, matches, sm);
                    term = JoinTests(tests, matches.MatchesKeyword.Location);
                    if (bindings.Count > 0 && bound is null) letArgFrames.Add(bound = new(StringComparer.Ordinal));
                    foreach (var binding in bindings) bound![binding.Name.ValueText] = binding.Value;
                }
                if (result is null)
                {
                    result = LowerExpr(term, scope, parent, sm);
                    continue;
                }
                var both = db.Create(UhdmObjectType.Operation);
                both.Parent = parent;
                SetLoc(both, condition, sm);
                both.SetInt("VpiOpType", UhdmVpi.VpiLogAndOp);
                result.Parent = both;
                both.AddListRef("Operands", result);
                both.AddListRef("Operands", LowerExpr(term, scope, both, sm));
                result = both;
            }
            return result ?? MakeUIntConst(0);
        }

        // Substitution replaces whole names only, not the root of a longer selection.
        private void RejectBoundSelects(ExpressionSyntax expr, Dictionary<string, SyntaxNode> bound, SourceManager sm)
        {
            Token? previous = null;
            bool rejected = false;
            SyntaxPrinter.VisitTokens(expr, token =>
            {
                if (!rejected && token.Kind is TokenKind.Dot or TokenKind.OpenBracket && previous is { Kind: TokenKind.Identifier } && bound.ContainsKey(previous.ValueText))
                {
                    rejected = true;
                    ReportPattern($"a select of {previous.ValueText} in an expression", expr, sm);
                }
                previous = token;
            });
        }

        // Whether an actual such as 1'bx << 1, which is 0 in one bit, has X or Z digits in the width of the formal.
        private bool OverridesWithUnknown(ConstBits bound, (uint? Width, bool IsSigned)? target, ParameterActuals? actuals,
            string name, int position, ScopeContext? caller)
        {
            if (target?.Width is not uint width || width <= bound.Width || caller is null || actuals?.Find(name, position) is not { } expr ||
                EvalConstBits(expr, caller, null) is not ConstBits natural ||
                natural.Width != bound.Width || ConstBits.Cmp(in natural, in bound) != 0) return false;
            unknownSeen = false;
            return EvalConstForTarget(expr, caller, target) is null && unknownSeen;
        }

        // An override is written in the caller but takes the type of the formal, which
        // is known only here. A defparam can replace the written actual, so use the
        // expression only when it still produces the bound value.
        private ConstBits CoerceOverride(ConstBits bound, (uint? Width, bool IsSigned)? target, ParameterActuals? actuals,
            string name, int position, ScopeContext? caller)
        {
            if (target?.Width is uint width && width > bound.Width && caller is not null &&
                actuals?.Find(name, position) is { } expr &&
                EvalConstBits(expr, caller, null) is ConstBits natural &&
                natural.Width == bound.Width && ConstBits.Cmp(in natural, in bound) == 0 &&
                EvalConstForTarget(expr, caller, target) is ConstBits converted) return converted;
            return CoerceParamBits(null, bound, target);
        }

        // IEEE 1800-2023 11.4.13. X and Z digits of an item match anything.
        // Whether the item of an `inside` list matches the value.
        private bool TryMatchItem(ExpressionSyntax selector, ExpressionSyntax item, ScopeContext scope, ConstEvalFrame? frame, int depth, ref ConstBits hit)
        {
            if (item is ValueRangeExpressionSyntax range)
            {
                bool open = IsUnboundedExpr(range.Left, scope), endless = IsUnboundedExpr(range.Right, scope);
                ConstBits above = OneBit(true), below = OneBit(true);
                if (range.Op.Kind != TokenKind.Colon) return false;
                if (!open)
                {
                    if (!TryEvalOperandPair(selector, range.Left, scope, frame, depth, out var value, out var low)) return false;
                    above = Ordered(in value, in low, ConstBits.Cmp(in value, in low) >= 0);
                }
                if (!endless)
                {
                    if (!TryEvalOperandPair(selector, range.Right, scope, frame, depth, out var value, out var high)) return false;
                    below = Ordered(in value, in high, ConstBits.Cmp(in value, in high) <= 0);
                }
                hit = Either(in hit, Both(in above, in below));
            }
            else if (StripConstWrappers(item) is IdentifierNameSyntax { Identifier.ValueText: var name } &&
                (frame?.Arrays.GetValueOrDefault(name) ?? (frame?.Vars.ContainsKey(name) == true ? null : scope.LookupConstArray(name))) is { } array)
            {
                if (!IsSet(array) || !TryEvalConstBits(selector, scope, frame, depth + 1, out var value)) return false;
                if (array.ElemWidth > value.Width && TakesContext(selector) &&
                    (value.IsSigned && !array.IsSigned || !TryEvalConstBits(selector, scope, frame, depth + 1, out value, array.ElemWidth))) return false;
                uint width = Math.Max(value.Width, array.ElemWidth);
                bool signed = value.IsSigned && array.IsSigned;
                value = value.ResizeWithExt(width, signed, signed);
                bool twoState = frame is not null && unknownFill != UnknownFill.None && IsTwoStateLocal(frame, name, scope);
                foreach (var stored in array.Elems)
                {
                    var element = twoState ? DropUnknown(in stored) : stored;
                    hit = Either(in hit, Matched(UnknownRule.Wildcard, in value, element.ResizeWithExt(width, signed, signed)));
                }
            }
            else
            {
                if (!TryEvalOperandPair(selector, item, scope, frame, depth, out var value, out var match))
                {
                    if (unknownFill != UnknownFill.None || !TryEvalConstBits(selector, scope, frame, depth + 1, out value) ||
                        !TryMatchUnknown(in value, item, scope, frame, depth, WildcardRule.All, out bool matches, selector)) return false;
                    hit = Either(in hit, OneBit(matches));
                    return true;
                }
                hit = Either(in hit, Matched(UnknownRule.Wildcard, in value, in match));
            }
            return true;
        }

        private bool TryEvalInsideBits(InsideExpressionSyntax inside, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result)
        {
            result = default;
            var hit = OneBit(false);
            foreach (var item in inside.Ranges.ValueRanges.Nodes)
            {
                if (!TryMatchItem(inside.Expr, item, scope, frame, depth, ref hit)) return false;
            }
            result = hit;
            return true;
        }

        // IEEE 1800-2023 6.12.1. A real operand of an integral cast rounds to the
        // nearest integer, with halves away from zero.
        private bool TryEvalRealToBits(ExpressionSyntax expr, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result)
        {
            result = default;
            if (frame is not null || EvalConstReal(expr, scope, depth) is not double real || !double.IsFinite(real)) return false;
            real = Math.Round(real, MidpointRounding.AwayFromZero);
            if (real is < long.MinValue or >= 9223372036854775808.0) return false;
            result = ConstBits.FromI64((long)real, 64, true);
            return true;
        }

        // IEEE 1800-2023 20.9. Outside of EvalUnknownBits the operand has no X or Z
        // for such control bits to count.
        private bool TryEvalCountBits(InvocationExpressionSyntax call, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result)
        {
            result = default;
            if (call.Arguments is null) return false;
            ConstBits? operand = null;
            bool zeros = false, ones = false, control = false, xs = false, zs = false;
            foreach (var argument in call.Arguments.Parameters.Nodes)
            {
                if (argument is not OrderedArgumentSyntax ordered || UnwrapPropExpr(ordered.Expr) is not { } expr) return false;
                if (operand is null)
                {
                    if (!TryEvalConstBits(expr, scope, frame, depth + 1, out var value)) return false;
                    operand = value;
                    continue;
                }
                control = true;
                if (TryEvalConstBits(expr, scope, frame, depth + 1, out var bit))
                {
                    bit = bit.Slice(0, 0);
                    if (Settle(UnknownRule.OnlyX, in bit, in bit, ConstBits.Zero(1)).IsNonZero) xs = true;
                    else if (IsUnknown(in bit)) zs = true;
                    else if (bit.GetBit(0)) ones = true;
                    else zeros = true;
                }
                else if (StripConstWrappers(expr) is not (IntegerVectorExpressionSyntax or LiteralExpressionSyntax
                    { Kind: SyntaxKind.UnbasedUnsizedLiteralExpression })) return false;
            }
            if (operand is not ConstBits bits || !control) return false;
            long count = (ones ? DropUnknown(in bits).PopCount() : 0) + (zeros ? DropUnknown(Invert(in bits)).PopCount() : 0);
            if (xs) count += Settle(UnknownRule.OnlyX, in bits, in bits, ConstBits.Zero(bits.Width)).PopCount();
            if (zs) count += Settle(UnknownRule.OnlyZ, in bits, in bits, ConstBits.Zero(bits.Width)).PopCount();
            result = ConstBits.FromI64(count);
            return true;
        }

        // IEEE 1800-2023 11.4.14. A wider target takes the stream left-aligned.
        private bool TryEvalStreamBits(StreamingConcatenationExpressionSyntax stream, ScopeContext scope, ConstEvalFrame? frame,
            int depth, uint contextWidth, out ConstBits result)
        {
            result = default;
            List<ConstBits> parts = [];
            foreach (var part in stream.Expressions.Nodes)
            {
                if (part.WithRange is not null || !TryEvalConstBits(part.Expression, scope, frame, depth + 1, out var value)) return false;
                parts.Add(value);
            }
            if (parts.Sum(p => (long)p.Width) > ConstBits.MaxWidth) return false;
            var bits = ConstBits.Concat(CollectionsMarshal.AsSpan(parts));
            if (stream.OperatorToken.Kind == TokenKind.LeftShift)
            {
                long slice = 1;
                if (stream.SliceSize is { } size)
                {
                    if (TryEvalConstBits(size, scope, frame, depth + 1, out var count))
                    {
                        TraceUnknown(in count);
                        slice = count.ToI64();
                    }
                    else if (size is DataTypeSyntax type) slice = ResolveTypeWidthConst(type, scope).Width;
                    else return false;
                    if (slice <= 0) return false;
                }
                var reversed = ConstBits.Zero(bits.Width);
                for (long low = 0; low < bits.Width; low += slice)
                {
                    long high = Math.Min(low + slice, bits.Width) - 1;
                    var chunk = bits.Slice((uint)high, (uint)low);
                    reversed.SetSlice((uint)(bits.Width - 1 - low), (uint)(bits.Width - 1 - high), in chunk);
                }
                bits = reversed;
            }
            if (contextWidth > bits.Width) bits = bits.Resize(contextWidth).Shl(contextWidth - bits.Width);
            bits.IsSigned = false;
            result = bits;
            return true;
        }
    }
}
