using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Preserve the modulo, shift and optional implication as operations.
        // Field widths come from the typed declarations, not literal text.
        private UhdmNode? Alignment(ConstraintBlockSyntax body, ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count!=1) return null;
            var item=body.Items.Items.First();
            var implication=item as ImplicationConstraintSyntax;
            if (implication!=null) item=implication.Constraints;
            if (item is not ExpressionConstraintSyntax { Expr: BinaryExpressionSyntax
                { Kind: SyntaxKind.EqualityExpression, Left: BinaryExpressionSyntax
                    { Kind: SyntaxKind.ModExpression, Left: IdentifierNameSyntax address } mod } eq } term ||
                !term.Soft.IsEmpty || eq.Attributes.Count!=0 || mod.Attributes.Count!=0 || DecimalArgument(eq.Right)!=0 ||
                mod.Right is not ParenthesizedExpressionSyntax { Expression: BinaryExpressionSyntax
                    { Kind: SyntaxKind.LogicalShiftLeftExpression } shift } ||
                shift.Attributes.Count!=0 || DecimalArgument(shift.Left)!=1 ||
                (shift.Right is not IdentifierNameSyntax && DecimalArgument(shift.Right)==null)) return null;
            var guard=implication?.Left as InsideExpressionSyntax;
            List<IdentifierNameSyntax> labels=[];
            if (implication!=null)
            {
                if (guard?.Expr is not IdentifierNameSyntax || guard.Ranges.ValueRanges.Count==0) return null;
                foreach (var value in guard.Ranges.ValueRanges.Nodes)
                    if (value is IdentifierNameSyntax id && scope.LookupEnum(id.Identifier.ValueText)!=null)
                        labels.Add(id);
                    else return null;
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.alignment.1");
            block.AddListRef("Attributes",tag);
            UhdmNode Op(SyntaxNode loc,int kind,UhdmNode parent)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=parent;
                SetLoc(op,loc,sm);
                op.SetInt("VpiOpType",kind);
                parent.AddListRef(parent==block ? "Constraint_items" : "Operands",op);
                return op;
            }
            var parent=block;
            if (guard?.Expr is IdentifierNameSyntax selector)
            {
                parent=Op(implication!,UhdmVpi.VpiImplyOp,block);
                var cond=Op(guard,UhdmVpi.VpiInsideOp,parent);
                cond.AddListRef("Operands",MakeRefObj(selector.Identifier.ValueText,null,cond));
                foreach (var label in labels)
                {
                    var name=label.Identifier.ValueText;
                    cond.AddListRef("Operands",MakeRefObj(name,scope.LookupEnum(name)!.Value.Node,cond));
                }
            }
            var equality=Op(eq,UhdmVpi.VpiEqOp,parent);
            var modulo=Op(mod,UhdmVpi.VpiModOp,equality);
            modulo.AddListRef("Operands",MakeRefObj(address.Identifier.ValueText,null,modulo));
            var power=Op(shift,UhdmVpi.VpiLShiftOp,modulo);
            power.AddListRef("Operands",LowerExpr(shift.Left,scope,power,sm));
            power.AddListRef("Operands",shift.Right is IdentifierNameSyntax amount ?
                MakeRefObj(amount.Identifier.ValueText,null,power) : LowerExpr(shift.Right,scope,power,sm));
            equality.AddListRef("Operands",LowerExpr(eq.Right,scope,equality,sm));
            return block;
        }

        // Resolve a class-qualified enum constant by declaration identity.
        // Numeric equality across distinct enum types is not sufficient.
        private UhdmNode? EnumPins(ExpressionSyntax? receiver,ConstraintBlockSyntax body,ScopeContext scope,
            UhdmNode owner,SourceManager sm,bool task)
        {
            // A declaration lives in its own class environment. For explicit
            // receivers, scoped caller/receiver capture gets first refusal.
            var cls=receiver==null ? owner : LookupContainer(receiver,scope)?.GetFieldRef("Typespec")?
                .GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn");
            if (cls?.ObjectType!=UhdmObjectType.ClassDefn) return null;
            var targetScope=receiver==null ? scope : classEnvironments.GetValueOrDefault(cls);
            if (targetScope==null) return null;
            List<(BinaryExpressionSyntax Expr,string Field,UhdmNode? Label)> terms=[];
            foreach (var item in body.Items.Items)
            {
                if (item is not ExpressionConstraintSyntax { Expr: BinaryExpressionSyntax
                    { Kind: SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or
                        SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression or
                        SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression,
                      Left: IdentifierNameSyntax field } b } expr ||
                    !expr.Soft.IsEmpty || b.Attributes.Count!=0) return null;
                var name=field.Identifier.ValueText;
                UhdmNode? label=null;
                if (b.Right is ScopedNameSyntax { Left: IdentifierNameSyntax type, Right: IdentifierNameSyntax key } q &&
                    q.Separator.Kind==TokenKind.DoubleColon && type.Identifier.ValueText==cls.Name)
                {
                    var target=cls.GetFieldList("Variables").FirstOrDefault(v=>v.Name==name);
                    var ts=target?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
                    label=ts?.GetFieldList("Enum_consts").FirstOrDefault(v=>v.Name==key.Identifier.ValueText);
                    if (label==null) return null;
                }
                else if (b.Right is IdentifierNameSyntax plain)
                {
                    string spelling=plain.Identifier.ValueText;
                    if (targetScope.LookupDecl(spelling)!=null) return null;
                    label=targetScope.LookupEnum(spelling)?.Node;
                    if (label==null && scope.LookupDecl(spelling)==null) label=scope.LookupEnum(spelling)?.Node;
                    if (label==null) return null;
                }
                else if (b.Kind!=SyntaxKind.EqualityExpression || DecimalArgument(b.Right)==null) return null;
                terms.Add((b,name,label));
            }
            if (!terms.Any(t=>t.Label!=null)) return null;
            UhdmNode? call=null;
            if (receiver!=null)
            {
                call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
                call.Parent=owner;
                SetLoc(call,receiver,sm);
                call.SetString("VpiName","randomize");
                call.SetRef("Prefix",LowerExpr(receiver,scope,call,sm));
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=call ?? owner;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            call?.SetRef("With",block);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.hard_intervals.5");
            block.AddListRef("Attributes",tag);
            foreach (var (expr,name,label) in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,expr,sm);
                op.SetInt("VpiOpType",BinaryVpiOp(expr.Kind));
                op.AddListRef("Operands",MakeRefObj(name,null,op));
                op.AddListRef("Operands",label==null ? LowerExpr(expr.Right,scope,op,sm) : MakeRefObj(label.Name,label,op));
                block.AddListRef("Constraint_items",op);
            }
            return call ?? block;
        }
    }
}
