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

        // Preserve implication as a tree, never as independent unguarded
        // rules. Validate all arms (including vacuous ones) before emitting.
        private UhdmNode? GuardTree(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count==0 || !body.Items.Items.All(i=>i is ImplicationConstraintSyntax)) return null;
            UhdmNode? Field(string name)
            {
                var v=scope.LookupDecl(name);
                return v?.Parent==cls && v.GetFieldInt("VpiRandType")==2 && v.GetFieldBool("VpiAutomatic") ? v:null;
            }
            UhdmNode New(UhdmObjectType type,UhdmNode parent,SyntaxNode site)
            {
                var node=db.Create(type);
                node.Parent=parent;
                SetLoc(node,site,sm);
                return node;
            }
            void Number(UhdmNode op,uint value,int width)
            {
                var n=MakeUIntConst(value,width,false);
                n.Parent=op;
                op.AddListRef("Operands",n);
            }
            bool Visit(ConstraintItemSyntax item,UhdmNode? parent,string list,int depth)
            {
                if (depth>12) return false;
                if (item is ConstraintBlockSyntax group)
                    return group.Items.Count!=0 && group.Items.Items.All(i=>Visit(i,parent,list,depth+1));
                if (item is ImplicationConstraintSyntax or ConditionalConstraintSyntax)
                {
                    var branch=item as ConditionalConstraintSyntax;
                    var arrow=item as ImplicationConstraintSyntax;
                    var test=branch?.Condition ?? arrow!.Left;
                    while (test is ParenthesizedExpressionSyntax p) test=p.Expression;
                    UhdmNode? label=null;
                    UhdmNode? state;
                    (uint Value,int Width)? bound=null;
                    if (test is BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression,
                        Left:IdentifierNameSyntax id} eq && eq.Attributes.Count==0)
                    {
                        state=Field(id.Identifier.ValueText);
                        bound=SizedBound(eq.Right);
                        if (bound==null || state?.ObjectType!=UhdmObjectType.BitVar ||
                            bound.Value.Width!=state.GetFieldInt("VpiSize")) return false;
                    }
                    else if (test is InsideExpressionSyntax {Expr:IdentifierNameSyntax selector} set &&
                        set.Ranges.ValueRanges.Count==1 && set.Ranges.ValueRanges.FirstNode is IdentifierNameSyntax key)
                    {
                        state=Field(selector.Identifier.ValueText);
                        label=scope.LookupEnum(key.Identifier.ValueText)?.Node;
                        if (state?.ObjectType!=UhdmObjectType.EnumVar || label==null ||
                            scope.LookupDecl(key.Identifier.ValueText)!=null ||
                            state.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?
                                .GetFieldList("Enum_consts").Contains(label)!=true) return false;
                    }
                    else return false;
                    UhdmNode? node=null;
                    if (parent!=null)
                    {
                        node=New(branch?.ElseClause==null ? UhdmObjectType.ConstrIf:UhdmObjectType.ConstrIfElse,parent,item);
                        parent.AddListRef(list,node);
                        var predicate=New(UhdmObjectType.Operation,node,test);
                        predicate.SetInt("VpiOpType",UhdmVpi.VpiEqOp);
                        predicate.AddListRef("Operands",MakeRefObj(state.Name,state,predicate));
                        if (bound is { } literal) Number(predicate,literal.Value,literal.Width);
                        else predicate.AddListRef("Operands",MakeRefObj(label!.Name,label,predicate));
                        node.SetRef("Condition",predicate);
                    }
                    return Visit(branch?.Constraints ?? arrow!.Constraints,node,"Constraint_exprs",depth+1) &&
                        (branch?.ElseClause==null || Visit(branch.ElseClause.Constraints,node,"Else_constraint_exprs",depth+1));
                }
                string name,tag;
                uint value=0;
                int width=0;
                if (item is UniquenessConstraintSyntax unique && unique.Ranges.ValueRanges.Count==1 &&
                    unique.Ranges.ValueRanges.FirstNode is IdentifierNameSyntax array)
                {
                    name=array.Identifier.ValueText;
                    tag="unique";
                }
                else if (item is LoopConstraintSyntax loop && loop.LoopList.ArrayName is IdentifierNameSyntax data &&
                    loop.LoopList.LoopVariables.Count==1 && loop.LoopList.LoopVariables.FirstNode is IdentifierNameSyntax index &&
                    loop.Constraints is ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax
                        {Kind:SyntaxKind.LessThanExpression,Left:IdentifierSelectNameSyntax current} limit} row &&
                    row.Soft.IsEmpty && limit.Attributes.Count==0 && current.Selectors.Count==1 &&
                    current.Selectors[0].Selector is BitSelectSyntax {Expr:IdentifierNameSyntax sub} &&
                    sub.Identifier.ValueText==index.Identifier.ValueText && current.Identifier.ValueText==data.Identifier.ValueText &&
                    data.Identifier.ValueText!=index.Identifier.ValueText && SizedBound(limit.Right) is { } high)
                {
                    name=data.Identifier.ValueText;
                    (value,width)=high;
                    tag="each_lt";
                }
                else if (item is ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax
                    {Kind:SyntaxKind.EqualityExpression} pin} term && pin.Attributes.Count==0)
                {
                    if (pin.Left is IdentifierNameSyntax target && SizedBound(pin.Right) is { } literal)
                    {
                        name=target.Identifier.ValueText;
                        (value,width)=literal;
                        tag=term.Soft.IsEmpty ? "pin":"prefer";
                    }
                    else if (term.Soft.IsEmpty && pin.Left is IdentifierSelectNameSyntax selected &&
                        selected.Selectors.Count==1 && selected.Selectors[0].Selector is BitSelectSyntax bit &&
                        DecimalArgument(bit.Expr) is int k && k<32 && SizedBound(pin.Right) is {Width:1,Value:0})
                    {
                        name=selected.Identifier.ValueText;
                        (value,width)=(1u<<k,32);
                        tag="clear";
                    }
                    else if (term.Soft.IsEmpty && DecimalArgument(pin.Right)==0 &&
                        pin.Left is BinaryExpressionSyntax {Kind:SyntaxKind.ModExpression,
                            Left:IdentifierNameSyntax addr,Right:ParenthesizedExpressionSyntax {
                                Expression: BinaryExpressionSyntax {Kind:SyntaxKind.LogicalShiftLeftExpression} shift}} mod &&
                        mod.Attributes.Count==0 && shift.Attributes.Count==0 && DecimalArgument(shift.Left)==1 &&
                        DecimalArgument(shift.Right) is int amount && amount<31)
                    {
                        name=addr.Identifier.ValueText;
                        (value,width)=((1u<<amount)-1,32);
                        tag="clear";
                    }
                    else return false;
                }
                else return false;
                var field=Field(name);
                if (field==null || field.GetFieldBool("VpiSigned")) return false;
                if (tag is "each_lt" or "unique")
                {
                    if (field.ObjectType!=UhdmObjectType.ArrayVar || field.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiStaticArray ||
                        scope.LookupArrayDims(name) is not ArrayDimInfo shape || shape.Dims.Length!=1 ||
                        shape.Dims[0].Low!=0) return false;
                }
                else if (field.ObjectType!=UhdmObjectType.BitVar || width!=field.GetFieldInt("VpiSize")) return false;
                if (parent!=null)
                {
                    var leaf=New(UhdmObjectType.Constraint,parent,item);
                    parent.AddListRef(list,leaf);
                    leaf.SetString("VpiName",tag);
                    var op=New(UhdmObjectType.Operation,leaf,item);
                    leaf.AddListRef("Constraint_items",op);
                    op.SetInt("VpiOpType",tag switch {
                        "each_lt"=>UhdmVpi.VpiLtOp, "clear"=>UhdmVpi.VpiBitAndOp,
                        "unique"=>UhdmVpi.VpiNeqOp, _=>UhdmVpi.VpiEqOp });
                    op.AddListRef("Operands",MakeRefObj(name,field,op));
                    if (width!=0) Number(op,value,width);
                }
                return true;
            }
            if (!body.Items.Items.All(i=>Visit(i,null,"Constraint_items",0))) return null;
            var block=New(UhdmObjectType.Constraint,cls,body);
            block.SetBool("VpiIsConstraintEnabled",true);
            var attr=New(UhdmObjectType.Attribute,block,body);
            attr.SetString("VpiName","vfe.guard_tree.1");
            block.AddListRef("Attributes",attr);
            foreach (var item in body.Items.Items) Visit(item,block,"Constraint_items",0);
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
                else if (b.Kind!=SyntaxKind.EqualityExpression || DecimalArgument(b.Right)==null &&
                    SizedBound(b.Right)==null) return null;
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
                if (label==null && SizedBound(expr.Right) is { } literal)
                {
                    var value=MakeUIntConst(literal.Value,literal.Width,false);
                    value.Parent=op;
                    SetLoc(value,expr.Right,sm);
                    op.AddListRef("Operands",value);
                }
                else op.AddListRef("Operands",label==null ? LowerExpr(expr.Right,scope,op,sm) : MakeRefObj(label.Name,label,op));
                block.AddListRef("Constraint_items",op);
            }
            return call ?? block;
        }
    }
}
