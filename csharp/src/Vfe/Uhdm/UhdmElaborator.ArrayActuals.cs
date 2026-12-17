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
            ParameterActuals? values,int position,ScopeContext? caller,ScopeContext target,SourceManager sm)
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
            if (pd.Type is not IntegerTypeSyntax && record?.GetFieldBool("VpiPacked")!=true)
                return Invalid("unsupported element type");
            var (width,signed)=ResolveTypeWidthConst(pd.Type,target);
            if (width is 0 or >65536) return Invalid("invalid element width");

            while (expr is ParenthesizedExpressionSyntax paren) expr=paren.Expression;
            ConstBits[] elements;
            if (expr is IdentifierNameSyntax source && caller.LookupConstArray(source.Identifier.ValueText) is { } actual)
            {
                if (!actual.Dims.Select(axis=>axis.Length).SequenceEqual(dims.Select(axis=>axis.Length)) ||
                    actual.Elems.Length!=count || actual.ElemStructTs!=record ||
                    actual.ElemWidth!=width || actual.IsSigned!=signed)
                    return Invalid("incompatible array extent or element type");
                // The backing array follows declaration order. Do not sort
                // it by numeric subscript when translating between ranges.
                elements=(ConstBits[])actual.Elems.Clone();
            }
            else if (record==null && expr is AssignmentPatternExpressionSyntax {Type:null} pattern)
            {
                elements=new ConstBits[count];
                if (!FillConstArrayPattern(pattern,width,signed,null,dims,0,0,elements,caller,exact:true))
                    return Invalid("expected a complete constant assignment pattern at every dimension");
            }
            else return Invalid("expected an array parameter or assignment pattern");
            target.ConstArrays[name]=new LocalConstArray(width,signed,dims,elements,record)
            {
                IntElements=pd.Type.Kind==SyntaxKind.IntType
            };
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
