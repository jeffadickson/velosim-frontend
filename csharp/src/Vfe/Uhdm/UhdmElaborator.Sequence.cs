using System.Globalization;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Selector identity survives serialization through the versioned
        // array operations. Never substitute the current value of a rand index.
        private sealed record SequenceOperand(string Field,string Kind="",int? Index=null,string? Symbol=null,
            IteratorTerm? Projection=null,int? Mask=null);
        private sealed record SequenceClause(SyntaxNode Source,long Code,SequenceOperand Left,
            SequenceOperand? Right=null,int? Number=null,List<(int Lo,int Hi)>? Values=null,(uint Value,int Width)? Typed=null);

        private static string? SequenceMethod(ExpressionSyntax expr,out string field)
        {
            field="";
            bool call=expr is InvocationExpressionSyntax;
            if (expr is InvocationExpressionSyntax inv)
            {
                if (inv.Attributes.Count!=0 || inv.Arguments?.Parameters.Count!=0) return null;
                expr=inv.Left;
            }
            string method;
            if (expr is MemberAccessExpressionSyntax {Left:IdentifierNameSyntax root} member)
            {
                field=root.Identifier.ValueText;
                method=member.Name.ValueText;
            }
            else if (expr is ScopedNameSyntax {Left:IdentifierNameSyntax name,Right:IdentifierNameSyntax sub} path &&
                path.Separator.Kind==TokenKind.Dot)
            {
                field=name.Identifier.ValueText;
                method=sub.Identifier.ValueText;
            }
            else return null;
            return method=="size" || call && method is "sum" or "product" or "and" or "or" or "xor" ? method : null;
        }

        private static SequenceOperand? SequenceTarget(ExpressionSyntax e,string? array=null,string? iterator=null)
        {
            if (array==null)
            {
                if (e is IdentifierNameSyntax id) return new(id.Identifier.ValueText);
                if (SequenceMethod(e,out var field) is { } method) return new(field,method);
            }
            ExpressionSyntax index;
            string name;
            if (e is IdentifierSelectNameSyntax sel && sel.Selectors.Count==1 &&
                sel.Selectors[0].Selector is BitSelectSyntax bit)
            {
                name=sel.Identifier.ValueText;
                index=bit.Expr;
            }
            else if (e is ElementSelectExpressionSyntax { Left:IdentifierNameSyntax item } elem &&
                elem.Select.Selector is BitSelectSyntax sub)
            {
                name=item.Identifier.ValueText;
                index=sub.Expr;
            }
            else return null;
            if (array!=null)
                return name==array && index is IdentifierNameSyntax ix && ix.Identifier.ValueText==iterator ?
                    new(name,"each") : null;
            if (DecimalArgument(index) is int n) return new(name,"at",n);
            if (index is IdentifierNameSyntax key) return new(name,"select",Symbol:key.Identifier.ValueText);
            if (index is BinaryExpressionSyntax {Kind:SyntaxKind.SubtractExpression} last && last.Attributes.Count==0 &&
                SequenceMethod(last.Left,out var source)=="size" && source==name && DecimalArgument(last.Right)==1)
                return new(name,"last");
            return null;
        }

        // Restrict sized member sets to an exact element width. The consumer
        // checks that width and interprets the signed element bit patterns.
        private static SequenceClause? SequenceInside(InsideExpressionSyntax set,string? array,string? iterator)
        {
            if (SequenceTarget(set.Expr,array,iterator) is not { } target ||
                target.Kind is not ("" or "size" or "each")) return null;
            // This domain is per index, not one broadcast upper bound.
            if (target.Kind=="each" && set.Ranges.ValueRanges.Count==1 &&
                set.Ranges.ValueRanges.FirstNode is ValueRangeExpressionSyntax {Right:BinaryExpressionSyntax
                    {Kind:SyntaxKind.MultiplyExpression,Left:IdentifierNameSyntax id} scale} scaled &&
                scaled.Op.Kind==TokenKind.Colon && scale.Attributes.Count==0 && id.Identifier.ValueText==iterator &&
                DecimalArgument(scaled.Left)==0 && DecimalArgument(scale.Right) is int factor)
                return new(set,UhdmVpi.VpiInsideOp,target with {Kind="each_scaled"},Values:[(0,factor)]);
            int? width=null;
            int? Bound(ExpressionSyntax e)
            {
                if (DecimalArgument(e) is int literal)
                {
                    width??=0;
                    return width==0 ? literal : null;
                }
                if (target.Kind!="each" || SizedBound(e) is not {Width:<=31} bound) return null;
                var (value,bits)=bound;
                width??=bits;
                return width==bits ? (int)value : null;
            }
            List<(int,int)> values=[];
            foreach (var part in set.Ranges.ValueRanges.Nodes)
            {
                var range=part as ValueRangeExpressionSyntax;
                if (range!=null && range.Op.Kind!=TokenKind.Colon ||
                    Bound(range?.Left ?? part) is not int lo || Bound(range?.Right ?? part) is not int hi || hi<lo)
                    return null;
                values.Add((lo,hi));
            }
            if (values.Count==0) return null;
            if (width>0) target=target with {Index=width};
            return new(set,UhdmVpi.VpiInsideOp,target,Values:values);
        }

        private static SequenceClause? SequenceRelation(BinaryExpressionSyntax b,string? array,string? iterator,
            bool scalarLiteral=false)
        {
            if (b.Attributes.Count!=0 || b.Kind is not (SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or
                SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanExpression or
                SyntaxKind.GreaterThanEqualExpression)) return null;
            var left=SequenceTarget(b.Left,array,iterator);
            if (left==null) return null;
            var code=BinaryVpiOp(b.Kind);
            if (code==UhdmVpi.VpiEqOp && b.Right is BinaryExpressionSyntax arithmetic &&
                arithmetic.Attributes.Count==0 && arithmetic.Left is IdentifierNameSyntax factor &&
                DecimalArgument(arithmetic.Right) is int scale)
            {
                if (left.Kind=="size" && arithmetic.Kind==SyntaxKind.DivideExpression && scale>0)
                    return new(b,code,new(left.Field,"size_div",scale),new(factor.Identifier.ValueText));
                if (left.Kind=="each" && arithmetic.Kind==SyntaxKind.MultiplyExpression &&
                    factor.Identifier.ValueText==iterator)
                    return new(b,code,new(left.Field,"index_product"),Number:scale);
            }
            if (DecimalArgument(b.Right) is int literal)
                return left.Kind=="select" || left.Kind=="" && !scalarLiteral ? null : new(b,code,left,Number:literal);
            if (array!=null || b.Kind is not (SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression)) return null;
            var rhs=b.Right;
            int? step=null;
            if (rhs is BinaryExpressionSyntax {Kind:SyntaxKind.AddExpression} plus &&
                plus.Attributes.Count==0 && DecimalArgument(plus.Right) is int delta)
            {
                if (code!=UhdmVpi.VpiEqOp || left.Kind is not ("at" or "select")) return null;
                rhs=plus.Left;
                step=delta;
            }
            if (SequenceTarget(rhs) is not { } right) return null;
            if (left.Kind=="" && right.Kind!="") (left,right)=(right,left);
            if (left.Kind=="" || right.Kind!="" && right.Field!=left.Field) return null;
            if (left.Kind=="select" && step!=null && left.Symbol!=right.Field) return null;
            return new(b,code,left,right,step);
        }

        // Whole-sequence scope draws keep the original array declaration
        // on each selector. Only conjunctions over the loop's own element
        // can be split without introducing cross-element dependencies.
        private UhdmNode? ScopeEach(InvocationExpressionSyntax inv,ConstraintBlockSyntax body,
            ScopeContext scope,UhdmNode owner,SourceManager sm,bool task)
        {
            if (inv.Attributes.Count!=0 || inv.Arguments?.Parameters.Count!=1 ||
                inv.Arguments.Parameters.FirstNode is not OrderedArgumentSyntax arg ||
                UnwrapPropExpr(arg.Expr) is not IdentifierNameSyntax target ||
                scope.LookupDecl(target.Identifier.ValueText) is not { ObjectType:UhdmObjectType.ArrayVar } decl ||
                decl.GetFieldInt("VpiArrayType") is not (UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray) ||
                decl.GetFieldBool("VpiConstantVariable") || body.Items.Count==0) return null;
            string name=target.Identifier.ValueText;
            List<SequenceClause> terms=[];
            bool Add(ExpressionSyntax e,string index)
            {
                if (e is BinaryExpressionSyntax { Kind:SyntaxKind.LogicalAndExpression } andExpr && andExpr.Attributes.Count==0)
                    return Add(andExpr.Left,index) && Add(andExpr.Right,index);
                if (e is InsideExpressionSyntax set && SequenceInside(set,name,index) is
                    { Left.Kind:"each",Left.Index:null } member)
                {
                    terms.Add(member);
                    return true;
                }
                if (e is not BinaryExpressionSyntax b || b.Attributes.Count!=0 ||
                    b.Kind is not (SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or
                        SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression or
                        SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression) ||
                    SequenceTarget(b.Left,name,index) is not {Kind:"each"} left) return false;
                if (SizedBound(b.Right) is { } bound)
                    terms.Add(new(b,BinaryVpiOp(b.Kind),left,Typed:bound));
                else if (DecimalArgument(b.Right) is int value)
                    terms.Add(new(b,BinaryVpiOp(b.Kind),left,Number:value));
                else return false;
                return true;
            }
            foreach (var row in body.Items.Items)
            {
                if (row is not LoopConstraintSyntax loop || loop.LoopList.ArrayName is not IdentifierNameSyntax arr ||
                    arr.Identifier.ValueText!=name || loop.LoopList.LoopVariables.Count!=1 ||
                    loop.LoopList.LoopVariables.FirstNode is not IdentifierNameSyntax ix ||
                    ix.Identifier.ValueText==name) return null;
                var item=loop.Constraints;
                if (item is ConstraintBlockSyntax arm && arm.Items.Count==1) item=arm.Items[0];
                if (item is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty ||
                    !Add(term.Expr,ix.Identifier.ValueText)) return null;
            }
            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            SetLoc(call,inv,sm);
            call.SetString("VpiName","vfe.std.randomize.1");
            call.SetRef("Prefix",MakeRefObj(name,decl,call));
            call.SetRef("With",EmitSequence(body,call,sm,terms,decl));
            return call;
        }

        private UhdmNode? SequenceBlock(ConstraintBlockSyntax body,UhdmNode owner,SourceManager sm)
        {
            List<SequenceClause> clauses=[];
            foreach (var row in body.Items.Items)
            {
                var current=row;
                string? array=null,iterator=null;
                if (current is SolveBeforeConstraintSyntax order && order.BeforeExpr.Count==1 && order.AfterExpr.Count==1 &&
                    order.BeforeExpr.FirstNode is IdentifierNameSyntax first && order.AfterExpr.FirstNode is IdentifierNameSyntax last)
                {
                    clauses.Add(new(order,0,new(first.Identifier.ValueText,"before"),new(last.Identifier.ValueText)));
                    continue;
                }
                if (current is LoopConstraintSyntax loop)
                {
                    if (loop.LoopList.ArrayName is not IdentifierNameSyntax arr || loop.LoopList.LoopVariables.Count!=1 ||
                        loop.LoopList.LoopVariables.FirstNode is not IdentifierNameSyntax ix) return null;
                    array=arr.Identifier.ValueText;
                    iterator=ix.Identifier.ValueText;
                    if (array==iterator) return null;
                    current=loop.Constraints;
                    if (current is ConstraintBlockSyntax arm && arm.Items.Count==1) current=arm.Items[0];
                }
                // A conditional foreach applies only to existing elements.
                // It never creates an implicit minimum size like a direct pin.
                if (array!=null && current is ConditionalConstraintSyntax {ElseClause:null} conditional &&
                    conditional.Condition is BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression} guard &&
                    guard.Attributes.Count==0 && guard.Left is IdentifierNameSyntax tested &&
                    tested.Identifier.ValueText==iterator && DecimalArgument(guard.Right) is int slot &&
                    conditional.Constraints is ExpressionConstraintSyntax armExpr && armExpr.Soft.IsEmpty &&
                    armExpr.Expr is BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression} eq &&
                    eq.Attributes.Count==0 && SequenceTarget(eq.Left,array,iterator) is {Kind:"each"} &&
                    eq.Right is LiteralExpressionSyntax {Kind:SyntaxKind.UnbasedUnsizedLiteralExpression} literal &&
                    literal.Literal.RawText=="'0")
                {
                    clauses.Add(new(eq,UhdmVpi.VpiEqOp,new(array,"when_index",slot),Number:0));
                    continue;
                }
                if (current is ImplicationConstraintSyntax rule && array!=null && iterator!=null &&
                    UniqueExcept(rule,array,iterator) is { } unique)
                {
                    clauses.Add(unique);
                    continue;
                }
                if (current is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty) return null;
                var clause=term.Expr switch
                {
                    InsideExpressionSyntax inside=>SequenceInside(inside,array,iterator),
                    BinaryExpressionSyntax b=>(array==null ? SpecializedFold(b) ?? FoldRelation(b) : null) ?? SequenceRelation(b,array,iterator),
                    _=>null
                };
                if (clause==null) return null;
                clauses.Add(clause);
            }
            // Multi-value scalar membership uses the same union of
            // closed intervals as an element projection. Leave other
            // scalar relations to the declaration-aware binding path.
            if (!clauses.Any(c=>c.Left.Kind!="") &&
                (clauses.Count==0 || clauses.Any(c=>c.Values==null))) return null;
            return EmitSequence(body,owner,sm,clauses,null);
        }

        private UhdmNode EmitSequence(ConstraintBlockSyntax body,UhdmNode owner,SourceManager sm,
            List<SequenceClause> clauses,UhdmNode? declaration)
        {
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=owner;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.hard_intervals.3");
            block.AddListRef("Attributes",tag);

            UhdmNode Number(int number,UhdmNode parent)
            {
                var c=MakeUIntConst(number,32,true);
                c.Parent=parent;
                return c;
            }
            UhdmNode Operand(SequenceOperand target,UhdmNode parent)
            {
                if (target.Kind=="") return MakeRefObj(target.Field,
                    declaration?.Name==target.Field ? declaration : null,parent);
                var selector=db.Create(UhdmObjectType.SysFuncCall);
                selector.Parent=parent;
                selector.SetString("VpiName","vfe.array."+target.Kind);
                selector.AddListRef("Tf_call_args",MakeRefObj(target.Field,declaration,selector));
                if (target.Projection!=null) selector.AddListRef("Tf_call_args",EmitIterator(target.Projection,selector));
                if (target.Index is int index) selector.AddListRef("Tf_call_args",Number(index,selector));
                if (target.Mask is int mask) selector.AddListRef("Tf_call_args",Number(mask,selector));
                if (target.Symbol!=null) selector.AddListRef("Tf_call_args",MakeRefObj(target.Symbol,null,selector));
                return selector;
            }
            foreach (var clause in clauses)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,clause.Source,sm);
                op.SetInt("VpiOpType",clause.Code);
                op.AddListRef("Operands",Operand(clause.Left,op));
                if (clause.Values!=null)
                {
                    foreach (var (lo,hi) in clause.Values)
                    {
                        var range=db.Create(UhdmObjectType.Range);
                        range.Parent=op;
                        range.SetRef("Left_expr",Number(lo,range));
                        range.SetRef("Right_expr",Number(hi,range));
                        op.AddListRef("Operands",range);
                    }
                }
                else if (clause.Typed is { } bound)
                {
                    var number=MakeUIntConst(bound.Value,bound.Width,false);
                    number.Parent=op;
                    op.AddListRef("Operands",number);
                }
                else if (clause.Right==null && clause.Number is <0 && clause.Left.Projection!=null)
                    op.AddListRef("Operands",EmitIterator(new(UhdmVpi.VpiSubOp,
                        Children:[new(Number:0),new(Number:-clause.Number.Value)]),op));
                else if (clause.Right==null) op.AddListRef("Operands",Number(clause.Number!.Value,op));
                else if (clause.Number is int step)
                {
                    var sum=db.Create(UhdmObjectType.Operation);
                    sum.Parent=op;
                    sum.SetInt("VpiOpType",UhdmVpi.VpiAddOp);
                    sum.AddListRef("Operands",Operand(clause.Right,sum));
                    sum.AddListRef("Operands",Number(step,sum));
                    op.AddListRef("Operands",sum);
                }
                else op.AddListRef("Operands",Operand(clause.Right,op));
                block.AddListRef("Constraint_items",op);
            }
            return block;
        }
    }
}
