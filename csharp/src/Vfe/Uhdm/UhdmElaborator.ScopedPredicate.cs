using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // A declaration can be inherited by both instances. Retain the
        // instance separately, even when both roots resolve to one definition.
        private readonly Dictionary<UhdmNode,ScopeContext> classEnvironments=new(ReferenceEqualityComparer.Instance);

        private UhdmNode? ScopedPredicate(ExpressionSyntax receiver, ConstraintBlockSyntax body,
            ScopeContext scope,UhdmNode owner,SourceManager sm,bool task)
        {
            if (body.Items.Count!=1 || !HasCallerInstance(scope) ||
                receiver is not IdentifierNameSyntax instance ||
                scope.LookupDecl(instance.Identifier.ValueText)?.GetFieldRef("Typespec")?
                    .GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn") is not { } cls ||
                !classEnvironments.TryGetValue(cls,out var target)) return null;
            var caller=scope;
            while (caller!=null && caller.ScopeNode?.ObjectType!=UhdmObjectType.ClassDefn) caller=caller.Parent;
            if (caller?.ScopeNode==null) return null;
            var row=body.Items[0];
            var loop=row as LoopConstraintSyntax;
            if (loop!=null) row=loop.Constraints;
            if (row is not ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax b} term ||
                !term.Soft.IsEmpty || b.Attributes.Count!=0 || b.Kind!=SyntaxKind.EqualityExpression) return null;
            // Simple field/decimal and int capture contracts remain canonical.
            if (loop==null && b.Left is IdentifierNameSyntax lhs &&
                target.LookupDecl(lhs.Identifier.ValueText)?.ObjectType==UhdmObjectType.IntVar &&
                (DecimalArgument(b.Right)!=null ||
                 b.Right is IdentifierNameSyntax plain && scope.LookupParam(plain.Identifier.ValueText)==null ||
                 b.Right is ScopedNameSyntax {Left.Kind:SyntaxKind.LocalScope,Right:IdentifierNameSyntax})) return null;

            // Delayed emitters avoid publishing orphan expressions when a
            // lookup fails and the next supported contract is attempted.
            Func<UhdmNode,UhdmNode>? Bind(ExpressionSyntax e,int depth=0)
            {
                if (depth>16) return null;
                if (DecimalArgument(e)!=null) return parent=>LowerExpr(e,scope,parent,sm);
                string? member=null;
                var root=e;
                if (root is MemberAccessExpressionSyntax access)
                {
                    member=access.Name.ValueText;
                    root=access.Left;
                }
                else if (root is ScopedNameSyntax {Right:IdentifierNameSyntax leaf} path &&
                    path.Separator.Kind==TokenKind.Dot)
                {
                    member=leaf.Identifier.ValueText;
                    root=path.Left;
                }
                if (root is ParenthesizedExpressionSyntax parens) root=parens.Expression;
                var inv=root as InvocationExpressionSyntax;
                if (inv!=null) root=inv.Left;
                bool local=false;
                if (root is ScopedNameSyntax qualifier && qualifier.Left.Kind==SyntaxKind.LocalScope &&
                    qualifier.Separator.Kind==TokenKind.DoubleColon)
                {
                    local=true;
                    root=qualifier.Right;
                }
                if (root is not IdentifierNameSyntax id) return null;
                string name=id.Identifier.ValueText;
                var env=local ? scope : target;
                var decl=env.LookupDecl(name);
                var method=env.LookupFunction(name);
                var label=env.LookupEnum(name);
                if (!local && decl==null && method==null && label==null &&
                    scope.LookupParam(name)!=null && member==null && inv==null)
                    return parent=>LowerExpr(id,scope,parent,sm);
                if (!local && decl==null && method==null && label==null)
                {
                    local=true;
                    label=scope.LookupEnum(name);
                }
                var symbol=decl ?? method ?? label?.Node;
                if (symbol==null || (decl!=null && decl.Parent?.ObjectType!=UhdmObjectType.ClassDefn) ||
                    (inv!=null && (method==null || inv.Attributes.Count!=0))) return null;
                List<Func<UhdmNode,UhdmNode>> args=[];
                if (inv?.Arguments!=null)
                    foreach (var arg in inv.Arguments.Parameters.Nodes)
                    {
                        if (arg is not OrderedArgumentSyntax ordered || UnwrapPropExpr(ordered.Expr) is not { } expr ||
                            Bind(expr,depth+1) is not { } emit) return null;
                        args.Add(emit);
                    }
                return parent=>
                {
                    var path=db.Create(UhdmObjectType.HierPath);
                    path.Parent=parent;
                    SetLoc(path,e,sm);
                    path.AddListRef("Path_elems",MakeRefObj(local ? "local" : "this",local ? caller.ScopeNode : cls,path));
                    if (method!=null)
                    {
                        var call=db.Create(UhdmObjectType.MethodFuncCall);
                        call.Parent=path;
                        SetLoc(call,id,sm);
                        call.SetString("VpiName",name);
                        call.SetRef("Function",method);
                        foreach (var emit in args) call.AddListRef("Tf_call_args",emit(call));
                        path.AddListRef("Path_elems",call);
                    }
                    else path.AddListRef("Path_elems",MakeRefObj(name,symbol,path));
                    if (member!=null) path.AddListRef("Path_elems",MakeRefObj(member,null,path));
                    return path;
                };
            }
            var left=Bind(b.Left);
            var right=loop==null ? Bind(b.Right) : null;
            if (left==null || (loop==null && right==null)) return null;
            var queue=loop==null ? null : Bind(loop.LoopList.ArrayName);
            if (loop!=null && (queue==null || loop.LoopList.LoopVariables.Count!=1 ||
                loop.LoopList.LoopVariables.FirstNode is not IdentifierNameSyntax iter ||
                b.Right is not IdentifierNameSyntax use || iter.Identifier.ValueText!=use.Identifier.ValueText)) return null;

            var draw=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            draw.Parent=owner;
            SetLoc(draw,receiver,sm);
            draw.SetString("VpiName","randomize");
            draw.SetRef("Prefix",LowerExpr(receiver,scope,draw,sm));
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=draw;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            draw.SetRef("With",block);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.scoped_equality.1");
            block.AddListRef("Attributes",tag);
            var op=db.Create(UhdmObjectType.Operation);
            SetLoc(op,b,sm);
            op.SetInt("VpiOpType",UhdmVpi.VpiEqOp);
            op.AddListRef("Operands",left(op));
            if (loop==null)
            {
                op.Parent=block;
                op.AddListRef("Operands",right!(op));
                block.AddListRef("Constraint_items",op);
            }
            else
            {
                var each=db.Create(UhdmObjectType.ConstrForeach);
                each.Parent=block;
                SetLoc(each,loop,sm);
                each.SetRef("Variable",queue!(each));
                var ix=db.Create(UhdmObjectType.IntVar);
                ix.Parent=each;
                ix.SetString("VpiName",((IdentifierNameSyntax)b.Right).Identifier.ValueText);
                ix.SetInt("VpiSize",32);
                ix.SetBool("VpiSigned",true);
                each.AddListRef("VpiLoopVars",ix);
                op.Parent=each;
                op.AddListRef("Operands",MakeRefObj(ix.Name,ix,op));
                each.AddListRef("Constraint_exprs",op);
                block.AddListRef("Constraint_items",each);
            }
            return draw;
        }
    }
}
