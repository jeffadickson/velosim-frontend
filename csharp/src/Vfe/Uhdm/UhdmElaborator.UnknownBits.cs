using System.Runtime.CompilerServices;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Constants with X and Z digits. ConstBits holds two values per bit, so such an
        // expression is evaluated three times, with other values for those digits. A bit of the
        // result that follows them is unknown. That covers everything that only moves bits:
        // selects, concatenations, patterns, members, conversions and functions.
        // An operator passes its operands and its result to Settle. When all three evaluations
        // are done, the first operator with an unknown operand gets its result from the rules for
        // X and Z, and the evaluation starts again with that result in its place. This ends when
        // every operator has its result. What reads a value in any other way uses TraceUnknown,
        // which gives up if the three evaluations differ there.
        private enum UnknownFill { None, Zeros, Ones, OnlyX }
        private UnknownFill unknownFill;
        private ulong unknownTrace;
        // Set when an expression has no two-state value because of an X or Z digit or a division by zero.
        private bool unknownSeen;

        private enum UnknownRule
        {
            Arithmetic, Divide, Power, Shift, And, Or, Xor, Not, Equal, Same, Wildcard, MatchZ, MatchAny, Order,
            ReduceAnd, ReduceOr, ReduceXor, IsTrue, IsUnknown, Merge, Known, OnlyX, OnlyZ
        }

        private readonly record struct UnknownStep(UnknownRule Rule, ConstBits Left, ConstBits Right, ConstBits Result);

        private sealed class UnknownRun
        {
            // The results by the order of the operators. Null: the operands are known, or the result only moves them.
            public readonly List<string?> Settled = [];
            public readonly List<UnknownStep> Steps = [];
            public int Next;
        }
        private UnknownRun? unknownRun;
        private const int MaxUnknownRounds = 4096;
        private const long MaxUnknownSteps = 4_000_000;

        private (string Bin, bool HasXZ, bool IsSigned)? EvalUnknownBits(Func<ConstBits?> evaluate)
        {
            var (fill, trace, outer, seen) = (unknownFill, unknownTrace, unknownRun, unknownSeen);
            var run = unknownRun = new UnknownRun();
            var values = new ConstBits?[3];
            var steps = new UnknownStep[3][];
            var traces = new ulong[3];
            long work = 0;
            try
            {
                for (int round = 0; round < MaxUnknownRounds && work < MaxUnknownSteps; round++)
                {
                    for (int i = 0; i < values.Length; i++)
                    {
                        (unknownFill, unknownTrace) = (UnknownFill.Zeros + i, 0);
                        run.Next = 0;
                        run.Steps.Clear();
                        values[i] = evaluate() is { Width: > 0 and <= 65536 } value ? value : null;
                        (steps[i], traces[i]) = ([.. run.Steps], unknownTrace);
                        work += run.Next;
                    }
                    if (SettleNext(run, steps) is not { } changed) return null;
                    if (changed) continue;
                    if (values[0] is not { } zeros || values[1] is not { } ones || values[2] is not { } onlyX ||
                        steps[0].Length != steps[1].Length || steps[0].Length != steps[2].Length ||
                        traces[0] != traces[1] || traces[0] != traces[2]) return null;
                    return Digits(in zeros, in ones, in onlyX) is { } digits ? (digits, digits.AsSpan().IndexOfAny('x', 'z') >= 0, zeros.IsSigned) : null;
                }
                return null;
            }
            finally
            {
                (unknownFill, unknownTrace, unknownRun, unknownSeen) = (fill, trace, outer, seen);
            }
        }

        // Works out the first result that isn't what the three evaluations made of it. Null: they took different ways.
        private static bool? SettleNext(UnknownRun run, UnknownStep[][] steps)
        {
            int shared = Math.Min(steps[0].Length, Math.Min(steps[1].Length, steps[2].Length));
            for (int i = 0; i < shared; i++)
            {
                ref readonly var zeros = ref steps[0][i];
                ref readonly var ones = ref steps[1][i];
                ref readonly var onlyX = ref steps[2][i];
                if (zeros.Rule != ones.Rule || zeros.Rule != onlyX.Rule ||
                    Digits(zeros.Left, ones.Left, onlyX.Left) is not { } left ||
                    Digits(zeros.Right, ones.Right, onlyX.Right) is not { } right) return null;
                string? result = ByRule(in zeros, left, right);
                run.Settled.Add(result);
                if (result is not null && result != Digits(zeros.Result, ones.Result, onlyX.Result)) return true;
            }
            return false;
        }

        // Null if the three values can't come from one value with unknown digits.
        private static string? Digits(in ConstBits zeros, in ConstBits ones, in ConstBits onlyX)
        {
            if (zeros.Width != ones.Width || zeros.Width != onlyX.Width) return null;
            var digits = new char[zeros.Width];
            for (int i = 0; i < digits.Length; i++)
            {
                uint bit = (uint)(digits.Length - 1 - i);
                bool low = zeros.GetBit(bit), high = ones.GetBit(bit), x = onlyX.GetBit(bit);
                if (low == high ? x != low : low) return null;
                digits[i] = low ? '1' : !high ? '0' : x ? 'x' : 'z';
            }
            return new string(digits);
        }

        // What IEEE 1800-2023 11.4 makes of operands with X and Z. Null if all operands are known.
        private static string? ByRule(in UnknownStep step, string left, string right)
        {
            bool leftKnown = left.AsSpan().IndexOfAny('x', 'z') < 0, rightKnown = right.AsSpan().IndexOfAny('x', 'z') < 0;
            int width = (int)step.Result.Width;
            string AllX() => new('x', width);
            static string Bit(bool? value) => value switch { true => "1", false => "0", _ => "x" };
            string Each(Func<char, char, char> rule) =>
                string.Create(width, (left, right, rule), static (to, from) => { for (int i = 0; i < to.Length; i++) to[i] = from.rule(from.left[i], from.right[i]); });
            // Whether both have the same digits, leaving some out. A known difference decides.
            bool? Matches(Func<char, char, bool> skips, bool exact)
            {
                bool unknown = false;
                for (int i = 0; i < left.Length; i++)
                {
                    char l = left[i], r = right[i];
                    if (l == r && (exact || l is '0' or '1') || skips(l, r)) continue;
                    if (exact || l is '0' or '1' && r is '0' or '1') return false;
                    unknown = true;
                }
                return unknown ? null : true;
            }
            switch (step.Rule)
            {
                case UnknownRule.Divide when !right.Contains('1'): return AllX();
                case UnknownRule.Power when !left.Contains('1') && step.Right.SignBit: return AllX();
                case UnknownRule.Merge when left != right: return Each((l, r) => l == r ? l : 'x');
            }
            if (leftKnown && rightKnown) return null;
            switch (step.Rule)
            {
                case UnknownRule.Shift: return rightKnown ? null : AllX();
                case UnknownRule.And: return Each((l, r) => l == '0' || r == '0' ? '0' : l == '1' && r == '1' ? '1' : 'x');
                case UnknownRule.Or: return Each((l, r) => l == '1' || r == '1' ? '1' : l == '0' && r == '0' ? '0' : 'x');
                case UnknownRule.Xor: return Each((l, r) => l is 'x' or 'z' || r is 'x' or 'z' ? 'x' : l == r ? '0' : '1');
                case UnknownRule.Not: return Each((l, _) => l == '0' ? '1' : l == '1' ? '0' : 'x');
                case UnknownRule.Known: return Each((l, _) => l == '1' ? '1' : '0');
                case UnknownRule.OnlyX: return Each((l, _) => l == 'x' ? '1' : '0');
                case UnknownRule.OnlyZ: return Each((l, _) => l == 'z' ? '1' : '0');
                case UnknownRule.Merge: return null;
                case UnknownRule.Equal: return Bit(Matches((_, _) => false, false));
                case UnknownRule.Same: return Bit(Matches((_, _) => false, true));
                case UnknownRule.Wildcard: return Bit(Matches((_, r) => r is 'x' or 'z', false));
                case UnknownRule.MatchZ: return Bit(Matches((l, r) => l == 'z' || r == 'z', true));
                case UnknownRule.MatchAny: return Bit(Matches((l, r) => l is 'x' or 'z' || r is 'x' or 'z', true));
                case UnknownRule.ReduceAnd: return Bit(left.Contains('0') ? false : null);
                case UnknownRule.ReduceOr: return Bit(left.Contains('1') ? true : null);
                case UnknownRule.IsTrue: return Bit(left.Contains('1'));
                case UnknownRule.IsUnknown: return "1";
                default: return AllX();   // Arithmetic, Divide, Power, Order, ReduceXor
            }
        }

        // The result of an operator. It is the given one unless an operand has X or Z digits.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ConstBits Settle(UnknownRule rule, in ConstBits left, in ConstBits right, in ConstBits result) =>
            unknownFill == UnknownFill.None ? result : SettleUnknown(rule, in left, in right, in result);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private ConstBits SettleUnknown(UnknownRule rule, in ConstBits left, in ConstBits right, in ConstBits result)
        {
            var run = unknownRun!;
            int place = run.Next++;
            if (place < run.Settled.Count) return run.Settled[place] is { } digits ? FillUnknown(digits, result.IsSigned) : result;
            run.Steps.Add(new(rule, left, right, result));
            return result;
        }

        private static ConstBits OneBit(bool value) => ConstBits.FromU64(value ? 1UL : 0UL, 1);

        private ConstBits Invert(in ConstBits value) => Settle(UnknownRule.Not, in value, in value, value.BitNot());

        // Whether a bit is 1, as one bit that can be X.
        private ConstBits Truth(in ConstBits value) => Settle(UnknownRule.ReduceOr, in value, in value, OneBit(value.IsNonZero));

        // Whether a condition holds. X and Z don't (IEEE 1800-2023 12.4).
        private bool IsTrue(in ConstBits value) => Settle(UnknownRule.IsTrue, in value, in value, OneBit(value.IsNonZero)).IsNonZero;

        private bool IsUnknown(in ConstBits value) =>
            unknownFill != UnknownFill.None && Settle(UnknownRule.IsUnknown, in value, in value, ConstBits.Zero(1)).IsNonZero;

        // X and Z digits become 0, as in a variable or a cast of a two-state type.
        private ConstBits DropUnknown(in ConstBits value) => Settle(UnknownRule.Known, in value, in value, in value);

        private ConstBits Both(in ConstBits left, in ConstBits right) => Settle(UnknownRule.And, in left, in right, ConstBits.BitAnd(in left, in right));

        private ConstBits Either(in ConstBits left, in ConstBits right) => Settle(UnknownRule.Or, in left, in right, ConstBits.BitOr(in left, in right));

        private ConstBits Matched(UnknownRule rule, in ConstBits left, in ConstBits right) =>
            Settle(rule, in left, in right, OneBit(ConstBits.Cmp(in left, in right) == 0));

        // The result of a compare of numbers, for a test of the sign of the comparison.
        private ConstBits Ordered(in ConstBits left, in ConstBits right, bool holds) => Settle(UnknownRule.Order, in left, in right, OneBit(holds));

        // An element or a part that isn't there reads as X, or as 0 if the type of the variable has no X (11.5.1).
        private bool TryMissing(uint width, bool signed, string name, ScopeContext scope, ConstEvalFrame? frame, out ConstBits value)
        {
            bool twoState = name.Length > 0 && IsTwoStateLocal(frame, name, scope);
            value = ConstBits.Zero(width, signed);
            if (twoState) return true;
            if (unknownFill == UnknownFill.None || width > 65536) { unknownSeen = true; return false; }
            value = FillUnknown(new string('x', (int)width), signed);
            return true;
        }

        // The bits from low to high, of which some can be outside of the value.
        private bool TryPart(ref ConstBits value, long low, long high, string name, ScopeContext scope, ConstEvalFrame? frame)
        {
            if (low >= 0 && high < value.Width) { value = value.Slice((uint)high, (uint)low); return true; }
            if (high - low >= 65536 || !TryMissing((uint)(high - low + 1), false, name, scope, frame, out var part)) return false;
            for (long bit = Math.Max(low, 0); bit <= high && bit < value.Width; bit++) part.SetBit((uint)(bit - low), value.GetBit((uint)bit));
            value = part;
            return true;
        }

        // The value of a function's own variable, which has no X or Z if its type hasn't.
        private ConstBits ReadLocal(ConstEvalFrame frame, string name, ScopeContext scope, in ConstBits value) =>
            unknownFill != UnknownFill.None && IsTwoStateLocal(frame, name, scope) ? DropUnknown(in value) : value;

        // What a function's variable holds before the first store: X, or 0 if its type has no X.
        // Without a fill there is no X, so the variable counts as unset until each bit is stored.
        private ConstBits StartValue(ConstEvalFrame frame, string name, ScopeContext scope, uint width, bool signed)
        {
            frame.Unset?.Remove(name);
            if (width == 0 || IsTwoStateLocal(frame, name, scope)) return ConstBits.Zero(width, signed);
            if (unknownFill != UnknownFill.None) return FillUnknown(new string('x', (int)width), signed);
            (frame.Unset ??= new(StringComparer.Ordinal))[name] = ConstBits.Ones(width);
            return ConstBits.Zero(width, signed);
        }

        // Whether each bit of a variable has been stored. If not, only an evaluation with X gives its value.
        private bool IsSet(ConstEvalFrame frame, string name)
        {
            if (frame.Unset is not { Count: > 0 } unset || !unset.ContainsKey(name)) return true;
            unknownSeen = true;
            return false;
        }

        private bool IsSet(LocalConstArray array, int index)
        {
            if (array.Unset is not { } unset || !unset[index].IsNonZero) return true;
            unknownSeen = true;
            return false;
        }

        private bool IsSet(LocalConstArray array)
        {
            if (array.Unset is null) return true;
            for (int i = 0; i < array.Unset.Length; i++)
                if (!IsSet(array, i)) return false;
            array.Unset = null;
            return true;
        }

        private static void MarkSet(ConstEvalFrame frame, string name, uint low, uint high)
        {
            if (frame.Unset is not { Count: > 0 } unset || !unset.TryGetValue(name, out var bits)) return;
            bits.SetSlice(high, low, ConstBits.Zero(high - low + 1));
            if (bits.IsNonZero) unset[name] = bits;
            else unset.Remove(name);
        }

        private static bool IsTwoStateTypespec(UhdmNode? type)
        {
            type = UnwrapRefTypespec(type);
            if (type?.ObjectType == UhdmObjectType.EnumTypespec) return IsTwoStateTypespec(type.GetFieldRef("Base_typespec")) || type.GetFieldRef("Base_typespec") is null;
            return type?.ObjectType is UhdmObjectType.BitTypespec or UhdmObjectType.IntTypespec or UhdmObjectType.ByteTypespec or
                UhdmObjectType.ShortIntTypespec or UhdmObjectType.LongIntTypespec;
        }

        private bool IsTwoStateLocal(ConstEvalFrame? frame, string name, ScopeContext scope)
        {
            if (frame?.DeclaredTypes is not { } declared || !declared.TryGetValue(name, out var type)) return scope.LookupDeclType(name)?.IsTwoState == true;
            if (!(frame.TwoState ??= []).TryGetValue(type, out bool twoState))
                frame.TwoState[type] = twoState = type switch
                {
                    IntegerTypeSyntax => type.Kind is SyntaxKind.BitType or SyntaxKind.ByteType or SyntaxKind.ShortIntType or SyntaxKind.IntType or SyntaxKind.LongIntType,
                    ImplicitTypeSyntax => false,
                    NamedTypeSyntax named when NamedType(named, scope) is { } known => known.IsTwoState,
                    _ => ResolveDataType(type, scope, null, scope.ParameterSource ?? new SourceManager()).IsTwoState
                };
            return twoState;
        }

        private ConstBits FillUnknown(ReadOnlySpan<char> digits, bool signed)
        {
            var bits = ConstBits.Zero((uint)digits.Length, signed);
            for (int i = 0; i < digits.Length; i++)
                if (digits[i] == '1' || digits[i] is 'x' or 'z' && (unknownFill == UnknownFill.Ones || unknownFill == UnknownFill.OnlyX && digits[i] == 'x'))
                    bits.SetBit((uint)(digits.Length - 1 - i), true);
            bits.MaskTop();
            return bits;
        }

        private static ConstBits FromDigits(string digits, bool signed)
        {
            var bits = ConstBits.Zero((uint)digits.Length, signed);
            for (int i = 0; i < digits.Length; i++)
                if (digits[i] == '1') bits.SetBit((uint)(digits.Length - 1 - i), true);
            return bits;
        }

        private bool TryUnknownLiteral(ExpressionSyntax literal, ScopeContext scope, uint contextWidth, out ConstBits result)
        {
            result = default;
            if (unknownFill == UnknownFill.None) unknownSeen = true;
            if (unknownFill == UnknownFill.None ||
                TryEvalFourStatePart(literal, scope, contextWidth > 0 ? (int)Math.Min(contextWidth, 65536) : null) is not { } part) return false;
            result = FillUnknown(part.Bin, part.IsSigned);
            return true;
        }

        private static string? UnknownParameterDigits(UhdmNode? declaration) =>
            declaration is { ObjectType: UhdmObjectType.Parameter } && declaration.GetFieldRef("Expr") is { ObjectType: UhdmObjectType.Constant } value &&
            value.GetFieldString("VpiValue") is { } text && text.StartsWith("BIN:", StringComparison.Ordinal) &&
            text.AsSpan(4).IndexOfAny('x', 'z') >= 0 && text.Length - 4 == value.GetFieldInt("VpiSize") ? text[4..] : null;

        private bool TryUnknownParameter(UhdmNode? declaration, out ConstBits result)
        {
            result = default;
            if (UnknownParameterDigits(declaration) is not { } digits) return false;
            if (unknownFill == UnknownFill.None) { unknownSeen = true; return false; }
            result = FillUnknown(digits, declaration!.GetFieldBool("VpiSigned"));
            return true;
        }

        // Set once a label of an enumeration has X or Z digits, as in {A = 8'h1?}.
        private bool unknownLabels;

        private static string? UnknownLabelDigits(EnumConstInfo? label) =>
            label?.Node.GetFieldString("VpiValue") is { } text && text.StartsWith("BIN:", StringComparison.Ordinal) &&
            text.AsSpan(4).IndexOfAny('x', 'z') >= 0 ? text[4..] : null;

        private EnumConstInfo? PackageLabel(string package, string name) =>
            pkgEnums.TryGetValue(package, out var labels) && labels.TryGetValue(name, out var label) ? label : null;

        private bool TryFillUnknown(string digits, out ConstBits result)
        {
            unknownSeen |= unknownFill == UnknownFill.None;
            result = unknownFill == UnknownFill.None ? default : FillUnknown(digits, false);
            return unknownFill != UnknownFill.None;
        }

        private UhdmNode? PackageDeclaration(string package, string name) =>
            pkgDecls.TryGetValue(package, out var declarations) ? declarations.GetValueOrDefault(name) : null;

        // Records a value that is used in a way that has no rule for X and Z here.
        private void TraceUnknown(in ConstBits value)
        {
            if (unknownFill == UnknownFill.None) return;
            ulong hash = unknownTrace;
            for (uint bit = 0; bit < value.Width; bit++) hash = (hash ^ (value.GetBit(bit) ? 1UL : 2UL)) * 1099511628211UL;
            unknownTrace = hash;
        }

        private enum WildcardRule { None, OnlyZ, All }

        // Whether the value depends on the width that a comparison or an assignment needs (11.6.1).
        private static bool TakesContext(ExpressionSyntax? expr) => StripConstWrappers(expr) switch
        {
            ConditionalExpressionSyntax => true,
            PrefixUnaryExpressionSyntax unary => unary.Kind is SyntaxKind.UnaryPlusExpression or SyntaxKind.UnaryMinusExpression or SyntaxKind.UnaryBitwiseNotExpression,
            BinaryExpressionSyntax binary => binary.Kind is SyntaxKind.AddExpression or SyntaxKind.SubtractExpression or SyntaxKind.MultiplyExpression or
                SyntaxKind.DivideExpression or SyntaxKind.ModExpression or SyntaxKind.PowerExpression or SyntaxKind.BinaryAndExpression or
                SyntaxKind.BinaryOrExpression or SyntaxKind.BinaryXorExpression or SyntaxKind.BinaryXnorExpression or
                SyntaxKind.LogicalShiftLeftExpression or SyntaxKind.LogicalShiftRightExpression or
                SyntaxKind.ArithmeticShiftLeftExpression or SyntaxKind.ArithmeticShiftRightExpression,
            var other => IsUnbasedFill(other),
        };

        // Compares a known value with an item that has X or Z digits, outside of EvalUnknownBits.
        // False means that the item isn't constant, or that one side depends on the width of the comparison.
        private bool TryMatchUnknown(in ConstBits value, ExpressionSyntax item, ScopeContext scope, ConstEvalFrame? frame, int depth,
            WildcardRule rule, out bool match, ExpressionSyntax? compared = null)
        {
            match = false;
            if (TakesContext(item) || EvalUnknownBits(() => EvalConstBits(item, scope, frame, depth + 1)) is not { } pattern ||
                value.IsSigned && pattern.IsSigned || pattern.Bin.Length > value.Width && TakesContext(compared))
            {
                unknownSeen = true;   // EvalUnknownBits extends the operands
                return false;
            }

            var digits = pattern.Bin.AsSpan();
            // IEEE 1800-2023 5.7.1: only a literal without a size fills all of the expression with its first digit.
            char above = StripConstWrappers(item) is IntegerVectorExpressionSyntax { Size.IsEmpty: true } && digits is ['x' or 'z', ..] ? digits[0] : '0';
            match = true;
            for (uint bit = 0; bit < Math.Max(value.Width, (uint)digits.Length) && match; bit++)
            {
                char digit = bit < digits.Length ? digits[digits.Length - 1 - (int)bit] : above;
                match = digit == 'z' && rule != WildcardRule.None || digit == 'x' && rule == WildcardRule.All ||
                    digit == (bit < value.Width && value.GetBit(bit) ? '1' : '0');
            }
            return true;
        }

        private UhdmNode MakeUnknownConst(string digits, bool signed, ExpressionSyntax expr, UhdmNode parent, SourceManager sm)
        {
            var value = db.Create(UhdmObjectType.Constant);
            value.Parent = parent;
            SetLoc(value, expr, sm);
            value.SetInt("VpiSize", digits.Length);
            value.SetInt("VpiConstType", UhdmVpi.VpiBinaryConst);
            value.SetString("VpiValue", "BIN:" + digits);
            value.SetString("VpiDecompile", FormattableString.Invariant($"{digits.Length}'b{digits}"));
            if (signed) value.SetRef("Typespec", WrapRefTypespec(GetSignedConstTs(), value));
            return value;
        }

        private static bool HasFill(ExpressionSyntax? expr) => StripConstWrappers(expr) switch
        {
            ConditionalExpressionSyntax choice => HasFill(choice.Left) || HasFill(choice.Right),
            var arm => IsUnbasedFill(arm),
        };

        // A part of a parameter with X or Z digits, as a constant of its own.
        private UhdmNode? UnknownPart(ExpressionSyntax expr, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (letArgFrames.Count > 0) return null;
            ExpressionSyntax root = expr;
            while (true)
            {
                if (root is ElementSelectExpressionSyntax element) root = element.Left;
                else if (root is MemberAccessExpressionSyntax member) root = member.Left;
                else if (root is ParenthesizedExpressionSyntax inner) root = inner.Expression;
                else break;
            }
            var declaration = root switch
            {
                IdentifierNameSyntax name when !ReferenceEquals(root, expr) => scope.LookupDecl(name.Identifier.ValueText),
                IdentifierSelectNameSyntax name => scope.LookupDecl(name.Identifier.ValueText),
                ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax package, Right: IdentifierSelectNameSyntax name } =>
                    PackageDeclaration(package.Identifier.ValueText, name.Identifier.ValueText),
                ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax package, Right: IdentifierNameSyntax name }
                    when !ReferenceEquals(root, expr) => PackageDeclaration(package.Identifier.ValueText, name.Identifier.ValueText),
                _ => null,
            };
            // A choice between constants, as in WIDE ? 8'h1? : 8'h2?. An arm like 'x fills the width of its context, which
            // isn't known here. An item of a case statement is as wide as its largest arm.
            bool choice = expr is ConditionalExpressionSyntax && (parent.ObjectType == UhdmObjectType.CaseItem || !HasFill(expr));
            return (choice || UnknownParameterDigits(declaration) is not null) &&
                EvalUnknownBits(() => EvalConstBits(expr, scope, null)) is { HasXZ: true } part
                    ? MakeUnknownConst(part.Bin, part.IsSigned, expr, parent, sm) : null;
        }
    }
}
