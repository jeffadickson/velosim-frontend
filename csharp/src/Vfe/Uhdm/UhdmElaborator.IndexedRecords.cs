using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // A member below an indexed member of a structure that has no flat layout, such as
        // s.item[1].name. Every index stays on its own path element, so the reader can step
        // through the arrays. Null when another lowering applies.
        private UhdmNode? IndexedRecordPath(ExpressionSyntax path, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var steps = new List<(string Name, List<ExpressionSyntax> Indices)>();
            var pending = new List<ExpressionSyntax>();
            bool indexed = false;
            void AddStep(string member)
            {
                // An index on the last member alone already has its own lowering.
                indexed |= pending.Count > 0 && steps.Count > 0;
                steps.Insert(0, (member, pending));
                pending = [];
            }
            var node = path;
            while (true)
            {
                if (node is ElementSelectExpressionSyntax { Left: not IdentifierNameSyntax } element)
                {
                    if (element.Select.Selector is not BitSelectSyntax bit) return null;
                    pending.Insert(0, bit.Expr);
                    node = element.Left;
                }
                else if (node is MemberAccessExpressionSyntax member)
                {
                    AddStep(member.Name.ValueText);
                    node = member.Left;
                }
                else if (node is ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierNameSyntax plain } dotted)
                {
                    AddStep(plain.Identifier.ValueText);
                    node = dotted.Left;
                }
                else if (node is ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierSelectNameSyntax selected } chosen)
                {
                    int at = 0;
                    foreach (var selector in selected.Selectors.Items)
                    {
                        if (selector.Selector is not BitSelectSyntax bit) return null;
                        pending.Insert(at++, bit.Expr);
                    }
                    AddStep(selected.Identifier.ValueText);
                    node = chosen.Left;
                }
                else break;
            }
            indexed |= steps.Count > 1 && node is ElementSelectExpressionSyntax or IdentifierSelectNameSyntax;
            if (!indexed || pending.Count > 0) return null;
            var root = node is ElementSelectExpressionSyntax { Left: IdentifierNameSyntax array } ? array : node;
            string? name = (root as IdentifierNameSyntax)?.Identifier.ValueText ?? (root as IdentifierSelectNameSyntax)?.Identifier.ValueText;
            if (name is null || scope.LookupDecl(name) is not { } variable || variable.ObjectType == UhdmObjectType.Parameter ||
                UnwrapToStructTypespec(scope.LookupDeclType(name)?.Typespec) is not { ObjectType: UhdmObjectType.StructTypespec } type ||
                type.GetFieldBool("VpiPacked") || IsFlatRecord(type)) return null;

            var result = db.Create(UhdmObjectType.HierPath);
            result.Parent = parent;
            SetLoc(result, path, sm);
            result.AddListRef("Path_elems", LowerExpr(node, scope, result, sm));
            foreach (var (member, indices) in steps)
            {
                var step = MakeRefObj(member, null, result);
                foreach (var index in indices)
                {
                    var select = db.Create(UhdmObjectType.BitSelect);
                    select.Parent = result;
                    SetLoc(select, path, sm);
                    select.SetString("VpiName", member);
                    select.SetRef("Actual_group", step);
                    select.SetRef("VpiIndex", LowerExpr(index, scope, select, sm));
                    step = select;
                }
                result.AddListRef("Path_elems", step);
            }
            return result;
        }
    }
}
