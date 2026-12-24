using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Evaluate at the declaration, not in the scope of a later use.
        // Identity keys keep specializations and shadowed field names apart.
        private readonly Dictionary<UhdmNode,ConstBits> memberDefaults=new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode,ConstBits> recordDefaults=new(ReferenceEqualityComparer.Instance);

        private void BindRecordDefaults(StructUnionTypeSyntax syntax,UhdmNode record,ScopeContext scope,long width)
        {
            if (!syntax.Packed.IsEmpty || syntax.Kind!=SyntaxKind.StructType ||
                !syntax.Members.Items.Any(m=>m.Declarators.Nodes.Any(d=>d.Initializer!=null))) return;
            var members=record.GetFieldList("Members");
            var parts=new ConstBits[members.Count];
            int index=0;
            foreach (var group in syntax.Members.Items)
                foreach (var decl in group.Declarators.Nodes)
                {
                    var field=members[index];
                    var ts=UnwrapRefTypespec(field.GetFieldRef("Typespec"));
                    if (width is <1 or >65536 || decl.Dimensions.Count!=0 || ts==null ||
                        ts.ObjectType is not (UhdmObjectType.BitTypespec or UhdmObjectType.LogicTypespec or
                            UhdmObjectType.IntTypespec or UhdmObjectType.ByteTypespec or UhdmObjectType.ShortIntTypespec or
                            UhdmObjectType.LongIntTypespec or UhdmObjectType.IntegerTypespec))
                    {
                        AddError($"VFE_RECORD_DEFAULT {field.File}:{field.LineNo} expected an integral scalar or vector member {field.Name}");
                        return;
                    }
                    uint bits=(uint)TypespecWidth(ts);
                    bool signed=ts.GetFieldBool("VpiSigned");
                    if (decl.Initializer?.Expr is { } expr)
                    {
                        if (EvalConstBits(expr,scope,null,0,bits) is not ConstBits value)
                        {
                            AddError($"VFE_RECORD_DEFAULT {field.File}:{field.LineNo} expected a constant initializer for {field.Name}");
                            return;
                        }
                        parts[index]=CoerceParamBits(expr,value,(bits,signed));
                        memberDefaults[field]=parts[index];
                    }
                    else parts[index]=ConstBits.Zero(bits,signed); // two-state module storage
                    index++;
                }
            recordDefaults[record]=ConstBits.Concat(parts);
        }

        // Keep ordinary declaration initialization distinct from the
        // compatibility rule for omitted fields in a named constant.
        private UhdmNode? RecordInitialValue(TypeInfo type,DeclaratorSyntax decl,
            ScopeContext scope,UhdmNode target,SourceManager sm)
        {
            if (type.Typespec is not { } record || !recordDefaults.TryGetValue(record,out var value)) return null;
            if (decl.Initializer?.Expr is { } initializer)
            {
                if (initializer is not AssignmentPatternExpressionSyntax pattern ||
                    EvalConstStructByTs(record,pattern,scope,0) is not { } constant) return null;
                value=constant.Full;
            }
            var result=MakeBitsConst(value);
            result.Parent=target;
            SetLoc(result,decl,sm);
            return result;
        }
    }
}
