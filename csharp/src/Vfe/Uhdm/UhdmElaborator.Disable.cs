using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        private readonly Dictionary<string, ScopeContext> topScopes = new(StringComparer.Ordinal);
        private readonly List<(UhdmNode Node, DisableStatementSyntax Syntax, ScopeContext Scope, SourceManager Source)> pendingDisables = [];

        // The names of a path to a block. An index can only select a generate iteration
        // or an instance of an array, so no declaration has to be known here.
        private bool CollectBlockPath(ExpressionSyntax path, ScopeContext scope, List<string> parts)
        {
            switch (path)
            {
                case ScopedNameSyntax { Separator.Kind: TokenKind.Dot } dotted:
                    return CollectBlockPath(dotted.Left, scope, parts) && CollectBlockPath(dotted.Right, scope, parts);
                case MemberAccessExpressionSyntax member:
                    if (!CollectBlockPath(member.Left, scope, parts)) return false;
                    parts.Add(member.Name.ValueText);
                    return true;
                case IdentifierSelectNameSyntax name:
                    parts.Add(name.Identifier.ValueText);
                    return name.Selectors.Items.All(select => Index(select));
                case ElementSelectExpressionSyntax element:
                    return CollectBlockPath(element.Left, scope, parts) && Index(element.Select);
                default:
                    return CollectDottedParts(path, parts);
            }
            bool Index(ElementSelectSyntax select)
            {
                if (select.Selector is not BitSelectSyntax bit || EvalConst(bit.Expr, scope) is not long index) return false;
                parts[^1] += $"[{index}]";
                return true;
            }
        }

        // "disable" can name a block that is elaborated later: in another generate
        // iteration, or below a top module when the statement is in a unit's task.
        private void ResolvePendingDisables()
        {
            foreach (var (node, syntax, scope, sm) in pendingDisables)
            {
                List<string> parts = [];
                UhdmNode? target = null;
                if (CollectBlockPath(syntax.Name, scope, parts))
                {
                    if (parts.Count > 1 && parts[0] == "$root") parts.RemoveAt(0);
                    target = scope.LookupNamedBlockPath(parts);
                    if (target is null && parts.Count > 1 && topScopes.TryGetValue(parts[0], out var top)) target = top.LookupNamedBlockPath(parts);
                }
                if (target is null)
                    AddError($"VFE_UNRESOLVED_DISABLE {sm.GetFileName(syntax.Disable.Location)}:{sm.GetLineNumber(syntax.Disable.Location)} unresolved disable target '{new SyntaxPrinter { IncludeTrivia = false }.Print(syntax.Name)}'");
                else node.SetRef("VpiExpr", MakeRefObj(target.Name.Length > 0 ? target.Name : string.Join('.', parts), target, node));
            }
        }
    }
}
