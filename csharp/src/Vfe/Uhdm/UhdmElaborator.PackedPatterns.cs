using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // The packed dimensions that a pattern fills, outermost first. Record is the packed
        // structure inside them, if the elements are structures.
        private sealed record PackedShape((long Left, long Right)[] Axes, UhdmNode? Record);

        // Patterns whose vector type comes from an assignment, a declaration, an argument or a port.
        // Without it '{default: 1'b1} would be a single bit instead of one bit for each position.
        private readonly Dictionary<AssignmentPatternExpressionSyntax, PackedShape> patternShapes = new(ReferenceEqualityComparer.Instance);

        private static bool NeedsShape(ExpressionSyntax value) =>
            StripParens(value) is AssignmentPatternExpressionSyntax { Type: null } or ConditionalExpressionSyntax;

        private void ShapePatterns(ExpressionSyntax value, PackedShape? shape)
        {
            value = StripParens(value);
            if (value is ConditionalExpressionSyntax choice)
            {
                ShapePatterns(choice.Left, shape);
                ShapePatterns(choice.Right, shape);
            }
            else if (value is AssignmentPatternExpressionSyntax { Type: null } pattern)
            {
                // Another instance of the same source may have given the pattern a shape.
                if (shape is null) patternShapes.Remove(pattern);
                else patternShapes[pattern] = shape;
            }
        }

        private static bool HasSelect(ExpressionSyntax target) =>
            StripParens(target) is ElementSelectExpressionSyntax or IdentifierSelectNameSyntax or ScopedNameSyntax { Right: IdentifierSelectNameSyntax };

        private PackedShape? ShapeOf(in TypeInfo type, int selected = 0)
        {
            if (type.AliasKind is not null || type.AliasDims is not null || type.VarKind is not (UhdmObjectType.LogicVar or UhdmObjectType.BitVar) ||
                type.Width is < 2 or > 65536 || UnwrapRefTypespec(type.Typespec)?.ObjectType is UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec) return null;
            var axes = type.PackedDims ?? (type.HasExplicitRange ? [(type.Left, type.Right)] : null);
            return axes is null ? null : MakeShape(axes, type.ElemStructTs, type.Width, selected);
        }

        private PackedShape? ShapeOf(UhdmNode? type)
        {
            type = UnwrapRefTypespec(type);
            if (type is null || type.ObjectType is UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec) return null;
            long width = TypespecWidth(type);
            if (width is < 2 or > 65536) return null;
            var axes = packedDimsByTs.GetValueOrDefault(type) ?? shiftedAxisByTs.GetValueOrDefault(type) ??
                (type.ObjectType is UhdmObjectType.LogicTypespec or UhdmObjectType.BitTypespec ? [(width - 1, 0L)] : null);
            return axes is null ? null : MakeShape(axes, elemStructTsByTs.GetValueOrDefault(type), width, 0);
        }

        private static PackedShape? MakeShape((long Left, long Right)[] axes, UhdmNode? record, long width, int selected)
        {
            if (record is not null)
            {
                // The recorded dimensions can end with the structure's own bits.
                int count = PackedRecordAxes(new TypeInfo { ElemStructTs = record, PackedDims = axes, Width = width });
                if (count == 0) return null;
                axes = axes[..count];
            }
            return selected < axes.Length && axes.Length <= 32 ? new PackedShape(axes[selected..], record) : null;
        }

        // An element of a queue, dynamic array or map: its type, and how many packed dimensions the target selects inside it.
        private (UhdmNode Type, int Selected)? ContainerElement(ExpressionSyntax target, ScopeContext scope)
        {
            int selects = 0;
            for (target = StripParens(target); target is ElementSelectExpressionSyntax { Select.Selector: BitSelectSyntax } element; target = StripParens(element.Left)) selects++;
            SyntaxList<ElementSelectSyntax>? inside = null;
            if (target is IdentifierSelectNameSyntax named) (inside, target) = (named.Selectors, new IdentifierNameSyntax(named.Identifier));
            else if (target is ScopedNameSyntax { Right: IdentifierSelectNameSyntax member } path)
                (inside, target) = (member.Selectors, new ScopedNameSyntax(path.Left, path.Separator, new IdentifierNameSyntax(member.Identifier)));
            if (inside is { } listed)
            {
                if (!listed.Items.All(s => s.Selector is BitSelectSyntax)) return null;
                selects += listed.Count;
            }
            if (selects == 0) return null;
            var array = target is IdentifierNameSyntax id ? scope.LookupDecl(id.Identifier.ValueText) : LookupContainer(target, scope);
            if (array is null) return null;
            int axes = nestedAxes.TryGetValue(array, out var nested) ? nested.Length : sequenceAxes.ContainsKey(array) || pairedKeys.ContainsKey(array) ? 2 :
                sequenceFormals.Contains(array) || HoldsOpenArray(array) || array.ObjectType == UhdmObjectType.ArrayVar && !IsFixedArray(array) && !stringAxes.ContainsKey(array) ? 1 : 0;
            return axes > 0 && selects >= axes && ElementType(array) is { } type ? (type, selects - axes) : null;
        }

        // The shape of the variable, element or member that an assignment writes, or of the array that holds it.
        private PackedShape? ShapeOfTarget(ExpressionSyntax target, ScopeContext scope, bool holder = false)
        {
            if (!holder && ContainerElement(target, scope) is var (container, inner))
                return ShapeOf(container) is { } held && inner < held.Axes.Length ? held with { Axes = held.Axes[inner..] } : null;
            List<ElementSelectSyntax> selects = [];
            target = StripParens(target);
            while (target is ElementSelectExpressionSyntax element)
            {
                selects.Insert(0, element.Select);
                target = StripParens(element.Left);
            }
            selects.InsertRange(0, target switch
            {
                IdentifierSelectNameSyntax named => named.Selectors.Items,
                ScopedNameSyntax { Right: IdentifierSelectNameSyntax member } => member.Selectors.Items,
                _ => []
            });
            if (holder)
            {
                if (selects is not [.., { Selector: BitSelectSyntax }]) return null;
                selects.RemoveAt(selects.Count - 1);
            }
            if ((TypeOfOperand(target, scope)?.Type ?? MemberTypeInfo(target, scope, arrays: true)) is not { } type) return null;
            string? name = (target as IdentifierNameSyntax)?.Identifier.ValueText ?? (target as IdentifierSelectNameSyntax)?.Identifier.ValueText;
            if (name is not null && scope.LookupArrayDims(name) is not null) type = ElementOf(type);
            int unpacked;
            if (name is null) unpacked = UnpackedAxes(target, scope);
            else if (scope.LookupArrayDims(name) is { } shape) unpacked = shape.Dims.Length;
            else unpacked = scope.LookupDecl(name) is { } held && (held.ObjectType is UhdmObjectType.ArrayVar or UhdmObjectType.ArrayNet || HoldsOpenArray(held)) ? -1 : 0;
            if (unpacked < 0 || selects.Count < unpacked) return null;
            // A part select at the end keeps its dimension, with fewer elements.
            var part = selects.Count > unpacked ? selects[^1].Selector as RangeSelectSyntax : null;
            int elements = selects.Count - (part is null ? 0 : 1);
            for (int i = 0; i < elements; i++)
                if (selects[i].Selector is not BitSelectSyntax) return null;
            var whole = ShapeOf(type, elements - unpacked);
            if (part is null || whole is null) return whole;
            if (EvalConst(part.Right, scope) is not { } right) return null;
            (long, long) range;
            if (part.Kind == SyntaxKind.SimpleRangeSelect)
            {
                if (EvalConst(part.Left, scope) is not { } left) return null;
                range = (left, right);
            }
            else if (right is > 0 and <= 65536) range = (right - 1, 0);
            else return null;
            return whole with { Axes = [range, .. whole.Axes.AsSpan(1)] };
        }

        // IEEE 1800-2023 10.9.1: each item is assigned to one element, so it takes the element's
        // width. Returns null for a pattern that doesn't fill the shape.
        private UhdmNode? PackedPattern(AssignmentPatternExpressionSyntax root, PackedShape shape, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            long width = shape.Record is null ? 1 : TypespecWidth(shape.Record);
            foreach (var (left, right) in shape.Axes) width *= Math.Abs(left - right) + 1;
            List<(ExpressionSyntax Value, long Width)> leaves = [];

            bool Visit(AssignmentPatternExpressionSyntax pattern, int depth, long bits)
            {
                if (depth == shape.Axes.Length)
                {
                    List<PatternLeaf> fields = [];
                    if (shape.Record is null || !PlaceItems(pattern, shape.Record, false, scope, fields)) return false;
                    foreach (var field in fields) leaves.Add((field.Value, field.Width));
                    return true;
                }
                var axis = shape.Axes[depth];
                long count = Math.Abs(axis.Left - axis.Right) + 1;
                if (count > 65536 || bits % count != 0 || PatternItems(pattern, axis, count, scope, parent) is not { } items) return false;
                long lane = bits / count;
                foreach (var item in items)
                {
                    if (StripParens(item) is AssignmentPatternExpressionSyntax { Type: null } nested)
                    {
                        if (!Visit(nested, depth + 1, lane)) return false;
                        continue;
                    }
                    if (NeedsShape(item)) ShapePatterns(item, depth + 1 >= shape.Axes.Length ? null : new PackedShape(shape.Axes[(depth + 1)..], shape.Record));
                    leaves.Add((item, lane));
                }
                return true;
            }

            return Visit(root, 0, width) ? PatternOperands(root, leaves, false, scope, parent, sm) : null;
        }

        // One expression for each position of the dimension, from left to right.
        private ExpressionSyntax[]? PatternItems(AssignmentPatternExpressionSyntax pattern, (long Left, long Right) axis, long count, ScopeContext scope,
            UhdmNode parent)
        {
            var items = new ExpressionSyntax?[count];
            ExpressionSyntax[]? Invalid(string reason)
            {
                AddError($"VFE_PACKED_PATTERN {parent.File}:{parent.LineNo} {reason}");
                return null;
            }
            switch (pattern.Pattern)
            {
                case SimpleAssignmentPatternSyntax list:
                {
                    List<ExpressionSyntax> expanded = [];
                    return ExpandPatternItems(list.Items.Nodes, scope, expanded, count) && expanded.Count == count ? [.. expanded] : Invalid("wrong item count");
                }
                case ReplicatedAssignmentPatternSyntax repeat when EvalConst(repeat.CountExpr, scope) is long times && times > 0:
                {
                    ExpressionSyntax[] group = [.. repeat.Items.Nodes];
                    if (group.Length == 0 || times > count || times * group.Length != count) return Invalid("wrong item count");
                    for (int i = 0; i < items.Length; i++) items[i] = group[i % group.Length];
                    break;
                }
                case StructuredAssignmentPatternSyntax keyed:
                {
                    ExpressionSyntax? fallback = null;
                    foreach (var item in keyed.Items.Nodes)
                    {
                        if (item.Key.Kind == SyntaxKind.DefaultPatternKeyExpression)
                        {
                            if (fallback is not null) return Invalid("duplicate default");
                            fallback = item.Expr;
                            continue;
                        }
                        if (EvalConst(item.Key, scope) is not { } index) return null;
                        long position = axis.Left <= axis.Right ? index - axis.Left : axis.Left - index;
                        if (position < 0 || position >= count || items[position] is not null) return Invalid("duplicate or out-of-range key");
                        items[position] = item.Expr;
                    }
                    for (int i = 0; i < items.Length; i++) items[i] ??= fallback;
                    break;
                }
                default: return null;
            }
            return Array.IndexOf(items, null) < 0 ? items! : Invalid("missing key");
        }

        // A port takes its value as in an assignment to the port's variable or net.
        private UhdmNode PortValue(ExpressionSyntax value, ScopeContext scope, UhdmNode port, SourceManager sm) =>
            NeedsShape(value) && port.One(UhdmVpi.VpiLowConn)?.GetFieldRef("Actual_group") is { } inner
                ? NetValue(value, inner, scope, port, sm) : LowerExpr(value, scope, port, sm);

        private UhdmNode NetValue(ExpressionSyntax value, UhdmNode target, ScopeContext scope, UhdmNode parent, SourceManager sm) =>
            NeedsShape(value) && target.ObjectType is not (UhdmObjectType.ArrayVar or UhdmObjectType.ArrayNet)
                ? LowerTyped(value, target.GetFieldRef("Typespec"), scope, parent, sm)
                : FixedArrayPattern(target, value, scope, parent, sm) ?? LowerExpr(value, scope, parent, sm);
    }
}
