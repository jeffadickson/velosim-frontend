using Vfe.Parsing;
using Vfe.Syntax;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Recognize whole arrays and ordinary ranges only. A bit select is
        // scalar even when its identifier names a multi-element parameter.
        private LocalConstArray? PatternSource(ExpressionSyntax value,ScopeContext scope,
            out RangeSelectSyntax? slice)
        {
            slice=null;
            while (value is ParenthesizedExpressionSyntax paren) value=paren.Expression;
            string? package=null;
            if (value is ScopedNameSyntax {Left:IdentifierNameSyntax pkg, Separator.Kind:TokenKind.DoubleColon} scoped)
            {
                package=pkg.Identifier.ValueText;
                value=scoped.Right;
            }
            string name;
            if (value is IdentifierNameSyntax id) name=id.Identifier.ValueText;
            else if (value is IdentifierSelectNameSyntax select && select.Selectors.Count==1 &&
                     select.Selectors[0].Selector is RangeSelectSyntax range)
            {
                name=select.Identifier.ValueText;
                slice=range;
            }
            else return null;
            if (package==null) return scope.LookupConstArray(name);
            EnsurePackageElaborated(package);
            return pkgConstArrays.GetValueOrDefault(package)?.GetValueOrDefault(name);
        }

        // Destination storage follows the left bound. The Verilator extension
        // for a source array inside a pattern enumerates numeric indices from
        // low to high instead. Do not change normal array assignment order.
        private bool PlaceConstantPattern(AssignmentPatternSyntax pattern,LocalConstArray target,
            PackedShape? shape,ScopeContext scope,out string? reason)
        {
            var occupied=new bool[target.Elems.Length];
            int cursor=0;
            bool Place(ExpressionSyntax value)
            {
                if (PatternSource(value,scope,out var slice) is { } input)
                {
                    if (input.Dims.Length!=1 || input.ElemStructTs!=null ||
                        input.ElemWidth!=target.ElemWidth) return false;
                    long low=input.Dim0Lo,high=input.Dim0Hi;
                    if (slice!=null)
                    {
                        if (slice.Kind!=SyntaxKind.SimpleRangeSelect ||
                            EvalConst(slice.Left,scope) is not long left ||
                            EvalConst(slice.Right,scope) is not long right ||
                            left!=right && (left<right)!=(input.Dim0Left<input.Dim0Right)) return false;
                        low=Math.Min(left,right);
                        high=Math.Max(left,right);
                        if (low<input.Dim0Lo || high>input.Dim0Hi) return false;
                    }
                    // Bounds have been checked against an already allocated
                    // dimension. Count offsets to avoid incrementing long.MaxValue.
                    long count=high-low+1;
                    if (count>occupied.Length-cursor) return false;
                    for (int i=0;i<count;i++)
                    {
                        if (occupied[cursor] || input.LinearIndex1D(low+i) is not int offset) return false;
                        target.Elems[cursor]=input.Elems[offset].Resize(target.ElemWidth,target.IsSigned);
                        occupied[cursor++]=true;
                    }
                    return true;
                }
                if (cursor>=occupied.Length || occupied[cursor] ||
                    EvalElement(value,target.ElemWidth,shape,scope) is not ConstBits bits) return false;
                target.Elems[cursor]=CoerceParamBits(value,bits,(target.ElemWidth,target.IsSigned));
                occupied[cursor++]=true;
                return true;
            }

            reason="invalid element or array extent";
            ExpressionSyntax? fallback=null;
            if (pattern is StructuredAssignmentPatternSyntax keyed)
            {
                foreach (var item in keyed.Items.Nodes)
                {
                    if (item.Key.Kind==SyntaxKind.DefaultPatternKeyExpression)
                    {
                        if (fallback!=null) { reason="duplicate default"; return false; }
                        fallback=item.Expr;
                        continue;
                    }
                    if (EvalConst(item.Key,scope) is not long key || target.LinearIndex1D(key) is not int start)
                    {
                        reason="nonconstant or out-of-range index";
                        return false;
                    }
                    cursor=start;
                    if (!Place(item.Expr)) { reason="overlap or invalid value at index "+key; return false; }
                }
            }
            else if (pattern is SimpleAssignmentPatternSyntax items)
            {
                foreach (var item in items.Items.Nodes)
                    if (!Place(item)) return false;
            }
            else return false;
            if (occupied.Contains(false))
            {
                if (fallback==null || EvalElement(fallback,target.ElemWidth,shape,scope) is not ConstBits fill)
                {
                    reason="missing elements or invalid default";
                    return false;
                }
                var converted=CoerceParamBits(fallback,fill,(target.ElemWidth,target.IsSigned));
                for (int i=0;i<occupied.Length;i++)
                    if (!occupied[i]) target.Elems[i]=converted;
            }
            reason=null;
            return true;
        }
    }
}
