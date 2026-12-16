using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Never infer an associative key from the element type. The two
        // domains have independent widths, representations and signedness.
        private readonly Dictionary<UhdmNode,TypeInfo> associativeKeys=new(ReferenceEqualityComparer.Instance);

        private bool BindAssociativeKey(VariableDimensionSyntax dim,ScopeContext scope,UhdmNode array,
            TypeInfo element,SourceManager sm)
        {
            if (dim.Specifier is not RangeDimensionSpecifierSyntax {Selector:BitSelectSyntax bit}) return false;
            TypeInfo? key=null;
            if (bit.Expr.Kind==SyntaxKind.StringType)
            {
                var ts=db.Create(UhdmObjectType.StringTypespec);
                ts.Parent=array;
                key=new TypeInfo {Typespec=ts,Width=64,IsTwoState=true,VarKind=UhdmObjectType.StringVar};
            }
            else if (bit.Expr is IntegerTypeSyntax integral)
            {
                if (integral.Dimensions.Items.Any(d=>EvalDimRange(d,scope,false)==null)) return false;
                key=ResolveDataType(integral,scope,array,sm);
            }
            else if (bit.Expr is IdentifierNameSyntax id)
            {
                // A constant declaration shadows an outer type alias.
                if (EvalConst(id,scope)!=null) return false;
                key=scope.LookupTypedef(id.Identifier.ValueText);
            }
            else if (bit.Expr is NamedTypeSyntax named)
                key=scope.LookupTypedef(ExtractNameText(named.Name));
            if (key is not {Typespec:{ } index} k || k.Width<1) return false;
            if (k.VarKind is UhdmObjectType.StructVar or UhdmObjectType.UnionVar)
            {
                if (!index.GetFieldBool("VpiPacked") || k.IsSigned) return false;
            }
            else if (k.VarKind is not (UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or
                UhdmObjectType.ShortIntVar or UhdmObjectType.LongIntVar or UhdmObjectType.ByteVar or
                UhdmObjectType.BitVar or UhdmObjectType.LogicVar or UhdmObjectType.EnumVar or
                UhdmObjectType.StringVar)) return false;
            SetAssociativeType(array,element,k,index);
            return true;
        }

        private void SetAssociativeType(UhdmNode array,TypeInfo element,TypeInfo k,UhdmNode index)
        {
            var category=k.VarKind==UhdmObjectType.StringVar ? "string" : "int";
            array.SetString("VpiDecompile",category);
            var tspec=db.Create(UhdmObjectType.ArrayTypespec);
            tspec.Parent=array;
            tspec.SetString("VpiName","assoc_"+category);
            tspec.SetInt("VpiArrayType",UhdmVpi.VpiAssocArray);
            tspec.SetRef("Index_typespec",WrapRefTypespec(index,tspec));
            if (element.Typespec!=null)
                tspec.SetRef("Elem_typespec",WrapRefTypespec(element.Typespec,tspec));
            array.SetRef("Typespec",WrapRefTypespec(tspec,array));
            associativeKeys.Add(array,k);
        }

        // Emit for(valid=map.first(key); valid; valid=map.next(key)).
        // The increment remains on the loop so continue advances the cursor.
        private bool AssociativeLoop(ForeachLoopStatementSyntax fe,ScopeContext outer,ScopeContext loop,
            UhdmNode node,TypeInfo intType,string name,SourceManager sm)
        {
            List<string> parts=[];
            if (!CollectDottedParts(fe.LoopList.ArrayName,parts) || parts.Count==0) return false;
            var map=outer.LookupDecl(parts[0]);
            foreach (var part in parts.Skip(1))
            {
                if (map?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn") is not { } cls ||
                    !classEnvironments.TryGetValue(cls,out var environment)) return false;
                map=environment.LookupDecl(part);
            }
            if (map==null || !associativeKeys.TryGetValue(map,out var keyType)) return false;
            if (fe.LoopList.LoopVariables.Count!=1 || fe.LoopList.LoopVariables.FirstNode is not IdentifierNameSyntax cursor)
            {
                AddError($"VFE_UNSUPPORTED_FOREACH {node.File}:{node.LineNo} expected one associative cursor");
                return true;
            }
            var key=EmitSignalDecl(loop,node,name,keyType,false,null,true,sm);
            SetLoc(key,cursor,sm);
            var valid=EmitSignalDecl(loop,node,"$foreach_valid",intType,false,null,true,sm);
            UhdmNode Advance(string method)
            {
                var assign=db.Create(UhdmObjectType.Assignment);
                assign.Parent=node;
                assign.SetBool("VpiBlocking",true);
                assign.SetRef("Lhs",MakeRefObj(valid.Name,valid,assign));
                var call=db.Create(UhdmObjectType.MethodFuncCall);
                call.Parent=assign;
                SetLoc(call,fe,sm);
                call.SetString("VpiName",method);
                call.SetRef("Prefix",LowerExpr(fe.LoopList.ArrayName,outer,call,sm));
                call.AddListRef("Tf_call_args",MakeRefObj(name,key,call));
                assign.SetRef("Rhs",call);
                return assign;
            }
            var first=Advance("first");
            var next=Advance("next");
            node.AddListRef("VpiForInitStmts",first);
            node.SetRef("VpiForInitStmt",first);
            node.SetRef("VpiCondition",MakeRefObj(valid.Name,valid,node));
            node.AddListRef("VpiForIncStmts",next);
            node.SetRef("VpiForIncStmt",next);
            if (LowerStmt(fe.Statement,loop,node,sm) is { } body) node.SetRef("VpiStmt",body);
            return true;
        }
    }
}
