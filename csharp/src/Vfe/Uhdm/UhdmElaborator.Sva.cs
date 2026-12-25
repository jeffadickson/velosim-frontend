using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using RailwayForge;
using Vfe.Diagnostics;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // The arguments of a let. Its body sees no formals of an enclosing let or property, and the arguments
        // mean what they do where the let is used, not where it is declared.
        private sealed class LetFrame(ScopeContext caller) : Dictionary<string, SyntaxNode>(StringComparer.Ordinal)
        {
            public ScopeContext Caller { get; } = caller;
            public HashSet<string> Defaults { get; } = new(StringComparer.Ordinal);
        }

        // The scope for the value of a formal that TryLookupLetArgPop found in frames[0].
        private static ScopeContext ScopeOfArgument(string formal, List<Dictionary<string, SyntaxNode>> frames, ScopeContext scope) =>
            frames[0] is LetFrame let && !let.Defaults.Contains(formal) ? let.Caller : scope;

        private UhdmNode LowerLet(LetInfo let, ArgumentListSyntax? args, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            PushAssertionArgs(let.Syntax.PortList, args, new LetFrame(scope));
            letDepth++;
            var value = LowerExpr(let.Syntax.Expr, let.Scope, parent, sm);
            letDepth--;
            PopAssertionArgs();
            return value;
        }

        private void PushAssertionArgs(AssertionItemPortListSyntax? portList, ArgumentListSyntax? args, LetFrame? let = null)
        {
            var frame = let ?? new Dictionary<string, SyntaxNode>(StringComparer.Ordinal);
            if (portList is not null)
            {
                var formals = portList.Ports.Nodes.ToList();
                var positional = new List<SyntaxNode>();
                var named = new Dictionary<string, SyntaxNode>(StringComparer.Ordinal);
                if (args is not null)
                {
                    foreach (var arg in args.Parameters.Nodes)
                    {
                        if (arg is OrderedArgumentSyntax oa)
                        {
                            SyntaxNode? inner = (SyntaxNode?)UnwrapPropExpr(oa.Expr) ?? oa.Expr;
                            if (inner is not null) positional.Add(inner);
                        }
                        else if (arg is NamedArgumentSyntax na && na.Expr is not null)
                        {
                            SyntaxNode? inner = (SyntaxNode?)UnwrapPropExpr(na.Expr) ?? na.Expr;
                            if (inner is not null) named[na.Name.ValueText] = inner;
                        }
                    }
                }
                for (int idx = 0; idx < formals.Count; idx++)
                {
                    var fp = formals[idx];
                    string fname = fp.Name.ValueText;
                    SyntaxNode? val = null;
                    if (named.Remove(fname, out var nv)) val = nv;
                    else if (idx < positional.Count) val = positional[idx];
                    else if (fp.DefaultValue?.Expr is { } dv)
                    {
                        val = (SyntaxNode?)UnwrapPropExpr(dv) ?? dv;
                        let?.Defaults.Add(fname);
                    }
                    if (val is not null) frame[fname] = val;
                }
            }
            letArgFrames.Add(frame);
        }

        private void PopAssertionArgs()
        {
            if (letArgFrames.Count > 0) letArgFrames.RemoveAt(letArgFrames.Count - 1);
        }

        private bool TryLookupLetArgPop(string name, out SyntaxNode subst, out List<Dictionary<string, SyntaxNode>> tail)
        {
            if (letDepth < 16 && letArgFrames.Count > 0)
            {
                for (int idx = letArgFrames.Count - 1; idx >= 0; idx--)
                {
                    if (letArgFrames[idx].TryGetValue(name, out var val))
                    {
                        int count = letArgFrames.Count - idx;
                        tail = letArgFrames.GetRange(idx, count);
                        letArgFrames.RemoveRange(idx, count);
                        subst = val;
                        return true;
                    }
                    if (letArgFrames[idx] is LetFrame) break;
                }
            }
            subst = null!;
            tail = null!;
            return false;
        }

        private void RestoreLetArgFrames(List<Dictionary<string, SyntaxNode>> tail)
        {
            letArgFrames.AddRange(tail);
        }

        private void LookupModulePropSeq(string modName, string name,
            out PropertyDeclarationSyntax? prop, out SequenceDeclarationSyntax? seq)
        {
            prop = null;
            seq = null;
            if (!modules.TryGetValue(modName, out var mdef)) return;
            foreach (var m in mdef.Syntax.Members.Items)
            {
                if (m is PropertyDeclarationSyntax pdx && pdx.Name.ValueText == name) { prop = pdx; return; }
                if (m is SequenceDeclarationSyntax sdx && sdx.Name.ValueText == name) { seq = sdx; return; }
            }
        }

        private PropertyDeclarationSyntax? LookupPropDecl(string? pkgName, string name, ScopeContext scope)
        {
            if (pkgName is not null)
            {
                EnsurePackageElaborated(pkgName);
                return pkgPropDecls.TryGetValue(pkgName, out var m) && m.TryGetValue(name, out var pd) ? pd : null;
            }
            return scope.LookupPropDecl(name);
        }

        private SequenceDeclarationSyntax? LookupSeqDecl(string? pkgName, string name, ScopeContext scope)
        {
            if (pkgName is not null)
            {
                EnsurePackageElaborated(pkgName);
                return pkgSeqDecls.TryGetValue(pkgName, out var m) && m.TryGetValue(name, out var sd) ? sd : null;
            }
            return scope.LookupSeqDecl(name);
        }

        private LetInfo? LookupLetDecl(string? pkgName, string name, ScopeContext scope)
        {
            if (pkgName is not null)
            {
                EnsurePackageElaborated(pkgName);
                return pkgLetDecls.TryGetValue(pkgName, out var m) && m.TryGetValue(name, out var ld) ? ld : null;
            }
            return scope.LookupLetDecl(name);
        }

        private bool UhdmHasClocking(UhdmNode? n)
        {
            if (n is null) return false;
            switch (n.ObjectType)
            {
                case UhdmObjectType.PropertySpec:
                    if (n.One(UhdmVpi.VpiClockingEvent) is not null) return true;
                    return UhdmHasClocking(n.One(UhdmVpi.VpiPropertyExpr));
                case UhdmObjectType.ClockedProperty:
                    if (n.One(UhdmVpi.VpiClockingEvent) is not null) return true;
                    return UhdmHasClocking(n.One(UhdmVpi.VpiPropertyExpr));
                case UhdmObjectType.PropertyInst:
                    return UhdmHasClocking(n.One(UhdmVpi.VpiPropertyDecl)?.One(UhdmVpi.VpiPropertySpec));
                case UhdmObjectType.Operation:
                    foreach (var op in n.Many(UhdmVpi.VpiOperand))
                        if (UhdmHasClocking(op)) return true;
                    return false;
                default:
                    return false;
            }
        }

        private bool UhdmHasDisable(UhdmNode? n)
        {
            if (n is null) return false;
            switch (n.ObjectType)
            {
                case UhdmObjectType.PropertySpec:
                    if (n.One(UhdmVpi.VpiDisableCondition) is not null) return true;
                    return UhdmHasDisable(n.One(UhdmVpi.VpiPropertyExpr));
                case UhdmObjectType.ClockedProperty:
                    return UhdmHasDisable(n.One(UhdmVpi.VpiPropertyExpr));
                case UhdmObjectType.PropertyInst:
                    return UhdmHasDisable(n.One(UhdmVpi.VpiPropertyDecl)?.One(UhdmVpi.VpiPropertySpec));
                case UhdmObjectType.Operation:
                    foreach (var op in n.Many(UhdmVpi.VpiOperand))
                        if (UhdmHasDisable(op)) return true;
                    return false;
                default:
                    return false;
            }
        }

        private SyntaxNode? currentProcClock;

        private UhdmNode LowerConcurrentAssertion(
            ConcurrentAssertionStatementSyntax cas,
            SyntaxList<AttributeInstanceSyntax>? outerAttrs,
            SyntaxNode locSyn,
            ScopeContext scope,
            UhdmNode parent,
            SourceManager sm)
        {
            var ot = cas.Keyword.Kind switch
            {
                TokenKind.AssertKeyword => UhdmObjectType.AssertStmt,
                TokenKind.AssumeKeyword => UhdmObjectType.Assume,
                TokenKind.RestrictKeyword => UhdmObjectType.Restrict,
                _ => UhdmObjectType.Cover,
            };
            bool assumeElse = ot == UhdmObjectType.Assume && cas.Action?.ElseClause?.Clause is StatementSyntax;
            var node = db.Create(assumeElse ? UhdmObjectType.AssertStmt : ot);
            if (assumeElse)
            {
                var attr = db.Create(UhdmObjectType.Attribute);
                attr.Parent = node;
                attr.SetString("VpiName", "vfe.assume.1");
                attr.SetString("VpiValue", "1");
                node.AddListRef("Attributes", attr);
            }
            node.Parent = parent;
            SetLoc(node, locSyn, sm);
            // A sequence is covered once for each of its matches, a property once for each attempt.
            if (cas.Kind == SyntaxKind.CoverSequenceStatement) node.SetBool("VpiIsCoverSequence", true);
            if (cas.Label is not null && !cas.Label.Name.IsEmpty)
                node.SetString("VpiName", cas.Label.Name.ValueText);
            if (outerAttrs is { } oa)
                AttachAttributes(node, oa, scope, sm);
            AttachAttributes(node, cas.Attributes, scope, sm);
            if (cas.PropertySpec is not null)
            {
                var pspec = LowerPropertySpec(cas.PropertySpec, scope, node, sm);
                // Without a clock of its own, a property has that of the sequence it starts with, and that clock also
                // holds for what follows (IEEE 1800-2023 16.13.3).
                if (pspec.One(UhdmVpi.VpiClockingEvent) is null &&
                    pspec.GetFieldRef("VpiPropertyExpr") is { ObjectType: UhdmObjectType.Operation } body && LeadingClock(body) is { } first)
                {
                    pspec = LowerPropertySpec(cas.PropertySpec, scope, node, sm, first);
                    first.Parent = pspec;
                    pspec.SetRef("VpiClockingEvent", first);
                }
                if (!UhdmHasDisable(pspec) && scope.LookupDefaultDisable() is var (de, deScope))
                    pspec.SetRef("VpiDisableCondition", LowerExpr(de, deScope, pspec, sm));
                if (!UhdmHasClocking(pspec) && (currentProcClock ?? scope.LookupDefaultClockingEvent()) is { } ev)
                    pspec.SetRef("VpiClockingEvent", LowerClockingEvent(ev, scope, pspec, sm));
                node.SetRef("VpiProperty", pspec);
                if (pspec.One(UhdmVpi.VpiClockingEvent) is { } ce)
                    node.SetRef("Clocking_event", ce);
            }
            if (cas.Action?.Statement is not null and not EmptyStatementSyntax &&
                LowerStmt(cas.Action.Statement, scope, node, sm) is { } st)
                node.SetRef("Stmt", st);
            // Only assert_stmt has a failure slot in the pinned concurrent UHDM layout.
            if (cas.Action?.ElseClause?.Clause is StatementSyntax es)
            {
                if (ot != UhdmObjectType.AssertStmt && !assumeElse)
                    AddError($"VFE_UNSUPPORTED_SVA_ELSE {node.File}:{node.LineNo} concurrent failure action requires UHDM Else_stmt support");
                else if (LowerStmt(es, scope, node, sm) is { } failure)
                    node.SetRef("Else_stmt", failure);
            }
            return node;
        }

        private UhdmNode LowerClockingEvent(SyntaxNode clk, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var ec = db.Create(UhdmObjectType.EventControl);
            ec.Parent = parent;
            SetLoc(ec, clk, sm);
            if (clk is EventControlWithExpressionSyntax ecwe && ecwe.Expr is not null)
            {
                if (LowerEventExpr(ecwe.Expr, scope, ec, sm) is { } cond)
                    ec.SetRef("VpiCondition", cond);
            }
            else if (clk is EventControlSyntax ecn && ecn.EventName is not null)
            {
                ec.SetRef("VpiCondition", LowerEventName(ecn.EventName, scope, ec, sm));
            }
            else if (clk is EventExpressionSyntax ev && LowerEventExpr(ev, scope, ec, sm) is { } cond2)
            {
                ec.SetRef("VpiCondition", cond2);
            }
            return ec;
        }

        // The clock that holds for the part of a property being lowered.
        private UhdmNode? flowingClock;

        // The clock of the first term of a property, when one is written there.
        private static UhdmNode? LeadingClock(UhdmNode? node)
        {
            while (node is { ObjectType: UhdmObjectType.Operation })
                node = node.Many(UhdmVpi.VpiOperand).FirstOrDefault(part => part.ObjectType != UhdmObjectType.Range);
            return node is { ObjectType: UhdmObjectType.ClockedProperty } ? node.One(UhdmVpi.VpiClockingEvent) : null;
        }

        private static bool SameClock(UhdmNode? a, UhdmNode? b)
        {
            if (a is null || b is null || a.ObjectType != b.ObjectType) return false;
            switch (a.ObjectType)
            {
                case UhdmObjectType.EventControl:
                    return SameClock(a.GetFieldRef("VpiCondition"), b.GetFieldRef("VpiCondition"));
                case UhdmObjectType.RefObj:
                    return a.GetFieldRef("Actual_group") is { } signal && ReferenceEquals(signal, b.GetFieldRef("Actual_group"));
                case UhdmObjectType.Operation:
                    var left = a.Many(UhdmVpi.VpiOperand).ToList();
                    var right = b.Many(UhdmVpi.VpiOperand).ToList();
                    return a.GetFieldInt("VpiOpType") == b.GetFieldInt("VpiOpType") && left.Count == right.Count &&
                        left.Zip(right).All(pair => SameClock(pair.First, pair.Second));
                default:
                    return false;
            }
        }

        // Declarations with a clock that are being written out where they are used. A property can name itself.
        private readonly HashSet<UhdmNode> clockedInlines = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// Whether a sequence or property names a clock. The clock that holds where it is used decides what that means,
        /// so it can't be shared between its uses.
        /// </summary>
        private static bool DependsOnClock(UhdmNode decl)
        {
            if (decl.ObjectType is not (UhdmObjectType.PropertyDecl or UhdmObjectType.SequenceDecl) || decl.Many(UhdmVpi.VpiVariables).Any()) return false;
            return decl.ObjectType == UhdmObjectType.PropertyDecl
                ? decl.GetFieldRef("Property_spec") is { } spec && spec.GetFieldRef("VpiDisableCondition") is null &&
                  (spec.GetFieldRef("VpiClockingEvent") is not null || Clocked(spec.GetFieldRef("VpiPropertyExpr")))
                : Clocked(decl.GetFieldRef("Sequence_expr_multiclock_group"));

            static bool Clocked(UhdmNode? node) => node is not null && (node.ObjectType == UhdmObjectType.ClockedProperty ||
                node.ObjectType == UhdmObjectType.Operation && node.Many(UhdmVpi.VpiOperand).Any(Clocked));
        }

        private UhdmNode LowerClocked(SyntaxNode clock, SyntaxNode? body, SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var node = db.Create(UhdmObjectType.ClockedProperty);
            node.Parent = parent;
            SetLoc(node, locSyn, sm);
            var own = LowerClockingEvent(clock, scope, node, sm);
            // Naming the clock that holds already changes nothing.
            if (body is not null && SameClock(own, flowingClock)) return LowerPropertyExpr(body, scope, parent, sm);
            node.SetRef("VpiClockingEvent", own);
            if (body is not null)
            {
                var around = flowingClock;
                flowingClock = own;
                node.SetRef("VpiPropertyExpr", LowerPropertyExpr(body, scope, node, sm));
                flowingClock = around;
            }
            return node;
        }

        private UhdmNode LowerPropertySpec(PropertySpecSyntax ps, ScopeContext scope, UhdmNode parent, SourceManager sm, UhdmNode? clock = null)
        {
            var node = db.Create(UhdmObjectType.PropertySpec);
            node.Parent = parent;
            SetLoc(node, ps, sm);
            if (ps.Clocking is not null)
                node.SetRef("VpiClockingEvent", LowerClockingEvent(ps.Clocking, scope, node, sm));
            if (ps.Disable?.Expr is not null)
                node.SetRef("VpiDisableCondition", LowerExpr(ps.Disable.Expr, scope, node, sm));
            if (ps.Expr is not null)
            {
                var around = propertyClock;
                var flowed = flowingClock;
                flowingClock = clock ?? node.One(UhdmVpi.VpiClockingEvent);
                propertyClock = ps.Clocking ?? currentProcClock ?? scope.LookupDefaultClockingEvent();
                node.SetRef("VpiPropertyExpr", LowerPropertyExpr(ps.Expr, scope, node, sm));
                propertyClock = around;
                flowingClock = flowed;
            }
            return node;
        }

        /// <summary>Creates a child scope with SVA local variables attached to the enclosing PropertyDecl or SequenceDecl.</summary>
        private ScopeContext LowerSvaLocalVars(
            SyntaxList<LocalVariableDeclarationSyntax> vars,
            ScopeContext parentScope,
            UhdmNode owner,
            SourceManager sm)
        {
            var localScope = new ScopeContext
            {
                ScopeNode = owner,
                Parent = parentScope,
                HierPath = parentScope.HierPath,
                AutomaticLocals = true,
            };
            foreach (var lvd in vars.Items)
            {
                var ti = ResolveDataType(lvd.Type, parentScope, owner, sm);
                foreach (var decl in lvd.Declarators.Nodes)
                {
                    string vname = decl.Name.ValueText;
                    if (string.IsNullOrEmpty(vname)) continue;
                    var lv = db.Create(UhdmObjectType.LogicVar);
                    lv.Parent = owner;
                    SetLoc(lv, decl, sm);
                    lv.SetString("VpiName", vname);
                    lv.SetString("VpiFullName", string.IsNullOrEmpty(parentScope.HierPath) ? vname : parentScope.HierPath + "." + vname);
                    lv.SetInt("VpiSize", ti.Width > 0 ? ti.Width : 32);
                    lv.SetBool("VpiSigned", ti.IsSigned);
                    if (ti.Typespec is not null) lv.SetRef("Typespec", ti.Typespec);
                    if (decl.Initializer?.Expr is { } initExpr)
                        lv.SetRef("Expr", LowerExpr(initExpr, parentScope, lv, sm));
                    owner.AddListRef("Variables", lv);
                    localScope.Decls[vname] = lv;
                    localScope.DeclTypes[vname] = ti;
                }
            }
            return localScope;
        }

        private UhdmNode LowerPropertyDeclWithLocals(
            PropertyDeclarationSyntax pd,
            ScopeContext scope,
            UhdmNode parent,
            SourceManager sm)
        {
            var pdecl = db.Create(UhdmObjectType.PropertyDecl);
            pdecl.Parent = parent;
            SetLoc(pdecl, pd, sm);
            string pname = pd.Name.ValueText;
            pdecl.SetString("VpiName", pname);
            pdecl.SetString("VpiFullName", pname);
            AttachAttributes(pdecl, pd.Attributes, scope, sm);
            var localScope = LowerSvaLocalVars(pd.Variables, scope, pdecl, sm);
            if (pd.PropertySpec is not null)
                pdecl.SetRef("Property_spec", LowerPropertySpec(pd.PropertySpec, localScope, pdecl, sm));
            var pinst = db.Create(UhdmObjectType.PropertyInst);
            pinst.Parent = parent;
            SetLoc(pinst, pd, sm);
            pinst.SetString("VpiName", pname);
            pinst.SetRef("Property_decl", pdecl);
            return pinst;
        }

        /// <summary>Lowers an inlined property declaration body to a property_expr (a nested property_spec is not valid inside a property_expr_group).</summary>
        private UhdmNode LowerInlinedPropertySpec(PropertySpecSyntax ps, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (ps.Disable?.Expr is not null)
                return LowerPropertySpec(ps, scope, parent, sm);
            if (ps.Clocking is not null)
                return LowerClocked(ps.Clocking, ps.Expr, ps, scope, parent, sm);
            return ps.Expr is not null ? LowerPropertyExpr(ps.Expr, scope, parent, sm) : MakeSvaIntConst(1, 1, parent);
        }

        private UhdmNode MakeSvaIntConst(long val, int size, UhdmNode parent)
        {
            var c = db.Create(UhdmObjectType.Constant);
            c.Parent = parent;
            c.SetInt("VpiConstType", UhdmVpi.VpiIntConst);
            c.SetInt("VpiSize", size);
            c.SetString("VpiValue", $"INT:{val}");
            c.SetString("VpiDecompile", val.ToString());
            return c;
        }

        private UhdmNode MakeSvaInfConst(UhdmNode parent)
        {
            var c = db.Create(UhdmObjectType.Constant);
            c.Parent = parent;
            c.SetInt("VpiConstType", UhdmVpi.VpiStringConst);
            c.SetString("VpiValue", "STRING:$");
            c.SetString("VpiDecompile", "$");
            return c;
        }

        private UhdmNode LowerSvaBound(SyntaxNode expr, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (expr is LiteralExpressionSyntax lit &&
                (lit.Kind == SyntaxKind.WildcardLiteralExpression || lit.Literal.Kind == TokenKind.Dollar))
            {
                var c = MakeSvaInfConst(parent);
                SetLoc(c, expr, sm);
                return c;
            }
            if (expr is ExpressionSyntax e)
            {
                // IEEE 1800-2023 16.7: a bound is an elaboration-time constant. An argument of
                // the enclosing sequence or property is substituted by LowerExpr instead.
                if (letDepth == 0 && e is not LiteralExpressionSyntax && EvalConst(e, scope) is >= 0 and <= int.MaxValue and { } bound)
                {
                    var folded = MakeSvaIntConst(bound, 32, parent);
                    SetLoc(folded, expr, sm);
                    return folded;
                }
                return LowerExpr(e, scope, parent, sm);
            }
            return MakeSvaIntConst(0, 32, parent);
        }

        private UhdmNode LowerSvaRange(SyntaxNode? sel, Token opTok, SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var rng = db.Create(UhdmObjectType.Range);
            rng.Parent = parent;
            SetLoc(rng, locSyn, sm);
            if (sel is null && opTok.Kind == TokenKind.Star)
            {
                rng.SetRef("Left_expr", MakeSvaIntConst(0, 32, rng));
                rng.SetRef("Right_expr", MakeSvaInfConst(rng));
                return rng;
            }
            if (sel is null && opTok.Kind == TokenKind.Plus)
            {
                rng.SetRef("Left_expr", MakeSvaIntConst(1, 32, rng));
                rng.SetRef("Right_expr", MakeSvaInfConst(rng));
                return rng;
            }
            if (sel is RangeSelectSyntax rs)
            {
                if (rs.Left is not null) rng.SetRef("Left_expr", LowerSvaBound(rs.Left, scope, rng, sm));
                if (rs.Right is not null) rng.SetRef("Right_expr", LowerSvaBound(rs.Right, scope, rng, sm));
            }
            else if (sel is BitSelectSyntax bs && bs.Expr is not null)
            {
                rng.SetRef("Left_expr", LowerSvaBound(bs.Expr, scope, rng, sm));
                rng.SetRef("Right_expr", LowerSvaBound(bs.Expr, scope, rng, sm));
            }
            else if (sel is not null)
            {
                rng.SetRef("Left_expr", LowerSvaBound(sel, scope, rng, sm));
                rng.SetRef("Right_expr", LowerSvaBound(sel, scope, rng, sm));
            }
            else
            {
                rng.SetRef("Left_expr", MakeSvaIntConst(0, 32, rng));
                rng.SetRef("Right_expr", MakeSvaIntConst(0, 32, rng));
            }
            return rng;
        }

        private UhdmNode ApplySequenceRepetition(UhdmNode inner, SequenceRepetitionSyntax rep, SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            int opType = rep.Op.Kind switch
            {
                TokenKind.MinusArrow => UhdmVpi.VpiGotoRepeatOp,
                TokenKind.Equals => UhdmVpi.VpiNonConsecRepeatOp,
                _ => UhdmVpi.VpiConsecRepeatOp,
            };
            var op = db.Create(UhdmObjectType.Operation);
            op.Parent = parent;
            SetLoc(op, locSyn, sm);
            op.SetInt("VpiOpType", opType);
            inner.Parent = op;
            var rng = LowerSvaRange(rep.Selector, rep.Op, locSyn, scope, op, sm);
            op.AddListRef("Operands", inner);
            op.AddListRef("Operands", rng);
            return op;
        }

        private UhdmNode LowerPropertyExpr(SyntaxNode expr, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            switch (expr)
            {
                case SimplePropertyExprSyntax sp when sp.Expr is not null:
                    return LowerPropertyExpr(sp.Expr, scope, parent, sm);
                case SimpleSequenceExprSyntax ss when ss.Expr is not null:
                {
                    var inner = LowerPropertyExpr(ss.Expr, scope, parent, sm);
                    return ss.Repetition is not null
                        ? ApplySequenceRepetition(inner, ss.Repetition, expr, scope, parent, sm)
                        : inner;
                }
                case ParenthesizedPropertyExprSyntax pp when pp.Expr is not null:
                    return LowerPropertyExpr(pp.Expr, scope, parent, sm);
                case ParenthesizedSequenceExprSyntax ps when ps.Expr is not null:
                {
                    var inner = LowerPropertyExpr(ps.Expr, scope, parent, sm);
                    if (ps.MatchList is { } ml)
                    {
                        var matchItems = ml.Items.Nodes.ToList();
                        if (matchItems.Count > 0)
                        {
                            var listOp = db.Create(UhdmObjectType.Operation);
                            listOp.Parent = parent;
                            SetLoc(listOp, expr, sm);
                            listOp.SetInt("VpiOpType", UhdmVpi.VpiListOp);
                            var miAttr = db.Create(UhdmObjectType.Attribute);
                            miAttr.Parent = listOp;
                            miAttr.SetString("VpiName", "vfe.sva.match_item");
                            miAttr.SetString("VpiValue", "1");
                            listOp.AddListRef("Attributes", miAttr);
                            inner.Parent = listOp;
                            listOp.AddListRef("Operands", inner);
                            foreach (var mi in matchItems)
                            {
                                SyntaxNode unwrapped = (SyntaxNode?)UnwrapPropExpr(mi) ?? mi;
                                var lowered = unwrapped is ExpressionSyntax me
                                    ? LowerExpr(me, scope, listOp, sm)
                                    : LowerPropertyExpr(unwrapped, scope, listOp, sm);
                                lowered.Parent = listOp;
                                listOp.AddListRef("Operands", lowered);
                            }
                            inner = listOp;
                        }
                    }
                    return ps.Repetition is not null
                        ? ApplySequenceRepetition(inner, ps.Repetition, expr, scope, parent, sm)
                        : inner;
                }
                case ClockingPropertyExprSyntax cp:
                    return LowerClocked(cp.Event, cp.Expr, expr, scope, parent, sm);
                case ClockingSequenceExprSyntax cs:
                    return LowerClocked(cs.Event, cs.Expr, expr, scope, parent, sm);
                case BinaryPropertyExprSyntax bp:
                {
                    int opType = bp.Op.Kind switch
                    {
                        TokenKind.OrMinusArrow => UhdmVpi.VpiOverlapImplyOp,
                        TokenKind.OrEqualsArrow => UhdmVpi.VpiNonOverlapImplyOp,
                        TokenKind.HashMinusHash => UhdmVpi.VpiOverlapFollowedByOp,
                        TokenKind.HashEqualsHash => UhdmVpi.VpiNonOverlapFollowedByOp,
                        TokenKind.AndKeyword => UhdmVpi.VpiLogAndOp,
                        TokenKind.OrKeyword => UhdmVpi.VpiLogOrOp,
                        TokenKind.IffKeyword => UhdmVpi.VpiIffOp,
                        TokenKind.ImpliesKeyword => UhdmVpi.VpiImplyOp,
                        TokenKind.UntilKeyword => UhdmVpi.VpiUntilOp,
                        TokenKind.SUntilKeyword => UhdmVpi.VpiSUntilOp,
                        TokenKind.UntilWithKeyword => UhdmVpi.VpiUntilWithOp,
                        TokenKind.SUntilWithKeyword => UhdmVpi.VpiSUntilWithOp,
                        _ => UhdmVpi.VpiLogAndOp,
                    };
                    if (opType is UhdmVpi.VpiSUntilOp or UhdmVpi.VpiSUntilWithOp)
                        RequireTiming(bp.Op, sm, bp.Op.ValueText);
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", opType);
                    if (bp.Left is not null) op.AddListRef("Operands", LowerPropertyExpr(bp.Left, scope, op, sm));
                    if (bp.Right is not null) op.AddListRef("Operands", LowerPropertyExpr(bp.Right, scope, op, sm));
                    return op;
                }
                case BinarySequenceExprSyntax bs:
                {
                    int opType = bs.Op.Kind switch
                    {
                        TokenKind.OrKeyword => UhdmVpi.VpiLogOrOp,
                        TokenKind.ThroughoutKeyword => UhdmVpi.VpiThroughoutOp,
                        TokenKind.IntersectKeyword => UhdmVpi.VpiIntersectOp,
                        TokenKind.WithinKeyword => UhdmVpi.VpiWithinOp,
                        _ => UhdmVpi.VpiLogAndOp,
                    };
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", opType);
                    if (bs.Left is not null) op.AddListRef("Operands", LowerPropertyExpr(bs.Left, scope, op, sm));
                    if (bs.Right is not null) op.AddListRef("Operands", LowerPropertyExpr(bs.Right, scope, op, sm));
                    return op;
                }
                case FirstMatchSequenceExprSyntax fm:
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiFirstMatchOp);
                    if (fm.Expr is not null) op.AddListRef("Operands", LowerPropertyExpr(fm.Expr, scope, op, sm));
                    return op;
                }
                case AcceptOnPropertyExprSyntax ao:
                {
                    int opType = ao.Keyword.Kind switch
                    {
                        TokenKind.RejectOnKeyword => UhdmVpi.VpiRejectOnOp,
                        TokenKind.SyncAcceptOnKeyword => UhdmVpi.VpiSyncAcceptOnOp,
                        TokenKind.SyncRejectOnKeyword => UhdmVpi.VpiSyncRejectOnOp,
                        _ => UhdmVpi.VpiAcceptOnOp,
                    };
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", opType);
                    if (ao.Condition is not null) op.AddListRef("Operands", LowerExpr(ao.Condition, scope, op, sm));
                    if (ao.Expr is not null) op.AddListRef("Operands", LowerPropertyExpr(ao.Expr, scope, op, sm));
                    return op;
                }
                case UnaryPropertyExprSyntax up:
                {
                    int opType = up.Op.Kind switch
                    {
                        TokenKind.NotKeyword => UhdmVpi.VpiNotOp,
                        TokenKind.NextTimeKeyword => UhdmVpi.VpiNexttimeOp,
                        TokenKind.SNextTimeKeyword => UhdmVpi.VpiSNexttimeOp,
                        TokenKind.AlwaysKeyword => UhdmVpi.VpiAlwaysOp,
                        TokenKind.SAlwaysKeyword => UhdmVpi.VpiSAlwaysOp,
                        TokenKind.EventuallyKeyword => UhdmVpi.VpiEventuallyOp,
                        TokenKind.SEventuallyKeyword => UhdmVpi.VpiSEventuallyOp,
                        _ => UhdmVpi.VpiNotOp,
                    };
                    if (opType == UhdmVpi.VpiSEventuallyOp) RequireTiming(up.Op, sm, "s_eventually");
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", opType);
                    if (up.Expr is not null) op.AddListRef("Operands", LowerPropertyExpr(up.Expr, scope, op, sm));
                    return op;
                }
                case UnarySelectPropertyExprSyntax usp:
                {
                    int opType = usp.Op.Kind switch
                    {
                        TokenKind.NextTimeKeyword => UhdmVpi.VpiNexttimeOp,
                        TokenKind.SNextTimeKeyword => UhdmVpi.VpiSNexttimeOp,
                        TokenKind.AlwaysKeyword => UhdmVpi.VpiAlwaysOp,
                        TokenKind.SAlwaysKeyword => UhdmVpi.VpiSAlwaysOp,
                        TokenKind.EventuallyKeyword => UhdmVpi.VpiEventuallyOp,
                        TokenKind.SEventuallyKeyword => UhdmVpi.VpiSEventuallyOp,
                        _ => UhdmVpi.VpiAlwaysOp,
                    };
                    if (opType == UhdmVpi.VpiSEventuallyOp) RequireTiming(usp.Op, sm, "s_eventually");
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", opType);
                    if (usp.Expr is not null) op.AddListRef("Operands", LowerPropertyExpr(usp.Expr, scope, op, sm));
                    if (usp.Selector is not null)
                        op.AddListRef("Operands", LowerSvaRange(usp.Selector, Token.Empty, expr, scope, op, sm));
                    return op;
                }
                case StrongWeakPropertyExprSyntax sw:
                {
                    int opType = sw.Keyword.Kind == TokenKind.StrongKeyword
                        ? UhdmVpi.VpiStrongOp
                        : UhdmVpi.VpiWeakOp;
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", opType);
                    if (sw.Expr is not null) op.AddListRef("Operands", LowerPropertyExpr(sw.Expr, scope, op, sm));
                    return op;
                }
                case ConditionalPropertyExprSyntax cp:
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", cp.ElseClause is not null ? UhdmVpi.VpiIfElseOp : UhdmVpi.VpiIfOp);
                    if (cp.Condition is not null) op.AddListRef("Operands", LowerExpr(cp.Condition, scope, op, sm));
                    if (cp.Expr is not null) op.AddListRef("Operands", LowerPropertyExpr(cp.Expr, scope, op, sm));
                    if (cp.ElseClause?.Expr is not null) op.AddListRef("Operands", LowerPropertyExpr(cp.ElseClause.Expr, scope, op, sm));
                    return op;
                }
                case CasePropertyExprSyntax cpExpr:
                {
                    var cnode = db.Create(UhdmObjectType.CaseProperty);
                    cnode.Parent = parent;
                    SetLoc(cnode, cpExpr, sm);
                    if (cpExpr.Expr is not null) cnode.SetRef("VpiCondition", LowerExpr(cpExpr.Expr, scope, cnode, sm));
                    foreach (var pitem in cpExpr.Items.Items)
                    {
                        var cpi = db.Create(UhdmObjectType.CasePropertyItem);
                        cpi.Parent = cnode;
                        SetLoc(cpi, pitem, sm);
                        if (pitem is StandardPropertyCaseItemSyntax spci)
                        {
                            foreach (var ex in spci.Expressions.Nodes)
                                cpi.AddListRef("Expressions", LowerExpr(ex, scope, cpi, sm));
                            cpi.SetRef("Property_expr", LowerPropertyExpr(spci.Expr, scope, cpi, sm));
                        }
                        else if (pitem is DefaultPropertyCaseItemSyntax dpci)
                        {
                            cpi.SetRef("Property_expr", LowerPropertyExpr(dpci.Expr, scope, cpi, sm));
                        }
                        cnode.AddListRef("Case_property_items", cpi);
                    }
                    return cnode;
                }
                case DelayedSequenceExprSyntax ds:
                {
                    UhdmNode? cur = ds.First is not null ? LowerPropertyExpr(ds.First, scope, parent, sm) : null;
                    for (int ei = 0; ei < ds.Elements.Count; ei++)
                    {
                        var elem = ds.Elements[ei];
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, expr, sm);
                        op.SetInt("VpiOpType", UhdmVpi.VpiCycleDelayOp);
                        UhdmNode rng;
                        if (elem.DelayVal is not null)
                        {
                            rng = db.Create(UhdmObjectType.Range);
                            rng.Parent = op;
                            SetLoc(rng, elem.DelayVal, sm);
                            rng.SetRef("Left_expr", LowerSvaBound(elem.DelayVal, scope, rng, sm));
                            rng.SetRef("Right_expr", LowerSvaBound(elem.DelayVal, scope, rng, sm));
                        }
                        else
                        {
                            rng = LowerSvaRange(elem.Range, elem.Op, expr, scope, op, sm);
                        }
                        if (cur is not null)
                        {
                            cur.Parent = op;
                            op.AddListRef("Operands", cur);
                        }
                        op.AddListRef("Operands", rng);
                        if (elem.Expr is not null)
                            op.AddListRef("Operands", LowerPropertyExpr(elem.Expr, scope, op, sm));
                        cur = op;
                    }
                    return cur ?? MakeSvaIntConst(1, 1, parent);
                }
                case InvocationExpressionSyntax inv:
                {
                    string? pkgOpt = null;
                    string callee = string.Empty;
                    if (inv.Left is IdentifierNameSyntax cid)
                        callee = cid.Identifier.ValueText;
                    else if (inv.Left is ScopedNameSyntax { Left: IdentifierNameSyntax p, Right: IdentifierNameSyntax s } scn && scn.Separator.Kind != TokenKind.Dot)
                    {
                        pkgOpt = p.Identifier.ValueText;
                        callee = s.Identifier.ValueText;
                    }
                    PropertyDeclarationSyntax? xmodProp = null;
                    SequenceDeclarationSyntax? xmodSeq = null;
                    if (callee.Length == 0 && letDepth < 16)
                    {
                        var xparts = new List<string>();
                        if (CollectDottedParts(inv.Left, xparts) && xparts.Count >= 2)
                        {
                            callee = xparts[^1];
                            LookupModulePropSeq(xparts[^2], callee, out xmodProp, out xmodSeq);
                        }
                    }
                    if (xmodProp is not null)
                    {
                        PushAssertionArgs(xmodProp.PortList, inv.Arguments);
                        letDepth++;
                        var outN = xmodProp.Variables.Items.Length > 0
                            ? LowerPropertyDeclWithLocals(xmodProp, scope, parent, sm)
                            : LowerInlinedPropertySpec(xmodProp.PropertySpec, scope, parent, sm);
                        letDepth--;
                        PopAssertionArgs();
                        return outN;
                    }
                    if (xmodSeq is not null)
                    {
                        PushAssertionArgs(xmodSeq.PortList, inv.Arguments);
                        letDepth++;
                        var outN = LowerPropertyExpr(xmodSeq.SeqExpr, scope, parent, sm);
                        letDepth--;
                        PopAssertionArgs();
                        return outN;
                    }
                    if (callee.Length > 0 && letDepth < 16)
                    {
                        if (LookupPropDecl(pkgOpt, callee, scope) is { } pd)
                        {
                            PushAssertionArgs(pd.PortList, inv.Arguments);
                            letDepth++;
                            var outN = pd.Variables.Items.Length > 0
                                ? LowerPropertyDeclWithLocals(pd, scope, parent, sm)
                                : LowerInlinedPropertySpec(pd.PropertySpec, scope, parent, sm);
                            letDepth--;
                            PopAssertionArgs();
                            return outN;
                        }
                        if (LookupSeqDecl(pkgOpt, callee, scope) is { } sd)
                        {
                            PushAssertionArgs(sd.PortList, inv.Arguments);
                            letDepth++;
                            var outN = LowerPropertyExpr(sd.SeqExpr, scope, parent, sm);
                            letDepth--;
                            PopAssertionArgs();
                            return outN;
                        }
                    }
                    return LowerExpr(inv, scope, parent, sm);
                }
                case IdentifierNameSyntax id:
                {
                    string nm = id.Identifier.ValueText;
                    if (TryLookupLetArgPop(nm, out var subst, out var tail))
                    {
                        letDepth++;
                        var outN = LowerPropertyExpr(subst, ScopeOfArgument(nm, tail, scope), parent, sm);
                        letDepth--;
                        RestoreLetArgFrames(tail);
                        return outN;
                    }
                    if (scope.LookupDecl(nm) is { } decl && !(letDepth < 16 && DependsOnClock(decl) && clockedInlines.Add(decl)))
                    {
                        if (decl.ObjectType == UhdmObjectType.PropertyDecl)
                        {
                            var pinst = db.Create(UhdmObjectType.PropertyInst);
                            pinst.Parent = parent;
                            SetLoc(pinst, expr, sm);
                            pinst.SetString("VpiName", nm);
                            pinst.SetRef("Property_decl", decl);
                            return pinst;
                        }
                        if (decl.ObjectType == UhdmObjectType.SequenceDecl)
                        {
                            var sinst = db.Create(UhdmObjectType.SequenceInst);
                            sinst.Parent = parent;
                            SetLoc(sinst, expr, sm);
                            sinst.SetString("VpiName", nm);
                            sinst.SetRef("Sequence_decl", decl);
                            return sinst;
                        }
                    }
                    if (letDepth < 16)
                    {
                        if (LookupPropDecl(null, nm, scope) is { } pd)
                        {
                            letDepth++;
                            var outN = pd.Variables.Items.Length > 0
                                ? LowerPropertyDeclWithLocals(pd, scope, parent, sm)
                                : LowerInlinedPropertySpec(pd.PropertySpec, scope, parent, sm);
                            letDepth--;
                            if (scope.LookupDecl(nm) is { } done) clockedInlines.Remove(done);
                            return outN;
                        }
                        if (LookupSeqDecl(null, nm, scope) is { } sd)
                        {
                            letDepth++;
                            var outN = LowerPropertyExpr(sd.SeqExpr, scope, parent, sm);
                            letDepth--;
                            if (scope.LookupDecl(nm) is { } done) clockedInlines.Remove(done);
                            return outN;
                        }
                    }
                    return LowerExpr(id, scope, parent, sm);
                }
                case ScopedNameSyntax { Left: IdentifierNameSyntax pkgS, Right: IdentifierNameSyntax symS } scProp when letDepth < 16:
                {
                    string pn = pkgS.Identifier.ValueText, sn = symS.Identifier.ValueText;
                    if (LookupPropDecl(pn, sn, scope) is { } pd)
                    {
                        letDepth++;
                        var outN = pd.Variables.Items.Length > 0
                            ? LowerPropertyDeclWithLocals(pd, scope, parent, sm)
                            : LowerInlinedPropertySpec(pd.PropertySpec, scope, parent, sm);
                        letDepth--;
                        return outN;
                    }
                    if (LookupSeqDecl(pn, sn, scope) is { } sd)
                    {
                        letDepth++;
                        var outN = LowerPropertyExpr(sd.SeqExpr, scope, parent, sm);
                        letDepth--;
                        return outN;
                    }
                    return LowerExpr(scProp, scope, parent, sm);
                }
                case MemberAccessExpressionSyntax xmae when letDepth < 16:
                {
                    var mparts = new List<string>();
                    if (CollectDottedParts(xmae, mparts) && mparts.Count >= 2)
                    {
                        LookupModulePropSeq(mparts[^2], mparts[^1], out var mp, out var ms);
                        if (mp is not null)
                        {
                            PushAssertionArgs(mp.PortList, null);
                            letDepth++;
                            var outN = mp.Variables.Items.Length > 0
                                ? LowerPropertyDeclWithLocals(mp, scope, parent, sm)
                                : LowerInlinedPropertySpec(mp.PropertySpec, scope, parent, sm);
                            letDepth--;
                            PopAssertionArgs();
                            return outN;
                        }
                        if (ms is not null)
                        {
                            PushAssertionArgs(ms.PortList, null);
                            letDepth++;
                            var outN = LowerPropertyExpr(ms.SeqExpr, scope, parent, sm);
                            letDepth--;
                            PopAssertionArgs();
                            return outN;
                        }
                    }
                    return LowerExpr(xmae, scope, parent, sm);
                }
                case ExpressionSyntax e:
                    return LowerExpr(e, scope, parent, sm);
                default:
                    return MakeSvaIntConst(1, 1, parent);
            }
        }
    }
}
