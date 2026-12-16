using System.Globalization;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // The consumer resolves receiver-relative names after inheritance.
        // Keep them distinct from constants, even for fields with initializers.
        private readonly record struct DistValue(int Number,string? Field=null);
        private sealed record DistBin(DistItemSyntax Syntax,DistValue Lo,DistValue Hi,DistValue Mass,bool Shared);

        private static DistValue? DistOperand(ExpressionSyntax expr,bool endpoint)
        {
            if (expr is IdentifierNameSyntax id) return new(0,id.Identifier.ValueText);
            if (DecimalArgument(expr) is int value) return new(value);
            if (endpoint && expr is PrefixUnaryExpressionSyntax {Kind:SyntaxKind.UnaryMinusExpression} minus &&
                minus.Attributes.Count==0 && DecimalArgument(minus.Operand) is int magnitude) return new(-magnitude);
            // Packed transport expects signed 32-bit constants. Reject unknown,
            // overflowing or truncated spellings rather than changing a bin.
            if (expr is IntegerVectorExpressionSyntax v && v.Base.RawText.Equals("'d",StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(v.Size.RawText,NumberStyles.None,CultureInfo.InvariantCulture,out var size) &&
                size is >=1 and <=32 &&
                int.TryParse(v.Value.RawText,NumberStyles.None,CultureInfo.InvariantCulture,out var number) &&
                number<(1L<<size)) return new(number);
            return null;
        }

        private static List<DistBin>? DistributionBins(ExpressionOrDistSyntax dist,string? iterator)
        {
            List<DistBin> bins=[];
            foreach (var entry in dist.Distribution.Items.Nodes)
            {
                if (entry is not DistItemSyntax item) return null;
                var range=item.Range as ValueRangeExpressionSyntax;
                var op=item.Weight==null ? ":=" : item.Weight.Op.RawText+item.Weight.ExtraOp.RawText;
                if (op is not (":=" or ":/") || range!=null && range.Op.Kind!=TokenKind.Colon ||
                    DistOperand(range?.Left ?? item.Range,true) is not { } lo ||
                    DistOperand(range?.Right ?? item.Range,true) is not { } hi ||
                    (item.Weight==null ? new DistValue(1) : DistOperand(item.Weight.Expr,false)) is not { } mass ||
                    iterator!=null && (lo.Field==iterator || hi.Field==iterator || mass.Field==iterator)) return null;
                if (lo.Field==null && hi.Field==null && (hi.Number<lo.Number ||
                    bins.Any(b=>b.Lo.Field==null && b.Hi.Field==null && lo.Number<=b.Hi.Number && hi.Number>=b.Lo.Number)))
                    return null;
                bins.Add(new(item,lo,hi,mass,op==":/"));
            }
            return bins.Count==0 ? null : bins;
        }

        // vfe.dist.2 carries scalar or fixed-array bins, .3 carries alternative
        // weights for identical singleton support, .4 gates a foreach table.
        private UhdmNode? DistributionBlock(ConstraintBlockSyntax body,UhdmNode cls,SourceManager sm)
        {
            static ConstraintItemSyntax Unwrap(ConstraintItemSyntax row)
            {
                while (row is ConstraintBlockSyntax set && set.Items.Count==1) row=set.Items[0];
                return row;
            }
            static ExpressionSyntax? Single(ConstraintItemSyntax row) =>
                Unwrap(row) is ExpressionConstraintSyntax e && e.Soft.IsEmpty ? e.Expr : null;

            if (body.Items.Count!=1) return null;
            var row=Unwrap(body.Items[0]);
            string? array=null,iterator=null,condition=null;
            List<string> gates=[];
            List<DistBin>? alternative=null;
            if (row is LoopConstraintSyntax loop)
            {
                if (loop.LoopList.ArrayName is not IdentifierNameSyntax a || loop.LoopList.LoopVariables.Count!=1 ||
                    loop.LoopList.LoopVariables.FirstNode is not IdentifierNameSyntax index) return null;
                array=a.Identifier.ValueText;
                iterator=index.Identifier.ValueText;
                if (array==iterator) return null;
                row=Unwrap(loop.Constraints);
            }
            if (row is ConditionalConstraintSyntax branch)
            {
                if (array==null)
                {
                    if (branch.Condition is not IdentifierNameSyntax guard || branch.ElseClause==null ||
                        Single(branch.ElseClause.Constraints) is not ExpressionOrDistSyntax {Expr:IdentifierNameSyntax other} alt ||
                        Single(branch.Constraints) is not ExpressionOrDistSyntax {Expr:IdentifierNameSyntax first} ||
                        first.Identifier.ValueText!=other.Identifier.ValueText ||
                        DistributionBins(alt,null) is not { } otherBins) return null;
                    condition=guard.Identifier.ValueText;
                    alternative=otherBins;
                }
                else
                {
                    if (branch.ElseClause!=null) return null;
                    var test=branch.Condition;
                    if (test is BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression} eq &&
                        eq.Attributes.Count==0 && eq.Right is IntegerVectorExpressionSyntax one &&
                        one.Size.RawText=="1" && one.Base.RawText=="'b" && one.Value.RawText=="1") test=eq.Left;
                    if (test is not IdentifierNameSyntax gate) return null;
                    gates.Add(gate.Identifier.ValueText);
                }
                row=Unwrap(branch.Constraints);
            }
            while (array!=null && row is ImplicationConstraintSyntax implication)
            {
                if (implication.Left is not IdentifierNameSyntax guard) return null;
                gates.Add(guard.Identifier.ValueText);
                row=Unwrap(implication.Constraints);
            }
            var expr=Single(row);
            while (true)
            {
                if (expr is ParenthesizedExpressionSyntax p) expr=p.Expression;
                else if (array!=null && expr is BinaryExpressionSyntax {Kind:SyntaxKind.LogicalImplicationExpression,
                         Left:IdentifierNameSyntax guard} arrow && arrow.Attributes.Count==0)
                {
                    gates.Add(guard.Identifier.ValueText);
                    expr=arrow.Right;
                }
                else break;
            }
            if (expr is not ExpressionOrDistSyntax dist || DistributionBins(dist,iterator) is not { } bins) return null;
            string field;
            if (array==null)
            {
                if (dist.Expr is not IdentifierNameSyntax id) return null;
                field=id.Identifier.ValueText;
            }
            else
            {
                // Only the current element is representable. An unrelated
                // index or iterator-dependent mass must not become broadcast.
                if (gates.Count>32 || gates.Contains(iterator!) ||
                    dist.Expr is not IdentifierSelectNameSyntax sel || sel.Identifier.ValueText!=array ||
                    sel.Selectors.Count!=1 || sel.Selectors[0].Selector is not BitSelectSyntax {Expr:IdentifierNameSyntax use} ||
                    use.Identifier.ValueText!=iterator) return null;
                field=array;
            }
            if (alternative!=null && (bins.Count!=alternative.Count || bins.Where((b,i)=>
                b.Lo!=b.Hi || b.Lo.Field!=null || b.Lo!=alternative[i].Lo || b.Hi!=alternative[i].Hi ||
                b.Mass.Number<=0 || alternative[i].Mass.Number<=0).Any())) return null;
            if (gates.Count!=0 && bins.Any(b=>b.Lo.Field!=null || b.Hi.Field!=null || b.Mass.Field!=null)) return null;

            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=block;
            attr.SetString("VpiName",condition!=null ? "vfe.dist.3" : gates.Count!=0 ? "vfe.dist.4" : "vfe.dist.2");
            block.AddListRef("Attributes",attr);
            for (int i=0;i<bins.Count;i++)
            {
                var bin=bins[i];
                var term=db.Create(UhdmObjectType.SysFuncCall);
                term.Parent=block;
                SetLoc(term,bin.Syntax,sm);
                term.SetString("VpiName",(array==null ? "vfe.dist." : "vfe.dist.foreach.")+(bin.Shared ? "range" : "each"));
                void Add(DistValue value)
                {
                    var arg=value.Field==null ? MakeUIntConst(value.Number,32,true) : MakeRefObj(value.Field,null,term);
                    arg.Parent=term;
                    term.AddListRef("Tf_call_args",arg);
                }
                Add(new(0,field));
                Add(bin.Lo);
                Add(bin.Hi);
                Add(bin.Mass);
                foreach (var gate in gates) Add(new(0,gate));
                if (condition!=null)
                {
                    Add(new(0,condition));
                    Add(alternative![i].Mass);
                }
                block.AddListRef("Constraint_items",term);
            }
            return block;
        }
    }
}
