using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // The declaration supplies the context for an untyped assignment pattern.
        // A concat without per-lane casts would give each unsized number 32 bits.
        private UhdmNode? PackedFields(BinaryExpressionSyntax bin,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (bin.Kind is not (SyntaxKind.AssignmentExpression or SyntaxKind.NonblockingAssignmentExpression) ||
                bin.Right is not AssignmentPatternExpressionSyntax {Type:null} root) return null;
            string? name=bin.Left switch
            {
                IdentifierNameSyntax id=>id.Identifier.ValueText,
                IdentifierSelectNameSyntax s when s.Selectors.Count==1 && s.Selectors[0].Selector is BitSelectSyntax
                    =>s.Identifier.ValueText,
                _=>null
            };
            if (name==null || scope.LookupDeclType(name) is not TypeInfo type ||
                type.VarKind is not (UhdmObjectType.LogicVar or UhdmObjectType.BitVar) ||
                !type.HasExplicitRange || type.Width is <1 or >4096 ||
                type.Typespec?.ObjectType is UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec) return null;
            var decl=scope.LookupDecl(name);
            bool unpacked=decl?.ObjectType==UhdmObjectType.ArrayVar;
            (long Left,long Right)[] axes=type.PackedDims ?? [(type.Left,type.Right)];
            int start=bin.Left is IdentifierSelectNameSyntax ? 1 : 0;
            long width=type.Width;
            if (unpacked)
            {
                // Preserve one call per explicit key. The reader stages the complete
                // RHS before replacing any element, even for a self-referential call.
                if (start!=0 || bin.Kind!=SyntaxKind.AssignmentExpression ||
                    decl!.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiStaticArray ||
                    scope.LookupArrayDims(name) is not ArrayDimInfo {Dims:[var dim],TotalDepth:>0 and <=4096} ||
                    root.Pattern is not StructuredAssignmentPatternSyntax callFields ||
                    !callFields.Items.Nodes.All(x=>x.Expr is InvocationExpressionSyntax &&
                        x.Key.Kind!=SyntaxKind.DefaultPatternKeyExpression)) return null;
                axes=[(dim.Left,dim.Right)];
            }
            else
            {
                if (start>=axes.Length || axes.Length>32) return null;
                if (start==1) width/=Math.Abs(axes[0].Left-axes[0].Right)+1;
            }

            bool Invalid(string reason)
            {
                AddError($"VFE_PACKED_PATTERN {decl?.File ?? parent.File}:{sm.GetLineNumber(bin.OperatorToken.Location)} {reason} for {name}");
                return false;
            }
            List<(ExpressionSyntax Value,long Width)> leaves=[];
            bool Visit(AssignmentPatternExpressionSyntax pattern,int depth,long bits)
            {
                if (depth>=axes.Length) return Invalid("excess pattern nesting");
                var (left,right)=axes[depth];
                long count=Math.Abs(left-right)+1;
                if (count is <1 or >4096 || !unpacked && (bits<count || bits%count!=0)) return false;
                long lane=unpacked ? bits : bits/count;
                bool Append(ExpressionSyntax value)
                {
                    if (value is AssignmentPatternExpressionSyntax {Type:null} nested) return Visit(nested,depth+1,lane);
                    leaves.Add((value,lane));
                    return true;
                }

                if (pattern.Pattern is StructuredAssignmentPatternSyntax fields)
                {
                    Dictionary<long,ExpressionSyntax> keyed=[];
                    ExpressionSyntax? fallback=null;
                    foreach (var item in fields.Items.Nodes)
                    {
                        if (item.Key.Kind==SyntaxKind.DefaultPatternKeyExpression)
                        {
                            if (fallback!=null) return Invalid("duplicate default");
                            fallback=item.Expr;
                        }
                        else if (EvalConst(item.Key,scope) is long k)
                        {
                            if (k<Math.Min(left,right) || k>Math.Max(left,right) || !keyed.TryAdd(k,item.Expr))
                                return Invalid("duplicate or out-of-range key");
                        }
                        else return false;
                    }
                    for (int i=0;i<count;i++)
                    {
                        long key=left<=right ? left+i : left-i;
                        if (!keyed.TryGetValue(key,out var item)) item=fallback;
                        if (item==null) return Invalid("missing key");
                        if (!Append(item)) return false;
                    }
                    return true;
                }
                ExpressionSyntax[] group;
                long repeat=1;
                if (pattern.Pattern is SimpleAssignmentPatternSyntax positional) group=positional.Items.Nodes.ToArray();
                else if (pattern.Pattern is ReplicatedAssignmentPatternSyntax rp && EvalConst(rp.CountExpr,scope) is long n)
                {
                    repeat=n;
                    group=rp.Items.Nodes.ToArray();
                }
                else return false;
                if (repeat<1 || repeat>count || repeat*group.Length!=count) return Invalid("wrong item count");
                for (int i=0;i<count;i++)
                    if (!Append(group[i%group.Length])) return false;
                return true;
            }

            if (!Visit(root,start,width)) return null;
            var result=db.Create(UhdmObjectType.Operation);
            result.Parent=parent;
            SetLoc(result,root,sm);
            result.SetInt("VpiOpType",unpacked ? UhdmVpi.VpiAssignmentPatternOp : UhdmVpi.VpiConcatOp);
            foreach (var (value,bits) in leaves)
            {
                if (unpacked) result.AddListRef("Operands",LowerExpr(value,scope,result,sm));
                else
                {
                    var cast=db.Create(UhdmObjectType.Operation);
                    cast.Parent=result;
                    SetLoc(cast,value,sm);
                    cast.SetInt("VpiOpType",UhdmVpi.VpiCastOp);
                    cast.SetInt("VpiSize",bits);
                    cast.AddListRef("Operands",LowerExpr(value,scope,cast,sm));
                    result.AddListRef("Operands",cast);
                }
            }
            return result;
        }
    }
}
