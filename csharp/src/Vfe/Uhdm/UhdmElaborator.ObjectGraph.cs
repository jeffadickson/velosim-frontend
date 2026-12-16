using System.Globalization;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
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
