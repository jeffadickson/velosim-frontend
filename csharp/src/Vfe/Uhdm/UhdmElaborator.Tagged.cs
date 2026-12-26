using System.Numerics;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // IEEE 1800-2023 7.3.2. UHDM consumers have no operation that reads or writes the
        // tag of a union, so tagged unions are lowered to types and assignments they have.
        // An unpacked union becomes a struct with its tag beside the members. Legal code
        // cannot observe that the members do not share storage. The layout of a packed one
        // is visible, so it stays a union with an extra member that spans the tag bits.
        private const string TagMember = "__vfe_tag", AllMember = "__vfe_all", HitFlag = "__vfe_hit";

        private sealed record TaggedLayout(Dictionary<string, int> Tags, HashSet<string> Voids, bool Packed, long Payload, int TagBits);
        private readonly record struct MemberType(TypeInfo Type, DeclaratorSyntax? Declarator, AssociativeAlias? Map = null);
        private readonly record struct PatternBinding(Token Name, ExpressionSyntax Value, MemberType Type);

        private readonly Dictionary<UhdmNode, TaggedLayout> taggedLayouts = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, MemberType> memberTypes = new(ReferenceEqualityComparer.Instance);

        private static Token MakeToken(TokenKind kind, string text, SourceLocation location) =>
            new(kind, text, location, Trivia.EmptyArray, false, kind == TokenKind.Identifier ? new TextTokenValue(text) : (TokenValue)default);

        private static ExpressionSyntax MakeInteger(long value, SourceLocation location)
        {
            if (value < 0 && value != long.MinValue)
                return new ParenthesizedExpressionSyntax(MakeToken(TokenKind.OpenParenthesis, "(", location),
                    new PrefixUnaryExpressionSyntax(SyntaxKind.UnaryMinusExpression, MakeToken(TokenKind.Minus, "-", location),
                        SyntaxList<AttributeInstanceSyntax>.Empty, MakeInteger(-value, location)), MakeToken(TokenKind.CloseParenthesis, ")", location));
            string text = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new LiteralExpressionSyntax(SyntaxKind.IntegerLiteralExpression,
                new Token(TokenKind.IntegerLiteral, text, location, Trivia.EmptyArray, false, IntTokenValue.FromDecimalSpan(text)));
        }

        private static ExpressionSyntax MakeBinary(SyntaxKind kind, ExpressionSyntax left, TokenKind op, string text, ExpressionSyntax right, SourceLocation location) =>
            new BinaryExpressionSyntax(kind, left, MakeToken(op, text, location), SyntaxList<AttributeInstanceSyntax>.Empty, right);

        private static StatementSyntax MakeAssignment(ExpressionSyntax target, ExpressionSyntax value, SourceLocation location, bool blocking = true) =>
            new ExpressionStatementSyntax(null, SyntaxList<AttributeInstanceSyntax>.Empty, blocking
                ? MakeBinary(SyntaxKind.AssignmentExpression, target, TokenKind.Equals, "=", value, location)
                : MakeBinary(SyntaxKind.NonblockingAssignmentExpression, target, TokenKind.LessThanEquals, "<=", value, location),
                MakeToken(TokenKind.Semicolon, ";", location));

        private static BlockStatementSyntax MakeBlock(List<SyntaxNode> items, SourceLocation location) =>
            new(SyntaxKind.SequentialBlockStatement, null, SyntaxList<AttributeInstanceSyntax>.Empty, MakeToken(TokenKind.BeginKeyword, "begin", location),
                null, new SyntaxList<SyntaxNode>(items), MakeToken(TokenKind.EndKeyword, "end", location), null);

        private static ConditionalStatementSyntax MakeIf(Token qualifier, IReadOnlyList<ConditionalPatternSyntax> conditions, StatementSyntax body, StatementSyntax? otherwise, SourceLocation location)
        {
            List<SyntaxElement<ConditionalPatternSyntax>> items = [];
            foreach (var condition in conditions)
            {
                if (items.Count > 0) items.Add(MakeToken(TokenKind.TripleAnd, "&&&", location));
                items.Add(condition);
            }
            return new(null, SyntaxList<AttributeInstanceSyntax>.Empty, qualifier, MakeToken(TokenKind.IfKeyword, "if", location),
                MakeToken(TokenKind.OpenParenthesis, "(", location), new ConditionalPredicateSyntax(new SeparatedSyntaxList<ConditionalPatternSyntax>(items)),
                MakeToken(TokenKind.CloseParenthesis, ")", location), body,
                otherwise is null ? null : new ElseClauseSyntax(MakeToken(TokenKind.ElseKeyword, "else", location), otherwise));
        }

        private static DataDeclarationSyntax MakeVariable(DataTypeSyntax type, string name, SyntaxList<VariableDimensionSyntax> dimensions, SourceLocation location) =>
            new(SyntaxList<AttributeInstanceSyntax>.Empty, TokenList.Empty, type,
                new SeparatedSyntaxList<DeclaratorSyntax>([new DeclaratorSyntax(MakeToken(TokenKind.Identifier, name, location), dimensions, null)]),
                MakeToken(TokenKind.Semicolon, ";", location));

        private static ExpressionSyntax MakeNot(string name, SourceLocation location) =>
            new PrefixUnaryExpressionSyntax(SyntaxKind.UnaryLogicalNotExpression, MakeToken(TokenKind.Exclamation, "!", location),
                SyntaxList<AttributeInstanceSyntax>.Empty, new IdentifierNameSyntax(MakeToken(TokenKind.Identifier, name, location)));

        private static ExpressionSyntax SelectMember(ExpressionSyntax value, string member, SourceLocation location, (long Left, long Right)? range = null)
        {
            value = StripParens(value);
            var dot = MakeToken(TokenKind.Dot, ".", location);
            var name = MakeToken(TokenKind.Identifier, member, location);
            ElementSelectSyntax? select = range is (long left, long right)
                ? new ElementSelectSyntax(MakeToken(TokenKind.OpenBracket, "[", location),
                    new RangeSelectSyntax(SyntaxKind.SimpleRangeSelect, MakeInteger(left, location), MakeToken(TokenKind.Colon, ":", location), MakeInteger(right, location)),
                    MakeToken(TokenKind.CloseBracket, "]", location))
                : null;
            ExpressionSyntax access = new MemberAccessExpressionSyntax(value, dot, name);
            return select is null ? access : new ElementSelectExpressionSyntax(access, select);
        }

        private static ExpressionSyntax SelectTag(ExpressionSyntax value, TaggedLayout layout, SourceLocation location) =>
            layout.Packed ? SelectMember(value, AllMember, location, (layout.Payload + layout.TagBits - 1, layout.Payload)) : SelectMember(value, TagMember, location);

        private static TaggedLayout TagsOf(StructUnionTypeSyntax union, bool packed)
        {
            var tags = new Dictionary<string, int>(StringComparer.Ordinal);
            var voids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in union.Members.Items)
                foreach (var member in group.Declarators.Nodes)
                {
                    tags.TryAdd(member.Name.ValueText, tags.Count);
                    if (group.Type.Kind == SyntaxKind.VoidType) voids.Add(member.Name.ValueText);
                }
            return new TaggedLayout(tags, voids, packed, 0, tags.Count <= 1 ? 0 : 32 - BitOperations.LeadingZeroCount((uint)tags.Count - 1));
        }

        private TypeInfo ResolveUnpackedTagged(StructUnionTypeSyntax union, ScopeContext scope, UhdmNode? owner, SourceManager sm)
        {
            var layout = TagsOf(union, packed: false);
            var location = union.Keyword.Location;
            List<StructUnionMemberSyntax> members =
            [
                new(SyntaxList<AttributeInstanceSyntax>.Empty, Token.Empty,
                    new IntegerTypeSyntax(SyntaxKind.IntType, MakeToken(TokenKind.IntKeyword, "int", location), Token.Empty, SyntaxList<VariableDimensionSyntax>.Empty),
                    new SeparatedSyntaxList<DeclaratorSyntax>([new DeclaratorSyntax(MakeToken(TokenKind.Identifier, TagMember, location), SyntaxList<VariableDimensionSyntax>.Empty, null)]),
                    MakeToken(TokenKind.Semicolon, ";", location)),
            ];
            members.AddRange(union.Members.Items.Where(m => m.Type.Kind != SyntaxKind.VoidType));
            var info = ResolveDataType(new StructUnionTypeSyntax(SyntaxKind.StructType, MakeToken(TokenKind.StructKeyword, "struct", location), Token.Empty,
                Token.Empty, union.Signing, union.OpenBrace, new SyntaxList<StructUnionMemberSyntax>(members), union.CloseBrace, union.Dimensions), scope, owner, sm);
            if (info.Typespec is { } typespec) taggedLayouts[typespec] = layout;
            return info;
        }

        // Adds the member that spans the tag and the payload, and returns the full width.
        private long AddPackedTag(StructUnionTypeSyntax union, UhdmNode typespec, long payload, bool twoState, SourceManager sm)
        {
            var layout = TagsOf(union, packed: true) with { Payload = Math.Max(1, payload) };
            long width = layout.Payload + layout.TagBits;
            var vector = db.Create(twoState ? UhdmObjectType.BitTypespec : UhdmObjectType.LogicTypespec);
            var member = db.Create(UhdmObjectType.TypespecMember);
            member.Parent = typespec;
            SetLoc(member, union, sm);
            member.SetString("VpiName", AllMember);
            vector.Parent = member;
            vector.SetBool("VpiVector", true);
            vector.AddListRef("Ranges", MakeRange(width - 1, 0, vector));
            member.SetRef("Typespec", WrapRefTypespec(vector, member));
            typespec.AddListRef("Members", member);
            taggedLayouts[typespec] = layout;
            return width;
        }

        // The declared type of a variable or of a member reached through selects. An element
        // of an array has the type the array was declared with, which carries no dimensions.
        private MemberType? TypeOfOperand(ExpressionSyntax expr, ScopeContext scope, int depth = 0)
        {
            expr = StripParens(expr);
            if (depth > 64) return null;
            switch (expr)
            {
                case IdentifierNameSyntax id:
                    if (letArgFrames.Count > 0 && TryLookupLetArgPop(id.Identifier.ValueText, out var value, out var tail))
                    {
                        try { return value is ExpressionSyntax bound ? TypeOfOperand(bound, ScopeOfArgument(id.Identifier.ValueText, tail, scope), depth + 1) : null; }
                        finally { RestoreLetArgFrames(tail); }
                    }
                    return scope.LookupDeclType(id.Identifier.ValueText) is { } declared ? new MemberType(declared, null) : null;
                case IdentifierSelectNameSyntax select:
                    return scope.LookupDeclType(select.Identifier.ValueText) is { } element ? new MemberType(element, null) : null;
                case ElementSelectExpressionSyntax select:
                    return (TypeOfOperand(select.Left, scope, depth + 1)?.Type ?? MemberTypeInfo(select.Left, scope, arrays: true)) is { } whole ? new MemberType(whole, null) : null;
                case ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Left: KeywordNameSyntax } self:
                    return (self.Right is IdentifierSelectNameSyntax ? MemberTypeInfo(WithoutSelects(self), scope, arrays: true) : MemberTypeInfo(self, scope)) is { } property
                        ? new MemberType(property, null) : TypeOfOperand(self.Right, scope, depth + 1);
                case ScopedNameSyntax { Separator.Kind: TokenKind.Dot } name:
                    return name.Right switch
                    {
                        IdentifierNameSyntax member => TypeOfMember(name.Left, member.Identifier.ValueText, scope, depth) ??
                            (MemberTypeInfo(name, scope) is { } remote ? new MemberType(remote, null) : null),
                        IdentifierSelectNameSyntax member => (TypeOfMember(name.Left, member.Identifier.ValueText, scope, depth)?.Type ??
                            MemberTypeInfo(WithoutSelects(name), scope, arrays: true)) is { } array ? new MemberType(array, null) : null,
                        _ => null,
                    };
                case MemberAccessExpressionSyntax access:
                    return TypeOfMember(access.Left, access.Name.ValueText, scope, depth) ??
                        (MemberTypeInfo(access, scope) is { } distant ? new MemberType(distant, null) : null);
                default:
                    return null;
            }
        }

        // bus.a for bus.a[1][2].
        private static ScopedNameSyntax WithoutSelects(ScopedNameSyntax name) => name.Right is IdentifierSelectNameSyntax member
            ? new ScopedNameSyntax(name.Left, name.Separator, new IdentifierNameSyntax(member.Identifier)) : name;

        private MemberType? TypeOfMember(ExpressionSyntax owner, string name, ScopeContext scope, int depth) =>
            TypeOfOperand(owner, scope, depth + 1) is { } type && UnwrapToStructTypespec(type.Type.Typespec) is { } record &&
            record.GetFieldList("Members").FirstOrDefault(m => m.Name == name) is { } member && memberTypes.TryGetValue(member, out var result) ? result : null;

        private TaggedLayout? TaggedLayoutOf(ExpressionSyntax expr, ScopeContext scope) =>
            TypeOfOperand(expr, scope) is { Declarator: null or { Dimensions.Count: 0 } } type && UnwrapToStructTypespec(type.Type.Typespec) is { } typespec
                ? taggedLayouts.GetValueOrDefault(typespec) : null;

        // Lowering writes these operands more than once.
        private static bool IsRepeatable(ExpressionSyntax expr)
        {
            bool repeatable = true, afterName = false;
            SyntaxPrinter.VisitTokens(expr, token =>
            {
                if (token.Kind is TokenKind.DoublePlus or TokenKind.DoubleMinus or TokenKind.SystemIdentifier ||
                    token.Kind == TokenKind.OpenParenthesis && afterName) repeatable = false;
                afterName = token.Kind == TokenKind.Identifier;
            });
            return repeatable && StripParens(expr) is NameSyntax or MemberAccessExpressionSyntax or ElementSelectExpressionSyntax;
        }

        // Splits `target = tagged Member (value)` into the member and the tag. The value may
        // read the old target, so the tag is written last.
        private bool ExpandTagged(ExpressionSyntax target, TaggedUnionExpressionSyntax value, bool blocking, ScopeContext scope, List<SyntaxNode> result)
        {
            string name = value.Member.ValueText;
            var location = value.Tagged.Location;
            if (!IsRepeatable(target) || TaggedLayoutOf(target, scope) is not { } layout || !layout.Tags.TryGetValue(name, out int tag) ||
                layout.Voids.Contains(name) != value.Expr is null) return false;
            if (value.Expr is { } expr)
            {
                var member = SelectMember(target, name, location);
                if (StripParens(expr) is TaggedUnionExpressionSyntax nested)
                {
                    if (!ExpandTagged(member, nested, blocking, scope, result)) return false;
                }
                else result.Add(MakeAssignment(member, StripParens(expr) is AssignmentPatternExpressionSyntax pattern ? pattern : expr, location, blocking));
            }
            if (!layout.Packed || layout.TagBits > 0)
                result.Add(MakeAssignment(SelectTag(target, layout, location), MakeInteger(tag, location), location, blocking));
            return true;
        }

        private UhdmNode? LowerTaggedAssignment(BinaryExpressionSyntax assignment, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (assignment.Kind is not (SyntaxKind.AssignmentExpression or SyntaxKind.NonblockingAssignmentExpression) ||
                StripParens(assignment.Right) is not TaggedUnionExpressionSyntax value) return null;
            List<SyntaxNode> stores = [];
            return ExpandTagged(assignment.Left, value, assignment.Kind == SyntaxKind.AssignmentExpression, scope, stores)
                ? LowerStmt(MakeBlock(stores, value.Tagged.Location), scope, parent, sm) : null;
        }

        // An automatic initializer runs where it is declared, so it can become a statement.
        private static IEnumerable<SyntaxNode> SplitTaggedInitializers(SyntaxNode item, bool automatic)
        {
            if (item is not DataDeclarationSyntax data || data.Modifiers.Tokens.Any(t => t.Kind == TokenKind.StaticKeyword) ||
                !automatic && !data.Modifiers.Tokens.Any(t => t.Kind == TokenKind.AutomaticKeyword) ||
                !data.Declarators.Nodes.Any(d => d.Initializer?.Expr is { } value && StripParens(value) is TaggedUnionExpressionSyntax))
            {
                yield return item;
                yield break;
            }
            foreach (var decl in data.Declarators.Nodes)
            {
                bool tagged = decl.Initializer?.Expr is { } value && StripParens(value) is TaggedUnionExpressionSyntax;
                yield return new DataDeclarationSyntax(data.Attributes, data.Modifiers, data.Type,
                    new SeparatedSyntaxList<DeclaratorSyntax>([tagged ? new DeclaratorSyntax(decl.Name, decl.Dimensions, null) : decl]), data.Semi);
                if (tagged) yield return MakeAssignment(new IdentifierNameSyntax(decl.Name), decl.Initializer!.Expr, decl.Name.Location);
            }
        }

        // IEEE 1800-2023 12.6. Collects the tests a value must pass and the variables the
        // pattern binds. Returns a reason when the pattern cannot be lowered.
        private string? MatchPattern(ExpressionSyntax value, PatternSyntax pattern, bool wildcards, ScopeContext scope,
            List<ExpressionSyntax> tests, List<PatternBinding> bindings)
        {
            var location = pattern.FirstToken()?.Location ?? default;
            switch (pattern)
            {
                case ParenthesizedPatternSyntax inner:
                    return MatchPattern(value, inner.Pattern, wildcards, scope, tests, bindings);
                case WildcardPatternSyntax:
                    return null;
                case VariablePatternSyntax variable:
                    if (TypeOfOperand(value, scope) is not { } type) return $"cannot find the type of {variable.VariableName.ValueText}";
                    bindings.Add(new PatternBinding(variable.VariableName, value, type));
                    return null;
                case ExpressionPatternSyntax constant:
                    if (wildcards) return "a constant pattern in casez or casex";
                    tests.Add(MakeBinary(SyntaxKind.CaseEqualityExpression, value, TokenKind.TripleEquals, "===", constant.Expr, location));
                    return null;
                case TaggedPatternSyntax tagged:
                {
                    string name = tagged.MemberName.ValueText;
                    if (TaggedLayoutOf(value, scope) is not { } layout) return "the value is not a tagged union";
                    if (!layout.Tags.TryGetValue(name, out int tag)) return $"the tagged union has no member {name}";
                    if (!layout.Packed || layout.TagBits > 0)
                        tests.Add(MakeBinary(SyntaxKind.CaseEqualityExpression, SelectTag(value, layout, location), TokenKind.TripleEquals, "===", MakeInteger(tag, location), location));
                    if (tagged.Pattern is null or WildcardPatternSyntax) return null;
                    return layout.Voids.Contains(name) ? $"member {name} has no value"
                        : MatchPattern(SelectMember(value, name, location), tagged.Pattern, wildcards, scope, tests, bindings);
                }
                case StructurePatternSyntax structure:
                {
                    if (TypeOfOperand(value, scope) is not { Declarator: null or { Dimensions.Count: 0 } } record ||
                        UnwrapToStructTypespec(record.Type.Typespec) is not { ObjectType: UhdmObjectType.StructTypespec } typespec || taggedLayouts.ContainsKey(typespec))
                        return "the value is not a struct";
                    var members = typespec.GetFieldList("Members");
                    int position = 0;
                    foreach (var item in structure.Members.Nodes)
                    {
                        string name;
                        PatternSyntax inner;
                        if (item is NamedStructurePatternMemberSyntax named) (name, inner) = (named.Name.ValueText, named.Pattern);
                        else if (item is OrderedStructurePatternMemberSyntax ordered && position < members.Count) (name, inner) = (members[position++].Name, ordered.Pattern);
                        else return "too many struct members";
                        if (!members.Any(m => m.Name == name)) return $"the struct has no member {name}";
                        if (MatchPattern(SelectMember(value, name, location), inner, wildcards, scope, tests, bindings) is { } reason) return reason;
                    }
                    return position > 0 && position != members.Count ? "too few struct members" : null;
                }
                default:
                    return "unknown pattern";
            }
        }

        private void ReportPattern(string reason, SyntaxNode pattern, SourceManager sm)
        {
            var location = pattern.FirstToken()?.Location ?? default;
            AddError($"VFE_UNSUPPORTED_PATTERN {sm.GetFileName(location)}:{sm.GetLineNumber(location)} {reason}");
        }

        private static ExpressionSyntax JoinTests(List<ExpressionSyntax> tests, SourceLocation location)
        {
            if (tests.Count == 0) return MakeInteger(1, location);
            var result = tests[0];
            for (int i = 1; i < tests.Count; i++)
                result = MakeBinary(SyntaxKind.LogicalAndExpression, result, TokenKind.DoubleAnd, "&&", tests[i], location);
            return result;
        }

        // Each term can use the variables bound by the terms before it, so the terms become
        // nested if statements. A flag records a full match for the else branch.
        private UhdmNode? LowerMatchingIf(ConditionalStatementSyntax statement, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var conditions = statement.Predicate.Conditions.Nodes.ToList();
            var location = statement.IfKeyword.Location;
            var otherwise = statement.ElseClause?.Clause as StatementSyntax;
            if (conditions.Count > 1)
            {
                var rest = conditions.GetRange(1, conditions.Count - 1);
                if (otherwise is null)
                    return LowerStmt(MakeIf(Token.Empty, [conditions[0]], MakeIf(Token.Empty, rest, statement.Statement, null, location), null, location), scope, parent, sm);
                return LowerStmt(MakeBlock(
                [
                    MakeVariable(BitType(location), HitFlag, SyntaxList<VariableDimensionSyntax>.Empty, location),
                    SetHit(0, location),
                    MakeIf(Token.Empty, conditions, MakeBlock([SetHit(1, location), statement.Statement], location), null, location),
                    MakeIf(Token.Empty, [new ConditionalPatternSyntax(MakeNot(HitFlag, location), null)], otherwise, null, location),
                ], location), scope, parent, sm);
            }

            var value = conditions[0].Expr;
            var clause = conditions[0].MatchesClause!;
            List<ExpressionSyntax> tests = [];
            List<PatternBinding> bindings = [];
            if (!IsRepeatable(value)) { ReportPattern("the matched value is not a variable", clause, sm); return null; }
            if (MatchPattern(value, clause.Pattern, false, scope, tests, bindings) is { } reason) { ReportPattern(reason, clause, sm); return null; }

            var node = db.Create(otherwise is null ? UhdmObjectType.IfStmt : UhdmObjectType.IfElse);
            node.Parent = parent;
            SetLoc(node, statement, sm);
            if (statement.UniqueOrPriority.Kind is TokenKind.UniqueKeyword or TokenKind.Unique0Keyword) node.SetInt("VpiQualifier", UhdmVpi.VpiUniqueQualifier);
            else if (statement.UniqueOrPriority.Kind == TokenKind.PriorityKeyword) node.SetInt("VpiQualifier", UhdmVpi.VpiPriorityQualifier);
            if (statement.UniqueOrPriority.Kind == TokenKind.Unique0Keyword)
            {
                var attribute = db.Create(UhdmObjectType.Attribute);
                attribute.Parent = node;
                attribute.SetString("VpiName", "vfe.unique0.1");
                node.AddListRef("Attributes", attribute);
            }
            node.SetRef("VpiCondition", LowerExpr(JoinTests(tests, location), scope, node, sm));
            var bodyScope = scope;
            var body = statement.Statement;
            if (bindings.Count > 0)
            {
                bodyScope = new ScopeContext { Parent = scope, ScopeNode = scope.ScopeNode, HierPath = scope.HierPath, AutomaticLocals = scope.AutomaticLocals, TimingOff = scope.TimingOff };
                List<SyntaxNode> items = [];
                foreach (var binding in bindings)
                {
                    // The type was resolved where the union was declared. Refer to it by a
                    // name no source can contain instead of resolving its syntax here.
                    string name = binding.Name.ValueText, alias = "$type of " + name;
                    bodyScope.Typedefs[alias] = binding.Type.Type;
                    items.Add(MakeVariable(new NamedTypeSyntax(new IdentifierNameSyntax(MakeToken(TokenKind.Identifier, alias, binding.Name.Location))),
                        name, binding.Type.Declarator?.Dimensions ?? SyntaxList<VariableDimensionSyntax>.Empty, binding.Name.Location));
                }
                foreach (var binding in bindings)
                    CopyBinding(new IdentifierNameSyntax(binding.Name), binding.Value, binding.Type.Declarator?.Dimensions.Items ?? [], 0, 1, scope, items);
                items.Add(body);
                body = MakeBlock(items, location);
            }
            if (LowerStmt(body, bodyScope, node, sm) is { } then) node.SetRef("VpiStmt", then);
            if (otherwise is not null && LowerStmt(otherwise, scope, node, sm) is { } other) node.SetRef("VpiElseStmt", other);
            return node;
        }

        // Records store an array member differently from an array variable, so a bound
        // array is copied by element. The size limit only guards the generated code.
        private void CopyBinding(ExpressionSyntax target, ExpressionSyntax value, IReadOnlyList<VariableDimensionSyntax> dimensions, int level,
            long copies, ScopeContext scope, List<SyntaxNode> items)
        {
            var location = target.FirstToken()?.Location ?? default;
            if (level < dimensions.Count && EvalDimRange(dimensions[level], scope, false) is { } axis &&
                Math.Abs((decimal)axis.Left - axis.Right) + 1 is var length && length * copies <= 4096)
            {
                for (long i = Math.Min(axis.Left, axis.Right); i <= Math.Max(axis.Left, axis.Right); i++)
                {
                    var select = new ElementSelectSyntax(MakeToken(TokenKind.OpenBracket, "[", location),
                        new BitSelectSyntax(MakeInteger(i, location)), MakeToken(TokenKind.CloseBracket, "]", location));
                    CopyBinding(new ElementSelectExpressionSyntax(target, select), new ElementSelectExpressionSyntax(value, select), dimensions, level + 1,
                        copies * (long)length, scope, items);
                }
                return;
            }
            items.Add(MakeAssignment(target, value, location));
        }

        private static IntegerTypeSyntax BitType(SourceLocation location) =>
            new(SyntaxKind.BitType, MakeToken(TokenKind.BitKeyword, "bit", location), Token.Empty, SyntaxList<VariableDimensionSyntax>.Empty);

        private static StatementSyntax SetHit(int value, SourceLocation location) =>
            MakeAssignment(new IdentifierNameSyntax(MakeToken(TokenKind.Identifier, HitFlag, location)), MakeInteger(value, location), location);

        private UhdmNode? LowerMatchingCase(CaseStatementSyntax statement, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var location = statement.CaseKeyword.Location;
            if (statement.CaseKeyword.Kind != TokenKind.CaseKeyword &&
                statement.Items.Items.OfType<PatternCaseItemSyntax>().FirstOrDefault(i => HasConstantPattern(i.Pattern)) is { } wildcard)
            {
                ReportPattern("a constant pattern in casez or casex", wildcard, sm);
                return null;
            }
            var otherwise = statement.Items.Items.OfType<DefaultCaseItemSyntax>().FirstOrDefault()?.Clause as StatementSyntax;
            var items = statement.Items.Items.OfType<PatternCaseItemSyntax>().ToList();
            ConditionalPatternSyntax Matches(PatternCaseItemSyntax item) =>
                new(statement.Expr, new MatchesClauseSyntax(MakeToken(TokenKind.MatchesKeyword, "matches", item.Pattern.FirstToken()?.Location ?? location), item.Pattern));
            if (items.All(i => i.Expr is null))
            {
                StatementSyntax? chain = otherwise;
                for (int i = items.Count - 1; i >= 0; i--)
                    chain = MakeIf(i == 0 ? statement.UniqueOrPriority : Token.Empty, [Matches(items[i])], items[i].Statement, chain, items[i].Pattern.FirstToken()?.Location ?? location);
                return LowerStmt(chain, scope, parent, sm);
            }
            var idle = new ConditionalPatternSyntax(MakeNot(HitFlag, location), null);
            List<SyntaxNode> steps = [MakeVariable(BitType(location), HitFlag, SyntaxList<VariableDimensionSyntax>.Empty, location), SetHit(0, location)];
            foreach (var item in items)
            {
                List<ConditionalPatternSyntax> terms = [idle, Matches(item)];
                if (item.Expr is { } guard) terms.Add(new ConditionalPatternSyntax(guard, null));
                steps.Add(MakeIf(Token.Empty, terms, MakeBlock([SetHit(1, location), item.Statement], location), null, location));
            }
            if (otherwise is not null) steps.Add(MakeIf(Token.Empty, [idle], otherwise, null, location));
            return LowerStmt(MakeBlock(steps, location), scope, parent, sm);
        }

        private static bool HasConstantPattern(PatternSyntax pattern) => pattern switch
        {
            ExpressionPatternSyntax => true,
            ParenthesizedPatternSyntax inner => HasConstantPattern(inner.Pattern),
            TaggedPatternSyntax { Pattern: { } inner } => HasConstantPattern(inner),
            StructurePatternSyntax structure => structure.Members.Nodes.Any(m => m switch
            {
                NamedStructurePatternMemberSyntax named => HasConstantPattern(named.Pattern),
                OrderedStructurePatternMemberSyntax ordered => HasConstantPattern(ordered.Pattern),
                _ => false,
            }),
            _ => false,
        };
    }
}
