using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Resolve type keys before evaluating any expression. Keep them
        // separate from explicit names so a later type key cannot override
        // an explicit field. Equal bit counts alone do not imply a match.
        // For a nested record that its parent's pattern reaches through type keys
        // or a default, the member names of that pattern do not apply.
        private bool BindAtomKeys(StructuredAssignmentPatternSyntax pattern,UhdmNode layout,
            ScopeContext scope,Dictionary<string,ExpressionSyntax> fields,out ExpressionSyntax? fallback,
            out string? error,bool nested=false)
        {
            fallback=null;
            error=null;
            var members=layout.GetFieldList("Members");
            Dictionary<(UhdmObjectType Kind,bool Signed),ExpressionSyntax> types=[];
            Dictionary<string,ExpressionSyntax> named=new(StringComparer.Ordinal);
            foreach (var item in pattern.Items.Nodes)
            {
                if (item.Key.Kind==SyntaxKind.DefaultPatternKeyExpression)
                {
                    if (fallback!=null) { error="duplicate default"; return false; }
                    fallback=item.Expr;
                    continue;
                }
                if (!nested && item.Key is IdentifierNameSyntax key && members.Any(m=>m.Name==key.Identifier.ValueText))
                {
                    if (!fields.TryAdd(key.Identifier.ValueText,item.Expr)) { error="duplicate field"; return false; }
                    continue;
                }
                if (nested && item.Key is IdentifierNameSyntax outer && scope.LookupTypedef(outer.Identifier.ValueText) is null) continue;
                var type=item.Key switch
                {
                    IntegerTypeSyntax atom when atom.Dimensions.Count==0 =>
                        ResolveDataType(atom,scope,null,new SourceManager()).Typespec,
                    IdentifierNameSyntax alias when scope.LookupTypedef(alias.Identifier.ValueText)
                        is {AliasKind:null} resolved => resolved.Typespec,
                    _=>null
                };
                if (UnwrapRefTypespec(type) is { ObjectType: UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec or UhdmObjectType.EnumTypespec } own)
                {
                    foreach (var member in members)
                        if (UnwrapRefTypespec(member.GetFieldRef("Typespec")) == own) named[member.Name]=item.Expr;
                    continue;
                }
                if (type==null || type.ObjectType is not (UhdmObjectType.ByteTypespec or
                    UhdmObjectType.ShortIntTypespec or UhdmObjectType.IntTypespec or
                    UhdmObjectType.LongIntTypespec or UhdmObjectType.IntegerTypespec))
                {
                    error="unknown field or unsupported type key";
                    return false;
                }
                types[(type.ObjectType,type.GetFieldBool("VpiSigned"))]=item.Expr;
            }
            foreach (var (name,value) in named) fields.TryAdd(name,value);
            foreach (var member in members)
                if (UnwrapRefTypespec(member.GetFieldRef("Typespec")) is { } ts &&
                    types.TryGetValue((ts.ObjectType,ts.GetFieldBool("VpiSigned")),out var value))
                    fields.TryAdd(member.Name,value);
            return true;
        }

        // Struct fields can have different widths. Bind named entries to
        // their declared positions before sizing each expression individually.
        private UhdmNode? PackedRecord(BinaryExpressionSyntax bin,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (bin.Right is not AssignmentPatternExpressionSyntax {Type:null} pattern ||
                bin.Left is not IdentifierNameSyntax id ||
                scope.LookupDecl(id.Identifier.ValueText) is not { } target || target.ObjectType==UhdmObjectType.ArrayVar ||
                // The items of a formal that is an array are elements, not members.
                scope.LookupArrayDims(id.Identifier.ValueText)!=null || sequenceFormals.Contains(target) || HoldsOpenArray(target) ||
                scope.LookupDeclType(id.Identifier.ValueText)?.Typespec is not
                    {ObjectType:UhdmObjectType.StructTypespec} layout || constantRecordLayouts.Contains(layout)) return null;
            var members=layout.GetFieldList("Members");
            if (members.Count==0 || members.Any(m=>UnwrapRefTypespec(m.GetFieldRef("Typespec"))?.ObjectType
                is not (UhdmObjectType.LogicTypespec or UhdmObjectType.BitTypespec or
                    UhdmObjectType.ByteTypespec or UhdmObjectType.ShortIntTypespec or
                    UhdmObjectType.IntTypespec or UhdmObjectType.LongIntTypespec or UhdmObjectType.IntegerTypespec))) return null;
            UhdmNode? Invalid(string detail)
            {
                AddError($"VFE_PACKED_RECORD {parent.File}:{parent.LineNo} {detail} for {id.Identifier.ValueText}");
                return null;
            }
            var values=new List<ExpressionSyntax>(members.Count);
            if (pattern.Pattern is StructuredAssignmentPatternSyntax named)
            {
                var fields=new Dictionary<string,ExpressionSyntax>(StringComparer.Ordinal);
                if (!BindAtomKeys(named,layout,scope,fields,out var fallback,out var error))
                    return Invalid(error!);
                foreach (var member in members)
                {
                    if (!fields.Remove(member.Name,out var value)) value=fallback;
                    if (value==null) return Invalid("missing "+member.Name);
                    values.Add(value);
                }
                if (fields.Count!=0) return Invalid("unknown "+fields.Keys.First());
            }
            else if (pattern.Pattern is SimpleAssignmentPatternSyntax positional)
            {
                if (!ExpandPatternItems(positional.Items.Nodes, scope, values, members.Count))
                    return Invalid("unsupported replication");
            }
            else if (pattern.Pattern is ReplicatedAssignmentPatternSyntax repeat &&
                     EvalConst(repeat.CountExpr,scope) is long count && count>0 && count<=members.Count &&
                     // SeparatedSyntaxList.Count includes comma tokens.
                     count*repeat.Items.Nodes.Count()==members.Count)
                for (int i=0;i<count;i++) values.AddRange(repeat.Items.Nodes);
            else return Invalid("unsupported replication");
            if (values.Count!=members.Count) return Invalid("field count mismatch");
            // A nested pattern needs the member's own aggregate type.
            if (values.Any(x=>x is AssignmentPatternExpressionSyntax)) return null;
            var entries=members.Select((m,i)=>(values[i],TypespecWidth(m.GetFieldRef("Typespec"))));
            return PatternOperands(pattern,entries,false,scope,parent,sm);
        }

        private bool ExpandPatternItems(IEnumerable<ExpressionSyntax> items, ScopeContext scope, List<ExpressionSyntax> dst, long maxItems)
        {
            foreach (var item in items)
            {
                if (item is MultipleConcatenationExpressionSyntax { OpenBrace.IsEmpty: true } mc)
                {
                    if (EvalConst(mc.Expression, scope) is not long rep || rep < 0 || dst.Count + rep > maxItems)
                        return false;
                    var inner = mc.Concatenation.Expressions.Nodes.ToArray();
                    if (dst.Count + rep * inner.Length > maxItems) return false;
                    for (long r = 0; r < rep; r++) dst.AddRange(inner);
                }
                else
                {
                    if (dst.Count + 1 > maxItems) return false;
                    dst.Add(item);
                }
            }
            return true;
        }

        // The declaration supplies the context for an untyped assignment pattern.
        // A concat without per-lane casts would give each unsized number 32 bits.
        private UhdmNode? PackedFields(BinaryExpressionSyntax bin,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (bin.Kind is not (SyntaxKind.AssignmentExpression or SyntaxKind.NonblockingAssignmentExpression) ||
                bin.Right is not AssignmentPatternExpressionSyntax {Type:null} root) return null;
            string? name=bin.Left switch
            {
                IdentifierNameSyntax id=>id.Identifier.ValueText,
                IdentifierSelectNameSyntax s when s.Selectors.Items.All(x=>x.Selector is BitSelectSyntax)
                    =>s.Identifier.ValueText,
                _=>null
            };
            if (name==null || scope.LookupDeclType(name) is not TypeInfo type ||
                type.VarKind is not (UhdmObjectType.LogicVar or UhdmObjectType.BitVar) ||
                !type.HasExplicitRange && type.PackedDims is not {Length:>0} || type.Width is <1 or >65536 ||
                type.Typespec?.ObjectType is UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec) return null;
            var decl=scope.LookupDecl(name);
            bool unpacked=decl?.ObjectType==UhdmObjectType.ArrayVar;
            // The items of a formal that is an array are elements, not bits.
            if (!unpacked && (scope.LookupArrayDims(name)!=null || decl is not null && (sequenceFormals.Contains(decl) || HoldsOpenArray(decl)))) return null;
            (long Left,long Right)[] axes=type.PackedDims ?? [(type.Left,type.Right)];
            int start=bin.Left is IdentifierSelectNameSyntax chosen ? chosen.Selectors.Count : 0;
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
                foreach (var (left,right) in axes.AsSpan(0,start)) width/=Math.Abs(left-right)+1;
            }
            int recordAxes=unpacked ? 0 : PackedRecordAxes(in type);

            bool Invalid(string reason)
            {
                AddError($"VFE_PACKED_PATTERN {decl?.File ?? parent.File}:{sm.GetLineNumber(bin.OperatorToken.Location)} {reason} for {name}");
                return false;
            }
            List<(ExpressionSyntax Value,long Width)> leaves=[];
            bool Visit(AssignmentPatternExpressionSyntax pattern,int depth,long bits)
            {
                if (recordAxes>0 && depth==recordAxes)
                {
                    List<PatternLeaf> fields=[];
                    if (!PlaceItems(pattern,type.ElemStructTs!,false,scope,fields)) return Invalid("unsupported struct pattern");
                    foreach (var field in fields) leaves.Add((field.Value,field.Width));
                    return true;
                }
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

                if (pattern.Pattern is StructuredAssignmentPatternSyntax entries)
                {
                    Dictionary<long,ExpressionSyntax> keyed=[];
                    ExpressionSyntax? fallback=null;
                    foreach (var item in entries.Items.Nodes)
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
                if (pattern.Pattern is SimpleAssignmentPatternSyntax positional)
                {
                    var expanded=new List<ExpressionSyntax>((int)count);
                    if (!ExpandPatternItems(positional.Items.Nodes, scope, expanded, count))
                        return Invalid("wrong item count");
                    group=expanded.ToArray();
                }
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
            return PatternOperands(root,leaves,unpacked,scope,parent,sm);
        }

        // Use the same cast semantics for packed vectors and record fields.
        private UhdmNode PatternOperands(AssignmentPatternExpressionSyntax root,
            IEnumerable<(ExpressionSyntax Value,long Width)> leaves,bool unpacked,
            ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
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
