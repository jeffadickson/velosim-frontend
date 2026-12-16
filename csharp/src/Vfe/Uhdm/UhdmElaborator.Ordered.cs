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
            UhdmNode parent,SourceManager sm,bool inline=false)
        {
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=parent;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=block;
            attr.SetString("VpiName",inline ? "vfe.ordered_dist.2" : "vfe.ordered_dist.1");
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
                if (e is IdentifierNameSyntax id) return MakeRefObj(id.Identifier.ValueText,null,owner);
                if (DecimalArgument(e)!=null) return LowerExpr(e,scope,owner,sm);
                if (inline && e is ScopedNameSyntax { Left.Kind:SyntaxKind.LocalScope,Right:IdentifierNameSyntax capture } &&
                    scope.LookupDecl(capture.Identifier.ValueText) is { } decl)
                    return MakeRefObj(decl.Name,decl,owner);
                if (e is LiteralExpressionSyntax {Kind:SyntaxKind.UnbasedUnsizedLiteralExpression} bit &&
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
                    factor.AddListRef("Solve_befores",MakeRefObj(before.Identifier.ValueText,null,factor));
                    factor.AddListRef("Solve_afters",MakeRefObj(after.Identifier.ValueText,null,factor));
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
