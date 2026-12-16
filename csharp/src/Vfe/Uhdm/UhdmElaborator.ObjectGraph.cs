using System.Globalization;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // The schema stores a boolean VpiRandType on each typespec member.
        // Only advertise complete fixed scalar layouts. An unpacked array
        // member must never be treated as a scalar of its element type.
        private readonly HashSet<UhdmNode> scalarLayouts=new(ReferenceEqualityComparer.Instance);

        private UhdmNode? MemberDomains(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count==0) return null;
            List<(ExpressionSyntax Expr,UhdmNode Field,string Member,RangeSelectSyntax? Slice,
                List<ExpressionSyntax> Values)> terms=[];
            static bool Number(ExpressionSyntax e) => DecimalArgument(e)!=null || SizedBound(e)!=null;
            foreach (var row in body.Items.Items)
            {
                if (row is not ExpressionConstraintSyntax item || !item.Soft.IsEmpty) return null;
                ExpressionSyntax left;
                List<ExpressionSyntax> values=[];
                if (item.Expr is BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression} eq &&
                    eq.Attributes.Count==0 && Number(eq.Right))
                {
                    left=eq.Left;
                    values.Add(eq.Right);
                }
                else if (item.Expr is InsideExpressionSyntax inside)
                {
                    left=inside.Expr;
                    foreach (var value in inside.Ranges.ValueRanges.Nodes)
                    {
                        if (value is ValueRangeExpressionSyntax range && range.Op.Kind==TokenKind.Colon &&
                            Number(range.Left) && Number(range.Right)) values.Add(value);
                        else if (Number(value)) values.Add(value);
                        else return null;
                    }
                    if (values.Count==0) return null;
                }
                else return null;
                List<string> names=[];
                RangeSelectSyntax? slice=null;
                if (left is ScopedNameSyntax {Right:IdentifierSelectNameSyntax right} dot &&
                    dot.Separator.Kind==TokenKind.Dot && right.Selectors.Count==1 &&
                    right.Selectors[0].Selector is RangeSelectSyntax r && CollectDottedParts(dot.Left,names))
                {
                    names.Add(right.Identifier.ValueText);
                    slice=r;
                }
                else if (left is ElementSelectExpressionSyntax el && el.Select.Selector is RangeSelectSyntax rs &&
                    CollectDottedParts(el.Left,names)) slice=rs;
                else if (!CollectDottedParts(left,names)) return null;
                if (slice!=null && (slice.Kind!=SyntaxKind.SimpleRangeSelect || DecimalArgument(slice.Left)==null ||
                    DecimalArgument(slice.Right)==null)) return null;
                if (names.Count!=2 || scope.LookupDecl(names[0]) is not { } field || field.Parent!=cls ||
                    field.ObjectType is not (UhdmObjectType.StructVar or UhdmObjectType.UnionVar) ||
                    field.GetFieldInt("VpiRandType")!=2 ||
                    field.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec") is not { } layout ||
                    !scalarLayouts.Contains(layout) ||
                    !layout.GetFieldList("Members").Any(m=>m.Name==names[1])) return null;
                terms.Add((item.Expr,field,names[1],slice,values));
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.member_domains.1");
            block.AddListRef("Attributes",tag);
            foreach (var item in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,item.Expr,sm);
                op.SetInt("VpiOpType",item.Expr is InsideExpressionSyntax ? UhdmVpi.VpiInsideOp : UhdmVpi.VpiEqOp);
                var path=db.Create(UhdmObjectType.HierPath);
                path.Parent=op;
                path.AddListRef("Path_elems",MakeRefObj(item.Field.Name,item.Field,path));
                if (item.Slice is { } slice)
                {
                    var part=db.Create(UhdmObjectType.PartSelect);
                    part.Parent=path;
                    SetLoc(part,slice,sm);
                    part.SetString("VpiName",item.Member);
                    part.SetBool("VpiConstantSelect",true);
                    part.SetRef("Left_range",LowerExpr(slice.Left,scope,part,sm));
                    part.SetRef("Right_range",LowerExpr(slice.Right,scope,part,sm));
                    path.AddListRef("Path_elems",part);
                }
                else path.AddListRef("Path_elems",MakeRefObj(item.Member,null,path));
                op.AddListRef("Operands",path);
                foreach (var value in item.Values)
                {
                    if (value is ValueRangeExpressionSyntax span)
                    {
                        var bounds=db.Create(UhdmObjectType.Range);
                        bounds.Parent=op;
                        SetLoc(bounds,span,sm);
                        bounds.SetRef("Left_expr",LowerExpr(span.Left,scope,bounds,sm));
                        bounds.SetRef("Right_expr",LowerExpr(span.Right,scope,bounds,sm));
                        op.AddListRef("Operands",bounds);
                    }
                    else op.AddListRef("Operands",LowerExpr(value,scope,op,sm));
                }
                block.AddListRef("Constraint_items",op);
            }
            return block;
        }

        // Retain the loop binder and both array paths. Only the guarded
        // predecessor idiom can cover the full chain without an index -1.
        private UhdmNode? FixedObjects(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count==0) return null;
            static ConstraintItemSyntax Single(ConstraintItemSyntax row) =>
                row is ConstraintBlockSyntax block && block.Items.Count==1 ? block.Items[0] : row;
            static (string Array,string Field,ExpressionSyntax Index)? Member(ExpressionSyntax value)
            {
                ExpressionSyntax root;
                string field;
                if (value is ScopedNameSyntax {Right:IdentifierNameSyntax id} dot && dot.Separator.Kind==TokenKind.Dot)
                    (root,field)=(dot.Left,id.Identifier.ValueText);
                else if (value is MemberAccessExpressionSyntax ma) (root,field)=(ma.Left,ma.Name.ValueText);
                else return null;
                if (root is not IdentifierSelectNameSyntax sub || sub.Selectors.Count!=1 ||
                    sub.Selectors[0].Selector is not BitSelectSyntax selected) return null;
                return (sub.Identifier.ValueText,field,selected.Expr);
            }
            UhdmNode? ArrayDecl(string key)
            {
                var a=scope.LookupDecl(key);
                return a?.Parent==cls && a.ObjectType==UhdmObjectType.ArrayVar &&
                    a.GetFieldInt("VpiRandType")==2 && a.GetFieldList("Variables").Count==1 &&
                    a.GetFieldList("Variables")[0].ObjectType==UhdmObjectType.ClassVar &&
                    a.GetFieldList("Attributes").Any(t=>t.Name=="vfe.fixed_sequence.1") ? a : null;
            }
            List<(ExpressionSyntax Site,UhdmNode Array,string Field,int Left,int Right)> pairs=[];
            ValueRangeExpressionSyntax? interval=null;
            string? binder=null;
            if (body.Items.Count==1 && body.Items[0] is LoopConstraintSyntax loop)
            {
                if (loop.LoopList.ArrayName is not IdentifierNameSyntax name ||
                    loop.LoopList.LoopVariables.Count!=1 ||
                    loop.LoopList.LoopVariables.FirstNode is not IdentifierNameSyntax index ||
                    ArrayDecl(name.Identifier.ValueText) is not { } array) return null;
                binder=index.Identifier.ValueText;
                bool Bound(ExpressionSyntax e) => e is IdentifierNameSyntax id && id.Identifier.ValueText==binder;
                if (binder==array.Name || binder.Length==0) return null;
                var item=Single(loop.Constraints);
                if (item is ExpressionConstraintSyntax {Expr:InsideExpressionSyntax inside} term &&
                    term.Soft.IsEmpty && inside.Ranges.ValueRanges.Count==1 &&
                    inside.Ranges.ValueRanges.FirstNode is ValueRangeExpressionSyntax range &&
                    range.Op.Kind==TokenKind.Colon && DecimalArgument(range.Left) is int lo &&
                    DecimalArgument(range.Right) is int hi && lo<=hi &&
                    Member(inside.Expr) is { } dest && dest.Array==array.Name && Bound(dest.Index))
                {
                    interval=range;
                    pairs.Add((inside,array,dest.Field,0,0));
                }
                else if (item is ConditionalConstraintSyntax {ElseClause:null,Condition:BinaryExpressionSyntax guard} branch &&
                    guard.Attributes.Count==0 && guard.Kind==SyntaxKind.InequalityExpression &&
                    Bound(guard.Left) && DecimalArgument(guard.Right)==0 &&
                    Single(branch.Constraints) is ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax cmp} condition &&
                    condition.Soft.IsEmpty && cmp.Attributes.Count==0 && cmp.Kind==SyntaxKind.GreaterThanExpression &&
                    Member(cmp.Left) is { } later && later.Array==array.Name && Bound(later.Index) &&
                    Member(cmp.Right) is { } prior && prior.Array==array.Name && prior.Field==later.Field &&
                    prior.Index is BinaryExpressionSyntax {Kind:SyntaxKind.SubtractExpression} minus &&
                    minus.Attributes.Count==0 && Bound(minus.Left) && DecimalArgument(minus.Right)==1)
                    pairs.Add((cmp,array,later.Field,-1,0));
                else return null;
            }
            else foreach (var row in body.Items.Items)
            {
                if (row is not ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax cmp} item ||
                    !item.Soft.IsEmpty || cmp.Attributes.Count!=0 || cmp.Kind!=SyntaxKind.LessThanExpression ||
                    Member(cmp.Left) is not { } left || Member(cmp.Right) is not { } right ||
                    left.Array!=right.Array || left.Field!=right.Field || ArrayDecl(left.Array) is not { } array ||
                    DecimalArgument(left.Index) is not int a || DecimalArgument(right.Index) is not int b || b!=a+1L)
                    return null;
                pairs.Add((cmp,array,left.Field,a,b));
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.fixed_objects.1");
            block.AddListRef("Attributes",tag);
            var owner=block;
            UhdmNode? variable=null;
            if (binder!=null)
            {
                var group=db.Create(UhdmObjectType.ConstrForeach);
                group.Parent=block;
                group.SetRef("Variable",MakeRefObj(pairs[0].Array.Name,pairs[0].Array,group));
                variable=db.Create(UhdmObjectType.IntVar);
                variable.Parent=group;
                variable.SetString("VpiName",binder);
                group.AddListRef("VpiLoopVars",variable);
                block.AddListRef("Constraint_items",group);
                owner=group;
                if (interval==null)
                {
                    var branch=db.Create(UhdmObjectType.ConstrIf);
                    branch.Parent=group;
                    var cond=db.Create(UhdmObjectType.Operation);
                    cond.Parent=branch;
                    cond.SetInt("VpiOpType",UhdmVpi.VpiNeqOp);
                    cond.AddListRef("Operands",MakeRefObj(binder,variable,cond));
                    var zero=MakeUIntConst(0,32,true);
                    zero.Parent=cond;
                    cond.AddListRef("Operands",zero);
                    branch.SetRef("Condition",cond);
                    group.AddListRef("Constraint_exprs",branch);
                    owner=branch;
                }
            }
            foreach (var (site,array,field,a,b) in pairs)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=owner;
                SetLoc(op,site,sm);
                op.SetInt("VpiOpType",interval==null ? UhdmVpi.VpiLtOp : UhdmVpi.VpiInsideOp);
                UhdmNode Operand(int pos)
                {
                    var path=db.Create(UhdmObjectType.HierPath);
                    path.Parent=op;
                    var sub=db.Create(UhdmObjectType.BitSelect);
                    sub.Parent=path;
                    sub.SetString("VpiName",array.Name);
                    sub.SetRef("Actual_group",array);
                    UhdmNode index;
                    if (variable==null) index=MakeUIntConst(pos,32,true);
                    else if (pos==0) index=MakeRefObj(variable.Name,variable,sub);
                    else
                    {
                        index=db.Create(UhdmObjectType.Operation);
                        index.SetInt("VpiOpType",UhdmVpi.VpiSubOp);
                        index.AddListRef("Operands",MakeRefObj(variable.Name,variable,index));
                        var one=MakeUIntConst(1,32,true);
                        one.Parent=index;
                        index.AddListRef("Operands",one);
                    }
                    index.Parent=sub;
                    sub.SetRef("VpiIndex",index);
                    path.AddListRef("Path_elems",sub);
                    path.AddListRef("Path_elems",MakeRefObj(field,null,path));
                    return path;
                }
                op.AddListRef("Operands",Operand(a));
                if (interval!=null)
                {
                    var span=db.Create(UhdmObjectType.Range);
                    span.Parent=op;
                    span.SetRef("Left_expr",LowerExpr(interval.Left,scope,span,sm));
                    span.SetRef("Right_expr",LowerExpr(interval.Right,scope,span,sm));
                    op.AddListRef("Operands",span);
                }
                else op.AddListRef("Operands",Operand(b));
                owner.AddListRef(owner==block?"Constraint_items":"Constraint_exprs",op);
            }
            return block;
        }

        // State selectors are sampled from the receiver, never from the
        // candidate. Keep disable soft in source order, even when a hard
        // equality in the same branch would mask the preference anyway.
        private UhdmNode? StatePins(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            List<(BinaryExpressionSyntax Test,UhdmNode State,bool Invert,ExpressionSyntax Target,
                List<string> Names,ExpressionSyntax? Value)> rows=[];
            foreach (var item in body.Items.Items)
            {
                var branch=item as ConditionalConstraintSyntax;
                var arrow=item as ImplicationConstraintSyntax;
                var expr=branch?.Condition ?? arrow?.Left;
                while (expr is ParenthesizedExpressionSyntax paren) expr=paren.Expression;
                if (expr is not BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression,
                    Left:IdentifierNameSyntax id} condition || condition.Attributes.Count!=0 ||
                    scope.LookupDecl(id.Identifier.ValueText) is not {ObjectType:UhdmObjectType.BitVar} state ||
                    state.Parent!=cls || state.GetFieldInt("VpiRandType")!=1 ||
                    state.GetFieldBool("VpiSigned") || !state.GetFieldBool("VpiAutomatic") ||
                    SizedBound(condition.Right) is not { } bound || bound.Width!=state.GetFieldInt("VpiSize"))
                    return null;
                bool Arm(ConstraintItemSyntax row,bool invert)
                {
                    if (row is ConstraintBlockSyntax group)
                        return group.Items.Count!=0 && group.Items.Items.All(child=>Arm(child,invert));
                    ExpressionSyntax target;
                    ExpressionSyntax? value=null;
                    if (row is DisableConstraintSyntax disable) target=disable.Name;
                    else if (row is ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax
                        {Kind:SyntaxKind.EqualityExpression} eq} term && term.Soft.IsEmpty &&
                        eq.Attributes.Count==0 && SizedBound(eq.Right)!=null)
                    {
                        target=eq.Left;
                        value=eq.Right;
                    }
                    else return false;
                    List<string> path=[];
                    if (!CollectDottedParts(target,path) || path.Count is <1 or >16 || path.Contains("$root"))
                        return false;
                    rows.Add((condition,state,invert,target,path,value));
                    return true;
                }
                if (!Arm(branch?.Constraints ?? arrow!.Constraints,false) ||
                    branch?.ElseClause!=null && !Arm(branch.ElseClause.Constraints,true)) return null;
            }
            if (!rows.Any(row=>row.Value==null)) return null;
            UhdmNode New(UhdmObjectType kind,UhdmNode parent,SyntaxNode site)
            {
                var node=db.Create(kind);
                node.Parent=parent;
                SetLoc(node,site,sm);
                return node;
            }
            var block=New(UhdmObjectType.Constraint,cls,body);
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=New(UhdmObjectType.Attribute,block,body);
            tag.SetString("VpiName","vfe.state_pins.1");
            block.AddListRef("Attributes",tag);
            foreach (var (test,state,invert,site,path,value) in rows)
            {
                var branch=New(UhdmObjectType.ConstrIf,block,test);
                block.AddListRef("Constraint_items",branch);
                var guard=New(UhdmObjectType.Operation,branch,test);
                branch.SetRef("Condition",guard);
                guard.SetInt("VpiOpType",invert ? UhdmVpi.VpiNeqOp : UhdmVpi.VpiEqOp);
                guard.AddListRef("Operands",MakeRefObj(state.Name,state,guard));
                guard.AddListRef("Operands",LowerExpr(test.Right,scope,guard,sm));
                var action=New(value==null ? UhdmObjectType.SoftDisable : UhdmObjectType.Operation,branch,site);
                branch.AddListRef("Constraint_exprs",action);
                UhdmNode dest;
                if (path.Count==1) dest=MakeRefObj(path[0],null,action);
                else
                {
                    dest=New(UhdmObjectType.HierPath,action,site);
                    foreach (var name in path) dest.AddListRef("Path_elems",MakeRefObj(name,null,dest));
                }
                if (value==null) action.SetRef("Expr",dest);
                else
                {
                    action.SetInt("VpiOpType",UhdmVpi.VpiEqOp);
                    action.AddListRef("Operands",dest);
                    action.AddListRef("Operands",LowerExpr(value,scope,action,sm));
                }
            }
            return block;
        }

        // Validate a complete conjunction before allocating its graph. Bare
        // paths are relative to the randomized object, never the caller.
        // Accept homogeneous groups only. The native graph solver orders
        // soft pins by declaration depth, then by source order. A nested
        // hard condition must remain a predicate, never a default.
        private UhdmNode? ObjectPins(ConstraintBlockSyntax body,UhdmNode cls,SourceManager sm)
        {
            static (uint Value,int Width)? Literal(ExpressionSyntax expr)=>
                DecimalArgument(expr) is int v ? ((uint)v,32):SizedBound(expr);
            static List<string>? Path(ExpressionSyntax expr)
            {
                List<string> names=[];
                return CollectDottedParts(expr,names) && names.Count is >=1 and <=16 &&
                    !names.Contains("$root") ? names:null;
            }
            List<(List<string> Name,ExpressionSyntax Site,ExpressionSyntax Min,ExpressionSyntax? Max,
                IdentifierNameSyntax? Guard)> terms=[];
            bool? soft=null;
            foreach (var item in body.Items.Items)
            {
                var row=item;
                IdentifierNameSyntax? guard=null;
                if (row is ConditionalConstraintSyntax {ElseClause:null,Condition:IdentifierNameSyntax condition} branch)
                {
                    guard=condition;
                    row=branch.Constraints;
                    while (row is ConstraintBlockSyntax group && group.Items.Count==1) row=group.Items[0];
                }
                if (row is not ExpressionConstraintSyntax term) return null;
                soft ??= !term.Soft.IsEmpty;
                if (soft!=!term.Soft.IsEmpty || (guard!=null && soft==true)) return null;
                if (term.Expr is BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression} eq &&
                    eq.Attributes.Count==0 && Path(eq.Left) is { } path && Literal(eq.Right)!=null &&
                    (path.Count>1 || soft==true))
                    terms.Add((path,eq.Left,eq.Right,null,guard));
                else if (guard==null && soft==false && term.Expr is InsideExpressionSyntax inside &&
                    Path(inside.Expr) is { } key && inside.Ranges.ValueRanges.Count==1 &&
                    inside.Ranges.ValueRanges.FirstNode is ValueRangeExpressionSyntax range &&
                    range.Op.Kind==TokenKind.Colon && SizedBound(range.Left) is {Width:32} lo &&
                    SizedBound(range.Right) is {Width:32} hi && lo.Value<=hi.Value)
                    terms.Add((key,inside.Expr,range.Left,range.Right,null));
                else return null;
            }
            if (terms.Count==0) return null;
            UhdmNode New(UhdmObjectType kind,UhdmNode parent,SyntaxNode site)
            {
                var node=db.Create(kind);
                node.Parent=parent;
                SetLoc(node,site,sm);
                return node;
            }
            UhdmNode Constant(ExpressionSyntax expr,UhdmNode parent)
            {
                var (value,width)=Literal(expr)!.Value;
                var node=MakeUIntConst(value,width,expr is LiteralExpressionSyntax);
                node.Parent=parent;
                SetLoc(node,expr,sm);
                return node;
            }
            var block=New(UhdmObjectType.Constraint,cls,body);
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=New(UhdmObjectType.Attribute,block,body);
            tag.SetString("VpiName",soft==true ? "vfe.soft_pins.1":"vfe.object_pins.1");
            block.AddListRef("Attributes",tag);
            foreach (var (path,site,low,high,guard) in terms)
            {
                var parent=block;
                if (guard!=null)
                {
                    parent=New(UhdmObjectType.ConstrIf,block,guard);
                    parent.SetRef("Condition",MakeRefObj(guard.Identifier.ValueText,null,parent));
                    block.AddListRef("Constraint_items",parent);
                }
                var op=New(UhdmObjectType.Operation,parent,site);
                parent.AddListRef(guard==null ? "Constraint_items":"Constraint_exprs",op);
                op.SetInt("VpiOpType",high==null ? UhdmVpi.VpiEqOp:UhdmVpi.VpiInsideOp);
                if (path.Count==1) op.AddListRef("Operands",MakeRefObj(path[0],null,op));
                else
                {
                    var target=New(UhdmObjectType.HierPath,op,site);
                    foreach (var name in path) target.AddListRef("Path_elems",MakeRefObj(name,null,target));
                    op.AddListRef("Operands",target);
                }
                if (high==null) op.AddListRef("Operands",Constant(low,op));
                else
                {
                    var range=New(UhdmObjectType.Range,op,site);
                    range.SetRef("Left_expr",Constant(low,range));
                    range.SetRef("Right_expr",Constant(high,range));
                    op.AddListRef("Operands",range);
                }
            }
            return block;
        }

        // Preserve both disjuncts as ordinary UHDM operations. The receiver
        // may inherit either source. Bind names against its full lineage
        // when the storage for the concrete draw is available.
        private UhdmNode? EqualityChoice(ConstraintBlockSyntax body,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count!=1 ||
                body.Items.Items[0] is not ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax
                    {Kind:SyntaxKind.LogicalOrExpression,Left:BinaryExpressionSyntax left,
                        Right:BinaryExpressionSyntax right} choice} item ||
                !item.Soft.IsEmpty || choice.Attributes.Count!=0) return null;
            static bool Pair(BinaryExpressionSyntax expr) =>
                expr.Kind==SyntaxKind.EqualityExpression && expr.Attributes.Count==0 &&
                expr.Left is IdentifierNameSyntax && expr.Right is IdentifierNameSyntax;
            if (!Pair(left) || !Pair(right)) return null;
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.equality_choice.1");
            block.AddListRef("Attributes",tag);
            var either=db.Create(UhdmObjectType.Operation);
            either.Parent=block;
            SetLoc(either,choice,sm);
            either.SetInt("VpiOpType",UhdmVpi.VpiLogOrOp);
            block.AddListRef("Constraint_items",either);
            foreach (var expr in new[]{left,right})
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=either;
                SetLoc(op,expr,sm);
                op.SetInt("VpiOpType",UhdmVpi.VpiEqOp);
                foreach (var side in new[]{expr.Left,expr.Right})
                {
                    var name=((IdentifierNameSyntax)side).Identifier.ValueText;
                    var field=MakeRefObj(name,null,op);
                    SetLoc(field,side,sm);
                    op.AddListRef("Operands",field);
                }
                either.AddListRef("Operands",op);
            }
            return block;
        }

        private UhdmNode? ObjectGraph(ConstraintBlockSyntax body, ScopeContext scope,
            UhdmNode owner, SourceManager sm, ExpressionSyntax? receiver=null, bool task=false)
        {
            // Inline paths are relative to one typed receiver. Never
            // reinterpret another lexical object as a receiver member.
            static UhdmNode? ClassOf(UhdmNode? variable) =>
                variable?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn");
            var target=receiver is IdentifierNameSyntax id ? ClassOf(scope.LookupDecl(id.Identifier.ValueText)) : null;
            if (receiver!=null && target==null) return null;
            bool nested=false;
            bool Path(ExpressionSyntax expr)
            {
                List<string> names=[];
                if (!CollectDottedParts(expr,names) || names.Count is <1 or >16 || names[0]=="$root") return false;
                // The optional parentheses on array.size do not turn
                // it into a data member of a class object.
                if (names.Count==2 && names[1]=="size" &&
                    scope.LookupDecl(names[0])?.ObjectType==UhdmObjectType.ArrayVar) return false;
                if (target!=null)
                {
                    UhdmNode? current=target;
                    foreach (var name in names)
                    {
                        var field=current?.GetFieldList("Variables").FirstOrDefault(f=>f.Name==name);
                        if (field==null) return false;
                        current=ClassOf(field);
                    }
                }
                nested |= names.Count>1;
                return true;
            }
            static int? Endpoint(ExpressionSyntax e)
            {
                if (SignedDecimalArgument(e) is int dec) return dec;
                if (e is IntegerVectorExpressionSyntax v && v.Size.RawText=="32" &&
                    v.Base.RawText.Equals("'h",StringComparison.OrdinalIgnoreCase) &&
                    uint.TryParse(v.Value.RawText,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out var n) &&
                    n<=int.MaxValue) return (int)n;
                return null;
            }
            List<ExpressionSyntax> terms=[];
            foreach (var item in body.Items.Items)
            {
                // Preserve interval bounds alongside hierarchy edges. A
                // separate scalar solve would ignore the nested dependency.
                if (item is ExpressionConstraintSyntax {Expr:InsideExpressionSyntax inside} membership &&
                    membership.Soft.IsEmpty && inside.Ranges.ValueRanges.Count==1 &&
                    inside.Ranges.ValueRanges.FirstNode is ValueRangeExpressionSyntax range &&
                    range.Op.Kind==TokenKind.Colon && SignedDecimalArgument(range.Left) is int lo &&
                    SignedDecimalArgument(range.Right) is int hi && lo<=hi && Path(inside.Expr))
                {
                    terms.Add(inside);
                    continue;
                }
                if (item is not ExpressionConstraintSyntax { Expr: BinaryExpressionSyntax b } term ||
                    !term.Soft.IsEmpty || b.Attributes.Count!=0 ||
                    b.Kind is not (SyntaxKind.EqualityExpression or SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression))
                    return null;
                if (b.Left is BinaryExpressionSyntax { Kind: SyntaxKind.AddExpression } sum)
                {
                    if (b.Kind!=SyntaxKind.LessThanExpression || sum.Attributes.Count!=0 ||
                        !Path(sum.Left) || !Path(sum.Right) || DecimalArgument(b.Right)==null) return null;
                }
                else if (!Path(b.Left) || (Endpoint(b.Right)==null && !Path(b.Right)) ||
                         (b.Right is IntegerVectorExpressionSyntax && b.Kind!=SyntaxKind.EqualityExpression)) return null;
                terms.Add(b);
            }
            if (terms.Count==0 || (!nested && (receiver!=null ||
                !terms.Any(t=>t is BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression,Right:IdentifierNameSyntax})))) return null;

            UhdmNode Operand(ExpressionSyntax expr,UhdmNode parent)
            {
                UhdmNode result;
                if (expr is BinaryExpressionSyntax sum)
                {
                    result=db.Create(UhdmObjectType.Operation);
                    result.SetInt("VpiOpType",UhdmVpi.VpiAddOp);
                    result.AddListRef("Operands",Operand(sum.Left,result));
                    result.AddListRef("Operands",Operand(sum.Right,result));
                }
                else if (Endpoint(expr) is int value)
                    result=MakeUIntConst(value,32,expr is not IntegerVectorExpressionSyntax);
                else
                {
                    List<string> names=[];
                    CollectDottedParts(expr,names);
                    if (names.Count==1) result=MakeRefObj(names[0],null,parent);
                    else
                    {
                        result=db.Create(UhdmObjectType.HierPath);
                        foreach (var name in names)
                            result.AddListRef("Path_elems",MakeRefObj(name,null,result));
                    }
                }
                result.Parent=parent;
                SetLoc(result,expr,sm);
                return result;
            }
            UhdmNode? call=null;
            if (receiver!=null)
            {
                call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
                call.Parent=owner;
                SetLoc(call,receiver,sm);
                call.SetString("VpiName","randomize");
                call.SetRef("Prefix",LowerExpr(receiver,scope,call,sm));
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=call ?? owner;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=block;
            attr.SetString("VpiName","vfe.object_graph.1");
            block.AddListRef("Attributes",attr);
            foreach (var expr in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,expr,sm);
                if (expr is InsideExpressionSyntax inside)
                {
                    var range=(ValueRangeExpressionSyntax)inside.Ranges.ValueRanges.FirstNode!;
                    op.SetInt("VpiOpType",UhdmVpi.VpiInsideOp);
                    op.AddListRef("Operands",Operand(inside.Expr,op));
                    var span=db.Create(UhdmObjectType.Range);
                    span.Parent=op;
                    SetLoc(span,range,sm);
                    span.SetRef("Left_expr",Operand(range.Left,span));
                    span.SetRef("Right_expr",Operand(range.Right,span));
                    op.AddListRef("Operands",span);
                    block.AddListRef("Constraint_items",op);
                    continue;
                }
                var b=(BinaryExpressionSyntax)expr;
                op.SetInt("VpiOpType",BinaryVpiOp(b.Kind));
                op.AddListRef("Operands",Operand(b.Left,op));
                op.AddListRef("Operands",Operand(b.Right,op));
                block.AddListRef("Constraint_items",op);
            }
            call?.SetRef("With",block);
            return call ?? block;
        }
    }
}
