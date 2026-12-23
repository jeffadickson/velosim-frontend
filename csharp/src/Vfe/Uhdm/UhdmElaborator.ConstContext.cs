using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vfe.Parsing;
using Vfe.Syntax;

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
                    if (!TryEvalConstPredicate(cond.Predicate, scope, frame, depth + 1, out bool take)) return false;
                    constOperands.Add(ConstBits.FromU64(take ? 1UL : 0UL, 1));
                    if (!GatherOperands(take ? cond.Left : cond.Right, scope, frame, depth + 1, out width, out signed)) return false;
                    // The branch not taken still contributes its type. It must not
                    // be evaluated, because it can hold the recursive call that the
                    // condition is there to stop.
                    if (TryGetConstOperandType(take ? cond.Right : cond.Left, scope, frame, depth + 1, out uint otherW, out bool otherS))
                    {
                        width = Math.Max(width, otherW);
                        signed &= otherS;
                    }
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
                        SyntaxKind.UnaryMinusExpression => v.Neg(),
                        SyntaxKind.UnaryBitwiseNotExpression => v.BitNot(),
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
                        case SyntaxKind.AddExpression: result = ConstBits.Add(in l, in r); return true;
                        case SyntaxKind.SubtractExpression: result = ConstBits.Sub(in l, in r); return true;
                        case SyntaxKind.MultiplyExpression: result = ConstBits.Mul(in l, in r); return true;
                        case SyntaxKind.DivideExpression: return ConstBits.DivRem(in l, in r, false, out result);
                        case SyntaxKind.ModExpression: return ConstBits.DivRem(in l, in r, true, out result);
                        case SyntaxKind.BinaryAndExpression: result = ConstBits.BitAnd(in l, in r); return true;
                        case SyntaxKind.BinaryOrExpression: result = ConstBits.BitOr(in l, in r); return true;
                        case SyntaxKind.BinaryXorExpression: result = ConstBits.BitXor(in l, in r); return true;
                        default: result = ConstBits.BitXor(in l, in r).BitNot(); return true;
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
                    result = expr.Kind switch
                    {
                        SyntaxKind.LogicalShiftRightExpression => l.Shr(amount.ToShiftAmount()),
                        SyntaxKind.ArithmeticShiftRightExpression => l.Shr(amount.ToShiftAmount(), true),
                        SyntaxKind.PowerExpression => ConstBits.Pow(in l, in amount),
                        _ => l.Shl(amount.ToShiftAmount()),
                    };
                    return true;
                }
                case SyntaxKind.ConditionalExpression:
                {
                    var cond = Unsafe.As<ConditionalExpressionSyntax>(expr);
                    return ApplyContext(constOperands[next++].IsNonZero ? cond.Left : cond.Right, width, signed, ref next, out result);
                }
                default:
                    result = ExtendOperand(expr, constOperands[next++], width, signed);
                    return true;
            }
        }

        private bool TryEvalConstPredicate(ConditionalPredicateSyntax predicate, ScopeContext scope, ConstEvalFrame? frame,
            int depth, out bool holds)
        {
            holds = false;
            bool any = false;
            foreach (var condition in predicate.Conditions.Nodes)
            {
                any = true;
                if (condition.MatchesClause is not null ||
                    !TryEvalConstBits(condition.Expr, scope, frame, depth, out var value)) return false;
                if (!value.IsNonZero) return true;
            }
            holds = any;
            return any;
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

        // IEEE 1800-2023 11.4.13. Items with X or Z bits are wildcards and are not
        // representable here, so they leave the expression unfolded.
        private bool TryEvalInsideBits(InsideExpressionSyntax inside, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result)
        {
            result = default;
            bool hit = false;
            foreach (var item in inside.Ranges.ValueRanges.Nodes)
            {
                if (item is ValueRangeExpressionSyntax range)
                {
                    bool above = IsUnboundedExpr(range.Left, scope), below = IsUnboundedExpr(range.Right, scope);
                    if (range.Op.Kind != TokenKind.Colon) return false;
                    if (!above)
                    {
                        if (!TryEvalOperandPair(inside.Expr, range.Left, scope, frame, depth, out var value, out var low)) return false;
                        above = ConstBits.Cmp(in value, in low) >= 0;
                    }
                    if (!below)
                    {
                        if (!TryEvalOperandPair(inside.Expr, range.Right, scope, frame, depth, out var value, out var high)) return false;
                        below = ConstBits.Cmp(in value, in high) <= 0;
                    }
                    hit |= above && below;
                }
                else if (StripConstWrappers(item) is IdentifierNameSyntax { Identifier.ValueText: var name } &&
                    (frame?.Arrays.GetValueOrDefault(name) ?? (frame?.Vars.ContainsKey(name) == true ? null : scope.LookupConstArray(name))) is { } array)
                {
                    if (!TryEvalConstBits(inside.Expr, scope, frame, depth + 1, out var value)) return false;
                    foreach (var element in array.Elems) hit |= ConstBits.Cmp(in value, in element) == 0;
                }
                else
                {
                    if (!TryEvalOperandPair(inside.Expr, item, scope, frame, depth, out var value, out var match)) return false;
                    hit |= ConstBits.Cmp(in value, in match) == 0;
                }
            }
            result = ConstBits.FromU64(hit ? 1UL : 0UL, 1);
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

        // IEEE 1800-2023 20.9. Control bits other than 0 and 1 count nothing in a
        // two-state value.
        private bool TryEvalCountBits(InvocationExpressionSyntax call, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result)
        {
            result = default;
            if (call.Arguments is null) return false;
            ConstBits? operand = null;
            bool zeros = false, ones = false, control = false;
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
                    if (bit.GetBit(0)) ones = true;
                    else zeros = true;
                }
                else if (StripConstWrappers(expr) is not (IntegerVectorExpressionSyntax or LiteralExpressionSyntax
                    { Kind: SyntaxKind.UnbasedUnsizedLiteralExpression })) return false;
            }
            if (operand is not ConstBits bits || !control) return false;
            result = ConstBits.FromI64((ones ? bits.PopCount() : 0) + (zeros ? bits.Width - bits.PopCount() : 0));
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
            var bits = ConstBits.Concat(CollectionsMarshal.AsSpan(parts));
            if (stream.OperatorToken.Kind == TokenKind.LeftShift)
            {
                long slice = 1;
                if (stream.SliceSize is { } size)
                {
                    if (TryEvalConstBits(size, scope, frame, depth + 1, out var count)) slice = count.ToI64();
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
