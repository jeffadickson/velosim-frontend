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
        private UhdmNode? LowerStmt(StatementSyntax? stmt, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (stmt is null) return null;
            switch (stmt)
            {
                // Preserve operand-free child controls for scheduler consumers.
                case WaitForkStatementSyntax:
                case DisableForkStatementSyntax:
                case EmptyStatementSyntax:
                {
                    var n = db.Create(stmt.Kind switch
                    {
                        SyntaxKind.WaitForkStatement => UhdmObjectType.WaitFork,
                        SyntaxKind.DisableForkStatement => UhdmObjectType.DisableFork,
                        _ => UhdmObjectType.NullStmt,
                    });
                    n.Parent = parent;
                    SetLoc(n, stmt, sm);
                    return n;
                }
                case BlockStatementSyntax blk:
                {
                    bool hasName = blk.BlockName is not null && !blk.BlockName.Name.IsEmpty;
                    bool isFork = blk.Kind == SyntaxKind.ParallelBlockStatement;
                    var kind = isFork
                        ? (hasName ? UhdmObjectType.NamedFork : UhdmObjectType.ForkStmt)
                        : (hasName ? UhdmObjectType.NamedBegin : UhdmObjectType.Begin);
                    var b = db.Create(kind);
                    b.Parent = parent;
                    SetLoc(b, blk, sm);
                    // Preserve the parent barrier independently of the block name.
                    if (isFork)
                        b.SetInt("VpiJoinType", blk.End.Kind switch
                        {
                            TokenKind.JoinNoneKeyword => UhdmVpi.VpiJoinNone,
                            TokenKind.JoinAnyKeyword => UhdmVpi.VpiJoinAny,
                            _ => UhdmVpi.VpiJoin,
                        });
                    if (hasName) b.SetString("VpiName", blk.BlockName!.Name.ValueText);
                    var blkScope = new ScopeContext
                    {
                        ScopeNode = b,
                        Parent = scope,
                        HierPath = hasName ? scope.HierPath + "." + blk.BlockName!.Name.ValueText : scope.HierPath,
                    };
                    foreach (var item in blk.Items.Items)
                    {
                        if (item is TypedefDeclarationSyntax alias && alias.Dimensions.Count==0)
                        {
                            // Keep a class alias attached to its canonical typespec.
                            var resolved=ResolveDataType(alias.Type,blkScope,b,sm);
                            if (resolved.Typespec==null || !blkScope.Typedefs.TryAdd(alias.Name.ValueText,resolved))
                                AddError($"VFE_UNSUPPORTED_BLOCK_TYPEDEF {b.File}:{b.LineNo} {alias.Name.ValueText}");
                        }
                        else if (item is DataDeclarationSyntax dd)
                        {
                            var ti = ResolveDataType(dd.Type, blkScope, b, sm);
                            foreach (var d in dd.Declarators.Nodes)
                            {
                                var variable=EmitSignalDecl(blkScope,b,d.Name.ValueText,ti,false,d,false,sm);
                                MarkConstant(variable,dd);
                                if (dd.Modifiers.Tokens.Any(q=>q.Kind==TokenKind.AutomaticKeyword) &&
                                    IsSequence(variable) &&
                                    d.Initializer?.Expr is { } init &&
                                    init is ConcatenationExpressionSyntax or AssignmentPatternExpressionSyntax { Type:null,Pattern:SimpleAssignmentPatternSyntax })
                                {
                                    // Automatic block initializers follow prior
                                    // handle declarations at each activation.
                                    var assign=db.Create(UhdmObjectType.Assignment);
                                    assign.Parent=b;
                                    SetLoc(assign,d,sm);
                                    assign.SetBool("VpiBlocking",true);
                                    assign.SetRef("Lhs",MakeRefObj(variable.Name,variable,assign));
                                    assign.SetRef("Rhs",init is ConcatenationExpressionSyntax values
                                        ? QueueValues(values,blkScope,assign,sm) : LowerExpr(init,blkScope,assign,sm));
                                    b.AddListRef("Stmts",assign);
                                }
                                if (dd.Modifiers.Tokens.Any(q=>q.Kind==TokenKind.AutomaticKeyword))
                                    variable.SetBool("VpiAutomatic",true);
                            }
                        }
                        else if (item is StatementSyntax sub && LowerStmt(sub, blkScope, b, sm) is { } lowered)
                        {
                            b.AddListRef("Stmts", lowered);
                        }
                    }
                    return b;
                }
                case TimingControlStatementSyntax tcs:
                {
                    if (tcs.TimingControl is DelaySyntax dc)
                    {
                        var node = db.Create(UhdmObjectType.DelayControl);
                        node.Parent = parent;
                        SetLoc(node, tcs, sm);
                        node.SetString("VpiDelay", "#" + new SyntaxPrinter().Print(dc.DelayValue).ToString());
                        node.SetRef("Delay", LowerExpr(dc.DelayValue, scope, node, sm));
                        if (LowerStmt(tcs.Statement, scope, node, sm) is { } body) node.SetRef("Stmt", body);
                        return node;
                    }
                    var ec = db.Create(UhdmObjectType.EventControl);
                    ec.Parent = parent;
                    SetLoc(ec, tcs, sm);
                    if (tcs.TimingControl is EventControlWithExpressionSyntax ecwe && LowerEventExpr(ecwe.Expr, scope, ec, sm) is { } cond)
                        ec.SetRef("VpiCondition", cond);
                    else if (tcs.TimingControl is EventControlSyntax ecn)
                        ec.SetRef("VpiCondition", LowerExpr(ecn.EventName, scope, ec, sm));
                    if (LowerStmt(tcs.Statement, scope, ec, sm) is { } body2) ec.SetRef("Stmt", body2);
                    return ec;
                }
                case RandCaseStatementSyntax weighted:
                {
                    // Match the weighted CaseStmt representation used by
                    // randsequence. Keep explicit empty arms in the draw.
                    var node=db.Create(UhdmObjectType.CaseStmt);
                    node.Parent=parent;
                    SetLoc(node,weighted,sm);
                    node.SetInt("VpiRandType",2);
                    foreach (var item in weighted.Items.Items)
                    {
                        var arm=db.Create(UhdmObjectType.CaseItem);
                        arm.Parent=node;
                        SetLoc(arm,item,sm);
                        arm.AddListRef("VpiExprs",LowerExpr(item.Expr,scope,arm,sm));
                        if (LowerStmt(item.Statement,scope,arm,sm) is { } action) arm.SetRef("Stmt",action);
                        else AddError($"VFE_UNSUPPORTED_RANDCASE {arm.File}:{arm.LineNo} missing action");
                        node.AddListRef("Case_items",arm);
                    }
                    if (node.GetFieldList("Case_items").Count==0)
                        AddError($"VFE_UNSUPPORTED_RANDCASE {node.File}:{node.LineNo} no weighted arms");
                    return node;
                }
                case RandSequenceStatementSyntax seq:
                {
                    // Expand finite productions into ordinary UHDM statements.
                    // Keep runtime choices and fresh actions for repeated calls.
                    var defs = new Dictionary<string, ProductionSyntax>(StringComparer.Ordinal);
                    var active = new HashSet<string>(StringComparer.Ordinal);
                    bool Bound(ExpressionSyntax expr,ScopeContext context)
                    {
                        if (expr is not IdentifierNameSyntax id ||
                            context.LookupDecl(id.Identifier.ValueText) is not null || EvalConst(expr, context) is not null) return true;
                        var loc = db.Create(UhdmObjectType.UnsupportedExpr);
                        SetLoc(loc, expr, sm);
                        AddError($"VFE_RS_GUARD {loc.File}:{loc.LineNo} unresolved production guard {id.Identifier.ValueText}");
                        return false;
                    }
                    int budget = 4096;
                    string first = seq.FirstProduction.ValueText;
                    bool valid = true;
                    foreach (var def in seq.Productions.Items)
                    {
                        if (string.IsNullOrEmpty(first)) first = def.Name.ValueText;
                        valid &= defs.TryAdd(def.Name.ValueText, def);
                    }
                    UhdmNode? Invoke(RsProdItemSyntax call,UhdmNode owner,ScopeContext caller) =>
                        Expand(call.Name.ValueText,owner,caller,call.ArgList);

                    UhdmNode? Expand(string name,UhdmNode owner,ScopeContext caller,ArgumentListSyntax? args)
                    {
                        if (active.Count >= 32 || --budget < 0 || !active.Add(name) ||
                            !defs.TryGetValue(name,out var def) || def.DataType is not (null or {Kind:SyntaxKind.VoidType}) ||
                            def.Rules.FirstNode is null) return null;
                        var actuals=args?.Parameters.Nodes.ToArray() ?? [];
                        var ports=def.PortList?.Ports.Nodes.ToArray() ?? [];
                        if (actuals.Length>ports.Length) return null;

                        // Each expansion gets distinct automatic storage. Evaluate
                        // arguments once in caller scope before any production rule.
                        // Bodies use lexical scope, not the caller's parameters.
                        var local=scope;
                        UhdmNode? activation=null;
                        if (ports.Length!=0)
                        {
                            activation=db.Create(UhdmObjectType.Begin);
                            activation.Parent=owner;
                            SetLoc(activation,def,sm);
                            local=new ScopeContext {ScopeNode=activation,Parent=scope,HierPath=scope.HierPath};
                            for (int i=0;i<ports.Length;++i)
                            {
                                if (--budget<0 || ports[i] is not FunctionPortSyntax port ||
                                    !port.StaticKeyword.IsEmpty || !port.ConstKeyword.IsEmpty ||
                                    (!port.Direction.IsEmpty && port.Direction.Kind!=TokenKind.InputKeyword) ||
                                    port.DataType is not IntegerTypeSyntax {Kind:SyntaxKind.IntType} type ||
                                    type.Dimensions.Count!=0 || port.Declarator.Dimensions.Count!=0) return null;
                                var key=port.Declarator.Name.ValueText;
                                if (key.Length==0 || local.Decls.ContainsKey(key)) return null;
                                var value=i>=actuals.Length ? port.Declarator.Initializer?.Expr :
                                    actuals[i] is OrderedArgumentSyntax arg ? UnwrapPropExpr(arg.Expr) : null;
                                if (value==null) return null;
                                var assign=db.Create(UhdmObjectType.Assignment);
                                assign.Parent=activation;
                                SetLoc(assign,value,sm);
                                assign.SetBool("VpiBlocking",true);
                                assign.SetRef("Rhs",LowerExpr(value,i<actuals.Length ? caller : local,assign,sm));
                                var info=ResolveDataType(type,local,activation,sm);
                                var variable=CreateVarNode(info,key,activation);
                                SetLoc(variable,port,sm);
                                variable.SetBool("VpiAutomatic",true);
                                activation.AddListRef("Variables",variable);
                                local.Decls[key]=variable;
                                local.DeclTypes[key]=info;
                                assign.SetRef("Lhs",MakeRefObj(key,variable,assign));
                                activation.AddListRef("Stmts",assign);
                            }
                            owner=activation;
                        }
                        bool choice = def.Rules.Count > 1;
                        var root = db.Create(choice ? UhdmObjectType.CaseStmt : UhdmObjectType.Begin);
                        root.Parent = owner;
                        SetLoc(root, def, sm);
                        if (choice) root.SetInt("VpiRandType", 2);
                        foreach (var rule in def.Rules.Nodes)
                        {
                            var wc = rule.WeightClause;
                            if (rule.RandJoin is not null || (wc is not null && (!choice || wc.CodeBlock is not null))) return null;
                            var body = root;
                            if (choice)
                            {
                                var arm = db.Create(UhdmObjectType.CaseItem);
                                arm.Parent = root;
                                SetLoc(arm, rule, sm);
                                var weight = wc is null ? MakeUIntConst(1) : LowerExpr(wc.Weight, local, arm, sm);
                                weight.Parent = arm;
                                arm.AddListRef("VpiExprs", weight);
                                body = db.Create(UhdmObjectType.Begin);
                                body.Parent = arm;
                                SetLoc(body, rule, sm);
                                arm.SetRef("Stmt", body);
                                root.AddListRef("Case_items", arm);
                            }
                            foreach (var part in rule.Prods.Items)
                            {
                                if (--budget < 0) return null;
                                UhdmNode? n;
                                if (part is RsCodeBlockSyntax block)
                                {
                                    foreach (var action in block.Items.Items)
                                    {
                                        if (action is ConditionalStatementSyntax branch)
                                        {
                                            if (branch.Predicate.Conditions.FirstNode is not { } pred || !Bound(pred.Expr,local) ||
                                                branch.Statement is not ExpressionStatementSyntax ||
                                                branch.ElseClause?.Clause is not (null or ExpressionStatementSyntax)) return null;
                                        }
                                        else if (action is not ExpressionStatementSyntax) return null;
                                        if (--budget < 0 || LowerStmt((StatementSyntax)action, local, body, sm) is not { } a) return null;
                                        body.AddListRef("Stmts", a);
                                    }
                                    continue;
                                }
                                if (part is RsProdItemSyntax call) n = Invoke(call, body,local);
                                else if (part is RsRepeatSyntax or RsIfElseSyntax)
                                {
                                    var rep = part as RsRepeatSyntax;
                                    var cond = part as RsIfElseSyntax;
                                    var alt = cond?.ElseClause;
                                    n = db.Create(rep is not null ? UhdmObjectType.Repeat :
                                        alt is null ? UhdmObjectType.IfStmt : UhdmObjectType.IfElse);
                                    n.Parent = body;
                                    SetLoc(n, part, sm);
                                    var guard = rep?.Expr ?? cond!.Condition;
                                    if (!Bound(guard,local)) return null;
                                    n.SetRef("VpiCondition", LowerExpr(guard, local, n, sm));
                                    if (Invoke(rep?.Item ?? cond!.IfItem, n,local) is not { } yes) return null;
                                    n.SetRef("VpiStmt", yes);
                                    if (alt is not null)
                                    {
                                        if (Invoke(alt.Item, n,local) is not { } no) return null;
                                        n.SetRef("VpiElseStmt", no);
                                    }
                                }
                                else return null;
                                if (n is null) return null;
                                body.AddListRef("Stmts", n);
                            }
                        }
                        active.Remove(name);
                        if (activation==null) return root;
                        activation.AddListRef("Stmts",root);
                        return activation;
                    }
                    if (valid && Expand(first,parent,scope,null) is { } result) return result;
                    var bad = db.Create(UhdmObjectType.UnsupportedStmt);
                    bad.Parent = parent;
                    SetLoc(bad, stmt, sm);
                    AddError($"VFE_UNSUPPORTED_RANDSEQUENCE {bad.File}:{bad.LineNo} expected finite void productions with positional int inputs and expression actions (depth 32, budget 4096)");
                    return bad;
                }
                case ConditionalStatementSyntax cs:
                {
                    var c0 = cs.Predicate.Conditions.FirstNode;
                    // Direct constant string equality needs no numeric sizing.
                    bool KnownString(ExpressionSyntax v) =>
                        v.Kind is (SyntaxKind.StringLiteralExpression or SyntaxKind.IdentifierName) &&
                        EvalConstString(v, scope) is not null;
                    if (c0?.Expr is { } predicate &&
                        (predicate is IdentifierNameSyntax ||
                         (predicate is BinaryExpressionSyntax b &&
                          b.Kind is (SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression) &&
                          KnownString(b.Left) && KnownString(b.Right))) &&
                        EvalConst(predicate, scope) is long cv)
                    {
                        if (cv != 0) return LowerStmt(cs.Statement, scope, parent, sm);
                        if (cs.ElseClause?.Clause is StatementSyntax esConst)
                            return LowerStmt(esConst, scope, parent, sm);
                        var n = db.Create(UhdmObjectType.NullStmt);
                        n.Parent = parent;
                        SetLoc(n, cs, sm);
                        return n;
                    }
                    bool hasElse = cs.ElseClause is not null;
                    var node = db.Create(hasElse ? UhdmObjectType.IfElse : UhdmObjectType.IfStmt);
                    node.Parent = parent;
                    SetLoc(node, cs, sm);
                    if (cs.UniqueOrPriority.Kind is TokenKind.UniqueKeyword or TokenKind.Unique0Keyword)
                        node.SetInt("VpiQualifier", UhdmVpi.VpiUniqueQualifier);
                    else if (cs.UniqueOrPriority.Kind == TokenKind.PriorityKeyword)
                        node.SetInt("VpiQualifier", UhdmVpi.VpiPriorityQualifier);
                    AttachAttributes(node, cs.Attributes, scope, sm, out _, out _);
                    if (c0 is not null)
                        node.SetRef("VpiCondition", LowerExpr(c0.Expr, scope, node, sm));
                    if (LowerStmt(cs.Statement, scope, node, sm) is { } thenS) node.SetRef("VpiStmt", thenS);
                    if (hasElse && cs.ElseClause!.Clause is StatementSyntax es && LowerStmt(es, scope, node, sm) is { } elseS)
                        node.SetRef("VpiElseStmt", elseS);
                    return node;
                }
                case CaseStatementSyntax cs:
                {
                    var node = db.Create(UhdmObjectType.CaseStmt);
                    node.Parent = parent;
                    SetLoc(node, cs, sm);
                    long ctype = cs.MatchesOrInside.Kind == TokenKind.InsideKeyword
                        ? UhdmVpi.VpiCaseInside
                        : cs.CaseKeyword.Kind switch
                        {
                            TokenKind.CaseZKeyword => UhdmVpi.VpiCaseZ,
                            TokenKind.CaseXKeyword => UhdmVpi.VpiCaseX,
                            _ => UhdmVpi.VpiCaseExact,
                        };
                    node.SetInt("VpiCaseType", ctype);
                    AttachAttributes(node, cs.Attributes, scope, sm, out bool sawFullCase, out bool sawParallelCase);
                    long qual = cs.UniqueOrPriority.Kind switch
                    {
                        TokenKind.UniqueKeyword or TokenKind.Unique0Keyword => UhdmVpi.VpiUniqueQualifier,
                        TokenKind.PriorityKeyword => UhdmVpi.VpiPriorityQualifier,
                        _ when sawFullCase && sawParallelCase => UhdmVpi.VpiUniqueQualifier,
                        _ when sawFullCase => UhdmVpi.VpiPriorityQualifier,
                        _ => UhdmVpi.VpiNoQualifier,
                    };
                    if (qual != UhdmVpi.VpiNoQualifier)
                        node.SetInt("VpiQualifier", qual);
                    node.SetRef("VpiCondition", LowerExpr(cs.Expr, scope, node, sm));
                    foreach (var item in cs.Items.Items)
                    {
                        var ci = db.Create(UhdmObjectType.CaseItem);
                        ci.Parent = node;
                        SetLoc(ci, item, sm);
                        if (item is StandardCaseItemSyntax sci)
                        {
                            foreach (var e in sci.Expressions.Nodes)
                            {
                                if (e is ValueRangeExpressionSyntax vre)
                                {
                                    // Preserve order and dynamic bounds without enumerating.
                                    var range = db.Create(UhdmObjectType.Range);
                                    range.Parent = ci;
                                    SetLoc(range, e, sm);
                                    range.SetRef("Left_expr", LowerExpr(vre.Left, scope, range, sm));
                                    range.SetRef("Right_expr", LowerExpr(vre.Right, scope, range, sm));
                                    ci.AddListRef("VpiExprs", range);
                                }
                                else
                                {
                                    ci.AddListRef("VpiExprs", LowerExpr(e, scope, ci, sm));
                                }
                            }
                            if (sci.Clause is StatementSyntax st && LowerStmt(st, scope, ci, sm) is { } lowered) ci.SetRef("Stmt", lowered);
                        }
                        else if (item is DefaultCaseItemSyntax dci && dci.Clause is StatementSyntax st2 && LowerStmt(st2, scope, ci, sm) is { } lowered2)
                        {
                            ci.SetRef("Stmt", lowered2);
                        }
                        node.AddListRef("Case_items", ci);
                    }
                    return node;
                }
                case ForLoopStatementSyntax fl:
                {
                    var node = db.Create(UhdmObjectType.ForStmt);
                    node.Parent = parent;
                    SetLoc(node, fl, sm);
                    var loopScope = new ScopeContext { ScopeNode = node, Parent = scope, HierPath = scope.HierPath };
                    foreach (var initN in fl.Initializers.Nodes)
                    {
                        if (initN is ForVariableDeclarationSyntax fvd)
                        {
                            var ti = ResolveDataType(fvd.Type, loopScope, node, sm);
                            string vname = fvd.Declarator.Name.ValueText;
                            var v = EmitSignalDecl(loopScope, node, vname, ti, false, fvd.Declarator, true, sm);
                            if (fvd.Declarator.Initializer?.Expr is { } ie)
                            {
                                var asgn = db.Create(UhdmObjectType.Assignment);
                                asgn.Parent = node;
                                asgn.SetBool("VpiBlocking", true);
                                asgn.SetRef("Lhs", MakeRefObj(vname, v, asgn));
                                asgn.SetRef("Rhs", LowerExpr(ie, loopScope, asgn, sm));
                                node.AddListRef("VpiForInitStmts", asgn);
                                node.SetRef("VpiForInitStmt", asgn);
                            }
                        }
                        else if (initN is ExpressionSyntax ie && LowerExprAsStmt(ie, loopScope, node, sm) is { } asgn)
                        {
                            node.AddListRef("VpiForInitStmts", asgn);
                            node.SetRef("VpiForInitStmt", asgn);
                        }
                    }
                    if (fl.StopExpr is not null) node.SetRef("VpiCondition", LowerExpr(fl.StopExpr, loopScope, node, sm));
                    foreach (var stepN in fl.Steps.Nodes)
                    {
                        if (LowerExprAsStmt(stepN, loopScope, node, sm) is { } asgn)
                        {
                            node.AddListRef("VpiForIncStmts", asgn);
                            node.SetRef("VpiForIncStmt", asgn);
                        }
                    }
                    if (LowerStmt(fl.Statement, loopScope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case ForeachLoopStatementSyntax fe:
                {
                    var firstVar = fe.LoopList?.LoopVariables.FirstNode;
                    if (fe.LoopList is null || firstVar is null)
                        return LowerStmt(fe.Statement, scope, parent, sm);
                    string arrName = fe.LoopList.ArrayName is IdentifierNameSyntax aid ? aid.Identifier.ValueText : string.Empty;
                    long leftB = 0, rightB = 0;
                    // A member path needs an evaluated receiver. Never turn
                    // an empty dynamic array into one unconditional iteration.
                    bool runtimeBound=arrName.Length==0 ||
                        scope.LookupDecl(arrName)?.GetFieldInt("VpiArrayType") is
                            UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray;
                    if (!runtimeBound && scope.LookupArrayDims(arrName) is ArrayDimInfo ad && ad.Dims.Length > 0)
                    {
                        leftB = ad.Dims[0].Left; rightB = ad.Dims[0].Right;
                    }
                    else if (!runtimeBound && scope.LookupDeclType(arrName) is TypeInfo dti)
                    {
                        leftB = dti.HasExplicitRange ? dti.Left : dti.Width - 1;
                        rightB = dti.HasExplicitRange ? dti.Right : 0;
                    }
                    string vname = ExtractNameText(firstVar);
                    if (vname.Length == 0) vname = "_fe_i";
                    var node = db.Create(UhdmObjectType.ForStmt);
                    node.Parent = parent;
                    SetLoc(node, fe, sm);
                    var loopScope = new ScopeContext { ScopeNode = node, Parent = scope, HierPath = scope.HierPath };
                    UhdmNode modOwner = node;
                    for (var sc = scope; sc is not null; sc = sc.Parent)
                    {
                        if (sc.ScopeNode is not null && sc.ScopeNode.ObjectType == UhdmObjectType.ModuleInst)
                        {
                            modOwner = sc.ScopeNode;
                            break;
                        }
                    }
                    var intTs = db.Create(UhdmObjectType.IntTypespec);
                    intTs.Parent = modOwner;
                    intTs.SetBool("VpiSigned", true);
                    var intTi = new TypeInfo { Typespec = intTs, Width = 32, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.IntVar };
                    if (AssociativeLoop(fe,scope,loopScope,node,intTi,vname,sm)) return node;
                    // The native reader coalesces same-name module declarations
                    // for non-ANSI ports. Give each lowered loop private storage,
                    // while lookup inside its lexical body still uses the source name.
                    var v = EmitSignalDecl(loopScope, modOwner, vname, intTi, false, null, true, sm);
                    foreachStorage.Add(v);
                    v.SetString("VpiName","$vfe$foreach$"+foreachStorage.Count+"$"+vname);
                    SetLoc(v,firstVar,sm);

                    var initA = db.Create(UhdmObjectType.Assignment);
                    initA.Parent = node;
                    initA.SetBool("VpiBlocking", true);
                    initA.SetRef("Lhs", MakeRefObj(vname, v, initA));
                    var initC = MakeUIntConst(leftB, 32, leftB < 0);
                    initC.Parent = initA;
                    initA.SetRef("Rhs", initC);
                    node.AddListRef("VpiForInitStmts", initA);
                    node.SetRef("VpiForInitStmt", initA);

                    bool asc = leftB <= rightB;
                    var cond = db.Create(UhdmObjectType.Operation);
                    cond.Parent = node;
                    cond.SetInt("VpiOpType", runtimeBound ? UhdmVpi.VpiLtOp : asc ? UhdmVpi.VpiLeOp : UhdmVpi.VpiGeOp);
                    cond.AddListRef("Operands", MakeRefObj(vname, v, cond));
                    var boundC = runtimeBound ? db.Create(UhdmObjectType.MethodFuncCall) : MakeUIntConst(rightB, 32, rightB < 0);
                    if (runtimeBound)
                    {
                        SetLoc(boundC,fe,sm);
                        boundC.SetString("VpiName","size");
                        boundC.SetRef("Prefix",LowerExpr(fe.LoopList.ArrayName,scope,boundC,sm));
                    }
                    boundC.Parent = cond;
                    cond.AddListRef("Operands", boundC);
                    node.SetRef("VpiCondition", cond);

                    var incA = db.Create(UhdmObjectType.Assignment);
                    incA.Parent = node;
                    incA.SetBool("VpiBlocking", true);
                    incA.SetRef("Lhs", MakeRefObj(vname, v, incA));
                    var stepOp = db.Create(UhdmObjectType.Operation);
                    stepOp.Parent = incA;
                    stepOp.SetInt("VpiOpType", asc ? UhdmVpi.VpiAddOp : UhdmVpi.VpiSubOp);
                    stepOp.AddListRef("Operands", MakeRefObj(vname, v, stepOp));
                    var oneC = MakeUIntConst(1, 32, false);
                    oneC.Parent = stepOp;
                    stepOp.AddListRef("Operands", oneC);
                    incA.SetRef("Rhs", stepOp);
                    node.AddListRef("VpiForIncStmts", incA);
                    node.SetRef("VpiForIncStmt", incA);

                    if (LowerStmt(fe.Statement, loopScope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case LoopStatementSyntax lp:
                {
                    var node = db.Create(lp.RepeatOrWhile.Kind == TokenKind.WhileKeyword ? UhdmObjectType.WhileStmt : UhdmObjectType.Repeat);
                    node.Parent = parent;
                    SetLoc(node, lp, sm);
                    node.SetRef("VpiCondition", LowerExpr(lp.Expr, scope, node, sm));
                    if (LowerStmt(lp.Statement, scope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case WaitStatementSyntax wait:
                {
                    // Preserve the suspension point independently of the body.
                    var node = db.Create(UhdmObjectType.WaitStmt);
                    node.Parent = parent;
                    SetLoc(node, wait, sm);
                    node.SetRef("VpiCondition", LowerExpr(wait.Expr, scope, node, sm));
                    if (LowerStmt(wait.Statement, scope, node, sm) is { } body)
                        node.SetRef("VpiStmt", body);
                    return node;
                }
                case DoWhileStatementSyntax dw:
                {
                    var node = db.Create(UhdmObjectType.DoWhile);
                    node.Parent = parent;
                    SetLoc(node, dw, sm);
                    node.SetRef("VpiCondition", LowerExpr(dw.Expr, scope, node, sm));
                    if (LowerStmt(dw.Statement, scope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case ForeverStatementSyntax fs:
                {
                    var node = db.Create(UhdmObjectType.ForeverStmt);
                    node.Parent = parent;
                    SetLoc(node, fs, sm);
                    if (LowerStmt(fs.Statement, scope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case JumpStatementSyntax js:
                {
                    var node = db.Create(js.BreakOrContinue.Kind == TokenKind.BreakKeyword ? UhdmObjectType.BreakStmt : UhdmObjectType.ContinueStmt);
                    node.Parent = parent;
                    SetLoc(node, js, sm);
                    return node;
                }
                case ImmediateAssertionStatementSyntax ia:
                {
                    var ot = ia.Kind switch
                    {
                        SyntaxKind.ImmediateAssertStatement => UhdmObjectType.ImmediateAssert,
                        SyntaxKind.ImmediateAssumeStatement => UhdmObjectType.ImmediateAssume,
                        _ => UhdmObjectType.ImmediateCover,
                    };
                    var node = db.Create(ot);
                    node.Parent = parent;
                    SetLoc(node, ia, sm);
                    if (ia.Label is not null && !ia.Label.Name.IsEmpty)
                        node.SetString("VpiName", ia.Label.Name.ValueText);
                    AttachAttributes(node, ia.Attributes, scope, sm, out _, out _);
                    if (ia.Expr?.Expression is { } ie)
                        node.SetRef("Expr", LowerExpr(ie, scope, node, sm));
                    if (ia.Action is not null)
                    {
                        if (ia.Action.Statement is not null and not EmptyStatementSyntax &&
                            LowerStmt(ia.Action.Statement, scope, node, sm) is { } st)
                            node.SetRef("Stmt", st);
                        if (ot != UhdmObjectType.ImmediateCover && ia.Action.ElseClause?.Clause is StatementSyntax es &&
                            LowerStmt(es, scope, node, sm) is { } est)
                            node.SetRef("Else_stmt", est);
                    }
                    return node;
                }
                case ConcurrentAssertionStatementSyntax cas:
                    return LowerConcurrentAssertion(cas, null, cas, scope, parent, sm);
                case ReturnStatementSyntax rs:
                {
                    var node = db.Create(UhdmObjectType.ReturnStmt);
                    node.Parent = parent;
                    SetLoc(node, rs, sm);
                    if (rs.ReturnValue is not null) node.SetRef("VpiCondition", LowerExpr(rs.ReturnValue, scope, node, sm));
                    return node;
                }
                case VoidCastedCallStatementSyntax ignored:
                    // Discarding a result still executes the call.
                    return LowerExprAsStmt(ignored.Expr, scope, parent, sm);
                case ExpressionStatementSyntax es:
                    return LowerExprAsStmt(es.Expr, scope, parent, sm);
                default:
                {
                    var n = db.Create(UhdmObjectType.NullStmt);
                    n.Parent = parent;
                    SetLoc(n, stmt, sm);
                    return n;
                }
            }
        }

        // A typed map's domain is its keys, not its element sequence.
        private static bool IsSequence(UhdmNode? declaration) =>
            declaration?.ObjectType==UhdmObjectType.ArrayVar &&
            declaration.GetFieldInt("VpiArrayType") is UhdmVpi.VpiQueueArray or
                UhdmVpi.VpiDynamicArray or UhdmVpi.VpiStaticArray;

        // Use the same class declaration walk for container assignments
        // and foreach. The receiver is evaluated once in the emitted access.
        private UhdmNode? LookupContainer(ExpressionSyntax expression,ScopeContext outer)
        {
            List<string> parts=[];
            if (!CollectDottedParts(expression,parts) || parts.Count==0) return null;
            var map=outer.LookupDecl(parts[0]);
            foreach (var part in parts.Skip(1))
            {
                if (map?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn") is not { } cls ||
                    !classEnvironments.TryGetValue(cls,out var environment)) return null;
                map=environment.LookupDecl(part);
            }
            return map;
        }

        // Unpacked singleton concatenation constructs one queue entry.
        // The ordinary scalar concatenation simplifier drops its braces.
        private UhdmNode QueueValues(ConcatenationExpressionSyntax values,ScopeContext scope,UhdmNode owner,SourceManager sm)
        {
            var op=db.Create(UhdmObjectType.Operation);
            op.Parent=owner;
            SetLoc(op,values,sm);
            op.SetInt("VpiOpType",UhdmVpi.VpiConcatOp);
            foreach (var value in values.Expressions.Nodes)
                op.AddListRef("Operands",LowerExpr(value,scope,op,sm));
            return op;
        }

        private UhdmNode LowerExprAsStmt(ExpressionSyntax expr, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            // A zero-argument system task is legal without parentheses.
            // Dropping $stop here can turn a failed check into a success.
            if (expr is SystemNameSyntax system)
            {
                var task=db.Create(UhdmObjectType.SysTaskCall);
                task.Parent=parent;
                SetLoc(task,expr,sm);
                task.SetString("VpiName",system.SystemIdentifier.ValueText);
                return task;
            }
            if (expr is InvocationExpressionSyntax free &&
                ScopeTuple(free,null,scope,parent,sm,true) is { } tuple) return tuple;
            if (expr is ArrayOrRandomizeMethodExpressionSyntax aw &&
                SelectedDraw(aw,scope,parent,sm,true) is { } draw) return draw;
            if (expr is BinaryExpressionSyntax bin && bin.Kind is SyntaxKind.AssignmentExpression or SyntaxKind.NonblockingAssignmentExpression
                or SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression
                or SyntaxKind.MultiplyAssignmentExpression or SyntaxKind.DivideAssignmentExpression
                or SyntaxKind.ModAssignmentExpression or SyntaxKind.AndAssignmentExpression
                or SyntaxKind.OrAssignmentExpression or SyntaxKind.XorAssignmentExpression
                or SyntaxKind.LogicalLeftShiftAssignmentExpression or SyntaxKind.LogicalRightShiftAssignmentExpression
                or SyntaxKind.ArithmeticLeftShiftAssignmentExpression or SyntaxKind.ArithmeticRightShiftAssignmentExpression)
            {
                var asgn = db.Create(UhdmObjectType.Assignment);
                asgn.Parent = parent;
                SetLoc(asgn, expr, sm);
                asgn.SetBool("VpiBlocking", bin.Kind != SyntaxKind.NonblockingAssignmentExpression);
                var lhs = LowerExpr(bin.Left, scope, asgn, sm);
                var rhs = bin.Right is ConcatenationExpressionSyntax values &&
                    LookupContainer(bin.Left,scope)?.GetFieldInt("VpiArrayType")==UhdmVpi.VpiQueueArray ?
                    QueueValues(values,scope,asgn,sm) :
                    bin.Right is AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax pattern} &&
                    lhs.ObjectType==UhdmObjectType.RefObj && lhs.GetFieldRef("Actual_group") is { } map &&
                    associativeKeys.ContainsKey(map) ? MapPattern(map,lhs,pattern,scope,asgn,sm) :
                    LowerExpr(bin.Right, scope, asgn, sm);
                long compOp = CompoundAssignOp(bin.Kind);
                if (compOp != 0)
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = asgn;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", compOp);
                    // The assignment owns the lvalue. Reuse its identity for the implicit read.
                    op.AddListRef("Operands", lhs);
                    op.AddListRef("Operands", rhs);
                    rhs = op;
                }
                asgn.SetRef("Lhs", lhs);
                asgn.SetRef("Rhs", rhs);
                return WithFixedRow(asgn,lhs,parent,sm,expr);
            }
            if (expr.Kind is SyntaxKind.PostincrementExpression or SyntaxKind.PostdecrementExpression
                or SyntaxKind.UnaryPreincrementExpression or SyntaxKind.UnaryPredecrementExpression)
            {
                var operand = expr is PostfixUnaryExpressionSyntax post ? post.Operand : ((PrefixUnaryExpressionSyntax)expr).Operand;
                bool isInc = expr.Kind is SyntaxKind.PostincrementExpression or SyntaxKind.UnaryPreincrementExpression;
                var asgn = db.Create(UhdmObjectType.Assignment);
                asgn.Parent = parent;
                SetLoc(asgn, expr, sm);
                asgn.SetBool("VpiBlocking", true);
                var lhs = LowerExpr(operand, scope, asgn, sm);
                asgn.SetRef("Lhs", lhs);
                var op = db.Create(UhdmObjectType.Operation);
                op.Parent = asgn;
                op.SetInt("VpiOpType", isInc ? UhdmVpi.VpiAddOp : UhdmVpi.VpiSubOp);
                op.AddListRef("Operands", lhs);
                op.AddListRef("Operands", MakeUIntConst(1));
                asgn.SetRef("Rhs", op);
                return asgn;
            }
            // A bare procedure name is a call statement. Preserve the same
            // task-call convention used for an explicit empty argument list.
            if (expr is IdentifierNameSyntax bare)
            {
                string name=bare.Identifier.ValueText;
                var call=db.Create(UhdmObjectType.TaskCall);
                call.Parent=parent;
                SetLoc(call,bare,sm);
                call.SetString("VpiName",name);
                var target=scope.LookupDecl(name) ?? scope.LookupFunction(name);
                if (target?.ObjectType==UhdmObjectType.Task) call.SetRef("Task",target);
                else if (target?.ObjectType!=UhdmObjectType.Function)
                    AddError($"VFE_UNRESOLVED_PROCEDURE {call.File}:{call.LineNo} {name}");
                return call;
            }
            if (expr is MemberAccessExpressionSyntax &&
                MethodCall(expr,null,scope,parent,sm,true) is { } shorthand) return shorthand;
            if (expr is InvocationExpressionSyntax inv)
            {
                if (MethodCall(inv.Left,inv.Arguments,scope,parent,sm,true) is { } method) return method;
                string fn = inv.Left switch
                {
                    SystemNameSyntax sn => sn.SystemIdentifier.ValueText,
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    ScopedNameSyntax sc => ExtractNameText(sc),
                    _ => string.Empty,
                };
                if (fn.Length > 0)
                {
                    bool isSys = fn.StartsWith('$');
                    var call = db.Create(isSys ? UhdmObjectType.SysTaskCall : UhdmObjectType.TaskCall);
                    call.Parent = parent;
                    SetLoc(call, inv, sm);
                    call.SetString("VpiName", fn);
                    if (!isSys && scope.LookupDecl(fn) is { } td)
                        call.SetRef("Task", td);
                    if (inv.Arguments is not null)
                    {
                        foreach (var a in inv.Arguments.Parameters.Nodes)
                        {
                            ExpressionSyntax? e = a switch
                            {
                                OrderedArgumentSyntax oa => UnwrapPropExpr(oa.Expr),
                                NamedArgumentSyntax na => UnwrapPropExpr(na.Expr),
                                _ => null,
                            };
                            if (e is not null)
                                call.AddListRef("Tf_call_args", LowerExpr(e, scope, call, sm));
                        }
                    }
                    return call;
                }
            }
            var nullStmt = db.Create(UhdmObjectType.NullStmt);
            nullStmt.Parent = parent;
            SetLoc(nullStmt, expr, sm);
            return nullStmt;
        }

        private static long CompoundAssignOp(SyntaxKind k) => k switch
        {
            SyntaxKind.AddAssignmentExpression => UhdmVpi.VpiAddOp,
            SyntaxKind.SubtractAssignmentExpression => UhdmVpi.VpiSubOp,
            SyntaxKind.MultiplyAssignmentExpression => UhdmVpi.VpiMultOp,
            SyntaxKind.DivideAssignmentExpression => UhdmVpi.VpiDivOp,
            SyntaxKind.ModAssignmentExpression => UhdmVpi.VpiModOp,
            SyntaxKind.AndAssignmentExpression => UhdmVpi.VpiBitAndOp,
            SyntaxKind.OrAssignmentExpression => UhdmVpi.VpiBitOrOp,
            SyntaxKind.XorAssignmentExpression => UhdmVpi.VpiBitXorOp,
            SyntaxKind.LogicalLeftShiftAssignmentExpression => UhdmVpi.VpiLShiftOp,
            SyntaxKind.LogicalRightShiftAssignmentExpression => UhdmVpi.VpiRShiftOp,
            SyntaxKind.ArithmeticLeftShiftAssignmentExpression => UhdmVpi.VpiArithLShiftOp,
            SyntaxKind.ArithmeticRightShiftAssignmentExpression => UhdmVpi.VpiArithRShiftOp,
            _ => 0,
        };

        private UhdmNode EnsureGlobalClock(ScopeContext scope, SyntaxNode locSyn, SourceManager sm)
        {
            var modScope = scope;
            while (modScope.Parent is not null &&
                   (modScope.ScopeNode is null || modScope.ScopeNode.ObjectType != UhdmObjectType.ModuleInst))
            {
                modScope = modScope.Parent;
            }
            const string gclkName = "__vf_gbl_clk";
            if (modScope.Decls.TryGetValue(gclkName, out var existing))
                return existing;

            var owner = modScope.ScopeNode!;
            var ti = ResolveDataType(null, modScope, owner, sm);
            var gclk = EmitSignalDecl(modScope, owner, gclkName, ti, isNet: false, null, isPort: false, sm);
            SetLoc(gclk, locSyn, sm);
            var attr = db.Create(UhdmObjectType.Attribute);
            attr.Parent = gclk;
            SetLoc(attr, locSyn, sm);
            attr.SetString("VpiName", "gclk");
            gclk.AddListRef("Attributes", attr);
            if (owner.GetBool(UhdmVpi.VpiTopModule))
            {
                long nextIdx = owner.Many(UhdmVpi.VpiPort).Count;
                var port = CreatePort(owner, gclkName, UhdmVpi.VpiInput, gclk, ti, nextIdx, locSyn, sm);
                var pattr = db.Create(UhdmObjectType.Attribute);
                pattr.Parent = port;
                SetLoc(pattr, locSyn, sm);
                pattr.SetString("VpiName", "gclk");
                port.AddListRef("Attributes", pattr);
            }
            return gclk;
        }

        private UhdmNode? LowerEventExpr(EventExpressionSyntax? ev, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (ev is null) return null;
            switch (ev)
            {
                case ParenthesizedEventExpressionSyntax pev:
                    return LowerEventExpr(pev.Expr, scope, parent, sm);
                case SignalEventExpressionSyntax se:
                    if (se.Expr is SystemNameSyntax sn && sn.SystemIdentifier.ValueText == "$global_clock")
                    {
                        var gclk = EnsureGlobalClock(scope, sn, sm);
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, se, sm);
                        op.SetInt("VpiOpType", se.Edge.Kind == TokenKind.NegEdgeKeyword ? UhdmVpi.VpiNegedgeOp : UhdmVpi.VpiPosedgeOp);
                        var r = MakeRefObj("__vf_gbl_clk", gclk, op);
                        SetLoc(r, sn, sm);
                        op.AddListRef("Operands", r);
                        return op;
                    }
                    if (se.Edge.Kind is TokenKind.PosEdgeKeyword or TokenKind.NegEdgeKeyword)
                    {
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, se, sm);
                        op.SetInt("VpiOpType", se.Edge.Kind == TokenKind.PosEdgeKeyword ? UhdmVpi.VpiPosedgeOp : UhdmVpi.VpiNegedgeOp);
                        op.AddListRef("Operands", LowerExpr(se.Expr, scope, op, sm));
                        return op;
                    }
                    if (se.Edge.Kind == TokenKind.EdgeKeyword)
                    {
                        var orOp = db.Create(UhdmObjectType.Operation);
                        orOp.Parent = parent;
                        SetLoc(orOp, se, sm);
                        orOp.SetInt("VpiOpType", UhdmVpi.VpiEventOrOp);
                        foreach (int ot in new[] { UhdmVpi.VpiPosedgeOp, UhdmVpi.VpiNegedgeOp })
                        {
                            var subOp = db.Create(UhdmObjectType.Operation);
                            subOp.Parent = orOp;
                            SetLoc(subOp, se, sm);
                            subOp.SetInt("VpiOpType", ot);
                            subOp.AddListRef("Operands", LowerExpr(se.Expr, scope, subOp, sm));
                            orOp.AddListRef("Operands", subOp);
                        }
                        return orOp;
                    }
                    return LowerExpr(se.Expr, scope, parent, sm);
                case BinaryEventExpressionSyntax be:
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, be, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiEventOrOp);
                    if (LowerEventExpr(be.Left, scope, op, sm) is { } l) op.AddListRef("Operands", l);
                    if (LowerEventExpr(be.Right, scope, op, sm) is { } r) op.AddListRef("Operands", r);
                    return op;
                }
                default:
                    return null;
            }
        }
    }
}
