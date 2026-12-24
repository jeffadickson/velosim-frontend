using System.Globalization;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Limit procedural loops inside production actions to statements
        // without nonlocal control transfers. A production return inside
        // a user loop would otherwise break only the inner loop.
        private static bool StraightLine(SyntaxNode action) => action switch
        {
            EmptyStatementSyntax or ExpressionStatementSyntax => true,
            BlockStatementSyntax {Kind:SyntaxKind.SequentialBlockStatement} block =>
                block.Items.Items.All(item=>StraightLine(item)),
            ConditionalStatementSyntax branch => StraightLine(branch.Statement) &&
                (branch.ElseClause==null || StraightLine(branch.ElseClause.Clause)),
            _ => false
        };

        private UhdmNode LowerRandomSequence(RandSequenceStatementSyntax seq, ScopeContext scope,
            UhdmNode parent, SourceManager sm)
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
            // A break abandons the entire randsequence, across nested
            // productions and repeats. Bind a disable to that exact block.
            UhdmNode? boundary=null;
            int budget = 4096;
            string first = seq.FirstProduction.ValueText;
            bool valid = true;
            // IEEE 1800-2023 18.17: every production that a rule names is defined once in the same statement.
            bool illegal = false;
            void Illegal(Token at, string reason)
            {
                illegal = true;
                AddError($"VFE_RANDSEQUENCE_PRODUCTION {sm.GetFileName(at.Location)}:{sm.GetLineNumber(at.Location)} {reason}");
            }
            foreach (var def in seq.Productions.Items)
            {
                if (string.IsNullOrEmpty(first)) first = def.Name.ValueText;
                if (!defs.TryAdd(def.Name.ValueText, def)) Illegal(def.Name, $"production {def.Name.ValueText} is defined twice");
            }
            if (!seq.FirstProduction.IsEmpty && !defs.ContainsKey(first)) Illegal(seq.FirstProduction, $"production {first} is not defined");
            foreach (var def in seq.Productions.Items)
                foreach (var rule in def.Rules.Nodes)
                    foreach (var part in rule.Prods.Items)
                        foreach (var call in ProductionCalls(part))
                            if (!defs.ContainsKey(call.Name.ValueText))
                                Illegal(call.Name, $"production {call.Name.ValueText} is not defined");
            valid &= !illegal;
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
                // A single weighted rule can be disabled. The optional
                // weight block belongs to the selected rule only.
                bool choice=def.Rules.Count>1 || def.Rules.FirstNode.WeightClause!=null;
                bool exits=false,tailCall=false,hasBreak=false;
                UhdmNode? Action(SyntaxNode action,UhdmNode container)
                {
                    if (--budget<0) return null;
                    if (action is JumpStatementSyntax {BreakOrContinue.Kind:TokenKind.BreakKeyword})
                    {
                        hasBreak=true;
                        if (boundary==null)
                        {
                            boundary=db.Create(UhdmObjectType.NamedBegin);
                            boundary.Parent=parent;
                            SetLoc(boundary,seq,sm);
                            boundary.SetString("VpiName","$vfe$randsequence");
                        }
                        var disable=db.Create(UhdmObjectType.Disable);
                        disable.Parent=container;
                        SetLoc(disable,action,sm);
                        disable.SetRef("VpiExpr",MakeRefObj(boundary.Name,boundary,disable));
                        return disable;
                    }
                    if (action is ReturnStatementSyntax {ReturnValue:null})
                    {
                        exits=true;
                        var leave=db.Create(UhdmObjectType.BreakStmt);
                        leave.Parent=container;
                        SetLoc(leave,action,sm);
                        return leave;
                    }
                    if (action is ConditionalStatementSyntax branch)
                    {
                        if (branch.Predicate.Conditions.Count!=1 || branch.Predicate.Conditions.FirstNode is not { } pred ||
                            !Bound(pred.Expr,local)) return null;
                        var test=db.Create(branch.ElseClause==null ? UhdmObjectType.IfStmt : UhdmObjectType.IfElse);
                        test.Parent=container;
                        SetLoc(test,branch,sm);
                        test.SetRef("VpiCondition",LowerExpr(pred.Expr,local,test,sm));
                        if (Action(branch.Statement,test) is not { } thenArm) return null;
                        test.SetRef("VpiStmt",thenArm);
                        if (branch.ElseClause is { } alternative)
                        {
                            if (Action(alternative.Clause,test) is not { } other) return null;
                            test.SetRef("VpiElseStmt",other);
                        }
                        return test;
                    }
                    if (action is DoWhileStatementSyntax loop && !StraightLine(loop.Statement)) return null;
                    return action is ExpressionStatementSyntax or DoWhileStatementSyntax or EmptyStatementSyntax
                        ? LowerStmt((StatementSyntax)action,local,container,sm) : null;
                }
                // Two finite streams of action blocks. A fresh pick is
                // uniform among remaining streams. After the first pick
                // the bias retains that stream, otherwise pick afresh.
                // Bound the expansion independently of the syntax depth.
                bool Join(RsRuleSyntax rule,UhdmNode into)
                {
                    if (rule.Prods.Items.Length!=2 || rule.WeightClause!=null) return false;
                    const int scale=1_000_000;
                    int bias=scale/2;
                    if (rule.RandJoin?.Expr is { } probability)
                    {
                        if (probability.Expression is not LiteralExpressionSyntax literal ||
                            !decimal.TryParse(literal.Literal.RawText,NumberStyles.AllowDecimalPoint,
                                CultureInfo.InvariantCulture,out var p) ||
                            p is <0 or >1 || decimal.Truncate(p*scale)!=p*scale) return false;
                        bias=(int)(p*scale);
                    }
                    var streams=new List<RsCodeBlockSyntax[]>();
                    foreach (var part in rule.Prods.Items)
                    {
                        if (part is not RsProdItemSyntax {ArgList:null} source ||
                            !defs.TryGetValue(source.Name.ValueText,out var child) ||
                            child.PortList!=null || child.DataType is not (null or {Kind:SyntaxKind.VoidType}) ||
                            child.Rules.Count!=1 || child.Rules.FirstNode is not {RandJoin:null,WeightClause:null} only ||
                            only.Prods.Items.Length is <1 or >8 ||
                            only.Prods.Items.Any(x=>x is not RsCodeBlockSyntax code ||
                                code.Items.Items.Any(a=>a is not ExpressionStatementSyntax))) return false;
                        streams.Add(only.Prods.Items.Cast<RsCodeBlockSyntax>().ToArray());
                    }
                    int left=streams[0].Length,right=streams[1].Length;
                    if (left+right>8) return false;
                    bool Step(UhdmNode ownerNode,int i,int j,int previous)
                    {
                        if (i==left && j==right) return true;
                        if (--budget<0) return false;
                        UhdmNode? draw=null;
                        if (i<left && j<right)
                        {
                            draw=db.Create(UhdmObjectType.CaseStmt);
                            draw.Parent=ownerNode;
                            SetLoc(draw,rule,sm);
                            draw.SetInt("VpiRandType",2);
                            ownerNode.AddListRef("Stmts",draw);
                        }
                        for (int side=0;side<2;++side)
                        {
                            if (side==0 ? i==left : j==right) continue;
                            var block=streams[side][side==0 ? i : j];
                            var body=ownerNode;
                            if (draw!=null)
                            {
                                var arm=db.Create(UhdmObjectType.CaseItem);
                                arm.Parent=draw;
                                SetLoc(arm,block,sm);
                                var weight=MakeUIntConst(scale+(previous<0 ? 0 : previous==side ? bias : -bias));
                                weight.Parent=arm;
                                arm.AddListRef("VpiExprs",weight);
                                draw.AddListRef("Case_items",arm);
                                body=db.Create(UhdmObjectType.Begin);
                                body.Parent=arm;
                                SetLoc(body,block,sm);
                                arm.SetRef("Stmt",body);
                            }
                            foreach (var statement in block.Items.Items)
                            {
                                // The child has no ports. Its names are
                                // lexical, independent of parent inputs.
                                if (--budget<0 || LowerStmt((StatementSyntax)statement,scope,body,sm) is not { } action)
                                    return false;
                                body.AddListRef("Stmts",action);
                            }
                            if (!Step(body,i+(1-side),j+side,side)) return false;
                        }
                        return true;
                    }
                    return Step(into,0,0,-1);
                }
                var root = db.Create(choice ? UhdmObjectType.CaseStmt : UhdmObjectType.Begin);
                root.Parent = owner;
                SetLoc(root, def, sm);
                if (choice) root.SetInt("VpiRandType", 2);
                foreach (var rule in def.Rules.Nodes)
                {
                    var wc = rule.WeightClause;
                    if (rule.RandJoin!=null)
                    {
                        if (choice || !Join(rule,root)) return null;
                        continue;
                    }
                    if (wc?.CodeBlock is not (null or RsCodeBlockSyntax)) return null;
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
                                if (Action(action,body) is not { } a) return null;
                                body.AddListRef("Stmts", a);
                            }
                            continue;
                        }
                        if (part is RsProdItemSyntax call)
                        {
                            // A direct, parameterless final call has no
                            // continuation or frame state to preserve.
                            if (!choice && ports.Length==0 && call.ArgList==null &&
                                call.Name.ValueText==name && ReferenceEquals(part,rule.Prods.Items[^1]))
                            {
                                if (!hasBreak && !exits) return null;
                                tailCall=true;
                                continue;
                            }
                            n=Invoke(call,body,local);
                        }
                        else if (part is RsCaseSyntax dispatch)
                        {
                            if (!Bound(dispatch.Expr,local) || dispatch.Items.Items.Length==0) return null;
                            n=db.Create(UhdmObjectType.CaseStmt);
                            n.Parent=body;
                            SetLoc(n,dispatch,sm);
                            n.SetInt("VpiCaseType",UhdmVpi.VpiCaseExact);
                            n.SetRef("VpiCondition",LowerExpr(dispatch.Expr,local,n,sm));
                            UhdmNode? fallback=null;
                            foreach (var entry in dispatch.Items.Items)
                            {
                                var arm=db.Create(UhdmObjectType.CaseItem);
                                arm.Parent=n;
                                SetLoc(arm,entry,sm);
                                RsProdItemSyntax target;
                                if (entry is StandardRsCaseItemSyntax match)
                                {
                                    if (match.Expressions.Count==0) return null;
                                    foreach (var key in match.Expressions.Nodes)
                                    {
                                        if (--budget<0 || !Bound(key,local)) return null;
                                        arm.AddListRef("VpiExprs",LowerExpr(key,local,arm,sm));
                                    }
                                    target=match.Item;
                                    n.AddListRef("Case_items",arm);
                                }
                                else if (entry is DefaultRsCaseItemSyntax other && fallback==null)
                                {
                                    target=other.Item;
                                    fallback=arm;
                                }
                                else return null;
                                if (Invoke(target,arm,local) is not { } selected) return null;
                                arm.SetRef("Stmt",selected);
                            }
                            if (fallback!=null) n.AddListRef("Case_items",fallback);
                        }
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
                    if (wc?.CodeBlock is RsCodeBlockSyntax tail)
                        foreach (var action in tail.Items.Items)
                        {
                            if (Action(action,body) is not { } after) return null;
                            body.AddListRef("Stmts",after);
                        }
                }
                // A production return resumes the caller. Give it a
                // private exit target even within an outer repeat.
                if (exits || tailCall)
                {
                    var once=db.Create(tailCall ? UhdmObjectType.WhileStmt : UhdmObjectType.Repeat);
                    once.Parent=owner;
                    SetLoc(once,def,sm);
                    var count=MakeUIntConst(1);
                    count.Parent=once;
                    once.SetRef("VpiCondition",count);
                    root.Parent=once;
                    once.SetRef("VpiStmt",root);
                    root=once;
                }
                active.Remove(name);
                if (activation==null) return root;
                activation.AddListRef("Stmts",root);
                return activation;
            }
            if (valid && Expand(first,parent,scope,null) is { } result)
            {
                if (boundary==null) return result;
                result.Parent=boundary;
                boundary.AddListRef("Stmts",result);
                return boundary;
            }
            var bad = db.Create(UhdmObjectType.UnsupportedStmt);
            bad.Parent = parent;
            SetLoc(bad, seq, sm);
            if (!illegal) AddError($"VFE_UNSUPPORTED_RANDSEQUENCE {bad.File}:{bad.LineNo} expected finite void productions with positional int inputs and expression actions (depth 32, budget 4096)");
            return bad;
        }

        static IEnumerable<RsProdItemSyntax> ProductionCalls(RsProdSyntax part)
        {
            switch (part)
            {
                case RsProdItemSyntax item: yield return item; break;
                case RsRepeatSyntax repeat: yield return repeat.Item; break;
                case RsIfElseSyntax choice:
                    yield return choice.IfItem;
                    if (choice.ElseClause is { } other) yield return other.Item;
                    break;
                case RsCaseSyntax select:
                    foreach (var arm in select.Items.Items)
                        yield return arm switch
                        {
                            StandardRsCaseItemSyntax listed => listed.Item,
                            DefaultRsCaseItemSyntax fallback => fallback.Item,
                        };
                    break;
            }
        }
    }
}
