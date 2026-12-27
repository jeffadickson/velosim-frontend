using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Keep the unpacked axis in UHDM. The flat constant evaluator uses the
        // leftmost element as the most significant lane, in declaration order.
        private readonly record struct RecordAxis(ArrayDim Axis,uint Width,bool Signed,TypeInfo Element);
        private readonly Dictionary<UhdmNode,RecordAxis> recordAxes=new(ReferenceEqualityComparer.Instance);
        // An integral member with several unpacked dimensions. Elements are stored row by
        // row with the leftmost one in the most significant lane, as for a single axis.
        private readonly Dictionary<UhdmNode,(ArrayDim[] Axes,TypeInfo Element)> recordMatrices=new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<UhdmNode> constantRecordLayouts=new(ReferenceEqualityComparer.Instance);

        // UHDM retains an unpacked range. Only the final storage access is
        // projected onto the flat record, using the existing multidimensional
        // select lowering so reads and writes agree about the right-hand lane.
        private RecordAxis? RecordFieldAxis(ExpressionSyntax? expression,ScopeContext scope)
        {
            if (recordAxes.Count==0 || expression is not MemberAccessExpressionSyntax ma ||
                ResolveExprStructTypespec(ma.Left,scope) is not { } record ||
                !constantRecordLayouts.Contains(record) ||
                FindStructMemberRange(record,ma.Name.ValueText) is not (_,_,{ } type) ||
                UnwrapRefTypespec(type) is not { } array ||
                !recordAxes.TryGetValue(array,out var field)) return null;
            return field;
        }

        // A record with a string or another unpackable leaf keeps its arrays as arrays,
        // so only a record that is one packed word is addressed by lanes.
        private (ArrayDim[] Axes,TypeInfo Element)? RecordFieldMatrix(ExpressionSyntax? expression,ScopeContext scope,out bool packed)
        {
            packed=true;
            if (recordMatrices.Count==0 || ResolveMemberTypespec(expression,scope) is not { } type ||
                !recordMatrices.TryGetValue(type,out var field)) return null;
            var owner=expression;
            while (owner is not null)
            {
                owner=owner switch
                {
                    ParenthesizedExpressionSyntax inner=>inner.Expression,
                    ElementSelectExpressionSyntax element=>element.Left,
                    MemberAccessExpressionSyntax member=>member.Left,
                    _=>null
                };
                if (owner is not null && ResolveExprStructTypespec(owner,scope) is { } record && !IsFlatRecord(record)) packed=false;
            }
            return field;
        }

        private static (long Left,long Right)[] ElementAxes(TypeInfo element) =>
            element.PackedDims is { Length: >0 } packed ? packed :
            element.HasExplicitRange && element.Typespec?.ObjectType is UhdmObjectType.LogicTypespec or UhdmObjectType.BitTypespec
                ? [(element.Left,element.Right)] : [((long)element.Width-1,0)];

        private static bool[] ElementSigns(int unpacked,TypeInfo element)
        {
            var signs=new bool[unpacked+Math.Max(1,ElementAxes(element).Length)];
            if (element.PackedLevelSigned is { Length: >0 } levels) levels.CopyTo(signs,unpacked);
            else signs[unpacked]=element.IsSigned;
            return signs;
        }

        // A simple slice must follow the declaration, even for negative
        // subscripts. Validate before calculating a width or allocating lanes.
        private ArrayDim? RecordSlice(ArrayDim axis,RangeSelectSyntax range,ScopeContext scope)
        {
            if (range.Kind!=SyntaxKind.SimpleRangeSelect ||
                EvalConst(range.Left,scope) is not long left ||
                EvalConst(range.Right,scope) is not long right ||
                Math.Min(left,right)<axis.Low || Math.Max(left,right)>Math.Max(axis.Left,axis.Right) ||
                left!=right && (left>right)!=(axis.Left>axis.Right)) return null;
            return new(left,right,Math.Min(left,right),Math.Abs(left-right)+1,1);
        }

        private UhdmNode? RecordFieldPattern(BinaryExpressionSyntax assignment,ScopeContext scope,
            UhdmNode owner,SourceManager sm)
        {
            if (assignment.Right is not AssignmentPatternExpressionSyntax pattern) return null;
            var select=assignment.Left as ElementSelectExpressionSyntax;
            if (RecordFieldAxis(select?.Left ?? assignment.Left,scope) is not { } field) return null;
            var axis=field.Axis;
            if (select!=null)
            {
                if (select.Select.Selector is not RangeSelectSyntax range ||
                    RecordSlice(axis,range,scope) is not { } slice) return null;
                axis=slice;
            }
            var values=new ConstBits[axis.Length];
            if (!FillConstArrayPattern(pattern,field.Width,field.Signed,null,[axis],0,0,values,scope,exact:true))
            {
                if (select==null && RecordPattern(pattern,ResolveMemberTypespec(assignment.Left,scope),scope,owner,sm) is { } dynamic) return dynamic;
                AddError($"VFE_RECORD_ARRAY {owner.File}:{owner.LineNo} expected {axis.Length} constant elements in field assignment");
                return null;
            }
            var bits=MakeBitsConst(ConstBits.Concat(values));
            bits.Parent=owner;
            SetLoc(bits,pattern,sm);
            return bits;
        }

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
            recordAxes[array]=new(new(left,right,Math.Min(left,right),count,1),(uint)leaf.Width,leaf.IsSigned,leaf);
            constantRecordLayouts.Add(record);
            // The common field path adds the first element.
            width+=(count-1)*leaf.Width;
            return true;
        }

        // A member with dynamic or queue dimensions, on their own or inside fixed ones. Null when a
        // dimension is of another kind.
        private UhdmNode? ResizableMember(UhdmNode member,DeclaratorSyntax declaration,TypeInfo leaf,ScopeContext scope)
        {
            var axes=new List<(long Kind,(long Left,long Right) Range)>();
            foreach (var dimension in declaration.Dimensions.Items)
            {
                if (dimension.Specifier is null) axes.Add((UhdmVpi.VpiDynamicArray,default));
                else if (dimension.Specifier is QueueDimensionSpecifierSyntax { MaxSizeClause: null }) axes.Add((UhdmVpi.VpiQueueArray,default));
                else if (EvalDimRange(dimension,scope,false) is { } range) axes.Add((UhdmVpi.VpiStaticArray,range));
                else return null;
            }
            if (leaf.AliasKind is UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray)
            {
                if (leaf.AliasDims is { Length: >0 }) return null;
                axes.Add((leaf.AliasKind.Value,default));
            }
            else if (leaf.AliasKind is not null) return null;
            var type=leaf.Typespec!;
            for (int i=axes.Count-1;i>=0;i--)
            {
                var array=db.Create(UhdmObjectType.ArrayTypespec);
                array.Parent=member;
                array.SetInt("VpiArrayType",axes[i].Kind);
                if (axes[i].Kind==UhdmVpi.VpiStaticArray) array.AddListRef("Ranges",MakeRange(axes[i].Range.Left,axes[i].Range.Right,array));
                if (i+1<axes.Count) type.Parent=array;
                array.SetRef("Elem_typespec",WrapRefTypespec(type,array));
                type=array;
            }
            return type;
        }

        // Resolve the receiver in the caller, then resolve both the array
        // layout and its constant value in that same specialized instance.
        private LocalConstArray? RecordArrayValue(ExpressionSyntax expression,ScopeContext scope,bool matrices=false)
        {
            if (recordAxes.Count==0 && (!matrices || recordMatrices.Count==0) || expression is not MemberAccessExpressionSyntax) return null;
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
                owner.LookupWideParam(parameter+"."+field) is not ConstBits bits) return null;
            var member=ts.GetFieldList("Members").FirstOrDefault(m=>m.Name==field);
            if (UnwrapRefTypespec(member?.GetFieldRef("Typespec")) is not { } array) return null;
            ArrayDim[] axes;
            uint width;
            bool signed;
            (long Left,long Right)[]? lanes=null;
            if (recordAxes.TryGetValue(array,out var shape) && constantRecordLayouts.Contains(ts)) (axes,width,signed)=([shape.Axis],shape.Width,shape.Signed);
            else if (matrices && recordMatrices.TryGetValue(array,out var matrix) && UnwrapToStructTypespec(matrix.Element.Typespec) is null)
            {
                (axes,width,signed)=(matrix.Axes,(uint)matrix.Element.Width,matrix.Element.IsSigned);
                lanes=ElementAxes(matrix.Element);
            }
            else return null;
            long count=axes[0].Length*axes[0].Stride;
            if (bits.Width!=width*count) return null;
            var values=new ConstBits[count];
            for (int i=0;i<values.Length;i++)
            {
                uint hi=bits.Width-(uint)i*width;
                values[i]=bits.Slice(hi-1,hi-width).Resize(width,signed);
            }
            return new LocalConstArray(width,signed,axes,values) { ElemDims=lanes };
        }
    }
}
