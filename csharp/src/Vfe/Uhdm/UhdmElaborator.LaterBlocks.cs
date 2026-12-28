using Vfe.Syntax;

namespace Vfe.Uhdm;

// Names inside generate blocks and instances that are elaborated later, as in `row[y+1].col[x].w` from `row[y]`. Whether
// `col[x]` is a block or a bit of a signal isn't known from the scopes yet, so the source has to tell.
public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // A block or an instance that a list of members declares. Both branches of a condition may use the same name.
        private readonly record struct LaterScope(IReadOnlyList<MemberSyntax> Body, bool IsArray);

        private readonly Dictionary<IReadOnlyList<MemberSyntax>, Dictionary<string, List<LaterScope>>> laterScopes = new(ReferenceEqualityComparer.Instance);

        private static IReadOnlyList<MemberSyntax>? BlockBody(MemberSyntax? block) =>
            block is null ? null : block is GenerateBlockSyntax body ? body.Members.Items : [block];

        // Whether the source says that the last name is an array of blocks or instances. The parts before it lead there.
        private bool IsLaterArray(ScopeContext scope, IEnumerable<string> path, string name)
        {
            if (allInstancesKnown) return false;
            return LaterScopes(scope, path.Append(name)).Any(at => at.IsArray);
        }

        // The names of the blocks and instances that lead to one of them, or null for anything else.
        private List<string>? ScopePath(ExpressionSyntax expr, ScopeContext scope)
        {
            List<string> path = [];
            return CollectDottedPartsEval(expr, scope, path) ? path : null;
        }

        // Whether an expression names a block or an instance that hasn't been elaborated yet.
        private bool IsLaterScope(ExpressionSyntax expr, ScopeContext scope)
        {
            if (ScopePath(expr, scope) is not { } path || scope.LookupDecl(path[0]) is not null) return false;
            var known = InstanceNamed(path[0], scope);
            for (int i = 1; known is not null && i < path.Count; i++) known = known.ArrayChild(path[i]);
            return known is null && LaterScopes(scope, path).Any();
        }

        private IEnumerable<LaterScope> LaterScopes(ScopeContext scope, IEnumerable<string> path)
        {
            IEnumerable<LaterScope>? found = null;
            foreach (string part in path)
            {
                int bracket = part.IndexOf('[');
                string plain = bracket < 0 ? part : part[..bracket];
                found = found is null ? FirstLaterScopes(scope, plain) : found.SelectMany(at => ScopesIn(at.Body).GetValueOrDefault(plain) ?? []).ToArray();
                if (!found.Any()) break;
            }
            return found ?? [];
        }

        // The first name is looked up from the inside out, also through the instances around the module (23.8).
        private LaterScope[] FirstLaterScopes(ScopeContext scope, string name)
        {
            if (name.StartsWith("$root.", StringComparison.Ordinal)) return modules.TryGetValue(name["$root.".Length..], out var top) ? [new(top.Syntax.Members.Items, false)] : [];
            for (var at = scope; at is not null; at = at.Parent)
            {
                if (at.Body is { } body && ScopesIn(body).TryGetValue(name, out var found)) return [.. found];
                if (at.Decls.ContainsKey(name)) return [];
                if (at.Instance is null) continue;
                if ((at.Instance == name || at.Definition == name) && at.Body is { } own) return [new(own, false)];
                if (at.Caller is { } caller && FirstLaterScopes(caller, name) is { Length: > 0 } outside) return outside;
            }
            return [];
        }

        private Dictionary<string, List<LaterScope>> ScopesIn(IReadOnlyList<MemberSyntax> members)
        {
            if (laterScopes.TryGetValue(members, out var known)) return known;
            var scopes = laterScopes[members] = new(StringComparer.Ordinal);
            int constructs = 0;
            Collect(members);
            return scopes;

            void Add(string name, IReadOnlyList<MemberSyntax>? body, bool isArray)
            {
                if (body is null) return;
                if (!scopes.TryGetValue(name, out var same)) scopes[name] = same = [];
                same.Add(new(body, isArray));
            }

            void Branch(MemberSyntax? block)
            {
                // `else if` belongs to the same construct (27.5).
                if (block is IfGenerateSyntax chain) { Branch(chain.Block); Branch(chain.ElseClause?.Clause as MemberSyntax); }
                else Add(GetGenBlockName(block, "genblk" + constructs), BlockBody(block), false);
            }

            void Collect(IReadOnlyList<MemberSyntax> list)
            {
                foreach (var member in list)
                    switch (member)
                    {
                        case GenerateRegionSyntax region: Collect(region.Members.Items); break;
                        case GenerateBlockSyntax block when GetGenBlockName(block, "").Length == 0: Collect(block.Members.Items); break;
                        case GenerateBlockSyntax block: Add(GetGenBlockName(block, ""), block.Members.Items, false); break;
                        case LoopGenerateSyntax loop: Add(GetGenBlockName(loop.Block, "genblk" + ++constructs), BlockBody(loop.Block), true); break;
                        case IfGenerateSyntax: constructs++; Branch(member); break;
                        case CaseGenerateSyntax choice:
                            constructs++;
                            foreach (var item in choice.Items.Items)
                                Branch((item as StandardCaseItemSyntax)?.Clause as MemberSyntax ?? (item as DefaultCaseItemSyntax)?.Clause as MemberSyntax);
                            break;
                        case HierarchyInstantiationSyntax instances:
                            if (!modules.TryGetValue(instances.Type.ValueText, out var definition) && !interfaces.TryGetValue(instances.Type.ValueText, out definition)) break;
                            foreach (var instance in instances.Instances.Nodes)
                                if (instance.Decl is { } declared) Add(declared.Name.ValueText, definition.Syntax.Members.Items, declared.Dimensions.Count > 0);
                            break;
                    }
            }
        }
    }
}
