using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    /// <summary>
    /// A constant that isn't a number or a text: an array of strings or reals, a dynamic array, a queue, a map, or a structure that
    /// holds one of them. A model reads it from a variable that nothing can write. Elaboration reads its elements from the source.
    /// </summary>
    private sealed record StoredConstant(TypeInfo Type, DeclaratorSyntax Declared, ExpressionSyntax Value, ScopeContext Scope);

    private sealed partial class Impl
    {
        /// <summary>One unpacked dimension. Without bounds it is a map, or it counts from 0.</summary>
        private readonly record struct ConstantAxis((long Left, long Right)? Bounds, bool Map);

        private readonly Dictionary<string, ScopeMap<StoredConstant>> pkgStoredConstants = [];
        private bool hasStoredConstants;

        private bool IsStoredType(in TypeInfo type, SyntaxList<VariableDimensionSyntax> dimensions)
        {
            if (type.VarKind == UhdmObjectType.ClassVar || type.Typespec is null) return false;
            if (type.AliasKind is not null and not UhdmVpi.VpiStaticArray) return true;
            if (UnwrapToStructTypespec(type.Typespec) is { } record) return !record.GetFieldBool("VpiPacked") && !IsFlatRecord(record);
            bool array = dimensions.Count > 0 || type.AliasDims is not null || type.AliasRange is not null;
            return array && type.VarKind is UhdmObjectType.StringVar or UhdmObjectType.RealVar or UhdmObjectType.ShortRealVar;
        }

        private static bool HasOpenDimension(SyntaxList<VariableDimensionSyntax> dimensions) => dimensions.Items.Any(d =>
            d.Specifier is null or QueueDimensionSpecifierSyntax or WildcardDimensionSpecifierSyntax or RangeDimensionSpecifierSyntax { Selector: BitSelectSyntax { Expr: DataTypeSyntax and not NamedTypeSyntax } });

        private TypeInfo? StoredType(DataTypeSyntax type, DeclaratorSyntax decl, ScopeContext scope, UhdmNode owner, SourceManager sm)
        {
            if (decl.Initializer is null || type is ImplicitTypeSyntax or IntegerTypeSyntax && !HasOpenDimension(decl.Dimensions) ||
                decl.Dimensions.Count == 0 && type is not NamedTypeSyntax) return null;
            if (decl.Dimensions.Count == 0 && NamedType((NamedTypeSyntax)type, scope) is { } named && !IsStoredType(named, decl.Dimensions)) return null;
            var resolved = ResolveDataType(type, scope, owner, sm);
            return IsStoredType(resolved, decl.Dimensions) || resolved.Typespec is not null && resolved.VarKind != UhdmObjectType.ClassVar &&
                decl.Dimensions.Items.Any(d => d.Specifier is null or QueueDimensionSpecifierSyntax || AssociativeDomain(d, scope, owner, sm) is not null) ? resolved : null;
        }

        /// <summary>
        /// A constant array of a class is a static field that nothing can write. The other constants of the same declaration stay as they
        /// are. Empty when there is no such array.
        /// </summary>
        private List<MemberSyntax> SplitConstantArrays(ParameterDeclarationSyntax constants, ScopeContext scope, UhdmNode owner, SourceManager sm)
        {
            List<MemberSyntax> parts = [];
            if (constants.Type is ImplicitTypeSyntax) return parts;
            var groups = constants.Declarators.Nodes.ToLookup(decl => decl.Initializer is not null &&
                (decl.Dimensions.Count > 0 || constants.Type is NamedTypeSyntax && StoredType(constants.Type, decl, scope, owner, sm) is not null));
            if (!groups[true].Any()) return parts;
            foreach (var decl in groups[false])
                parts.Add(new ParameterDeclarationStatementSyntax(default, new ParameterDeclarationSyntax(constants.Keyword, constants.Type, List(decl)), default));
            foreach (var decl in groups[true])
            {
                // Other constants can be calculated from its elements.
                if (StoredType(constants.Type, decl, scope, owner, sm) is null && EvalConstArrayParam(constants, decl, scope, sm) is { } numbers) scope.ConstArrays[decl.Name.ValueText] = numbers;
                var location = decl.Name.Location;
                parts.Add(new ClassPropertyDeclarationSyntax(default, new TokenList([MakeToken(TokenKind.ConstKeyword, "const", location), MakeToken(TokenKind.StaticKeyword, "static", location)]),
                    new DataDeclarationSyntax(default, default, constants.Type, List(decl), default)));
            }
            return parts;

            static SeparatedSyntaxList<DeclaratorSyntax> List(DeclaratorSyntax decl) => new([decl]);
        }

        /// <summary>Declares such a constant. The value given by an instance has the names of the caller, so they are replaced first.</summary>
        private bool StoreConstant(DataTypeSyntax type, DeclaratorSyntax decl, ExpressionSyntax? actual, ScopeContext? caller, ScopeContext scope,
            UhdmNode owner, SourceManager sm)
        {
            if (owner.ObjectType == UhdmObjectType.ClassDefn || StoredType(type, decl, scope, owner, sm) is not { } resolved) return false;
            string name = decl.Name.ValueText;
            if (actual is not null && caller is not null)
            {
                if (ClosedValue(actual, caller, scope, name) is not { } closed)
                {
                    var location = actual.FirstToken()?.Location ?? decl.Name.Location;
                    AddError($"VFE_UNRESOLVED_PARAMETER {sm.GetFileName(location)}:{sm.GetLineNumber(location)} cannot evaluate the value given to {name}");
                    return true;
                }
                if ((decl.Dimensions.Count > 0 || resolved.AliasKind != null) && closed is not (AssignmentPatternExpressionSyntax or ConcatenationExpressionSyntax or EmptyQueueExpressionSyntax))
                {
                    var location = actual.FirstToken()?.Location ?? decl.Name.Location;
                    AddError($"VFE_ARRAY_ACTUAL {sm.GetFileName(location)}:{sm.GetLineNumber(location)} {scope.HierPath}.{name} expected an array");
                    return true;
                }
                decl = new DeclaratorSyntax(decl.Name, decl.Dimensions, new EqualsValueClauseSyntax(decl.Initializer!.EqualsToken, closed));
            }
            RememberConstant(resolved, decl, scope);
            if (TryEvalConstFormatParam(type, decl, scope) is { } text) scope.FormatParams[name] = text;
            EmitSignalDecl(scope, owner, name, resolved, false, decl, false, sm).SetBool("VpiConstantVariable", true);
            return true;
        }

        /// <summary>
        /// A constant array of numbers has no variable of its own: its elements are written into the model where they are read. A use
        /// of the array as a whole, such as a method call or a comparison, reads a variable, which the first such use declares.
        /// </summary>
        private void DeclareWholeConstant(ExpressionSyntax? used, ScopeContext scope)
        {
            while (used is ElementSelectExpressionSyntax or ParenthesizedExpressionSyntax)
                used = used is ElementSelectExpressionSyntax part ? part.Left : ((ParenthesizedExpressionSyntax)used).Expression;
            if (used is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax package } path)
            {
                EnsurePackageElaborated(package.Identifier.ValueText);
                if (pkgConstArrays.GetValueOrDefault(package.Identifier.ValueText) is { } arrays && arrays.TryGetValue(UnselectedName(path.Right), out var shared)) Declare(shared);
                return;
            }
            if (used is not (IdentifierNameSyntax or IdentifierSelectNameSyntax)) return;
            string name = UnselectedName(used as NameSyntax);
            for (var found = scope; found != null; found = found.Parent)
            {
                if (found.Decls.ContainsKey(name)) return;
                if (!found.ConstArrays.TryGetValue(name, out var array)) continue;
                if (Declare(array) is { } declared && !ReferenceEquals(declared, found))
                {
                    // An import made before has only the elements.
                    if (declared.Decls.TryGetValue(name, out var variable)) found.Decls[name] = variable;
                    if (declared.DeclTypes.TryGetValue(name, out var type)) found.DeclTypes[name] = type;
                    if (declared.ArrayDims.TryGetValue(name, out var shape)) found.ArrayDims[name] = shape;
                }
                return;
            }

            ScopeContext? Declare(LocalConstArray array)
            {
                if (!array.Unpacked || array.Declared is not { } source || source.Type is ImplicitTypeSyntax && source.Name.Dimensions.Count == 0) return null;
                string own = source.Name.Name.ValueText;
                if (source.Scope.Decls.ContainsKey(own)) return source.Scope;
                var location = source.Name.Name.Location;
                int next = 0;
                var declarator = new DeclaratorSyntax(source.Name.Name, source.Name.Dimensions,
                    new EqualsValueClauseSyntax(source.Name.Initializer!.EqualsToken, Row(0)));
                var type = ResolveDataType(source.Type, source.Scope, source.Owner, source.Sm);
                EmitSignalDecl(source.Scope, source.Owner, own, type, false, declarator, false, source.Sm).SetBool("VpiConstantVariable", true);
                return source.Scope;

                ExpressionSyntax Row(int dimension)
                {
                    if (dimension == array.Dims.Length)
                    {
                        string leaf = $"{own}#{next}";
                        var bits = array.Elems[next++];
                        source.Scope.Params[leaf] = bits.ToI64();
                        source.Scope.WideParams[leaf] = bits;
                        return new IdentifierNameSyntax(MakeToken(TokenKind.Identifier, leaf, location));
                    }
                    var items = new SyntaxElement<ExpressionSyntax>[Math.Abs(array.Dims[dimension].Left - array.Dims[dimension].Right) + 1];
                    for (int i = 0; i < items.Length; i++) items[i] = Row(dimension + 1);
                    return new AssignmentPatternExpressionSyntax(null, new SimpleAssignmentPatternSyntax(MakeToken(TokenKind.ApostropheOpenBrace, "'{", location),
                        new SeparatedSyntaxList<ExpressionSyntax>(items), MakeToken(TokenKind.CloseBrace, "}", location)));
                }
            }
        }

        /// <summary>Finds the constant arrays that this expression uses as a whole.</summary>
        private void DeclareWholeConstants(ExpressionSyntax expr, ScopeContext scope)
        {
            switch (expr)
            {
                case ArrayOrRandomizeMethodExpressionSyntax clause:
                    DeclareWholeConstants(clause.Method, scope);
                    break;
                case InvocationExpressionSyntax call:
                    DeclareWholeConstants(call.Left, scope);
                    break;
                case MemberAccessExpressionSyntax member:
                    Receiver(member.Left);
                    break;
                case ScopedNameSyntax { Separator.Kind: TokenKind.Dot } method:
                    Receiver(method.Left);
                    break;
                case IdentifierSelectNameSyntax or ElementSelectExpressionSyntax or ScopedNameSyntax { Right: IdentifierSelectNameSyntax }:
                    if (IsWholeConstant(expr, scope)) DeclareWholeConstant(expr, scope);
                    break;
                case BinaryExpressionSyntax { Kind: SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or SyntaxKind.CaseEqualityExpression or SyntaxKind.CaseInequalityExpression } comparison:
                    // A comparison of two constants has a value already.
                    bool left = IsWholeConstant(comparison.Left, scope), right = IsWholeConstant(comparison.Right, scope);
                    if (!left && !right || EvalConst(comparison, scope) is not null) break;
                    if (left) DeclareWholeConstant(comparison.Left, scope);
                    if (right) DeclareWholeConstant(comparison.Right, scope);
                    break;
                case InsideExpressionSyntax inside:
                    foreach (var item in inside.Ranges.ValueRanges.Nodes)
                        if (item is ExpressionSyntax set && IsWholeConstant(set, scope)) DeclareWholeConstant(set, scope);
                    break;
            }

            // A field of an element is read without a variable.
            void Receiver(ExpressionSyntax receiver)
            {
                if (IsWholeConstant(receiver, scope) || ConstantArray(receiver, scope, out _) is { } array && UnwrapToStructTypespec(array.ElemStructTs) is null) DeclareWholeConstant(receiver, scope);
            }
        }

        /// <summary>Where a list of the elements can't stand for the array: system tasks, joined queues, streams.</summary>
        private static bool ReadsWholeArray(UhdmNode user) =>
            user.ObjectType is UhdmObjectType.SysFuncCall or UhdmObjectType.SysTaskCall ||
            user.ObjectType == UhdmObjectType.Operation && user.GetFieldInt("VpiOpType") is not (UhdmVpi.VpiAssignmentPatternOp or 0);

        /// <summary>A constant array of numbers with fewer selects than dimensions, or with a range of elements in one of them.</summary>
        private bool IsWholeConstant(ExpressionSyntax used, ScopeContext scope)
        {
            if (ConstantArray(used, scope, out int selects) is not { } array) return false;
            if (selects < array.Dims.Length) return true;
            // The outermost selector is the last one. Those after the dimensions select bits.
            for (; used is ElementSelectExpressionSyntax part; used = part.Left)
                if (selects-- <= array.Dims.Length && part.Select.Selector is RangeSelectSyntax) return true;
            var name = used is ScopedNameSyntax path ? path.Right : used as NameSyntax;
            return name is IdentifierSelectNameSyntax selected && selected.Selectors.Items.Take(array.Dims.Length).Any(s => s.Selector is RangeSelectSyntax);
        }

        /// <summary>Keep the element type for %p, even when an indexed read became a conditional expression.</summary>
        private UhdmNode WithElementType(UhdmNode element, LocalConstArray array, IReadOnlyList<ElementSelectSyntax> selects, UhdmNode user)
        {
            if (!array.Unpacked || selects.Count != array.Dims.Length) return element;
            // A conditional can pass either arm through to a formatter, including nested choices.
            while (user.ObjectType == UhdmObjectType.Operation &&
                   user.GetFieldInt("VpiOpType") == UhdmVpi.VpiConditionOp && user.Parent is { } outer)
                user = outer;
            if (user.ObjectType is not (UhdmObjectType.SysFuncCall or UhdmObjectType.SysTaskCall)) return element;
            if (array.ElemStructTs is { ObjectType: UhdmObjectType.StructTypespec } record && !record.GetFieldBool("VpiPacked"))
                element.SetRef("Typespec", WrapRefTypespec(record, element));
            else if (array.Declared is { } source && source.Type is NamedTypeSyntax or EnumTypeSyntax &&
                UnwrapRefTypespec(ResolveDataType(source.Type, source.Scope, source.Owner, source.Sm).Typespec) is { ObjectType: UhdmObjectType.EnumTypespec } type)
                element.SetRef("Typespec", WrapRefTypespec(type, element));
            return element;
        }

        private static string UnselectedName(NameSyntax? name) => name is IdentifierSelectNameSyntax selected ? selected.Identifier.ValueText : ExtractNameText(name);

        private LocalConstArray? ConstantArray(ExpressionSyntax used, ScopeContext scope, out int selects)
        {
            selects = 0;
            for (; used is ElementSelectExpressionSyntax part; used = part.Left) selects++;
            var name = used as NameSyntax;
            LocalConstArray? array = null;
            if (used is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax package } path)
            {
                name = path.Right;
                EnsurePackageElaborated(package.Identifier.ValueText);
                pkgConstArrays.GetValueOrDefault(package.Identifier.ValueText)?.TryGetValue(UnselectedName(name), out array);
            }
            else if (used is IdentifierNameSyntax or IdentifierSelectNameSyntax) array = scope.LookupConstArray(UnselectedName(name));
            if (name is IdentifierSelectNameSyntax selected) selects += selected.Selectors.Count;
            return array is { Declared: not null, Unpacked: true } ? array : null;
        }

        private static DataDeclarationSyntax ConstantVariable(DataTypeSyntax type, DeclaratorSyntax decl) =>
            new(SyntaxList<AttributeInstanceSyntax>.Empty, new TokenList([MakeToken(TokenKind.ConstKeyword, "const", decl.Name.Location)]), type,
                new SeparatedSyntaxList<DeclaratorSyntax>([decl]), MakeToken(TokenKind.Semicolon, ";", decl.Name.Location));

        private void RememberConstant(in TypeInfo type, DeclaratorSyntax decl, ScopeContext scope)
        {
            hasStoredConstants = true;
            scope.StoredConstants[decl.Name.ValueText] = new StoredConstant(type, decl, decl.Initializer!.Expr, scope);
        }

        /// <summary>The same value with constants of the target's scope in place of every name.</summary>
        private ExpressionSyntax? ClosedValue(ExpressionSyntax value, ScopeContext from, ScopeContext target, string prefix)
        {
            value = SelectedArm(value, from);
            if (value is EmptyQueueExpressionSyntax) return value;
            if (value is AssignmentPatternExpressionSyntax { Pattern: var pattern })
            {
                AssignmentPatternSyntax? closed = null;
                switch (pattern)
                {
                    case SimpleAssignmentPatternSyntax list:
                        if (Items(list.Items) is { } values) closed = new SimpleAssignmentPatternSyntax(list.OpenBrace, values, list.CloseBrace);
                        break;
                    case ReplicatedAssignmentPatternSyntax repeat:
                        if (Items(repeat.Items) is { } group && Leaf(repeat.CountExpr) is { } count)
                            closed = new ReplicatedAssignmentPatternSyntax(repeat.OpenBrace, count, repeat.InnerOpenBrace, group, repeat.InnerCloseBrace, repeat.CloseBrace);
                        break;
                    case StructuredAssignmentPatternSyntax keyed:
                    {
                        List<AssignmentPatternItemSyntax> items = [];
                        foreach (var item in keyed.Items.Nodes)
                        {
                            if (ClosedValue(item.Expr, from, target, prefix) is not { } element) return null;
                            // The name of a field stays as it is.
                            var key = item.Key.Kind == SyntaxKind.DefaultPatternKeyExpression || item.Key is DataTypeSyntax ? item.Key : Leaf(item.Key) ?? item.Key;
                            items.Add(new AssignmentPatternItemSyntax(key, item.Colon, element));
                        }
                        closed = new StructuredAssignmentPatternSyntax(keyed.OpenBrace, new SeparatedSyntaxList<AssignmentPatternItemSyntax>([.. items]), keyed.CloseBrace);
                        break;
                    }
                }
                return closed is null ? null : new AssignmentPatternExpressionSyntax(null, closed);
            }
            if (value is ConcatenationExpressionSyntax concat && EvalConstString(concat, from) is null && Items(concat.Expressions) is { } parts)
                return new ConcatenationExpressionSyntax(concat.OpenBrace, parts, concat.CloseBrace);
            if (StoredPart(value, from) is { } part && !(part.Axes.Length == 0 && part.Record is null)) return ClosedValue(part.Value, part.Scope, target, prefix);
            return Leaf(value);

            SeparatedSyntaxList<ExpressionSyntax>? Items(SeparatedSyntaxList<ExpressionSyntax> list)
            {
                List<ExpressionSyntax> items = [];
                foreach (var item in list.Nodes)
                {
                    if (ClosedValue(item, from, target, prefix) is not { } element) return null;
                    items.Add(element);
                }
                return new SeparatedSyntaxList<ExpressionSyntax>([.. items]);
            }

            ExpressionSyntax? Leaf(ExpressionSyntax leaf)
            {
                string name = $"{prefix}#{target.StoredConstants.Count}#{closedLeaves++}";
                if (EvalConstString(leaf, from) is { } text) target.StringParams[name] = text;
                else if (EvalConstReal(leaf, from) is { } number)
                {
                    var location = leaf.FirstToken()?.Location ?? default;
                    var written = number.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                    return new LiteralExpressionSyntax(SyntaxKind.RealLiteralExpression,
                        new Token(TokenKind.RealLiteral, written, location, Trivia.EmptyArray, false, new RealTokenValue(number)));
                }
                else if (EvalConstBits(leaf, from, null, 0) is { } bits)
                {
                    // Its width in the target isn't known here, so it may not matter.
                    if (EvalConstBits(leaf, from, null, 0, bits.Width + 64) is not { } wide || ConstBits.Cmp(bits.Resize(bits.Width + 64, bits.IsSigned), wide.Resize(bits.Width + 64, bits.IsSigned)) != 0)
                        return null;
                    target.Params[name] = bits.ToI64();
                    target.WideParams[name] = bits;
                }
                else return null;
                return new IdentifierNameSyntax(MakeToken(TokenKind.Identifier, name, leaf.FirstToken()?.Location ?? default));
            }
        }

        private int closedLeaves;

        /// <summary>A selected part of a constant: its text in the source, what it holds, and where its names belong.</summary>
        private readonly record struct ConstantPart(ExpressionSyntax Value, ScopeContext Scope, ConstantAxis[] Axes, UhdmNode? Record, TypeInfo Type);

        private ConstantPart WholeConstant(StoredConstant constant)
        {
            var sm = constant.Scope.ParameterSource;
            List<ConstantAxis> axes = [];
            foreach (var dimension in constant.Declared.Dimensions.Items)
                axes.Add(EvalDimRange(dimension, constant.Scope, false) is { } range ? new(range, false) : new(null, dimension.Specifier is not (null or QueueDimensionSpecifierSyntax)));
            axes.AddRange(AxesOf(constant.Type));
            return new(constant.Value, constant.Scope, [.. axes], RecordInside(constant.Type), constant.Type);
        }

        private static IEnumerable<ConstantAxis> AxesOf(TypeInfo type)
        {
            if (type.AliasKind is not null and not UhdmVpi.VpiStaticArray) yield return new(null, type.AliasKind == UhdmVpi.VpiAssocArray);
            if (type.FixedRow is { } row) yield return new(row, false);
            else if (type.AliasDims is { } many) foreach (var axis in many) yield return new(axis, false);
            else if (type.AliasRange is { } one && type.AliasKind is null or UhdmVpi.VpiStaticArray) yield return new(one, false);
        }

        private UhdmNode? RecordInside(in TypeInfo type) => UnwrapRefTypespec(type.Typespec) is { ObjectType: UhdmObjectType.StructTypespec } record ? record : null;

        /// <summary>The part that an expression such as names[1], pkg::table["a"].f or a whole constant means, or null.</summary>
        private ConstantPart? StoredPart(ExpressionSyntax expr, ScopeContext scope, ConstEvalFrame? frame = null, int depth = 0)
        {
            if (depth > 32) return null;
            // Only reading the package shows which constants it has.
            if (!hasStoredConstants && expr is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax first }) EnsurePackageElaborated(first.Identifier.ValueText);
            if (!hasStoredConstants) return null;
            switch (StripParens(expr))
            {
                case IdentifierNameSyntax id:
                    return frame?.Vars.ContainsKey(id.Identifier.ValueText) != true && scope.LookupStoredConstant(id.Identifier.ValueText) is { } constant ? WholeConstant(constant) : null;
                case IdentifierSelectNameSyntax select:
                    return Select(StoredPart(new IdentifierNameSyntax(select.Identifier), scope, frame, depth + 1), select.Selectors);
                case ElementSelectExpressionSyntax element:
                    return Element(StoredPart(element.Left, scope, frame, depth + 1), element.Select);
                case MemberAccessExpressionSyntax member:
                    return Field(StoredPart(member.Left, scope, frame, depth + 1), member.Name.ValueText);
                case ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax package } path:
                {
                    var (name, selects) = path.Right switch
                    {
                        IdentifierNameSyntax id => (id.Identifier.ValueText, default(SyntaxList<ElementSelectSyntax>)),
                        IdentifierSelectNameSyntax select => (select.Identifier.ValueText, select.Selectors),
                        _ => ("", default),
                    };
                    if (name.Length == 0) return null;
                    EnsurePackageElaborated(package.Identifier.ValueText);
                    return pkgStoredConstants.GetValueOrDefault(package.Identifier.ValueText) is { } constants && constants.TryGetValue(name, out var stored)
                        ? selects.Count == 0 ? WholeConstant(stored) : Select(WholeConstant(stored), selects) : null;
                }
                case ScopedNameSyntax { Separator.Kind: TokenKind.Dot } path:
                {
                    var (name, selects) = path.Right switch
                    {
                        IdentifierNameSyntax id => (id.Identifier.ValueText, default(SyntaxList<ElementSelectSyntax>)),
                        IdentifierSelectNameSyntax select => (select.Identifier.ValueText, select.Selectors),
                        _ => ("", default),
                    };
                    var field = name.Length == 0 ? null : Field(StoredPart(path.Left, scope, frame, depth + 1), name);
                    return selects.Count == 0 ? field : Select(field, selects);
                }
                default:
                    return null;
            }

            ConstantPart? Select(ConstantPart? part, SyntaxList<ElementSelectSyntax> selects)
            {
                foreach (var select in selects.Items) part = Element(part, select);
                return part;
            }

            // What a part names itself, if its text is another constant.
            ConstantPart Followed(ConstantPart part)
            {
                var value = SelectedArm(part.Value, part.Scope);
                return value is not AssignmentPatternExpressionSyntax && StoredPart(value, part.Scope, null, depth + 1) is { } other && other.Axes.Length == part.Axes.Length
                    ? part with { Value = other.Value, Scope = other.Scope } : part with { Value = value };
            }

            ConstantPart? Element(ConstantPart? whole, ElementSelectSyntax select)
            {
                if (whole is not { Axes: [var axis, ..] } found || select.Selector is not BitSelectSyntax { Expr: { } index }) return null;
                var part = Followed(found);
                if (part.Value is not AssignmentPatternExpressionSyntax { Pattern: var pattern })
                {
                    // An unpacked concatenation of elements.
                    if (axis.Map || part.Value is not ConcatenationExpressionSyntax list) return null;
                    pattern = new SimpleAssignmentPatternSyntax(list.OpenBrace, list.Expressions, list.CloseBrace);
                }
                string? text = axis.Map ? EvalConstString(index, scope, frame, depth + 1) : null;
                if (text is null && EvalConstBits(index, scope, frame, depth + 1) is null) return null;
                long key = text is null ? EvalConstBits(index, scope, frame, depth + 1)!.Value.ToI64() : 0;
                long position = axis.Bounds is var (left, right) ? left <= right ? key - left : left - key : key;
                if (axis.Bounds is var (first, last) && (position < 0 || position > Math.Abs(first - last))) return null;
                ExpressionSyntax? value = null;
                switch (pattern)
                {
                    case SimpleAssignmentPatternSyntax list when !axis.Map && position >= 0:
                        value = list.Items.Nodes.Skip((int)Math.Min(position, int.MaxValue)).FirstOrDefault();
                        break;
                    case ReplicatedAssignmentPatternSyntax repeat when !axis.Map && position >= 0 && EvalConst(repeat.CountExpr, part.Scope) is { } times:
                    {
                        int group = repeat.Items.Nodes.Count();
                        if (group > 0 && position < (Int128)times * group) value = repeat.Items.Nodes.ElementAt((int)(position % group));
                        break;
                    }
                    case StructuredAssignmentPatternSyntax keyed:
                        foreach (var item in keyed.Items.Nodes)
                        {
                            if (item.Key.Kind == SyntaxKind.DefaultPatternKeyExpression) { value ??= item.Expr; continue; }
                            if (text is not null ? EvalConstString(item.Key, part.Scope) != text : EvalConst(item.Key, part.Scope) != key) continue;
                            value = item.Expr;
                            break;
                        }
                        break;
                }
                return value is null ? null : part with { Value = value, Axes = part.Axes[1..] };
            }

            ConstantPart? Field(ConstantPart? whole, string name)
            {
                if (whole is not { Axes.Length: 0, Record: { } record } found) return null;
                var part = Followed(found);
                if (part.Value is not AssignmentPatternExpressionSyntax { Pattern: var pattern }) return null;
                var members = record.GetFieldList("Members");
                int place = 0;
                while (place < members.Count && members[place].Name != name) place++;
                if (place == members.Count) return null;
                ExpressionSyntax? value = null;
                if (pattern is SimpleAssignmentPatternSyntax list) value = list.Items.Nodes.ElementAtOrDefault(place);
                else if (pattern is StructuredAssignmentPatternSyntax keyed)
                {
                    // A type as the key would need the types of all fields.
                    if (keyed.Items.Nodes.Any(item => item.Key is DataTypeSyntax and not NamedTypeSyntax)) return null;
                    value = (keyed.Items.Nodes.FirstOrDefault(item => item.Key is IdentifierNameSyntax key && key.Identifier.ValueText == name) ??
                        keyed.Items.Nodes.FirstOrDefault(item => item.Key.Kind == SyntaxKind.DefaultPatternKeyExpression))?.Expr;
                }
                if (value is null) return null;
                var type = FieldType(members[place]);
                return new(value, part.Scope, [.. AxesOf(type)], RecordInside(type), type);
            }
        }

        private TypeInfo FieldType(UhdmNode member)
        {
            var type = UnwrapRefTypespec(member.GetFieldRef("Typespec"));
            if (type?.ObjectType != UhdmObjectType.ArrayTypespec) return TypeInfoFromTypespec(type, null);
            var element = TypeInfoFromTypespec(type.GetFieldRef("Elem_typespec"), null);
            int kind = (int)type.GetFieldInt("VpiArrayType");
            if (kind != UhdmVpi.VpiStaticArray) return element with { AliasKind = kind };
            var ranges = type.GetFieldList("Ranges").Select(r => (Bound(r, "Left_expr"), Bound(r, "Right_expr"))).ToArray();
            return element with { AliasKind = kind, AliasDims = ranges };

            static long Bound(UhdmNode range, string side) => ParseConstNodeInt(range.GetFieldRef(side)) ?? 0;
        }

        /// <summary>One number or text of a stored constant with the type of its place.</summary>
        private ConstantPart? StoredLeaf(ExpressionSyntax expr, ScopeContext scope, ConstEvalFrame? frame, int depth) =>
            (hasStoredConstants || expr is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Right: IdentifierSelectNameSyntax }) && expr is IdentifierSelectNameSyntax or ElementSelectExpressionSyntax or MemberAccessExpressionSyntax or ScopedNameSyntax &&
            StoredPart(expr, scope, frame, depth) is { Axes.Length: 0, Record: null } leaf ? leaf : null;

        private ConstBits? StoredBits(ExpressionSyntax expr, ScopeContext scope, ConstEvalFrame? frame, int depth)
        {
            if (StoredLeaf(expr, scope, frame, depth) is not { Type: { Width: > 0 and <= 65536 } type } leaf || UnwrapRefTypespec(type.Typespec) is not { } kind || !IsIntegralTypespec(kind)) return null;
            return EvalConstBits(leaf.Value, leaf.Scope, null, depth + 1, (uint)type.Width) is { } bits ? bits.Resize((uint)type.Width, bits.IsSigned).Resize((uint)type.Width, type.IsSigned) : null;
        }

        private string? StoredText(ExpressionSyntax expr, ScopeContext scope, ConstEvalFrame? frame, int depth) =>
            StoredLeaf(expr, scope, frame, depth) is { Type.VarKind: UhdmObjectType.StringVar } leaf ? EvalConstString(leaf.Value, leaf.Scope, null, depth + 1) : null;

        private double? StoredReal(ExpressionSyntax expr, ScopeContext scope, ConstEvalFrame? frame, int depth)
        {
            if (StoredLeaf(expr, scope, frame, depth) is not { Type.VarKind: UhdmObjectType.RealVar or UhdmObjectType.ShortRealVar } leaf) return null;
            var value = EvalConstReal(leaf.Value, leaf.Scope, depth + 1) ?? EvalConstBits(leaf.Value, leaf.Scope, null, depth + 1)?.ToDouble();
            return leaf.Type.VarKind == UhdmObjectType.ShortRealVar ? (float?)value : value;
        }
    }
}
