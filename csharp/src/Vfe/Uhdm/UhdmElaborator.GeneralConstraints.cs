using System.Diagnostics.CodeAnalysis;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // The specialized constraint forms each have a plan of their own in the simulator. A class
        // with a constraint outside those forms uses the general solver instead. Its constraints,
        // and those it is solved together with, are then all carried as checked expressions:
        //   vfe.c.expr(e)  vfe.c.soft(e)  vfe.c.if(c, then[, else])  vfe.c.all(items...)
        //   vfe.c.each(array, index, body)  vfe.c.dist(e, bins...)  vfe.c.bin.each|all(lo, hi, weight)
        //   vfe.c.unique(items...)  vfe.c.order(all(before...), all(after...))  vfe.c.receiver(object)
        private sealed record RuleSite(UhdmNode Class,UhdmNode Block,ConstraintDeclarationSyntax Rule,ScopeContext Scope,SourceManager Source);
        private sealed record DrawSite(UhdmNode Call,ExpressionSyntax? Receiver,ConstraintBlockSyntax Body,ScopeContext Scope,SourceManager Source,bool Pending);
        private readonly List<RuleSite> ruleSites=[];
        private readonly List<DrawSite> drawSites=[];
        private readonly HashSet<UhdmNode> pendingRules=new(ReferenceEqualityComparer.Instance);

        // While an inline constraint is lowered: the scope that local:: selects, and the expressions
        // found through it, which never mean a member of the receiver (18.7.1).
        private ScopeContext? drawCaller;
        private readonly HashSet<UhdmNode> callerValues=new(ReferenceEqualityComparer.Instance);

        private const string GeneralRuleTag="vfe.general_constraint.1";

        private UhdmNode GeneralPlaceholder(UhdmNode owner,SyntaxNode site,SourceManager sm)
        {
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=owner;
            block.SetBool("VpiIsConstraintEnabled",true);
            SetLoc(block,site,sm);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName",GeneralRuleTag);
            block.AddListRef("Attributes",tag);
            return block;
        }

        private UhdmNode PendingRule(ConstraintDeclarationSyntax rule,UhdmNode cls,SourceManager sm)
        {
            var block=GeneralPlaceholder(cls,rule,sm);
            pendingRules.Add(block);
            return block;
        }

        // The variables a call lists, by name: randomize(a, b), or null alone (18.11).
        private static List<string>? ListedVariables(InvocationExpressionSyntax call)
        {
            List<string> names=[];
            foreach (var parameter in call.Arguments?.Parameters.Nodes ?? [])
            {
                if (parameter is not OrderedArgumentSyntax argument) return null;
                switch (UnwrapPropExpr(argument.Expr))
                {
                    case IdentifierNameSyntax name: names.Add(name.Identifier.ValueText); break;
                    case LiteralExpressionSyntax {Kind:SyntaxKind.NullLiteralExpression} when call.Arguments!.Parameters.Count==1: names.Add("null"); break;
                    default: return null;
                }
            }
            return names;
        }

        // An inline constraint that no specialized form covers.
        private UhdmNode GeneralDraw(ExpressionSyntax? receiver,ArrayOrRandomizeMethodExpressionSyntax aw,ConstraintBlockSyntax body,
            ScopeContext scope,UhdmNode owner,SourceManager sm,bool task)
        {
            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            SetLoc(call,aw,sm);
            call.SetString("VpiName","randomize");
            call.SetRef("Prefix",receiver==null ? MakeRefObj("this",null,call) : LowerExpr(receiver,scope,call,sm));
            foreach (string name in ListedVariables((InvocationExpressionSyntax)aw.Method) ?? [])
            {
                if (name!="null") { call.AddListRef("Tf_call_args",MakeRefObj(name,null,call)); continue; }
                var marker=db.Create(UhdmObjectType.SysFuncCall);
                marker.Parent=call;
                marker.SetString("VpiName","vfe.check_only.1");
                call.AddListRef("Tf_call_args",marker);
            }
            call.SetRef("With",GeneralPlaceholder(call,aw,sm));
            if (!InPackage(call)) NoteRandomized(DrawnClass(receiver,call,scope));
            drawSites.Add(new(call,receiver,body,scope,sm,true));
            return call;
        }

        // std::randomize of variables with constraints that no specialized form covers (18.12).
        private UhdmNode? GeneralScopeDraw(InvocationExpressionSyntax inv,ConstraintBlockSyntax body,ScopeContext scope,UhdmNode owner,SourceManager sm,bool task)
        {
            if (ListedVariables(inv) is not { Count:>0 } names || names[0]=="null" || names.Distinct().Count()!=names.Count) return null;
            foreach (string name in names) if (scope.LookupDecl(name) is not { } variable || variable.GetFieldBool("VpiConstantVariable")) return null;
            int errors=db.Errors.Count;
            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            call.SetString("VpiName","vfe.std.general.1");
            SetLoc(call,inv,sm);
            bool first=true;
            foreach (var argument in inv.Arguments!.Parameters.Nodes.OfType<OrderedArgumentSyntax>())
            {
                var target=LowerExpr(UnwrapPropExpr(argument.Expr)!,scope,call,sm);
                if (first) call.SetRef("Prefix",target); else call.AddListRef("Tf_call_args",target);
                first=false;
            }
            var block=GeneralPlaceholder(call,body,sm);
            call.SetRef("With",block);
            List<UhdmNode> items=[];
            if (!ScopeItems(body,scope,block,sm,items) || db.Errors.Count!=errors) return null;
            SetGeneral(block,items);
            return call;
        }

        private bool ScopeItems(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode block,SourceManager sm,List<UhdmNode> items)
        {
            var cls=block.Parent;
            while (cls!=null && cls.ObjectType!=UhdmObjectType.ClassDefn) cls=cls.Parent;
            return GeneralItems(body,scope,block,sm,items) && !items.Any(item=>IllegalRule(item,cls!,scope,0)) && !CyclicOrder(items);
        }

        // The solver's form of a constraint, next to the specialized one.
        private void SpareScopeRules(UhdmNode block,ConstraintBlockSyntax body,ScopeContext scope,SourceManager sm) =>
            Spare(block,items=>ScopeItems(body,scope,block,sm,items));

        private UhdmNode? DrawnClass(ExpressionSyntax? receiver,UhdmNode call,ScopeContext scope) =>
            InferReceiverClass(call.GetFieldRef("Prefix"),scope) ?? (receiver==null ? null : ReceiverClass(receiver,scope));

        // Chooses the classes that need the general solver and lowers their constraints for it.
        private void ResolveGeneralConstraints()
        {
            List<(DrawSite Site,UhdmNode Class)> draws=[];
            foreach (var site in drawSites)
                if (DrawnClass(site.Receiver,site.Call,site.Scope) is { } drawn) draws.Add((site,drawn));
                else if (site.Pending) RefuseDraw(site);
            HashSet<UhdmNode> general=new(ReferenceEqualityComparer.Instance);
            if (pendingRules.Count>0 || draws.Any(draw=>draw.Site.Pending)) ChooseGeneral(general,draws);
            // The simulator turns to this second form of a constraint when no plan fits the specialized one.
            foreach (var site in ruleSites)
                if (!general.Contains(site.Class)) Spare(site.Block,items=>GeneralItems(site.Rule.Block,site.Scope,site.Block,site.Source,items) &&
                    !items.Any(item=>IllegalRule(item,site.Class,site.Scope,0)) && !CyclicOrder(items));
            foreach (var (site,cls) in draws)
                if (!general.Contains(cls) && site.Call.GetFieldRef("With") is { } block) Spare(block,items=>InlineItems(site,cls,block,items));
        }

        // Keeps the terms apart from the constraint itself. Without them the constraint has only its specialized form.
        private void Spare(UhdmNode block,Func<List<UhdmNode>,bool> lower)
        {
            int errors=db.Errors.Count;
            List<UhdmNode> items=[];
            bool lowered=lower(items) && db.Errors.Count==errors;
            if (db.Errors.Count>errors) db.DropElaborationErrors(errors);
            if (!lowered) return;
            var spare=db.Create(UhdmObjectType.SysFuncCall);
            spare.Parent=block;
            spare.SetString("VpiName","vfe.c.spare");
            foreach (var item in items) spare.AddListRef("Tf_call_args",item);
        }

        private void ChooseGeneral(HashSet<UhdmNode> general,List<(DrawSite Site,UhdmNode Class)> draws)
        {

            static bool Extends(UhdmNode? cls,UhdmNode ancestor)
            {
                for (int depth=0;cls!=null && depth<MaxBaseClasses;cls=BaseClass(cls),depth++) if (cls==ancestor) return true;
                return false;
            }
            var queue=new Queue<UhdmNode>();
            void Family(UhdmNode cls)
            {
                foreach (var other in classDeclarations)
                    if (Extends(other,cls) && general.Add(other)) queue.Enqueue(other);
            }
            List<(UhdmNode Owner,UhdmNode Child)> handles=[];
            foreach (var cls in classDeclarations)
                foreach (var variable in cls.GetFieldList("Variables"))
                    if (variable.GetFieldInt("VpiRandType")==2 && ObjectClass(variable) is { } child) handles.Add((cls,child));
            foreach (var site in ruleSites) if (pendingRules.Contains(site.Block)) Family(site.Class);
            foreach (var (site,cls) in draws) if (site.Pending) Family(cls);
            while (queue.TryDequeue(out var cls))
            {
                // A block has one form, so everything that inherits it is drawn the same way.
                for (var at=BaseClass(cls);at!=null;at=BaseClass(at)) if (at.GetFieldList("Constraints").Count>0) Family(at);
                foreach (var (owner,child) in handles)
                    if (Extends(cls,owner)) Family(child);
                    else if (Extends(cls,child)) Family(owner);
                foreach (var (_,drawn) in draws) if (Extends(cls,drawn)) Family(drawn);
            }

            foreach (var site in ruleSites)
            {
                if (!general.Contains(site.Class)) continue;
                int errors=db.Errors.Count;
                List<UhdmNode> items=[];
                bool lowered=GeneralItems(site.Rule.Block,site.Scope,site.Block,site.Source,items) && db.Errors.Count==errors;
                bool illegal=items.Any(item=>IllegalRule(item,site.Class,site.Scope,0)) || CyclicOrder(items);
                if (lowered && !illegal) SetGeneral(site.Block,items);
                else if (pendingRules.Contains(site.Block))
                {
                    var message=$"VFE_UNSUPPORTED_CLASS_CONSTRAINT {site.Block.File}:{site.Block.LineNo} {site.Class.Name}.{site.Block.Name}";
                    site.Block.GetFieldList("Attributes")[0].SetString("VpiName","vfe.unsolved_constraint.1");
                    if (db.Errors.Count!=errors) continue;
                    if (InPackage(site.Class) && !illegal) unsolvedRules.Add((site.Class,message));
                    else AddError(message);
                }
            }
            foreach (var (site,cls) in draws)
            {
                if (!general.Contains(cls)) continue;
                int errors=db.Errors.Count;
                if (!InlineRules(site,cls) && db.Errors.Count==errors) RefuseDraw(site);
            }
            foreach (var cls in general)
            {
                var tag=db.Create(UhdmObjectType.Attribute);
                tag.Parent=cls;
                tag.SetString("VpiName","vfe.general_draw.1");
                cls.AddListRef("Attributes",tag);
            }
        }

        private void RefuseDraw(DrawSite site) =>
            AddError($"VFE_UNSUPPORTED_INLINE_CONSTRAINT {site.Call.File}:{site.Call.LineNo} unsupported object relation");

        private static UhdmNode? ObjectClass(UhdmNode variable)
        {
            while (variable.ObjectType==UhdmObjectType.ArrayVar && variable.GetFieldList("Variables").FirstOrDefault() is { } element) variable=element;
            return UnwrapRefTypespec(variable.GetFieldRef("Typespec")) is {ObjectType:UhdmObjectType.ClassTypespec} type ? type.GetFieldRef("Class_defn") : null;
        }

        private static void SetGeneral(UhdmNode block,List<UhdmNode> items)
        {
            foreach (var old in block.GetFieldList("Constraint_items").ToArray()) block.RemoveListRef("Constraint_items",old);
            var tags=block.GetFieldList("Attributes").ToArray();
            tags[0].SetString("VpiName",GeneralRuleTag);
            foreach (var extra in tags.Skip(1)) block.RemoveListRef("Attributes",extra);
            foreach (var item in items) block.AddListRef("Constraint_items",item);
        }

        private UhdmNode Term(string kind,UhdmNode parent,SyntaxNode site,SourceManager sm)
        {
            var node=db.Create(UhdmObjectType.SysFuncCall);
            node.Parent=parent;
            node.SetString("VpiName","vfe.c."+kind);
            SetLoc(node,site,sm);
            return node;
        }

        private bool GeneralItems(ConstraintItemSyntax item,ScopeContext scope,UhdmNode parent,SourceManager sm,List<UhdmNode> output)
        {
            UhdmNode Expression(string kind,ExpressionSyntax value)
            {
                var term=Term(kind,parent,value,sm);
                term.AddListRef("Tf_call_args",LowerExpr(value,scope,term,sm));
                return term;
            }
            UhdmNode? Group(ConstraintItemSyntax inner,ScopeContext context,UhdmNode owner)
            {
                var group=Term("all",owner,inner,sm);
                List<UhdmNode> children=[];
                if (!GeneralItems(inner,context,group,sm,children)) return null;
                foreach (var child in children) group.AddListRef("Tf_call_args",child);
                return group;
            }
            switch (item)
            {
                case ConstraintBlockSyntax block:
                    return block.Items.Items.All(child=>GeneralItems(child,scope,parent,sm,output));
                case ExpressionConstraintSyntax {Expr:var expression} term:
                {
                    while (expression is ParenthesizedExpressionSyntax {Expression:ExpressionOrDistSyntax} wrapped) expression=wrapped.Expression;
                    if (expression is not ExpressionOrDistSyntax dist)
                    {
                        output.Add(Expression(term.Soft.IsEmpty ? "expr" : "soft",expression));
                        return true;
                    }
                    if (!term.Soft.IsEmpty) return false;
                    var node=Expression("dist",dist.Expr);
                    foreach (var entry in dist.Distribution.Items.Nodes)
                    {
                        if (entry is not DistItemSyntax bin) return false;
                        var range=bin.Range as ValueRangeExpressionSyntax;
                        if (range!=null && range.Op.Kind!=TokenKind.Colon) return false;
                        var op=bin.Weight==null ? ":=" : bin.Weight.Op.RawText+bin.Weight.ExtraOp.RawText;
                        if (op is not (":=" or ":/")) return false;
                        var row=Term(op==":=" ? "bin.each" : "bin.all",node,bin,sm);
                        row.AddListRef("Tf_call_args",LowerExpr(range?.Left ?? bin.Range,scope,row,sm));
                        row.AddListRef("Tf_call_args",LowerExpr(range?.Right ?? bin.Range,scope,row,sm));
                        row.AddListRef("Tf_call_args",bin.Weight==null ? MakeUIntConst(1) : LowerExpr(bin.Weight.Expr,scope,row,sm));
                        node.AddListRef("Tf_call_args",row);
                    }
                    output.Add(node);
                    return true;
                }
                case ImplicationConstraintSyntax implication:
                {
                    var node=Expression("if",implication.Left);
                    if (Group(implication.Constraints,scope,node) is not { } body) return false;
                    node.AddListRef("Tf_call_args",body);
                    output.Add(node);
                    return true;
                }
                case ConditionalConstraintSyntax branch:
                {
                    var node=Expression("if",branch.Condition);
                    if (Group(branch.Constraints,scope,node) is not { } yes) return false;
                    node.AddListRef("Tf_call_args",yes);
                    if (branch.ElseClause!=null)
                    {
                        if (Group(branch.ElseClause.Constraints,scope,node) is not { } no) return false;
                        node.AddListRef("Tf_call_args",no);
                    }
                    output.Add(node);
                    return true;
                }
                case LoopConstraintSyntax loop:
                {
                    if (loop.LoopList.LoopVariables.Count!=1 || loop.LoopList.LoopVariables.FirstNode is not IdentifierNameSyntax index) return false;
                    var node=Expression("each",loop.LoopList.ArrayName);
                    if (LookupContainer(loop.LoopList.ArrayName,scope) is not {ObjectType:UhdmObjectType.ArrayVar} array ||
                        nestedAxes.ContainsKey(array) || associativeKeys.ContainsKey(array)) return false;
                    var type=IntType(node);
                    var variable=CreateVarNode(type,index.Identifier.ValueText,node);
                    variable.SetBool("VpiAutomatic",true);
                    SetLoc(variable,index,sm);
                    var inner=new ScopeContext {Parent=scope,HierPath=scope.HierPath,AutomaticLocals=true};
                    inner.Decls[variable.Name]=variable;
                    inner.DeclTypes[variable.Name]=type;
                    node.AddListRef("Tf_call_args",MakeRefObj(variable.Name,variable,node));
                    if (Group(loop.Constraints,inner,node) is not { } body) return false;
                    node.AddListRef("Tf_call_args",body);
                    output.Add(node);
                    return true;
                }
                case UniquenessConstraintSyntax unique:
                {
                    var node=Term("unique",parent,unique,sm);
                    foreach (var value in unique.Ranges.ValueRanges.Nodes) node.AddListRef("Tf_call_args",LowerExpr(value,scope,node,sm));
                    output.Add(node);
                    return true;
                }
                case SolveBeforeConstraintSyntax order:
                {
                    var node=Term("order",parent,order,sm);
                    foreach (var side in new[]{order.BeforeExpr,order.AfterExpr})
                    {
                        var group=Term("all",node,order,sm);
                        foreach (var value in side.Nodes) group.AddListRef("Tf_call_args",LowerExpr(value,scope,group,sm));
                        node.AddListRef("Tf_call_args",group);
                    }
                    output.Add(node);
                    return true;
                }
                default: return false;
            }
        }

        // Whether a constraint names something undeclared, changes a variable, or applies a constraint
        // operator to something that cannot be drawn. cls is the class whose members are in scope.
        private bool IllegalRule(UhdmNode? node,UhdmNode cls,ScopeContext scope,int depth)
        {
            if (node==null || depth>256) return false;
            bool Illegal(UhdmNode? child) => IllegalRule(child,cls,scope,depth+1);
            var arguments=node.GetFieldList("Tf_call_args");
            switch (node.ObjectType)
            {
                case UhdmObjectType.Assignment: return true;
                // Constraints are two-state (18.3).
                case UhdmObjectType.Constant:
                    return node.GetFieldString("VpiValue") is { } text && node.GetFieldInt("VpiConstType")!=UhdmVpi.VpiStringConst &&
                        text.IndexOf(':') is >=0 and var colon && text[(colon+1)..].IndexOfAny(['x','X','z','Z','?'])>=0;
                case UhdmObjectType.RefObj: return Undeclared(node);
                case UhdmObjectType.BitSelect or UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect or UhdmObjectType.VarSelect:
                    if (node.GetFieldRef("Actual_group") is {ObjectType:UhdmObjectType.HierPath} path ? Illegal(path) : Undeclared(node)) return true;
                    return SelectIndexes(node).Any(Illegal);
                case UhdmObjectType.HierPath:
                {
                    var steps=node.GetFieldList("Path_elems");
                    if (steps.Count==0) return true;
                    if (Illegal(steps[0])) return true;
                    if (steps.SelectMany(SelectIndexes).Any(Illegal)) return true;
                    for (int i=1;i<steps.Count;i++)
                    {
                        if (steps[i].GetFieldRef("Actual_group")!=null || steps[i].ObjectType==UhdmObjectType.MethodFuncCall) continue;
                        // Methods of arrays are named the same way as members, so look only through one element.
                        if (steps[i-1].GetFieldRef("Actual_group") is { } holder && ObjectClass(holder) is { } type &&
                            (holder.ObjectType!=UhdmObjectType.ArrayVar || steps[i-1].ObjectType==UhdmObjectType.BitSelect) &&
                            !HasMember(type,steps[i].Name)) return true;
                    }
                    return !(steps[0].GetFieldRef("Actual_group")==null && HasMember(cls,steps[0].Name)) && InvalidClause(node,scope,0);
                }
                case UhdmObjectType.Operation:
                    if (node.GetFieldInt("VpiOpType") is UhdmVpi.VpiPreIncOp or UhdmVpi.VpiPreDecOp or UhdmVpi.VpiPostIncOp or
                        UhdmVpi.VpiPostDecOp or UhdmVpi.VpiAssignmentOp || InvalidTextOperand(node)) return true;
                    // Whole arrays can be compared and searched, but have no value of their own.
                    if (node.GetFieldInt("VpiOpType") is UhdmVpi.VpiInsideOp or UhdmVpi.VpiWildEqOp or UhdmVpi.VpiWildNeqOp or UhdmVpi.VpiLtOp or
                        UhdmVpi.VpiLeOp or UhdmVpi.VpiGtOp or UhdmVpi.VpiGeOp or UhdmVpi.VpiAddOp or UhdmVpi.VpiSubOp or UhdmVpi.VpiMultOp &&
                        node.GetFieldList("Operands") is [var tested,..] && WholeArray(tested)) return true;
                    return node.GetFieldList("Operands").Any(Illegal);
                case UhdmObjectType.MethodTaskCall or UhdmObjectType.TaskCall: return true;
                case UhdmObjectType.MethodFuncCall:
                    if (node.Name is "push_back" or "push_front" or "pop_back" or "pop_front" or "insert" or "delete" or "sort" or
                        "rsort" or "reverse" or "shuffle" or "randomize" or "rand_mode" or "constraint_mode" or "new" &&
                        node.GetFieldRef("Function") is null) return true;
                    if (node.Name is "size" or "num" or "sum" or "product" or "and" or "or" or "xor" or "min" or "max" && arguments.Count>0 && node.GetFieldRef("Function") is null) return true;
                    if (node.GetFieldRef("Function") is { } method && ImpureFunction(method)) return true;
                    return Illegal(node.GetFieldRef("Prefix")) || arguments.Any(Illegal);
                case UhdmObjectType.FuncCall:
                    if (node.GetFieldRef("Function") is not { } function || ImpureFunction(function)) return true;
                    var formals=function.GetFieldList("Io_decls");
                    return arguments.Count>formals.Count || formals.Skip(arguments.Count).Any(formal=>formal.GetFieldRef("Expr")==null) || arguments.Any(Illegal);
                case UhdmObjectType.SysFuncCall:
                    if (node.Name is "vfe.c.order" && arguments.SelectMany(side=>side.GetFieldList("Tf_call_args")).Any(value=>!Drawn(value))) return true;
                    if (node.Name is "vfe.c.unique" && arguments.Any(value=>!Drawn(value))) return true;
                    if (node.Name.StartsWith('$') && !PureSystemFunction(node.Name,arguments.Count)) return true;
                    return arguments.Any(Illegal);
                default: return false;
            }

            bool Undeclared(UhdmNode name) => name.GetFieldRef("Actual_group")==null && name.Name is not ("this" or "super" or "null") && !HasMember(cls,name.Name);
        }

        // Other system functions print, read files or draw values, which a constraint cannot do.
        private static bool PureSystemFunction(string name,int arguments) => name switch
        {
            "$countones" or "$onehot" or "$onehot0" or "$isunknown" or "$clog2" or "$sizeof" or "$is_signed" or "$bits" or "$signed" or "$unsigned" or
                "$rtoi" or "$itor" or "$typename" or "$test$plusargs"=>arguments==1,
            "$min" or "$max"=>arguments==2,
            "$countbits"=>arguments>=2,
            "$size" or "$high" or "$low" or "$left" or "$right" or "$increment"=>arguments is 1 or 2,
            "$dimensions" or "$unpacked_dimensions"=>arguments==1,
            "$simtime" or "$abstime" or "$time" or "$stime" or "$realtime"=>arguments==0,
            _=>false
        };

        private static bool WholeArray(UhdmNode node)
        {
            var target=node.ObjectType switch
            {
                UhdmObjectType.RefObj=>node.GetFieldRef("Actual_group"),
                UhdmObjectType.HierPath=>node.GetFieldList("Path_elems").LastOrDefault() is {ObjectType:UhdmObjectType.RefObj} last ? last.GetFieldRef("Actual_group") : null,
                _=>null
            };
            return target?.ObjectType==UhdmObjectType.ArrayVar || UnwrapRefTypespec(target?.GetFieldRef("Typespec"))?.ObjectType==UhdmObjectType.ArrayTypespec;
        }

        private static IEnumerable<UhdmNode?> SelectIndexes(UhdmNode select)
        {
            if (select.ObjectType is UhdmObjectType.BitSelect) return [select.GetFieldRef("VpiIndex")];
            if (select.ObjectType is UhdmObjectType.IndexedPartSelect) return [select.GetFieldRef("Base_expr")];
            return select.ObjectType is UhdmObjectType.VarSelect ? select.GetFieldList("Exprs") : [];
        }

        // solve-before and unique take variables, not values (18.5.4, 18.5.9). Whether the variable is
        // random is known when the names are.
        private static bool Drawn(UhdmNode node)
        {
            if (node.ObjectType is not (UhdmObjectType.RefObj or UhdmObjectType.HierPath or UhdmObjectType.BitSelect or
                UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect or UhdmObjectType.VarSelect)) return false;
            var target=node.GetFieldRef("Actual_group");
            return node.ObjectType!=UhdmObjectType.RefObj || target?.Parent?.ObjectType!=UhdmObjectType.ClassDefn || target.GetFieldInt("VpiRandType")!=3;
        }

        // A function in a constraint cannot have output or ref arguments, or change a variable that outlives the call (18.5.11).
        private static bool ImpureFunction(UhdmNode function)
        {
            if (function.GetFieldList("Io_decls").Any(formal=>formal.GetFieldInt("VpiDirection") is UhdmVpi.VpiOutput or UhdmVpi.VpiInout ||
                formal.GetFieldInt("VpiDirection")==UhdmVpi.VpiRef && !formal.GetFieldBool("VpiConstantVariable"))) return true;
            return Writes(function.GetFieldRef("Stmt"),0);

            bool Writes(UhdmNode? node,int depth)
            {
                if (node==null || depth>256) return false;
                var changed=node.ObjectType==UhdmObjectType.Assignment ? node.GetFieldRef("Lhs") :
                    node.ObjectType==UhdmObjectType.Operation && node.GetFieldInt("VpiOpType") is UhdmVpi.VpiPreIncOp or UhdmVpi.VpiPreDecOp or
                        UhdmVpi.VpiPostIncOp or UhdmVpi.VpiPostDecOp ? node.GetFieldList("Operands").FirstOrDefault() : null;
                if (changed?.ObjectType==UhdmObjectType.HierPath) changed=changed.GetFieldList("Path_elems").FirstOrDefault();
                if (changed?.GetFieldRef("Actual_group") is { } target)
                {
                    var owner=target.Parent;
                    while (owner!=null && owner!=function) owner=owner.Parent;
                    if (owner==null) return true;
                }
                foreach (var (name,field) in node.Spec.FlatFieldIndexByName)
                {
                    if (name is "Actual_group" or "Typespec" or "Function" or "Task" or "Attributes" || !node.GetSlot(field).HasValue) continue;
                    var value=node.GetSlot(field).Ref;
                    if (value is UhdmNode child && child!=node.Parent && Writes(child,depth+1)) return true;
                    if (value is List<UhdmNode> list && list.Any(item=>Writes(item,depth+1))) return true;
                }
                return false;
            }
        }

        // A variable cannot be solved before itself, directly or through others.
        private static bool CyclicOrder(List<UhdmNode> items)
        {
            Dictionary<string,HashSet<string>> after=[];
            static string Name(UhdmNode node) => node.ObjectType==UhdmObjectType.HierPath
                ? string.Join('.',node.GetFieldList("Path_elems").Select(step=>step.Name).Where(name=>name!="this")) : node.Name;
            foreach (var order in items.Where(item=>item.Name=="vfe.c.order"))
            {
                var sides=order.GetFieldList("Tf_call_args");
                // Elements of one array can be ordered among themselves.
                foreach (var first in sides[0].GetFieldList("Tf_call_args").Where(node=>node.ObjectType==UhdmObjectType.RefObj))
                    foreach (var then in sides[1].GetFieldList("Tf_call_args").Where(node=>node.ObjectType==UhdmObjectType.RefObj))
                    {
                        if (!after.TryGetValue(Name(first),out var set)) after[Name(first)]=set=[];
                        set.Add(Name(then));
                    }
            }
            bool Reaches(string from,string to,HashSet<string> seen) =>
                after.TryGetValue(from,out var next) && next.Any(name=>name==to || seen.Add(name) && Reaches(name,to,seen));
            return after.Keys.Any(name=>Reaches(name,name,[]));
        }

        // Names in an inline constraint mean members of the receiver first, then the caller's scope.
        private bool InlineRules(DrawSite site,UhdmNode cls)
        {
            var block=site.Call.GetFieldRef("With") ?? GeneralPlaceholder(site.Call,site.Body,site.Source);
            List<UhdmNode> items=[];
            if (!InlineItems(site,cls,block,items)) return false;
            SetGeneral(block,items);
            site.Call.SetRef("With",block);
            return true;
        }

        private bool InlineItems(DrawSite site,UhdmNode cls,UhdmNode block,List<UhdmNode> items)
        {
            if (db.NodesOf(UhdmObjectType.ClassTypespec).FirstOrDefault(type=>type.GetFieldRef("Class_defn")==cls) is not { } typespec) return false;
            var inner=new ScopeContext {Parent=site.Scope,HierPath=site.Scope.HierPath,AutomaticLocals=true};
            for (var at=cls;at!=null && classEnvironments.TryGetValue(at,out var members);at=BaseClass(at))
            {
                foreach (var (key,value) in members.Decls) inner.Decls.TryAdd(key,value);
                foreach (var (key,value) in members.DeclTypes) inner.DeclTypes.TryAdd(key,value);
                foreach (var (key,value) in members.ArrayDims) inner.ArrayDims.TryAdd(key,value);
                foreach (var (key,value) in members.Functions) inner.Functions.TryAdd(key,value);
                foreach (var (key,value) in members.Typedefs) inner.Typedefs.TryAdd(key,value);
                foreach (var (key,value) in members.Enums) inner.Enums.TryAdd(key,value);
                foreach (var (key,value) in members.Params) inner.Params.TryAdd(key,value);
            }
            if (site.Call.GetFieldList("Tf_call_args").Any(variable=>variable.ObjectType==UhdmObjectType.RefObj && !HasMember(cls,variable.Name))) return false;
            var receiver=db.Create(UhdmObjectType.ClassVar);
            receiver.Parent=block;
            receiver.SetString("VpiName","_receiver");
            receiver.SetBool("VpiAutomatic",true);
            receiver.SetRef("Typespec",WrapRefTypespec(typespec,receiver));
            SetLoc(receiver,site.Body,site.Source);
            var declared=Term("receiver",block,site.Body,site.Source);
            declared.AddListRef("Tf_call_args",MakeRefObj(receiver.Name,receiver,declared));
            var saved=drawCaller;
            drawCaller=site.Scope;
            try
            {
                if (!GeneralItems(site.Body,inner,block,site.Source,items)) return false;
            }
            finally { drawCaller=saved; }
            if (items.Any(item=>IllegalRule(item,cls,inner,0)) || CyclicOrder(items)) return false;
            foreach (var item in items) BindReceiver(item,receiver,cls,0);
            callerValues.Clear();
            items.Insert(0,declared);
            return true;
        }

        // local::name, or a path that starts with it, as the caller sees it.
        private UhdmNode? CallerValue(ExpressionSyntax expr,UhdmNode parent,SourceManager sm)
        {
            if (drawCaller is not { } caller || WithoutLocal(expr) is not { } value) return null;
            var node=LowerExpr(value,caller,parent,sm);
            callerValues.Add(node);
            if (NeedsInstance(node,parent)) AddError($"VFE_UNSUPPORTED_INLINE_CONSTRAINT {parent.File}:{parent.LineNo} a static method has no instance for local::");
            return node;
        }

        // A static method has no object whose members it could name (8.10).
        private static bool NeedsInstance(UhdmNode value,UhdmNode place)
        {
            var first=value.ObjectType==UhdmObjectType.HierPath ? value.GetFieldList("Path_elems").FirstOrDefault() : value;
            if (first?.GetFieldRef("Actual_group") is not {Parent.ObjectType:UhdmObjectType.ClassDefn} member) return false;
            if (!member.GetFieldBool("VpiAutomatic")) return false; // Static members belong to the class.
            var method=place;
            while (method!=null && method.ObjectType is not (UhdmObjectType.Function or UhdmObjectType.Task)) method=method.Parent;
            return method is {Parent.ObjectType:UhdmObjectType.ClassDefn} && method.Name!="new" && !method.GetFieldBool("VpiAutomatic");
        }

        private static ExpressionSyntax? WithoutLocal(ExpressionSyntax expr) => expr switch
        {
            ScopedNameSyntax {Left.Kind:SyntaxKind.LocalScope} scoped=>scoped.Right,
            ScopedNameSyntax {Left:var left} scoped when WithoutLocal(left) is NameSyntax rest=>new ScopedNameSyntax(rest,scoped.Separator,scoped.Right),
            MemberAccessExpressionSyntax {Left:var left} access when WithoutLocal(left) is { } rest=>new MemberAccessExpressionSyntax(rest,access.Dot,access.Name),
            ElementSelectExpressionSyntax {Left:var left} select when WithoutLocal(left) is { } rest=>new ElementSelectExpressionSyntax(rest,select.Select),
            _=>null
        };

        // Turns the receiver's members into paths that start at the receiver.
        private void BindReceiver(UhdmNode node,UhdmNode receiver,UhdmNode cls,int depth)
        {
            if (depth>256 || callerValues.Contains(node)) return;
            foreach (var (name,field) in node.Spec.FlatFieldIndexByName)
            {
                if (name is "Typespec" or "Function" or "Task" or "Attributes") continue;
                if (!node.GetSlot(field).HasValue) continue;
                ref var slot=ref node.AddSlot(field);
                // A link to a declaration stays. The operand of a selection is an expression.
                if (name=="Actual_group" && slot.Ref is not UhdmNode { ObjectType: UhdmObjectType.HierPath or UhdmObjectType.BitSelect or
                        UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect or UhdmObjectType.VarSelect }) continue;
                if (slot.Ref is UhdmNode child) slot.Ref=Bound(child);
                else if (slot.Ref is List<UhdmNode> list)
                    for (int i=0;i<list.Count;i++)
                    {
                        if (node.ObjectType!=UhdmObjectType.HierPath) { list[i]=Bound(list[i]); continue; }
                        // Only the first step of a path is looked up. Its later steps are members already.
                        if (i==0 && !callerValues.Contains(list[0]))
                        {
                            if (list[0].Name=="this") list[0]=Handle(node);
                            else if (IsMember(list[0])) { list.Insert(0,Handle(node)); i++; }
                        }
                        BindReceiver(list[i],receiver,cls,depth+1);
                    }
            }

            UhdmNode Handle(UhdmNode parent)
            {
                var handle=MakeRefObj(receiver.Name,receiver,parent);
                handle.File=node.File;
                handle.LineNo=node.LineNo;
                return handle;
            }
            bool IsMember(UhdmNode value)
            {
                if (value.ObjectType is not (UhdmObjectType.RefObj or UhdmObjectType.BitSelect or UhdmObjectType.PartSelect or
                    UhdmObjectType.IndexedPartSelect or UhdmObjectType.VarSelect)) return false;
                var target=value.GetFieldRef("Actual_group");
                // Some class members are named without a link to their declaration.
                if (target==null) return HasMember(cls,value.Name);
                for (var at=cls;at!=null;at=BaseClass(at)) if (target.Parent==at) return true;
                return false;
            }
            UhdmNode Bound(UhdmNode child)
            {
                if (callerValues.Contains(child)) return child;
                if (child.ObjectType==UhdmObjectType.RefObj && child.Name=="this") return Handle(node);
                BindReceiver(child,receiver,cls,depth+1);
                if (!IsMember(child)) return child;
                var path=db.Create(UhdmObjectType.HierPath);
                path.Parent=node;
                path.File=child.File;
                path.LineNo=child.LineNo;
                path.SetString("VpiName",receiver.Name+"."+child.Name);
                path.AddListRef("Path_elems",Handle(path));
                path.AddListRef("Path_elems",child);
                child.Parent=path;
                return path;
            }
        }
    }
}
