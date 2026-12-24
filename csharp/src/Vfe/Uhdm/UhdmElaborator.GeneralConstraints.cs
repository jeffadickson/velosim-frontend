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

        // An inline constraint that no specialized form covers.
        private UhdmNode GeneralDraw(ExpressionSyntax? receiver,ArrayOrRandomizeMethodExpressionSyntax aw,ConstraintBlockSyntax body,
            ScopeContext scope,UhdmNode owner,SourceManager sm,bool task)
        {
            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            SetLoc(call,aw,sm);
            call.SetString("VpiName","randomize");
            call.SetRef("Prefix",receiver==null ? MakeRefObj("this",null,call) : LowerExpr(receiver,scope,call,sm));
            call.SetRef("With",GeneralPlaceholder(call,aw,sm));
            if (!InPackage(call)) NoteRandomized(DrawnClass(receiver,call,scope));
            drawSites.Add(new(call,receiver,body,scope,sm,true));
            return call;
        }

        private UhdmNode? DrawnClass(ExpressionSyntax? receiver,UhdmNode call,ScopeContext scope) =>
            InferReceiverClass(call.GetFieldRef("Prefix"),scope) ?? (receiver==null ? null : ReceiverClass(receiver,scope));

        // Chooses the classes that need the general solver and lowers their constraints for it.
        private void ResolveGeneralConstraints()
        {
            List<(DrawSite Site,UhdmNode Class)> draws=[];
            foreach (var site in drawSites)
                if (DrawnClass(site.Receiver,site.Call,site.Scope) is { } drawn) draws.Add((site,drawn));
                else if (site.Pending) RefuseDraw(site);
            if (pendingRules.Count==0 && !draws.Any(draw=>draw.Site.Pending)) return;

            static bool Extends(UhdmNode? cls,UhdmNode ancestor)
            {
                for (int depth=0;cls!=null && depth<256;cls=BaseClass(cls),depth++) if (cls==ancestor) return true;
                return false;
            }
            HashSet<UhdmNode> general=new(ReferenceEqualityComparer.Instance);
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
                if (lowered) SetGeneral(site.Block,items);
                else if (pendingRules.Contains(site.Block))
                {
                    var message=$"VFE_UNSUPPORTED_CLASS_CONSTRAINT {site.Block.File}:{site.Block.LineNo} {site.Class.Name}.{site.Block.Name}";
                    site.Block.GetFieldList("Attributes")[0].SetString("VpiName","vfe.unsolved_constraint.1");
                    if (db.Errors.Count!=errors) continue;
                    if (InPackage(site.Class)) unsolvedRules.Add((site.Class,message));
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

        // Names in an inline constraint mean members of the receiver first, then the caller's scope.
        private bool InlineRules(DrawSite site,UhdmNode cls)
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
            var block=site.Call.GetFieldRef("With") ?? GeneralPlaceholder(site.Call,site.Body,site.Source);
            var receiver=db.Create(UhdmObjectType.ClassVar);
            receiver.Parent=block;
            receiver.SetString("VpiName","_receiver");
            receiver.SetBool("VpiAutomatic",true);
            receiver.SetRef("Typespec",WrapRefTypespec(typespec,receiver));
            SetLoc(receiver,site.Body,site.Source);
            var declared=Term("receiver",block,site.Body,site.Source);
            declared.AddListRef("Tf_call_args",MakeRefObj(receiver.Name,receiver,declared));
            List<UhdmNode> items=[];
            var saved=drawCaller;
            drawCaller=site.Scope;
            try
            {
                if (!GeneralItems(site.Body,inner,block,site.Source,items)) return false;
            }
            finally { drawCaller=saved; }
            foreach (var item in items) BindReceiver(item,receiver,cls,0);
            callerValues.Clear();
            items.Insert(0,declared);
            SetGeneral(block,items);
            site.Call.SetRef("With",block);
            return true;
        }

        // local::name, or a path that starts with it, as the caller sees it.
        private UhdmNode? CallerValue(ExpressionSyntax expr,UhdmNode parent,SourceManager sm)
        {
            if (drawCaller is not { } caller || WithoutLocal(expr) is not { } value) return null;
            var node=LowerExpr(value,caller,parent,sm);
            callerValues.Add(node);
            return node;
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
                if (name is "Actual_group" or "Typespec" or "Function" or "Task" or "Attributes") continue;
                if (!node.GetSlot(field).HasValue) continue;
                ref var slot=ref node.AddSlot(field);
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
