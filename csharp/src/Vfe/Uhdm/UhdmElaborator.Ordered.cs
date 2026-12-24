using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Preserve a mixed solve-before distribution as a set of factors.
        // Do not assign a flat weight per assignment of dependent fields.
        private readonly HashSet<UhdmNode> orderedClasses=new(ReferenceEqualityComparer.Instance);

        // A whole-array unique constraint and per-index comparisons must
        // be solved together. Preserve all selected positions explicitly.
        private UhdmNode? WholeUnique(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            var groups=body.Items.Items.OfType<UniquenessConstraintSyntax>().ToArray();
            if (groups.Length!=1 || groups[0].Ranges.ValueRanges.Count!=1 ||
                groups[0].Ranges.ValueRanges.FirstNode is not IdentifierNameSyntax id ||
                scope.LookupDecl(id.Identifier.ValueText) is not {ObjectType:UhdmObjectType.ArrayVar} array ||
                array.Parent!=parent || array.GetFieldInt("VpiRandType")!=2 ||
                !array.GetFieldList("Attributes").Any(a=>a.Name=="vfe.fixed_sequence.1")) return null;
            List<(BinaryExpressionSyntax Term,ExpressionSyntax Index)> limits=[];
            foreach (var row in body.Items.Items)
            {
                if (row is UniquenessConstraintSyntax) continue;
                var current=row;
                if (row is ConstraintBlockSyntax set && set.Items.Count==1) current=set.Items[0];
                if (current is not ExpressionConstraintSyntax item || !item.Soft.IsEmpty) return null;
                var expr=item.Expr;
                if (expr is ConcatenationExpressionSyntax single && single.Expressions.Count==1)
                    expr=single.Expressions.FirstNode!;
                if (expr is not BinaryExpressionSyntax cmp || cmp.Attributes.Count!=0 ||
                    cmp.Kind is not (SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression or
                        SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanEqualExpression or SyntaxKind.EqualityExpression) ||
                    DecimalArgument(cmp.Right)==null || cmp.Left is not IdentifierSelectNameSyntax select ||
                    select.Identifier.ValueText!=array.Name || select.Selectors.Count!=1 ||
                    select.Selectors[0].Selector is not BitSelectSyntax index || DecimalArgument(index.Expr)==null) return null;
                limits.Add((cmp,index.Expr));
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=parent;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.unique_array.1");
            block.AddListRef("Attributes",tag);
            var group=db.Create(UhdmObjectType.Operation);
            group.Parent=block;
            SetLoc(group,groups[0],sm);
            group.SetInt("VpiOpType",UhdmVpi.VpiListOp);
            group.AddListRef("Operands",MakeRefObj(array.Name,array,group));
            block.AddListRef("Constraint_items",group);
            foreach (var (cmp,index) in limits)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,cmp,sm);
                op.SetInt("VpiOpType",BinaryVpiOp(cmp.Kind));
                var sub=db.Create(UhdmObjectType.BitSelect);
                sub.Parent=op;
                sub.SetString("VpiName",array.Name);
                sub.SetRef("Actual_group",array);
                sub.SetRef("VpiIndex",LowerExpr(index,scope,sub,sm));
                op.AddListRef("Operands",sub);
                op.AddListRef("Operands",LowerExpr(cmp.Right,scope,op,sm));
                block.AddListRef("Constraint_items",op);
            }
            return block;
        }

        // Retain solve-before endpoints as selections, including struct
        // member identity. Preserve the loop binder in the selected index.
        private UhdmNode? ElementOrder(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count!=1) return null;
            var loop=body.Items[0] as LoopConstraintSyntax;
            UhdmNode? array=null;
            string index="";
            var items=body.Items.Items;
            if (loop!=null)
            {
                if (loop.LoopList.ArrayName is not IdentifierNameSyntax id || loop.LoopList.LoopVariables.Count!=1 ||
                    loop.LoopList.LoopVariables.FirstNode is not IdentifierNameSyntax iter ||
                    loop.Constraints is not ConstraintBlockSyntax group ||
                    scope.LookupDecl(id.Identifier.ValueText) is not {ObjectType:UhdmObjectType.ArrayVar} field ||
                    field.Parent!=cls || field.GetFieldInt("VpiRandType")!=2 ||
                    field.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiStaticArray ||
                    scope.LookupArrayDims(field.Name) is not ArrayDimInfo shape ||
                    shape.Dims.Length!=1 || shape.Dims[0].Low!=0 || shape.Dims[0].Length>256) return null;
                array=field;
                index=iter.Identifier.ValueText;
                if (index==array.Name || group.Items.Count==0) return null;
                items=group.Items.Items;
            }
            if (items[0] is not SolveBeforeConstraintSyntax) return null;
            UhdmNode? binder=null;
            UhdmNode New(UhdmObjectType type,UhdmNode parent,SyntaxNode site)
            {
                var node=db.Create(type);
                node.Parent=parent;
                SetLoc(node,site,sm);
                return node;
            }
            UhdmNode Number(uint value,int width,UhdmNode parent)
            {
                // Literal coordinates and equality selectors are decimal
                // int. Preserve unsigned widths on array element literals.
                var n=MakeUIntConst(value,width,width==32 && value<=int.MaxValue);
                n.Parent=parent;
                return n;
            }
            bool Endpoint(ExpressionSyntax expr,UhdmNode? owner,string list)
            {
                if (expr is IdentifierNameSyntax id && id.Identifier.ValueText!=index &&
                    scope.LookupDecl(id.Identifier.ValueText) is { } field && field.Parent==cls &&
                    field.ObjectType is UhdmObjectType.BitVar or UhdmObjectType.IntVar &&
                    field.GetFieldInt("VpiRandType")==2)
                {
                    if (owner!=null) owner.AddListRef(list,MakeRefObj(field.Name,field,owner));
                    return true;
                }
                var member=expr as MemberAccessExpressionSyntax;
                if ((member?.Left ?? expr) is not IdentifierSelectNameSyntax selected ||
                    selected.Selectors.Count!=1 || selected.Selectors[0].Selector is not BitSelectSyntax sub ||
                    scope.LookupDecl(selected.Identifier.ValueText) is not {ObjectType:UhdmObjectType.ArrayVar} arr ||
                    arr.Parent!=cls || arr.GetFieldInt("VpiRandType")!=2 ||
                    arr.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiStaticArray ||
                    scope.LookupArrayDims(arr.Name) is not ArrayDimInfo shape ||
                    shape.Dims.Length!=1 || shape.Dims[0].Low!=0 || shape.Dims[0].Length>256) return false;
                var position=DecimalArgument(sub.Expr);
                if (array!=null ? arr!=array || sub.Expr is not IdentifierNameSyntax key || key.Identifier.ValueText!=index :
                    position==null || position>=shape.Dims[0].Length) return false;
                UhdmNode? slot=null;
                if (member!=null)
                {
                    var leaf=arr.GetFieldList("Variables").SingleOrDefault();
                    var layout=leaf?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
                    if (layout==null || !scalarLayouts.Contains(layout) || layout.ObjectType!=UhdmObjectType.StructTypespec ||
                        layout.GetFieldList("Members").FirstOrDefault(m=>m.Name==member.Name.ValueText) is not { } part)
                        return false;
                    slot=part;
                }
                if (owner==null) return true;
                var parent=owner;
                if (slot!=null)
                {
                    parent=New(UhdmObjectType.HierPath,owner,expr);
                    owner.AddListRef(list,parent);
                    list="Path_elems";
                }
                var cell=New(UhdmObjectType.BitSelect,parent,selected);
                cell.SetString("VpiName",arr.Name);
                cell.SetRef("Actual_group",arr);
                cell.SetRef("VpiIndex",binder!=null ? MakeRefObj(index,binder,cell) : Number((uint)position!.Value,32,cell));
                parent.AddListRef(list,cell);
                if (slot!=null) parent.AddListRef(list,MakeRefObj(slot.Name,slot,parent));
                return true;
            }
            bool Emit(ConstraintItemSyntax row,UhdmNode? owner,string list)
            {
                if (row is SolveBeforeConstraintSyntax order)
                {
                    if (order.BeforeExpr.Count!=1 || order.AfterExpr.Count==0 ||
                        loop==null && order.BeforeExpr.FirstNode is not IdentifierSelectNameSyntax) return false;
                    var edge=owner==null ? null:New(UhdmObjectType.ConstraintOrdering,owner,row);
                    if (edge!=null) owner!.AddListRef(list,edge);
                    return Endpoint(order.BeforeExpr.FirstNode!,edge,"Solve_befores") &&
                        order.AfterExpr.Nodes.All(e=>Endpoint(e,edge,"Solve_afters"));
                }
                if (array==null) return false;
                if (row is ConditionalConstraintSyntax {ElseClause:{ } other,
                    Condition:BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression,
                        Left:IdentifierNameSyntax id} condition} branch &&
                    condition.Attributes.Count==0 && DecimalArgument(condition.Right) is int selector &&
                    scope.LookupDecl(id.Identifier.ValueText) is {ObjectType:UhdmObjectType.BitVar} mode &&
                    mode.Parent==cls && mode.GetFieldInt("VpiRandType")==2)
                {
                    UhdmNode? node=null;
                    if (owner!=null)
                    {
                        node=New(UhdmObjectType.ConstrIfElse,owner,row);
                        owner.AddListRef(list,node);
                        var op=New(UhdmObjectType.Operation,node,condition);
                        op.SetInt("VpiOpType",UhdmVpi.VpiEqOp);
                        op.AddListRef("Operands",MakeRefObj(mode.Name,mode,op));
                        op.AddListRef("Operands",Number((uint)selector,32,op));
                        node.SetRef("Condition",op);
                    }
                    return Emit(branch.Constraints,node,"Constraint_exprs") &&
                        Emit(other.Constraints,node,"Else_constraint_exprs");
                }
                if (row is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty) return false;
                var eq=term.Expr as BinaryExpressionSyntax;
                var set=term.Expr as InsideExpressionSyntax;
                if ((eq?.Left ?? set?.Expr) is not IdentifierSelectNameSyntax target ||
                    eq!=null && (eq.Kind!=SyntaxKind.EqualityExpression || eq.Attributes.Count!=0)) return false;
                var rule=owner==null ? null:New(UhdmObjectType.Operation,owner,row);
                if (!Endpoint(target,rule,"Operands")) return false;
                if (rule!=null)
                {
                    rule.SetInt("VpiOpType",set==null ? UhdmVpi.VpiEqOp:UhdmVpi.VpiInsideOp);
                    owner!.AddListRef(list,rule);
                }
                if (eq!=null)
                {
                    if (SizedBound(eq.Right) is not { } point) return false;
                    if (rule!=null) rule.AddListRef("Operands",Number(point.Value,point.Width,rule));
                    return true;
                }
                if (set==null || set.Ranges.ValueRanges.Count==0) return false;
                foreach (var part in set.Ranges.ValueRanges.Nodes)
                {
                    if (SizedBound(part) is { } point)
                    {
                        if (rule!=null) rule.AddListRef("Operands",Number(point.Value,point.Width,rule));
                    }
                    else if (part is ValueRangeExpressionSyntax range && range.Op.Kind==TokenKind.Colon &&
                        SizedBound(range.Left) is { } lo && SizedBound(range.Right) is { } hi &&
                        lo.Width==hi.Width && lo.Value<=hi.Value)
                    {
                        if (rule==null) continue;
                        var r=New(UhdmObjectType.Range,rule,range);
                        r.SetRef("Left_expr",Number(lo.Value,lo.Width,r));
                        r.SetRef("Right_expr",Number(hi.Value,hi.Width,r));
                        rule.AddListRef("Operands",r);
                    }
                    else return false;
                }
                return true;
            }
            foreach (var row in items) if (!Emit(row,null,"")) return null;
            var block=New(UhdmObjectType.Constraint,cls,body);
            block.SetBool("VpiIsConstraintEnabled",true);
            var attr=New(UhdmObjectType.Attribute,block,body);
            attr.SetString("VpiName","vfe.element_order.1");
            block.AddListRef("Attributes",attr);
            var parent=block;
            if (loop!=null)
            {
                parent=New(UhdmObjectType.ConstrForeach,block,loop);
                parent.SetRef("Variable",MakeRefObj(array!.Name,array,parent));
                binder=New(UhdmObjectType.IntVar,parent,loop);
                binder.SetString("VpiName",index);
                parent.AddListRef("VpiLoopVars",binder);
                block.AddListRef("Constraint_items",parent);
            }
            foreach (var row in items) Emit(row,parent,loop!=null?"Constraint_exprs":"Constraint_items");
            return block;
        }

        // An independent all-different group shares the select/list representation
        // with solve-before but does not imply an ordering or distribution.
        private UhdmNode? UniqueBlock(ConstraintBlockSyntax body, ScopeContext scope,
            UhdmNode parent,SourceManager sm)
        {
            if (body.Items.Count!=1 || body.Items[0] is not UniquenessConstraintSyntax unique ||
                !unique.Ranges.ValueRanges.Nodes.Any()) return null;
            var block=OrderedBlock(body,scope,parent,sm);
            if (block!=null)
                block.GetFieldList("Attributes").Single().SetString("VpiName","vfe.unique_elements.1");
            return block;
        }

        private UhdmNode? OrderedBlock(ConstraintBlockSyntax body, ScopeContext scope,
            UhdmNode parent,SourceManager sm,bool inline=false,bool ranked=false)
        {
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=parent;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=block;
            attr.SetString("VpiName",ranked ? "vfe.solve_chain.1" : inline ? "vfe.ordered_dist.2" : "vfe.ordered_dist.1");
            block.AddListRef("Attributes",attr);
            UhdmNode New(UhdmObjectType type,SyntaxNode src,UhdmNode owner)
            {
                var node=db.Create(type);
                node.Parent=owner;
                SetLoc(node,src,sm);
                return node;
            }
            UhdmNode? Value(ExpressionSyntax e,UhdmNode owner)
            {
                if (e is IdentifierNameSyntax id)
                {
                    if (!ranked) return MakeRefObj(id.Identifier.ValueText,null,owner);
                    var declNode=scope.LookupDecl(id.Identifier.ValueText);
                    return declNode?.Parent==parent && declNode.ObjectType==UhdmObjectType.BitVar &&
                        declNode.GetFieldInt("VpiRandType")==2
                        ? MakeRefObj(id.Identifier.ValueText,declNode,owner) : null;
                }
                if (ranked && SizedBound(e)!=null) return LowerExpr(e,scope,owner,sm);
                if (ranked && e is InsideExpressionSyntax inside && inside.Expr is IdentifierNameSyntax &&
                    inside.Ranges.ValueRanges.Count==1 &&
                    inside.Ranges.ValueRanges.FirstNode is ValueRangeExpressionSyntax span &&
                    span.Op.Kind==TokenKind.Colon)
                {
                    var opNode=New(UhdmObjectType.Operation,e,owner);
                    opNode.SetInt("VpiOpType",UhdmVpi.VpiInsideOp);
                    var bounds=New(UhdmObjectType.Range,span,opNode);
                    if (Value(inside.Expr,opNode) is not { } field ||
                        Value(span.Left,bounds) is not {ObjectType:UhdmObjectType.Constant} lo ||
                        Value(span.Right,bounds) is not {ObjectType:UhdmObjectType.Constant} hi) return null;
                    bounds.SetRef("Left_expr",lo);
                    bounds.SetRef("Right_expr",hi);
                    opNode.AddListRef("Operands",field);
                    opNode.AddListRef("Operands",bounds);
                    return opNode;
                }
                if (DecimalArgument(e)!=null) return LowerExpr(e,scope,owner,sm);
                if (inline && e is ScopedNameSyntax { Left.Kind:SyntaxKind.LocalScope,Right:IdentifierNameSyntax capture } &&
                    scope.LookupDecl(capture.Identifier.ValueText) is { } decl)
                    return MakeRefObj(decl.Name,decl,owner);
                if (!ranked && e is LiteralExpressionSyntax {Kind:SyntaxKind.UnbasedUnsizedLiteralExpression} bit &&
                    bit.Literal.RawText is "'0" or "'1")
                {
                    var c=MakeUIntConst(bit.Literal.RawText=="'0" ? 0 : 1,1);
                    c.Parent=owner;
                    return c;
                }
                if (e is not BinaryExpressionSyntax b || b.Attributes.Count!=0 ||
                    b.Kind is not (SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression or
                        SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanEqualExpression or
                        SyntaxKind.EqualityExpression or SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression))
                    return null;
                var op=New(UhdmObjectType.Operation,b,owner);
                op.SetInt("VpiOpType",BinaryVpiOp(b.Kind));
                if (Value(b.Left,op) is not { } left || Value(b.Right,op) is not { } right) return null;
                op.AddListRef("Operands",left);
                op.AddListRef("Operands",right);
                return op;
            }
            static ExpressionSyntax? Single(ConstraintItemSyntax? row)
            {
                if (row is ConstraintBlockSyntax set && set.Items.Count==1) row=set.Items[0];
                return row is ExpressionConstraintSyntax term && term.Soft.IsEmpty ? term.Expr : null;
            }
            // Keep the else arm as a subtree. Flattening an else-if ladder
            // into independent tests would activate the wrong default.
            UhdmNode? RankedClause(ConstraintItemSyntax row,UhdmNode owner,int depth)
            {
                if (depth>16) return null;
                if (row is ConstraintBlockSyntax set && set.Items.Count==1) row=set.Items[0];
                if (Single(row) is { } term) return Value(term,owner);
                if (row is not ConditionalConstraintSyntax branch) return null;
                var node=New(branch.ElseClause==null ? UhdmObjectType.ConstrIf : UhdmObjectType.ConstrIfElse,row,owner);
                if (Value(branch.Condition,node) is not { } test ||
                    RankedClause(branch.Constraints,node,depth+1) is not { } yes) return null;
                node.SetRef("Condition",test);
                node.AddListRef("Constraint_exprs",yes);
                if (branch.ElseClause!=null)
                {
                    if (RankedClause(branch.ElseClause.Constraints,node,depth+1) is not { } no) return null;
                    node.AddListRef("Else_constraint_exprs",no);
                }
                return node;
            }
            static bool Slot(ExpressionSyntax e,out string name,out ExpressionSyntax? ix)
            {
                name="";
                ix=null;
                if (e is IdentifierSelectNameSyntax s && s.Selectors.Count==1 && s.Selectors[0].Selector is BitSelectSyntax b)
                {
                    name=s.Identifier.ValueText;
                    ix=b.Expr;
                }
                else if (e is ElementSelectExpressionSyntax { Left:IdentifierNameSyntax id } sub &&
                         sub.Select.Selector is BitSelectSyntax bit)
                {
                    name=id.Identifier.ValueText;
                    ix=bit.Expr;
                }
                return ix!=null;
            }
            for (int k=0;k<body.Items.Count;k++)
            {
                var row=body.Items[k];
                UhdmNode factor;
                if (inline)
                {
                    if (Single(row) is not BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression} eq ||
                        Value(eq,block) is not { } pin) return null;
                    factor=pin;
                }
                else if (row is SolveBeforeConstraintSyntax order)
                {
                    factor=New(UhdmObjectType.ConstraintOrdering,row,block);
                    if (order.BeforeExpr.Count!=1 || order.AfterExpr.Count!=1 ||
                        order.BeforeExpr.FirstNode is not IdentifierNameSyntax before ||
                        order.AfterExpr.FirstNode is not IdentifierNameSyntax after) return null;
                    if (Value(before,factor) is not { } a || Value(after,factor) is not { } b ||
                        (ranked && before.Identifier.ValueText==after.Identifier.ValueText)) return null;
                    factor.AddListRef("Solve_befores",a);
                    factor.AddListRef("Solve_afters",b);
                }
                else if (ranked)
                {
                    if (RankedClause(row,block,0) is not { } clause) return null;
                    factor=clause;
                }
                else if (row is ExpressionConstraintSyntax soft && !soft.Soft.IsEmpty)
                {
                    // Exact adjacent cancellation only. Keep a disable node
                    // as evidence and reject uncancelled or complex softness.
                    if (soft.Expr is not IdentifierNameSyntax id || ++k>=body.Items.Count ||
                        body.Items[k] is not DisableConstraintSyntax {Name:IdentifierNameSyntax disabled} ||
                        id.Identifier.ValueText!=disabled.Identifier.ValueText) return null;
                    factor=New(UhdmObjectType.SoftDisable,body.Items[k],block);
                    factor.SetRef("Expr",MakeRefObj(id.Identifier.ValueText,null,factor));
                }
                else if (Single(row) is ExpressionOrDistSyntax {Expr:IdentifierNameSyntax root} dist)
                {
                    factor=New(UhdmObjectType.Distribution,row,block);
                    factor.SetRef("Expr",MakeRefObj(root.Identifier.ValueText,null,factor));
                    foreach (var entry in dist.Distribution.Items.Nodes)
                    {
                        if (entry is not DistItemSyntax item) return null;
                        var part=New(UhdmObjectType.DistItem,item,factor);
                        var r=item.Range as ValueRangeExpressionSyntax;
                        if (DecimalArgument(r?.Left ?? item.Range) is not int lo ||
                            DecimalArgument(r?.Right ?? item.Range) is not int hi || hi<lo ||
                            (r!=null && r.Op.RawText!=":")) return null;
                        part.SetRef("Value_range",MakeRange(lo,hi,part));
                        var spelling=item.Weight==null ? ":=" : item.Weight.Op.RawText+item.Weight.ExtraOp.RawText;
                        if (spelling is not (":=" or ":/")) return null;
                        part.SetInt("VpiDistType",spelling==":/" ? 2 : 1);
                        int? weight=item.Weight==null ? 1 : DecimalArgument(item.Weight.Expr);
                        if (weight==null) return null;
                        var w=MakeUIntConst(weight.Value,32,true);
                        w.Parent=part;
                        part.SetRef("Weight",w);
                        factor.AddListRef("Dist_items",part);
                    }
                }
                else if (row is ConditionalConstraintSyntax branch)
                {
                    factor=New(branch.ElseClause==null ? UhdmObjectType.ConstrIf : UhdmObjectType.ConstrIfElse,row,block);
                    if (Value(branch.Condition,factor) is not { } test || Single(branch.Constraints) is not { } yes ||
                        Value(yes,factor) is not { } a) return null;
                    factor.SetRef("Condition",test);
                    factor.AddListRef("Constraint_exprs",a);
                    if (branch.ElseClause!=null)
                    {
                        if (Single(branch.ElseClause.Constraints) is not { } no || Value(no,factor) is not { } b) return null;
                        factor.AddListRef("Else_constraint_exprs",b);
                    }
                }
                else if (row is LoopConstraintSyntax loop)
                {
                    if (loop.LoopList.ArrayName is not IdentifierNameSyntax arr ||
                        loop.LoopList.LoopVariables.Count!=1 || loop.LoopList.LoopVariables.FirstNode is not IdentifierNameSyntax index ||
                        Single(loop.Constraints) is not InsideExpressionSyntax set ||
                        !Slot(set.Expr,out var name,out var sub) || name!=arr.Identifier.ValueText ||
                        sub is not IdentifierNameSyntax use || use.Identifier.ValueText!=index.Identifier.ValueText) return null;
                    factor=New(UhdmObjectType.ConstrForeach,row,block);
                    factor.SetRef("Variable",MakeRefObj(name,null,factor));
                    var ix=New(UhdmObjectType.IntVar,index,factor);
                    ix.SetString("VpiName",index.Identifier.ValueText);
                    ix.SetInt("VpiSize",32);
                    factor.AddListRef("VpiLoopVars",ix);
                    var inside=New(UhdmObjectType.Operation,set,factor);
                    inside.SetInt("VpiOpType",UhdmVpi.VpiInsideOp);
                    var element=New(UhdmObjectType.BitSelect,set.Expr,inside);
                    element.SetString("VpiName",name);
                    element.SetRef("VpiIndex",MakeRefObj(ix.Name,ix,element));
                    inside.AddListRef("Operands",element);
                    foreach (var elem in set.Ranges.ValueRanges.Nodes)
                    {
                        if (DecimalArgument(elem)==null) return null;
                        inside.AddListRef("Operands",LowerExpr(elem,scope,inside,sm));
                    }
                    factor.AddListRef("Constraint_exprs",inside);
                }
                else if (row is UniquenessConstraintSyntax unique)
                {
                    // In this version a top-level list represents an all-different group.
                    factor=New(UhdmObjectType.Operation,row,block);
                    factor.SetInt("VpiOpType",UhdmVpi.VpiListOp);
                    foreach (var elem in unique.Ranges.ValueRanges.Nodes)
                    {
                        if (!Slot(elem,out var name,out var ix) || DecimalArgument(ix)==null) return null;
                        var sub=New(UhdmObjectType.BitSelect,elem,factor);
                        sub.SetString("VpiName",name);
                        sub.SetRef("VpiIndex",LowerExpr(ix,scope,sub,sm));
                        factor.AddListRef("Operands",sub);
                    }
                }
                else if (Single(row) is { } expression && Value(expression,block) is { } predicate) factor=predicate;
                else return null;
                block.AddListRef("Constraint_items",factor);
            }
            return block;
        }
    }
}
