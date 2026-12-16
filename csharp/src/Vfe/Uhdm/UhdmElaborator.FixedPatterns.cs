using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // A fixed unpacked slice is a sequence of elements, not a part
        // select on a packed word. Expand only side-effect-free literals
        // and disjoint module storage. A partial write must not rewrite
        // untouched siblings or read them back into the sensitivity set.
        private UhdmNode? FixedPatternStores(BinaryExpressionSyntax bin,ScopeContext scope,UhdmNode owner,SourceManager sm)
        {
            if (bin.Kind!=SyntaxKind.AssignmentExpression || !options.FlattenMultidimArrays ||
                bin.Right is not (AssignmentPatternExpressionSyntax or IdentifierSelectNameSyntax or IdentifierNameSyntax)) return null;
            static bool Integral(TypeInfo t) => t.Width is >0 and <=64 &&
                t.VarKind is UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or UhdmObjectType.BitVar or UhdmObjectType.LogicVar;
            var name=bin.Left switch
            {
                IdentifierNameSyntax id=>id.Identifier.ValueText,
                IdentifierSelectNameSyntax sel when sel.Selectors.Count==1=>sel.Identifier.ValueText,
                _=>null
            };
            if (name==null || scope.LookupDecl(name) is not {ObjectType:UhdmObjectType.ArrayVar} dest ||
                dest.Parent?.ObjectType!=UhdmObjectType.ModuleInst || dest.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiStaticArray ||
                dest.GetFieldBool("VpiConstantVariable") || sequenceAxes.ContainsKey(dest) ||
                scope.LookupDeclType(name) is not TypeInfo type || !Integral(type) ||
                scope.LookupArrayDims(name) is not ArrayDimInfo shape || shape.Dims.Length is <1 or >2 ||
                shape.TotalDepth is <1 or >4096) return null;

            static bool Inside(ArrayDim axis,long i) => i>=axis.Low && i<=Math.Max(axis.Left,axis.Right);
            ArrayDim? Slice(RangeSelectSyntax range,ArrayDim axis)
            {
                if (range.Kind!=SyntaxKind.SimpleRangeSelect || EvalConst(range.Left,scope) is not long l ||
                    EvalConst(range.Right,scope) is not long r || !Inside(axis,l) || !Inside(axis,r) ||
                    l!=r && (l>r)!=(axis.Left>axis.Right)) return null;
                return new ArrayDim(l,r,Math.Min(l,r),Math.Abs(l-r)+1,1);
            }
            if (shape.Dims.Any(d=>d.Low<int.MinValue || Math.Max(d.Left,d.Right)>int.MaxValue)) return null;
            var axes=shape.Dims;
            long offset=0;
            if (bin.Left is IdentifierSelectNameSyntax selected)
            {
                switch (selected.Selectors[0].Selector)
                {
                    case BitSelectSyntax bit when axes.Length==2 && EvalConst(bit.Expr,scope) is long row && Inside(axes[0],row):
                        offset=(row-axes[0].Low)*axes[0].Stride;
                        axes=[axes[1]];
                        break;
                    case RangeSelectSyntax range when axes.Length==1 && Slice(range,axes[0]) is { } slice:
                        axes=[slice];
                        break;
                    default: return null;
                }
            }
            else if (axes.Length==1 && bin.Right is not AssignmentPatternExpressionSyntax
                {Pattern:ReplicatedAssignmentPatternSyntax or StructuredAssignmentPatternSyntax}) return null;

            // Validate the whole plan before emitting any graph nodes.
            // The ordinal is relative to the declared left end. A flattened
            // axis is indexed from its numeric low end, including negatives.
            List<(long Slot,ExpressionSyntax? Literal,UhdmNode? Source,long Index)> plan=[];
            bool malformed=false;
            bool Invalid() {malformed=true;return false;}
            static long At(ArrayDim d,long i)=>d.Left<=d.Right ? d.Left+i : d.Left-i;
            long Address(ArrayDim d,long start,long i)=>shape.Dims.Length==1 ? i : start+(i-d.Low)*d.Stride;
            static bool Literal(ExpressionSyntax item)=>item is LiteralExpressionSyntax
                {Kind:SyntaxKind.IntegerLiteralExpression or SyntaxKind.UnbasedUnsizedLiteralExpression} or
                IntegerVectorExpressionSyntax or PrefixUnaryExpressionSyntax
                {Kind:SyntaxKind.UnaryMinusExpression,Operand.Kind:SyntaxKind.IntegerLiteralExpression};

            bool Visit(ExpressionSyntax value,int level,long start,bool broadcast)
            {
                if (level==axes.Length)
                {
                    if (!Literal(value)) return false;
                    plan.Add((start,value,null,0));
                    return true;
                }
                var axis=axes[level];
                if (level+1==axes.Length && value is IdentifierNameSyntax or IdentifierSelectNameSyntax)
                {
                    string source=value is IdentifierNameSyntax id ? id.Identifier.ValueText :
                        ((IdentifierSelectNameSyntax)value).Identifier.ValueText;
                    if (scope.LookupDecl(source) is not {ObjectType:UhdmObjectType.ArrayVar} src || src==dest ||
                        src.Parent!=dest.Parent || src.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiStaticArray ||
                        scope.LookupArrayDims(source) is not ArrayDimInfo {Dims.Length:1} other ||
                        scope.LookupDeclType(source) is not TypeInfo leaf || leaf.VarKind!=type.VarKind ||
                        leaf.Width!=type.Width || leaf.IsSigned!=type.IsSigned) return false;
                    var from=other.Dims[0];
                    if (value is IdentifierSelectNameSyntax sel)
                    {
                        if (sel.Selectors.Count!=1 || sel.Selectors[0].Selector is not RangeSelectSyntax range ||
                            Slice(range,from) is not { } part) return false;
                        from=part;
                    }
                    if (from.Low<int.MinValue || Math.Max(from.Left,from.Right)>int.MaxValue) return false;
                    if (from.Length!=axis.Length || broadcast && (from.Left!=axis.Left || from.Right!=axis.Right)) return Invalid();
                    for (int i=0;i<axis.Length;i++)
                        plan.Add((Address(axis,start,At(axis,i)),null,src,At(from,i)));
                    return true;
                }
                if (value is not AssignmentPatternExpressionSyntax {Type:null} pattern)
                {
                    if (!broadcast || !Literal(value)) return false;
                    for (int i=0;i<axis.Length;i++)
                        if (!Visit(value,level+1,Address(axis,start,At(axis,i)),true)) return false;
                    return true;
                }
                if (pattern.Pattern is StructuredAssignmentPatternSyntax keyed)
                {
                    Dictionary<long,ExpressionSyntax> entries=[];
                    ExpressionSyntax? fallback=null;
                    foreach (var item in keyed.Items.Nodes)
                    {
                        if (item.Key.Kind==SyntaxKind.DefaultPatternKeyExpression)
                        {
                            if (fallback!=null) return Invalid();
                            fallback=item.Expr;
                        }
                        else if (EvalConst(item.Key,scope) is long k)
                        {
                            if (!Inside(axis,k) || !entries.TryAdd(k,item.Expr)) return Invalid();
                        }
                        else return false;
                    }
                    for (int i=0;i<axis.Length;i++)
                    {
                        long key=At(axis,i);
                        bool found=entries.TryGetValue(key,out var item);
                        if (!found) item=fallback;
                        if (item==null) return Invalid();
                        if (!Visit(item,level+1,Address(axis,start,key),!found)) return false;
                    }
                    return true;
                }
                long count=1;
                ExpressionSyntax[] items;
                if (pattern.Pattern is SimpleAssignmentPatternSyntax positional) items=positional.Items.Nodes.ToArray();
                else if (pattern.Pattern is ReplicatedAssignmentPatternSyntax repeat && EvalConst(repeat.CountExpr,scope) is long n)
                {
                    count=n;
                    items=repeat.Items.Nodes.ToArray();
                }
                else return false;
                if (count<1 || count>axis.Length || count*items.Length!=axis.Length) return Invalid();
                for (int i=0;i<axis.Length;i++)
                    if (!Visit(items[i%items.Length],level+1,Address(axis,start,At(axis,i)),false)) return false;
                return true;
            }

            if (!Visit(bin.Right,0,offset,false))
            {
                if (malformed) AddError($"VFE_FIXED_PATTERN {dest.File}:{sm.GetLineNumber(bin.OperatorToken.Location)} invalid extent or key for {name}");
                return null;
            }
            var block=db.Create(UhdmObjectType.Begin);
            block.Parent=owner;
            SetLoc(block,bin,sm);
            foreach (var (slot,literal,src,ix) in plan)
            {
                var assign=db.Create(UhdmObjectType.Assignment);
                assign.Parent=block;
                SetLoc(assign,bin,sm);
                assign.SetBool("VpiBlocking",true);
                UhdmNode Cell(UhdmNode array,long index)
                {
                    var cell=db.Create(UhdmObjectType.BitSelect);
                    cell.Parent=assign;
                    SetLoc(cell,bin,sm);
                    cell.SetString("VpiName",array.Name);
                    cell.SetRef("Actual_group",array);
                    var key=MakeUIntConst(index,32,index<0);
                    key.Parent=cell;
                    cell.SetRef("VpiIndex",key);
                    return cell;
                }
                assign.SetRef("Lhs",Cell(dest,slot));
                assign.SetRef("Rhs",literal!=null ? LowerExpr(literal,scope,assign,sm) : Cell(src!,ix));
                block.AddListRef("Stmts",assign);
            }
            return block;
        }
    }
}
