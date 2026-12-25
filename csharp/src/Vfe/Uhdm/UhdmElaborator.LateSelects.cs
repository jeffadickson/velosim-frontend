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
        private readonly List<(UhdmNode Early, ExpressionSyntax Syntax, ScopeContext Scope, UhdmNode Parent, SourceManager Source)> lateSelects = [];
        private ExpressionSyntax? registering;
        private bool allInstancesKnown;

        private ScopeContext? InstanceNamed(string name, ScopeContext scope) =>
            scope.LookupInstanceScope(name) ??
            (scope.LookupDecl(name) is null
                ? topScopes.GetValueOrDefault(name.StartsWith("$root.", StringComparison.Ordinal) ? name["$root.".Length..] : name) : null);

        // `a.b.c` of `a.b.c[1][2].field[3]`, or null when nothing is selected from a name.
        private static ExpressionSyntax? SelectedName(ExpressionSyntax? expr)
        {
            ExpressionSyntax? selected = null;
            while (true)
                switch (expr)
                {
                    case ElementSelectExpressionSyntax element: selected = expr = element.Left; break;
                    case MemberAccessExpressionSyntax member: expr = member.Left; break;
                    default: return selected;
                }
        }

        // Whether an expression selects from a name that no elaborated scope declares yet.
        private bool AwaitsInstance(ExpressionSyntax expr, ScopeContext scope)
        {
            if (allInstancesKnown || letDepth > 0 || registering == expr || SelectedName(expr) is not { } receiver || receiver is not (MemberAccessExpressionSyntax or ScopedNameSyntax { Separator.Kind: TokenKind.Dot })) return false;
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
                    return type is { AliasKind: null, Typespec: { } typespec } && IsIntegralTypespec(typespec) &&
                        HierarchicalOwner(expr, scope) is var (home, name) && selects >= (home.LookupArrayDims(name)?.Dims.Length ?? 0);
                switch (expr)
                {
                    case ElementSelectExpressionSyntax element: selects++; expr = element.Left; break;
                    case MemberAccessExpressionSyntax member: selects = 0; expr = member.Left; break;
                    default: return false;
                }
            }
        }

        private UhdmNode LowerUntilKnown(ExpressionSyntax select, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var outer = registering;
            registering = select;
            try
            {
                var early = LowerExpr(select, scope, parent, sm);
                lateSelects.Add((early, select, scope, parent, sm));
                return early;
            }
            finally { registering = outer; }
        }

        private void ResolveLateSelects()
        {
            allInstancesKnown = true;
            var replaced = new Dictionary<UhdmNode, UhdmNode>(ReferenceEqualityComparer.Instance);
            foreach (var (early, syntax, scope, parent, sm) in lateSelects)
            {
                if (syntax is StreamingConcatenationExpressionSyntax)
                {
                    replaced[early] = LowerExpr(syntax, scope, parent, sm);
                    continue;
                }
                // The name may go on into a record, as in `dut2.record.table[1]`.
                var name = SelectedName(syntax);
                while (HierarchicalType(name, scope, arrays: true) is null && name is MemberAccessExpressionSyntax member) name = member.Left;
                if (HierarchicalType(name, scope, arrays: true) is null) continue;
                replaced[early] = LowerExpr(syntax, scope, parent, sm);
            }
            if (replaced.Count > 0) db.Replace(replaced);
        }
    }
}
