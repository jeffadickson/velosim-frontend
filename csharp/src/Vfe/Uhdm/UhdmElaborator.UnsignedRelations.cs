using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // In an unsigned 32-bit comparison, even a signed int operand is
        // converted to its unsigned bit pattern. Keep the two source scopes
        // separate until the call site supplies its captured state.
        private UhdmNode? UnsignedRelations(ExpressionSyntax? receiver,ConstraintBlockSyntax body,
            ScopeContext scope,UhdmNode owner,SourceManager sm,bool task)
        {
            if (body.Items.Count==0) return null;
            ScopeContext? target=scope;
            if (receiver?.Kind==SyntaxKind.ThisHandle)
            {
                if (!HasCallerInstance(scope)) return null;
                while (target!=null && target.ScopeNode?.ObjectType!=UhdmObjectType.ClassDefn) target=target.Parent;
            }
            else if (receiver!=null)
            {
                if (receiver is not IdentifierNameSyntax id ||
                    scope.LookupDecl(id.Identifier.ValueText)?.GetFieldRef("Typespec")?
                        .GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn") is not { } cls ||
                    !classEnvironments.TryGetValue(cls,out target)) return null;
            }
            if (target==null) return null;
            List<(BinaryExpressionSyntax Term,IdentifierNameSyntax Field,ExpressionSyntax Bound,bool Member,bool Mod)> terms=[];
            bool dynamic=false;
            foreach (var row in body.Items.Items)
            {
                if (row is not ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax b} term ||
                    !term.Soft.IsEmpty || b.Attributes.Count!=0) return null;
                bool mod=b.Left is BinaryExpressionSyntax {Kind:SyntaxKind.ModExpression};
                IdentifierNameSyntax? field;
                ExpressionSyntax bound=b.Right;
                if (mod)
                {
                    var div=(BinaryExpressionSyntax)b.Left;
                    if (div.Attributes.Count!=0 || div.Left is not IdentifierNameSyntax dividend ||
                        b.Kind!=SyntaxKind.EqualityExpression || DecimalArgument(b.Right)!=0) return null;
                    field=div.Right as IdentifierNameSyntax;
                    bound=dividend;
                }
                else
                {
                    if (b.Kind is not (SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression or
                        SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanEqualExpression)) return null;
                    field=b.Left as IdentifierNameSyntax;
                }
                if (field==null || target.LookupDecl(field.Identifier.ValueText) is not {ObjectType:UhdmObjectType.IntVar} dst ||
                    dst.GetFieldBool("VpiSigned") || dst.GetFieldInt("VpiRandType")!=2) return null;
                bool member=false;
                if (bound is IdentifierNameSyntax key)
                {
                    var declared=target.LookupDecl(key.Identifier.ValueText);
                    member=declared?.Parent?.ObjectType==UhdmObjectType.ClassDefn;
                    if (member)
                    {
                        if (declared!.ObjectType!=UhdmObjectType.IntVar || declared.GetFieldInt("VpiRandType")!=1)
                            return null;
                    }
                    else if (receiver==null || mod || scope.LookupDecl(key.Identifier.ValueText)?.ObjectType!=UhdmObjectType.IoDecl)
                        return null;
                }
                else if (DecimalArgument(bound)==null)
                {
                    if (receiver==null) return null;
                    if (bound is InvocationExpressionSyntax call)
                    {
                        if (call.Left is not IdentifierNameSyntax fn || call.Arguments?.Parameters.Count!=0 ||
                            call.Attributes.Count!=0 || target.LookupFunction(fn.Identifier.ValueText)!=null &&
                            target.LookupFunction(fn.Identifier.ValueText)!.Parent?.ObjectType==UhdmObjectType.ClassDefn)
                            return null;
                    }
                    else
                    {
                        List<string> parts=[];
                        if (!CollectDottedParts(bound,parts) || parts.Count<2 || target.LookupDecl(parts[0])!=null) return null;
                    }
                }
                dynamic |= DecimalArgument(bound)==null;
                terms.Add((b,field,bound,member,mod));
            }
            if (!dynamic) return null;
            UhdmNode? draw=null;
            if (receiver!=null)
            {
                draw=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
                draw.Parent=owner;
                SetLoc(draw,receiver,sm);
                draw.SetString("VpiName","randomize");
                draw.SetRef("Prefix",LowerExpr(receiver,scope,draw,sm));
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=draw ?? owner;
            draw?.SetRef("With",block);
            block.SetBool("VpiIsConstraintEnabled",true);
            SetLoc(block,body,sm);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.unsigned_bounds.1");
            block.AddListRef("Attributes",tag);
            foreach (var (term,field,bound,member,mod) in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,term,sm);
                op.SetInt("VpiOpType",BinaryVpiOp(term.Kind));
                var parent=op;
                if (mod)
                {
                    parent=db.Create(UhdmObjectType.Operation);
                    parent.Parent=op;
                    parent.SetInt("VpiOpType",UhdmVpi.VpiModOp);
                    op.AddListRef("Operands",parent);
                    op.AddListRef("Operands",LowerExpr(term.Right,scope,op,sm));
                }
                var dest=MakeRefObj(field.Identifier.ValueText,null,parent);
                var other=member ? MakeRefObj(((IdentifierNameSyntax)bound).Identifier.ValueText,null,parent) :
                    LowerExpr(bound,scope,parent,sm);
                parent.AddListRef("Operands",mod ? other : dest);
                parent.AddListRef("Operands",mod ? dest : other);
                block.AddListRef("Constraint_items",op);
            }
            return draw ?? block;
        }
    }
}
