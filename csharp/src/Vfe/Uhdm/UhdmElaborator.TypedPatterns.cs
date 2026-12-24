using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Structure patterns whose type comes from an enclosing assignment, argument or
        // sequence. Without it named members would keep their order in the source.
        private readonly Dictionary<AssignmentPatternExpressionSyntax,UhdmNode> patternTypes=new(ReferenceEqualityComparer.Instance);

        private static UhdmNode? RecordOf(UhdmNode? type)
        {
            type=UnwrapRefTypespec(type);
            if (type?.ObjectType==UhdmObjectType.ArrayTypespec) type=UnwrapRefTypespec(type.GetFieldRef("Elem_typespec"));
            return type?.ObjectType==UhdmObjectType.StructTypespec ? type : null;
        }

        private static UhdmNode? ElementRecord(UhdmNode? array)
        {
            while (array?.ObjectType==UhdmObjectType.ArrayVar) array=array.GetFieldList("Variables").FirstOrDefault();
            return RecordOf(array?.GetFieldRef("Typespec"));
        }

        // Records the structure type of every element pattern below the given number of
        // unpacked levels. A conditional passes its context to both results.
        private void TypePatterns(ExpressionSyntax value,UhdmNode? record,int levels,SourceManager sm)
        {
            if (record is null) return;
            value=StripParens(value);
            if (value is ConditionalExpressionSyntax choice)
            {
                TypePatterns(choice.Left,record,levels,sm);
                TypePatterns(choice.Right,record,levels,sm);
                return;
            }
            if (levels==0)
            {
                if (value is AssignmentPatternExpressionSyntax {Type:null} pattern) patternTypes[pattern]=record;
                RejectConcatenation(value,record,sm);
                return;
            }
            IEnumerable<ExpressionSyntax> items=value switch
            {
                AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax list} => list.Items.Nodes,
                AssignmentPatternExpressionSyntax {Type:null,Pattern:ReplicatedAssignmentPatternSyntax repeat} => repeat.Items.Nodes,
                AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax keyed} => keyed.Items.Nodes.Select(item=>item.Expr),
                ConcatenationExpressionSyntax concat => concat.Expressions.Nodes,
                _ => [],
            };
            foreach (var item in items) TypePatterns(item,record,levels-1,sm);
        }

        // A concatenation is one packed or string value. Only an assignment pattern lists the members of an unpacked structure.
        private void RejectConcatenation(ExpressionSyntax value,UhdmNode? record,SourceManager sm)
        {
            if (StripParens(value) is ConcatenationExpressionSyntax concat && record is {ObjectType:UhdmObjectType.StructTypespec} && !record.GetFieldBool("VpiPacked"))
                AddError($"VFE_STRUCT_CONCATENATION {sm.GetFileName(concat.OpenBrace.Location)}:{sm.GetLineNumber(concat.OpenBrace.Location)} expected '{{...}} for an unpacked structure");
        }

        // The value of a queue or dynamic array. Each item of a pattern or an unpacked
        // concatenation stays one element, also when there is only one.
        private UhdmNode SequenceValue(ExpressionSyntax value,UhdmNode? record,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            TypePatterns(value,record,1,sm);
            return StripParens(value) switch
            {
                AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax} pattern => RowPattern(pattern,scope,parent,sm),
                ConcatenationExpressionSyntax concat => QueueValues(concat,scope,parent,sm),
                _ => AsSequence(value,()=>LowerExpr(value,scope,parent,sm)),
            };
        }

        // An actual argument in the context of its formal.
        private UhdmNode LowerActual(ExpressionSyntax value,UhdmNode formal,ScopeContext scope,UhdmNode call,
            SourceManager sm,Func<ExpressionSyntax,UhdmNode>? other)
        {
            var type=UnwrapRefTypespec(formal.GetFieldRef("Typespec"));
            var inner=StripParens(value);
            if (type?.ObjectType==UhdmObjectType.ArrayTypespec && RecordOf(type) is { } record)
            {
                if (sequenceFormals.Contains(formal) && inner is AssignmentPatternExpressionSyntax or ConcatenationExpressionSyntax or ConditionalExpressionSyntax)
                    return SequenceValue(inner,record,scope,call,sm);
                TypePatterns(inner,record,Math.Max(1,type.GetFieldList("Ranges").Count),sm);
            }
            else if (inner is AssignmentPatternExpressionSyntax {Type:null} or ConditionalExpressionSyntax && RecordOf(type) is not null)
                return LowerTyped(value,type,scope,call,sm);
            if (other!=null && sequenceFormals.Contains(formal)) return AsSequence(value,()=>other(value));
            return other!=null ? other(value) : LowerTyped(value,formal.GetFieldRef("Typespec"),scope,call,sm);
        }

        // A structure that holds strings, handles or sequences has no packed image. The
        // reader stores one operand for each member, in declaration order.
        private UhdmNode? MixedRecordPattern(AssignmentPatternExpressionSyntax pattern,UhdmNode record,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            var members=record.GetFieldList("Members");
            var values=new ExpressionSyntax?[members.Count];
            if (pattern.Pattern is SimpleAssignmentPatternSyntax list)
            {
                values=[.. list.Items.Nodes];
                if (values.Length!=members.Count) return null;
            }
            else if (pattern.Pattern is StructuredAssignmentPatternSyntax keyed)
            {
                AssignmentPatternItemSyntax? fallback=null;
                foreach (var item in keyed.Items.Nodes)
                {
                    if (item.Key.Kind==SyntaxKind.DefaultPatternKeyExpression) { fallback=item; continue; }
                    int index=item.Key is IdentifierNameSyntax key ? IndexOf(key.Identifier.ValueText) : -1;
                    if (index<0 || values[index]!=null) return null;
                    values[index]=item.Expr;
                }
                for (int i=0;i<values.Length;i++)
                {
                    if (values[i]!=null) continue;
                    if (fallback==null)
                    {
                        AddError($"VFE_STRUCT_PATTERN {parent.File}:{parent.LineNo} no value for member {members[i].Name}");
                        return null;
                    }
                    // A default reaches the members of a nested structure.
                    values[i]=RecordOf(members[i].GetFieldRef("Typespec")) is not null && StripParens(fallback.Expr) is not AssignmentPatternExpressionSyntax
                        ? new AssignmentPatternExpressionSyntax(null,new StructuredAssignmentPatternSyntax(keyed.OpenBrace,
                            new SeparatedSyntaxList<AssignmentPatternItemSyntax>([fallback]),keyed.CloseBrace)) : fallback.Expr;
                }
            }
            else return null;

            var result=db.Create(UhdmObjectType.Operation);
            result.Parent=parent;
            SetLoc(result,pattern,sm);
            result.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
            for (int i=0;i<values.Length;i++)
            {
                var type=UnwrapRefTypespec(members[i].GetFieldRef("Typespec"));
                bool nested=type?.ObjectType==UhdmObjectType.StructTypespec && !type.GetFieldBool("VpiPacked");
                result.AddListRef("Operands",nested && StripParens(values[i]!) is AssignmentPatternExpressionSyntax {Type:null} inner &&
                    MixedRecordPattern(inner,type!,scope,result,sm) is { } item ? item :
                    type?.ObjectType==UhdmObjectType.ArrayTypespec && StripParens(values[i]!) is AssignmentPatternExpressionSyntax row &&
                    MixedArrayPattern(row,type,0,scope,result,sm) is { } elements ? elements :
                    type?.ObjectType==UhdmObjectType.StructTypespec ? LowerTyped(values[i]!,type,scope,result,sm) : LowerExpr(values[i]!,scope,result,sm));
            }
            return result;

            int IndexOf(string name)
            {
                for (int i=0;i<members.Count;i++)
                    if (members[i].Name==name) return i;
                return -1;
            }
        }
    }
}
