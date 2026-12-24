using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    // A string parameter is a sequence of variable-length values. Keep
    // string leaves out of the integer constant evaluator and its width caps.
    private sealed record TextArray(ArrayDim Axis,string[] Values);

    private sealed partial class Impl
    {
        private bool BindTextArray(ParameterDeclarationSyntax pd,DeclaratorSyntax decl,ExpressionSyntax? actual,
            ScopeContext? caller,ScopeContext target,SourceManager sm)
        {
            if (pd.Type.Kind!=SyntaxKind.StringType || decl.Dimensions.Count!=1) return false;
            string name=decl.Name.ValueText;
            bool Invalid(string message)
            {
                AddError($"VFE_ARRAY_ACTUAL {target.ScopeNode?.File}:{sm.GetLineNumber(decl.Name.Location)} {target.HierPath}.{name} {message}");
                return true;
            }
            var source=actual==null ? target : caller;
            if (source==null || EvalDimRange(decl.Dimensions[0],target,false) is not { } range ||
                Math.Abs((decimal)range.Left-range.Right)>=131072)
                return Invalid("expected a fixed string array");
            int count=(int)Math.Abs(range.Left-range.Right)+1;
            var axis=new ArrayDim(range.Left,range.Right,Math.Min(range.Left,range.Right),count,1);
            var expr=actual ?? decl.Initializer?.Expr;
            string[] values;
            if (expr is IdentifierNameSyntax id && source.LookupTextArray(id.Identifier.ValueText) is { } array)
            {
                if (array.Values.Length!=count) return Invalid("string extent mismatch");
                values=(string[])array.Values.Clone();
            }
            else if (expr is AssignmentPatternExpressionSyntax {Type:null} pattern)
            {
                var slots=new ExpressionSyntax?[count];
                if (pattern.Pattern is SimpleAssignmentPatternSyntax seq)
                {
                    var items=seq.Items.Nodes.ToArray();
                    if (items.Length!=count) return Invalid("string pattern count mismatch");
                    items.CopyTo(slots,0);
                }
                else if (pattern.Pattern is ReplicatedAssignmentPatternSyntax repeated)
                {
                    var items=repeated.Items.Nodes.ToArray();
                    if (EvalConst(repeated.CountExpr,source) is not long times || times<1 || times>count || times*items.Length!=count)
                        return Invalid("string pattern count mismatch");
                    for (int i=0;i<count;i++) slots[i]=items[i%items.Length];
                }
                else if (pattern.Pattern is StructuredAssignmentPatternSyntax keyed)
                {
                    ExpressionSyntax? fallback=null;
                    foreach (var item in keyed.Items.Nodes)
                    {
                        if (item.Key.Kind==SyntaxKind.DefaultPatternKeyExpression) fallback=item.Expr;
                        else if (EvalConst(item.Key,source) is long key && key>=axis.Low && key<=Math.Max(axis.Left,axis.Right))
                            slots[Math.Abs(key-axis.Left)]=item.Expr;
                        else return Invalid("nonconstant or out-of-range string index");
                    }
                    for (int i=0;i<count;i++) slots[i]??=fallback;
                }
                values=new string[count];
                for (int i=0;i<count;i++)
                {
                    if (slots[i] is not { } item || EvalConstString(item,source) is not string text) return Invalid("expected constant string element");
                    values[i]=text;
                }
            }
            else return Invalid("expected a string parameter array or assignment pattern");
            target.TextArrays[name]=new TextArray(axis,values);
            return true;
        }

        private UhdmNode? SelectTextArray(TextArray array,IReadOnlyList<ElementSelectSyntax> sels,
            SyntaxNode location,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (sels.Count!=1 || sels[0].Selector is not BitSelectSyntax index) return null;
            UhdmNode Literal(string value)
            {
                var node=db.Create(UhdmObjectType.Constant);
                node.Parent=parent;
                SetLoc(node,location,sm);
                node.SetInt("VpiConstType",UhdmVpi.VpiStringConst);
                node.SetString("VpiValue","STRING:"+value);
                var type=db.Create(UhdmObjectType.StringTypespec);
                type.Parent=node;
                node.SetRef("Typespec",WrapRefTypespec(type,node));
                return node;
            }

            var d=array.Axis;
            if (EvalConst(index.Expr,scope) is long slot)
            {
                if (slot<d.Low || slot>Math.Max(d.Left,d.Right)) return Literal("");
                return Literal(array.Values[(int)Math.Abs(slot-d.Left)]);
            }
            // A repeated impure expression would change program behavior.
            // Bound the mux and only duplicate a simple read. Invalid indices
            // return the default string, including for singleton arrays.
            if (array.Values.Length>1024 || index.Expr is not IdentifierNameSyntax ||
                d.Low<int.MinValue || Math.Max(d.Left,d.Right)>int.MaxValue)
            {
                var bad=db.Create(UhdmObjectType.UnsupportedExpr);
                SetLoc(bad,location,sm);
                AddError($"VFE_TEXT_ARRAY_INDEX {bad.File}:{bad.LineNo} expected a simple index on at most 1024 elements");
                return bad;
            }
            var result=Literal("");
            for (int i=array.Values.Length-1;i>=0;i--)
            {
                long key=d.Left<=d.Right ? d.Left+i : d.Left-i;
                var mux=db.Create(UhdmObjectType.Operation);
                mux.Parent=parent;
                SetLoc(mux,location,sm);
                mux.SetInt("VpiOpType",UhdmVpi.VpiConditionOp);
                var test=db.Create(UhdmObjectType.Operation);
                test.Parent=mux;
                test.SetInt("VpiOpType",UhdmVpi.VpiEqOp);
                test.AddListRef("Operands",LowerExpr(index.Expr,scope,test,sm));
                var literalIndex=MakeUIntConst(key,32,true);
                literalIndex.Parent=test;
                test.AddListRef("Operands",literalIndex);
                var item=Literal(array.Values[i]);
                item.Parent=mux;
                result.Parent=mux;
                mux.AddListRef("Operands",test);
                mux.AddListRef("Operands",item);
                mux.AddListRef("Operands",result);
                result=mux;
            }
            return result;
        }
    }
}
