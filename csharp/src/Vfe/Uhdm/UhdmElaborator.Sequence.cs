using System.Globalization;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Selector identity survives serialization through the versioned
        // array operations. Never substitute the current value of a rand index.
        private sealed record SequenceOperand(string Field,string Kind="",int? Index=null,string? Symbol=null,
            IteratorTerm? Projection=null,int? Mask=null);
        private sealed record SequenceClause(SyntaxNode Source,long Code,SequenceOperand Left,
            SequenceOperand? Right=null,int? Number=null,List<(int Lo,int Hi)>? Values=null,(uint Value,int Width)? Typed=null,
            UhdmNode? State=null,long StepOp=UhdmVpi.VpiAddOp);

        private static string? SequenceMethod(ExpressionSyntax expr,out string field)
        {
            field="";
            bool call=expr is InvocationExpressionSyntax;
            if (expr is InvocationExpressionSyntax inv)
            {
                if (inv.Attributes.Count!=0 || inv.Arguments?.Parameters.Count!=0) return null;
                expr=inv.Left;
            }
            string method;
            if (expr is MemberAccessExpressionSyntax {Left:IdentifierNameSyntax root} member)
            {
                field=root.Identifier.ValueText;
                method=member.Name.ValueText;
            }
            else if (expr is ScopedNameSyntax {Left:IdentifierNameSyntax name,Right:IdentifierNameSyntax sub} path &&
                path.Separator.Kind==TokenKind.Dot)
            {
                field=name.Identifier.ValueText;
                method=sub.Identifier.ValueText;
            }
            else return null;
            return method=="size" || call && method is "sum" or "product" or "and" or "or" or "xor" ? method : null;
        }

        private static SequenceOperand? SequenceTarget(ExpressionSyntax e,string? array=null,string? iterator=null)
        {
            if (array==null)
            {
                if (e is IdentifierNameSyntax id) return new(id.Identifier.ValueText);
                if (SequenceMethod(e,out var field) is { } method) return new(field,method);
                // Keep the row separate from the length predicate. A call
                // with arguments is never a size query.
                var path=e is InvocationExpressionSyntax call && call.Attributes.Count==0 &&
                    call.Arguments?.Parameters.Count==0 ? call.Left : e;
                var row=path switch
                {
                    MemberAccessExpressionSyntax member when member.Name.ValueText=="size"=>member.Left,
                    ScopedNameSyntax {Right:IdentifierNameSyntax sub} qualified when
                        qualified.Separator.Kind==TokenKind.Dot && sub.Identifier.ValueText=="size"=>qualified.Left,
                    _=>null
                };
                if (row is IdentifierSelectNameSyntax or ElementSelectExpressionSyntax &&
                    SequenceTarget(row) is { Kind:"at", Index: int slot } selected)
                    return new(selected.Field,"row_size",slot);
            }
            ExpressionSyntax index;
            string name;
            if (e is IdentifierSelectNameSyntax sel && sel.Selectors.Count==1 &&
                sel.Selectors[0].Selector is BitSelectSyntax bit)
            {
                name=sel.Identifier.ValueText;
                index=bit.Expr;
            }
            else if (e is ElementSelectExpressionSyntax { Left:IdentifierNameSyntax item } elem &&
                elem.Select.Selector is BitSelectSyntax sub)
            {
                name=item.Identifier.ValueText;
                index=sub.Expr;
            }
            else return null;
            if (array!=null)
                return name==array && index is IdentifierNameSyntax ix && ix.Identifier.ValueText==iterator ?
                    new(name,"each") : null;
            if (DecimalArgument(index) is int n) return new(name,"at",n);
            if (index is IdentifierNameSyntax key) return new(name,"select",Symbol:key.Identifier.ValueText);
            if (index is BinaryExpressionSyntax {Kind:SyntaxKind.SubtractExpression} last && last.Attributes.Count==0 &&
                SequenceMethod(last.Left,out var source)=="size" && source==name && DecimalArgument(last.Right)==1)
                return new(name,"last");
            return null;
        }

        // Restrict sized member sets to an exact element width. The consumer
        // checks that width and interprets the signed element bit patterns.
        private static SequenceClause? SequenceInside(InsideExpressionSyntax set,string? array,string? iterator)
        {
            if (SequenceTarget(set.Expr,array,iterator) is not { } target ||
                target.Kind is not ("" or "size" or "each")) return null;
            // This domain is per index, not one broadcast upper bound.
            if (target.Kind=="each" && set.Ranges.ValueRanges.Count==1 &&
                set.Ranges.ValueRanges.FirstNode is ValueRangeExpressionSyntax {Right:BinaryExpressionSyntax
                    {Kind:SyntaxKind.MultiplyExpression,Left:IdentifierNameSyntax id} scale} scaled &&
                scaled.Op.Kind==TokenKind.Colon && scale.Attributes.Count==0 && id.Identifier.ValueText==iterator &&
                DecimalArgument(scaled.Left)==0 && DecimalArgument(scale.Right) is int factor)
                return new(set,UhdmVpi.VpiInsideOp,target with {Kind="each_scaled"},Values:[(0,factor)]);
            int? width=null;
            int? Bound(ExpressionSyntax e)
            {
                if (DecimalArgument(e) is int literal)
                {
                    width??=0;
                    return width==0 ? literal : null;
                }
                if (target.Kind!="each" || SizedBound(e) is not {Width:<=31} bound) return null;
                var (value,bits)=bound;
                width??=bits;
                return width==bits ? (int)value : null;
            }
            List<(int,int)> values=[];
            foreach (var part in set.Ranges.ValueRanges.Nodes)
            {
                var range=part as ValueRangeExpressionSyntax;
                if (range!=null && range.Op.Kind!=TokenKind.Colon ||
                    Bound(range?.Left ?? part) is not int lo || Bound(range?.Right ?? part) is not int hi || hi<lo)
                    return null;
                values.Add((lo,hi));
            }
            if (values.Count==0) return null;
            if (width>0) target=target with {Index=width};
            return new(set,UhdmVpi.VpiInsideOp,target,Values:values);
        }

        private static SequenceClause? SequenceRelation(BinaryExpressionSyntax b,string? array,string? iterator,
            bool scalarLiteral=false)
        {
            if (b.Attributes.Count!=0 || b.Kind is not (SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or
                SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanExpression or
                SyntaxKind.GreaterThanEqualExpression)) return null;
            var left=SequenceTarget(b.Left,array,iterator);
            if (left==null) return null;
            var code=BinaryVpiOp(b.Kind);
            if (code==UhdmVpi.VpiEqOp && b.Right is BinaryExpressionSyntax arithmetic &&
                arithmetic.Attributes.Count==0 && arithmetic.Left is IdentifierNameSyntax factor &&
                DecimalArgument(arithmetic.Right) is int scale)
            {
                if (left.Kind=="size" && arithmetic.Kind==SyntaxKind.DivideExpression && scale>0)
                    return new(b,code,new(left.Field,"size_div",scale),new(factor.Identifier.ValueText));
                if (left.Kind=="each" && arithmetic.Kind==SyntaxKind.MultiplyExpression &&
                    factor.Identifier.ValueText==iterator)
                    return new(b,code,new(left.Field,"index_product"),Number:scale);
            }
            if (DecimalArgument(b.Right) is int literal)
                return left.Kind=="select" || left.Kind=="" && !scalarLiteral ? null : new(b,code,left,Number:literal);
            // Retain a live integral lower bound on size, including
            // strictness. Never turn a variable into a numeric default.
            if (array==null && left.Kind=="size" && b.Right is IdentifierNameSyntax floor &&
                b.Kind is SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression)
                return new(b,code,left,new(floor.Identifier.ValueText));
            if (array!=null || b.Kind is not (SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression)) return null;
            var rhs=b.Right;
            int? step=null;
            if (rhs is BinaryExpressionSyntax {Kind:SyntaxKind.AddExpression} plus &&
                plus.Attributes.Count==0 && DecimalArgument(plus.Right) is int delta)
            {
                if (code!=UhdmVpi.VpiEqOp || left.Kind is not ("at" or "select")) return null;
                rhs=plus.Left;
                step=delta;
            }
            if (SequenceTarget(rhs) is not { } right) return null;
            if (left.Kind=="" && right.Kind!="") (left,right)=(right,left);
            if (left.Kind=="" || right.Kind!="" && right.Field!=left.Field) return null;
            if (left.Kind=="select" && step!=null && left.Symbol!=right.Field) return null;
            return new(b,code,left,right,step);
        }

        // Whole-sequence scope draws keep the original array declaration
        // on each selector. Only conjunctions over the loop's own element
        // can be split without introducing cross-element dependencies.
        private UhdmNode? ScopeEach(InvocationExpressionSyntax inv,ConstraintBlockSyntax body,
            ScopeContext scope,UhdmNode owner,SourceManager sm,bool task)
        {
            if (inv.Attributes.Count!=0 || inv.Arguments?.Parameters.Count!=1 ||
                inv.Arguments.Parameters.FirstNode is not OrderedArgumentSyntax arg ||
                UnwrapPropExpr(arg.Expr) is not IdentifierNameSyntax target ||
                scope.LookupDecl(target.Identifier.ValueText) is not { ObjectType:UhdmObjectType.ArrayVar } decl ||
                decl.GetFieldInt("VpiArrayType") is not (UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray) ||
                decl.GetFieldBool("VpiConstantVariable") || body.Items.Count==0) return null;
            string name=target.Identifier.ValueText;
            List<SequenceClause> terms=[];
            bool Add(ExpressionSyntax e,string index)
            {
                if (e is BinaryExpressionSyntax { Kind:SyntaxKind.LogicalAndExpression } andExpr && andExpr.Attributes.Count==0)
                    return Add(andExpr.Left,index) && Add(andExpr.Right,index);
                if (e is InsideExpressionSyntax set && SequenceInside(set,name,index) is
                    { Left.Kind:"each",Left.Index:null } member)
                {
                    terms.Add(member);
                    return true;
                }
                if (e is not BinaryExpressionSyntax b || b.Attributes.Count!=0 ||
                    b.Kind is not (SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or
                        SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression or
                        SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression) ||
                    SequenceTarget(b.Left,name,index) is not {Kind:"each"} left) return false;
                if (SizedBound(b.Right) is { } bound)
                    terms.Add(new(b,BinaryVpiOp(b.Kind),left,Typed:bound));
                else if (DecimalArgument(b.Right) is int value)
                    terms.Add(new(b,BinaryVpiOp(b.Kind),left,Number:value));
                else return false;
                return true;
            }
            foreach (var row in body.Items.Items)
            {
                if (row is not LoopConstraintSyntax loop || loop.LoopList.ArrayName is not IdentifierNameSyntax arr ||
                    arr.Identifier.ValueText!=name || loop.LoopList.LoopVariables.Count!=1 ||
                    loop.LoopList.LoopVariables.FirstNode is not IdentifierNameSyntax ix ||
                    ix.Identifier.ValueText==name) return null;
                var item=loop.Constraints;
                if (item is ConstraintBlockSyntax arm && arm.Items.Count==1) item=arm.Items[0];
                if (item is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty ||
                    !Add(term.Expr,ix.Identifier.ValueText)) return null;
            }
            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            SetLoc(call,inv,sm);
            call.SetString("VpiName","vfe.std.randomize.1");
            call.SetRef("Prefix",MakeRefObj(name,decl,call));
            call.SetRef("With",EmitSequence(body,call,sm,terms,decl));
            return call;
        }

        // A foreach over a state queue constrains other fields. Its
        // iterator belongs to this loop only, even if a sibling reuses
        // the spelling. Never promote the queue to randomized storage.
        // Bind each index to its own axis. For signed int elements, additions
        // and products by nonnegative decimal literals are linear modulo
        // 2^32. Do not fold products of two indices into this representation.
        private UhdmNode? RowDomains(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            List<(ExpressionSyntax Expr,UhdmNode Target,long Op,List<int> Args)> rules=[];
            foreach (var item in body.Items.Items)
            {
                var loop=item as LoopConstraintSyntax;
                var entry=loop?.Constraints ?? item;
                if (entry is not ExpressionConstraintSyntax expr || !expr.Soft.IsEmpty) return null;
                var binary=expr.Expr as BinaryExpressionSyntax;
                var set=expr.Expr as InsideExpressionSyntax;
                if ((binary?.Left ?? set?.Expr) is not IdentifierSelectNameSyntax lhs ||
                    scope.LookupDecl(lhs.Identifier.ValueText) is not {ObjectType:UhdmObjectType.ArrayVar} arr ||
                    arr.Parent!=cls || arr.GetFieldInt("VpiRandType")!=2 ||
                    binary!=null && (binary.Attributes.Count!=0 || binary.Kind is not (SyntaxKind.EqualityExpression
                        or SyntaxKind.GreaterThanExpression or SyntaxKind.LessThanExpression))) return null;
                bool nested=sequenceAxes.ContainsKey(arr);
                bool flat=scope.LookupArrayDims(arr.Name) is ArrayDimInfo shape &&
                    shape.Dims.Length==2 && shape.Dims.All(d=>d.Low==0);
                int rank=nested || flat ? 2 : 1;
                if (lhs.Selectors.Count!=rank || rank==1 && !arr.GetFieldList("Attributes").Any(
                    a=>a.Name=="vfe.unbounded_sequence.1")) return null;
                var element=arr.GetFieldList("Variables").SingleOrDefault();
                if (nested) element=element?.GetFieldList("Variables").SingleOrDefault();
                if (element?.ObjectType!=UhdmObjectType.IntVar) return null;
                long op=binary==null ? UhdmVpi.VpiInsideOp : BinaryVpiOp(binary.Kind);
                if (loop!=null)
                {
                    if (flat || binary?.Kind!=SyntaxKind.EqualityExpression ||
                        loop.LoopList.ArrayName is not IdentifierNameSyntax id || id.Identifier.ValueText!=arr.Name ||
                        !loop.LoopList.LoopVariables.Nodes.All(v=>v is IdentifierNameSyntax)) return null;
                    var names=loop.LoopList.LoopVariables.Nodes.Select(v=>ExtractNameText(v)).ToArray();
                    if (names.Length!=rank || names.Contains(arr.Name) || names.Distinct().Count()!=rank) return null;
                    for (int j=0;j<rank;++j)
                        if (lhs.Selectors[j].Selector is not BitSelectSyntax {Expr:IdentifierNameSyntax index} ||
                            index.Identifier.ValueText!=names[j]) return null;
                    int[] coeff=new int[3];
                    bool Accumulate(ExpressionSyntax x,long factor)
                    {
                        if (factor>int.MaxValue) return false;
                        if (x is ParenthesizedExpressionSyntax p) return Accumulate(p.Expression,factor);
                        if (x is BinaryExpressionSyntax b && b.Attributes.Count==0)
                        {
                            if (b.Kind==SyntaxKind.AddExpression)
                                return Accumulate(b.Left,factor) && Accumulate(b.Right,factor);
                            if (b.Kind==SyntaxKind.MultiplyExpression)
                            {
                                if (DecimalArgument(b.Left) is int left) return Accumulate(b.Right,left*factor);
                                if (DecimalArgument(b.Right) is int right) return Accumulate(b.Left,right*factor);
                            }
                            return false;
                        }
                        int n;
                        if (x is IdentifierNameSyntax name) n=Array.IndexOf(names,name.Identifier.ValueText);
                        else if (DecimalArgument(x) is int literal) { n=2; factor*=literal; }
                        else return false;
                        if (n<0 || factor>int.MaxValue-coeff[n]) return false;
                        coeff[n]+=(int)factor;
                        return true;
                    }
                    if (!Accumulate(binary.Right,1)) return null;
                    rules.Add((expr.Expr,arr,op,[rank,..coeff]));
                }
                else
                {
                    if (rank!=2) return null;
                    // Rank zero identifies a point rule with literal coordinates.
                    List<int> cells=[0];
                    foreach (var select in lhs.Selectors.Items)
                    {
                        if (select.Selector is not BitSelectSyntax bit || DecimalArgument(bit.Expr) is not int index)
                            return null;
                        cells.Add(index);
                    }
                    if (set!=null)
                    {
                        if (set.Ranges.ValueRanges.Count==0) return null;
                        foreach (var value in set.Ranges.ValueRanges.Nodes)
                        {
                            if (DecimalArgument(value) is not int literal) return null;
                            cells.Add(literal);
                        }
                    }
                    else if (DecimalArgument(binary?.Right) is int point) cells.Add(point);
                    else return null;
                    rules.Add((expr.Expr,arr,op,cells));
                }
            }
            if (rules.Count==0) return null;
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.row_domain.1");
            block.AddListRef("Attributes",tag);
            foreach (var (term,target,kind,args) in rules)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,term,sm);
                op.SetInt("VpiOpType",kind);
                op.AddListRef("Operands",MakeRefObj(target.Name,target,op));
                foreach (var value in args)
                {
                    var literal=MakeUIntConst((uint)value,32,true);
                    literal.Parent=op;
                    op.AddListRef("Operands",literal);
                }
                block.AddListRef("Constraint_items",op);
            }
            return block;
        }

        // Guarded monotone edges on zero-based fixed axes. A predecessor
        // must select exactly the dimension named by the guard, retaining
        // every other index unchanged. Keep the induction variables bound
        // by identity so the consumer can validate the stride it derives.
        private UhdmNode? GridBlock(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count!=1 || body.Items[0] is not LoopConstraintSyntax loop ||
                loop.LoopList.ArrayName is not IdentifierNameSyntax id ||
                loop.Constraints is not ConstraintBlockSyntax rows || rows.Items.Count==0 ||
                scope.LookupDecl(id.Identifier.ValueText) is not {ObjectType:UhdmObjectType.ArrayVar} arr ||
                arr.Parent!=cls || arr.GetFieldInt("VpiRandType")!=2 ||
                scope.LookupArrayDims(arr.Name) is not ArrayDimInfo shape ||
                shape.Dims.Length is <2 or >8 || shape.Dims.Any(d=>d.Low!=0) ||
                loop.LoopList.LoopVariables.Nodes.Count()!=shape.Dims.Length ||
                !loop.LoopList.LoopVariables.Nodes.All(index=>index is IdentifierNameSyntax)) return null;
            var names=loop.LoopList.LoopVariables.Nodes.Select(v=>ExtractNameText(v)).ToArray();
            if (names.Contains(arr.Name) || names.Distinct(StringComparer.Ordinal).Count()!=names.Length) return null;
            bool Matches(ExpressionSyntax expression,int previous=-1)
            {
                if (expression is not IdentifierSelectNameSyntax field || field.Identifier.ValueText!=arr.Name ||
                    field.Selectors.Count!=names.Length) return false;
                for (int i=0;i<names.Length;++i)
                {
                    if (field.Selectors[i].Selector is not BitSelectSyntax cell) return false;
                    var expr=cell.Expr;
                    if (previous==i)
                    {
                        if (expr is not BinaryExpressionSyntax {Kind:SyntaxKind.SubtractExpression} sub ||
                            sub.Attributes.Count!=0 || DecimalArgument(sub.Right)!=1) return false;
                        expr=sub.Left;
                    }
                    if (expr is not IdentifierNameSyntax name || name.Identifier.ValueText!=names[i]) return false;
                }
                return true;
            }
            List<(BinaryExpressionSyntax Term,int Axis,uint Value,int Width)> terms=[];
            foreach (var row in rows.Items.Items)
            {
                var item=row;
                int axis=-1;
                if (item is ConditionalConstraintSyntax branch && branch.ElseClause==null &&
                    branch.Condition is BinaryExpressionSyntax {Kind:SyntaxKind.GreaterThanExpression,
                        Left:IdentifierNameSyntax index} guard && guard.Attributes.Count==0 &&
                    DecimalArgument(guard.Right)==0)
                {
                    axis=Array.IndexOf(names,index.Identifier.ValueText);
                    if (axis<0) return null;
                    item=branch.Constraints;
                    if (item is ConstraintBlockSyntax group && group.Items.Count==1) item=group.Items[0];
                }
                if (item is not ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax term} restriction ||
                    !restriction.Soft.IsEmpty || term.Attributes.Count!=0 || !Matches(term.Left)) return null;
                if (axis<0)
                {
                    if (term.Kind is not (SyntaxKind.GreaterThanEqualExpression or SyntaxKind.LessThanEqualExpression)
                        || SizedBound(term.Right) is not { } limit) return null;
                    terms.Add((term,axis,limit.Value,limit.Width));
                    continue;
                }
                if (term.Kind!=SyntaxKind.GreaterThanExpression) return null;
                if (Matches(term.Right,axis)) terms.Add((term,axis,0,0));
                else if (term.Right is BinaryExpressionSyntax {Kind:SyntaxKind.AddExpression} add &&
                    add.Attributes.Count==0 && Matches(add.Left,axis) && SizedBound(add.Right) is { } delta)
                    terms.Add((term,axis,delta.Value,delta.Width));
                else return null;
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.grid.1");
            block.AddListRef("Attributes",tag);
            var node=db.Create(UhdmObjectType.ConstrForeach);
            node.Parent=block;
            SetLoc(node,loop,sm);
            node.SetRef("Variable",MakeRefObj(arr.Name,arr,node));
            block.AddListRef("Constraint_items",node);
            foreach (var name in names)
            {
                var variable=db.Create(UhdmObjectType.IntVar);
                variable.Parent=node;
                variable.SetString("VpiName",name);
                node.AddListRef("VpiLoopVars",variable);
            }
            foreach (var (term,axis,value,width) in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=node;
                SetLoc(op,term,sm);
                op.SetInt("VpiOpType",BinaryVpiOp(term.Kind));
                op.AddListRef("Operands",MakeRefObj(arr.Name,arr,op));
                if (axis>=0)
                    op.AddListRef("Operands",MakeRefObj(names[axis],node.GetFieldList("VpiLoopVars")[axis],op));
                if (width!=0)
                {
                    var literal=MakeUIntConst(value,width,false);
                    literal.Parent=op;
                    op.AddListRef("Operands",literal);
                }
                node.AddListRef("Constraint_exprs",op);
            }
            return block;
        }

        private UhdmNode? QueueBounds(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (!body.Items.Items.Any(row=>row is LoopConstraintSyntax or ConditionalConstraintSyntax)) return null;
            UhdmNode? Field(ExpressionSyntax expr,UhdmObjectType kind)
            {
                if (expr is not IdentifierNameSyntax id) return null;
                var v=scope.LookupDecl(id.Identifier.ValueText);
                return v?.Parent==cls && v.ObjectType==kind && v.GetFieldBool("VpiAutomatic") &&
                    v.GetFieldInt("VpiRandType")==2 ? v:null;
            }
            UhdmNode New(UhdmObjectType kind,SyntaxNode site,UhdmNode owner)
            {
                var n=db.Create(kind);
                SetLoc(n,site,sm);
                n.Parent=owner;
                return n;
            }
            bool hasLoop=false;
            bool Add(ConstraintItemSyntax row,UhdmNode owner,string list,UhdmNode? array=null,UhdmNode? binder=null,int depth=0)
            {
                if (depth>8) return false;
                if (row is ConstraintBlockSyntax block)
                    return block.Items.Count>0 && block.Items.Items.All(r=>Add(r,owner,list,array,binder,depth+1));
                if (binder==null && row is ConditionalConstraintSyntax branch &&
                    branch.Condition is BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression} cond &&
                    cond.Attributes.Count==0 && Field(cond.Left,UhdmObjectType.BitVar) is { } selector &&
                    DecimalArgument(cond.Right) is 0 or 1)
                {
                    var node=New(branch.ElseClause==null ? UhdmObjectType.ConstrIf:UhdmObjectType.ConstrIfElse,row,owner);
                    var guard=New(UhdmObjectType.Operation,cond,node);
                    guard.SetInt("VpiOpType",UhdmVpi.VpiEqOp);
                    guard.AddListRef("Operands",MakeRefObj(selector.Name,selector,guard));
                    guard.AddListRef("Operands",LowerExpr(cond.Right,scope,guard,sm));
                    node.SetRef("Condition",guard);
                    if (!Add(branch.Constraints,node,"Constraint_exprs",depth:depth+1) ||
                        (branch.ElseClause!=null && !Add(branch.ElseClause.Constraints,node,"Else_constraint_exprs",depth:depth+1)))
                        return false;
                    owner.AddListRef(list,node);
                    return true;
                }
                if (binder==null && row is LoopConstraintSyntax loop && loop.LoopList.ArrayName is IdentifierNameSyntax name &&
                    loop.LoopList.LoopVariables.Count==1 && loop.LoopList.LoopVariables.FirstNode is IdentifierNameSyntax index &&
                    scope.LookupDecl(name.Identifier.ValueText) is {ObjectType:UhdmObjectType.ArrayVar} q && q.Parent==cls &&
                    q.GetFieldInt("VpiArrayType")==UhdmVpi.VpiQueueArray && q.GetFieldInt("VpiRandType")==1 &&
                    q.GetFieldBool("VpiAutomatic") && index.Identifier.ValueText!=q.Name)
                {
                    var node=New(UhdmObjectType.ConstrForeach,row,owner);
                    node.SetRef("Variable",MakeRefObj(q.Name,q,node));
                    var variable=New(UhdmObjectType.IntVar,index,node);
                    variable.SetString("VpiName",index.Identifier.ValueText);
                    node.AddListRef("VpiLoopVars",variable);
                    if (!Add(loop.Constraints,node,"Constraint_exprs",q,variable,depth+1)) return false;
                    owner.AddListRef(list,node);
                    hasLoop=true;
                    return true;
                }
                if (row is not ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax cmp} term || !term.Soft.IsEmpty ||
                    cmp.Attributes.Count!=0 || cmp.Kind is not (SyntaxKind.GreaterThanExpression or SyntaxKind.LessThanExpression))
                    return false;
                bool Iterator(ExpressionSyntax e)=>binder!=null && e is IdentifierNameSyntax id && id.Identifier.ValueText==binder.Name;
                var op=New(UhdmObjectType.Operation,cmp,owner);
                op.SetInt("VpiOpType",BinaryVpiOp(cmp.Kind));
                if (array!=null && binder!=null && cmp.Left is IdentifierSelectNameSyntax sel &&
                    sel.Identifier.ValueText==array.Name && sel.Selectors.Count==1 &&
                    sel.Selectors[0].Selector is BitSelectSyntax sub && Iterator(sub.Expr))
                {
                    var element=New(UhdmObjectType.BitSelect,sel,op);
                    element.SetString("VpiName",array.Name);
                    element.SetRef("Actual_group",array);
                    element.SetRef("VpiIndex",MakeRefObj(binder.Name,binder,element));
                    op.AddListRef("Operands",element);
                }
                else if (!Iterator(cmp.Left) && Field(cmp.Left,UhdmObjectType.IntVar) is { } value)
                    op.AddListRef("Operands",MakeRefObj(value.Name,value,op));
                else return false;
                if (Iterator(cmp.Right)) op.AddListRef("Operands",MakeRefObj(binder!.Name,binder,op));
                else if (SignedDecimalArgument(cmp.Right) is int literal)
                {
                    var rhs=MakeUIntConst(literal,32,true);
                    rhs.Parent=op;
                    op.AddListRef("Operands",rhs);
                }
                else return false;
                owner.AddListRef(list,op);
                return true;
            }
            var rule=New(UhdmObjectType.Constraint,body,cls);
            if (!Add(body,rule,"Constraint_items") || !hasLoop) return null;
            rule.SetBool("VpiIsConstraintEnabled",true);
            var tag=New(UhdmObjectType.Attribute,body,rule);
            tag.SetString("VpiName","vfe.queue_bounds.1");
            rule.AddListRef("Attributes",tag);
            return rule;
        }

        // Use the resolved unpacked extent, never a packed width, high
        // subscript or token count. A plain reduction lacks a projection.
        private void CheckReductionLimit(ExpressionSyntax expr,ScopeContext scope,SourceManager sm,int limit)
        {
            while (expr is ParenthesizedExpressionSyntax p) expr=p.Expression;
            if (expr is not ArrayOrRandomizeMethodExpressionSyntax {Constraints:null,Args:{ } args} fold ||
                args.Expressions.Count!=1 || fold.Method is not InvocationExpressionSyntax call ||
                SequenceMethod(call,out var field) is not ("sum" or "product" or "and" or "or" or "xor") ||
                scope.LookupDecl(field) is not {ObjectType:UhdmObjectType.ArrayVar} arr ||
                arr.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiStaticArray ||
                scope.LookupArrayDims(field) is not ArrayDimInfo shape || shape.Dims.Length!=1 ||
                shape.Dims[0].Length<=limit || call.Left.LastToken() is not Token token) return;
            var loc=token.Location;
            var detail=new ReductionLimitDiagnostic(sm.GetFileName(loc),sm.GetLineNumber(loc),
                sm.GetColumnNumber(loc),sm.GetLineText(loc) ?? "",token.ValueText,shape.Dims[0].Length,limit);
            AddError(options.FormatReductionLimit?.Invoke(detail) ??
                $"VFE_CONSTRAINT_ARRAY_LIMIT {detail.File}:{detail.Line}:{detail.Column} {detail.Method} extent {detail.Extent} exceeds {limit}");
        }

        // Keep each endpoint bound to its own receiver declaration.
        // The live signed operation must wrap before comparison, so even
        // a pair of inclusive bounds cannot be folded to a static range.
        private UhdmNode? StateOffset(ConstraintBlockSyntax body,UhdmNode owner,SourceManager sm,ScopeContext scope)
        {
            List<SequenceClause> terms=[];
            foreach (var row in body.Items.Items)
            {
                if (row is not ExpressionConstraintSyntax
                    {Expr:BinaryExpressionSyntax {Left:IdentifierNameSyntax dst,
                        Right:BinaryExpressionSyntax {Left:IdentifierNameSyntax src} step} cmp} item ||
                    !item.Soft.IsEmpty || cmp.Kind is not (SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression or
                        SyntaxKind.GreaterThanEqualExpression or SyntaxKind.LessThanEqualExpression) ||
                    step.Kind is not (SyntaxKind.AddExpression or SyntaxKind.SubtractExpression) ||
                    cmp.Attributes.Count!=0 || step.Attributes.Count!=0 || DecimalArgument(step.Right) is not int offset ||
                    scope.LookupDecl(dst.Identifier.ValueText) is not {ObjectType:UhdmObjectType.IntVar} target ||
                    scope.LookupDecl(src.Identifier.ValueText) is not {ObjectType:UhdmObjectType.IntVar} state ||
                    target.Parent!=owner || state.Parent!=owner || target.GetFieldInt("VpiRandType")!=2 ||
                    state.GetFieldInt("VpiRandType")!=1 || !state.GetFieldBool("VpiAutomatic") ||
                    !target.GetFieldBool("VpiAutomatic") || !target.GetFieldBool("VpiSigned") ||
                    !state.GetFieldBool("VpiSigned")) return null;
                terms.Add(new(cmp,BinaryVpiOp(cmp.Kind),new(target.Name),new(state.Name),offset,
                    State:state,StepOp:BinaryVpiOp(step.Kind)));
            }
            return terms.Count==0 ? null : EmitSequence(body,owner,sm,terms,null,"vfe.field_order.3");
        }

        private UhdmNode? SequenceBlock(ConstraintBlockSyntax body,UhdmNode owner,SourceManager sm,ScopeContext? scope=null)
        {
            if (scope!=null && StateOffset(body,owner,sm,scope) is { } orderBlock) return orderBlock;
            List<SequenceClause> clauses=[];
            foreach (var row in body.Items.Items)
            {
                var current=row;
                string? array=null,iterator=null;
                if (current is SolveBeforeConstraintSyntax order && order.BeforeExpr.Count==1 && order.AfterExpr.Count==1 &&
                    order.BeforeExpr.FirstNode is IdentifierNameSyntax first && order.AfterExpr.FirstNode is IdentifierNameSyntax last)
                {
                    clauses.Add(new(order,0,new(first.Identifier.ValueText,"before"),new(last.Identifier.ValueText)));
                    continue;
                }
                if (current is LoopConstraintSyntax loop)
                {
                    if (loop.LoopList.ArrayName is not IdentifierNameSyntax arr || loop.LoopList.LoopVariables.Count!=1 ||
                        loop.LoopList.LoopVariables.FirstNode is not IdentifierNameSyntax ix) return null;
                    array=arr.Identifier.ValueText;
                    iterator=ix.Identifier.ValueText;
                    if (array==iterator) return null;
                    current=loop.Constraints;
                    if (current is ConstraintBlockSyntax arm && arm.Items.Count==1) current=arm.Items[0];
                }
                // Preserve both selectors. In an unguarded recurrence
                // the first reads are outside the array. Only a consumer
                // with the actual element type may resolve those reads.
                if (array!=null && current is ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax
                    {Kind:SyntaxKind.EqualityExpression, Right:IdentifierSelectNameSyntax prior} eqPrev} previous &&
                    previous.Soft.IsEmpty && eqPrev.Attributes.Count==0 &&
                    SequenceTarget(eqPrev.Left,array,iterator) is {Kind:"each"} each &&
                    prior.Identifier.ValueText==array && prior.Selectors.Count==1 &&
                    prior.Selectors[0].Selector is BitSelectSyntax {Expr:BinaryExpressionSyntax
                        {Kind:SyntaxKind.SubtractExpression,Left:IdentifierNameSyntax index} minus} &&
                    minus.Attributes.Count==0 && index.Identifier.ValueText==iterator &&
                    DecimalArgument(minus.Right) is int distance && distance>0)
                {
                    clauses.Add(new(eqPrev,UhdmVpi.VpiEqOp,each,new(array,"previous",distance)));
                    continue;
                }
                // Resolve a signed int bound in the declaring scope. An
                // instance field shadowing a parameter is live state.
                if (array==null && scope!=null && current is ExpressionConstraintSyntax
                    {Expr:BinaryExpressionSyntax {Left:IdentifierNameSyntax dest,Right:IdentifierNameSyntax param} cmp} bound &&
                    bound.Soft.IsEmpty && cmp.Attributes.Count==0 &&
                    cmp.Kind is SyntaxKind.GreaterThanEqualExpression or SyntaxKind.LessThanEqualExpression &&
                    scope.LookupDecl(dest.Identifier.ValueText) is {ObjectType:UhdmObjectType.IntVar} variable &&
                    variable.Parent==owner && variable.GetFieldBool("VpiSigned") &&
                    scope.LookupDecl(param.Identifier.ValueText)==null &&
                    scope.LookupWideParam(param.Identifier.ValueText) is {Width:32,IsSigned:true} limit)
                {
                    clauses.Add(new(cmp,BinaryVpiOp(cmp.Kind),new(dest.Identifier.ValueText),Number:(int)limit.ToI64()));
                    continue;
                }
                // A conditional foreach applies only to existing elements.
                // It never creates an implicit minimum size like a direct pin.
                if (array!=null && current is ConditionalConstraintSyntax {ElseClause:null} conditional &&
                    conditional.Condition is BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression} guard &&
                    guard.Attributes.Count==0 && guard.Left is IdentifierNameSyntax tested &&
                    tested.Identifier.ValueText==iterator && DecimalArgument(guard.Right) is int slot &&
                    conditional.Constraints is ExpressionConstraintSyntax armExpr && armExpr.Soft.IsEmpty &&
                    armExpr.Expr is BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression} eq &&
                    eq.Attributes.Count==0 && SequenceTarget(eq.Left,array,iterator) is {Kind:"each"} &&
                    eq.Right is LiteralExpressionSyntax {Kind:SyntaxKind.UnbasedUnsizedLiteralExpression} literal &&
                    literal.Literal.RawText=="'0")
                {
                    clauses.Add(new(eq,UhdmVpi.VpiEqOp,new(array,"when_index",slot),Number:0));
                    continue;
                }
                if (current is ImplicationConstraintSyntax rule && array!=null && iterator!=null &&
                    UniqueExcept(rule,array,iterator) is { } unique)
                {
                    clauses.Add(unique);
                    continue;
                }
                if (current is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty) return null;
                var clause=term.Expr switch
                {
                    InsideExpressionSyntax inside=>SequenceInside(inside,array,iterator),
                    BinaryExpressionSyntax b=>(array==null ? SpecializedFold(b) ?? FoldRelation(b) : null) ?? SequenceRelation(b,array,iterator,scalarLiteral:array==null),
                    _=>null
                };
                if (clause==null) return null;
                clauses.Add(clause);
            }
            // Multi-value scalar membership uses the same union of
            // closed intervals as an element projection. Leave other
            // scalar relations to the declaration-aware binding path.
            if (!clauses.Any(c=>c.Left.Kind!="") &&
                (clauses.Count==0 || clauses.Any(c=>c.Values==null))) return null;
            // An index that is declared nowhere is left to the general form, which refuses it.
            bool Unknown(SequenceOperand? operand) => operand?.Symbol is { } symbol && scope!=null &&
                scope.LookupDecl(symbol)==null && scope.LookupWideParam(symbol)==null && !HasMember(owner,symbol);
            if (clauses.Any(clause=>Unknown(clause.Left) || Unknown(clause.Right))) return null;
            // Report only after the whole block has matched. Other
            // constraint recognizers must be free to decline speculatively.
            if (options.ConstraintArrayLimit is int configuredLimit && scope!=null)
                foreach (var clause in clauses)
                    if (clause.Source is BinaryExpressionSyntax relation)
                    {
                        CheckReductionLimit(relation.Left,scope,sm,configuredLimit);
                        CheckReductionLimit(relation.Right,scope,sm,configuredLimit);
                    }
            return EmitSequence(body,owner,sm,clauses,null);
        }

        private UhdmNode EmitSequence(ConstraintBlockSyntax body,UhdmNode owner,SourceManager sm,
            List<SequenceClause> clauses,UhdmNode? declaration,string contract="vfe.hard_intervals.3")
        {
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=owner;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName",contract);
            block.AddListRef("Attributes",tag);

            UhdmNode Number(int number,UhdmNode parent)
            {
                var c=MakeUIntConst(number,32,true);
                c.Parent=parent;
                return c;
            }
            UhdmNode Operand(SequenceOperand target,UhdmNode parent)
            {
                if (target.Kind=="") return MakeRefObj(target.Field,
                    declaration?.Name==target.Field ? declaration : null,parent);
                var selector=db.Create(UhdmObjectType.SysFuncCall);
                selector.Parent=parent;
                selector.SetString("VpiName","vfe.array."+target.Kind);
                selector.AddListRef("Tf_call_args",MakeRefObj(target.Field,declaration,selector));
                if (target.Projection!=null) selector.AddListRef("Tf_call_args",EmitIterator(target.Projection,selector));
                if (target.Index is int index) selector.AddListRef("Tf_call_args",Number(index,selector));
                if (target.Mask is int mask) selector.AddListRef("Tf_call_args",Number(mask,selector));
                if (target.Symbol!=null) selector.AddListRef("Tf_call_args",MakeRefObj(target.Symbol,null,selector));
                return selector;
            }
            foreach (var clause in clauses)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,clause.Source,sm);
                op.SetInt("VpiOpType",clause.Code);
                op.AddListRef("Operands",Operand(clause.Left,op));
                if (clause.Values!=null)
                {
                    foreach (var (lo,hi) in clause.Values)
                    {
                        var range=db.Create(UhdmObjectType.Range);
                        range.Parent=op;
                        range.SetRef("Left_expr",Number(lo,range));
                        range.SetRef("Right_expr",Number(hi,range));
                        op.AddListRef("Operands",range);
                    }
                }
                else if (clause.Typed is { } bound)
                {
                    var number=MakeUIntConst(bound.Value,bound.Width,false);
                    number.Parent=op;
                    op.AddListRef("Operands",number);
                }
                else if (clause.Right==null && clause.Number is <0 && clause.Left.Projection!=null)
                    op.AddListRef("Operands",EmitIterator(new(UhdmVpi.VpiSubOp,
                        Children:[new(Number:0),new(Number:-clause.Number.Value)]),op));
                else if (clause.Right==null) op.AddListRef("Operands",Number(clause.Number!.Value,op));
                else if (clause.Number is int step)
                {
                    var sum=db.Create(UhdmObjectType.Operation);
                    sum.Parent=op;
                    sum.SetInt("VpiOpType",clause.StepOp);
                    sum.AddListRef("Operands",clause.State==null ? Operand(clause.Right,sum) :
                        MakeRefObj(clause.Right.Field,clause.State,sum));
                    sum.AddListRef("Operands",Number(step,sum));
                    op.AddListRef("Operands",sum);
                }
                else op.AddListRef("Operands",Operand(clause.Right,op));
                block.AddListRef("Constraint_items",op);
            }
            return block;
        }
    }
}
