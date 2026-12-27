using System.Globalization;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    // One unpacked dimension of an array whose elements are arrays of another kind.
    private sealed record NestedAxis(int Kind, (long Left, long Right)? Range, TypeInfo? Key);

    private sealed partial class Impl
    {
        // Arrays that no narrower representation describes. Each dimension is an
        // ArrayVar whose only variable is the element: the next ArrayVar or the leaf.
        private readonly Dictionary<UhdmNode, NestedAxis[]> nestedAxes = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, TypeInfo> nestedLeaves = new(ReferenceEqualityComparer.Instance);

        // Declarator dimensions come first, then the dimensions of the type's own alias (7.4.5).
        private NestedAxis[]? NestedShape(DeclaratorSyntax decl, in TypeInfo type, ScopeContext scope, UhdmNode owner, SourceManager sm)
        {
            if (type.Width < 1 || type.VarKind == UhdmObjectType.NamedEvent ||
                owner.ObjectType is not (UhdmObjectType.ClassDefn or UhdmObjectType.ModuleInst or UhdmObjectType.GenScope or
                    UhdmObjectType.Package or UhdmObjectType.Begin or UhdmObjectType.NamedBegin or
                    UhdmObjectType.Function or UhdmObjectType.Task)) return null;
            List<NestedAxis> axes = [];
            foreach (var dimension in decl.Dimensions.Items)
            {
                if (dimension.Specifier == null) axes.Add(new(UhdmVpi.VpiDynamicArray, null, null));
                else if (dimension.Specifier is QueueDimensionSpecifierSyntax { MaxSizeClause: null }) axes.Add(new(UhdmVpi.VpiQueueArray, null, null));
                else if (AssociativeDomain(dimension, scope, owner, sm) is { } key) axes.Add(new(UhdmVpi.VpiAssocArray, null, key));
                else if (EvalDimRange(dimension, scope, false) is { } range) axes.Add(new(UhdmVpi.VpiStaticArray, range, null));
                else return null;
            }
            switch (type.AliasKind)
            {
                case null: break;
                case UhdmVpi.VpiStaticArray when type.AliasDims is { Length: > 0 } dims:
                    foreach (var range in dims) axes.Add(new(UhdmVpi.VpiStaticArray, range, null));
                    break;
                case UhdmVpi.VpiStaticArray when type.AliasRange is { } range:
                    axes.Add(new(UhdmVpi.VpiStaticArray, range, null));
                    break;
                case UhdmVpi.VpiAssocArray when type.MapAlias is { } map:
                    axes.Add(new(UhdmVpi.VpiAssocArray, null, map.Key));
                    break;
                case UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray when type.AliasRange == null:
                    axes.Add(new(type.AliasKind.Value, null, null));
                    break;
                default: return null;
            }
            if (type.FixedRow is { } row) axes.Add(new(UhdmVpi.VpiStaticArray, row, null));
            return axes.Count >= 2 && axes.Exists(axis => axis.Kind != UhdmVpi.VpiStaticArray) ? [.. axes] : null;
        }

        private UhdmNode EmitNested(UhdmNode array, NestedAxis[] axes, TypeInfo leaf, string name, ScopeContext scope,
            UhdmNode owner, DeclaratorSyntax decl, SourceManager sm)
        {
            leaf.AliasKind = null;
            leaf.AliasRange = null;
            leaf.AliasDims = null;
            leaf.MapAlias = null;
            leaf.FixedRow = null;
            var tag = db.Create(UhdmObjectType.Attribute);
            tag.Parent = array;
            tag.SetString("VpiName", "vfe.nested_array.1");
            tag.SetString("VpiValue", axes.Length.ToString(CultureInfo.InvariantCulture));
            array.AddListRef("Attributes", tag);
            var level = array;
            for (int i = 0; i < axes.Length; i++)
            {
                var axis = axes[i];
                if (i > 0)
                {
                    var row = db.Create(UhdmObjectType.ArrayVar);
                    row.Parent = level;
                    SetLoc(row, decl, sm);
                    level.AddListRef("Variables", row);
                    level = row;
                }
                level.SetInt("VpiArrayType", axis.Kind);
                if (axis.Range is { } range) level.AddListRef("Ranges", MakeRange(range.Left, range.Right, level));
                // Only the last dimension holds the leaf type.
                if (axis.Key is { } key) SetAssociativeType(level, i + 1 == axes.Length ? leaf : leaf with { Typespec = null }, key, key.Typespec!);
            }
            var element = CreateVarNode(leaf, name, level);
            SetLoc(element, decl, sm);
            level.AddListRef("Variables", element);
            nestedAxes[array] = axes;
            nestedLeaves[array] = leaf;
            owner.AddListRef("Variables", array);
            scope.Decls[name] = array;
            NoteEscapedName(decl, array);
            scope.DeclTypes[name] = leaf;
            // Procedural scopes decide themselves when a variable takes its start value.
            if (decl.Initializer?.Expr is { } value && owner.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.GenScope or UhdmObjectType.Package)
                BindArrayValue(array, value, scope, sm);
            return array;
        }

        // A formal argument that is an array of arrays. Its type is declared like a variable of the function,
        // which every reference in the body names. The formal itself keeps the type of the leaf.
        private readonly Dictionary<UhdmNode, UhdmNode> nestedFormals = new(ReferenceEqualityComparer.Instance);

        private TypeInfo? NestedFormal(UhdmNode io, DeclaratorSyntax decl, TypeInfo type, ScopeContext scope, SourceManager sm)
        {
            if (io.Parent is not { } function || NestedShape(decl, type, scope, function, sm) is not { } axes) return null;
            io.SetRef("Typespec", WrapRefTypespec(type.Typespec, io));
            var array = db.Create(UhdmObjectType.ArrayVar);
            array.Parent = function;
            SetLoc(array, decl, sm);
            array.SetString("VpiName", io.Name);
            array.SetString("VpiFullName", scope.HierPath + "." + io.Name);
            var tag = db.Create(UhdmObjectType.Attribute);
            tag.Parent = array;
            tag.SetString("VpiName", "vfe.nested_formal.1");
            array.AddListRef("Attributes", tag);
            EmitNested(array, axes, type, io.Name, scope, function, WithoutInitializer(decl), sm);
            nestedFormals[io] = array;
            if (decl.Initializer?.Expr is { } value)
            {
                formalDefaultAst[io] = (value, scope, sm);
                io.SetRef("Expr", NestedActual(value, array, scope, io, sm));
            }
            return nestedLeaves[array];
        }

        private UhdmNode NestedActual(ExpressionSyntax value, UhdmNode array, ScopeContext scope, UhdmNode owner, SourceManager sm)
        {
            value = OrderedPattern(value, scope, sm);
            TypePatterns(value, ElementType(array), nestedAxes[array].Length, sm);
            return NestedValue(value, array, 0, scope, owner, sm);
        }

        // The value of an array whose first dimensions are selected already. Every pattern keeps its items apart, also a single one,
        // because '{1} is an array with one element and 1 is not.
        private UhdmNode NestedValue(ExpressionSyntax value, UhdmNode array, int selected, ScopeContext scope, UhdmNode owner, SourceManager sm)
        {
            var written = StripParens(value);
            var axes = nestedAxes[array];
            int dimensions = axes.Length - selected;
            if (dimensions > 0 && written is ConcatenationExpressionSyntax list) // The items are elements or arrays of them.
            {
                var parts = Values(UhdmVpi.VpiConcatOp);
                foreach (var item in list.Expressions.Nodes) parts.AddListRef("Operands", NestedValue(item, array, selected + 1, scope, parts, sm));
                return parts;
            }
            if (dimensions > 0 && written is AssignmentPatternExpressionSyntax { Pattern: SimpleAssignmentPatternSyntax simple })
            {
                var items = Values(UhdmVpi.VpiAssignmentPatternOp);
                foreach (var item in simple.Items.Nodes) items.AddListRef("Operands", NestedValue(item, array, selected + 1, scope, items, sm));
                return items;
            }
            if (dimensions > 0 && written is AssignmentPatternExpressionSyntax { Pattern: ReplicatedAssignmentPatternSyntax repeat })
            {
                var repeated = Values(UhdmVpi.VpiMultiConcatOp);
                if (repeat.Items.Count != 1 || EvalConst(repeat.CountExpr, scope) is not (>= 1 and <= int.MaxValue and var count))
                {
                    AddError($"VFE_UNSUPPORTED_ROW_REPEAT {repeated.File}:{repeated.LineNo} expected one row and a positive constant count");
                    return repeated;
                }
                var tag = db.Create(UhdmObjectType.Attribute);
                tag.Parent = repeated;
                tag.SetString("VpiName", "vfe.pattern.repeat_one");
                repeated.AddListRef("Attributes", tag);
                var size = MakeUIntConst(count);
                size.Parent = repeated;
                repeated.AddListRef("Operands", size);
                repeated.AddListRef("Operands", NestedValue(repeat.Items.FirstNode!, array, selected + 1, scope, repeated, sm));
                return repeated;
            }
            if (dimensions > 0 && axes[selected].Range is { } range && Math.Abs(range.Left - range.Right) < MaxActivationArray &&
                written is AssignmentPatternExpressionSyntax { Type: null, Pattern: StructuredAssignmentPatternSyntax } keyed)
            {
                var elements = Values(UhdmVpi.VpiAssignmentPatternOp);
                var fallback = ((StructuredAssignmentPatternSyntax)keyed.Pattern).Items.Nodes.FirstOrDefault(item => item.Key.Kind == SyntaxKind.DefaultPatternKeyExpression)?.Expr;
                foreach (var item in PatternItems(keyed, range, Math.Abs(range.Left - range.Right) + 1, scope, elements) ?? [])
                {
                    // A plain default reaches every value inside a row or a structure.
                    var record = dimensions == 1 ? ElementRecord(array) : null;
                    bool spread = item == fallback && StripParens(item) is not AssignmentPatternExpressionSyntax && (dimensions > 1 || record is not null && !HasRecordType(item, record, scope));
                    var inner = spread ? DefaultOnly((StructuredAssignmentPatternSyntax)keyed.Pattern) : item;
                    elements.AddListRef("Operands", record is not null ? LowerTyped(inner, record, scope, elements, sm) : NestedValue(inner, array, selected + 1, scope, elements, sm));
                }
                return elements;
            }
            if (dimensions > 0 && axes[selected].Key is { } domain &&
                written is AssignmentPatternExpressionSyntax { Type: null, Pattern: StructuredAssignmentPatternSyntax entries })
            {
                // A key and its value in turns, and the default last.
                var map = Values(UhdmVpi.VpiAssignmentPatternOp);
                var record = dimensions == 1 ? ElementRecord(array) : null;
                UhdmNode Entry(ExpressionSyntax item, UhdmNode parent) => record is not null
                    ? LowerTyped(item, record, scope, parent, sm) : NestedValue(item, array, selected + 1, scope, parent, sm);
                HashSet<string> seen = new(StringComparer.Ordinal);
                UhdmNode? fallback = null;
                foreach (var item in entries.Items.Nodes)
                {
                    if (item.Key.Kind == SyntaxKind.DefaultPatternKeyExpression && fallback == null)
                    {
                        fallback = db.Create(UhdmObjectType.TaggedPattern);
                        fallback.Parent = map;
                        SetLoc(fallback, item.Key, sm);
                        fallback.SetString("VpiName", "default");
                        fallback.SetRef("Pattern", Entry(item.Expr, fallback));
                    }
                    else if (item.Key.Kind != SyntaxKind.DefaultPatternKeyExpression &&
                        PatternKey(domain, item.Key, scope, map, sm) is { } key && seen.Add(key.GetFieldString("VpiValue")))
                    {
                        map.AddListRef("Operands", key);
                        map.AddListRef("Operands", Entry(item.Expr, map));
                    }
                    else AddError($"VFE_UNSUPPORTED_MAP_PATTERN {map.File}:{map.LineNo} invalid or duplicate key for {array.Name}");
                }
                if (fallback != null) map.AddListRef("Operands", fallback);
                return map;
            }
            return dimensions > 0 ? AsSequence(value, () => LowerExpr(value, scope, owner, sm)) : LowerExpr(value, scope, owner, sm);

            UhdmNode Values(int kind)
            {
                var values = db.Create(UhdmObjectType.Operation);
                values.Parent = owner;
                SetLoc(values, written, sm);
                values.SetInt("VpiOpType", kind);
                return values;
            }
        }

        private static TypeInfo WithAxes(TypeInfo leaf, ReadOnlySpan<NestedAxis> axes)
        {
            leaf.InnerAxes = axes.Length > 1 ? axes[1..].ToArray() : null;
            leaf.AliasKind = null;
            leaf.AliasRange = null;
            leaf.AliasDims = null;
            leaf.MapAlias = null;
            if (axes.Length == 0) return leaf;
            leaf.AliasKind = axes[0].Kind;
            if (axes[0].Range is { } range)
            {
                leaf.AliasRange = range;
                leaf.AliasDims = [range];
            }
            if (axes[0].Key is { } key) leaf.MapAlias = new AssociativeAlias(key);
            return leaf;
        }

        // The declaration behind an array expression and how many of its dimensions are already selected.
        private (UhdmNode Array, int Selected)? NestedTarget(ExpressionSyntax expression, ScopeContext scope)
        {
            if (nestedAxes.Count == 0) return null;
            expression = StripParens(expression);
            UhdmNode? Member(ExpressionSyntax owner, string name) =>
                ReceiverClass(owner, scope) is { } cls && classEnvironments.TryGetValue(cls, out var environment) ? environment.LookupDecl(name) : null;
            (UhdmNode?, int) found = expression switch
            {
                IdentifierNameSyntax id => (scope.LookupDecl(id.Identifier.ValueText), 0),
                IdentifierSelectNameSyntax select => (scope.LookupDecl(select.Identifier.ValueText), select.Selectors.Count),
                MemberAccessExpressionSyntax access => (Member(access.Left, access.Name.ValueText), 0),
                ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierNameSyntax member } path => (Member(path.Left, member.Identifier.ValueText), 0),
                ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierSelectNameSyntax member } path =>
                    (Member(path.Left, member.Identifier.ValueText), member.Selectors.Count),
                ElementSelectExpressionSyntax element when NestedTarget(element.Left, scope) is { } inner => (inner.Array, inner.Selected + 1),
                _ => (null, 0)
            };
            return found.Item1 is { } array && nestedAxes.TryGetValue(array, out var axes) && found.Item2 < axes.Length ? (array, found.Item2) : null;
        }

        // A row with a type of its own has to have the element type of the array it goes to (7.6).
        private void CheckRowTypes(ExpressionSyntax target, ExpressionSyntax value, ScopeContext scope, UhdmNode owner, SourceManager sm)
        {
            if (NestedTarget(target, scope) is not { } place || !nestedLeaves.TryGetValue(place.Array, out var leaf)) return;
            Visit(value);
            void Visit(ExpressionSyntax part)
            {
                switch (StripParens(part))
                {
                    case AssignmentPatternExpressionSyntax pattern:
                        if (pattern.Type is { } type && ResolveDataType(type, scope, owner, sm) is { AliasKind: not null } row &&
                            (row.VarKind != leaf.VarKind || row.Width != leaf.Width || row.IsSigned != leaf.IsSigned))
                            AddError($"VFE_UNSUPPORTED_ROW_TYPE {owner.File}:{owner.LineNo} incompatible typed pattern for {place.Array.Name}");
                        if (pattern.Pattern is SimpleAssignmentPatternSyntax simple) foreach (var item in simple.Items.Nodes) Visit(item);
                        break;
                    case ConcatenationExpressionSyntax list:
                        foreach (var item in list.Expressions.Nodes) Visit(item);
                        break;
                }
            }
        }

        // The answer of an array query function (20.7) that does not depend on the contents of the array.
        private long? NestedBound(string name, (UhdmNode Array, int Selected) target, long dimension)
        {
            var axes = nestedAxes[target.Array].AsSpan(target.Selected);
            if (name == "$unpacked_dimensions") return axes.Length;
            var leaf = target.Array;
            while (leaf.ObjectType == UhdmObjectType.ArrayVar && leaf.GetFieldList("Variables").FirstOrDefault() is { } inner) leaf = inner;
            // The type node alone can lack the separate packed dimensions.
            var element = nestedLeaves.TryGetValue(target.Array, out var known) && known.PackedDims is { Length: > 0 }
                ? known : TypeInfoFromTypespec(leaf.GetFieldRef("Typespec"), null);
            (long Left, long Right)[] packed = element.PackedDims is { Length: > 0 } ranges ? ranges
                : element.HasExplicitRange ? [(element.Left, element.Right)]
                : element.Width > 1 ? [(element.Width - 1, 0)] : [];
            if (name == "$dimensions") return axes.Length + packed.Length;
            if (dimension > axes.Length)
                return dimension - axes.Length <= packed.Length
                    ? EvalAxisQuery(name, packed[dimension - axes.Length - 1].Left, packed[dimension - axes.Length - 1].Right) : null;
            var axis = axes[(int)dimension - 1];
            if (axis.Range is { } range) return EvalAxisQuery(name, range.Left, range.Right);
            return axis.Kind == UhdmVpi.VpiAssocArray || dimension != 1 ? null : name switch
            {
                "$left" or "$low" => 0,
                "$increment" => -1,
                _ => null
            };
        }

        private UhdmNode? NestedQuery(InvocationExpressionSyntax call, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (nestedAxes.Count == 0 || call.Left is not SystemNameSyntax { SystemIdentifier.ValueText: var name } ||
                name is not ("$left" or "$low" or "$right" or "$high" or "$size" or "$increment" or "$dimensions" or "$unpacked_dimensions") ||
                call.Arguments?.Parameters.FirstNode is not OrderedArgumentSyntax first || UnwrapPropExpr(first.Expr) is not { } receiver ||
                NestedTarget(receiver, scope) is not { } target) return null;
            var arguments = call.Arguments.Parameters.Nodes.ToArray();
            bool count = name is "$dimensions" or "$unpacked_dimensions";
            if (arguments.Length == 1 || arguments.Length == 2 && !count)
            {
                if (EvalConst(call, scope) is long value)
                {
                    var constant = MakeUIntConst(value, 32, true);
                    constant.Parent = parent;
                    SetLoc(constant, call, sm);
                    return constant;
                }
                var axis = nestedAxes[target.Array][target.Selected];
                if (axis.Range == null && (name == "$size" || name is "$high" or "$right" && axis.Kind != UhdmVpi.VpiAssocArray) &&
                    (arguments.Length == 1 || arguments[1] is OrderedArgumentSyntax dimension && EvalConst(UnwrapPropExpr(dimension.Expr), scope) == 1))
                    return LiveSize(name, owner => LowerExpr(receiver, scope, owner, sm), call, parent, sm);
            }
            var invalid = db.Create(UhdmObjectType.UnsupportedExpr);
            invalid.Parent = parent;
            SetLoc(invalid, call, sm);
            AddError($"VFE_SEQUENCE_QUERY {invalid.File}:{invalid.LineNo} expected a supported constant dimension for {name}");
            return invalid;
        }

        // foreach over the remaining dimensions of a nested array. Every bound and key is read from
        // the current row, so rows of different sizes and changes made by the body are seen.
        private UhdmNode? NestedLoop(ForeachLoopStatementSyntax loop, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (NestedTarget(loop.LoopList.ArrayName, scope) is not { } target) return null;
            var axes = nestedAxes[target.Array][target.Selected..];
            var names = loop.LoopList.LoopVariables.Nodes.ToList();
            while (names.Count > 0 && names[^1] is EmptyIdentifierNameSyntax) names.RemoveAt(names.Count - 1);
            if (names.Count == 0 || names.Count > axes.Length || !names.All(name => name is IdentifierNameSyntax) ||
                names.Select(name => ExtractNameText(name)).Distinct(StringComparer.Ordinal).Count() != names.Count)
            {
                var invalid = db.Create(UhdmObjectType.UnsupportedStmt);
                invalid.Parent = parent;
                SetLoc(invalid, loop, sm);
                AddError($"VFE_UNSUPPORTED_FOREACH {invalid.File}:{invalid.LineNo} expected one distinct variable for each leading dimension");
                return invalid;
            }
            UhdmNode storageOwner = parent;
            for (var context = scope; context != null; context = context.Parent)
                if (context.ScopeNode?.ObjectType == UhdmObjectType.ModuleInst)
                {
                    storageOwner = context.ScopeNode;
                    break;
                }
            UhdmNode? exitFlag = null;
            return Level(0, scope, parent, owner => LowerExpr(loop.LoopList.ArrayName, scope, owner, sm));

            UhdmNode Level(int level, ScopeContext context, UhdmNode outer, Func<UhdmNode, UhdmNode> receiver)
            {
                var axis = axes[level];
                string name = ExtractNameText(names[level]);
                var node = db.Create(UhdmObjectType.ForStmt);
                node.Parent = outer;
                SetLoc(node, loop, sm);
                if (level == 0) AttachBlockName(node, loop);
                var inside = new ScopeContext { ScopeNode = node, Parent = context, HierPath = context.HierPath, AutomaticLocals = context.AutomaticLocals };
                var intType = IntType(node);
                UhdmNode Hidden(TypeInfo type, string visible)
                {
                    bool onModule = storageOwner.ObjectType == UhdmObjectType.ModuleInst;
                    var variable = EmitSignalDecl(inside, onModule ? storageOwner : node, visible, type, false, null, true, sm);
                    if (onModule)
                    {
                        // One module can hold several loops whose variables share a name.
                        foreachStorage.Add(variable);
                        variable.SetString("VpiName", FormattableString.Invariant($"$vfe$foreach${foreachStorage.Count}${visible}"));
                    }
                    SetLoc(variable, names[level], sm);
                    return variable;
                }
                UhdmNode Use(UhdmNode variable, UhdmNode owner) => MakeRefObj(variable.Name, variable, owner);
                UhdmNode Call(string method, UhdmNode owner)
                {
                    var call = db.Create(UhdmObjectType.MethodFuncCall);
                    call.Parent = owner;
                    SetLoc(call, loop, sm);
                    call.SetString("VpiName", method);
                    call.SetRef("Prefix", receiver(call));
                    return call;
                }
                void Store(string list, string single, UhdmNode variable, Func<UhdmNode, UhdmNode> value)
                {
                    var write = db.Create(UhdmObjectType.Assignment);
                    write.Parent = node;
                    write.SetBool("VpiBlocking", true);
                    write.SetRef("Lhs", Use(variable, write));
                    var right = value(write);
                    right.Parent = write;
                    write.SetRef("Rhs", right);
                    node.AddListRef(list, write);
                    node.SetRef(single, write);
                }
                UhdmNode Binary(int op, UhdmNode owner, Func<UhdmNode, UhdmNode> left, Func<UhdmNode, UhdmNode> right)
                {
                    var operation = db.Create(UhdmObjectType.Operation);
                    operation.Parent = owner;
                    SetLoc(operation, loop, sm);
                    operation.SetInt("VpiOpType", op);
                    foreach (var build in new[] { left, right })
                    {
                        var operand = build(operation);
                        operand.Parent = operation;
                        operation.AddListRef("Operands", operand);
                    }
                    return operation;
                }
                UhdmNode Number(long value, UhdmNode owner)
                {
                    var constant = MakeUIntConst(value, 32, true);
                    constant.Parent = owner;
                    return constant;
                }

                UhdmNode index;
                if (axis.Kind == UhdmVpi.VpiAssocArray)
                {
                    index = Hidden(axis.Key!.Value, name);
                    var valid = Hidden(intType, "$foreach_valid");
                    UhdmNode Step(string method, UhdmNode owner)
                    {
                        var call = Call(method, owner);
                        call.AddListRef("Tf_call_args", Use(index, call));
                        return call;
                    }
                    Store("VpiForInitStmts", "VpiForInitStmt", valid, owner => Step("first", owner));
                    node.SetRef("VpiCondition", Use(valid, node));
                    Store("VpiForIncStmts", "VpiForIncStmt", valid, owner => Step("next", owner));
                }
                else
                {
                    index = Hidden(intType, name);
                    long left = axis.Range?.Left ?? 0, right = axis.Range?.Right ?? 0;
                    bool up = axis.Range == null || left <= right;
                    Store("VpiForInitStmts", "VpiForInitStmt", index, owner => Number(left, owner));
                    node.SetRef("VpiCondition", axis.Range == null
                        ? Binary(UhdmVpi.VpiLtOp, node, owner => Use(index, owner), owner => Call("size", owner))
                        : Binary(UhdmVpi.VpiNeqOp, node, owner => Use(index, owner), owner => Number(unchecked((int)(right + (up ? 1 : -1))), owner)));
                    Store("VpiForIncStmts", "VpiForIncStmt", index, write =>
                        Binary(up ? UhdmVpi.VpiAddOp : UhdmVpi.VpiSubOp, write, owner => Use(index, owner), owner => Number(1, owner)));
                }

                if (level + 1 == names.Count)
                {
                    if (names.Count > 1)
                        foreachExits[node] = () => exitFlag ??= Hidden(intType, "$foreach_exit");
                    try
                    {
                        if (LowerStmt(loop.Statement, inside, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    }
                    finally { foreachExits.Remove(node); }
                    return node;
                }
                var child = Level(level + 1, inside, node, owner =>
                {
                    var row = db.Create(UhdmObjectType.BitSelect);
                    row.Parent = owner;
                    SetLoc(row, loop, sm);
                    var container = receiver(row);
                    row.SetString("VpiName", container.ObjectType == UhdmObjectType.RefObj ? container.Name : string.Empty);
                    row.SetRef("Actual_group", container.ObjectType == UhdmObjectType.RefObj ? container.GetFieldRef("Actual_group") ?? container : container);
                    row.SetRef("VpiIndex", Use(index, row));
                    return row;
                });
                if (exitFlag == null)
                {
                    node.SetRef("VpiStmt", child);
                    return node;
                }
                // A break leaves every dimension of the source loop.
                if (level == 0) node.AddListRef("VpiForInitStmts", SetForeachExit(node, exitFlag, 0));
                var block = db.Create(UhdmObjectType.Begin);
                block.Parent = node;
                node.SetRef("VpiStmt", block);
                child.Parent = block;
                block.AddListRef("Stmts", child);
                var check = db.Create(UhdmObjectType.IfStmt);
                check.Parent = block;
                block.AddListRef("Stmts", check);
                check.SetRef("VpiCondition", MakeRefObj(exitFlag.Name, exitFlag, check));
                var leave = db.Create(UhdmObjectType.BreakStmt);
                leave.Parent = check;
                check.SetRef("VpiStmt", leave);
                return node;
            }
        }

        private TypeInfo IntType(UhdmNode owner)
        {
            var type = db.Create(UhdmObjectType.IntTypespec);
            type.Parent = owner;
            type.SetBool("VpiSigned", true);
            return new TypeInfo { Typespec = type, Width = 32, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.IntVar };
        }
    }
}
