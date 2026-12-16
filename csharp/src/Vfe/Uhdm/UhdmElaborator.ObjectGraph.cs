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

        // Validate a complete conjunction before allocating its graph. Bare
        // paths are relative to the randomized object, never the caller.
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
