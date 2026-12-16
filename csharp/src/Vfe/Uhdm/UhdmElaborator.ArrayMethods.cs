using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // A method's argument names its iterator. It is not a value argument.
        // Parent identity is the reader's binding contract, even after packing.
        private UhdmNode? ProjectedMethod(ArrayOrRandomizeMethodExpressionSyntax aw, ScopeContext scope,
            UhdmNode owner, SourceManager sm, bool task)
        {
            if (aw.Constraints!=null) return null; // randomize with { ... }
            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            SetLoc(call,aw,sm);
            UhdmNode Reject(string reason)
            {
                AddError($"VFE_UNSUPPORTED_ARRAY_METHOD {call.File}:{call.LineNo} {reason}");
                return call;
            }
            var inv=aw.Method as InvocationExpressionSyntax;
            if ((inv?.Left ?? aw.Method) is not MemberAccessExpressionSyntax method ||
                method.Left is not IdentifierNameSyntax source ||
                scope.LookupDecl(source.Identifier.ValueText) is not {ObjectType:UhdmObjectType.ArrayVar} array ||
                scope.LookupDeclType(source.Identifier.ValueText) is not TypeInfo element ||
                array.GetFieldList("Variables").FirstOrDefault()?.ObjectType==UhdmObjectType.ArrayVar)
                return Reject("expected a one-dimensional array receiver");
            var name=method.Name.ValueText;
            if (task ? name is not ("sort" or "rsort") :
                name is not ("find" or "find_index" or "find_first" or "find_last" or "find_first_index" or
                    "find_last_index" or "unique" or "unique_index" or "min" or "max" or "map" or
                    "sum" or "product" or "and" or "or" or "xor"))
                return Reject($"unsupported use of {name} with a projection");
            if (inv?.Attributes.Count>0 || aw.Args?.Expressions.Count!=1 ||
                aw.Args.Expressions.FirstNode is not { } predicate)
                return Reject($"{name} expects one with expression");
            string iterator="item";
            if (inv?.Arguments?.Parameters.Count>0)
            {
                if (inv.Arguments.Parameters.Count!=1 ||
                    inv.Arguments.Parameters.FirstNode is not OrderedArgumentSyntax arg ||
                    UnwrapPropExpr(arg.Expr) is not IdentifierNameSyntax symbol)
                    return Reject($"{name} expects one iterator name");
                iterator=symbol.Identifier.ValueText;
            }

            static bool Integral(TypeInfo t)=>t.Width is >=1 and <=64 &&
                t.VarKind is UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or UhdmObjectType.LongIntVar or
                    UhdmObjectType.ShortIntVar or UhdmObjectType.ByteVar or UhdmObjectType.LogicVar or UhdmObjectType.BitVar;
            var key=new TypeInfo {Width=32,IsSigned=true,IsTwoState=true,VarKind=UhdmObjectType.IntVar};
            if (!IsSequence(array))
            {
                if (task || !associativeKeys.TryGetValue(array,out key) || !Integral(key) || key.Width>32)
                    return Reject($"{name} requires a sequence or a supported integral key");
            }
            else if (array.GetFieldInt("VpiArrayType")==UhdmVpi.VpiStaticArray &&
                scope.LookupArrayDims(source.Identifier.ValueText) is not {Dims:[{Left:0,Right:>=0}]})
                return Reject($"{name} requires a zero-based ascending dimension");
            bool strings=element.VarKind==UhdmObjectType.StringVar;
            if (strings ? !IsSequence(array) || name is not ("find_index" or "find_first_index" or "find_last_index")
                        : !Integral(element))
                return Reject($"unsupported {name} element type");

            call.SetString("VpiName",name);
            call.SetRef("Prefix",LowerExpr(method.Left,scope,call,sm));
            var value=CreateVarNode(element,iterator,call);
            var position=CreateVarNode(key,iterator+".index",call);
            value.SetBool("VpiAutomatic",true);
            position.SetBool("VpiAutomatic",true);
            SetLoc(value,aw,sm);
            SetLoc(position,aw,sm);
            bool IsIterator(ExpressionSyntax e)=>e is IdentifierNameSyntax id && id.Identifier.ValueText==iterator;
            bool Index(ExpressionSyntax e)=>e switch
            {
                ScopedNameSyntax {Right:IdentifierNameSyntax part} path => path.Separator.Kind==TokenKind.Dot &&
                    IsIterator(path.Left) && part.Identifier.ValueText=="index",
                MemberAccessExpressionSyntax m => IsIterator(m.Left) && m.Name.ValueText=="index",
                _ => false
            };
            // Only pure expressions can be evaluated repeatedly in sort comparisons.
            // Keep captured scalars in their lexical scope, outside the iterator.
            UhdmNode? Bind(ExpressionSyntax e,UhdmNode parent,int depth)
            {
                if (depth>40) return null;
                e=UnwrapIterator(e);
                var local=IsIterator(e) ? value : !task && (Index(e) ||
                    e is InvocationExpressionSyntax ix && ix.Attributes.Count==0 &&
                    ix.Arguments?.Parameters.Count==0 && Index(ix.Left)) ? position : null;
                if (local!=null)
                {
                    var reference=MakeRefObj(local.Name,local,parent);
                    SetLoc(reference,e,sm);
                    return reference;
                }
                if (e is IdentifierNameSyntax id &&
                    scope.LookupDecl(id.Identifier.ValueText) is {ObjectType:not UhdmObjectType.ArrayVar} &&
                    scope.LookupDeclType(id.Identifier.ValueText) is TypeInfo scalar && Integral(scalar) ||
                    e is LiteralExpressionSyntax {Kind:SyntaxKind.IntegerLiteralExpression} or IntegerVectorExpressionSyntax ||
                    strings && e.Kind==SyntaxKind.StringLiteralExpression)
                    return LowerExpr(e,scope,parent,sm);
                if (e is not BinaryExpressionSyntax b || b.Attributes.Count!=0 || BinaryVpiOp(b.Kind)==0) return null;
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=parent;
                SetLoc(op,b,sm);
                op.SetInt("VpiOpType",BinaryVpiOp(b.Kind));
                if (Bind(b.Left,op,depth+1) is not { } left || Bind(b.Right,op,depth+1) is not { } right) return null;
                op.AddListRef("Operands",left);
                op.AddListRef("Operands",right);
                return op;
            }
            if (strings && !(UnwrapIterator(predicate) is BinaryExpressionSyntax
                {Kind:SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression} cmp &&
                (IsIterator(cmp.Left) && cmp.Right.Kind==SyntaxKind.StringLiteralExpression ||
                 IsIterator(cmp.Right) && cmp.Left.Kind==SyntaxKind.StringLiteralExpression)))
                return Reject("expected string iterator comparison with a literal");
            if (Bind(predicate,call,0) is not { } projection)
                return Reject($"unsupported {name} expression for iterator {iterator}");
            call.SetRef("With",projection);
            return call;
        }
    }
}
