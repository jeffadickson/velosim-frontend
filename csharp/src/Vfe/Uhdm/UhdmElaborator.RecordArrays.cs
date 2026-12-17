using Vfe.Syntax;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Keep the unpacked axis in UHDM. The flat constant evaluator uses the
        // leftmost element as the most significant lane, in declaration order.
        private readonly record struct RecordAxis(ArrayDim Axis,uint Width,bool Signed);
        private readonly Dictionary<UhdmNode,RecordAxis> recordAxes=new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<UhdmNode> constantRecordLayouts=new(ReferenceEqualityComparer.Instance);

        private bool AddRecordArray(UhdmNode record,UhdmNode member,TypeInfo leaf,
            DeclaratorSyntax declaration,ScopeContext scope,ref long width)
        {
            if (declaration.Dimensions.Count!=1 || declaration.Initializer!=null ||
                leaf.AliasKind!=null || leaf.Width is <1 or >65536 || leaf.Typespec==null ||
                EvalDimRange(declaration.Dimensions[0],scope,false) is not { } bounds) return false;
            long left=bounds.Left,right=bounds.Right;
            if (Math.Abs((decimal)left-right)>=65536/leaf.Width)
            {
                AddError($"VFE_RECORD_ARRAY {member.File}:{member.LineNo} field {member.Name} exceeds 65536 bits");
                return false;
            }
            long count=Math.Abs(left-right)+1;
            var array=db.Create(UhdmObjectType.ArrayTypespec);
            array.Parent=member;
            array.SetInt("VpiArrayType",UhdmVpi.VpiStaticArray);
            array.AddListRef("Ranges",MakeRange(left,right,array));
            array.SetRef("Elem_typespec",WrapRefTypespec(leaf.Typespec,array));
            member.SetRef("Typespec",WrapRefTypespec(array,member));
            recordAxes[array]=new(new(left,right,Math.Min(left,right),count,1),(uint)leaf.Width,leaf.IsSigned);
            constantRecordLayouts.Add(record);
            // The common field path adds the first element.
            width+=(count-1)*leaf.Width;
            return true;
        }

        // Resolve the receiver in the caller, then resolve both the array
        // layout and its constant value in that same specialized instance.
        private LocalConstArray? RecordArrayValue(ExpressionSyntax expression,ScopeContext scope)
        {
            if (recordAxes.Count==0 || expression is not MemberAccessExpressionSyntax) return null;
            var parts=new List<string>();
            if (!CollectDottedPartsEval(expression,scope,parts) || parts.Count<2) return null;
            var owner=scope;
            for (int i=0;i<parts.Count-2;i++)
            {
                var binding=i==0 ? scope.LookupBinding(parts[i]) : owner.IfaceBindings.GetValueOrDefault(parts[i]);
                if (binding?.Instance==null) return null;
                owner=binding.Instance;
            }
            string parameter=parts[^2],field=parts[^1];
            if (owner.LookupDeclType(parameter)?.Typespec is not { } ts ||
                !constantRecordLayouts.Contains(ts) ||
                owner.LookupWideParam(parameter+"."+field) is not ConstBits bits) return null;
            var member=ts.GetFieldList("Members").FirstOrDefault(m=>m.Name==field);
            if (UnwrapRefTypespec(member?.GetFieldRef("Typespec")) is not { } array ||
                !recordAxes.TryGetValue(array,out var shape) || bits.Width!=shape.Width*shape.Axis.Length) return null;
            var values=new ConstBits[shape.Axis.Length];
            for (int i=0;i<values.Length;i++)
            {
                uint hi=bits.Width-(uint)i*shape.Width;
                values[i]=bits.Slice(hi-1,hi-shape.Width).Resize(shape.Width,shape.Signed);
            }
            return new LocalConstArray(shape.Width,shape.Signed,[shape.Axis],values);
        }
    }
}
