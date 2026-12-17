using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        private UhdmNode FixedCell(UhdmNode array,long index,UhdmNode assign,BinaryExpressionSyntax bin,SourceManager sm)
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

        // Folded parameters have no runtime storage. Preserve a continuous
        // driver per destination cell, ordered from the declared left bound.
        private bool DriveConstantArray(ContinuousAssignSyntax syntax,BinaryExpressionSyntax bin,
            ScopeContext scope,UhdmNode owner,SourceManager sm)
        {
            if (bin.Left is not IdentifierNameSyntax id ||
                scope.LookupDecl(id.Identifier.ValueText) is not {ObjectType:UhdmObjectType.ArrayVar} dest ||
                dest.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiStaticArray) return false;
            var rhs=bin.Right;
            while (rhs is ParenthesizedExpressionSyntax paren) rhs=paren.Expression;
            if (rhs is IdentifierNameSyntax simple)
            {
                // A nearer runtime declaration hides an outer parameter.
                string key=simple.Identifier.ValueText;
                for (var s=scope;s!=null && !s.ConstArrays.ContainsKey(key);s=s.Parent)
                    if (s.Decls.ContainsKey(key) || s.Params.ContainsKey(key)) return false;
            }
            if (PatternSource(rhs,scope,out var slice) is not { } input || slice!=null) return false;
            string name=id.Identifier.ValueText;
            if (scope.LookupArrayDims(name) is not {Dims:[var axis]} ||
                input.Dims.Length!=1 || input.Elems.Length!=axis.Length || axis.Length is <1 or >4096 ||
                axis.Low<int.MinValue || Math.Max(axis.Left,axis.Right)>int.MaxValue ||
                dest.GetFieldBool("VpiConstantVariable") || sequenceAxes.ContainsKey(dest) ||
                scope.LookupDeclType(name) is not TypeInfo type ||
                type.Width is <1 or >64 || type.Width!=input.ElemWidth || type.IsSigned!=input.IsSigned ||
                type.ElemStructTs!=null || input.ElemStructTs!=null ||
                type.VarKind is not (UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or UhdmObjectType.LogicVar or UhdmObjectType.BitVar))
            {
                AddError($"VFE_CONST_ARRAY_DRIVE {dest.File}:{sm.GetLineNumber(bin.OperatorToken.Location)} {name} requires matching fixed integral arrays of 1..4096 elements with equal width and signedness");
                return true;
            }
            for (int i=0;i<input.Elems.Length;i++)
            {
                var driver=db.Create(UhdmObjectType.ContAssign);
                driver.Parent=owner;
                SetLoc(driver,syntax,sm);
                AttachDriverDelay(driver,syntax.Delay,scope,sm,false);
                long index=axis.Left<=axis.Right ? axis.Left+i : axis.Left-i;
                var target=FixedCell(dest,index,driver,bin,sm);
                CheckModportWrite(target);
                driver.SetRef("Lhs",target);
                var value=MakeBitsConst(input.Elems[i]);
                value.Parent=driver;
                SetLoc(value,bin.Right,sm);
                driver.SetRef("Rhs",value);
                owner.AddListRef("Cont_assigns",driver);
            }
            return true;
        }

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
                dest.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiStaticArray ||
                dest.GetFieldBool("VpiConstantVariable") || sequenceAxes.ContainsKey(dest) ||
                scope.LookupDeclType(name) is not TypeInfo type || !Integral(type) ||
                scope.LookupArrayDims(name) is not ArrayDimInfo shape || shape.Dims.Length is <1 or >2 ||
                shape.TotalDepth is <1 or >4096) return null;
            // A complete literal matrix in a sequential block uses the same
            // declared-axis mapping as a module array. Preserve the tighter
            // storage rules for slices, aliases and partial writes.
            bool blockMatrix=dest.Parent?.ObjectType is UhdmObjectType.Begin or UhdmObjectType.NamedBegin &&
                shape.Dims.Length==2 && bin.Left is IdentifierNameSyntax &&
                bin.Right is AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax};
            if (dest.Parent?.ObjectType!=UhdmObjectType.ModuleInst && !blockMatrix) return null;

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
            if (blockMatrix && plan.Any(entry=>entry.Item2==null)) return null;
            var block=db.Create(UhdmObjectType.Begin);
            block.Parent=owner;
            SetLoc(block,bin,sm);
            foreach (var (slot,literal,src,ix) in plan)
            {
                var assign=db.Create(UhdmObjectType.Assignment);
                assign.Parent=block;
                SetLoc(assign,bin,sm);
                assign.SetBool("VpiBlocking",true);
                assign.SetRef("Lhs",FixedCell(dest,slot,assign,bin,sm));
                assign.SetRef("Rhs",literal!=null ? LowerExpr(literal,scope,assign,sm) : FixedCell(src!,ix,assign,bin,sm));
                block.AddListRef("Stmts",assign);
            }
            return block;
        }
    }
}
