using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // IEEE 1800-2023 10.6. On a variable, a procedural continuous assignment acts like
        // a force: it follows its right-hand side, hides ordinary assignments, and leaves
        // its last value behind. The two differ only when a variable has both, because a
        // force wins and its release falls back to the assignment. Such a variable gets a
        // hidden copy that holds the assigned value while a force is active.
        private readonly record struct AssignShadow(string Value, string Assigned, string Forced);
        private HashSet<string>? assignedAndForced;
        private readonly Dictionary<UhdmNode, AssignShadow> assignShadows = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, string> plainAssignTargets = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<UhdmNode> plainForceTargets = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> forcedPaths = new(StringComparer.Ordinal);

        // Names that follow deassign and also force somewhere in the design. Extra names
        // are harmless, because the shadow keeps the meaning of each statement.
        private bool IsAssignedAndForced(string name)
        {
            if (assignedAndForced is null)
            {
                HashSet<string> assigned = new(StringComparer.Ordinal), forced = new(StringComparer.Ordinal);
                foreach (var tree in trees)
                {
                    HashSet<string>? target = null;
                    SyntaxPrinter.VisitTokens(tree.Root, token =>
                    {
                        if (token.Kind == TokenKind.Identifier) target?.Add(token.ValueText);
                        target = token.Kind switch
                        {
                            TokenKind.DeassignKeyword => assigned,
                            TokenKind.ForceKeyword => forced,
                            _ => null,
                        };
                    });
                }
                assigned.IntersectWith(forced);
                assignedAndForced = assigned;
            }
            return assignedAndForced.Contains(name);
        }

        private AssignShadow? ShadowOf(ExpressionSyntax target, ScopeContext scope)
        {
            if (StripParens(target) is not IdentifierNameSyntax { Identifier.ValueText: var name } || !IsAssignedAndForced(name) ||
                scope.LookupDecl(name) is not { Parent: { ObjectType: UhdmObjectType.ModuleInst or UhdmObjectType.GenScope } owner } variable ||
                variable.ObjectType is UhdmObjectType.ArrayVar or UhdmObjectType.LogicNet || scope.LookupDeclType(name) is not { } type) return null;
            if (assignShadows.TryGetValue(variable, out var known)) return known;
            var home = scope;
            while (home is not null && !home.Decls.ContainsKey(name)) home = home.Parent;
            if (home is null) return null;
            var shadow = new AssignShadow("__vfe_assign_" + name, "__vfe_assigned_" + name, "__vfe_forced_" + name);
            var flag = new TypeInfo { Width = 1, IsTwoState = true, VarKind = UhdmObjectType.BitVar };
            foreach (var (hidden, info) in new[] { (shadow.Value, type), (shadow.Assigned, flag), (shadow.Forced, flag) })
            {
                var node = CreateVarNode(info, hidden, owner);
                node.SetString("VpiFullName", home.HierPath + "." + hidden);
                owner.AddListRef("Variables", node);
                home.Decls[hidden] = node;
                home.DeclTypes[hidden] = info;
            }
            return assignShadows[variable] = shadow;
        }

        private UhdmNode LowerOverride(ExpressionSyntax target, ExpressionSyntax? value, bool isForce, Token keyword, SyntaxNode syntax,
            ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (keyword.Kind is TokenKind.ForceKeyword or TokenKind.ReleaseKeyword) CheckOverrideSelects(target, keyword, scope, sm);
            if (ShadowOf(target, scope) is not { } shadow)
            {
                var node = MakeOverride(target, value, syntax, scope, parent, sm);
                RecordTargets(node.GetFieldRef("Lhs"), isForce, keyword, scope, sm);
                return node;
            }
            var location = keyword.Location;
            ExpressionSyntax Name(string name) => new IdentifierNameSyntax(MakeToken(TokenKind.Identifier, name, location));
            var block = db.Create(UhdmObjectType.Begin);
            block.Parent = parent;
            SetLoc(block, syntax, sm);
            void Set(string flag, int state) => block.AddListRef("Stmts", LowerStmt(MakeAssignment(Name(flag), MakeInteger(state, location), location), scope, block, sm)!);
            void When(ExpressionSyntax condition, Func<UhdmNode, UhdmNode> then, Func<UhdmNode, UhdmNode>? otherwise = null)
            {
                var test = db.Create(otherwise is null ? UhdmObjectType.IfStmt : UhdmObjectType.IfElse);
                test.Parent = block;
                SetLoc(test, syntax, sm);
                test.SetRef("VpiCondition", LowerExpr(condition, scope, test, sm));
                test.SetRef("VpiStmt", then(test));
                if (otherwise is not null) test.SetRef("VpiElseStmt", otherwise(test));
                block.AddListRef("Stmts", test);
            }
            UhdmNode Override(ExpressionSyntax to, ExpressionSyntax? from, UhdmNode owner) => MakeOverride(to, from, syntax, scope, owner, sm);
            if (isForce)
            {
                Set(shadow.Forced, value is null ? 0 : 1);
                if (value is not null) block.AddListRef("Stmts", Override(target, value, block));
                else When(Name(shadow.Assigned), owner => Override(target, Name(shadow.Value), owner), owner => Override(target, null, owner));
            }
            else
            {
                Set(shadow.Assigned, value is null ? 0 : 1);
                block.AddListRef("Stmts", Override(Name(shadow.Value), value, block));
                When(MakeNot(shadow.Forced, location), owner => Override(target, value is null ? null : Name(shadow.Value), owner));
            }
            return block;
        }

        private UhdmNode MakeOverride(ExpressionSyntax target, ExpressionSyntax? value, SyntaxNode syntax, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var node = db.Create(value is null ? UhdmObjectType.Release : UhdmObjectType.Force);
            node.Parent = parent;
            SetLoc(node, syntax, sm);
            node.SetRef("Lhs", LowerExpr(target, scope, node, sm));
            if (value is not null) node.SetRef("Rhs", LowerAssigned(value, target, scope, node, sm));
            return node;
        }

        private void RecordTargets(UhdmNode? target, bool isForce, Token keyword, ScopeContext scope, SourceManager sm)
        {
            if (target is null) return;
            if (target.ObjectType == UhdmObjectType.Operation)
            {
                foreach (var part in target.GetFieldList("Operands")) RecordTargets(part, isForce, keyword, scope, sm);
                return;
            }
            var variable = target.GetFieldRef("Actual_group");
            string where = $"{sm.GetFileName(keyword.Location)}:{sm.GetLineNumber(keyword.Location)}";
            if (isForce)
            {
                if (variable is not null) plainForceTargets.Add(variable);
                // A path is resolved from the scope it is written in, or any scope above.
                if (target.ObjectType == UhdmObjectType.HierPath)
                    for (string from = scope.HierPath; ; from = from[..Math.Max(0, from.LastIndexOf('.'))])
                    {
                        forcedPaths.Add(from.Length > 0 ? from + "." + target.Name : target.Name);
                        if (from.Length == 0) break;
                    }
            }
            else if (target.ObjectType != UhdmObjectType.RefObj || variable is null ||
                variable.ObjectType is UhdmObjectType.LogicNet or UhdmObjectType.ArrayVar or UhdmObjectType.ArrayNet)
                AddError($"VFE_UNSUPPORTED_PROCEDURAL_ASSIGN {where} the target of a procedural {keyword.ValueText} must be a whole variable");
            else plainAssignTargets.TryAdd(variable, where);
        }

        private void CheckProceduralAssigns()
        {
            bool IsForced(UhdmNode variable) => plainForceTargets.Contains(variable) || forcedPaths.Contains(variable.GetFieldString("VpiFullName") ?? string.Empty);
            foreach (var (variable, where) in plainAssignTargets)
                if (IsForced(variable) || assignShadows.ContainsKey(variable))
                    AddError($"VFE_UNSUPPORTED_PROCEDURAL_ASSIGN {where} {variable.Name} is also the target of a force");
            foreach (var (variable, _) in assignShadows)
                if (IsForced(variable))
                    AddError($"VFE_UNSUPPORTED_PROCEDURAL_ASSIGN {variable.File}:{variable.LineNo} {variable.Name} has a procedural assign and a force through a path");
        }
    }
}
