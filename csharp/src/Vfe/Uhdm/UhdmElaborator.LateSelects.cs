using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

// Selects of variables in instances that are elaborated later, such as `dut2.table[1][2]` in `dut1`, or in another top.
// Only their declaration says how many dimensions there are, so these expressions are lowered again at the end.
public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        private readonly List<(UhdmNode Early, ExpressionSyntax Syntax, ScopeContext Scope, UhdmNode Parent, SourceManager Source,
            Dictionary<string, SyntaxNode>[] Arguments, int Depth)> lateSelects = [];
        private readonly List<(ExpressionSyntax Target, ScopeContext Scope, SourceManager Source, Action Reject)> lateTargets = [];   // of streaming operators
        private ExpressionSyntax? registering;
        private bool allInstancesKnown;

        private ScopeContext? InstanceNamed(string name, ScopeContext scope) =>
            scope.LookupInstanceScope(name) ??
            (scope.LookupDecl(name) is null
                ? topScopes.GetValueOrDefault(name.StartsWith("$root.", StringComparison.Ordinal) ? name["$root.".Length..] : name) : null);

        // `a.b[4].c` of `a.b[4].c[1][2].field[3]` where b is an array of blocks or instances. Null when nothing is selected from a name.
        private ExpressionSyntax? SelectedName(ExpressionSyntax? expr, ScopeContext scope)
        {
            ExpressionSyntax? selected = null;
            while (true)
                switch (expr)
                {
                    case ElementSelectExpressionSyntax element when !CollectDottedPartsEval(element, scope, []): selected = expr = element.Left; break;
                    case MemberAccessExpressionSyntax member: expr = member.Left; break;
                    default: return selected;
                }
        }

        // Whether an expression selects from a name that no elaborated scope declares yet.
        private bool AwaitsInstance(ExpressionSyntax expr, ScopeContext scope)
        {
            return registering != expr && SelectedName(expr, scope) is { } receiver && NamesLaterVariable(receiver, scope);
        }

        // Whether a dotted name is a variable of an interface or an instance that hasn't been elaborated yet.
        private bool NamesLaterVariable(ExpressionSyntax receiver, ScopeContext scope)
        {
            if (allInstancesKnown || receiver is not (MemberAccessExpressionSyntax or ScopedNameSyntax { Separator.Kind: TokenKind.Dot })) return false;
            if (AwaitsClockedSignal(receiver, scope)) return true;
            List<string> path = [];
            if (!CollectDottedPartsEval(receiver, scope, path) || path.Count < 2 ||
                scope.LookupDecl(path[0]) is not null || scope.LookupDecl(string.Join('.', path)) is not null ||
                scope.LookupBinding(path[0]) is not null) return false;
            var owner = InstanceNamed(path[0], scope);
            for (int i = 1; owner is not null && i < path.Count - 1; i++) owner = owner.ArrayChild(path[i]);
            return owner is null || !owner.Decls.ContainsKey(path[^1]);
        }

        // Whether an expression is a packed variable of another instance, or a part of one.
        private bool NamesRemoteBits(ExpressionSyntax? expr, ScopeContext scope)
        {
            for (int selects = 0; ;)
            {
                if (HierarchicalType(expr, scope, arrays: true) is { } type)
                    return type is { AliasKind: null, Typespec: { } typespec } && IsPackedTypespec(typespec) &&
                        HierarchicalOwner(expr, scope) is var (home, name) && selects >= (home.LookupArrayDims(name)?.Dims.Length ?? 0);
                switch (expr)
                {
                    case ElementSelectExpressionSyntax element: selects++; expr = element.Left; break;
                    case MemberAccessExpressionSyntax member: selects = 0; expr = member.Left; break;
                    default: return false;
                }
            }
        }

        private static bool IsPackedTypespec(UhdmNode type) => IsIntegralTypespec(type) || type.ObjectType == UhdmObjectType.PackedArrayTypespec ||
            (type.ObjectType is UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec && type.GetFieldBool("VpiPacked"));

        // Whether an expression has packed bits, where some of its operands belong to another instance.
        private bool HasPackedBits(ExpressionSyntax? expr, ScopeContext scope, SourceManager sm) =>
            expr is not null && (PackedBits(expr, scope, sm) is > 0 || NamesRemoteBits(expr, scope) || expr switch
            {
                ParenthesizedExpressionSyntax inner => HasPackedBits(inner.Expression, scope, sm),
                ConcatenationExpressionSyntax parts => parts.Expressions.Nodes.All(part => HasPackedBits(part, scope, sm)),
                MultipleConcatenationExpressionSyntax repeated => EvalConst(repeated.Expression, scope) is > 0 && HasPackedBits(repeated.Concatenation, scope, sm),
                PrefixUnaryExpressionSyntax unary => HasPackedBits(unary.Operand, scope, sm),
                BinaryExpressionSyntax binary => HasPackedBits(binary.Left, scope, sm) && HasPackedBits(binary.Right, scope, sm),
                ConditionalExpressionSyntax choice => HasPackedBits(choice.Left, scope, sm) && HasPackedBits(choice.Right, scope, sm),
                InvocationExpressionSyntax { Left: SystemNameSyntax { SystemIdentifier.ValueText: "$signed" or "$unsigned" } } call =>
                    call.Arguments?.Parameters.FirstNode is OrderedArgumentSyntax argument && HasPackedBits(UnwrapPropExpr(argument.Expr), scope, sm),
                SignedCastExpressionSyntax cast => HasPackedBits(cast.Inner.Expression, scope, sm),
                _ => false,
            });

        private UhdmNode LowerUntilKnown(ExpressionSyntax select, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var outer = registering;
            registering = select;
            try
            {
                var early = LowerExpr(select, scope, parent, sm);
                AddLateSelect(early, select, scope, parent, sm);
                return early;
            }
            finally { registering = outer; }
        }

        // The arguments of the properties, sequences and lets around the expression are needed again.
        private void AddLateSelect(UhdmNode early, ExpressionSyntax select, ScopeContext scope, UhdmNode parent, SourceManager sm) =>
            lateSelects.Add((early, select, scope, parent, sm, [.. letArgFrames], letDepth));

        // Assigned patterns that get their type from an interface elaborated later.
        private readonly List<(UhdmNode Early, Func<UhdmNode> Lower)> lateValues = [];

        private void ResolveLateSelects()
        {
            allInstancesKnown = true;
            var replaced = new Dictionary<UhdmNode, UhdmNode>(ReferenceEqualityComparer.Instance);
            foreach (var (early, lower) in lateValues) replaced[early] = lower();
            foreach (var (early, syntax, scope, parent, sm, arguments, depth) in lateSelects)
            {
                letArgFrames.Clear();
                letArgFrames.AddRange(arguments);
                letDepth = depth;
                if (syntax is StreamingConcatenationExpressionSyntax)
                {
                    replaced[early] = LowerExpr(syntax, scope, parent, sm);
                    continue;
                }
                // The name may go on into a record, as in `dut2.record.table[1]`.
                var name = SelectedName(syntax, scope);
                while (MemberTypeInfo(name, scope, arrays: true) is null && name is MemberAccessExpressionSyntax member) name = member.Left;
                if (MemberTypeInfo(name, scope, arrays: true) is null) continue;
                replaced[early] = LowerExpr(syntax, scope, parent, sm);
            }
            letArgFrames.Clear();
            letDepth = 0;
            foreach (var (target, scope, sm, reject) in lateTargets)
                if (!HasPackedBits(target, scope, sm)) reject();
            if (replaced.Count > 0) db.Replace(replaced);
        }
    }
}
