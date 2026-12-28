using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Type is null for one lane of a packed vector.
        private readonly record struct PatternLeaf(ExpressionSyntax Value, UhdmNode? Type, long Width);

        private readonly Dictionary<UhdmNode, bool> flatRecords = new(ReferenceEqualityComparer.Instance);

        private static bool IsIntegralTypespec(UhdmNode type) => type.ObjectType is UhdmObjectType.LogicTypespec or UhdmObjectType.BitTypespec or
            UhdmObjectType.ByteTypespec or UhdmObjectType.ShortIntTypespec or UhdmObjectType.IntTypespec or UhdmObjectType.LongIntTypespec or
            UhdmObjectType.IntegerTypespec or UhdmObjectType.TimeTypespec or UhdmObjectType.EnumTypespec;

        // Whether a value of this type is stored as one packed word: every leaf is integral
        // and every array has fixed bounds.
        private bool IsFlatRecord(UhdmNode? type, int depth = 0)
        {
            type = UnwrapRefTypespec(type);
            if (type is null || depth > 32) return false;
            if (IsIntegralTypespec(type)) return true;
            if (flatRecords.TryGetValue(type, out bool known)) return known;
            bool flat = type.ObjectType switch
            {
                UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec => type.GetFieldList("Members") is { Count: > 0 } members &&
                    members.All(m => IsFlatRecord(m.GetFieldRef("Typespec"), depth + 1)),
                UhdmObjectType.ArrayTypespec => type.GetFieldInt("VpiArrayType") == UhdmVpi.VpiStaticArray && type.GetFieldList("Ranges").Count == 1 &&
                    IsFlatRecord(type.GetFieldRef("Elem_typespec"), depth + 1),
                UhdmObjectType.PackedArrayTypespec => true,
                _ => false,
            };
            return flatRecords[type] = flat;
        }

        // An argument, a result or a member that is a queue, a dynamic or an associative array. Only its type says so, a variable is an ArrayVar.
        private static bool HoldsOpenArray(UhdmNode holder) => holder.ObjectType != UhdmObjectType.ArrayVar &&
            (holder.ObjectType == UhdmObjectType.ArrayTypespec ? holder : UnwrapRefTypespec(holder.GetFieldRef("Typespec"))) is
                { ObjectType: UhdmObjectType.ArrayTypespec } type && type.GetFieldInt("VpiArrayType") != UhdmVpi.VpiStaticArray;

        // The type an assignment gives to a pattern on its right-hand side.
        private UhdmNode? RecordTarget(ExpressionSyntax target, ScopeContext scope)
        {
            target = StripParens(target);
            string? name = (target as IdentifierNameSyntax)?.Identifier.ValueText ?? (target as IdentifierSelectNameSyntax)?.Identifier.ValueText;
            if (ContainerElement(target, scope) is var (held, inner))
            {
                if (held.ObjectType == UhdmObjectType.StructTypespec) { if (inner == 0) return held; }
                else return ShapeOf(held) is { Record: { } record } shaped && shaped.Axes.Length == inner ? record : null;
            }
            if (PackedElementRecord(target, scope) is { } packedElement) return packedElement;
            if (name is null) return ResolveMemberTypespec(target, scope) ?? ClassFieldRecord(target, scope) ?? MemberTarget(target, scope, 0) ??
                MemberRecord(target, scope);
            if (scope.LookupDeclType(name) is not { } type) return null;
            var variable = scope.LookupDecl(name);
            bool array = variable is not null && (variable.ObjectType == UhdmObjectType.ArrayVar || HoldsFixedArray(variable) || HoldsOpenArray(variable));
            // A queue, dynamic or associative array has one select for each element.
            if (array && target is IdentifierSelectNameSyntax { Selectors.Count: 1 } one && one.Selectors[0].Selector is BitSelectSyntax &&
                !IsFixedArray(variable!) && !sequenceAxes.ContainsKey(variable!) && scope.LookupArrayDims(name) is null) return RecordOf(type.Typespec);
            bool element = target is IdentifierSelectNameSyntax select && scope.LookupArrayDims(name) is { } shape &&
                select.Selectors.Count == shape.Dims.Length && select.Selectors.Items.All(s => s.Selector is BitSelectSyntax);
            return array == element && (element || type.AliasKind is null) ? UnwrapRefTypespec(type.Typespec) : null;
        }

        // The structure that a variable of another instance, a property or a variable behind a virtual interface holds.
        private UhdmNode? MemberRecord(ExpressionSyntax target, ScopeContext scope) =>
            RecordOf(MemberTypeInfo(target, scope)?.Typespec) ?? HierarchicalElement(target, scope);

        // The structure that one element of an unpacked array in another scope holds, as in bus.requests[1].
        private UhdmNode? HierarchicalElement(ExpressionSyntax target, ScopeContext scope)
        {
            int selects = 0;
            for (; target is ElementSelectExpressionSyntax { Select.Selector: BitSelectSyntax } element; target = StripParens(element.Left)) selects++;
            if (target is ScopedNameSyntax { Right: IdentifierSelectNameSyntax member } path)
            {
                if (!member.Selectors.Items.All(s => s.Selector is BitSelectSyntax)) return null;
                selects += member.Selectors.Count;
                target = WithoutSelects(path);
            }
            return selects > 0 && MemberHome(target, scope) is var (home, name) && home.LookupArrayDims(name)?.Dims.Length == selects &&
                home.LookupDeclType(name) is { } type && PackedRecordAxes(type) == 0 ? RecordOf(type.Typespec) : null;
        }

        // The type of a path through structure members, some of which may be fixed arrays.
        private UhdmNode? MemberTarget(ExpressionSyntax target, ScopeContext scope, int depth)
        {
            target = StripParens(target);
            if (depth > 64) return null;
            switch (target)
            {
                case ElementSelectExpressionSyntax { Select.Selector: BitSelectSyntax } element:
                    return Element(MemberTarget(element.Left, scope, depth + 1));
                case ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierSelectNameSyntax select } path when
                    select.Selectors.Items.All(s => s.Selector is BitSelectSyntax):
                    var type = Member(path.Left, select.Identifier.ValueText);
                    foreach (var _ in select.Selectors.Items) type = Element(type);
                    return type;
                case ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierNameSyntax member } path:
                    return Member(path.Left, member.Identifier.ValueText) ?? ClassFieldRecord(target, scope);
                case MemberAccessExpressionSyntax access:
                    return Member(access.Left, access.Name.ValueText) ?? ClassFieldRecord(target, scope);
                case IdentifierNameSyntax or IdentifierSelectNameSyntax:
                    return RecordTarget(target, scope);
                default:
                    return null;
            }

            UhdmNode? Member(ExpressionSyntax owner, string name) =>
                (MemberTarget(owner, scope, depth + 1) ?? ClassFieldRecord(owner, scope) ?? MemberRecord(owner, scope)) is { ObjectType: UhdmObjectType.StructTypespec } record
                    ? UnwrapRefTypespec(FindStructMemberTypespec(record, name)) : null;
            static UhdmNode? Element(UhdmNode? array) => array?.ObjectType == UhdmObjectType.ArrayTypespec ? UnwrapRefTypespec(array.GetFieldRef("Elem_typespec")) : null;
        }

        // A structure held by a class property, or one element of a property that is an array.
        private UhdmNode? ClassFieldRecord(ExpressionSyntax target, ScopeContext scope)
        {
            if (LookupContainer(target, scope) is { ObjectType: not UhdmObjectType.ArrayVar } field) return RecordOf(field.GetFieldRef("Typespec"));
            var property = target;
            int selects = 0;
            for (; property is ElementSelectExpressionSyntax { Select.Selector: BitSelectSyntax } outer; property = outer.Left) selects++;
            if (property is ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierSelectNameSyntax last } dotted &&
                last.Selectors.Items.All(s => s.Selector is BitSelectSyntax))
            {
                selects += last.Selectors.Count;
                property = new ScopedNameSyntax(dotted.Left, dotted.Separator, new IdentifierNameSyntax(last.Identifier));
            }
            if (selects > 0 && ClassPackedType(property, scope) is var (packed, rank) && selects > rank)
                return UnwrapToStructTypespec(packed.ElemStructTs);
            var (owner, select) = target switch
            {
                ScopedNameSyntax { Right: IdentifierSelectNameSyntax { Selectors.Count: 1 } member } path =>
                    ((ExpressionSyntax)new ScopedNameSyntax(path.Left, path.Separator, new IdentifierNameSyntax(member.Identifier)), member.Selectors[0]),
                ElementSelectExpressionSyntax element => (element.Left, element.Select),
                _ => (null, null),
            };
            return owner is not null && select?.Selector is BitSelectSyntax && LookupContainer(owner, scope) is { ObjectType: UhdmObjectType.ArrayVar } array &&
                !sequenceAxes.ContainsKey(array) && array.GetFieldList("Ranges").Count <= 1 ? ElementRecord(array) : null;
        }

        // An element of a packed array of structs, such as the target of a[i] = '{...}.
        private UhdmNode? PackedElementRecord(ExpressionSyntax target, ScopeContext scope)
        {
            int selects = 0;
            while (true)
            {
                target = StripParens(target);
                if (target is IdentifierSelectNameSyntax named)
                {
                    if (!named.Selectors.Items.All(s => s.Selector is BitSelectSyntax)) return null;
                    selects += named.Selectors.Count;
                    break;
                }
                if (target is ScopedNameSyntax { Right: IdentifierSelectNameSyntax member })
                {
                    if (!member.Selectors.Items.All(s => s.Selector is BitSelectSyntax)) return null;
                    selects += member.Selectors.Count;
                    break;
                }
                if (target is not ElementSelectExpressionSyntax { Select.Selector: BitSelectSyntax } element) break;
                selects++;
                target = element.Left;
            }
            if (selects == 0 || (TypeOfOperand(target, scope)?.Type ?? MemberTypeInfo(target, scope, arrays: true)) is not { } operand ||
                operand.ElemStructTs is not { } record) return null;
            int unpacked = target is IdentifierSelectNameSyntax variable ? scope.LookupArrayDims(variable.Identifier.ValueText)?.Dims.Length ?? 0
                : UnpackedAxes(target, scope);
            return unpacked >= 0 && selects > unpacked && PackedRecordAxes(operand) == selects - unpacked ? record : null;
        }

        private int UnpackedAxes(ExpressionSyntax target, ScopeContext scope)
        {
            var (owner, name) = target switch
            {
                ScopedNameSyntax { Right: IdentifierSelectNameSyntax member } scoped => ((ExpressionSyntax)scoped.Left, member.Identifier.ValueText),
                ScopedNameSyntax { Right: IdentifierNameSyntax member } scoped => (scoped.Left, member.Identifier.ValueText),
                MemberAccessExpressionSyntax access => (access.Left, access.Name.ValueText),
                _ => (null, ""),
            };
            if (owner is null) return -1;
            if (TypeOfMember(owner, name, scope, 0) is { } type) return type.Declarator?.Dimensions.Count ?? 0;
            return MemberHome(target is ScopedNameSyntax path ? WithoutSelects(path) : target, scope) is var (home, signal)
                ? home.LookupArrayDims(signal)?.Dims.Length ?? (home.LookupDecl(signal)?.ObjectType == UhdmObjectType.ArrayVar ? -1 : 0) : -1;
        }

        // How many packed dimensions enclose the struct. The recorded dimensions end with
        // the struct's own bits.
        private static int PackedRecordAxes(in TypeInfo type)
        {
            if (type.ElemStructTs is null || type.PackedDims is not { } axes) return 0;
            long record = TypespecWidth(type.ElemStructTs), width = type.Width;
            for (int i = 0; i < axes.Length; i++)
            {
                width /= Math.Abs(axes[i].Left - axes[i].Right) + 1;
                if (width == record) return i + 1;
            }
            return 0;
        }

        // Whether a target is behind a virtual interface whose interface isn't elaborated yet, as in a class of a package.
        private bool AwaitsInterface(ExpressionSyntax target, ScopeContext scope)
        {
            if (interfacesKnown || referencedVifDefs.Count == 0) return false;
            for (var part = StripParens(target); ;)
            {
                if (part is ElementSelectExpressionSyntax element) { part = StripParens(element.Left); continue; }
                if (part is MemberAccessExpressionSyntax access) part = access.Left;
                else if (part is ScopedNameSyntax { Separator.Kind: TokenKind.Dot } path) part = path.Left;
                else return false;
                if (VirtualInterface(part, scope) is { } view) return !interfaceScopes.ContainsKey(view);
            }
        }

        private UhdmNode LowerAssigned(ExpressionSyntax value, ExpressionSyntax target, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (NeedsShape(value) && AwaitsInterface(target, scope))
            {
                var early = LowerExpr(value, scope, parent, sm);
                lateValues.Add((early, () => (Elements(StripParens(value), parent) ?? EachResult(value, Elements, scope, parent, sm)) ?? LowerAssigned(value, target, scope, parent, sm)));
                return early;

                UhdmNode? Elements(ExpressionSyntax pattern, UhdmNode owner) =>
                    FixedArrayRow(target, scope) is var (row, axes) ? FixedArrayPattern(row, pattern, scope, owner, sm, axes) : null;
            }
            var type = RecordTarget(target, scope);
            // A record that holds strings or handles keeps each of its arrays as an array.
            var owner = StripParens(target) switch
            {
                MemberAccessExpressionSyntax access => access.Left,
                ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierNameSyntax } path => path.Left,
                _ => null,
            };
            if (owner is not null && type is { ObjectType: UhdmObjectType.ArrayTypespec } && StripParens(value) is AssignmentPatternExpressionSyntax pattern &&
                RecordTarget(owner, scope) is { ObjectType: UhdmObjectType.StructTypespec } record && !IsFlatRecord(record) &&
                MixedArrayPattern(pattern, type, 0, scope, parent, sm) is { } elements) return elements;
            var shape = NeedsShape(value) ? ShapeOfTarget(target, scope) ?? (HasSelect(target) ? null : ShapeOf(type)) : null;
            return LowerTyped(value, type, shape, scope, parent, sm);
        }

        private UhdmNode LowerTyped(ExpressionSyntax value, UhdmNode? type, ScopeContext scope, UhdmNode parent, SourceManager sm) =>
            LowerTyped(value, type, NeedsShape(value) ? ShapeOf(type) : null, scope, parent, sm);

        private UhdmNode LowerTyped(ExpressionSyntax value, UhdmNode? type, PackedShape? shape, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (StripParens(value) is AssignmentPatternExpressionSyntax { Type: null } pattern && RecordPattern(pattern, type, scope, parent, sm) is { } typed)
                return typed;
            ShapePatterns(value, shape);
            var target = UnwrapRefTypespec(type);
            if (target is { ObjectType: UhdmObjectType.StructTypespec } record) TypePatterns(value, record, 0, sm);
            return target is { ObjectType: UhdmObjectType.ArrayTypespec } && target.GetFieldInt("VpiArrayType") is UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray
                ? AsSequence(value, () => LowerExpr(value, scope, parent, sm)) : LowerExpr(value, scope, parent, sm);
        }

        // Patterns whose items are the elements of a queue or dynamic array. Without that context an empty
        // pattern is the number zero and a pattern with one item is the item.
        private readonly HashSet<ExpressionSyntax> sequencePatterns = new(ReferenceEqualityComparer.Instance);

        private UhdmNode AsSequence(ExpressionSyntax value, Func<UhdmNode> lower)
        {
            List<ExpressionSyntax> marked = [];
            Mark(value);
            try { return lower(); }
            finally { foreach (var pattern in marked) sequencePatterns.Remove(pattern); }

            void Mark(ExpressionSyntax part)
            {
                part = StripParens(part);
                if (part is ConditionalExpressionSyntax choice)
                {
                    Mark(choice.Left);
                    Mark(choice.Right);
                }
                else if (part is AssignmentPatternExpressionSyntax { Type: null, Pattern: SimpleAssignmentPatternSyntax } && sequencePatterns.Add(part)) marked.Add(part);
            }
        }

        // `c ? '{...} : '{...}` for a whole array: each pattern is lowered as if it were assigned alone. Null when
        // neither result is a pattern that `lower` knows.
        private UhdmNode? EachResult(ExpressionSyntax value, Func<ExpressionSyntax, UhdmNode, UhdmNode?> lower, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (StripParens(value) is not ConditionalExpressionSyntax whole || !Patterned(whole)) return null;
            bool known = false;
            var result = Choose(whole, parent);
            return known ? result : null;

            UhdmNode Choose(ConditionalExpressionSyntax choice, UhdmNode owner)
            {
                var node = db.Create(UhdmObjectType.Operation);
                node.Parent = owner;
                SetLoc(node, choice, sm);
                node.SetInt("VpiOpType", UhdmVpi.VpiConditionOp);
                node.AddListRef("Operands", LowerPredicate(choice.Predicate, scope, node, sm, out var bound));
                if (bound is not null) RejectBoundSelects(choice.Left, bound, sm);
                var left = Result(choice.Left, node);
                if (bound is not null) letArgFrames.RemoveAt(letArgFrames.Count - 1);
                node.AddListRef("Operands", left);
                node.AddListRef("Operands", Result(choice.Right, node));
                return node;
            }

            UhdmNode Result(ExpressionSyntax item, UhdmNode owner)
            {
                if (StripParens(item) is ConditionalExpressionSyntax inner) return Choose(inner, owner);
                var lowered = StripParens(item) is AssignmentPatternExpressionSyntax { Type: null } ? lower(StripParens(item), owner) : null;
                known |= lowered is not null;
                return lowered ?? LowerExpr(item, scope, owner, sm);
            }

            static bool Patterned(ExpressionSyntax item) => StripParens(item) switch
            {
                ConditionalExpressionSyntax choice => Patterned(choice.Left) || Patterned(choice.Right),
                AssignmentPatternExpressionSyntax { Type: null } => true,
                _ => false,
            };
        }

        // Selected rows or a slice of an array whose elements are packed-word records. Without the element type each
        // nested pattern would become a plain concatenation of self-determined items.
        private UhdmNode? RecordElements(ExpressionSyntax target, ExpressionSyntax value, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            target = StripParens(target);
            string? name = (target as IdentifierNameSyntax)?.Identifier.ValueText ?? (target as IdentifierSelectNameSyntax)?.Identifier.ValueText;
            if (name is null || scope.LookupDecl(name) is not { ObjectType: UhdmObjectType.ArrayVar } array ||
                array.GetFieldInt("VpiArrayType") != UhdmVpi.VpiStaticArray || scope.LookupArrayDims(name) is not { } shape) return null;
            var axes = shape.Dims;
            if (target is IdentifierSelectNameSyntax select)
            {
                var selectors = select.Selectors.Items;
                int rows = selectors.TakeWhile(s => s.Selector is BitSelectSyntax).Count();
                if (rows >= axes.Length || selectors.Length > rows + 1) return null;
                axes = axes[rows..];
                if (selectors.Length > rows)
                {
                    if (selectors[rows].Selector is not RangeSelectSyntax range || RecordSlice(axes[0], range, scope) is not { } slice) return null;
                    axes = [slice, .. axes[1..]];
                }
            }
            return RecordElements(name, axes, value, scope, parent, sm);
        }

        private UhdmNode? RecordElements(string name, ArrayDim[] axes, ExpressionSyntax value, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (UnwrapRefTypespec(scope.LookupDeclType(name)?.Typespec) is not { ObjectType: UhdmObjectType.StructTypespec } record || !IsFlatRecord(record)) return null;
            return Build(value, 0, parent);

            UhdmNode? Build(ExpressionSyntax item, int level, UhdmNode owner)
            {
                if (level == axes.Length) return LowerTyped(item, record, scope, owner, sm);
                var axis = axes[level];
                if (axis.Length > 4096 || StripParens(item) is not AssignmentPatternExpressionSyntax { Type: null } pattern) return null;
                List<ExpressionSyntax> items = [];
                switch (pattern.Pattern)
                {
                    case SimpleAssignmentPatternSyntax simple:
                        if (!ExpandPatternItems(simple.Items.Nodes, scope, items, axis.Length)) return null;
                        break;
                    case ReplicatedAssignmentPatternSyntax repeated:
                        if (EvalConst(repeated.CountExpr, scope) is not long times || times < 1 || times * repeated.Items.Count != axis.Length) return null;
                        for (long i = 0; i < times; i++) items.AddRange(repeated.Items.Nodes);
                        break;
                    default: return null;
                }
                if (items.Count != axis.Length) return null;
                var result = db.Create(UhdmObjectType.Operation);
                result.Parent = owner;
                SetLoc(result, pattern, sm);
                result.SetInt("VpiOpType", UhdmVpi.VpiAssignmentPatternOp);
                foreach (var inner in items)
                {
                    if (Build(inner, level + 1, result) is not { } lowered) return null;
                    result.AddListRef("Operands", lowered);
                }
                return result;
            }
        }

        // IEEE 1800-2023 10.9: each item is assigned to its member or element, so it has
        // that width and position whatever the order in the source. Returns null for types
        // and patterns the caller has to lower another way.
        private UhdmNode? RecordPattern(AssignmentPatternExpressionSyntax pattern, UhdmNode? type, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            type = UnwrapRefTypespec(type);
            if (type is not { ObjectType: UhdmObjectType.StructTypespec or UhdmObjectType.ArrayTypespec }) return null;
            if (associativeKeys.ContainsKey(type)) return MapValue(pattern, type, scope, parent, sm);
            if (!IsFlatRecord(type))
                return type.ObjectType == UhdmObjectType.StructTypespec ? MixedRecordPattern(pattern, type, scope, parent, sm)
                    : MixedArrayPattern(pattern, type, 0, scope, parent, sm);
            List<PatternLeaf> leaves = [];
            if (!PlaceItems(pattern, type, false, scope, leaves)) return null;
            var result = db.Create(UhdmObjectType.Operation);
            result.Parent = parent;
            SetLoc(result, pattern, sm);
            result.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
            foreach (var (value, leaf, width) in leaves)
            {
                if (StripParens(value) is IdentifierNameSyntax id && scope.LookupDecl(id.Identifier.ValueText) is { } variable &&
                    variable.ObjectType != UhdmObjectType.ArrayVar && scope.LookupDeclType(id.Identifier.ValueText) is { AliasKind: null, Typespec: { } own } known &&
                    known.Width == width && IsFlatRecord(own))
                {
                    result.AddListRef("Operands", LowerExpr(value, scope, result, sm));
                    continue;
                }
                if (!NeedsShape(value) && (leaf is null || IsIntegralTypespec(leaf)) && EvalConstBits(value, scope, null, 0, (uint)width) is { } bits)
                {
                    var constant = MakeBitsConst(CoerceParamBits(value, bits, ((uint)width, leaf is not null && leaf.GetFieldBool("VpiSigned"))));
                    constant.Parent = result;
                    SetLoc(constant, value, sm);
                    result.AddListRef("Operands", constant);
                    continue;
                }
                var cast = db.Create(UhdmObjectType.Operation);
                cast.Parent = result;
                SetLoc(cast, value, sm);
                cast.SetInt("VpiOpType", UhdmVpi.VpiCastOp);
                cast.SetInt("VpiSize", width);
                cast.AddListRef("Operands", LowerExpr(value, scope, cast, sm));
                result.AddListRef("Operands", cast);
            }
            return result;
        }

        // IEEE 1800-2023 10.9.2: a member without a key of its own takes the value of its
        // type key or the default. A nested record applies those same keys to its members.
        private bool PlaceNested(StructuredAssignmentPatternSyntax pattern, UhdmNode record, ScopeContext scope, List<PatternLeaf> leaves)
        {
            Dictionary<string, ExpressionSyntax> fields = new(StringComparer.Ordinal);
            if (!BindAtomKeys(pattern, record, scope, fields, out var fallback, out _, nested: true)) return false;
            foreach (var member in record.GetFieldList("Members"))
            {
                if (UnwrapRefTypespec(member.GetFieldRef("Typespec")) is not { } inner) return false;
                if (!fields.TryGetValue(member.Name, out var value) && inner.ObjectType == UhdmObjectType.StructTypespec)
                {
                    if (!PlaceNested(pattern, inner, scope, leaves)) return false;
                }
                else if ((value ?? fallback) is not { } chosen || !PlaceItems(chosen, inner, true, scope, leaves)) return false;
            }
            return true;
        }

        // The types and the default of a pattern, for a structure inside the given one.
        private static AssignmentPatternExpressionSyntax WithoutFields(StructuredAssignmentPatternSyntax whole, UhdmNode record, ScopeContext scope) =>
            new(null, new StructuredAssignmentPatternSyntax(whole.OpenBrace, new SeparatedSyntaxList<AssignmentPatternItemSyntax>(
                [.. whole.Items.Nodes.Where(i => i.Key.Kind == SyntaxKind.DefaultPatternKeyExpression || IsTypeKey(i.Key, record, scope))]), whole.CloseBrace));

        // The default of a pattern alone, for a row or structure inside it.
        private static AssignmentPatternExpressionSyntax DefaultOnly(StructuredAssignmentPatternSyntax whole)
        {
            var rest = whole.Items.Nodes.Last(i => i.Key.Kind == SyntaxKind.DefaultPatternKeyExpression);
            return new(null, new StructuredAssignmentPatternSyntax(whole.OpenBrace, new SeparatedSyntaxList<AssignmentPatternItemSyntax>([rest]), whole.CloseBrace));
        }

        // A fixed array of strings, handles or other values without a flat layout. The reader
        // gets one operand for each element of the dimension, from the left bound.
        private UhdmNode? MixedArrayPattern(AssignmentPatternExpressionSyntax pattern, UhdmNode type, int axis, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            const long maxElements = 4096;
            var ranges = type.GetFieldList("Ranges");
            // A dynamic array or queue takes as many elements as the pattern lists.
            bool resizable = type.GetFieldInt("VpiArrayType") is UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray;
            long listed = pattern.Pattern switch
            {
                SimpleAssignmentPatternSyntax list => list.Items.Nodes.Count(),
                ReplicatedAssignmentPatternSyntax repeated when EvalConst(repeated.CountExpr, scope) is long times and > 0 and <= maxElements => times * repeated.Items.Nodes.Count(),
                _ => 0,
            };
            (long Left, long Right) bounds = (0, listed - 1);
            if (pattern.Type is not null || (resizable ? listed is < 1 or > maxElements
                    : type.GetFieldInt("VpiArrayType") != UhdmVpi.VpiStaticArray || axis >= ranges.Count || !TryReadRangeBounds(ranges[axis], out bounds)) ||
                Math.Abs(bounds.Left - bounds.Right) >= maxElements) return null;
            var (left, right) = bounds;
            var values = new ExpressionSyntax?[Math.Abs(left - right) + 1];
            ExpressionSyntax? fallback = null;
            switch (pattern.Pattern)
            {
                case SimpleAssignmentPatternSyntax list when list.Items.Nodes.Count() == values.Length:
                    values = [.. list.Items.Nodes];
                    break;
                case ReplicatedAssignmentPatternSyntax repeated when repeated.Items.Nodes.ToArray() is { Length: > 0 } items &&
                    EvalConst(repeated.CountExpr, scope) is long count && count > 0 && count <= maxElements && count * items.Length == values.Length:
                    for (int i = 0; i < values.Length; i++) values[i] = items[i % items.Length];
                    break;
                case StructuredAssignmentPatternSyntax keyed:
                    foreach (var item in keyed.Items.Nodes)
                    {
                        if (item.Key.Kind == SyntaxKind.DefaultPatternKeyExpression) { fallback = item.Expr; continue; }
                        if (EvalConst(item.Key, scope) is not long key) return null;
                        long at = left <= right ? key - left : left - key;
                        if (at < 0 || at >= values.Length || values[at] is not null) return null;
                        values[at] = item.Expr;
                    }
                    if (fallback is null && values.Contains(null)) return null;
                    break;
                default:
                    return null;
            }
            var result = db.Create(UhdmObjectType.Operation);
            result.Parent = parent;
            SetLoc(result, pattern, sm);
            result.SetInt("VpiOpType", UhdmVpi.VpiAssignmentPatternOp);
            var element = UnwrapRefTypespec(type.GetFieldRef("Elem_typespec"));
            bool last = resizable || axis + 1 == ranges.Count;
            bool nested = !last || element is { ObjectType: UhdmObjectType.ArrayTypespec } || RecordOf(element) is not null;
            foreach (var given in values)
            {
                var value = StripParens(given ?? fallback!);
                // A default reaches every value inside the element.
                if (nested && given is null && value is not AssignmentPatternExpressionSyntax && !(last && HasRecordType(value, element, scope))) value = DefaultOnly((StructuredAssignmentPatternSyntax)pattern.Pattern);
                var inner = value as AssignmentPatternExpressionSyntax;
                var item = inner is not null && (!last || element is { ObjectType: UhdmObjectType.ArrayTypespec })
                    ? MixedArrayPattern(inner, last ? element! : type, last ? 0 : axis + 1, scope, result, sm)
                    : last ? LowerTyped(value, element, scope, result, sm) : null;
                if (item is null) return null;
                result.AddListRef("Operands", item);
            }
            return result;
        }

        private bool HasRecordType(ExpressionSyntax value, UhdmNode? record, ScopeContext scope) =>
            record is not null && TypeOfOperand(value, scope) is { Declarator: null or { Dimensions.Count: 0 } } whole &&
                ReferenceEquals(UnwrapToStructTypespec(whole.Type.Typespec), record);

        private bool PlaceItems(ExpressionSyntax value, UhdmNode type, bool isDefault, ScopeContext scope, List<PatternLeaf> leaves)
        {
            const int maxLeaves = 4096;
            bool isStruct = type.ObjectType == UhdmObjectType.StructTypespec, isArray = type.ObjectType == UhdmObjectType.ArrayTypespec;
            var pattern = StripParens(value) as AssignmentPatternExpressionSyntax;
            if (!isStruct && !isArray || pattern is null && !isDefault)
            {
                if (pattern is { Type: null } && ShapeOf(type) is { } shape)
                {
                    if (leaves.Count >= maxLeaves) return false;
                    patternShapes[pattern] = shape;
                    leaves.Add(new PatternLeaf(value, type, TypespecWidth(type)));
                    return true;
                }
                // A whole array has its own lowering.
                if (pattern is not null || isArray || leaves.Count >= maxLeaves) return false;
                leaves.Add(new PatternLeaf(value, type, TypespecWidth(type)));
                return true;
            }
            var members = isStruct ? type.GetFieldList("Members") : null;
            var axis = isArray ? RangeOf(type) : null;
            if (isArray && axis is null) return false;
            long count = members?.Count ?? Math.Abs(axis!.Value.Left - axis.Value.Right) + 1;
            if (count > maxLeaves) return false;
            var slots = new ExpressionSyntax?[count];
            ExpressionSyntax? fallback = null;
            if (pattern is null)
            {
                // A default that already has the member's type is not applied to its parts.
                if (isStruct && HasRecordType(value, type, scope))
                {
                    leaves.Add(new PatternLeaf(value, type, TypespecWidth(type)));
                    return true;
                }
                fallback = value;
            }
            else if (pattern.Type is not null)
            {
                if (isArray) return false;
                leaves.Add(new PatternLeaf(value, type, TypespecWidth(type)));
                return true;
            }
            else if (pattern.Pattern is SimpleAssignmentPatternSyntax simple)
            {
                List<ExpressionSyntax> items = [];
                if (!ExpandPatternItems(simple.Items.Nodes, scope, items, count) || items.Count != count) return false;
                items.CopyTo(slots!);
            }
            else if (pattern.Pattern is ReplicatedAssignmentPatternSyntax repeated)
            {
                var items = repeated.Items.Nodes.ToArray();
                if (items.Length == 0 || EvalConst(repeated.CountExpr, scope) is not long times || times < 1 || times > count || times * items.Length != count) return false;
                for (int i = 0; i < slots.Length; i++) slots[i] = items[i % items.Length];
            }
            else if (pattern.Pattern is StructuredAssignmentPatternSyntax structured && isStruct)
            {
                Dictionary<string, ExpressionSyntax> fields = new(StringComparer.Ordinal);
                if (!BindAtomKeys(structured, type, scope, fields, out fallback, out _)) return false;
                for (int i = 0; i < slots.Length; i++) slots[i] = fields.GetValueOrDefault(members![i].Name);
            }
            else if (pattern.Pattern is StructuredAssignmentPatternSyntax indexed)
            {
                foreach (var item in indexed.Items.Nodes)
                {
                    if (item.Key.Kind == SyntaxKind.DefaultPatternKeyExpression) fallback = item.Expr;
                    else if (EvalConst(item.Key, scope) is long index && index >= Math.Min(axis!.Value.Left, axis.Value.Right) && index <= Math.Max(axis.Value.Left, axis.Value.Right))
                        slots[Math.Abs(index - axis.Value.Left)] = item.Expr;
                    else return false;
                }
            }
            else return false;
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i] ?? fallback;
                var inner = UnwrapRefTypespec(isStruct ? members![i].GetFieldRef("Typespec") : type.GetFieldRef("Elem_typespec"));
                if (slots[i] is null && isStruct && inner?.ObjectType == UhdmObjectType.StructTypespec &&
                    pattern?.Pattern is StructuredAssignmentPatternSyntax { Items: var keys } outer && keys.Nodes.Any(k => IsTypeKey(k.Key, type, scope)))
                {
                    if (!PlaceNested(outer, inner, scope, leaves)) return false;
                    continue;
                }
                if (slot is null || inner is null || !PlaceItems(slot, inner, slots[i] is null, scope, leaves)) return false;
            }
            return true;
        }

        private static bool IsTypeKey(ExpressionSyntax key, UhdmNode record, ScopeContext scope) => key is IntegerTypeSyntax ||
            key is IdentifierNameSyntax name && !record.GetFieldList("Members").Any(m => m.Name == name.Identifier.ValueText) &&
            scope.LookupTypedef(name.Identifier.ValueText) is not null;

        private static (long Left, long Right)? RangeOf(UhdmNode array)
        {
            static long? Bound(UhdmNode? expr) => expr?.GetFieldString("VpiValue") is { } text && text.IndexOf(':') is >= 0 and var colon &&
                long.TryParse(text.AsSpan(colon + 1), out long value) ? value : null;
            return array.GetFieldList("Ranges") is [var range] && Bound(range.GetFieldRef("Left_expr")) is long left && Bound(range.GetFieldRef("Right_expr")) is long right
                ? (left, right) : null;
        }

        private static UhdmNode? ReturnType(ScopeContext scope)
        {
            for (var current = scope; current is not null; current = current.Parent)
                if (current.ScopeNode?.ObjectType == UhdmObjectType.Function) return current.ScopeNode.GetFieldRef("Return")?.GetFieldRef("Typespec");
            return null;
        }
    }
}
