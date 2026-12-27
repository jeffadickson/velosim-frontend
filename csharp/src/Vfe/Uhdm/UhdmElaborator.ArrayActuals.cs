using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Preserve the caller's expression through specialization. The left
        // and right bounds of the formal can depend on earlier overrides.
        private sealed class ParameterActuals
        {
            public readonly Dictionary<string,ExpressionSyntax> Named=new(StringComparer.Ordinal);
            public readonly List<ExpressionSyntax> Ordered=[];

            public ExpressionSyntax? Find(string name,int index) =>
                Named.GetValueOrDefault(name) ?? (index<Ordered.Count ? Ordered[index] : null);
        }

        private bool BindArrayActual(ParameterDeclarationSyntax pd,DeclaratorSyntax decl,
            ParameterActuals? values,int position,ScopeContext? caller,ScopeContext target,UhdmNode owner,DataTypeSyntax type,SourceManager sm)
        {
            string name=decl.Name.ValueText;
            if (decl.Dimensions.Count==0 || caller==null || values?.Find(name,position) is not { } expr)
                return false;

            // Once an array override exists its declaration default can no
            // longer be used, even when this subset cannot evaluate the RHS.
            bool Invalid(string why)
            {
                AddError($"VFE_ARRAY_ACTUAL {target.ScopeNode?.File}:{sm.GetLineNumber(decl.Name.Location)} {target.HierPath}.{name} {why}");
                return true;
            }
            // Unpacked axes are matched by ordinal, not numeric subscript.
            // Bound the product before multiplying or allocating storage.
            if (decl.Dimensions.Count>32) return Invalid("array rank exceeds 32");
            var dims=new ArrayDim[decl.Dimensions.Count];
            int count=1;
            for (int d=dims.Length-1;d>=0;d--)
            {
                if (EvalDimRange(decl.Dimensions[d],target,false) is not { } range ||
                    Math.Abs((decimal)range.Left-range.Right)>=131072/count)
                    return Invalid("requires constant bounds and at most 131072 elements");
                int length=(int)Math.Abs(range.Left-range.Right)+1;
                dims[d]=new ArrayDim(range.Left,range.Right,Math.Min(range.Left,range.Right),length,count);
                count*=length;
            }
            var record=ResolveStructTypespecNode(pd.Type,target);
            bool integral=pd.Type is IntegerTypeSyntax || pd.Type is NamedTypeSyntax && record==null &&
                ResolveDataType(pd.Type,target,null,sm) is {AliasKind:null,ElemStructTs:null,Typespec:{ } element} && IsIntegralTypespec(element);
            if (!integral && record?.GetFieldBool("VpiPacked")!=true)
                return Invalid("unsupported element type");
            var (width,signed)=ResolveTypeWidthConst(pd.Type,target);
            if (width is 0 or >65536) return Invalid("invalid element width");

            expr=SelectedArm(expr,caller);
            ConstBits[] elements;
            var input=PatternSource(expr,caller,out var slice);
            if (input!=null && slice==null)
            {
                if (CopyWholeArray(input,dims,width,signed,record) is not { } copied)
                    return Invalid("incompatible array extent or element type");
                elements=copied;
            }
            else if (dims.Length==1 && input!=null && slice!=null)
            {
                elements=new ConstBits[count];
                if (!CopyArraySlice(input,slice,caller,width,signed,record,elements))
                    return Invalid("incompatible slice bounds, extent or element type");
            }
            else if (expr is AssignmentPatternExpressionSyntax {Type:null} pattern)
            {
                elements=new ConstBits[count];
                if (!FillConstArrayPattern(pattern,width,signed,record,dims,0,0,elements,caller,exact:true))
                    return Invalid("expected a complete constant assignment pattern at every dimension");
            }
            else if (ArrayFunction(expr,caller) is var (call,function,result))
            {
                elements=new ConstBits[count];
                if (!FoldArrayCall(call,function,result,new LocalConstArray(width,signed,dims,elements,record),caller))
                    return Invalid($"cannot evaluate {ExtractNameText(function.Prototype.Name)}");
            }
            else return Invalid("expected an array parameter, a function that returns an array or an assignment pattern");
            target.ConstArrays[name]=new LocalConstArray(width,signed,dims,elements,record)
            {
                IntElements=pd.Type.Kind==SyntaxKind.IntType,
                ElemDims=record==null ? SelectAxes(pd.Type,target) : null,
                Unpacked=true,
                Declared=(type,decl,target,owner,sm)
            };
            return true;
        }

        // A whole array has no bit value, so a constant condition ? a : b picks the expression to read.
        private ExpressionSyntax SelectedArm(ExpressionSyntax expr,ScopeContext scope)
        {
            while (true)
            {
                if (expr is ParenthesizedExpressionSyntax paren) expr=paren.Expression;
                else if (expr is ConditionalExpressionSyntax choice && choice.Predicate.Conditions.Count==1 &&
                    choice.Predicate.Conditions.FirstNode is { MatchesClause:null } test && EvalConst(test.Expr,scope) is long selected)
                    expr=selected!=0 ? choice.Left : choice.Right;
                else return expr;
            }
        }

        // Finds the called function when its result is a one-dimensional unpacked array.
        private (InvocationExpressionSyntax Call,FunctionDeclarationSyntax Function,TypeInfo Result)? ArrayFunction(
            ExpressionSyntax expr,ScopeContext scope) =>
            expr is InvocationExpressionSyntax {Left:IdentifierNameSyntax id} call &&
            scope.LookupFuncDecl(id.Identifier.ValueText) is { } function &&
            function.Prototype.ReturnType is NamedTypeSyntax {Name:IdentifierNameSyntax alias} &&
            scope.LookupTypedef(alias.Identifier.ValueText) is {AliasRange:not null} result ? (call,function,result) : null;

        // The backing array follows declaration order. Do not sort it by numeric
        // subscript when translating between ranges.
        private static ConstBits[]? CopyWholeArray(LocalConstArray source,ArrayDim[] dims,uint width,bool signed,UhdmNode? record) =>
            source.Dims.Select(axis=>axis.Length).SequenceEqual(dims.Select(axis=>axis.Length)) && source.ElemStructTs==record &&
            source.ElemWidth==width && source.IsSigned==signed ? (ConstBits[])source.Elems.Clone() : null;

        // A slice assignment copies words in declaration order. Pattern
        // splices use a separate extension with numeric index ordering.
        private bool CopyArraySlice(LocalConstArray input,RangeSelectSyntax slice,ScopeContext scope,
            uint width,bool signed,UhdmNode? record,ConstBits[] words)
        {
            if (input.Dims.Length!=1 || input.ElemWidth!=width || input.IsSigned!=signed ||
                input.ElemStructTs!=record || EvalConst(slice.Left,scope) is not long start ||
                EvalConst(slice.Right,scope) is not long bound) return false;
            bool ascending=input.Dim0Left<=input.Dim0Right;
            Int128 low,high;
            if (slice.Kind==SyntaxKind.SimpleRangeSelect)
            {
                if (start!=bound && (start<bound)!=ascending) return false;
                low=Math.Min(start,bound);
                high=Math.Max(start,bound);
            }
            else if (slice.Kind is SyntaxKind.AscendingRangeSelect or SyntaxKind.DescendingRangeSelect && bound>0)
            {
                low=slice.Kind==SyntaxKind.AscendingRangeSelect ? start : (Int128)start-bound+1;
                high=low+bound-1;
            }
            else return false;
            if (low<input.Dim0Lo || high>input.Dim0Hi || high-low+1!=words.Length) return false;
            if (input.LinearIndex1D((long)(ascending ? low : high)) is not int offset ||
                offset>input.Elems.Length-words.Length) return false;
            Array.Copy(input.Elems,offset,words,0,words.Length);
            return true;
        }

        // A dotted select resolves its array in the instantiated receiver.
        // The selector expressions retain the lexical scope of the caller.
        private LocalConstArray? InstanceArray(ExpressionSyntax receiver,string name,ScopeContext scope)
        {
            List<string> parts=[];
            if (!CollectDottedPartsEval(receiver,scope,parts) || parts.Count==0) return null;
            var child=scope.LookupChildScope(parts[0]);
            for (int i=1;child!=null && i<parts.Count;i++)
                child=child.ChildScopes.GetValueOrDefault(parts[i]);
            return child?.ConstArrays.GetValueOrDefault(name);
        }
    }
}
