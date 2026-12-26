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
        // selects, concatenations, patterns, members, conversions and functions. An operator whose
        // result depends on such a digit makes the expression unknown to the caller, because its
        // result isn't a copy of one digit.
        private enum UnknownFill { None, Zeros, Ones, OnlyX }
        private UnknownFill unknownFill;
        private ulong unknownTrace;

        private (string Bin, bool HasXZ, bool IsSigned)? EvalUnknownBits(Func<ConstBits?> evaluate)
        {
            var (fill, trace) = (unknownFill, unknownTrace);
            var values = new ConstBits[3];
            ulong first = 0;
            try
            {
                for (int i = 0; i < values.Length; i++)
                {
                    (unknownFill, unknownTrace) = (UnknownFill.Zeros + i, 0);
                    if (evaluate() is not { Width: > 0 and <= 65536 } value) return null;
                    if (i == 0) first = unknownTrace;
                    else if (unknownTrace != first || value.Width != values[0].Width) return null;
                    values[i] = value;
                }
            }
            finally
            {
                (unknownFill, unknownTrace) = (fill, trace);
            }
            bool any = false;
            var digits = new char[values[0].Width];
            for (int i = 0; i < digits.Length; i++)
            {
                uint bit = (uint)(digits.Length - 1 - i);
                bool zero = values[0].GetBit(bit), one = values[1].GetBit(bit);
                any |= zero != one;
                digits[i] = zero == one ? zero ? '1' : '0' : values[2].GetBit(bit) ? 'x' : 'z';
            }
            return (new string(digits), any, values[0].IsSigned);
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

        // A cast to a two-state type turns X and Z digits of the operand into 0.
        private bool DropUnknown(ExpressionSyntax operand, ScopeContext scope, ConstEvalFrame? frame, int depth, uint width, ref ConstBits value)
        {
            if (unknownFill == UnknownFill.None) return true;
            if (EvalUnknownBits(() => TryEvalConstBits(operand, scope, frame, depth + 1, out var bits, width) ? bits : null) is not { } part) return false;
            if (part.HasXZ)
            {
                var fill = unknownFill;
                unknownFill = UnknownFill.Zeros;
                value = FillUnknown(part.Bin, part.IsSigned);
                unknownFill = fill;
            }
            return true;
        }

        private bool TryUnknownLiteral(ExpressionSyntax literal, ScopeContext scope, uint contextWidth, out ConstBits result)
        {
            result = default;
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
            if (unknownFill == UnknownFill.None || UnknownParameterDigits(declaration) is not { } digits) return false;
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
            result = unknownFill == UnknownFill.None ? default : FillUnknown(digits, false);
            return unknownFill != UnknownFill.None;
        }

        private UhdmNode? PackageDeclaration(string package, string name) =>
            pkgDecls.TryGetValue(package, out var declarations) ? declarations.GetValueOrDefault(name) : null;

        // Records what an operator, a condition or an index made of its operands.
        private void TraceUnknown(in ConstBits value)
        {
            if (unknownFill == UnknownFill.None) return;
            ulong hash = unknownTrace;
            for (uint bit = 0; bit < value.Width; bit++) hash = (hash ^ (value.GetBit(bit) ? 1UL : 2UL)) * 1099511628211UL;
            unknownTrace = hash;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Traced(ExpressionSyntax expr, bool known, in ConstBits result)
        {
            if (unknownFill != UnknownFill.None && known && IsOperator(expr)) TraceUnknown(in result);
            return known;
        }

        private static bool IsOperator(ExpressionSyntax expr) => expr switch
        {
            BinaryExpressionSyntax or InsideExpressionSyntax => true,
            PrefixUnaryExpressionSyntax => expr.Kind != SyntaxKind.UnaryPlusExpression,
            InvocationExpressionSyntax call => call.Left is SystemNameSyntax,
            _ => false,
        };

        private enum WildcardRule { None, OnlyZ, All }

        // Compares a known value with an item that has X or Z digits. False means that the
        // item isn't constant.
        private bool TryMatchUnknown(in ConstBits value, ExpressionSyntax item, ScopeContext scope, ConstEvalFrame? frame, int depth,
            WildcardRule rule, out bool match)
        {
            match = false;
            if (EvalUnknownBits(() => EvalConstBits(item, scope, frame, depth + 1)) is not { } pattern || value.IsSigned && pattern.IsSigned) return false;
            TraceUnknown(in value);
            var digits = pattern.Bin.AsSpan();
            match = true;
            for (uint bit = 0; bit < Math.Max(value.Width, (uint)digits.Length) && match; bit++)
            {
                char digit = bit < digits.Length ? digits[digits.Length - 1 - (int)bit] : '0';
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
