using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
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

        // The type an assignment gives to a pattern on its right-hand side.
        private UhdmNode? RecordTarget(ExpressionSyntax target, ScopeContext scope)
        {
            target = StripParens(target);
            string? name = (target as IdentifierNameSyntax)?.Identifier.ValueText ?? (target as IdentifierSelectNameSyntax)?.Identifier.ValueText;
            if (name is null) return ResolveMemberTypespec(target, scope);
            if (scope.LookupDeclType(name) is not { } type) return null;
            bool array = scope.LookupDecl(name)?.ObjectType == UhdmObjectType.ArrayVar;
            if (target is IdentifierSelectNameSyntax { Selectors: { Count: 1 } only } && only.Items[0].Selector is BitSelectSyntax &&
                ElementRecord(new IdentifierNameSyntax(((IdentifierSelectNameSyntax)target).Identifier), scope) is { } record) return record;
            bool element = target is IdentifierSelectNameSyntax select && scope.LookupArrayDims(name) is { } shape &&
                select.Selectors.Count == shape.Dims.Length && select.Selectors.Items.All(s => s.Selector is BitSelectSyntax);
            return array == element && (element || type.AliasKind is null) ? UnwrapRefTypespec(type.Typespec) : null;
        }

        // The record held by each element of a dynamic array, queue or associative array.
        private UhdmNode? ElementRecord(ExpressionSyntax container, ScopeContext scope) =>
            StripParens(container) is IdentifierNameSyntax { Identifier.ValueText: var name } &&
            scope.LookupDecl(name) is { ObjectType: UhdmObjectType.ArrayVar } variable && scope.LookupArrayDims(name) is null &&
            variable.GetFieldInt("VpiArrayType") is UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray or UhdmVpi.VpiAssocArray &&
            !sequenceAxes.ContainsKey(variable)
                ? ResolveExprStructTypespec(container, scope) : null;

        private UhdmNode LowerTyped(ExpressionSyntax value, UhdmNode? type, ScopeContext scope, UhdmNode parent, SourceManager sm) =>
            StripParens(value) is AssignmentPatternExpressionSyntax { Type: null } pattern && RecordPattern(pattern, type, scope, parent, sm) is { } typed
                ? typed : LowerExpr(value, scope, parent, sm);

        // IEEE 1800-2023 10.9: each item is assigned to its member or element, so it has
        // that width and position whatever the order in the source. Returns null for types
        // and patterns the caller has to lower another way.
        private UhdmNode? RecordPattern(AssignmentPatternExpressionSyntax pattern, UhdmNode? type, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            type = UnwrapRefTypespec(type);
            if (type is not { ObjectType: UhdmObjectType.StructTypespec or UhdmObjectType.ArrayTypespec } || !IsFlatRecord(type)) return null;
            List<(ExpressionSyntax Value, UhdmNode Type)> leaves = [];
            if (!PlaceItems(pattern, type, false, scope, leaves)) return null;
            var result = db.Create(UhdmObjectType.Operation);
            result.Parent = parent;
            SetLoc(result, pattern, sm);
            result.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
            foreach (var (value, leaf) in leaves)
            {
                long width = TypespecWidth(leaf);
                if (StripParens(value) is IdentifierNameSyntax id && scope.LookupDecl(id.Identifier.ValueText) is { } variable &&
                    variable.ObjectType != UhdmObjectType.ArrayVar && scope.LookupDeclType(id.Identifier.ValueText) is { AliasKind: null, Typespec: { } own } known &&
                    known.Width == width && IsFlatRecord(own))
                {
                    result.AddListRef("Operands", LowerExpr(value, scope, result, sm));
                    continue;
                }
                if (IsIntegralTypespec(leaf) && EvalConstBits(value, scope, null, 0, (uint)width) is { } bits)
                {
                    var constant = MakeBitsConst(CoerceParamBits(value, bits, ((uint)width, leaf.GetFieldBool("VpiSigned"))));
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

        private bool PlaceItems(ExpressionSyntax value, UhdmNode type, bool isDefault, ScopeContext scope, List<(ExpressionSyntax, UhdmNode)> leaves)
        {
            const int maxLeaves = 4096;
            bool isStruct = type.ObjectType == UhdmObjectType.StructTypespec, isArray = type.ObjectType == UhdmObjectType.ArrayTypespec;
            var pattern = StripParens(value) as AssignmentPatternExpressionSyntax;
            if (!isStruct && !isArray || pattern is null && !isDefault)
            {
                // A pattern for a packed vector, or a whole array, has its own lowering.
                if (pattern is not null || isArray || leaves.Count >= maxLeaves) return false;
                leaves.Add((value, type));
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
                if (isStruct && TypeOfOperand(value, scope) is { Declarator: null or { Dimensions.Count: 0 } } whole &&
                    ReferenceEquals(UnwrapToStructTypespec(whole.Type.Typespec), type))
                {
                    leaves.Add((value, type));
                    return true;
                }
                fallback = value;
            }
            else if (pattern.Type is not null)
            {
                if (isArray) return false;
                leaves.Add((value, type));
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
                if (slot is null || inner is null || !PlaceItems(slot, inner, slots[i] is null, scope, leaves)) return false;
            }
            return true;
        }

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
