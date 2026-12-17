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
            // A plain longint map has no owner axis. Mark only this projection
            // so the reader can validate the two independent query domains.
            var shape=db.Create(UhdmObjectType.Attribute);
            shape.Parent=map;
            shape.SetString("VpiName","vfe.sparse_rows.1");
            shape.SetString("VpiValue","32,32");
            map.AddListRef("Attributes",shape);
            sparseRows.Add(map);
            pairedKeys.Add(map,(32,32)); // Reject whole-row operations in ValidatePairedUses.
            return true;
        }

        // Both ordinary selections and a row seek use the same key conversion.
        // Never duplicate an expression with side effects in a loop header.
        private UhdmNode? SparseWord(ElementSelectSyntax index,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            return index.Selector is BitSelectSyntax bit ? SparseWord(bit.Expr,scope,parent,sm) : null;
        }

        private UhdmNode? SparseWord(ExpressionSyntax expr,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (expr is IdentifierNameSyntax id && scope.LookupDecl(id.Identifier.ValueText)?.ObjectType==UhdmObjectType.IntVar)
                return LowerExpr(expr,scope,parent,sm);
            if ((expr is LiteralExpressionSyntax {Kind:SyntaxKind.IntegerLiteralExpression} ||
                expr is IntegerVectorExpressionSyntax literal &&
                literal.Value.RawText.IndexOfAny(['x','X','z','Z','?'])<0) &&
                EvalConstBits(expr,scope,null) is { } value)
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

        // A row and its owner share one physical map, but count different
        // objects. Preserve the queried axis explicitly. An older consumer
        // must reject this operation instead of counting flattened cells.
        private UhdmNode? SparseQuery(ExpressionSyntax expr,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (sparseRows.Count==0) return null;
            var invocation=expr as InvocationExpressionSyntax;
            if ((invocation?.Left ?? expr) is not MemberAccessExpressionSyntax method ||
                method.Name.ValueText is not ("size" or "num" or "exists" or "first" or "last" or "next" or "prev")) return null;
            var path=ColumnPath(method.Left,scope);
            var map=path?.Field ?? (method.Left is IdentifierNameSyntax root ? scope.LookupDecl(root.Identifier.ValueText) : null);
            if (map==null || !sparseRows.Contains(map)) return null;

            var call=db.Create(UhdmObjectType.MethodFuncCall);
            SetLoc(call,expr,sm);
            call.Parent=parent;
            UhdmNode Reject()
            {
                AddError($"VFE_UNSUPPORTED_RECORD_MAP {call.File}:{call.LineNo} {method.Name.ValueText} requires a simple int owner and the declared number of keys");
                return call;
            }
            bool exists=method.Name.ValueText=="exists";
            bool step=method.Name.ValueText is "first" or "last" or "next" or "prev";
            var args=invocation?.Arguments?.Parameters;
            if ((args?.Count ?? 0)!=(exists || step ? 1 : 0) || invocation?.Attributes.Count>0) return Reject();
            if (path!=null)
            {
                if (path is not {Outer.Length:1,Inner.Length:0} ||
                    SparseWord(path.Outer[0],scope,call,sm) is not { } owner) return Reject();
                call.AddListRef("Tf_call_args",owner);
            }
            if (step)
            {
                // Keep the caller's lvalue. The backend publishes a replacement
                // only when the search finds a key in this particular domain.
                if (invocation?.Arguments?.Parameters.FirstNode is not OrderedArgumentSyntax actual ||
                    UnwrapPropExpr(actual.Expr) is not IdentifierNameSyntax id ||
                    scope.LookupDecl(id.Identifier.ValueText) is not {ObjectType:UhdmObjectType.IntVar} variable ||
                    variable.GetFieldBool("VpiSigned") || variable.GetFieldBool("VpiConstantVariable"))
                {
                    AddError($"VFE_UNSUPPORTED_RECORD_MAP {call.File}:{call.LineNo} {method.Name.ValueText} requires a writable int unsigned cursor");
                    return call;
                }
                call.AddListRef("Tf_call_args",MakeRefObj(variable.Name,variable,call));
            }
            else if (exists)
            {
                if (invocation?.Arguments?.Parameters.FirstNode is not OrderedArgumentSyntax argument ||
                    UnwrapPropExpr(argument.Expr) is not { } key ||
                    SparseWord(key,scope,call,sm) is not { } word) return Reject();
                call.AddListRef("Tf_call_args",word);
            }
            var prefix=MakeRefObj(map.Name,map,call);
            completePairAccess.Add(prefix);
            call.SetRef("Prefix",prefix);
            call.SetString("VpiName","vfe.sparse.1."+(path==null ? "owners" : "cells")+(step ? "."+method.Name.ValueText : exists ? ".exists" : ".count"));
            return call;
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
