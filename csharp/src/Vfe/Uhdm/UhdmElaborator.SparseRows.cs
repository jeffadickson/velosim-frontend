using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // One sparse member per sparse owner. With no independent owner creation
        // or deletion, the distinct high words are exactly the live owners.
        private readonly Dictionary<UhdmNode,StructUnionTypeSyntax> sparseLayouts=new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<UhdmNode> sparseRows=new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode,(UhdmNode Map,UhdmNode Cursor)> activeRows=new(ReferenceEqualityComparer.Instance);

        private static bool UnsignedRowAxis(VariableDimensionSyntax axis) =>
            axis.Specifier is RangeDimensionSpecifierSyntax {Selector:BitSelectSyntax
                {Expr:IntegerTypeSyntax {Kind:SyntaxKind.IntType,Signing.Kind:TokenKind.UnsignedKeyword}}};

        private bool BindSparseRows(DeclaratorSyntax decl,UhdmNode map,TypeInfo element)
        {
            if (map.Parent?.ObjectType!=UhdmObjectType.ModuleInst || element.VarKind!=UhdmObjectType.IntVar ||
                decl.Dimensions.Count!=2 || !decl.Dimensions.Items.All(UnsignedRowAxis)) return false;
            var ts=db.Create(UhdmObjectType.LongIntTypespec);
            ts.Parent=map;
            var key=new TypeInfo {Typespec=ts,Width=64,IsTwoState=true,VarKind=UhdmObjectType.LongIntVar};
            SetAssociativeType(map,element,key,ts);
            sparseRows.Add(map);
            pairedKeys.Add(map,(32,32)); // Reject whole-row operations in ValidatePairedUses.
            return true;
        }

        // Both ordinary selections and a row seek use the same key conversion.
        // Never duplicate an expression with side effects in a loop header.
        private UhdmNode? SparseWord(ElementSelectSyntax index,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (index.Selector is not BitSelectSyntax bit) return null;
            if (bit.Expr is IdentifierNameSyntax id && scope.LookupDecl(id.Identifier.ValueText)?.ObjectType==UhdmObjectType.IntVar)
                return LowerExpr(bit.Expr,scope,parent,sm);
            if ((bit.Expr is LiteralExpressionSyntax {Kind:SyntaxKind.IntegerLiteralExpression} ||
                bit.Expr is IntegerVectorExpressionSyntax literal &&
                literal.Value.RawText.IndexOfAny(['x','X','z','Z','?'])<0) &&
                EvalConstBits(bit.Expr,scope,null) is { } value)
            {
                var part=MakeUIntConst(unchecked((uint)value.ToI64()),32,false);
                part.Parent=parent;
                return part;
            }
            return null;
        }

        private UhdmNode? SparseKey(IReadOnlyList<ElementSelectSyntax> indices,ScopeContext scope,
            UhdmNode parent,SourceManager sm)
        {
            if (indices.Count!=2) return null;
            var key=db.Create(UhdmObjectType.Operation);
            key.Parent=parent;
            key.SetInt("VpiOpType",UhdmVpi.VpiConcatOp);
            foreach (var index in indices)
            {
                if (SparseWord(index,scope,key,sm) is not { } part) return null;
                key.AddListRef("Operands",part);
            }
            return key;
        }

        private bool SparseLoop(ForeachLoopStatementSyntax fe,ScopeContext outer,ScopeContext loop,
            UhdmNode node,TypeInfo intType,string name,SourceManager sm)
        {
            if (sparseRows.Count==0) return false;
            var path=ColumnPath(fe.LoopList.ArrayName,outer);
            var map=path?.Field ?? LookupContainer(fe.LoopList.ArrayName,outer);
            if (map==null || !sparseRows.Contains(map)) return false;
            UhdmNode? start=null;
            if (path is {Outer.Length:1,Inner.Length:0} &&
                path.Outer[0].Selector is BitSelectSyntax {Expr:IdentifierNameSyntax owner} &&
                outer.LookupDecl(owner.Identifier.ValueText) is { } variable &&
                activeRows.TryGetValue(variable,out var row) && row.Map==map)
                start=row.Cursor;
            var selected=start==null && path is {Outer.Length:1,Inner.Length:0}
                ? SparseWord(path.Outer[0],outer,node,sm) : null;
            if (fe.LoopList.LoopVariables.Nodes.Count()!=1 ||
                fe.LoopList.LoopVariables.Nodes.First() is not IdentifierNameSyntax ||
                (path==null ? fe.LoopList.ArrayName is not IdentifierNameSyntax : start==null && selected==null))
            {
                AddError($"VFE_UNSUPPORTED_RECORD_MAP {node.File}:{node.LineNo} expected a single cursor and a simple int owner index");
                return true;
            }
            var valid=EmitSignalDecl(loop,node,"$row_valid",intType,false,null,true,sm);
            var cursor=EmitSignalDecl(loop,node,"$row_cursor",associativeKeys[map],false,null,true,sm);
            var ts=db.Create(UhdmObjectType.IntTypespec);
            ts.Parent=node;
            intType.Typespec=ts;
            intType.IsSigned=false;
            var index=EmitSignalDecl(loop,node,name,intType,false,null,true,sm);
            UhdmNode Read(UhdmNode signal)=>MakeRefObj(signal.Name,signal,node);
            UhdmNode Op(int kind,UhdmNode a,UhdmNode b)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.SetInt("VpiOpType",kind);
                a.Parent=b.Parent=op;
                op.AddListRef("Operands",a);
                op.AddListRef("Operands",b);
                return op;
            }
            UhdmNode High(UhdmNode key)=>Op(UhdmVpi.VpiRShiftOp,Read(key),MakeUIntConst(32));
            UhdmNode Write(UhdmNode target,UhdmNode rhs,UhdmNode parent)
            {
                var write=db.Create(UhdmObjectType.Assignment);
                write.Parent=parent;
                write.SetBool("VpiBlocking",true);
                write.SetRef("Lhs",MakeRefObj(target.Name,target,write));
                rhs.Parent=write;
                write.SetRef("Rhs",rhs);
                return write;
            }
            UhdmNode Query(string method)
            {
                var call=db.Create(UhdmObjectType.MethodFuncCall);
                SetLoc(call,fe,sm);
                call.SetString("VpiName",method);
                var prefix=MakeRefObj(map.Name,map,call);
                completePairAccess.Add(prefix);
                call.SetRef("Prefix",prefix);
                call.AddListRef("Tf_call_args",MakeRefObj(cursor.Name,cursor,call));
                return call;
            }

            // Outer next seeks strictly past the largest possible low word.
            // Inner traversal starts from the enclosing row's first real key
            // and stops before exposing any key belonging to another owner.
            void Init(UhdmNode assignment)
            {
                if (node.GetFieldRef("VpiForInitStmt")==null) node.SetRef("VpiForInitStmt",assignment);
                node.AddListRef("VpiForInitStmts",assignment);
            }
            var condition=Read(valid);
            if (path!=null)
            {
                if (start!=null)
                {
                    Init(Write(cursor,Read(start),node));
                    Init(Write(valid,MakeUIntConst(1),node));
                }
                else
                {
                    // Save the owner before binding the inner body. Seek to {owner,0}
                    // inclusively. Logical OR must skip next when zero is present.
                    start=EmitSignalDecl(loop,node,"$row_base",associativeKeys[map],false,null,true,sm);
                    Init(Write(start,Op(UhdmVpi.VpiConcatOp,selected!,MakeUIntConst(0,32,false)),node));
                    Init(Write(cursor,Read(start),node));
                    Init(Write(valid,Op(UhdmVpi.VpiLogOrOp,Query("exists"),Query("next")),node));
                }
                condition=Op(UhdmVpi.VpiLogAndOp,condition,Op(UhdmVpi.VpiEqOp,High(cursor),High(start)));
            }
            else
            {
                Init(Write(valid,Query("first"),node));
                node.AddListRef("VpiForIncStmts",Write(cursor,
                    Op(UhdmVpi.VpiBitOrOp,Read(cursor),MakeUIntConst(uint.MaxValue,64)),node));
            }
            condition.Parent=node;
            node.SetRef("VpiCondition",condition);
            var advance=Write(valid,Query("next"),node);
            node.AddListRef("VpiForIncStmts",advance);
            node.SetRef("VpiForIncStmt",advance);
            var body=db.Create(UhdmObjectType.Begin);
            body.Parent=node;
            node.SetRef("VpiStmt",body);
            body.AddListRef("Stmts",Write(index,start==null ? High(cursor) : Read(cursor),body));
            if (start==null) activeRows.Add(index,(map,cursor));
            try
            {
                if (LowerStmt(fe.Statement,loop,body,sm) is { } statement) body.AddListRef("Stmts",statement);
            }
            finally { activeRows.Remove(index); }
            return true;
        }
    }
}
