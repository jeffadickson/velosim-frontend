using System.Globalization;
using Vfe.Parsing;
using System.Text;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        /// <summary>
        /// The value of a class parameter that isn't a small number, a text or a type: an array, a real, a record, a vector of any width.
        /// It becomes a <c>localparam</c> of the class whose value has no names of the caller. Null when it isn't constant.
        /// The names that stand for its parts are put into <paramref name="local"/>, which also knows the value under the parameter's name,
        /// because the defaults of later parameters can use it.
        /// </summary>
        private (ParameterDeclarationSyntax Declared, string Key)? GeneralArgument(ClassFormal port, ExpressionSyntax actual, ScopeContext site, SourceManager source,
            TypeTemplate template, ScopeContext local)
        {
            var type = BasicType(port.DataType!, local);
            var decl = port.Value!;
            string name = port.Name;
            var owner = template.Parent.ScopeNode ?? rootScope.ScopeNode!;
            var keyword = new Token(TokenKind.LocalParamKeyword, "localparam", decl.Name.Location, Trivia.EmptyArray, false, null);
            DeclaratorSyntax With(ExpressionSyntax value) => new(decl.Name, decl.Dimensions, new EqualsValueClauseSyntax(MakeToken(TokenKind.Equals, "=", decl.Name.Location), value));
            (ParameterDeclarationSyntax, string) Done(ExpressionSyntax value, string key) =>
                (new ParameterDeclarationSyntax(keyword, type, new SeparatedSyntaxList<DeclaratorSyntax>([With(value)])), key);

            var stored = StoredType(type, With(actual), local, owner, template.Sm);
            bool array = decl.Dimensions.Count > 0 || type is NamedTypeSyntax named && NamedType(named, local) is { } alias && (alias.AliasRange is not null || alias.AliasDims is not null);
            if (stored is not null || array)
            {
                var closed = ClosedValue(actual, site, local, name);
                if (closed is null && stored is null)
                {
                    // An array of numbers, or what a function returns.
                    var numbers = PatternSource(actual, site, out var slice);
                    if (numbers is null || slice is not null) numbers = EvalConstArrayParam(new ParameterDeclarationSyntax(keyword, type, default), With(actual), site, source);
                    if (numbers is not null) closed = NumbersPattern(numbers, local, name, decl.Name.Location);
                }
                if (closed is null or not (AssignmentPatternExpressionSyntax or ConcatenationExpressionSyntax or EmptyQueueExpressionSyntax)) return null;
                if (stored is { } kept)
                {
                    RememberConstant(kept, With(closed), local);
                    var text = new StringBuilder();
                    WriteKey(closed, local, text);
                    return Done(closed, text.ToString());
                }
                var declared = new ParameterDeclarationSyntax(keyword, type, new SeparatedSyntaxList<DeclaratorSyntax>([With(closed)]));
                if (EvalConstArrayParam(declared, With(closed), local, template.Sm) is not { } elements) return null;
                local.ConstArrays[name] = elements;
                return (declared, "'{" + string.Join(",", elements.Elems.Select(e => e.ToHexString())) + "}");
            }

            if (IsUnboundedExpr(actual, site)) { local.UnboundedParams.Add(name); return Done(actual, "$"); }
            var explicitType = ResolveExplicitParamType(type, local);
            bool isReal = type.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType;
            if (isReal || EvalConstReal(actual, site) is not null)
            {
                if ((EvalConstReal(actual, site) ?? (EvalConstBits(actual, site, null) is { } whole ? whole.IsSigned ? whole.ToI64() : (double)(ulong)whole.ToI64() : null)) is not { } number) return null;
                if (isReal || explicitType is null)
                {
                    if (type.Kind == SyntaxKind.ShortRealType) number = (float)number;
                    local.RealParams[name] = number;
                    string written = number.ToString("R", CultureInfo.InvariantCulture);
                    return Done(new LiteralExpressionSyntax(SyntaxKind.RealLiteralExpression,
                        new Token(TokenKind.RealLiteral, written, decl.Name.Location, Trivia.EmptyArray, false, new RealTokenValue(number))), written + "r");
                }
                if (!double.IsFinite(number)) return null;
                return Bits(ConstBits.FromI64((long)Math.Round(number, MidpointRounding.AwayFromZero), 64, true));
            }
            if (EvalConstString(actual, site) is { } characters && explicitType is null)
            {
                local.StringParams[name] = characters;
                return Done(Placeholder(name, local, decl.Name.Location, part => local.StringParams[part] = characters), "\"" + characters + "\"");
            }
            if (EvalConstStructParam(type, actual, site) is { } record) return Bits(record.Full);
            var at = ResolveExplicitParamType(type, local);
            return EvalParamBits(actual, site, at, type) is { } bits ? Bits(bits) : null;

            (ParameterDeclarationSyntax, string) Bits(ConstBits value)
            {
                (uint? Width, bool IsSigned)? size = explicitType is { } known ? (known.Width, known.IsSigned) : null;
                value = CoerceParamBits(actual, value, size);
                local.Params[name] = value.ToI64();
                local.WideParams[name] = value;
                return Done(Placeholder(name, local, decl.Name.Location, part => { local.Params[part] = value.ToI64(); local.WideParams[part] = value; }),
                    FormattableString.Invariant($"{value.Width}'{(value.IsSigned ? "s" : "")}h{value.ToHexString()}"));
            }
        }

        private IdentifierNameSyntax Placeholder(string prefix, ScopeContext target, SourceLocation location, Action<string> bind)
        {
            string part = $"{prefix}#{target.StoredConstants.Count}#{closedLeaves++}";
            bind(part);
            return new IdentifierNameSyntax(MakeToken(TokenKind.Identifier, part, location));
        }

        /// <summary>The elements of a constant array as a pattern. Null for unpacked records, whose bits are no value of theirs.</summary>
        private ExpressionSyntax? NumbersPattern(LocalConstArray numbers, ScopeContext target, string prefix, SourceLocation location)
        {
            if (!numbers.Unpacked || numbers.ElemStructTs is { } record && !record.GetFieldBool("VpiPacked")) return null;
            int next = 0;
            return Row(0);

            ExpressionSyntax Row(int axis)
            {
                if (axis == numbers.Dims.Length)
                {
                    var bits = numbers.Elems[next++];
                    return Placeholder(prefix, target, location, part => { target.Params[part] = bits.ToI64(); target.WideParams[part] = bits; });
                }
                var items = new SyntaxElement<ExpressionSyntax>[numbers.Dims[axis].Length];
                for (int i = 0; i < items.Length; i++) items[i] = Row(axis + 1);
                return new AssignmentPatternExpressionSyntax(null, new SimpleAssignmentPatternSyntax(MakeToken(TokenKind.ApostropheOpenBrace, "'{", location),
                    new SeparatedSyntaxList<ExpressionSyntax>(items), MakeToken(TokenKind.CloseBrace, "}", location)));
            }
        }

        /// <summary>The same text for the same value, so that equal arguments name the same class (8.25).</summary>
        private void WriteKey(ExpressionSyntax value, ScopeContext scope, StringBuilder text)
        {
            switch (value)
            {
                case AssignmentPatternExpressionSyntax { Pattern: SimpleAssignmentPatternSyntax list }:
                    Items(list.Items);
                    break;
                case AssignmentPatternExpressionSyntax { Pattern: ReplicatedAssignmentPatternSyntax repeat }:
                    WriteKey(repeat.CountExpr, scope, text);
                    Items(repeat.Items);
                    break;
                case AssignmentPatternExpressionSyntax { Pattern: StructuredAssignmentPatternSyntax keyed }:
                    text.Append("'{");
                    foreach (var item in keyed.Items.Nodes)
                    {
                        WriteKey(item.Key, scope, text);
                        text.Append(':');
                        WriteKey(item.Expr, scope, text);
                        text.Append(',');
                    }
                    text.Append('}');
                    break;
                case ConcatenationExpressionSyntax concat:
                    Items(concat.Expressions);
                    break;
                case IdentifierNameSyntax id when scope.StringParams.TryGetValue(id.Identifier.ValueText, out var characters):
                    text.Append('"').Append(characters).Append('"');
                    break;
                case IdentifierNameSyntax id when scope.WideParams.TryGetValue(id.Identifier.ValueText, out var bits):
                    text.Append(bits.Width <= 64 ? bits.ToI64().ToString(CultureInfo.InvariantCulture) : "'h" + bits.ToHexString());
                    break;
                case LiteralExpressionSyntax { Kind: SyntaxKind.RealLiteralExpression } real:
                    text.Append(real.Literal.RawText);
                    break;
                default:
                    text.Append(value.ToString());
                    break;
            }

            void Items(SeparatedSyntaxList<ExpressionSyntax> items)
            {
                text.Append("'{");
                foreach (var item in items.Nodes)
                {
                    WriteKey(item, scope, text);
                    text.Append(',');
                }
                text.Append('}');
            }
        }
    }
}
