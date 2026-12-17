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
            if (decl.Dimensions.Count!=1 ||
                EvalDimRange(decl.Dimensions[0],target,false) is not { } range ||
                Math.Abs((decimal)range.Left-range.Right)>=131072)
                return Invalid("requires a bounded one-dimensional formal");
            int count=(int)Math.Abs(range.Left-range.Right)+1;
            ArrayDim[] dims=[new ArrayDim(range.Left,range.Right,Math.Min(range.Left,range.Right),count,1)];
            var record=ResolveStructTypespecNode(pd.Type,target);
            if (pd.Type is not IntegerTypeSyntax && record?.GetFieldBool("VpiPacked")!=true)
                return Invalid("unsupported element type");
            var (width,signed)=ResolveTypeWidthConst(pd.Type,target);
            if (width is 0 or >65536) return Invalid("invalid element width");

            while (expr is ParenthesizedExpressionSyntax paren) expr=paren.Expression;
            ConstBits[] elements;
            if (expr is IdentifierNameSyntax source && caller.LookupConstArray(source.Identifier.ValueText) is { } actual)
            {
                if (actual.Dims.Length!=1 || actual.Elems.Length!=count || actual.ElemStructTs!=record ||
                    actual.ElemWidth!=width || actual.IsSigned!=signed)
                    return Invalid("incompatible array extent or element type");
                // The backing array follows declaration order. Do not sort
                // it by numeric subscript when translating between ranges.
                elements=(ConstBits[])actual.Elems.Clone();
            }
            else if (record==null && expr is AssignmentPatternExpressionSyntax {Type:null} pattern)
            {
                long repeat=1;
                ExpressionSyntax[] group;
                if (pattern.Pattern is SimpleAssignmentPatternSyntax positional) group=positional.Items.Nodes.ToArray();
                else if (pattern.Pattern is ReplicatedAssignmentPatternSyntax repeated &&
                    EvalConst(repeated.CountExpr,caller) is long copies)
                {
                    repeat=copies;
                    group=repeated.Items.Nodes.ToArray();
                }
                else return Invalid("unsupported assignment pattern");
                if (repeat<1 || repeat>count || repeat*group.Length!=count)
                    return Invalid("assignment pattern count does not match formal");
                elements=new ConstBits[count];
                for (int i=0;i<group.Length;i++)
                {
                    if (EvalConstBits(group[i],caller,null,0) is not ConstBits item)
                        return Invalid("expected a constant element");
                    elements[i]=item.Resize(width,signed);
                }
                for (int i=group.Length;i<count;i++) elements[i]=elements[i%group.Length];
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
