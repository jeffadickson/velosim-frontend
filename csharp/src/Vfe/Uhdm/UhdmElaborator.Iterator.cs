using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Iterator references are local to the projection. Do not resolve
        // them to a caller's signal named item, or evaluate item.index as
        // an ordinary member path. The reader checks widths and signedness.
        private sealed record IteratorTerm(long Code=0,string? Name=null,int? Number=null,
            IteratorTerm[]? Children=null);

        private static IteratorTerm? IteratorExpression(ExpressionSyntax expr,int depth=0)
        {
            if (depth>40) return null;
            IteratorTerm? Child(ExpressionSyntax nested)=>IteratorExpression(nested,depth+1);
            if (expr is ParenthesizedExpressionSyntax p) return Child(p.Expression);
            if (DecimalArgument(expr) is int n) return new(Number:n);
            if (expr is IdentifierNameSyntax id && id.Identifier.ValueText=="item") return new(Name:"item");
            if (expr is ScopedNameSyntax {Left:IdentifierNameSyntax root,Right:IdentifierNameSyntax part} path &&
                path.Separator.Kind==TokenKind.Dot && root.Identifier.ValueText=="item" && part.Identifier.ValueText=="index" ||
                expr is MemberAccessExpressionSyntax {Left:IdentifierNameSyntax obj} member &&
                obj.Identifier.ValueText=="item" && member.Name.ValueText=="index")
                return new(Name:"item.index");
            if (expr is CastExpressionSyntax {Left:IntegerTypeSyntax {Kind:SyntaxKind.IntType} type} cast &&
                type.Dimensions.Count==0 && type.Signing.Kind!=TokenKind.UnsignedKeyword &&
                Child(cast.Right.Expression) is {Name:"item"} value)
                return new(UhdmVpi.VpiCastOp,Children:[value]);
            if (expr is PrefixUnaryExpressionSyntax {Kind:SyntaxKind.UnaryMinusExpression} neg &&
                Child(neg.Operand) is { } word)
                return new(UhdmVpi.VpiSubOp,Children:[new(Number:0),word]);
            if (expr is BinaryExpressionSyntax b && b.Attributes.Count==0 &&
                b.Kind is SyntaxKind.AddExpression or SyntaxKind.SubtractExpression or SyntaxKind.MultiplyExpression or
                    SyntaxKind.ModExpression or SyntaxKind.BinaryAndExpression or SyntaxKind.BinaryOrExpression or
                    SyntaxKind.BinaryXorExpression or SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression or
                    SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or SyntaxKind.LessThanExpression or
                    SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression &&
                Child(b.Left) is { } left && Child(b.Right) is { } right)
                return new(BinaryVpiOp(b.Kind),Children:[left,right]);
            if (expr is ConditionalExpressionSyntax ternary && ternary.Attributes.Count==0 &&
                ternary.Predicate.Conditions.Count==1 && ternary.Predicate.Conditions.FirstNode is {MatchesClause:null} cond &&
                Child(cond.Expr) is { } test && Child(ternary.Left) is { } yes && Child(ternary.Right) is { } no)
                return new(UhdmVpi.VpiConditionOp,Children:[test,yes,no]);
            return null;
        }

        private static ExpressionSyntax UnwrapIterator(ExpressionSyntax e)
        {
            while (e is ParenthesizedExpressionSyntax p) e=p.Expression;
            return e;
        }

        private static bool Item(ExpressionSyntax e)=>e is IdentifierNameSyntax id && id.Identifier.ValueText=="item";

        private static ExpressionSyntax? IntArgument(ExpressionSyntax e)=>
            e is CastExpressionSyntax {Left:IntegerTypeSyntax {Kind:SyntaxKind.IntType} type} cast &&
            type.Dimensions.Count==0 && type.Signing.Kind!=TokenKind.UnsignedKeyword ? cast.Right.Expression : null;

        private static (int Width,int Value)? MaskLiteral(ExpressionSyntax e)
        {
            if (e is not IntegerVectorExpressionSyntax v ||
                !int.TryParse(v.Size.RawText,out int width) || width is <1 or >31 ||
                !v.Base.RawText.Equals("'h",StringComparison.OrdinalIgnoreCase) ||
                !uint.TryParse(v.Value.RawText,System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture,out uint value) || value>=(1U<<width)) return null;
            return (width,(int)value);
        }

        private static (int Width,int Value)? IteratorMask(ExpressionSyntax e)=>
            UnwrapIterator(e) is BinaryExpressionSyntax {Kind:SyntaxKind.BinaryAndExpression} mask &&
            mask.Attributes.Count==0 && Item(mask.Left) ? MaskLiteral(mask.Right) : null;

        // Count and mask projections retain the mask width. The reader
        // checks it against the stored element before selecting a solver.
        private static SequenceClause? SpecializedFold(BinaryExpressionSyntax b)
        {
            if (b.Attributes.Count!=0 || UnwrapIterator(b.Left) is not ArrayOrRandomizeMethodExpressionSyntax
                    {Constraints:null,Args:{ } args} fold || args.Expressions.Count!=1 ||
                args.Expressions.FirstNode is not { } body) return null;
            string? method=SequenceMethod(fold.Method,out var field);
            long code=BinaryVpiOp(b.Kind);
            if (b.Kind==SyntaxKind.EqualityExpression && method is "and" or "or" &&
                IteratorMask(body) is { } mask && MaskLiteral(b.Right) is { } goal && mask.Width==goal.Width)
                return new(b,code,new(field,"mask."+method,mask.Width,Mask:mask.Value),Number:goal.Value);
            if (b.Kind is not (SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or
                SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression or
                SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression) ||
                DecimalArgument(b.Right) is not int bound) return null;
            if (method=="sum" && IntArgument(body) is BinaryExpressionSyntax cmp && cmp.Attributes.Count==0)
            {
                if (cmp.Kind==SyntaxKind.EqualityExpression && Item(cmp.Left) && cmp.Right is IdentifierNameSyntax id &&
                    id.Identifier.ValueText!="item" && b.Kind==SyntaxKind.EqualityExpression)
                    return new(b,code,new(field,"count",Symbol:id.Identifier.ValueText),Number:bound);
                if (cmp.Kind==SyntaxKind.InequalityExpression && DecimalArgument(cmp.Right)==0)
                {
                    if (Item(cmp.Left)) return new(b,code,new(field,"nonzero"),Number:bound);
                    if (IteratorMask(cmp.Left) is { } bits)
                        return new(b,code,new(field,"nonzero",bits.Width,Mask:bits.Value),Number:bound);
                }
            }
            if (method=="product" && body is ConditionalExpressionSyntax ternary &&
                ternary.Attributes.Count==0 && ternary.Predicate.Conditions.Count==1 &&
                ternary.Predicate.Conditions.FirstNode is {MatchesClause:null,
                    Expr:BinaryExpressionSyntax {Kind:SyntaxKind.InequalityExpression} condition} &&
                condition.Attributes.Count==0 && Item(condition.Left) && DecimalArgument(condition.Right)==0 &&
                IntArgument(ternary.Left) is { } item && Item(item) && DecimalArgument(ternary.Right)==1)
                return new(b,code,new(field,"nonzero_product"),Number:bound);
            return null;
        }

        // A uniqueness exception is valid only when the antecedent and
        // projected count use the very same indexed element.
        private static SequenceClause? UniqueExcept(ImplicationConstraintSyntax rule,string array,string iterator)
        {
            if (rule.Left is not BinaryExpressionSyntax {Kind:SyntaxKind.InequalityExpression,Right:IdentifierNameSyntax id} test ||
                test.Attributes.Count!=0 || id.Identifier.ValueText==iterator || iterator=="item" || array=="item" ||
                SequenceTarget(test.Left,array,iterator) is not {Kind:"each"} ||
                rule.Constraints is not ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax
                    {Kind:SyntaxKind.EqualityExpression,Left:ArrayOrRandomizeMethodExpressionSyntax
                        {Constraints:null,Args:{ } args} fold} b} row || !row.Soft.IsEmpty || b.Attributes.Count!=0 ||
                DecimalArgument(b.Right)!=1 || SequenceMethod(fold.Method,out var name)!="sum" || name!=array ||
                args.Expressions.Count!=1 || args.Expressions.FirstNode is not { } body ||
                IntArgument(body) is not BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression} cmp ||
                cmp.Attributes.Count!=0 || !Item(cmp.Left) ||
                SequenceTarget(cmp.Right,array,iterator) is not {Kind:"each"}) return null;
            return new(test,UhdmVpi.VpiEqOp,new(array,"unique_except",Symbol:id.Identifier.ValueText),Number:1);
        }

        private static SequenceOperand? ProjectedFold(ExpressionSyntax expr)
        {
            while (expr is ParenthesizedExpressionSyntax p) expr=p.Expression;
            if (expr is not ArrayOrRandomizeMethodExpressionSyntax {Constraints:null,Args:{ } args} fold ||
                args.Expressions.Count!=1 || args.Expressions.FirstNode is not { } body ||
                SequenceMethod(fold.Method,out var field) is not ("sum" or "product" or "xor" or "or" or "and") ||
                IteratorExpression(body) is not { } word) return null;
            return new(field,"index."+SequenceMethod(fold.Method,out _),Projection:word);
        }

        private static SequenceClause? FoldRelation(BinaryExpressionSyntax relation)
        {
            if (relation.Attributes.Count!=0 || relation.Kind is not (SyntaxKind.EqualityExpression or
                SyntaxKind.InequalityExpression or SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression or
                SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression) ||
                ProjectedFold(relation.Left) is not { } fold) return null;
            var op=BinaryVpiOp(relation.Kind);
            if (DecimalArgument(relation.Right) is int bound) return new(relation,op,fold,Number:bound);
            if (relation.Right is PrefixUnaryExpressionSyntax {Kind:SyntaxKind.UnaryMinusExpression} neg &&
                DecimalArgument(neg.Operand) is int magnitude) return new(relation,op,fold,Number:-magnitude);
            if (ProjectedFold(relation.Right) is { } other && other.Field==fold.Field) return new(relation,op,fold,other);
            return null;
        }

        private UhdmNode EmitIterator(IteratorTerm term,UhdmNode parent)
        {
            if (term.Name!=null) return MakeRefObj(term.Name,null,parent);
            if (term.Number is int number)
            {
                var constant=MakeUIntConst(number,32,true);
                constant.Parent=parent;
                return constant;
            }
            var op=db.Create(UhdmObjectType.Operation);
            op.Parent=parent;
            op.SetInt("VpiOpType",term.Code);
            foreach (var child in term.Children!) op.AddListRef("Operands",EmitIterator(child,op));
            return op;
        }
    }
}
