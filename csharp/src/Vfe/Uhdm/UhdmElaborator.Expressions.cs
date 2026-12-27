using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using RailwayForge;
using Vfe.Diagnostics;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        private UhdmNode MakeWideOrIntConst(in ConstBits wb, SyntaxNode locSyn, UhdmNode parent, SourceManager sm)
        {
            UhdmNode c;
            if (wb.Width != 32 || !wb.IsSigned)
            {
                c = MakeBitsConst(in wb);
            }
            else
            {
                c = MakeUIntConst(wb.ToI64(), 32, true);
                c.SetRef("Typespec", GetSignedConstTs());
            }
            c.Parent = parent;
            SetLoc(c, locSyn, sm);
            return c;
        }

        // Resolve all tuple paths before building any part of a relational
        // block. At least one operand of every relation must be a target.
        private UhdmNode? JointDraw(InvocationExpressionSyntax inv, ConstraintBlockSyntax body,
            ScopeContext scope, UhdmNode owner, SourceManager sm, bool task)
        {
            if (inv.Arguments == null || inv.Attributes.Count!=0 || body.Items.Count==0) return null;
            List<List<string>> paths = [];
            List<ExpressionSyntax> targets = [];
            foreach (var arg in inv.Arguments.Parameters.Nodes)
            {
                List<string> path = [];
                if (arg is not OrderedArgumentSyntax ordered || UnwrapPropExpr(ordered.Expr) is not { } e ||
                    !CollectDottedParts(e,path) || scope.LookupDecl(path[0]) is not { } decl ||
                    paths.Any(p => p.SequenceEqual(path)) || (path.Count==1 &&
                       (decl.GetFieldBool("VpiConstantVariable") || decl.ObjectType==UhdmObjectType.ArrayVar))) return null;
                paths.Add(path);
                targets.Add(e);
            }
            if (targets.Count is <1 or >8) return null;
            int Operand(ExpressionSyntax e)
            {
                if (e is LiteralExpressionSyntax {Kind: SyntaxKind.IntegerLiteralExpression} lit)
                    return lit.Literal.RawText.Length<=10 && int.TryParse(lit.Literal.RawText,NumberStyles.None,
                        CultureInfo.InvariantCulture,out _) ? 0 : -1;
                List<string> path = [];
                if (!CollectDottedParts(e,path) || scope.LookupDecl(path[0])==null) return -1;
                return paths.Any(p => p.SequenceEqual(path)) ? 1 : path.Count==1 ? 0 : -1;
            }
            List<ExpressionSyntax> terms = [];
            bool relational = targets.Count>1 || paths[0].Count>1;
            // A false guard removes the whole block, leaving a full draw.
            ExpressionSyntax? guard = null;
            if (body.Items.Count==1 && body.Items.Items.First() is ConditionalConstraintSyntax branch)
            {
                if (relational || branch.ElseClause!=null || branch.Constraints is not ConstraintBlockSyntax arm ||
                    arm.Items.Count==0) return null;
                guard=branch.Condition;
                body=arm;
            }
            foreach (var item in body.Items.Items)
            {
                if (item is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty) return null;
                if (guard!=null) { terms.Add(term.Expr); continue; }
                if (term.Expr is not BinaryExpressionSyntax b || b.Kind is not (SyntaxKind.EqualityExpression or
                    SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression or
                    SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanEqualExpression)) return null;
                int l=Operand(b.Left), r=Operand(b.Right);
                if (b.Right is BinaryExpressionSyntax {Kind: SyntaxKind.AddExpression} sum)
                {
                    if (Operand(sum.Left)!=1 || sum.Right.Kind!=SyntaxKind.IntegerLiteralExpression ||
                        Operand(sum.Right)!=0) return null;
                    r=1;
                    relational=true;
                }
                if (l<0 || r<0 || (l!=1 && r!=1)) return null;
                relational |= (l==0 && b.Left.Kind==SyntaxKind.IdentifierName) ||
                              (r==0 && b.Right.Kind==SyntaxKind.IdentifierName);
                terms.Add(b);
            }
            var call = db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            call.SetString("VpiName",guard!=null ? "vfe.std.guarded.1" :
                relational ? "vfe.std.joint.1" : "vfe.std.randomize.1");
            SetLoc(call,inv,sm);
            call.SetRef("Prefix",LowerExpr(targets[0],scope,call,sm));
            if (guard!=null) call.AddListRef("Tf_call_args",LowerExpr(guard,scope,call,sm));
            for (int i=1;i<targets.Count;i++) call.AddListRef("Tf_call_args",LowerExpr(targets[i],scope,call,sm));
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=call;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            call.SetRef("With",block);
            foreach (var b in terms) block.AddListRef("Constraint_items",LowerExpr(b,scope,block,sm));
            return call;
        }

        // Lower single scalar relations without resolving bare names in
        // caller scope. Only explicit local:: captures get a caller binding.
        // Validate the repeated prefix structurally. Keep the constant
        // child selection as a receiver-relative UHDM path.
        private UhdmNode? HandleSlot(ExpressionSyntax receiver, ConstraintBlockSyntax body,
            ScopeContext scope, UhdmNode owner, SourceManager sm, bool task)
        {
            static bool Split(ExpressionSyntax e,List<(string Name,ExpressionSyntax? Index)> path)
            {
                if (path.Count>=3) return false;
                switch (e)
                {
                    case ElementSelectExpressionSyntax s when s.Select.Selector is BitSelectSyntax sub &&
                        sub.Expr.Kind is SyntaxKind.IdentifierName or SyntaxKind.IntegerLiteralExpression:
                        if (!Split(s.Left,path) || path.Count==0 || path[^1].Index!=null) return false;
                        path[^1]=(path[^1].Name,sub.Expr);
                        return true;
                    case ScopedNameSyntax d when d.Separator.Kind==TokenKind.Dot:
                        return Split(d.Left,path) && Split(d.Right,path);
                    case MemberAccessExpressionSyntax m:
                        if (!Split(m.Left,path)) return false;
                        path.Add((m.Name.ValueText,null));
                        return true;
                    case IdentifierNameSyntax n:
                        path.Add((n.Identifier.ValueText,null));
                        return true;
                    case IdentifierSelectNameSyntax sel when sel.Selectors.Count==1 &&
                        sel.Selectors[0].Selector is BitSelectSyntax bit &&
                        bit.Expr.Kind is SyntaxKind.IdentifierName or SyntaxKind.IntegerLiteralExpression:
                        path.Add((sel.Identifier.ValueText,bit.Expr));
                        return true;
                    default: return false;
                }
            }
            static string? Key(ExpressionSyntax? e) => e switch {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                LiteralExpressionSyntax l => l.Literal.RawText,
                _ => null
            };
            static bool Decimal(ExpressionSyntax e) => e is LiteralExpressionSyntax l &&
                l.Kind==SyntaxKind.IntegerLiteralExpression && l.Literal.RawText.Length<=10 &&
                int.TryParse(l.Literal.RawText,NumberStyles.None,CultureInfo.InvariantCulture,out _);
            List<(string Name,ExpressionSyntax? Index)> root=[];
            if (!Split(receiver,root) || root.Count!=1 || scope.LookupDecl(root[0].Name)==null ||
                body.Items.Count==0) return null;
            List<(BinaryExpressionSyntax Expr,string Array,ExpressionSyntax Index,string Member)> terms=[];
            foreach (var item in body.Items.Items)
            {
                if (item is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty ||
                    term.Expr is not BinaryExpressionSyntax b || b.Attributes.Count!=0 ||
                    b.Kind is not (SyntaxKind.EqualityExpression or SyntaxKind.LessThanExpression or
                        SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanExpression or
                        SyntaxKind.GreaterThanEqualExpression)) return null;
                List<(string Name,ExpressionSyntax? Index)> parts=[];
                if (!Split(b.Left,parts) || parts.Count is <2 or >3 || parts[^1].Index!=null ||
                    parts[^2].Index is not { } index || !Decimal(index)) return null;
                if (parts.Count==3 && (parts[0].Name!=root[0].Name ||
                    Key(parts[0].Index)!=Key(root[0].Index))) return null;
                if (!Decimal(b.Right) && (b.Right is not IntegerVectorExpressionSyntax v ||
                    v.Size.IsEmpty || !v.Base.RawText.Equals("'d",StringComparison.OrdinalIgnoreCase) ||
                    v.Value.RawText.Length==0 || !v.Value.RawText.All(char.IsAsciiDigit))) return null;
                terms.Add((b,parts[^2].Name,index,parts[^1].Name));
            }
            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            SetLoc(call,receiver,sm);
            call.SetString("VpiName","randomize");
            call.SetRef("Prefix",LowerExpr(receiver,scope,call,sm));
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=call;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            call.SetRef("With",block);
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=block;
            attr.SetString("VpiName","vfe.handle_slot.1");
            block.AddListRef("Attributes",attr);
            foreach (var (expr,array,index,member) in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,expr,sm);
                op.SetInt("VpiOpType",BinaryVpiOp(expr.Kind));
                var path=db.Create(UhdmObjectType.HierPath);
                path.Parent=op;
                SetLoc(path,expr.Left,sm);
                var slot=db.Create(UhdmObjectType.BitSelect);
                slot.Parent=path;
                slot.SetString("VpiName",array);
                slot.SetRef("VpiIndex",LowerExpr(index,scope,slot,sm));
                path.AddListRef("Path_elems",slot);
                path.AddListRef("Path_elems",MakeRefObj(member,null,path));
                op.AddListRef("Operands",path);
                op.AddListRef("Operands",LowerExpr(expr.Right,scope,op,sm));
                block.AddListRef("Constraint_items",op);
            }
            return call;
        }

        // A declared projection can change the retained prefix before
        // the foreach. Its loop and equality must bind the same container.
        private UhdmNode? HandleBlock(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count is <1 or >2) return null;
            LoopConstraintSyntax? loop=null;
            BinaryExpressionSyntax? size=null;
            foreach (var item in body.Items.Items)
            {
                if (item is LoopConstraintSyntax row && loop==null) loop=row;
                else if (size==null && item is ExpressionConstraintSyntax
                    {Expr:BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression} eq} term && term.Soft.IsEmpty &&
                    eq.Attributes.Count==0 && DecimalArgument(eq.Right) is >=0 and <int.MaxValue)
                    size=eq;
                else return null;
            }
            if (loop?.LoopList.ArrayName is not IdentifierNameSyntax name ||
                scope.LookupDecl(name.Identifier.ValueText) is not {ObjectType:UhdmObjectType.ArrayVar} array ||
                array.Parent!=cls || array.GetFieldInt("VpiRandType")!=2 || !array.GetFieldBool("VpiAutomatic") ||
                array.GetFieldInt("VpiArrayType") is not (UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray) ||
                array.GetFieldList("Variables").FirstOrDefault()?.ObjectType!=UhdmObjectType.ClassVar ||
                size!=null && (SequenceMethod(size.Left,out var target)!="size" || target!=array.Name)) return null;
            return HandleForeach(null,body,loop,scope,cls,sm,false,array,size);
        }

        // Keep exactly one binder for the element projection. Reject
        // any foreign subscript before attaching operations to the graph.
        private UhdmNode? HandleForeach(ExpressionSyntax? receiver, ConstraintBlockSyntax body,
            LoopConstraintSyntax clause, ScopeContext scope, UhdmNode owner, SourceManager sm, bool task,
            UhdmNode? arrayDecl=null,BinaryExpressionSyntax? size=null)
        {
            var list=clause.LoopList;
            if (receiver!=null && (receiver is not IdentifierNameSyntax root || scope.LookupDecl(root.Identifier.ValueText)==null) ||
                list.ArrayName is not IdentifierNameSyntax array || list.LoopVariables.Count!=1 ||
                list.LoopVariables.FirstNode is not IdentifierNameSyntax index) return null;
            var members=arrayDecl?.GetFieldList("Variables").Single().GetFieldRef("Typespec")?
                .GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn")?.GetFieldList("Variables");
            ConstraintItemSyntax[] rows=clause.Constraints is ConstraintBlockSyntax arm ?
                arm.Items.Items : [clause.Constraints];
            if (rows.Length==0 || arrayDecl!=null && members==null) return null;
            var name=array.Identifier.ValueText;
            var key=index.Identifier.ValueText;
            if (name==key || name.Length==0 || key.Length==0) return null;
            List<(BinaryExpressionSyntax Expr,string Field)> terms=[];
            foreach (var item in rows)
            {
                if (item is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty ||
                    term.Expr is not BinaryExpressionSyntax b || b.Attributes.Count!=0 ||
                    b.Kind is not (SyntaxKind.EqualityExpression or SyntaxKind.LessThanExpression or
                        SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanExpression or
                        SyntaxKind.GreaterThanEqualExpression) ||
                    b.Right is not LiteralExpressionSyntax { Kind: SyntaxKind.IntegerLiteralExpression } value ||
                    value.Literal.RawText.Length>10 || !int.TryParse(value.Literal.RawText,NumberStyles.None,
                        CultureInfo.InvariantCulture,out _)) return null;
                ExpressionSyntax target;
                string field;
                if (b.Left is ScopedNameSyntax dot && dot.Separator.Kind==TokenKind.Dot &&
                    dot.Right is IdentifierNameSyntax member)
                {
                    target=dot.Left;
                    field=member.Identifier.ValueText;
                }
                else if (b.Left is MemberAccessExpressionSyntax access)
                {
                    target=access.Left;
                    field=access.Name.ValueText;
                }
                else return null;
                if (target is not IdentifierSelectNameSyntax path || path.Identifier.ValueText!=name ||
                    path.Selectors.Count!=1 || path.Selectors[0].Selector is not BitSelectSyntax bit ||
                    bit.Expr is not IdentifierNameSyntax sub || sub.Identifier.ValueText!=key ||
                    field.Length==0) return null;
                if (members!=null && members.Count(v=>v.Name==field && v.GetFieldInt("VpiRandType")==2)!=1) return null;
                terms.Add((b,field));
            }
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
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=block;
            attr.SetString("VpiName",arrayDecl==null ? "vfe.handle_foreach.1":"vfe.handle_members.1");
            block.AddListRef("Attributes",attr);
            var group=db.Create(UhdmObjectType.ConstrForeach);
            group.Parent=block;
            SetLoc(group,clause,sm);
            block.AddListRef("Constraint_items",group);
            group.SetRef("Variable",MakeRefObj(name,arrayDecl,group));
            if (size!=null)
            {
                var equal=db.Create(UhdmObjectType.Operation);
                equal.Parent=block;
                SetLoc(equal,size,sm);
                equal.SetInt("VpiOpType",UhdmVpi.VpiEqOp);
                var length=db.Create(UhdmObjectType.FuncCall);
                length.SetString("VpiName","vfe.array.size");
                length.Parent=equal;
                length.AddListRef("Tf_call_args",MakeRefObj(name,arrayDecl,length));
                equal.AddListRef("Operands",length);
                equal.AddListRef("Operands",LowerExpr(size.Right,scope,equal,sm));
                block.AddListRef("Constraint_items",equal);
            }
            var binder=db.Create(UhdmObjectType.IntVar);
            binder.Parent=group;
            binder.SetString("VpiName",key);
            group.AddListRef("VpiLoopVars",binder);
            foreach (var (expr,field) in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=group;
                SetLoc(op,expr,sm);
                op.SetInt("VpiOpType",BinaryVpiOp(expr.Kind));
                var lhs=MakeRefObj(field,members?.First(v=>v.Name==field),op);
                SetLoc(lhs,expr.Left,sm);
                op.AddListRef("Operands",lhs);
                op.AddListRef("Operands",LowerExpr(expr.Right,scope,op,sm));
                group.AddListRef("Constraint_exprs",op);
            }
            return call ?? block;
        }

        // Interval constraints require an exact known unsigned bound. Do
        // not erase X/Z, signedness, or high bits the solver cannot represent.
        private static (uint Value,int Width)? SizedBound(ExpressionSyntax expr)
        {
            if (expr is not IntegerVectorExpressionSyntax v ||
                !int.TryParse(v.Size.RawText,NumberStyles.None,CultureInfo.InvariantCulture,out int width) ||
                width is <1 or >32 || v.Base.RawText.Length!=2 || v.Value.RawText.Length==0) return null;
            uint radix=char.ToLowerInvariant(v.Base.RawText[1]) switch
            {
                'b'=>2, 'o'=>8, 'd'=>10, 'h'=>16, _=>0
            };
            if (radix==0 || v.Value.RawText[0]=='_') return null;
            ulong value=0;
            foreach (char raw in v.Value.RawText)
            {
                if (raw=='_') continue;
                char digit=char.ToLowerInvariant(raw);
                uint d=digit is >= '0' and <= '9' ? (uint)(digit-'0') :
                    digit is >= 'a' and <= 'f' ? (uint)(digit-'a'+10) : uint.MaxValue;
                if (d>=radix) return null;
                value=value*radix+d;
                if (value>=(1UL<<width)) return null;
            }
            return ((uint)value,width);
        }

        // A field in an inline constraint belongs to the randomized object.
        // Defer binding until its class is known, including explicit this.x.
        private UhdmNode? ReceiverBounds(ExpressionSyntax? receiver, ConstraintBlockSyntax body,
            ScopeContext scope, UhdmNode owner, SourceManager sm, bool task, string? selected=null,
            bool declaration=false)
        {
            if (body.Items.Count==0) return null;
            if (!declaration && selected==null &&
                (DeclaredRange(body,owner,sm) ?? SequenceBlock(body,owner,sm)) is { } range)
            {
                var draw=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
                draw.Parent=owner;
                SetLoc(draw,(SyntaxNode?)receiver ?? body,sm);
                draw.SetString("VpiName","randomize");
                draw.SetRef("Prefix",receiver==null ? MakeRefObj("this",null,draw) : LowerExpr(receiver,scope,draw,sm));
                SetLoc(range,body,sm);
                range.Parent=draw;
                draw.SetRef("With",range);
                return draw;
            }
            List<(BinaryExpressionSyntax Expr,string Field,int Width,uint Value,string? Peer)> terms=[];
            bool Collect(ExpressionSyntax e)
            {
                if (e is not BinaryExpressionSyntax b || b.Attributes.Count!=0) return false;
                if (b.Kind==SyntaxKind.LogicalAndExpression)
                    return Collect(b.Left) && Collect(b.Right);
                if (b.Kind is not (SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or
                        SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression or
                        SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression)) return false;
                // Explicit lists currently support decimal int intervals only.
                if (selected!=null)
                {
                    if (b.Left is not IdentifierNameSyntax id || id.Identifier.ValueText!=selected ||
                        b.Kind==SyntaxKind.InequalityExpression ||
                        b.Right is not LiteralExpressionSyntax { Kind: SyntaxKind.IntegerLiteralExpression } n ||
                        !int.TryParse(n.Literal.RawText,NumberStyles.None,CultureInfo.InvariantCulture,out int bound))
                        return false;
                    terms.Add((b,selected,32,(uint)bound,null));
                    return true;
                }
                // Preserve a negative unsized decimal as the signed
                // 32-bit pattern expected by the typed comparison reader.
                if (!declaration && b.Left is IdentifierNameSyntax dest &&
                    b.Right.Kind==SyntaxKind.UnaryMinusExpression && SignedDecimalArgument(b.Right) is int neg)
                {
                    terms.Add((b,dest.Identifier.ValueText,32,unchecked((uint)neg),null));
                    return true;
                }
                // Decimal exclusions use the signed comparison path. Keep
                // ordinary decimal intervals on their existing contract.
                if (b.Left is IdentifierNameSyntax lhs &&
                    b.Right is LiteralExpressionSyntax { Kind: SyntaxKind.IntegerLiteralExpression } number)
                {
                    var raw=number.Literal.RawText;
                    if (raw.Length is <1 or >10 ||
                        !int.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out int limit))
                        return false;
                    terms.Add((b,lhs.Identifier.ValueText,32,(uint)limit,null));
                    return true;
                }
                // Only a declared formal in this class scope is constant
                // here. Never fold a caller variable with the same spelling.
                if (declaration && b.Left is IdentifierNameSyntax property && b.Right is IdentifierNameSyntax formal &&
                    scope.Params.TryGetValue(formal.Identifier.ValueText,out long parameter) &&
                    parameter is >=0 and <=int.MaxValue)
                {
                    terms.Add((b,property.Identifier.ValueText,32,(uint)parameter,null));
                    return true;
                }
                // Both names are resolved against the specialized receiver.
                if (b.Left is IdentifierNameSyntax left && b.Right is IdentifierNameSyntax right &&
                    (b.Kind is SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression ||
                     declaration && b.Kind is SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanEqualExpression))
                {
                    terms.Add((b,left.Identifier.ValueText,0,0,right.Identifier.ValueText));
                    return true;
                }
                if (SizedBound(b.Right) is not { } endpoint) return false;
                var (value,width)=endpoint;
                string? name=b.Left switch
                {
                    IdentifierNameSyntax n => n.Identifier.ValueText,
                    ScopedNameSyntax d when d.Left.Kind==SyntaxKind.ThisHandle && d.Separator.Kind==TokenKind.Dot &&
                        d.Right is IdentifierNameSyntax member => member.Identifier.ValueText,
                    MemberAccessExpressionSyntax m when m.Left.Kind==SyntaxKind.ThisHandle => m.Name.ValueText,
                    _ => null
                };
                if (string.IsNullOrEmpty(name)) return false;
                terms.Add((b,name,width,value,null));
                return true;
            }
            // A single soft expression is one priority unit. Never
            // decompose a conjunction into independently removable terms.
            bool preference=declaration && body.Items.Count==1 && body.Items[0] is ExpressionConstraintSyntax single &&
                !single.Soft.IsEmpty;
            foreach (var item in body.Items.Items)
                if (item is not ExpressionConstraintSyntax term || (!term.Soft.IsEmpty && !preference) || !Collect(term.Expr))
                    return null;
            if (preference && (terms.Count!=1 || terms[0].Peer!=null)) return null;
            bool order=terms[0].Peer!=null;
            if (terms.Any(t => (t.Peer!=null)!=order)) return null;
            // Both declarations and inline calls own the same comparison
            // graph. A declaration must not manufacture a synthetic call.
            UhdmNode? call=null;
            if (!declaration)
            {
                call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
                call.Parent=owner;
                SetLoc(call,(SyntaxNode?)receiver ?? body,sm);
                call.SetString("VpiName","randomize");
                call.SetRef("Prefix",receiver==null ? MakeRefObj("this",null,call) : LowerExpr(receiver,scope,call,sm));
                if (selected!=null) call.AddListRef("Tf_call_args",MakeRefObj(selected,null,call));
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=call ?? owner;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            call?.SetRef("With",block);
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=block;
            bool typed=terms.Any(t => t.Expr.Kind==SyntaxKind.InequalityExpression ||
                t.Expr.Right.Kind is SyntaxKind.IntegerVectorExpression or SyntaxKind.UnaryMinusExpression);
            bool inclusive=order && terms.Any(t=>t.Expr.Kind is SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanEqualExpression);
            attr.SetString("VpiName",inclusive ? "vfe.member_bounds.1" :
                preference ? "vfe.soft_intervals.4" : order ? "vfe.field_order.1" : selected!=null ? "vfe.object.field.1" :
                typed ? "vfe.hard_intervals.4" : "vfe.hard_intervals.1");
            block.AddListRef("Attributes",attr);
            foreach (var (expr,field,width,value,peer) in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,expr,sm);
                op.SetInt("VpiOpType",BinaryVpiOp(expr.Kind));
                var c=peer!=null ? MakeRefObj(peer,null,op) : MakeUIntConst(value,width,
                    expr.Right.Kind is SyntaxKind.IntegerLiteralExpression or SyntaxKind.IdentifierName or SyntaxKind.UnaryMinusExpression);
                if (expr.Right.Kind==SyntaxKind.UnaryMinusExpression)
                    c.SetString("VpiDecompile",unchecked((int)value).ToString(CultureInfo.InvariantCulture));
                c.Parent=op;
                SetLoc(c,expr.Right,sm);
                op.AddListRef("Operands",MakeRefObj(field,null,op));
                op.AddListRef("Operands",c);
                block.AddListRef("Constraint_items",op);
            }
            return call ?? block;
        }

        private UhdmNode? ObjectRelation(ExpressionSyntax receiver, ConstraintBlockSyntax body,
            ScopeContext scope, UhdmNode owner, SourceManager sm, bool task)
        {
            List<string> names=[], path=[];
            if (body.Items.Count!=1) return null;
            var item=body.Items.Items.First();
            if (item is LoopConstraintSyntax clause)
                return HandleForeach(receiver,body,clause,scope,owner,sm,task);
            // Contract .8 stores a selector comparison followed by its
            // conditional equality, without an implicit else constraint.
            List<string> selector=[];
            BinaryExpressionSyntax? guard=null;
            if (item is ConditionalConstraintSyntax branch)
            {
                if (branch.ElseClause!=null || branch.Condition is not BinaryExpressionSyntax test ||
                    test.Kind!=SyntaxKind.EqualityExpression ||
                    test.Right is not LiteralExpressionSyntax { Kind: SyntaxKind.IntegerLiteralExpression } value ||
                    value.Literal.RawText.Length>10 || !int.TryParse(value.Literal.RawText,NumberStyles.None,
                        CultureInfo.InvariantCulture,out _) ||
                    !CollectDottedParts(test.Left,selector) || selector.Count==0) return null;
                guard=test;
                item=branch.Constraints;
            }
            if (item is not ExpressionConstraintSyntax term ||
                !term.Soft.IsEmpty || term.Expr is not BinaryExpressionSyntax b ||
                b.Kind is not (SyntaxKind.EqualityExpression or SyntaxKind.LessThanExpression or
                    SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanExpression or
                    SyntaxKind.GreaterThanEqualExpression) ||
                !CollectDottedParts(receiver,names) || names.Count==0 || scope.LookupDecl(names[0])==null ||
                (guard!=null && (b.Kind!=SyntaxKind.EqualityExpression || (selector.Count>1 &&
                    (selector.Count!=names.Count+1 || !selector.Take(names.Count).SequenceEqual(names))))) ||
                !CollectDottedParts(b.Left,path) || path.Count==0 ||
                (path.Count>1 && (path.Count!=names.Count+1 || !path.Take(names.Count).SequenceEqual(names)))) return null;
            UhdmNode? input=null;
            string? name=null;
            if (b.Right is LiteralExpressionSyntax { Kind: SyntaxKind.IntegerLiteralExpression } lit)
            {
                if (lit.Literal.RawText.Length>10 || !int.TryParse(lit.Literal.RawText, NumberStyles.None,
                        CultureInfo.InvariantCulture,out _)) return null;
            }
            else if (b.Kind!=SyntaxKind.EqualityExpression) return null;
            else if (b.Right is ScopedNameSyntax local && local.Left.Kind==SyntaxKind.LocalScope &&
                     local.Separator.Kind==TokenKind.DoubleColon && local.Right is IdentifierNameSyntax key)
            {
                name=key.Identifier.ValueText;
                input=scope.LookupDecl(name);
                if (input?.ObjectType!=UhdmObjectType.IntVar) return null;
                // An explicit local:: bypasses receiver lookup, including
                // when both instances inherit the same declaration.
                if (input.Parent?.ObjectType==UhdmObjectType.ClassDefn)
                {
                    if (!HasCallerInstance(scope) || !input.GetFieldBool("VpiAutomatic")) return null;
                }
                else if (input.Parent?.ObjectType!=UhdmObjectType.ModuleInst) return null;
            }
            else if (b.Right is IdentifierNameSyntax id && scope.LookupEnum(id.Identifier.ValueText)==null)
                name=id.Identifier.ValueText;
            else return null;

            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            SetLoc(call,receiver,sm);
            call.SetString("VpiName","randomize");
            call.SetRef("Prefix",LowerExpr(receiver,scope,call,sm));
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=call;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            call.SetRef("With",block);
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=block;
            attr.SetString("VpiName",guard!=null ? "vfe.hard_intervals.8" :
                path.Count==1 && name==null ? "vfe.hard_intervals.1" : "vfe.hard_intervals.7");
            block.AddListRef("Attributes",attr);
            if (guard!=null)
            {
                var check=db.Create(UhdmObjectType.Operation);
                check.Parent=block;
                SetLoc(check,guard,sm);
                check.SetInt("VpiOpType",BinaryVpiOp(guard.Kind));
                var keyRef=selector.Count==1 ? MakeRefObj(selector[0],null,check) : LowerExpr(guard.Left,scope,check,sm);
                SetLoc(keyRef,guard.Left,sm);
                check.AddListRef("Operands",keyRef);
                check.AddListRef("Operands",LowerExpr(guard.Right,scope,check,sm));
                block.AddListRef("Constraint_items",check);
            }
            var op=db.Create(UhdmObjectType.Operation);
            op.Parent=block;
            SetLoc(op,b,sm);
            op.SetInt("VpiOpType",BinaryVpiOp(b.Kind));
            var left=path.Count==1 ? MakeRefObj(path[0],null,op) : LowerExpr(b.Left,scope,op,sm);
            var right=name==null ? LowerExpr(b.Right,scope,op,sm) : MakeRefObj(name,input,op);
            SetLoc(left,b.Left,sm);
            SetLoc(right,b.Right,sm);
            op.AddListRef("Operands",left);
            op.AddListRef("Operands",right);
            block.AddListRef("Constraint_items",op);
            return call;
        }

        // Whether a constraint such as `1 == 1` is made of literals only and always
        // holds, so that it restricts nothing. A name could be a class property.
        private bool IsTrueLiteral(ConstraintItemSyntax item, ScopeContext scope)
        {
            if (item is not ExpressionConstraintSyntax { Expr: var expr }) return false;
            bool named = false;
            SyntaxPrinter.VisitTokens(expr, token => named |= token.Kind is TokenKind.Identifier or TokenKind.SystemIdentifier);
            return !named && !HasUnknownBits(expr, scope) && EvalConst(expr, scope) is not (null or 0);
        }

        // A single selected draw shares one bound path with its predicate.
        // Preserve terminal indices separately so the runtime samples once.
        private UhdmNode? SelectedDraw(ArrayOrRandomizeMethodExpressionSyntax aw, ScopeContext scope,
            UhdmNode owner, SourceManager sm, bool task)
        {
            var draw = SpecializedDraw(aw, scope, owner, sm, task);
            // Keep the source, in case the class turns out to need the general solver.
            if (draw?.Name == "randomize" && draw.GetFieldRef("With") is { ObjectType: UhdmObjectType.Constraint } block &&
                aw is { Args: null, Constraints: { } body, Method: InvocationExpressionSyntax invocation } && ListedVariables(invocation) != null &&
                block.GetFieldList("Attributes").FirstOrDefault()?.Name != GeneralRuleTag)
                drawSites.Add(new(draw, (invocation.Left as MemberAccessExpressionSyntax)?.Left, body, scope, sm, false));
            return draw;
        }

        private UhdmNode? SpecializedDraw(ArrayOrRandomizeMethodExpressionSyntax aw, ScopeContext scope,
            UhdmNode owner, SourceManager sm, bool task)
        {
            if (aw.Method is not InvocationExpressionSyntax inv || aw.Constraints is not { } body) return null;
            var restricting = Array.FindAll(body.Items.Items, item => !IsTrueLiteral(item, scope));
            if (restricting.Length == 0 && aw.Args == null && inv.Attributes.Count == 0 &&
                (MethodCall(inv.Left, inv.Arguments, scope, owner, sm, task) ??
                 (task ? null : LowerExpr(inv, scope, owner, sm))) is { } unrestricted) return unrestricted;
            if (restricting.Length > 0 && restricting.Length < body.Items.Items.Length)
            {
                body = new ConstraintBlockSyntax(body.OpenBrace, new SyntaxList<ConstraintItemSyntax>(restricting), body.CloseBrace);
                aw = new ArrayOrRandomizeMethodExpressionSyntax(aw.Method, aw.With, aw.Args, body);
            }
            if (inv.Left is IdentifierNameSyntax bare && bare.Identifier.ValueText=="randomize" &&
                InClass(scope))
            {
                if (aw.Args==null && inv.Attributes.Count==0)
                {
                    if (inv.Arguments?.Parameters.Count==1 &&
                        inv.Arguments.Parameters.FirstNode is OrderedArgumentSyntax propertyArg &&
                        UnwrapPropExpr(propertyArg.Expr) is IdentifierNameSyntax property &&
                        ReceiverBounds(null,body,scope,owner,sm,task,property.Identifier.ValueText) is { } field)
                        return field;
                    if (inv.Arguments?.Parameters.Count==0 &&
                        (InputEqualities(aw,body,scope,owner,sm,task) ??
                         ReceiverBounds(null,body,scope,owner,sm,task)) is { } implicitCall) return implicitCall;
                }
                if (aw.Args==null && inv.Attributes.Count==0 && ListedVariables(inv)!=null && HasCallerInstance(scope))
                    return GeneralDraw(null,aw,body,scope,owner,sm,task);
                var bad=db.Create(task ? UhdmObjectType.UnsupportedStmt : UhdmObjectType.UnsupportedExpr);
                bad.Parent=owner;
                SetLoc(bad,inv,sm);
                AddError($"VFE_UNSUPPORTED_INLINE_CONSTRAINT {bad.File}:{bad.LineNo} unsupported implicit receiver");
                return bad;
            }
            if (inv.Left is MemberAccessExpressionSyntax method && method.Name.ValueText=="randomize" &&
                inv.Arguments?.Parameters.Count==0)
            {
                if (inv.Attributes.Count==0 && aw.Args==null && method.Left is IdentifierNameSyntax instance &&
                    scope.LookupDecl(instance.Identifier.ValueText)?.GetFieldRef("Typespec")?
                        .GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn") is { } cls &&
                    orderedClasses.Contains(cls))
                {
                    var request=MethodCall(method,inv.Arguments,scope,owner,sm,task)!;
                    if (body.Items.Count==0) return request;
                    if (OrderedBlock(body,scope,request,sm,true) is not { } ordered) return GeneralDraw(method.Left,aw,body,scope,owner,sm,task);
                    request.SetRef("With",ordered);
                    return request;
                }
                if (inv.Attributes.Count==0 &&
                    FilteredOrder(aw,method.Left,body,scope,owner,sm,task) is { } filtered) return filtered;
                // An empty block adds nothing to the constraints of the object's own class.
                if (body.Items.Count==0 && aw.Args==null && inv.Attributes.Count==0)
                    return MethodCall(method,inv.Arguments,scope,owner,sm,task)!;
                if (aw.Args==null && inv.Attributes.Count==0 &&
                    (InputEqualities(aw,body,scope,owner,sm,task,method.Left) ??
                     UnsignedRelations(method.Left,body,scope,owner,sm,task) ??
                     ReceiverBounds(method.Left,body,scope,owner,sm,task) ??
                     HandleSlot(method.Left,body,scope,owner,sm,task) ??
                     ScopedPredicate(method.Left,body,scope,owner,sm,task) ??
                     ObjectRelation(method.Left,body,scope,owner,sm,task) ??
                     ObjectGraph(body,scope,owner,sm,method.Left,task) ??
                     EnumPins(method.Left,body,scope,owner,sm,task)) is { } relation) return relation;
                if (aw.Args==null && inv.Attributes.Count==0) return GeneralDraw(method.Left,aw,body,scope,owner,sm,task);
                var bad=db.Create(task ? UhdmObjectType.UnsupportedStmt : UhdmObjectType.UnsupportedExpr);
                bad.Parent=owner;
                SetLoc(bad,inv,sm);
                AddError($"VFE_UNSUPPORTED_INLINE_CONSTRAINT {bad.File}:{bad.LineNo} unsupported object relation");
                return bad;
            }
            if (aw.Args==null && inv.Attributes.Count==0 &&
                inv.Left is MemberAccessExpressionSyntax m && m.Name.ValueText=="randomize" && ListedVariables(inv) is { Count: >0 } listed &&
                // A selected handle has a plan of its own below.
                (listed.Count>1 || m.Left is not IdentifierNameSyntax || body.Items.Items.FirstOrDefault() is ExpressionConstraintSyntax { Expr: BinaryExpressionSyntax }))
                return (listed is [var single] && single!="null" ? ReceiverBounds(m.Left,body,scope,owner,sm,task,single) : null) ??
                    GeneralDraw(m.Left,aw,body,scope,owner,sm,task);
            // Keep explicit handle predicates distinct from writable scope draws.
            var receiver = inv.Left is MemberAccessExpressionSyntax { Left: IdentifierNameSyntax idRoot } member &&
                member.Name.ValueText == "randomize" && inv.Arguments?.Parameters.Count == 1
                ? idRoot.Identifier.ValueText : null;
            if (receiver == null && (inv.Left is not ScopedNameSyntax sc || sc.Separator.Kind != TokenKind.DoubleColon ||
                ExtractNameText(sc.Left) != "std" || ExtractNameText(sc.Right) != "randomize")) return null;
            UhdmNode Reject()
            {
                if (receiver == null && aw.Args == null && inv.Attributes.Count == 0 &&
                    GeneralScopeDraw(inv,body,scope,owner,sm,task) is { } solved) return solved;
                if (receiver != null && aw.Args == null && inv.Attributes.Count == 0 && ListedVariables(inv) != null)
                    return GeneralDraw(((MemberAccessExpressionSyntax)inv.Left).Left,aw,body,scope,owner,sm,task);
                var bad = db.Create(task ? UhdmObjectType.UnsupportedStmt : UhdmObjectType.UnsupportedExpr);
                bad.Parent = owner;
                SetLoc(bad, inv, sm);
                AddError($"VFE_UNSUPPORTED_SCOPE_RANDOMIZE {bad.File}:{bad.LineNo} invalid selected target or membership predicate");
                return bad;
            }
            static bool Path(ExpressionSyntax e, List<string> names, List<ExpressionSyntax> indices)
            {
                bool Index(ElementSelectSyntax s)
                {
                    if (s.Selector is not BitSelectSyntax bit ||
                        bit.Expr.Kind is not (SyntaxKind.IdentifierName or SyntaxKind.IntegerLiteralExpression)) return false;
                    indices.Add(bit.Expr);
                    return true;
                }
                if (e is ElementSelectExpressionSyntax es) return Path(es.Left,names,indices) && Index(es.Select);
                if (e is ScopedNameSyntax dot)
                    return dot.Separator.Kind == TokenKind.Dot && CollectDottedParts(dot.Left,names) && Path(dot.Right,names,indices);
                if (e is IdentifierSelectNameSyntax id)
                {
                    names.Add(id.Identifier.ValueText);
                    for (int i=0; i<id.Selectors.Count; ++i) if (!Index(id.Selectors[i])) return false;
                    return true;
                }
                return CollectDottedParts(e,names);
            }
            if (receiver == null && aw.Args == null && (ScopeEach(inv,body,scope,owner,sm,task) ??
                JointDraw(inv,body,scope,owner,sm,task) ??
                ScopeTuple(inv,body,scope,owner,sm,task)) is { } joint)
            {
                if (joint.GetFieldRef("With") is { } plan) SpareScopeRules(plan,body,scope,sm);
                return joint;
            }
            if (aw.Args != null || inv.Attributes.Count != 0 || inv.Arguments?.Parameters.Count != 1 ||
                inv.Arguments.Parameters.FirstNode is not OrderedArgumentSyntax arg ||
                UnwrapPropExpr(arg.Expr) is not { } value || body.Items.Count != 1 ||
                body.Items[0] is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty ||
                term.Expr is not InsideExpressionSyntax inside || inside.Ranges.ValueRanges.Count != 1 ||
                inside.Ranges.ValueRanges.FirstNode is not { } item) return Reject();
            List<string> target = [], predicate = [], source = [];
            List<ExpressionSyntax> indices = [], other = [];
            if (!Path(inside.Expr,predicate,other)) return Reject();
            if (receiver != null)
            {
                if (value is not IdentifierNameSyntax handle || predicate.Count!=2 ||
                    predicate[0]!=handle.Identifier.ValueText || other.Count==0 ||
                    other.Any(ix => ix.Kind!=SyntaxKind.IntegerLiteralExpression) ||
                    item is not ValueRangeExpressionSyntax) return Reject();
                target.Add(receiver);
                target.AddRange(predicate);
                indices.AddRange(other);
            }
            else if (!Path(value,target,indices) || !target.SequenceEqual(predicate) || indices.Count != other.Count)
                return Reject();
            if (scope.LookupDecl(target[0]) is not { } decl) return Reject();
            for (int i=0; i<indices.Count; ++i)
            {
                if (indices[i].Kind != other[i].Kind) return Reject();
                if (indices[i] is IdentifierNameSyntax id)
                {
                    if (scope.LookupDecl(id.Identifier.ValueText) == null ||
                        id.Identifier.ValueText != ((IdentifierNameSyntax)other[i]).Identifier.ValueText) return Reject();
                }
                else if (((LiteralExpressionSyntax)indices[i]).Literal.RawText !=
                         ((LiteralExpressionSyntax)other[i]).Literal.RawText) return Reject();
            }
            static bool Bound(ExpressionSyntax e, out int n)
            {
                n = 0;
                return e is LiteralExpressionSyntax { Kind: SyntaxKind.IntegerLiteralExpression } lit &&
                    lit.Literal.RawText.Length <= 10 &&
                    int.TryParse(lit.Literal.RawText, NumberStyles.None, CultureInfo.InvariantCulture, out n);
            }
            int lo=0, hi=0;
            if (item is ValueRangeExpressionSyntax range)
            {
                if (range.Op.RawText != ":" || !Bound(range.Left,out lo) || !Bound(range.Right,out hi) || lo>hi)
                    return Reject();
            }
            else if (!CollectDottedParts(item,source) || scope.LookupDecl(source[0]) == null) return Reject();
            if (target.Count == 1 && (decl.GetFieldBool("VpiConstantVariable") ||
                (indices.Count != 0) != (decl.ObjectType == UhdmObjectType.ArrayVar))) return Reject();

            UhdmNode Reference(List<string> path, UhdmNode parent, ExpressionSyntax loc)
            {
                var root = scope.LookupDecl(path[0]);
                var node = path.Count == 1 ? MakeRefObj(path[0],root,parent) : db.Create(UhdmObjectType.HierPath);
                node.Parent = parent;
                SetLoc(node,loc,sm);
                if (path.Count > 1)
                    for (int i=0; i<path.Count; ++i)
                        node.AddListRef("Path_elems",MakeRefObj(path[i],i==0 ? root : null,node));
                return node;
            }
            var call = db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent = owner;
            SetLoc(call,inv,sm);
            call.SetString("VpiName",receiver != null ? "vfe.object.selection.1" : target.Count == 1 && indices.Count == 0 && source.Count < 2
                ? "vfe.std.randomize.1" : "vfe.std.randomize.2");
            var prefix = Reference(target,call,value);
            call.SetRef("Prefix",prefix);
            foreach (var ix in indices) call.AddListRef("Tf_call_args",LowerExpr(ix,scope,call,sm));
            var block = db.Create(UhdmObjectType.Constraint);
            block.Parent = call;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            call.SetRef("With",block);
            var op = db.Create(UhdmObjectType.Operation);
            op.Parent = block;
            SetLoc(op,inside,sm);
            op.SetInt("VpiOpType",UhdmVpi.VpiInsideOp);
            block.AddListRef("Constraint_items",op);
            op.AddListRef("Operands",prefix);
            if (source.Count > 0) op.AddListRef("Operands",Reference(source,op,item));
            else
            {
                var r = db.Create(UhdmObjectType.Range);
                r.Parent = op;
                var l = MakeUIntConst(lo,32,true);
                var h = MakeUIntConst(hi,32,true);
                l.Parent = h.Parent = r;
                r.SetRef("Left_expr",l);
                r.SetRef("Right_expr",h);
                op.AddListRef("Operands",r);
            }
            if (receiver == null) SpareScopeRules(block,body,scope,sm);
            return call;
        }

        // Share the exact lvalue node between the implicit read and write.
        // The reader binds its index once and yields the old value only for
        // postfix expressions. A statement needs no result.
        private UhdmNode LowerUpdate(ExpressionSyntax expr, ScopeContext scope, UhdmNode parent,
            SourceManager sm, bool statement)
        {
            var operand = expr is PostfixUnaryExpressionSyntax post ? post.Operand : ((PrefixUnaryExpressionSyntax)expr).Operand;
            bool inc = expr.Kind is SyntaxKind.PostincrementExpression or SyntaxKind.UnaryPreincrementExpression;
            var update = db.Create(statement ? UhdmObjectType.Assignment : UhdmObjectType.Operation);
            update.Parent = parent;
            SetLoc(update, expr, sm);
            var lhs = LowerExpr(operand, scope, update, sm);
            CheckModportWrite(lhs);
            var rhs = db.Create(UhdmObjectType.Operation);
            rhs.Parent = update;
            SetLoc(rhs, expr, sm);
            rhs.SetInt("VpiOpType", inc ? UhdmVpi.VpiAddOp : UhdmVpi.VpiSubOp);
            rhs.AddListRef("Operands", lhs);
            var one = MakeUIntConst(1);
            one.Parent = rhs;
            rhs.AddListRef("Operands", one);
            if (statement)
            {
                update.SetBool("VpiBlocking", true);
                update.SetRef("Lhs", lhs);
                update.SetRef("Rhs", rhs);
            }
            else
            {
                update.SetInt("VpiOpType", expr.Kind switch
                {
                    SyntaxKind.PostincrementExpression => UhdmVpi.VpiPostIncOp,
                    SyntaxKind.PostdecrementExpression => UhdmVpi.VpiPostDecOp,
                    _ => UhdmVpi.VpiAssignmentOp
                });
                update.AddListRef("Operands", lhs);
                update.AddListRef("Operands", rhs);
            }
            return update;
        }

        // Use the same live size method as an explicit q.size(). The
        // signed result matters when an empty sequence has right index -1.
        private UhdmNode? SequenceQuery(InvocationExpressionSyntax inv, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (inv.Left is not SystemNameSyntax system ||
                system.SystemIdentifier.ValueText is not ("$left" or "$low" or "$right" or "$high" or "$size" or
                    "$increment" or "$dimensions" or "$unpacked_dimensions") ||
                inv.Arguments?.Parameters.FirstNode is not OrderedArgumentSyntax arg ||
                UnwrapPropExpr(arg.Expr) is not { } receiver) return null;
            UhdmNode? container = null;
            ScopeContext? home = null;
            List<string> seqParts = [];
            if (CollectDottedParts(receiver, seqParts) && seqParts.Count >= 2 &&
                scope.ResolveNamedBlockDecl(seqParts) is { ObjectType: UhdmObjectType.ArrayVar } nbArr)
            {
                container = nbArr;
            }
            else
            {
                string symbol = receiver switch
                {
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    IdentifierSelectNameSyntax row when row.Selectors.Count == 1 => row.Identifier.ValueText,
                    _ => string.Empty
                };
                if (scope.LookupDecl(symbol) is { ObjectType: UhdmObjectType.ArrayVar } localArr)
                    container = localArr;
                else if (symbol.Length == 0 && MemberHome(receiver, scope) is var (owner, member) && owner.LookupDecl(member) is { ObjectType: UhdmObjectType.ArrayVar } field)
                    (container, home) = (field, owner);
            }
            if (container is null)
            {
                // A queue in a record that is an element of an array.
                if (system.SystemIdentifier.ValueText is "$size" or "$high" or "$right" && inv.Arguments.Parameters.Count == 1 &&
                    (receiver as MemberAccessExpressionSyntax ?? MemberOfElement(receiver, scope)) is MemberAccessExpressionSyntax inner &&
                    ResolveExprStructTypespec(inner.Left, scope) is { } record &&
                    UnwrapRefTypespec(FindStructMemberTypespec(record, inner.Name.ValueText)) is { ObjectType: UhdmObjectType.ArrayTypespec } list &&
                    list.GetFieldInt("VpiArrayType") is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray)
                    return LiveSize(system.SystemIdentifier.ValueText, owner => LowerExpr(receiver, scope, owner, sm), inv, parent, sm);
                // A row of a two-dimensional array in an object.
                if (inv.Arguments.Parameters.Count == 1 && (receiver switch
                    {
                        ScopedNameSyntax { Right: IdentifierSelectNameSyntax { Selectors.Count: 1 } } row => (ExpressionSyntax)WithoutSelects(row),
                        ElementSelectExpressionSyntax { Left: MemberAccessExpressionSyntax whole } => whole,
                        _ => null
                    }) is ExpressionSyntax array && MemberHome(array, scope) is var (place, rows) && place.LookupDecl(rows) is { } matrix && sequenceAxes.TryGetValue(matrix, out var shape))
                {
                    if (shape.Inner is null && system.SystemIdentifier.ValueText is "$size" or "$high" or "$right")
                        return LiveSize(system.SystemIdentifier.ValueText, owner => LowerExpr(receiver, scope, owner, sm), inv, parent, sm);
                    if (shape.Inner is var (left, right) && EvalAxisQuery(system.SystemIdentifier.ValueText, left, right) is long bound)
                    {
                        var constant = MakeUIntConst(bound, 32, true);
                        constant.Parent = parent;
                        SetLoc(constant, inv, sm);
                        return constant;
                    }
                }
                return null;
            }
            bool selected=receiver is IdentifierSelectNameSyntax;
            bool nested=sequenceAxes.TryGetValue(container,out var axes);
            var name=system.SystemIdentifier.ValueText;
            if (selected && (!nested || axes.Inner!=null)) return null;
            if (!selected && container.GetFieldInt("VpiArrayType") is not (UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray or UhdmVpi.VpiAssocArray) &&
                !(nested && name is "$dimensions" or "$unpacked_dimensions")) return null;
            var args=inv.Arguments.Parameters.Nodes.ToArray();
            bool count=name is "$dimensions" or "$unpacked_dimensions";
            if (args.Length==1 || args.Length==2 && !count)
            {
                if (EvalConst(inv,scope) is long value)
                {
                    var constant=MakeUIntConst(value,32,true);
                    constant.Parent=parent;
                    SetLoc(constant,inv,sm);
                    return constant;
                }
                // Every queue or dynamic row counts up from zero, whatever its length.
                // Fold only where no side effect of the subscript is lost.
                if ((home != null || selected && ((IdentifierSelectNameSyntax)receiver).Selectors[0].Selector is
                        BitSelectSyntax { Expr: IdentifierNameSyntax or LiteralExpressionSyntax }) &&
                    (args.Length==1 || args[1] is OrderedArgumentSyntax first && EvalConst(UnwrapPropExpr(first.Expr),scope)==1))
                {
                    int? packed=(home != null ? home.LookupDeclType(container.Name)
                        : scope.LookupDeclType(((IdentifierSelectNameSyntax)receiver).Identifier.ValueText)) is TypeInfo element
                        ? element.PackedDims?.Length ?? (element.HasExplicitRange || element.Width>1 ? 1 : 0) : null;
                    long? fixedAnswer=name switch
                    {
                        "$left" or "$low" when container.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiAssocArray => 0,
                        "$increment" => -1,
                        "$unpacked_dimensions" => 1,
                        "$dimensions" => 1+packed,
                        _ => null
                    };
                    if (fixedAnswer is long answer)
                    {
                        var constant=MakeUIntConst(answer,32,true);
                        constant.Parent=parent;
                        SetLoc(constant,inv,sm);
                        return constant;
                    }
                }
                // The first and last index of an associative array are its keys, not positions.
                if ((name=="$size" || name is "$high" or "$right" && (selected || container.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiAssocArray)) &&
                    (args.Length==1 || args[1] is OrderedArgumentSyntax dim && EvalConst(UnwrapPropExpr(dim.Expr),scope)==1))
                {
                    // Lower the selected receiver exactly once, including
                    // side effects of the actual subscript expression.
                    return LiveSize(name,owner=>selected || home!=null ? LowerExpr(receiver,scope,owner,sm) :
                        MakeRefObj(container.Name,container,owner),inv,parent,sm);
                }
            }
            var invalid=db.Create(UhdmObjectType.UnsupportedExpr);
            invalid.Parent=parent;
            SetLoc(invalid,inv,sm);
            AddError($"VFE_SEQUENCE_QUERY {invalid.File}:{invalid.LineNo} expected a supported constant dimension for {name}");
            return invalid;
        }

        // $size, or $high and $right, of an array that changes size while the design runs.
        private UhdmNode LiveSize(string name,Func<UhdmNode,UhdmNode> receiver,SyntaxNode source,UhdmNode parent,SourceManager sm)
        {
            var cast=db.Create(UhdmObjectType.SysFuncCall);
            cast.Parent=parent;
            SetLoc(cast,source,sm);
            cast.SetString("VpiName","$signed");
            var size=db.Create(UhdmObjectType.MethodFuncCall);
            SetLoc(size,source,sm);
            size.SetString("VpiName","size");
            size.SetRef("Prefix",receiver(size));
            var result=size;
            if (name!="$size")
            {
                result=db.Create(UhdmObjectType.Operation);
                SetLoc(result,source,sm);
                result.SetInt("VpiOpType",UhdmVpi.VpiSubOp);
                size.Parent=result;
                result.AddListRef("Operands",size);
                var one=MakeUIntConst(1,32,true);
                one.Parent=result;
                result.AddListRef("Operands",one);
            }
            result.Parent=cast;
            cast.AddListRef("Tf_call_args",result);
            return cast;
        }

        private UhdmNode? StaticArrayQuery(InvocationExpressionSyntax inv, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (inv.Left is not SystemNameSyntax system ||
                system.SystemIdentifier.ValueText is not ("$left" or "$low" or "$right" or "$high" or "$size" or
                    "$increment" or "$dimensions" or "$unpacked_dimensions") ||
                inv.Arguments?.Parameters.FirstNode is not OrderedArgumentSyntax arg0 ||
                UnwrapPropExpr(arg0.Expr) is not { } receiver)
                return null;
            if (!TryResolveStaticQueryAxes(receiver, scope, out var unpackedAxes, out var packedAxes, out _))
                return null;
            string name = system.SystemIdentifier.ValueText;
            var args = inv.Arguments.Parameters.Nodes.ToArray();
            bool isDimCount = name is "$dimensions" or "$unpacked_dimensions";
            if (args.Length != 1 && !(args.Length == 2 && !isDimCount))
                return null;
            if (EvalConst(inv, scope) is long value)
            {
                var constant = MakeUIntConst(value, 32, true);
                constant.Parent = parent;
                SetLoc(constant, inv, sm);
                return constant;
            }
            if (args.Length == 2 && !isDimCount && args[1] is OrderedArgumentSyntax oaDim &&
                UnwrapPropExpr(oaDim.Expr) is { } dimSyn)
            {
                var allAxes = new List<(long Left, long Right)>(unpackedAxes.Count + packedAxes.Count);
                allAxes.AddRange(unpackedAxes);
                allAxes.AddRange(packedAxes);
                if (allAxes.Count == 0) return null;
                UhdmNode acc = MakeUIntConst(0, 32, true);
                for (int i = allAxes.Count - 1; i >= 0; i--)
                {
                    long? axisVal = EvalAxisQuery(name, allAxes[i].Left, allAxes[i].Right);
                    if (axisVal is not long av) return null;
                    var condOp = db.Create(UhdmObjectType.Operation);
                    SetLoc(condOp, inv, sm);
                    condOp.SetInt("VpiOpType", UhdmVpi.VpiConditionOp);
                    var eqOp = db.Create(UhdmObjectType.Operation);
                    eqOp.Parent = condOp;
                    SetLoc(eqOp, inv, sm);
                    eqOp.SetInt("VpiOpType", UhdmVpi.VpiEqOp);
                    var dimNode = LowerExpr(dimSyn, scope, eqOp, sm);
                    var idxConst = MakeUIntConst(i + 1, 32, true);
                    idxConst.Parent = eqOp;
                    eqOp.AddListRef("Operands", dimNode);
                    eqOp.AddListRef("Operands", idxConst);
                    var trueConst = MakeUIntConst(av, 32, true);
                    trueConst.Parent = condOp;
                    acc.Parent = condOp;
                    condOp.AddListRef("Operands", eqOp);
                    condOp.AddListRef("Operands", trueConst);
                    condOp.AddListRef("Operands", acc);
                    acc = condOp;
                }
                acc.Parent = parent;
                return acc;
            }
            return null;
        }

        // The order methods depend on the declaration, never the current
        // value. Limit constant folding to a simple enum variable so a
        // function receiver, subscript or nonempty argument cannot disappear.
        private (ConstBits Value,string? Label)? EnumOrder(ExpressionSyntax expr,ScopeContext scope)
        {
            if (expr is InvocationExpressionSyntax {Arguments.Parameters.Count:0,Attributes.Count:0} call) expr=call.Left;
            if (expr is not MemberAccessExpressionSyntax {Left:IdentifierNameSyntax id} member ||
                member.Name.ValueText is not ("first" or "last" or "num") ||
                scope.LookupDecl(id.Identifier.ValueText) is not {ObjectType:UhdmObjectType.EnumVar or UhdmObjectType.Parameter} variable ||
                variable.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec") is not {ObjectType:UhdmObjectType.EnumTypespec} type)
                return null;
            var labels=type.GetFieldList("Enum_consts");
            if (labels.Count==0) return null;
            if (member.Name.ValueText=="num") return (ConstBits.FromI64(labels.Count,32,true),null);
            var selected=member.Name.ValueText=="first" ? labels[0] : labels[^1];
            var raw=selected.GetFieldString("VpiValue");
            if (!raw.StartsWith("UINT:",StringComparison.Ordinal) ||
                !long.TryParse(raw.AsSpan(5),System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,out var value)) return null;
            long width=TypespecWidth(type);
            if (width is <1 or >64) return null;
            bool signed=scope.LookupDeclType(id.Identifier.ValueText)?.IsSigned ??
                UnwrapRefTypespec(type.GetFieldRef("Base_typespec"))?.GetFieldBool("VpiSigned") ?? false;
            return (ConstBits.FromI64(value,(uint)width,signed),selected.Name);
        }

        private UhdmNode? LowerEnumOrder(ExpressionSyntax expr,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (EnumOrder(expr,scope) is { } query)
                return MakeWideOrIntConst(query.Value,expr,parent,sm);
            var constantOrder=ParameterEnum(expr,scope);
            if (constantOrder is {Text:null}) return MakeWideOrIntConst(constantOrder.Value.Value,expr,parent,sm);
            var target=expr is InvocationExpressionSyntax {Arguments.Parameters.Count:0,Attributes.Count:0} call ? call.Left : expr;
            if (target is not MemberAccessExpressionSyntax {Name.ValueText:"name"} access ||
                (constantOrder?.Text ?? EnumOrder(access.Left,scope)?.Label) is not { } name) return null;
            var constant=db.Create(UhdmObjectType.Constant);
            constant.Parent=parent;
            SetLoc(constant,expr,sm);
            constant.SetInt("VpiConstType",UhdmVpi.VpiStringConst);
            constant.SetString("VpiValue","STRING:"+name);
            constant.SetString("VpiDecompile","\""+name+"\"");
            return constant;
        }

        // Resolve a chain from the declaration outward. The spelling alone
        // cannot distinguish associative next(key) from enum next(step).
        // Keep each receiver and argument once, including side effects.
        private UhdmNode? LowerEnumPath(ExpressionSyntax expr,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            var cursor=expr;
            List<(ExpressionSyntax Site,string Method,InvocationExpressionSyntax? Call)>? chain=null;
            UhdmNode? type=null;
            UhdmNode? prefix=null;
            while (true)
            {
                var call=cursor as InvocationExpressionSyntax;
                if ((call?.Left ?? cursor) is not MemberAccessExpressionSyntax member ||
                    member.Name.ValueText is not ("first" or "last" or "num" or "name" or "next" or "prev"))
                    return null;
                (chain ??= []).Add((cursor,member.Name.ValueText,call));
                cursor=member.Left;
                if (cursor is IdentifierNameSyntax id &&
                    scope.LookupDecl(id.Identifier.ValueText) is {ObjectType:UhdmObjectType.EnumVar} variable)
                {
                    type=UnwrapRefTypespec(variable.GetFieldRef("Typespec"));
                    if (type?.ObjectType!=UhdmObjectType.EnumTypespec) return null;
                    prefix=MakeRefObj(id.Identifier.ValueText,variable,parent);
                    SetLoc(prefix,id,sm);
                    break;
                }
                if (cursor is MemberAccessExpressionSyntax {Left:IdentifierNameSyntax root} field &&
                    scope.LookupDecl(root.Identifier.ValueText)?.ObjectType!=UhdmObjectType.ArrayVar &&
                    ResolveExprStructTypespec(root,scope) is { } record && record.GetFieldBool("VpiPacked") &&
                    FindStructMemberRange(record,field.Name.ValueText) is (uint high,uint low,var ts) &&
                    UnwrapRefTypespec(ts) is { ObjectType:UhdmObjectType.EnumTypespec } fieldType)
                {
                    type=fieldType;
                    prefix=LowerPackedField(field,scope,parent,sm,high,low,ts);
                    break;
                }
            }
            for (int i=chain.Count-1;i>=0;--i)
            {
                var (site,method,inv)=chain[i];
                var value=db.Create(UhdmObjectType.MethodFuncCall);
                value.Parent=parent;
                SetLoc(value,site,sm);
                value.SetString("VpiName",method);
                value.SetRef("Prefix",prefix);
                prefix.Parent=value;
                var args=inv?.Arguments;
                if (inv?.Attributes.Count>0 || (i!=0 && method is "name" or "num"))
                    AddError($"VFE_ENUM_METHOD {value.File}:{value.LineNo} unsupported {method} chain");
                if (args is {Parameters.Count:>0})
                {
                    if (method is ("next" or "prev") && args.Parameters.Count==1 &&
                        args.Parameters.FirstNode is OrderedArgumentSyntax ordered && UnwrapPropExpr(ordered.Expr) is { } step)
                        value.AddListRef("Tf_call_args",LowerExpr(step,scope,value,sm));
                    else AddError($"VFE_ENUM_METHOD {value.File}:{value.LineNo} invalid {method} arguments");
                }
                if (method is not ("name" or "num"))
                    value.SetRef("Typespec",WrapRefTypespec(type,value));
                prefix=value;
            }
            return prefix;
        }

        // `rows[1].items`, which a foreach loop parses as a name, as the member of an element of an array. Null for other names.
        private static ExpressionSyntax? MemberOfElement(ExpressionSyntax name, ScopeContext scope)
        {
            if (name is not ScopedNameSyntax { Separator.Kind: TokenKind.Dot } path) return null;
            var owner = path.Left is IdentifierSelectNameSyntax { Selectors.Count: > 0 } element &&
                scope.LookupDecl(element.Identifier.ValueText)?.ObjectType == UhdmObjectType.ArrayVar ? element : MemberOfElement(path.Left, scope);
            if (owner is null) return null;
            switch (path.Right)
            {
                case IdentifierNameSyntax member: return new MemberAccessExpressionSyntax(owner, path.Separator, member.Identifier);
                case IdentifierSelectNameSyntax member:
                    ExpressionSyntax part = new MemberAccessExpressionSyntax(owner, path.Separator, member.Identifier);
                    foreach (var select in member.Selectors.Items) part = new ElementSelectExpressionSyntax(part, select);
                    return part;
                default: return null;
            }
        }

        // The class property that a path through an indexed or returned object ends at.
        private readonly Dictionary<UhdmNode, UhdmNode> pathStorage = new(ReferenceEqualityComparer.Instance);

        private UhdmNode LowerPackedField(MemberAccessExpressionSyntax mae, ScopeContext scope,
            UhdmNode parent, SourceManager sm, uint hi, uint lo, UhdmNode? memberType)
        {
            var ps = db.Create(UhdmObjectType.PartSelect);
            ps.Parent = parent;
            SetLoc(ps, mae, sm);
            // Keep the declaration type distinct from an unsigned explicit slice.
            ps.SetBool("VpiStructMember", true);
            if (UnwrapRefTypespec(memberType) is { } actualType)
                ps.SetRef("Typespec", WrapRefTypespec(actualType, ps));
            var baseNode = LowerExpr(mae.Left, scope, ps, sm);
            var lr = MakeUIntConst(hi, 32, true);
            var rr = MakeUIntConst(lo, 32, true);
            lr.Parent = ps;
            rr.Parent = ps;
            ps.SetRef("Actual_group", baseNode);
            ps.SetRef("Left_range", lr);
            ps.SetRef("Right_range", rr);
            ps.SetInt("VpiSize", (long)(hi - lo + 1));
            return ps;
        }

        // The enumeration of one element of a packed array, which COUNT indices select.
        private UhdmNode? PackedElementEnum(UhdmNode? variable, int count)
        {
            var type = UnwrapRefTypespec(variable?.GetFieldRef("Typespec"));
            if (type is null && variable?.GetFieldList("Variables") is { Count: > 0 } elements) type = UnwrapRefTypespec(elements[0].GetFieldRef("Typespec"));
            while (type is { ObjectType: UhdmObjectType.ArrayTypespec }) type = UnwrapRefTypespec(type.GetFieldRef("Elem_typespec"));
            return type is not null && PackedEnum(type) is { } labels && labels.Indices == count ? labels.Enum : null;
        }

        // The enumeration that a called function returns. A folded call keeps it, so that %p still finds the label.
        private UhdmNode? CalledEnum(InvocationExpressionSyntax call, ScopeContext scope)
        {
            var home = scope;
            var function = call.Left switch
            {
                IdentifierNameSyntax name => scope.LookupFuncDecl(name.Identifier.ValueText),
                ScopedNameSyntax { Left: IdentifierNameSyntax package, Right: IdentifierNameSyntax name } =>
                    PackageFunction(package.Identifier.ValueText, name.Identifier.ValueText, ref home),
                _ => null,
            };
            return function?.Prototype.ReturnType is NamedTypeSyntax type &&
                   home.LookupTypedef(ExtractNameText(type.Name)) is
                       { VarKind: UhdmObjectType.EnumVar, AliasKind: null, PackedDims: null, Typespec: { ObjectType: UhdmObjectType.EnumTypespec } labels }
                ? labels : null;
        }

        /// <summary>The type of a member of a variable, a parameter or a type.</summary>
        private UhdmNode? FieldType(UhdmNode? owner, string field)
        {
            var record = UnwrapToStructTypespec(owner) ?? UnwrapToStructTypespec(owner?.GetFieldRef("Typespec"));
            return UnwrapRefTypespec(record?.GetFieldList("Members").FirstOrDefault(member => member.Name == field)?.GetFieldRef("Typespec"));
        }

        // A signed constant has a type already. The label matters where the value is printed or asked for its name.
        private void KeepReturnedEnum(UhdmNode constant, InvocationExpressionSyntax call, ScopeContext scope, UhdmNode parent)
        {
            if ((constant.GetFieldRef("Typespec") is null ||
                 parent.ObjectType is UhdmObjectType.SysFuncCall or UhdmObjectType.SysTaskCall or UhdmObjectType.MethodFuncCall) &&
                CalledEnum(call, scope) is { } labels)
                constant.SetRef("Typespec", WrapRefTypespec(labels, constant));
        }

        // A common enum requires declaration identity, not just equal widths
        // and encodings. A plain numeric arm removes the nominal domain.
        private static UhdmNode? EnumDomain(UhdmNode value)
        {
            var typed=value.ObjectType==UhdmObjectType.RefObj ? value.GetFieldRef("Actual_group") : value;
            var type=UnwrapRefTypespec(typed?.GetFieldRef("Typespec"));
            return type?.ObjectType==UhdmObjectType.EnumTypespec ? type : null;
        }

        private UhdmNode LowerExpr(ExpressionSyntax? expr, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (expr is null) return MakeUIntConst(0);
            if (drawCaller != null && CallerValue(expr, parent, sm) is { } callerValue) return callerValue;
            DeclareWholeConstants(expr, scope);
            if (parent.ObjectType is UhdmObjectType.SysTaskCall or UhdmObjectType.SysFuncCall && !ReferenceEquals(expr, typedConstant) &&
                UnpackedPartType(expr, scope) is { } partType)
            {
                // A constant is folded to its bits. How %p prints them depends on the type.
                typedConstant = expr;
                var part = ConstantRow(expr, scope, parent, sm) ?? LowerExpr(expr, scope, parent, sm);
                if (part.ObjectType == UhdmObjectType.Constant) part.SetRef("Typespec", WrapRefTypespec(partType, part));
                return part;
            }
            if (expr is MemberAccessExpressionSyntax or InvocationExpressionSyntax &&
                LowerEnumOrder(expr,scope,parent,sm) is { } ordinal) return ordinal;
            if (expr is MemberAccessExpressionSyntax or InvocationExpressionSyntax &&
                LowerEnumPath(expr,scope,parent,sm) is { } pathQuery) return pathQuery;
            if (UnknownPart(expr, scope, parent, sm) is { } unknownPart) return unknownPart;
            if (IteratorPosition(expr,scope,parent,sm) is { } position) return position;
            if (SparseQuery(expr,scope,parent,sm) is { } sparseRead) return sparseRead;
            if (BankAccess(expr,scope,parent,sm,false) is { } bankRead) return bankRead;
            if (ColumnPath(expr,scope) is { } column)
            {
                var axes=fieldAxes[column.Field];
                if (column.Outer.Length!=axes.Outer || column.Inner.Length>axes.Inner)
                    AddError($"VFE_UNSUPPORTED_RECORD_ACCESS {column.Field.File}:{column.Field.LineNo} {column.Field.Name}");
                if (column.Outer.Length+column.Inner.Length==0) return MakeRefObj(column.Field.Name,column.Field,parent);
                return LowerSelectorsOnDecl(column.Field.Name,column.Field,column.Outer.Concat(column.Inner).ToArray(),expr,scope,parent,sm);
            }
            if (expr.Kind is SyntaxKind.ThisHandle or SyntaxKind.SuperHandle)
            {
                var handle=MakeRefObj(expr.Kind==SyntaxKind.ThisHandle ? "this" : "super",null,parent);
                SetLoc(handle,expr,sm);
                return handle;
            }
            if (expr is InvocationExpressionSyntax free &&
                ScopeTuple(free,null,scope,parent,sm,false) is { } tuple) return tuple;
            if (expr is InvocationExpressionSyntax method &&
                MethodCall(method.Left,method.Arguments,scope,parent,sm,false) is { } result) return result;
            if (expr is ArrayOrRandomizeMethodExpressionSyntax aw &&
                (ProjectedMethod(aw,scope,parent,sm,false) ?? SelectedDraw(aw,scope,parent,sm,false)) is { } draw) return draw;
            switch (expr)
            {
                case NewArrayExpressionSyntax allocation:
                {
                    var call=db.Create(UhdmObjectType.FuncCall);
                    call.Parent=parent;
                    SetLoc(call,allocation,sm);
                    call.SetString("VpiName","__new_array__");
                    call.AddListRef("Tf_call_args",LowerExpr(allocation.SizeExpr,scope,call,sm));
                    if (allocation.Initializer!=null)
                    {
                        // The optional source is an unpacked value. Preserve
                        // braces even for a single element or an empty source.
                        ExpressionSyntax source=allocation.Initializer;
                        while (source is ParenthesizedExpressionSyntax wrap) source=wrap.Expression;
                        UhdmNode input;
                        if (source is AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax} pattern)
                            input=RowPattern(pattern,scope,call,sm);
                        else if (source is AssignmentPatternExpressionSyntax {Type:null,
                            Pattern:StructuredAssignmentPatternSyntax {Items.Count:1} filled} &&
                            filled.Items.FirstNode is {Key.Kind:SyntaxKind.DefaultPatternKeyExpression} fill)
                        {
                            // The size comes from the allocation, so one value stands for every element.
                            input=db.Create(UhdmObjectType.Operation);
                            input.Parent=call;
                            SetLoc(input,source,sm);
                            input.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
                            var tag=db.Create(UhdmObjectType.Attribute);
                            tag.Parent=input;
                            tag.SetString("VpiName","vfe.pattern.default.1");
                            input.AddListRef("Attributes",tag);
                            input.AddListRef("Operands",LowerExpr(fill.Expr,scope,input,sm));
                        }
                        else if (source is ConcatenationExpressionSyntax values)
                            input=QueueValues(values,scope,call,sm);
                        else
                        {
                            if (source is AssignmentPatternExpressionSyntax)
                                AddError($"VFE_UNSUPPORTED_ARRAY_INITIALIZER {call.File}:{call.LineNo} expected a positional new[] source");
                            input=LowerExpr(source,scope,call,sm);
                        }
                        call.AddListRef("Tf_call_args",input);
                    }
                    return call;
                }
                case CopyClassExpressionSyntax copy:
                {
                    // A shallow copy preserves the dynamic class without
                    // re-running the constructor or allocating child handles.
                    var call=db.Create(UhdmObjectType.FuncCall);
                    call.Parent=parent;
                    SetLoc(call,copy,sm);
                    if (copy.ScopedNew is ScopedNameSyntax)
                        AddError($"VFE_CLASS_COPY {call.File}:{call.LineNo} scoped copy construction");
                    call.SetString("VpiName","__copy_new__");
                    call.AddListRef("Tf_call_args",LowerExpr(copy.Expr,scope,call,sm));
                    return call;
                }
                case NewClassExpressionSyntax create:
                {
                    var path=create.ScopedNew as ScopedNameSyntax;
                    var ctor=db.Create(path==null ? UhdmObjectType.FuncCall : UhdmObjectType.MethodFuncCall);
                    ctor.Parent=parent;
                    SetLoc(ctor,create,sm);
                    ctor.SetString("VpiName","new");
                    // A typed allocation selects the constructor, even when
                    // its result is immediately upcast to a base handle.
                    UhdmNode? selected=null;
                    if (path!=null)
                    {
                        selected=ClassReceiver(path,scope,sm);
                        if (selected==null)
                            AddError($"VFE_UNSUPPORTED_CLASS_NEW {ctor.File}:{ctor.LineNo} unresolved constructor {ExtractNameText(path.Left)}");
                        else
                            ctor.SetRef("Prefix",MakeRefObj(selected.Name,selected,ctor));
                    }
                    static UhdmNode? HandleClass(UhdmNode? handle)=>
                        handle?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn");
                    var assigned=parent.ObjectType==UhdmObjectType.Assignment ? parent.GetFieldRef("Lhs") : null;
                    var constructed=selected ?? HandleClass(parent.ObjectType==UhdmObjectType.ClassVar ? parent :
                        assigned?.ObjectType==UhdmObjectType.HierPath ? assigned.GetFieldList("Path_elems").LastOrDefault()?.GetFieldRef("Actual_group") :
                        assigned?.GetFieldRef("Actual_group"));
                    // this.cg names a member of the object under construction.
                    if (constructed==null && assigned?.ObjectType==UhdmObjectType.HierPath &&
                        assigned.GetFieldList("Path_elems") is [{ Name: "this" },{ } member])
                        constructed=HandleClass(scope.LookupDecl(member.Name));
                    var arguments=WithCoveredObject(create,constructed);
                    if (!BindConstructor(ctor,constructed,arguments,scope,sm) && arguments!=null)
                        foreach (var a in arguments.Parameters.Nodes)
                            if (a is OrderedArgumentSyntax arg && UnwrapPropExpr(arg.Expr) is { } val)
                            {
                                if (val is AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax entries})
                                {
                                    var dest=parent.ObjectType==UhdmObjectType.ClassVar ? parent :
                                        parent.ObjectType==UhdmObjectType.Assignment &&
                                        parent.GetFieldRef("Lhs") is {ObjectType:UhdmObjectType.RefObj} lhs ?
                                            lhs.GetFieldRef("Actual_group") : null;
                                    var owner=selected ?? dest?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn");
                                    var formal=owner?.GetFieldList("Task_funcs").FirstOrDefault(f=>f.Name=="new")?
                                        .GetFieldList("Io_decls").ElementAtOrDefault(ctor.GetFieldList("Tf_call_args").Count);
                                    if (formal!=null && associativeKeys.ContainsKey(formal))
                                    {
                                        ctor.AddListRef("Tf_call_args",MapPattern(formal,null,entries,scope,ctor,sm));
                                        continue;
                                    }
                                }
                                ctor.AddListRef("Tf_call_args",LowerExpr(val,scope,ctor,sm));
                            }
                            else AddError($"VFE_UNSUPPORTED_CLASS_NEW {ctor.File}:{ctor.LineNo} named constructor argument");
                    return ctor;
                }
                case ParenthesizedExpressionSyntax pe:
                    return LowerExpr(pe.Expression, scope, parent, sm);
                case MinTypMaxExpressionSyntax mtm:
                    return LowerExpr(mtm.Typ, scope, parent, sm);
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.WildcardLiteralExpression:
                {
                    // The nearest select owns '$'. Reuse the existing signed
                    // queue size operation so it is read at execution time.
                    var last = db.Create(UhdmObjectType.Operation);
                    last.Parent = parent;
                    SetLoc(last, lit, sm);
                    for (var select = parent; select != null; select = select.Parent)
                    {
                        if (select.ObjectType is not (UhdmObjectType.BitSelect or UhdmObjectType.PartSelect)) continue;
                        var queue = select.GetFieldRef("Actual_group");
                        // A member of an object is reached by a path. The path names the queue itself.
                        var path = queue is { ObjectType: UhdmObjectType.HierPath } ? queue : null;
                        if (path != null)
                        {
                            var leaf = path.GetFieldList("Path_elems").LastOrDefault();
                            queue = pathStorage.GetValueOrDefault(path) ??
                                (leaf?.ObjectType == UhdmObjectType.RefObj ? leaf.GetFieldRef("Actual_group") : leaf);
                        }
                        // The type of an argument tells whether it is a queue.
                        var container = queue?.ObjectType == UhdmObjectType.IoDecl ? UnwrapRefTypespec(queue.GetFieldRef("Typespec")) : queue;
                        if (queue == null || container?.ObjectType is not (UhdmObjectType.ArrayVar or UhdmObjectType.ArrayTypespec) ||
                            container.GetFieldInt("VpiArrayType") != UhdmVpi.VpiQueueArray) break;
                        last.SetInt("VpiOpType", UhdmVpi.VpiSubOp);
                        var size = db.Create(UhdmObjectType.MethodFuncCall);
                        size.Parent = last;
                        SetLoc(size, lit, sm);
                        size.SetString("VpiName", "size");
                        size.SetRef("Prefix", path ?? MakeRefObj(queue.Name, queue, size));
                        last.AddListRef("Operands", size);
                        var one = MakeUIntConst(1, 32, true);
                        one.Parent = last;
                        last.AddListRef("Operands", one);
                        return last;
                    }
                    if (RowOfQueueEnd(lit, last) is { } row)
                    {
                        last.SetInt("VpiOpType", UhdmVpi.VpiSubOp);
                        var size = db.Create(UhdmObjectType.MethodFuncCall);
                        size.Parent = last;
                        SetLoc(size, lit, sm);
                        size.SetString("VpiName", "size");
                        row.Parent = size;
                        size.SetRef("Prefix", row);
                        last.AddListRef("Operands", size);
                        var one = MakeUIntConst(1, 32, true);
                        one.Parent = last;
                        last.AddListRef("Operands", one);
                        return last;
                    }
                    AddError($"VFE_UNBOUND_QUEUE_END {last.File}:{last.LineNo} expected a queue selector for $");
                    return last;
                }
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.RealLiteralExpression:
                {
                    // Keep the source spelling for diagnostics and a separate
                    // invariant, round-trippable value for the graph consumer.
                    var c=db.Create(UhdmObjectType.Constant);
                    c.Parent=parent;
                    SetLoc(c,lit,sm);
                    c.SetInt("VpiConstType",UhdmVpi.VpiRealConst);
                    var raw=lit.Literal.RawText;
                    c.SetString("VpiDecompile",raw);
                    if (lit.Literal.RealValue is not double value || !double.IsFinite(value) ||
                        !double.TryParse(raw.Replace("_",""),NumberStyles.Float,CultureInfo.InvariantCulture,out var parsed) ||
                        parsed!=value)
                        AddError($"VFE_UNSUPPORTED_REAL_LITERAL {c.File}:{c.LineNo} expected finite binary64 literal");
                    else c.SetString("VpiValue","REAL:"+value.ToString("R",CultureInfo.InvariantCulture));
                    return c;
                }
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.TimeLiteralExpression:
                {
                    var c = db.Create(UhdmObjectType.Constant);
                    c.Parent = parent;
                    SetLoc(c, lit, sm);
                    c.SetInt("VpiConstType", UhdmVpi.VpiRealConst);
                    c.SetString("VpiDecompile", lit.Literal.RawText);
                    if (EvalTimeLiteral(lit.Literal, scope) is double tv && double.IsFinite(tv))
                        c.SetString("VpiValue", "REAL:" + tv.ToString("R", CultureInfo.InvariantCulture));
                    else
                        AddError($"VFE_UNSUPPORTED_REAL_LITERAL {c.File}:{c.LineNo} expected finite time literal");
                    return c;
                }
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.NullLiteralExpression:
                {
                    // Preserve the untyped null literal across serialization.
                    // Its zero payload alone cannot distinguish it from 0
                    // for checked casts and contextual handle conversion.
                    var c = MakeUIntConst(0,64);
                    c.SetString("VpiDecompile","null");
                    c.Parent = parent;
                    SetLoc(c,lit,sm);
                    return c;
                }
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.IntegerLiteralExpression:
                {
                    if (TryWideIntLiteral(lit, out var wide)) return MakeWideOrIntConst(in wide, lit, parent, sm);
                    long v = lit.Literal.IntValue?.AsUInt64() is ulong u ? unchecked((long)u) : ParseIntText(lit.Literal.RawText) ?? 0;
                    var c = MakeUIntConst(v, 32, true);
                    c.SetRef("Typespec", GetSignedConstTs());
                    c.Parent = parent;
                    SetLoc(c, lit, sm);
                    return c;
                }
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.UnbasedUnsizedLiteralExpression:
                {
                    var c = db.Create(UhdmObjectType.Constant);
                    c.Parent = parent;
                    SetLoc(c, lit, sm);
                    c.SetInt("VpiSize", -1);
                    c.SetInt("VpiConstType", UhdmVpi.VpiBinaryConst);
                    char bit = lit.Literal.RawText.Length >= 2 ? char.ToLowerInvariant(lit.Literal.RawText[1]) : '0';
                    c.SetString("VpiValue", "BIN:" + bit);
                    c.SetString("VpiDecompile", lit.Literal.RawText);
                    return c;
                }
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.StringLiteralExpression:
                {
                    var c = db.Create(UhdmObjectType.Constant);
                    c.Parent = parent;
                    SetLoc(c, lit, sm);
                    c.SetInt("VpiConstType", UhdmVpi.VpiStringConst);
                    c.SetString("VpiValue", "STRING:" + lit.Literal.ValueText);
                    c.SetString("VpiDecompile", lit.Literal.RawText);
                    return c;
                }
                case IntegerVectorExpressionSyntax vec:
                    return LowerVectorLiteral(vec, parent, sm);
                case IdentifierNameSyntax id:
                {
                    string name = id.Identifier.ValueText;
                    if (TryLookupLetArgPop(name, out var subst, out var tail))
                    {
                        letDepth++;
                        var from = ScopeOfArgument(name, tail, scope);
                        var outN = subst is ExpressionSyntax se ? LowerExpr(se, from, parent, sm) : LowerPropertyExpr(subst, from, parent, sm);
                        letDepth--;
                        RestoreLetArgFrames(tail);
                        return outN;
                    }
                    if (scope.LookupDecl(name) is { } actual)
                    {
                        if (recordArrays.Contains(actual) || columns.ContainsKey(actual))
                            AddError($"VFE_UNSUPPORTED_ARRAY_SHAPE {actual.File}:{actual.LineNo} use the declared array member of {name}");
                        var rDecl = MakeRefObj(name, actual, parent);
                        SetLoc(rDecl, id, sm);
                        return rDecl;
                    }
                    if (CanExpand() && LookupLetDecl(null, name, scope) is { } ld)
                        return LowerLet(ld, null, scope, parent, sm);
                    if (scope.LookupEnum(name) is EnumConstInfo ec)
                    {
                        var eb = ec.Bits;
                        // Preserve the declaring enum for %p and %s. Identical
                        // bit patterns can have unrelated labels in other enums.
                        if (ec.Node.GetFieldString("VpiValue") is string rawVal &&
                            rawVal.StartsWith("BIN:", StringComparison.Ordinal))
                        {
                            var literalxz = db.Create(UhdmObjectType.Constant);
                            literalxz.Parent = parent;
                            SetLoc(literalxz, id, sm);
                            literalxz.SetInt("VpiSize", Math.Max(1L, (long)eb.Width));
                            literalxz.SetInt("VpiConstType", UhdmVpi.VpiBinaryConst);
                            literalxz.SetString("VpiValue", rawVal);
                            literalxz.SetString("VpiDecompile", ec.Node.GetFieldString("VpiDecompile"));
                            if (ec.Node.Parent is { ObjectType: UhdmObjectType.EnumTypespec } domainXz)
                                literalxz.SetRef("Typespec", WrapRefTypespec(domainXz, literalxz));
                            return literalxz;
                        }
                        var literal=MakeWideOrIntConst(in eb,id,parent,sm);
                        if (ec.Node.Parent is {ObjectType:UhdmObjectType.EnumTypespec} domain)
                            literal.SetRef("Typespec",WrapRefTypespec(domain,literal));
                        return literal;
                    }
                    if (scope.TryLookupWideParam(name, out var wb))
                        return MakeWideOrIntConst(in wb, id, parent, sm);
                    if (scope.LookupParam(name) is long pv)
                        return MakeWideOrIntConst(ConstBits.FromI64(pv, 32, true), id, parent, sm);
                    if (scope.LookupRealParam(name) is double real) return RealConstant(real, id, parent, sm);
                    if (scope.LookupStringParam(name) is string sv)
                    {
                        var cs = db.Create(UhdmObjectType.Constant);
                        cs.Parent = parent;
                        SetLoc(cs, id, sm);
                        cs.SetInt("VpiConstType", UhdmVpi.VpiStringConst);
                        cs.SetString("VpiValue", "STRING:" + sv);
                        cs.SetString("VpiDecompile", sv);
                        cs.SetInt("VpiSize", TextBytes.Count(sv) * 8);
                        // A parameter declared as string remains a dynamic string
                        // even when its value is empty. Packed literals instead
                        // occupy at least one byte in a %s field.
                        if (!scope.IsPackedTextParameter(name))
                        {
                            var textType=db.Create(UhdmObjectType.StringTypespec);
                            textType.Parent=cs;
                            cs.SetRef("Typespec",WrapRefTypespec(textType,cs));
                        }
                        return cs;
                    }
                    if (scope.LookupConstArray(name) is { } carr)
                    {
                        if (ReadsWholeArray(parent))
                        {
                            DeclareWholeConstant(id, scope);
                            if (scope.LookupDecl(name) != null) return LowerExpr(id, scope, parent, sm);
                        }
                        if (LowerConstArrayPattern(carr, id, parent, sm) is { } carrPat) return carrPat;
                    }
                    // A bare, zero-argument class function is a call. Local
                    // declarations (including the function result) win above.
                    if (scope.LookupFunction(name) is {ObjectType:UhdmObjectType.Function,
                        Parent.ObjectType:UhdmObjectType.ClassDefn} getter &&
                        getter.GetFieldRef("Return")!=null && getter.GetFieldList("Io_decls").Count==0)
                    {
                        var access=db.Create(UhdmObjectType.FuncCall);
                        access.Parent=parent;
                        SetLoc(access,id,sm);
                        access.SetString("VpiName",name);
                        access.SetRef("Function",getter);
                        return access;
                    }
                    CheckCallParentheses(id, scope, sm);
                    var r = MakeRefObj(name, null, parent);
                    SetLoc(r, id, sm);
                    return r;
                }
                case IdentifierSelectNameSyntax isn:
                {
                    string baseName = isn.Identifier.ValueText;
                    if (TryLookupLetArgPop(baseName, out var subst, out var tail))
                    {
                        letDepth++;
                        var from = ScopeOfArgument(baseName, tail, scope);
                        var baseNode = subst is ExpressionSyntax se ? LowerExpr(se, from, parent, sm) : LowerPropertyExpr(subst, from, parent, sm);
                        letDepth--;
                        RestoreLetArgFrames(tail);
                        string bname = string.Empty;
                        UhdmNode bactual = baseNode;
                        if (baseNode.ObjectType == UhdmObjectType.RefObj)
                        {
                            bname = baseNode.Name;
                            bactual = baseNode.GetFieldRef("Actual_group") ?? baseNode;
                        }
                        return LowerSelectorsOnDecl(bname, bactual, isn.Selectors.Items, isn, scope, parent, sm);
                    }
                    var declNode = scope.LookupDecl(baseName);
                    // Only fold canonical bit offsets. Nonzero and ascending
                    // bases need an explicit declared-index translation.
                    if (declNode==null && scope.LookupEnum(baseName) is {StandardRange:true} label &&
                        isn.Selectors.Items is [var selector])
                    {
                        var bits=label.Bits;
                        if (selector.Selector is BitSelectSyntax pick && EvalConst(pick.Expr,scope) is long index &&
                            index>=0 && index<bits.Width)
                            return MakeWideOrIntConst(bits.Slice((uint)index,(uint)index),isn,parent,sm);
                        if (selector.Selector is RangeSelectSyntax {Kind:SyntaxKind.SimpleRangeSelect} range &&
                            EvalConst(range.Left,scope) is long hi && EvalConst(range.Right,scope) is long lo &&
                            lo>=0 && hi>=lo && hi<bits.Width)
                            return MakeWideOrIntConst(bits.Slice((uint)hi,(uint)lo),isn,parent,sm);
                    }
                    // A character of a string parameter.
                    if (declNode==null && isn.Selectors.Items is [{Selector:BitSelectSyntax place}] &&
                        scope.LookupStringParam(baseName) is not null && !scope.IsPackedTextParameter(baseName))
                    {
                        var character=db.Create(UhdmObjectType.BitSelect);
                        character.Parent=parent;
                        SetLoc(character,isn,sm);
                        character.SetString("VpiName",baseName);
                        character.SetRef("Actual_group",LowerExpr(new IdentifierNameSyntax(isn.Identifier),scope,character,sm));
                        character.SetRef("VpiIndex",LowerExpr(place.Expr,scope,character,sm));
                        return character;
                    }
                    if (declNode!=null && columns.ContainsKey(declNode))
                        AddError($"VFE_UNSUPPORTED_RECORD_ACCESS {declNode.File}:{declNode.LineNo} expected member of {baseName}");
                    return LowerSelectorsOnDecl(baseName, declNode, isn.Selectors.Items, isn, scope, parent, sm);
                }
                case ScopedNameSyntax sc:
                {
                    if (sc is { Separator.Kind: TokenKind.Dot, Left: NameSyntax eventName, Right: IdentifierNameSyntax { Identifier.ValueText: "triggered" } } &&
                        TryLowerTriggered(eventName, sc, scope, parent, sm) is { } eventState)
                        return eventState;
                    if (sc.Separator.Kind==TokenKind.Dot && sc.Right is IdentifierSelectNameSyntax selectedParam &&
                        InstanceArray(sc.Left,selectedParam.Identifier.ValueText,scope) is { } instanceArray &&
                        TryLowerConstArraySelect(instanceArray,selectedParam.Selectors.Items,sc,scope,parent,sm) is { } selectedValue)
                        return selectedValue;
                    if (ClassLabel(sc,scope,parent,sm) is { } scopedLabel) return scopedLabel;
                    if (IndexedRecordPath(sc, scope, parent, sm) is { } indexedPath) return indexedPath;
                    if (sc is { Separator.Kind: TokenKind.Dot, Right: IdentifierSelectNameSyntax propertyRow } &&
                        ClassArraySelect(new ScopedNameSyntax(sc.Left, sc.Separator, new IdentifierNameSyntax(propertyRow.Identifier)),
                            [.. propertyRow.Selectors.Items], sc, scope, parent, sm) is { } propertyElement) return propertyElement;
                    if (sc is { Separator.Kind: TokenKind.Dot, Right: IdentifierSelectNameSyntax packedRow } &&
                        ClassPackedSelect(new ScopedNameSyntax(sc.Left, sc.Separator, new IdentifierNameSyntax(packedRow.Identifier)),
                            [.. packedRow.Selectors.Items], sc, scope, parent, sm) is { } packedElement) return packedElement;
                    if (RecordPath(sc,scope) is { } recordArray)
                    {
                        if (sc.Right is IdentifierSelectNameSyntax select)
                            return LowerSelectorsOnDecl(recordArray.Name,recordArray,select.Selectors.Items,sc,scope,parent,sm);
                        return MakeRefObj(recordArray.Name,recordArray,parent);
                    }
                    if (MemberOfElement(sc, scope) is { } elementMember) return LowerExpr(elementMember, scope, parent, sm);
                    if (sc.Separator.Kind == TokenKind.Dot)
                    {
                        if (sc.Right is IdentifierNameSyntax dotMember)
                        {
                            if (TryLowerParenlessMethodCall(sc.Left, dotMember.Identifier.ValueText, sc, scope, parent, sm) is { } dotCall)
                                return dotCall;
                            if (TryVifTypeParam(sc.Left, dotMember.Identifier.ValueText, scope, sm, out var vifConst))
                                return MakeWideOrIntConst(in vifConst, sc, parent, sm);
                        }
                        var parts = new List<string>();
                        if (CollectDottedPartsEval(sc, scope, parts) && (parts.Count >= 2 || parts[0].StartsWith("$root.", StringComparison.Ordinal)))
                        {
                            string dotted = string.Join('.', parts);
                            if (TryInterfaceConstant(scope, parts, out var ifcConst))
                                return MakeWideOrIntConst(in ifcConst, sc, parent, sm);
                            if (scope.TryLookupWideParam(dotted, out var wbDot))
                                return MakeWideOrIntConst(in wbDot, sc, parent, sm);
                            if (scope.ResolveNamedBlockDecl(parts) is { } nbDecl)
                            {
                                var nbRef = MakeRefObj(dotted, nbDecl, parent);
                                SetLoc(nbRef, sc, sm);
                                return nbRef;
                            }
                            return BuildHierPath(parts, sc, scope, parent, sm);
                        }
                    }
                    if (EvalConstBits(sc, scope, null, 0) is ConstBits wbSc)
                    {
                        var c = MakeWideOrIntConst(in wbSc, sc, parent, sm);
                        if (sc.Separator.Kind == TokenKind.DoubleColon &&
                            TryInferExprType(sc, scope, parent, sm) is { Typespec: { } scTs } &&
                            UnwrapRefTypespec(scTs) is { } unwrappedTs && (unwrappedTs.ObjectType is UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec ||
                            unwrappedTs.ObjectType == UhdmObjectType.EnumTypespec && parent.ObjectType is UhdmObjectType.SysFuncCall or UhdmObjectType.SysTaskCall))
                            c.SetRef("Typespec", WrapRefTypespec(unwrappedTs, c));
                        else if (sc is { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax home, Right: IdentifierNameSyntax label } &&
                            parent.ObjectType is UhdmObjectType.SysFuncCall or UhdmObjectType.SysTaskCall && pkgEnums.TryGetValue(home.Identifier.ValueText, out var labels) &&
                            labels.TryGetValue(label.Identifier.ValueText, out var known) && known.Node.Parent is { ObjectType: UhdmObjectType.EnumTypespec } names)
                            c.SetRef("Typespec", WrapRefTypespec(names, c));
                        return sc is { Separator.Kind: TokenKind.DoubleColon, Right: IdentifierSelectNameSyntax element } &&
                            ConstantArray(sc, scope, out _) is { } elements ? WithElementType(c, elements, element.Selectors.Items, parent) : c;
                    }
                    if (CanExpand() && sc is { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax letPackage, Right: IdentifierNameSyntax letId } &&
                        LookupLetDecl(letPackage.Identifier.ValueText, letId.Identifier.ValueText, scope) is { } packageLet)
                        return LowerLet(packageLet, null, scope, parent, sm);
                    if (sc.Separator.Kind == TokenKind.DoubleColon && IsUnitScopeRef(sc.Left))
                    {
                        if (sc.Right is IdentifierNameSyntax unitId)
                        {
                            string uName = unitId.Identifier.ValueText;
                            if (CanExpand() && rootScope.LookupLetDecl(uName) is { } unitLet)
                                return LowerLet(unitLet, null, scope, parent, sm);
                            if (rootScope.LookupDecl(uName) is { } unitDecl)
                            {
                                var ur = MakeRefObj(uName, unitDecl, parent);
                                SetLoc(ur, sc, sm);
                                return ur;
                            }
                            if (rootScope.LookupConstArray(uName) is { } uCarr &&
                                LowerConstArrayPattern(uCarr, sc, parent, sm) is { } uCarrPat)
                                return uCarrPat;
                        }
                        if (sc.Right is IdentifierSelectNameSyntax unitIsn &&
                            rootScope.LookupDecl(unitIsn.Identifier.ValueText) is { } unitArrDecl)
                            return LowerSelectorsOnDecl(unitIsn.Identifier.ValueText, unitArrDecl, unitIsn.Selectors.Items, sc, rootScope, parent, sm);
                    }
                    if (sc.Separator.Kind == TokenKind.DoubleColon &&
                        sc.Left is IdentifierNameSyntax p && sc.Right is IdentifierSelectNameSyntax isn)
                    {
                        string pn = p.Identifier.ValueText, snm = isn.Identifier.ValueText;
                        EnsurePackageElaborated(pn);
                        if (pkgWideParams.TryGetValue(pn, out var wm) && wm.TryGetValue(snm, out var wb) &&
                            pkgParamPackedDims.TryGetValue(pn, out var pdm) && pdm.TryGetValue(snm, out var pdims) &&
                            pdims.Length >= 2 &&
                            BuildPackedParamMux(wb, pdims, isn.Selectors.Items, sc, scope, parent, sm) is { } mux)
                            return mux;
                        if (pkgConstArrays.TryGetValue(pn, out var cam) && cam.TryGetValue(snm, out var carr) &&
                            TryLowerConstArraySelect(carr, isn.Selectors.Items, sc, scope, parent, sm) is { } lutNode)
                            return WithElementType(lutNode, carr, isn.Selectors.Items, parent);
                        if (pkgDecls.TryGetValue(pn, out var pdecls) && pdecls.TryGetValue(snm, out var pdecl))
                        {
                            var pscopeTmp = new ScopeContext { Parent = scope };
                            pscopeTmp.Decls[snm] = pdecl;
                            if (pkgDeclTypes.TryGetValue(pn, out var pdt) && pdt.TryGetValue(snm, out var pti))
                                pscopeTmp.DeclTypes[snm] = pti;
                            if (pkgArrayDims.TryGetValue(pn, out var padm) && padm.TryGetValue(snm, out var pdim))
                                pscopeTmp.ArrayDims[snm] = pscopeTmp.ArrayDims[pn + "::" + snm] = pdim;
                            return LowerSelectorsOnDecl(pn + "::" + snm, pdecl, isn.Selectors.Items, sc, pscopeTmp, parent, sm);
                        }
                    }
                    if (EvalConstReal(sc, scope) is null && EvalConst(sc, scope) is long cv)
                    {
                        var c = MakeUIntConst(cv, 32, true);
                        c.SetRef("Typespec", GetSignedConstTs());
                        c.Parent = parent;
                        SetLoc(c, sc, sm);
                        return c;
                    }
                    if (sc.Separator.Kind == TokenKind.DoubleColon &&
                        sc.Left is IdentifierNameSyntax vp && sc.Right is IdentifierNameSyntax vs)
                    {
                        string pn = vp.Identifier.ValueText, snm = vs.Identifier.ValueText;
                        EnsurePackageElaborated(pn);
                        if (pkgDecls.TryGetValue(pn, out var vdm) && vdm.TryGetValue(snm, out var vdecl))
                        {
                            var vr = MakeRefObj(pn + "::" + snm, vdecl, parent);
                            SetLoc(vr, sc, sm);
                            return vr;
                        }
                        if (pkgConstArrays.TryGetValue(pn, out var pcam) && pcam.ContainsKey(snm) && ReadsWholeArray(parent))
                        {
                            DeclareWholeConstant(sc, scope);
                            if (vdm != null && vdm.ContainsKey(snm)) return LowerExpr(sc, scope, parent, sm);
                        }
                        if (pcam != null && pcam.TryGetValue(snm, out var pCarr) &&
                            LowerConstArrayPattern(pCarr, sc, parent, sm) is { } pCarrPat)
                            return pCarrPat;
                    }
                    // A selected or keyword receiver has no dotted name. It is a value whose member is read.
                    if (sc.Separator.Kind == TokenKind.Dot && ReceiverClass(sc.Left, scope) != null)
                    {
                        if (sc.Right is IdentifierNameSyntax property)
                            return LowerExpr(new MemberAccessExpressionSyntax(sc.Left, sc.Separator, property.Identifier), scope, parent, sm);
                        if (sc.Right is IdentifierSelectNameSyntax { Selectors.Count: > 0 } propertyPart)
                        {
                            ExpressionSyntax part = new MemberAccessExpressionSyntax(sc.Left, sc.Separator, propertyPart.Identifier);
                            foreach (var select in propertyPart.Selectors.Items) part = new ElementSelectExpressionSyntax(part, select);
                            return LowerExpr(part, scope, parent, sm);
                        }
                    }
                    if (sc.Separator.Kind == TokenKind.DoubleColon && sc.Right is IdentifierSelectNameSyntax staticPart &&
                        StaticMember(new ScopedNameSyntax(sc.Left, sc.Separator, new IdentifierNameSyntax(staticPart.Identifier)), scope, "Variables", sm) is { } staticArray)
                    {
                        var members = classEnvironments.GetValueOrDefault(staticArray.Parent!);
                        var declared = members?.LookupDeclType(staticArray.Name);
                        return LowerSelectorsOnDecl(staticArray.Parent!.Name + "::" + staticArray.Name, staticArray, staticPart.Selectors.Items, sc, scope, parent, sm,
                            declared?.PackedDims, resolvedShape: members?.LookupArrayDims(staticArray.Name), baseSigns: declared?.PackedLevelSigned);
                    }
                    var r = MakeRefObj(ExtractNameText(sc), null, parent);
                    SetLoc(r, sc, sm);
                    if (StaticMember(sc,scope,"Variables",sm) is { } field)
                    {
                        r.SetRef("Actual_group",field);
                        if (sc.Left is ClassNameSyntax) r.SetString("VpiName",field.Parent!.Name+"::"+field.Name);
                        return r;
                    }
                    if (StaticMember(sc,scope,"Task_funcs",sm) is { ObjectType: UhdmObjectType.Function } fnDecl)
                    {
                        var call = db.Create(UhdmObjectType.FuncCall);
                        call.Parent = parent;
                        SetLoc(call, sc, sm);
                        call.SetString("VpiName", fnDecl.Parent!.Name + "::" + fnDecl.Name);
                        call.SetRef("Function", fnDecl);
                        return call;
                    }
                    return r;
                }
                case ElementSelectExpressionSyntax ese:
                {
                    var sels = new List<ElementSelectSyntax>();
                    ExpressionSyntax? cur = ese;
                    while (cur is ElementSelectExpressionSyntax e)
                    {
                        sels.Add(e.Select);
                        cur = e.Left;
                    }
                    sels.Reverse();
                    if (cur!=null && RecordArrayValue(cur,scope) is { } fieldArray)
                    {
                        if (TryLowerConstArraySelect(fieldArray,sels,ese,scope,parent,sm) is { } selected) return selected;
                        var rejected=db.Create(UhdmObjectType.UnsupportedExpr);
                        SetLoc(rejected,ese,sm);
                        AddError($"VFE_RECORD_ARRAY {rejected.File}:{rejected.LineNo} expected a supported field subscript");
                        return rejected;
                    }
                    if (cur!=null && HierarchicalArraySelect(cur,sels,ese,scope,parent,sm) is { } selectedArray)
                        return selectedArray;
                    if (AwaitsInstance(ese,scope)) return LowerUntilKnown(ese,scope,parent,sm);
                    string baseName = string.Empty;
                    UhdmNode? baseActual = null;
                    if (cur is IdentifierNameSyntax id)
                    {
                        string nm = id.Identifier.ValueText;
                        if (TryLookupLetArgPop(nm, out var subst, out var tail))
                        {
                            letDepth++;
                            var from = ScopeOfArgument(nm, tail, scope);
                            var baseNode = subst is ExpressionSyntax se ? LowerExpr(se, from, parent, sm) : LowerPropertyExpr(subst, from, parent, sm);
                            letDepth--;
                            RestoreLetArgFrames(tail);
                            if (baseNode.ObjectType == UhdmObjectType.RefObj)
                            {
                                baseName = baseNode.Name;
                                baseActual = baseNode.GetFieldRef("Actual_group") ?? baseNode;
                            }
                            else
                            {
                                baseActual = baseNode;
                            }
                        }
                        else
                        {
                            baseName = nm;
                            baseActual = scope.LookupDecl(nm);
                        }
                    }
                    else if (cur is ScopedNameSyntax)
                    {
                        if (TryEvalSelectChainBits(string.Empty, cur, CollectionsMarshal.AsSpan(sels), scope, null, 0, out var folded))
                        {
                            var c = MakeBitsConst(in folded);
                            c.Parent = parent;
                            SetLoc(c, ese, sm);
                            return c;
                        }
                        if (TryLowerScopedPackedParamMux(cur, sels, ese, scope, parent, sm) is { } mux)
                            return mux;
                        baseActual = LowerExpr(cur, scope, parent, sm);
                    }
                    else
                    {
                        inElementSelectBase++;
                        try { baseActual = LowerExpr(cur, scope, parent, sm); }
                        finally { inElementSelectBase--; }
                    }
                    var baseMemberTs = baseName.Length == 0 ? ResolveMemberTypespec(cur, scope) : null;
                    var basePdims = baseMemberTs is not null ? packedDimsByTs.GetValueOrDefault(baseMemberTs) : null;
                    bool[]? baseSigns = null;
                    if (baseName.Length==0 && HierarchicalPackedType(cur,scope) is { } remote)
                    {
                        basePdims = remote.PackedDims;
                        baseSigns = remote.PackedLevelSigned;
                    }
                    if (baseName.Length==0 && RecordFieldMatrix(cur,scope,out bool packedRecord) is { } matrix)
                    {
                        for (int i=0;i<sels.Count && i<matrix.Axes.Length;i++)
                        {
                            var axis=matrix.Axes[i];
                            if (sels[i].Selector is BitSelectSyntax index && (EvalConst(index.Expr,scope) is not long at ||
                                at>=axis.Low && at<=Math.Max(axis.Left,axis.Right))) continue;
                            var invalid=db.Create(UhdmObjectType.UnsupportedExpr);
                            SetLoc(invalid,ese,sm);
                            AddError($"VFE_RECORD_ARRAY {invalid.File}:{invalid.LineNo} invalid or unsupported select on [{axis.Left}:{axis.Right}]");
                            return invalid;
                        }
                        if (!packedRecord)
                        {
                            int rank=matrix.Axes.Length;
                            if (sels.Count<=rank) return LowerSelectorsOnDecl(baseName, baseActual, sels, ese, scope, parent, sm);
                            var element=LowerSelectorsOnDecl(baseName, baseActual, sels.GetRange(0,rank), ese, scope, parent, sm);
                            return LowerSelectorsOnDecl(baseName, element, sels.GetRange(rank,sels.Count-rank), ese, scope, parent, sm, ElementAxes(matrix.Element), baseSigns: matrix.Element.PackedLevelSigned);
                        }
                        basePdims=[..matrix.Axes.Select(a=>(a.Left,a.Right)),..ElementAxes(matrix.Element)];
                        baseSigns=ElementSigns(matrix.Axes.Length,matrix.Element);
                        baseMemberTs=null;
                    }
                    if (baseName.Length==0 && RecordFieldAxis(cur,scope) is { } field)
                    {
                        var axis=field.Axis;
                        if (sels[0].Selector is RangeSelectSyntax range && RecordSlice(axis,range,scope)==null ||
                            sels[0].Selector is BitSelectSyntax bit && EvalConst(bit.Expr,scope) is long sub &&
                            (sub<axis.Low || sub>Math.Max(axis.Left,axis.Right)))
                        {
                            var invalid=db.Create(UhdmObjectType.UnsupportedExpr);
                            SetLoc(invalid,ese,sm);
                            AddError($"VFE_RECORD_ARRAY {invalid.File}:{invalid.LineNo} invalid or unsupported select on [{axis.Left}:{axis.Right}]");
                            return invalid;
                        }
                        basePdims=[(axis.Left,axis.Right),..ElementAxes(field.Element)];
                        baseSigns=ElementSigns(1,field.Element);
                        baseMemberTs=null;
                    }
                    return LowerSelectorsOnDecl(baseName, baseActual, sels, ese, scope, parent, sm, basePdims, baseMemberTs, baseSigns: baseSigns,
                        // A constant carries no range of its own.
                        valueAxes: baseMemberTs is not null && baseActual?.ObjectType == UhdmObjectType.Constant
                            ? shiftedAxisByTs.GetValueOrDefault(baseMemberTs) : null);
                }
                case MemberAccessExpressionSyntax mae:
                {
                    if (ClassLabel(mae,scope,parent,sm) is { } dotLabel) return dotLabel;
                    if (AwaitsInstance(mae,scope)) return LowerUntilKnown(mae,scope,parent,sm);
                    if (mae.Name.ValueText == "triggered" &&
                        TryLowerTriggered(mae.Left, mae, scope, parent, sm) is { } triggeredOp)
                        return triggeredOp;
                    if (IndexedRecordPath(mae, scope, parent, sm) is { } indexed) return indexed;
                    // A bare method on an indexed sequence must keep the
                    // subscript. A dotted hierarchical name would discard it.
                    if (mae.Name.ValueText is "sum" or "size")
                    {
                        string? baseId=mae.Left switch
                        {
                            IdentifierSelectNameSyntax selected when selected.Selectors.Count==1=>selected.Identifier.ValueText,
                            ElementSelectExpressionSyntax {Left:IdentifierNameSyntax head}=>head.Identifier.ValueText,
                            _=>null
                        };
                        if (baseId!=null && scope.LookupDecl(baseId) is { } rows && sequenceAxes.ContainsKey(rows))
                            return MethodCall(mae,null,scope,parent,sm,false)!;
                    }
                    // A row of a nested array has only methods.
                    if (NestedTarget(mae.Left,scope) is {Selected:>0})
                        return MethodCall(mae,null,scope,parent,sm,false)!;
                    // Resolve the field before the optional parentheses.
                    // The record itself has no array methods.
                    if (mae.Name.ValueText=="size" && ColumnPath(mae.Left,scope) is {Inner.Length:0,Outer.Length:0} member &&
                        member.Field.GetFieldInt("VpiArrayType") is UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray)
                        return MethodCall(mae,null,scope,parent,sm,false)!;
                    // Array locators are functions even without parentheses.
                    // Keep a field of the same name on a class or record as a field.
                    if (mae.Name.ValueText is "min" or "max" && mae.Left is IdentifierNameSyntax receiverId &&
                        scope.LookupDecl(receiverId.Identifier.ValueText)?.ObjectType==UhdmObjectType.ArrayVar)
                        return MethodCall(mae,null,scope,parent,sm,false)!;
                    if (TryLowerParenlessMethodCall(mae.Left, mae.Name.ValueText, mae, scope, parent, sm) is { } parenlessCall)
                        return parenlessCall;
                    if (TryVifTypeParam(mae.Left, mae.Name.ValueText, scope, sm, out var vifParamConst))
                        return MakeWideOrIntConst(in vifParamConst, mae, parent, sm);
                    var parts = new List<string>();
                    if (CollectDottedPartsEval(mae, scope, parts) && (parts.Count >= 2 || parts[0].StartsWith("$root.", StringComparison.Ordinal)))
                    {
                        string dotted = string.Join('.', parts);
                        if (TryInterfaceConstant(scope, parts, out var ifcConst))
                            return MakeWideOrIntConst(in ifcConst, mae, parent, sm);
                        if (scope.TryLookupWideParam(dotted, out var wbDot))
                        {
                            var field = MakeWideOrIntConst(in wbDot, mae, parent, sm);
                            if (parent.ObjectType is UhdmObjectType.SysFuncCall or UhdmObjectType.SysTaskCall or UhdmObjectType.MethodFuncCall &&
                                parts.Count == 2 && FieldType(scope.LookupDecl(parts[0]) ?? scope.LookupDeclType(parts[0])?.Typespec, parts[1]) is { ObjectType: UhdmObjectType.EnumTypespec } labels)
                                field.SetRef("Typespec", WrapRefTypespec(labels, field));
                            return field;
                        }
                        if (TryLookupHierarchicalParam(scope, parts, out var hBits, out var hReal, out var hStr))
                        {
                            if (hReal is double hrv)
                            {
                                return RealConstant(hrv, mae, parent, sm);
                            }
                            if (hStr is string hsv)
                            {
                                var scNode = db.Create(UhdmObjectType.Constant);
                                scNode.Parent = parent;
                                SetLoc(scNode, mae, sm);
                                scNode.SetInt("VpiConstType", UhdmVpi.VpiStringConst);
                                scNode.SetString("VpiValue", "STRING:" + hsv);
                                scNode.SetString("VpiDecompile", hsv);
                                scNode.SetInt("VpiSize", TextBytes.Count(hsv) * 8);
                                return scNode;
                            }
                            return MakeWideOrIntConst(in hBits, mae, parent, sm);
                        }
                        if (scope.LookupDecl(dotted) is { } declId && !escapedDotNames.Contains(declId))
                        {
                            var r = MakeRefObj(dotted, declId, parent);
                            SetLoc(r, mae, sm);
                            return r;
                        }
                        if (scope.ResolveNamedBlockDecl(parts) is { } nbDecl)
                        {
                            var r = MakeRefObj(dotted, nbDecl, parent);
                            SetLoc(r, mae, sm);
                            return r;
                        }
                        return BuildHierPath(parts, mae, scope, parent, sm);
                    }
                    string fieldName = mae.Name.ValueText;
                    if (ResolveExprStructTypespec(mae.Left, scope) is { } tsNode &&
                        FindStructMemberRange(tsNode, fieldName) is (uint hi, uint lo, var memberType))
                    {
                        if (mae.Left is ScopedNameSyntax { Left: IdentifierNameSyntax pkgL, Right: IdentifierNameSyntax symL } &&
                            (!pkgDecls.TryGetValue(pkgL.Identifier.ValueText, out var pdm) ||
                             !pdm.TryGetValue(symL.Identifier.ValueText, out var pdn) ||
                             pdn.ObjectType == UhdmObjectType.Parameter) &&
                            EvalConstBits(mae, scope, null, 0) is ConstBits cb)
                        {
                            return MakeWideOrIntConst(in cb, mae, parent, sm);
                        }
                        return LowerPackedField(mae,scope,parent,sm,hi,lo,memberType);
                    }
                    // Preserve a non-dotted receiver such as a queue
                    // selection or unpacked struct with non-integral leaves.
                    var hp = db.Create(UhdmObjectType.HierPath);
                    hp.Parent = parent;
                    SetLoc(hp, mae, sm);
                    var receiver = LowerExpr(mae.Left, scope, hp, sm);
                    // A call that was worked out already is a number. Its type says where the member is.
                    if (receiver.ObjectType == UhdmObjectType.Constant && receiver.GetFieldRef("Typespec") is null &&
                        TryInferExprType(mae.Left, scope, receiver, sm)?.Typespec is { } folded)
                        receiver.SetRef("Typespec", WrapRefTypespec(folded, receiver));
                    hp.AddListRef("Path_elems", receiver);
                    hp.AddListRef("Path_elems", MakeRefObj(fieldName, null, hp));
                    if (LookupContainer(mae, scope) is { } storage) pathStorage[hp] = storage;
                    return hp;
                }
                case EmptyQueueExpressionSyntax empty:
                {
                    // An empty sequence is a value with no elements. A
                    // scalar fallback would invent one element or a width.
                    var call=db.Create(UhdmObjectType.FuncCall);
                    call.Parent=parent;
                    SetLoc(call,empty,sm);
                    call.SetString("VpiName","__empty_queue__");
                    return call;
                }
                case ConcatenationExpressionSyntax ce:
                    return LowerConcatList(ce.Expressions, ce, scope, parent, sm);
                case MultipleConcatenationExpressionSyntax mce:
                {
                    var repConst = EvalConst(mce.Expression, scope);
                    if (options.ReplicationLimit > 0 && repConst is long rcLim && rcLim > options.ReplicationLimit)
                    {
                        var zlim = MakeUIntConst(0, 1, false);
                        zlim.Parent = parent;
                        SetLoc(zlim, mce, sm);
                        AddError($"VFE_REPLICATION_LIMIT {zlim.File}:{zlim.LineNo} replication count {rcLim} exceeds limit {options.ReplicationLimit}");
                        return zlim;
                    }
                    if (repConst is <= 0 || IsEmptyConcat(mce.Concatenation, scope))
                    {
                        var z = MakeUIntConst(0, 0, false);
                        z.Parent = parent;
                        SetLoc(z, mce, sm);
                        return z;
                    }
                    if (repConst == 1)
                        return LowerConcatList(mce.Concatenation.Expressions, mce.Concatenation, scope, parent, sm);
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, mce, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiMultiConcatOp);
                    var cnt = repConst is long rc ? MakeUIntConst(rc) : LowerExpr(mce.Expression, scope, op, sm);
                    cnt.Parent = op;
                    op.AddListRef("Operands", cnt);
                    op.AddListRef("Operands", LowerConcatList(mce.Concatenation.Expressions, mce.Concatenation, scope, op, sm));
                    return op;
                }
                case ConditionalExpressionSyntax ce:
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, ce, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiConditionOp);
                    op.AddListRef("Operands", LowerPredicate(ce.Predicate, scope, op, sm, out var bound));
                    if (bound is not null) RejectBoundSelects(ce.Left, bound, sm);
                    var left=LowerExpr(ce.Left,scope,op,sm);
                    if (bound is not null) letArgFrames.RemoveAt(letArgFrames.Count - 1);
                    var right=LowerExpr(ce.Right,scope,op,sm);
                    op.AddListRef("Operands",left);
                    op.AddListRef("Operands",right);
                    if (EnumDomain(left) is { } domain && ReferenceEquals(domain,EnumDomain(right)))
                        op.SetRef("Typespec",WrapRefTypespec(domain,op));
                    return op;
                }
                case SystemNameSyntax sn:
                {
                    if (sn.SystemIdentifier.ValueText == "$inferred_disable")
                    {
                        if (scope.LookupDefaultDisable() is var (defDis, defDisScope))
                            return LowerExpr(defDis, defDisScope, parent, sm);
                        var zero = MakeUIntConst(0, 1, false);
                        zero.Parent = parent;
                        SetLoc(zero, sn, sm);
                        return zero;
                    }
                    var call = db.Create(UhdmObjectType.SysFuncCall);
                    call.Parent = parent;
                    SetLoc(call, sn, sm);
                    call.SetString("VpiName", sn.SystemIdentifier.ValueText);
                    return call;
                }
                case InvocationExpressionSyntax inv:
                {
                    bool isProcessSelf = (inv.Left is ScopedNameSyntax { Left: IdentifierNameSyntax ownerType, Right: IdentifierNameSyntax name } self &&
                        self.Separator.Kind == TokenKind.DoubleColon && ownerType.Identifier.ValueText == "process" &&
                        name.Identifier.ValueText == "self" && scope.LookupTypedef("process") == null) ||
                        (inv.Left is ScopedNameSyntax
                        {
                            Left: ScopedNameSyntax
                            {
                                Left: IdentifierNameSyntax { Identifier.ValueText: "std" },
                                Right: IdentifierNameSyntax { Identifier.ValueText: "process" },
                                Separator: { Kind: TokenKind.DoubleColon }
                            },
                            Right: IdentifierNameSyntax { Identifier.ValueText: "self" },
                            Separator: { Kind: TokenKind.DoubleColon }
                        } && scope.LookupTypedef("std") == null && !packages.ContainsKey("std"));
                    if (isProcessSelf)
                    {
                        var current=db.Create(UhdmObjectType.SysFuncCall);
                        current.Parent=parent;
                        SetLoc(current,inv,sm);
                        if (inv.Arguments?.Parameters.Count!=0 || inv.Attributes.Count!=0)
                            AddError($"VFE_PROCESS_SELF {current.File}:{current.LineNo} expected process::self()");
                        if (!scope.TimingOff) RequireTiming(inv.FirstToken(), sm, "process::self()");
                        current.SetString("VpiName","vfe.process.self");
                        current.SetRef("Typespec",WrapRefTypespec(ProcessType().Typespec!,current));
                        return current;
                    }
                    if (CanExpand())
                    {
                        string? letPkg = null;
                        string letName = string.Empty;
                        if (inv.Left is IdentifierNameSyntax lid) letName = lid.Identifier.ValueText;
                        else if (inv.Left is ScopedNameSyntax { Left: IdentifierNameSyntax lp, Right: IdentifierNameSyntax ls })
                        {
                            letPkg = lp.Identifier.ValueText;
                            letName = ls.Identifier.ValueText;
                        }
                        if (letName.Length > 0 && LookupLetDecl(letPkg, letName, scope) is { } ld)
                            return LowerLet(ld, inv.Arguments, scope, parent, sm);
                    }
                    if (NestedQuery(inv,scope,parent,sm) is { } nestedQuery) return nestedQuery;
                    if (SequenceQuery(inv,scope,parent,sm) is { } query) return query;
                    if (StaticArrayQuery(inv,scope,parent,sm) is { } staticQuery) return staticQuery;
                    if (FixedArrayCall(inv,scope,parent,sm) is { } arrayResult) return arrayResult;
                    runtimeOpportunisticFold++;
                    try
                    {
                        if (TryFoldConstCall(inv, scope, null, 0) is ConstBits bv)
                        {
                            var c = MakeBitsConst(bv);
                            c.Parent = parent;
                            SetLoc(c, inv, sm);
                            KeepReturnedEnum(c, inv, scope, parent);
                            return c;
                        }
                        if (EvalConstBits(inv, scope, null, 0) is ConstBits wb)
                        {
                            var c = MakeBitsConst(wb);
                            c.Parent = parent;
                            SetLoc(c, inv, sm);
                            KeepReturnedEnum(c, inv, scope, parent);
                            return c;
                        }
                        if (EvalConst(inv, scope) is long cv)
                        {
                            var c = MakeUIntConst(cv, 32, cv < 0);
                            c.Parent = parent;
                            SetLoc(c, inv, sm);
                            return c;
                        }
                    }
                    finally { runtimeOpportunisticFold--; }
                    bool unitCall = inv.Left is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: var unitL, Right: IdentifierNameSyntax } &&
                        IsUnitScopeRef(unitL);
                    string fn = unitCall
                        ? ((IdentifierNameSyntax)((ScopedNameSyntax)inv.Left).Right).Identifier.ValueText
                        : inv.Left switch
                        {
                            SystemNameSyntax sn => sn.SystemIdentifier.ValueText,
                            IdentifierNameSyntax id => id.Identifier.ValueText,
                            ScopedNameSyntax scFn => ExtractNameText(scFn),
                            _ => string.Empty,
                        };
                    var named = inv.Left is SystemNameSyntax ? scope.LookupFunction(fn) : null;
                    bool isSys = !unitCall && fn.StartsWith('$') && named is null;
                    if (!isSys && inv.Left is IdentifierNameSyntax &&
                        scope.LookupFunction(fn) is null &&
                        scope.LookupDecl(fn) is null &&
                        StaticMember(inv.Left, scope, "Task_funcs", sm) is null)
                    {
                        string? vamsSys = fn switch
                        {
                            "asin" => "$asin", "asinh" => "$asinh",
                            "atan" => "$atan", "atan2" => "$atan2", "atanh" => "$atanh",
                            "ceil" => "$ceil", "cos" => "$cos", "cosh" => "$cosh",
                            "exp" => "$exp", "floor" => "$floor", "hypot" => "$hypot",
                            "ln" => "$ln", "log" => "$log10",
                            "pow" => "$pow", "sin" => "$sin", "sinh" => "$sinh",
                            "sqrt" => "$sqrt", "tan" => "$tan", "tanh" => "$tanh",
                            _ => null,
                        };
                        if (vamsSys is not null) { fn = vamsSys; isSys = true; }
                    }
                    if (isSys && fn == "$typename" &&
                        inv.Arguments?.Parameters.FirstNode is OrderedArgumentSyntax tnArgEarly &&
                        UnwrapPropExpr(tnArgEarly.Expr) is { } tnExprEarly &&
                        ResolveTypenameString(tnExprEarly, scope, parent, sm) is string tnStr)
                    {
                        var tnConst = db.Create(UhdmObjectType.Constant);
                        tnConst.Parent = parent;
                        SetLoc(tnConst, inv, sm);
                        tnConst.SetInt("VpiConstType", UhdmVpi.VpiStringConst);
                        tnConst.SetString("VpiValue", "STRING:" + tnStr);
                        tnConst.SetString("VpiDecompile", "\"" + tnStr + "\"");
                        return tnConst;
                    }
                    if (isSys && LowerClockedSample(fn, inv, scope, parent, sm) is { } sampled) return sampled;
                    var call = db.Create(isSys ? UhdmObjectType.SysFuncCall : UhdmObjectType.FuncCall);
                    call.Parent = parent;
                    SetLoc(call, inv, sm);
                    call.SetString("VpiName", fn);
                    void Bind(UhdmNode target)
                    {
                        if (target.ObjectType==UhdmObjectType.Task)
                            AddError($"VFE_TASK_AS_FUNCTION {call.File}:{call.LineNo} {fn} has no value");
                        else call.SetRef("Function",target);
                    }
                    if (!isSys)
                    {
                        if (!unitCall && (named ?? StaticMember(inv.Left,scope,"Task_funcs",sm)) is { } methodDecl)
                        {
                            Bind(methodDecl);
                            if (methodDecl.ObjectType==UhdmObjectType.Function && inv.Left is ScopedNameSyntax { Left: ClassNameSyntax })
                                call.SetString("VpiName",methodDecl.Parent!.Name+"::"+methodDecl.Name);
                        }
                        else if (inv.Left is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: var unitLeft, Right: IdentifierNameSyntax unitFn } &&
                                 IsUnitScopeRef(unitLeft))
                        {
                            string ufn = unitFn.Identifier.ValueText;
                            call.SetString("VpiName", ufn);
                            if (rootScope.LookupFunction(ufn) is { } uTarget)
                                Bind(uTarget);
                        }
                        else if (inv.Left is ScopedNameSyntax { Left: IdentifierNameSyntax fp, Right: IdentifierNameSyntax fs })
                        {
                            string pn = fp.Identifier.ValueText, snm = fs.Identifier.ValueText;
                            EnsurePackageElaborated(pn);
                            if (pkgFunctions.TryGetValue(pn, out var fm) && fm.TryGetValue(snm, out var ptf))
                                Bind(ptf);
                        }
                        else if (scope.LookupFunction(fn) is { } targetFn)
                        {
                            Bind(targetFn);
                        }
                    }
                    if (!isSys)
                    {
                        BindCallArguments(call, call.GetFieldRef("Function"), inv.Arguments, scope, sm);
                    }
                    else if (inv.Arguments is not null)
                    {
                        foreach (var a in inv.Arguments.Parameters.Nodes)
                        {
                            if (a is EmptyArgumentSyntax && IsPositionalOptionalSysCall(fn))
                            {
                                var nullArg = db.Create(UhdmObjectType.Operation);
                                nullArg.Parent = call;
                                SetLoc(nullArg, a, sm);
                                nullArg.SetInt("VpiOpType", UhdmVpi.VpiNullOp);
                                call.AddListRef("Tf_call_args", nullArg);
                                continue;
                            }
                            ExpressionSyntax? inner = a switch
                            {
                                OrderedArgumentSyntax oa => UnwrapPropExpr(oa.Expr),
                                NamedArgumentSyntax na => UnwrapPropExpr(na.Expr),
                                _ => null,
                            };
                            if (inner is not null) call.AddListRef("Tf_call_args", LowerExpr(inner, scope, call, sm));
                        }
                    }
                    return call;
                }
                case CastExpressionSyntax ce:
                {
                    if (EvalConstBits(ce, scope, null, 0) is ConstBits wb)
                    {
                        var c = MakeBitsConst(in wb);
                        c.Parent = parent;
                        if (ce.Left is IdentifierNameSyntax or ScopedNameSyntax &&
                            TryResolveTypeExpr(ce.Left,scope,c,sm)?.Typespec is {ObjectType:UhdmObjectType.EnumTypespec} domain)
                            c.SetRef("Typespec",WrapRefTypespec(domain,c));
                        SetLoc(c, ce, sm);
                        return c;
                    }
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, ce, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiCastOp);
                    op.AddListRef("Operands", LowerExpr(ce.Right.Expression, scope, op, sm));
                    if (EvalConst(ce.Left, scope) is long w && w > 0)
                    {
                        op.SetInt("VpiSize", w);
                    }
                    else if (TryResolveTypeExpr(ce.Left, scope, op, sm) is TypeInfo ti)
                    {
                        if (ti.Width > 0) op.SetInt("VpiSize", ti.Width);
                        if (ti.AliasKind is UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray or UhdmVpi.VpiStaticArray &&
                            ti.Typespec is not null)
                        {
                            var arrTs = db.Create(UhdmObjectType.ArrayTypespec);
                            arrTs.Parent = op;
                            SetLoc(arrTs, ce, sm);
                            arrTs.SetInt("VpiArrayType", ti.AliasKind.Value);
                            arrTs.SetRef("Elem_typespec", WrapRefTypespec(ti.Typespec, arrTs));
                            if (ti.AliasKind == UhdmVpi.VpiStaticArray)
                            {
                                if (ti.AliasDims is { Length: > 0 } adims)
                                    foreach (var (dl, dr) in adims)
                                        arrTs.AddListRef("Ranges", MakeRange(dl, dr, arrTs));
                                else if (ti.AliasRange is { } arng)
                                    arrTs.AddListRef("Ranges", MakeRange(arng.L, arng.R, arrTs));
                            }
                            op.SetRef("Typespec", WrapRefTypespec(arrTs, op));
                        }
                        else if (ti.Typespec is not null) op.SetRef("Typespec", ti.Typespec);
                    }
                    return op;
                }
                case SignedCastExpressionSyntax sce:
                {
                    if (EvalConstBits(sce, scope, null, 0) is ConstBits wb)
                    {
                        var c = MakeBitsConst(in wb);
                        c.Parent = parent;
                        SetLoc(c, sce, sm);
                        return c;
                    }
                    bool isSigned = sce.Signing.Kind == TokenKind.SignedKeyword;
                    var ts = isSigned ? GetSignedConstTs() : GetUnsignedConstTs();
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, sce, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiCastOp);
                    op.SetInt("VpiSize", -1);
                    op.SetRef("Typespec", ts);
                    op.AddListRef("Operands", LowerExpr(sce.Inner.Expression, scope, op, sm));
                    return op;
                }
                case InsideExpressionSyntax ie:
                {
                    if (CallMembership(ie,scope,parent,sm) is { } methodTest) return methodTest;
                    bool multiCheck = ie.Ranges is not null && (ie.Ranges.ValueRanges.Count > 1 ||
                        (ie.Ranges.ValueRanges.Count == 1 && ie.Ranges.ValueRanges.FirstNode is ValueRangeExpressionSyntax vre0 &&
                         !IsUnboundedExpr(vre0.Left, scope) && !IsUnboundedExpr(vre0.Right, scope)));
                    if (multiCheck && !IsPureReadExpr(ie.Expr))
                    {
                        var insideOp = db.Create(UhdmObjectType.Operation);
                        insideOp.Parent = parent;
                        SetLoc(insideOp, ie, sm);
                        insideOp.SetInt("VpiOpType", UhdmVpi.VpiInsideOp);
                        insideOp.AddListRef("Operands", LowerExpr(ie.Expr, scope, insideOp, sm));
                        foreach (var item in ie.Ranges!.ValueRanges.Nodes)
                        {
                            if (item is ValueRangeExpressionSyntax vre)
                            {
                                var r = db.Create(UhdmObjectType.Range);
                                r.Parent = insideOp;
                                SetLoc(r, vre, sm);
                                if (!IsUnboundedExpr(vre.Left, scope))
                                    r.SetRef("Left_expr", LowerExpr(vre.Left, scope, r, sm));
                                if (!IsUnboundedExpr(vre.Right, scope))
                                    r.SetRef("Right_expr", LowerExpr(vre.Right, scope, r, sm));
                                insideOp.AddListRef("Operands", r);
                            }
                            else
                            {
                                insideOp.AddListRef("Operands", LowerExpr(item, scope, insideOp, sm));
                            }
                        }
                        return insideOp;
                    }
                    UhdmNode? acc = null;
                    if (ie.Ranges is not null)
                    {
                        foreach (var item in ie.Ranges.ValueRanges.Nodes)
                        {
                            UhdmNode term;
                            if (item is ValueRangeExpressionSyntax vre)
                            {
                                bool leftUnb = IsUnboundedExpr(vre.Left, scope);
                                bool rightUnb = IsUnboundedExpr(vre.Right, scope);
                                if (leftUnb && rightUnb)
                                {
                                    term = MakeUIntConst(1, 1, false);
                                }
                                else if (leftUnb)
                                {
                                    term = db.Create(UhdmObjectType.Operation);
                                    term.SetInt("VpiOpType", UhdmVpi.VpiLeOp);
                                    term.AddListRef("Operands", LowerExpr(ie.Expr, scope, term, sm));
                                    term.AddListRef("Operands", LowerExpr(vre.Right, scope, term, sm));
                                }
                                else if (rightUnb)
                                {
                                    term = db.Create(UhdmObjectType.Operation);
                                    term.SetInt("VpiOpType", UhdmVpi.VpiGeOp);
                                    term.AddListRef("Operands", LowerExpr(ie.Expr, scope, term, sm));
                                    term.AddListRef("Operands", LowerExpr(vre.Left, scope, term, sm));
                                }
                                else
                                {
                                    var ge = db.Create(UhdmObjectType.Operation);
                                    ge.SetInt("VpiOpType", UhdmVpi.VpiGeOp);
                                    ge.AddListRef("Operands", LowerExpr(ie.Expr, scope, ge, sm));
                                    ge.AddListRef("Operands", LowerExpr(vre.Left, scope, ge, sm));
                                    var le = db.Create(UhdmObjectType.Operation);
                                    le.SetInt("VpiOpType", UhdmVpi.VpiLeOp);
                                    le.AddListRef("Operands", LowerExpr(ie.Expr, scope, le, sm));
                                    le.AddListRef("Operands", LowerExpr(vre.Right, scope, le, sm));
                                    term = db.Create(UhdmObjectType.Operation);
                                    term.SetInt("VpiOpType", UhdmVpi.VpiLogAndOp);
                                    ge.Parent = term;
                                    le.Parent = term;
                                    term.AddListRef("Operands", ge);
                                    term.AddListRef("Operands", le);
                                }
                            }
                            else
                            {
                                term = db.Create(UhdmObjectType.Operation);
                                // An unpacked set means element membership,
                                // not wildcard equality with the entire array.
                                bool collection=IsSequence(LookupContainer(item,scope)) || ReceiverRow(item,scope) is {ObjectType:UhdmObjectType.ArrayVar};
                                term.SetInt("VpiOpType",collection ? UhdmVpi.VpiInsideOp : UhdmVpi.VpiWildEqOp);
                                term.AddListRef("Operands", LowerExpr(ie.Expr, scope, term, sm));
                                term.AddListRef("Operands", LowerExpr(item, scope, term, sm));
                            }
                            if (acc is null)
                            {
                                acc = term;
                            }
                            else
                            {
                                var orOp = db.Create(UhdmObjectType.Operation);
                                orOp.SetInt("VpiOpType", UhdmVpi.VpiLogOrOp);
                                acc.Parent = orOp;
                                term.Parent = orOp;
                                orOp.AddListRef("Operands", acc);
                                orOp.AddListRef("Operands", term);
                                acc = orOp;
                            }
                        }
                    }
                    acc ??= MakeUIntConst(0, 1, false);
                    acc.Parent = parent;
                    SetLoc(acc, ie, sm);
                    return acc;
                }
                case AssignmentPatternExpressionSyntax ape:
                {
                    if (TypedArrayValue(ape,scope,parent,sm) is { } elements) return elements;
                    if (OrderedPattern(ape,scope,sm) is AssignmentPatternExpressionSyntax orderedItems && orderedItems!=ape)
                        return LowerExpr(orderedItems,scope,parent,sm);
                    // Packed rows of structures have as many items as rows, not as fields.
                    var rows = ape.Type is null ? null : ShapeOf(ResolveDataType(ape.Type, scope, parent, sm));
                    // A typed unpacked pattern has per-field context. Treating
                    // its unsized literals as a concatenation changes the layout.
                    if (ape.Type!=null && rows is null && ResolveStructTypespecNode(ape.Type,scope) is { } layout &&
                        constantRecordLayouts.Contains(layout) && EvalConstStructByTs(layout,ape,scope,0) is { } aggregate)
                    {
                        var packed=MakeBitsConst(aggregate.Full);
                        packed.Parent=parent;
                        SetLoc(packed,ape,sm);
                        return packed;
                    }
                    if (ape.Type is not null && rows is null && RecordPattern(new AssignmentPatternExpressionSyntax(null, ape.Pattern),
                            ResolveStructTypespecNode(ape.Type, scope), scope, parent, sm) is { } typed)
                        return typed;
                    if (ape.Type is null && patternTypes.TryGetValue(ape, out var context) && RecordPattern(ape, context, scope, parent, sm) is { } placed)
                        return placed;
                    if (sequencePatterns.Contains(ape)) return RowPattern(ape, scope, parent, sm);
                    if ((ape.Type is null ? patternShapes.GetValueOrDefault(ape) : rows) is { } shape &&
                        PackedPattern(ape, shape, scope, parent, sm) is { } vector) return vector;
                    if (ape.Pattern is SimpleAssignmentPatternSyntax sp)
                    {
                        if (ape.Type is not null && sp.Items.Count == 1 &&
                            ResolveDataType(ape.Type, scope, parent, sm) is { Typespec.ObjectType: UhdmObjectType.StructTypespec } spTi &&
                            !spTi.Typespec.GetFieldBool("VpiPacked") &&
                            spTi.Typespec.GetFieldList("Members") is { Count: 1 } spMems &&
                            spMems[0].GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec") is { ObjectType: UhdmObjectType.ArrayTypespec or UhdmObjectType.StructTypespec })
                        {
                            var wrap = db.Create(UhdmObjectType.Operation);
                            wrap.Parent = parent;
                            SetLoc(wrap, ape, sm);
                            wrap.SetInt("VpiOpType", UhdmVpi.VpiAssignmentPatternOp);
                            wrap.AddListRef("Operands", LowerExpr(sp.Items.Nodes.First(), scope, wrap, sm));
                            return wrap;
                        }
                        if (sp.Items.Count == 0) return EmptyMap(ape, parent, sm);   // only an array without elements has such a value
                        return LowerConcatList(sp.Items, ape, scope, parent, sm);
                    }
                    if (ape.Pattern is ReplicatedAssignmentPatternSyntax rp)
                    {
                        var cntV = EvalConst(rp.CountExpr, scope);
                        if (cntV is <= 0)
                        {
                            var z = MakeUIntConst(0, 0, false);
                            z.Parent = parent;
                            SetLoc(z, ape, sm);
                            return z;
                        }
                        if (cntV == 1) return LowerConcatList(rp.Items, ape, scope, parent, sm);
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, ape, sm);
                        op.SetInt("VpiOpType", UhdmVpi.VpiMultiConcatOp);
                        var cnt = cntV is long rc ? MakeUIntConst(rc) : LowerExpr(rp.CountExpr, scope, op, sm);
                        cnt.Parent = op;
                        op.AddListRef("Operands", cnt);
                        // Preserve assignment-pattern syntax until the consumer
                        // knows whether the target is an unpacked sequence.
                        // A packed replication must never resize a queue.
                        if (cntV is > 1 and <= int.MaxValue && rp.Items.Count==1)
                        {
                            var tag=db.Create(UhdmObjectType.Attribute);
                            tag.Parent=op;
                            tag.SetString("VpiName","vfe.pattern.repeat_one");
                            op.AddListRef("Attributes",tag);
                        }
                        op.AddListRef("Operands", LowerConcatList(rp.Items, ape, scope, op, sm));
                        return op;
                    }
                    if (ape.Pattern is StructuredAssignmentPatternSyntax stp)
                    {
                        ExpressionSyntax? defExpr = null;
                        var named = new List<(string Key, ExpressionSyntax Expr)>();
                        foreach (var item in stp.Items.Nodes)
                        {
                            if (item.Key is IdentifierNameSyntax kid)
                                named.Add((kid.Identifier.ValueText, item.Expr));
                            else
                                defExpr = item.Expr;
                        }
                        if (named.Count == 0 && defExpr is not null)
                            return LowerExpr(defExpr, scope, parent, sm);
                        var ordered = new List<ExpressionSyntax>();
                        UhdmNode? structTs = null;
                        if (ape.Type is not null)
                        {
                            var ti = ResolveDataType(ape.Type, scope, parent, sm);
                            if (ti.Typespec?.ObjectType == UhdmObjectType.StructTypespec)
                            {
                                structTs = ti.Typespec;
                                foreach (var mem in ti.Typespec.GetFieldList("Members"))
                                {
                                    ExpressionSyntax? chosen = defExpr;
                                    foreach (var (k, e) in named)
                                    {
                                        if (k == mem.Name) { chosen = e; break; }
                                    }
                                    if (chosen is not null) ordered.Add(chosen);
                                }
                            }
                        }
                        if (ordered.Count == 0)
                            foreach (var (_, e) in named) ordered.Add(e);
                        if (ordered.Count == 1)
                        {
                            if (structTs is not null && !structTs.GetFieldBool("VpiPacked") &&
                                structTs.GetFieldList("Members") is { Count: 1 } stMems &&
                                stMems[0].GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec") is { ObjectType: UhdmObjectType.ArrayTypespec or UhdmObjectType.StructTypespec })
                            {
                                var wrap = db.Create(UhdmObjectType.Operation);
                                wrap.Parent = parent;
                                SetLoc(wrap, ape, sm);
                                wrap.SetInt("VpiOpType", UhdmVpi.VpiAssignmentPatternOp);
                                wrap.AddListRef("Operands", LowerExpr(ordered[0], scope, wrap, sm));
                                return wrap;
                            }
                            return LowerExpr(ordered[0], scope, parent, sm);
                        }
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, ape, sm);
                        op.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
                        foreach (var e in ordered) op.AddListRef("Operands", LowerExpr(e, scope, op, sm));
                        return op;
                    }
                    return MakeUIntConst(0);
                }
                case StreamingConcatenationExpressionSyntax stc:
                {
                    bool isReverse = stc.OperatorToken.RawText == "<<";
                    UhdmNode RejectStream(string reason)
                    {
                        var node = db.Create(UhdmObjectType.Operation);
                        node.Parent = parent;
                        SetLoc(node, stc, sm);
                        AddError($"VFE_STREAM_SLICE {node.File}:{node.LineNo} {reason}");
                        return node;
                    }
                    var items = new List<StreamExpressionSyntax>();
                    foreach (var se in stc.Expressions.Nodes)
                    {
                        if (se.Expression is not null) items.Add(se);
                    }
                    if (items.Count == 0) return MakeUIntConst(0, 0, false);
                    long sliceW = 1;
                    if (stc.SliceSize is not null)
                    {
                        if (EvalConst(stc.SliceSize, scope) is long sv)
                        {
                            if (sv <= 0) return RejectStream("slice size must be positive");
                            sliceW = sv;
                        }
                        else if (EvalBitsOfExpr(stc.SliceSize, scope) is long bw && bw > 0) sliceW = bw;
                    }
                    if (sliceW > int.MaxValue) return RejectStream("slice size out of range");
                    bool anyUnpackedOrWith = false;
                    long totalW = 0;
                    foreach (var se in items)
                    {
                        if (se.WithRange is not null || IsStreamableUnpackedExpr(se.Expression, scope, sm))
                            anyUnpackedOrWith = true;
                        else if (PackedBits(se.Expression, scope, sm) is long iw && iw > 0 && iw <= long.MaxValue - totalW)
                            totalW += iw;
                        else if (allInstancesKnown && HasPackedBits(se.Expression, scope, sm)) { }
                        else if (allInstancesKnown)
                            return RejectStream("unknown packed source width");
                        else   // It may name a variable of an instance that is elaborated later.
                        {
                            var early = db.Create(UhdmObjectType.Operation);
                            early.Parent = parent;
                            AddLateSelect(early, stc, scope, parent, sm);
                            return early;
                        }
                    }
                    var sop = db.Create(UhdmObjectType.Operation);
                    sop.Parent = parent;
                    SetLoc(sop, stc, sm);
                    sop.SetInt("VpiOpType", isReverse ? UhdmVpi.VpiStreamRLOp : UhdmVpi.VpiStreamLROp);
                    sop.SetInt("VpiSize", (int)sliceW);
                    if (anyUnpackedOrWith)
                    {
                        var sattr = db.Create(UhdmObjectType.Attribute);
                        sattr.Parent = sop;
                        sattr.SetString("VpiName", "vfe.stream_unpacked.1");
                        sattr.SetString("VpiValue", "1");
                        sop.AddListRef("Attributes", sattr);
                        foreach (var se in items) sop.AddListRef("Operands", LowerStreamItem(se, scope, sop, sm));
                    }
                    else
                    {
                        foreach (var se in items) sop.AddListRef("Operands", LowerExpr(se.Expression, scope, sop, sm));
                    }
                    return sop;
                }
                case PostfixUnaryExpressionSyntax { Kind: SyntaxKind.PostincrementExpression or SyntaxKind.PostdecrementExpression }:
                case PrefixUnaryExpressionSyntax { Kind: SyntaxKind.UnaryPreincrementExpression or SyntaxKind.UnaryPredecrementExpression }:
                    return LowerUpdate(expr, scope, parent, sm, statement:false);
                case BinaryExpressionSyntax assign when assign.Kind == SyntaxKind.AssignmentExpression || CompoundAssignOp(assign.Kind) != 0:
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, assign, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiAssignmentOp);
                    var lhs = assign.Left is StreamingConcatenationExpressionSyntax lhsSt
                        ? LowerStreamLhs(lhsSt, scope, op, sm)
                        : LowerExpr(assign.Left, scope, op, sm);
                    CheckModportWrite(lhs);
                    var rhs = LowerExpr(assign.Right, scope, op, sm);
                    long compOp = CompoundAssignOp(assign.Kind);
                    if (compOp == 0) CheckStreamWidths(assign.Left, assign.Right, scope, sm);
                    if (compOp != 0)
                    {
                        var comp = db.Create(UhdmObjectType.Operation);
                        comp.Parent = op;
                        SetLoc(comp, assign, sm);
                        comp.SetInt("VpiOpType", compOp);
                        comp.AddListRef("Operands", lhs);
                        rhs.Parent = comp;
                        comp.AddListRef("Operands", rhs);
                        rhs = comp;
                    }
                    op.AddListRef("Operands", lhs);
                    op.AddListRef("Operands", rhs);
                    return op;
                }
                case PrefixUnaryExpressionSyntax u when UnaryVpiOp(u.Kind) is long uop and not 0:
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, u, sm);
                    op.SetInt("VpiOpType", uop);
                    op.AddListRef("Operands", LowerExpr(u.Operand, scope, op, sm));
                    return op;
                }
                case BinaryExpressionSyntax b when BinaryVpiOp(b.Kind) is long bop and not 0:
                {
                    if (b.Kind == SyntaxKind.PowerExpression)
                    {
                        if (b.Left is LiteralExpressionSyntax { Kind: SyntaxKind.IntegerLiteralExpression } &&
                            b.Right is LiteralExpressionSyntax { Kind: SyntaxKind.IntegerLiteralExpression } &&
                            EvalConst(b.Left, scope) is long lv && EvalConst(b.Right, scope) is long rv &&
                            lv is >= 0 and <= int.MaxValue && rv is >= 0 and <= 30 &&
                            (lv <= 1 || rv * Math.Log2(lv) < 31.0) &&
                            EvalPower(lv, rv) is long pcv && pcv is >= 0 and <= int.MaxValue)
                        {
                            var c = MakeUIntConst(pcv, 32, false);
                            c.Parent = parent;
                            SetLoc(c, b, sm);
                            return c;
                        }
                        if (b.Left is LiteralExpressionSyntax { Kind: SyntaxKind.IntegerLiteralExpression } &&
                            EvalConst(b.Left, scope) == 2 &&
                            b.Right is not PrefixUnaryExpressionSyntax { Kind: SyntaxKind.UnaryMinusExpression } &&
                            TryInferExprType(b.Right, scope, parent, sm)?.IsSigned != true &&
                            EvalConst(b.Right, scope) is null)
                        {
                            var sh = db.Create(UhdmObjectType.Operation);
                            sh.Parent = parent;
                            SetLoc(sh, b, sm);
                            sh.SetInt("VpiOpType", UhdmVpi.VpiLShiftOp);
                            var one = MakeUIntConst(1, 32, false);
                            one.Parent = sh;
                            sh.AddListRef("Operands", one);
                            sh.AddListRef("Operands", LowerExpr(b.Right, scope, sh, sm));
                            return sh;
                        }
                    }
                    if (b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression
                        or SyntaxKind.CaseEqualityExpression or SyntaxKind.CaseInequalityExpression)
                    {
                        if (TryCompareTypeRefs(b.Left, b.Right, scope, out bool typeEq))
                        {
                            bool positive = b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.CaseEqualityExpression;
                            var folded = MakeUIntConst(positive == typeEq ? 1 : 0, 1, false);
                            folded.Parent = parent;
                            SetLoc(folded, b, sm);
                            return folded;
                        }
                        if (EqualIntArrays(b,scope) is bool same)
                        {
                            bool positive=b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.CaseEqualityExpression;
                            var folded=MakeUIntConst(positive==same ? 1 : 0,1,false);
                            folded.Parent=parent;
                            SetLoc(folded,b,sm);
                            return folded;
                        }
                        if (EvalConstString(b.Left, scope) is string ls && EvalConstString(b.Right, scope) is string rs)
                        {
                            bool isEq = b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.CaseEqualityExpression;
                            var c = MakeUIntConst(EqualConstantText(b,scope,ls,rs) == isEq ? 1 : 0, 1, false);
                            c.Parent = parent;
                            SetLoc(c, b, sm);
                            return c;
                        }
                        if (TryLowerComparisonWithPattern(b, bop, scope, parent, sm) is { } patCmp)
                            return patCmp;
                    }
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, b, sm);
                    op.SetInt("VpiOpType", bop);
                    op.AddListRef("Operands", LowerExpr(b.Left, scope, op, sm));
                    op.AddListRef("Operands", LowerExpr(b.Right, scope, op, sm));
                    return op;
                }
                default:
                    return UnsupportedExpr(expr, sm);
            }
        }

        private UhdmNode? LowerPackedStructPatternNode(UhdmNode structTs, AssignmentPatternExpressionSyntax ape,
            ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var members = structTs.GetFieldList("Members");
            if (members.Count == 0) return null;
            if (ape.Pattern is SimpleAssignmentPatternSyntax sp)
            {
                if (sp.Items.Count != members.Count) return null;
                var catPos = db.Create(UhdmObjectType.Operation);
                catPos.Parent = parent;
                SetLoc(catPos, ape, sm);
                catPos.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
                int idx = 0;
                foreach (var chosen in sp.Items.Nodes)
                {
                    var mts = UnwrapRefTypespec(members[idx++].GetFieldRef("Typespec"));
                    long mw = mts?.GetFieldInt("VpiSize") ?? 0;
                    if (mw > 0 && EvalConstBits(chosen, scope, null, 0) is ConstBits cb)
                    {
                        var sized = MakeBitsConst(cb.Resize((uint)mw, false));
                        sized.Parent = catPos;
                        SetLoc(sized, chosen, sm);
                        catPos.AddListRef("Operands", sized);
                    }
                    else
                    {
                        catPos.AddListRef("Operands", LowerExpr(chosen, scope, catPos, sm));
                    }
                }
                return catPos;
            }
            if (ape.Pattern is not StructuredAssignmentPatternSyntax stp) return null;
            ExpressionSyntax? defExpr = null;
            var named = new List<(string Key, ExpressionSyntax Expr)>();
            foreach (var item in stp.Items.Nodes)
            {
                if (item.Key is IdentifierNameSyntax kid)
                    named.Add((kid.Identifier.ValueText, item.Expr));
                else if (item.Key.Kind == SyntaxKind.DefaultPatternKeyExpression)
                    defExpr = item.Expr;
            }
            var cat = db.Create(UhdmObjectType.Operation);
            cat.Parent = parent;
            SetLoc(cat, ape, sm);
            cat.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
            foreach (var mem in members)
            {
                ExpressionSyntax? chosen = defExpr;
                foreach (var (k, e) in named)
                    if (k == mem.Name) { chosen = e; break; }
                if (chosen is null) return null;
                var mts = UnwrapRefTypespec(mem.GetFieldRef("Typespec"));
                long mw = mts?.GetFieldInt("VpiSize") ?? 0;
                if (mw > 0 && EvalConstBits(chosen, scope, null, 0) is ConstBits cb)
                {
                    var sized = MakeBitsConst(cb.Resize((uint)mw, false));
                    sized.Parent = cat;
                    SetLoc(sized, chosen, sm);
                    cat.AddListRef("Operands", sized);
                }
                else
                {
                    cat.AddListRef("Operands", LowerExpr(chosen, scope, cat, sm));
                }
            }
            return cat;
        }

        private UhdmNode? TryLowerComparisonWithPattern(BinaryExpressionSyntax b, long bop,
            ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            static ExpressionSyntax Unwrap(ExpressionSyntax e)
            {
                while (e is ParenthesizedExpressionSyntax pe) e = pe.Expression;
                return e;
            }
            UhdmNode LowerStructPatItem(UhdmNode? elemStruct, ExpressionSyntax it, UhdmNode owner)
            {
                if (elemStruct is not null && it is AssignmentPatternExpressionSyntax innerApe &&
                    LowerPackedStructPatternNode(elemStruct, innerApe, scope, owner, sm) is { } packedItem)
                    return packedItem;
                return LowerExpr(it, scope, owner, sm);
            }
            var lhs = Unwrap(b.Left);
            var rhs = Unwrap(b.Right);
            bool lPat = lhs is AssignmentPatternExpressionSyntax;
            bool rPat = rhs is AssignmentPatternExpressionSyntax;
            if (!lPat && !rPat) return null;

            if (lPat && rPat)
            {
                var lApe = (AssignmentPatternExpressionSyntax)lhs;
                var rApe = (AssignmentPatternExpressionSyntax)rhs;
                if (lApe.Type is NamedTypeSyntax lnt && rApe.Type is NamedTypeSyntax rnt)
                {
                    var lTd = scope.LookupTypedef(ExtractNameText(lnt.Name));
                    var rTd = scope.LookupTypedef(ExtractNameText(rnt.Name));
                    if (lTd is { AliasKind: UhdmVpi.VpiStaticArray, AliasRange: (long lal, long lar), Width: > 0 } latd &&
                        rTd is { AliasKind: UhdmVpi.VpiStaticArray, AliasRange: (long ral, long rar), Width: > 0 } ratd &&
                        lApe.Pattern is SimpleAssignmentPatternSyntax lsp && rApe.Pattern is SimpleAssignmentPatternSyntax rsp)
                    {
                        long lcnt = Math.Abs(lal - lar) + 1;
                        long rcnt = Math.Abs(ral - rar) + 1;
                        if (lcnt != rcnt || lsp.Items.Count != lcnt || rsp.Items.Count != rcnt || latd.Width != ratd.Width)
                            return null;
                        UhdmNode BuildTypedVec(SimpleAssignmentPatternSyntax sp, long ew, bool sgn, UhdmNode owner, SyntaxNode loc)
                        {
                            var cat = db.Create(UhdmObjectType.Operation);
                            cat.Parent = owner;
                            SetLoc(cat, loc, sm);
                            cat.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
                            foreach (var it in sp.Items.Nodes)
                            {
                                if (EvalConstBits(it, scope, null, 0) is ConstBits cb)
                                {
                                    var c = MakeBitsConst(cb.Resize((uint)ew, sgn));
                                    c.Parent = cat;
                                    SetLoc(c, it, sm);
                                    cat.AddListRef("Operands", c);
                                }
                                else
                                {
                                    cat.AddListRef("Operands", LowerExpr(it, scope, cat, sm));
                                }
                            }
                            return cat;
                        }
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, b, sm);
                        op.SetInt("VpiOpType", bop);
                        op.AddListRef("Operands", BuildTypedVec(lsp, latd.Width, latd.IsSigned, op, lApe));
                        op.AddListRef("Operands", BuildTypedVec(rsp, ratd.Width, ratd.IsSigned, op, rApe));
                        return op;
                    }
                    var lSt = UnwrapToStructTypespec(lTd?.Typespec);
                    var rSt = UnwrapToStructTypespec(rTd?.Typespec);
                    if (lSt is not null && lSt.GetFieldBool("VpiPacked") && rSt is not null && rSt.GetFieldBool("VpiPacked"))
                    {
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, b, sm);
                        op.SetInt("VpiOpType", bop);
                        if (LowerPackedStructPatternNode(lSt, lApe, scope, op, sm) is { } lp &&
                            LowerPackedStructPatternNode(rSt, rApe, scope, op, sm) is { } rp)
                        {
                            op.AddListRef("Operands", lp);
                            op.AddListRef("Operands", rp);
                            return op;
                        }
                    }
                }
                return null;
            }

            var ape = (AssignmentPatternExpressionSyntax)(lPat ? lhs : rhs);
            var other = lPat ? rhs : lhs;
            bool isArrOther = IsStreamableUnpackedExpr(other, scope, sm);
            if (isArrOther && ape.Pattern is SimpleAssignmentPatternSyntax or ReplicatedAssignmentPatternSyntax)
            {
                var otherTi = TryInferExprType(other, scope, parent, sm);
                var elemTs = otherTi?.ElemStructTs;
                if (elemTs is null && UnwrapRefTypespec(otherTi?.Typespec) is { ObjectType: UhdmObjectType.ArrayTypespec } ats)
                    elemTs = ats.GetFieldRef("Elem_typespec");
                var elemStruct = UnwrapToStructTypespec(elemTs ?? otherTi?.Typespec);
                if (elemStruct is not null && !elemStruct.GetFieldBool("VpiPacked")) elemStruct = null;
                var op = db.Create(UhdmObjectType.Operation);
                op.Parent = parent;
                SetLoc(op, b, sm);
                op.SetInt("VpiOpType", bop);
                var pat = db.Create(UhdmObjectType.Operation);
                pat.Parent = op;
                SetLoc(pat, ape, sm);
                pat.SetInt("VpiOpType", UhdmVpi.VpiAssignmentPatternOp);
                if (ape.Pattern is SimpleAssignmentPatternSyntax spArr)
                {
                    foreach (var it in spArr.Items.Nodes)
                        pat.AddListRef("Operands", LowerStructPatItem(elemStruct, it, pat));
                }
                else if (ape.Pattern is ReplicatedAssignmentPatternSyntax repArr)
                {
                    var cntV = EvalConst(repArr.CountExpr, scope);
                    if (cntV is < 0) return null;
                    if (cntV is > 0)
                    {
                        var mc = db.Create(UhdmObjectType.Operation);
                        mc.Parent = pat;
                        SetLoc(mc, ape, sm);
                        mc.SetInt("VpiOpType", UhdmVpi.VpiMultiConcatOp);
                        var cnt = cntV is long rc ? MakeUIntConst(rc) : LowerExpr(repArr.CountExpr, scope, mc, sm);
                        cnt.Parent = mc;
                        mc.AddListRef("Operands", cnt);
                        if (repArr.Items.Count == 1)
                        {
                            mc.AddListRef("Operands", LowerStructPatItem(elemStruct, repArr.Items.Nodes.First(), mc));
                        }
                        else
                        {
                            var inner = db.Create(UhdmObjectType.Operation);
                            inner.Parent = mc;
                            SetLoc(inner, ape, sm);
                            inner.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
                            foreach (var it in repArr.Items.Nodes)
                                inner.AddListRef("Operands", LowerStructPatItem(elemStruct, it, inner));
                            mc.AddListRef("Operands", inner);
                        }
                        pat.AddListRef("Operands", mc);
                    }
                }
                var otherNode = LowerExpr(other, scope, op, sm);
                if (lPat) { op.AddListRef("Operands", pat); op.AddListRef("Operands", otherNode); }
                else { op.AddListRef("Operands", otherNode); op.AddListRef("Operands", pat); }
                return op;
            }
            if (!isArrOther && ape.Pattern is StructuredAssignmentPatternSyntax or SimpleAssignmentPatternSyntax)
            {
                var otherTi = TryInferExprType(other, scope, parent, sm);
                var structTs = UnwrapToStructTypespec(otherTi?.Typespec);
                if (ape.Type is NamedTypeSyntax tnt &&
                    scope.LookupTypedef(ExtractNameText(tnt.Name)) is { Typespec: not null } ttd)
                    structTs = UnwrapToStructTypespec(ttd.Typespec) ?? structTs;
                if (structTs is not null && structTs.GetFieldBool("VpiPacked"))
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, b, sm);
                    op.SetInt("VpiOpType", bop);
                    if (LowerPackedStructPatternNode(structTs, ape, scope, op, sm) is { } packedPat)
                    {
                        var otherNode = LowerExpr(other, scope, op, sm);
                        if (lPat) { op.AddListRef("Operands", packedPat); op.AddListRef("Operands", otherNode); }
                        else { op.AddListRef("Operands", otherNode); op.AddListRef("Operands", packedPat); }
                        return op;
                    }
                }
            }
            return null;
        }

        private static bool IsPureSelector(ElementSelectSyntax? sel) => sel?.Selector switch
        {
            BitSelectSyntax bs => IsPureReadExpr(bs.Expr),
            RangeSelectSyntax rs => IsPureReadExpr(rs.Left) && IsPureReadExpr(rs.Right),
            _ => false
        };

        private static bool PureSelectors(SyntaxList<ElementSelectSyntax> sels)
        {
            for (int i = 0; i < sels.Count; i++)
                if (!IsPureSelector(sels[i])) return false;
            return true;
        }

        private static bool IsPureReadExpr(ExpressionSyntax? expr) => expr switch
        {
            null => true,
            IdentifierNameSyntax or ScopedNameSyntax => true,
            LiteralExpressionSyntax or IntegerVectorExpressionSyntax => true,
            ParenthesizedExpressionSyntax p => IsPureReadExpr(p.Expression),
            CastExpressionSyntax c => IsPureReadExpr(c.Right?.Expression),
            SignedCastExpressionSyntax s => IsPureReadExpr(s.Inner?.Expression),
            PrefixUnaryExpressionSyntax u => u.Kind is not (SyntaxKind.UnaryPreincrementExpression or SyntaxKind.UnaryPredecrementExpression)
                && IsPureReadExpr(u.Operand),
            BinaryExpressionSyntax b => b.Kind != SyntaxKind.AssignmentExpression &&
                b.Kind != SyntaxKind.NonblockingAssignmentExpression &&
                CompoundAssignOp(b.Kind) == 0 &&
                IsPureReadExpr(b.Left) && IsPureReadExpr(b.Right),
            MemberAccessExpressionSyntax m => IsPureReadExpr(m.Left),
            ConcatenationExpressionSyntax c => c.Expressions.Nodes.All(IsPureReadExpr),
            MultipleConcatenationExpressionSyntax mc => IsPureReadExpr(mc.Expression) && mc.Concatenation.Expressions.Nodes.All(IsPureReadExpr),
            ElementSelectExpressionSyntax e => IsPureReadExpr(e.Left) && IsPureSelector(e.Select),
            IdentifierSelectNameSyntax idSel => PureSelectors(idSel.Selectors),
            ConditionalExpressionSyntax c => c.Predicate.Conditions.Nodes.All(p => p.MatchesClause is null && IsPureReadExpr(p.Expr)) &&
                IsPureReadExpr(c.Left) && IsPureReadExpr(c.Right),
            _ => false
        };

        private UhdmNode? TryLowerParenlessMethodCall(ExpressionSyntax left, string memberName,
            ExpressionSyntax wholeExpr, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            UhdmNode MakeNoArgMethodCall()
            {
                var mc = db.Create(UhdmObjectType.MethodFuncCall);
                mc.Parent = parent;
                SetLoc(mc, wholeExpr, sm);
                mc.SetString("VpiName", memberName);
                mc.SetRef("Prefix", LowerExpr(left, scope, mc, sm));
                return mc;
            }
            if (memberName is "len" or "toupper" or "tolower" or "atoi" or "atohex" or "atooct" or "atobin" or "atoreal")
            {
                if ((left is IdentifierNameSyntax strId && scope.LookupDecl(strId.Identifier.ValueText)?.ObjectType == UhdmObjectType.StringVar) ||
                    TryInferExprType(left, scope, null, sm) is { VarKind: UhdmObjectType.StringVar })
                    return MakeNoArgMethodCall();
            }
            var leftRawTs = left is IdentifierNameSyntax lId
                ? UnwrapRefTypespec(scope.LookupDecl(lId.Identifier.ValueText)?.GetFieldRef("Typespec"))
                : UnwrapRefTypespec(TryInferExprType(left, scope, null, sm)?.Typespec);
            // A formal argument has no variable that a dotted path could name.
            if (memberName is "name" or "num" or "first" or "last" or "next" or "prev" &&
                leftRawTs is { ObjectType: UhdmObjectType.EnumTypespec } && left is IdentifierNameSyntax formal &&
                scope.LookupDecl(formal.Identifier.ValueText) is { ObjectType: UhdmObjectType.IoDecl })
                return MakeNoArgMethodCall();
            if (leftRawTs is { ObjectType: UhdmObjectType.InterfaceTypespec } vifTs)
            {
                string ifcDefName = vifTs.GetFieldString("VpiDefName");
                if (ifcDefName.Length == 0) ifcDefName = vifTs.Name;
                int dotIdx = ifcDefName.IndexOf('.');
                if (dotIdx >= 0) ifcDefName = ifcDefName[..dotIdx];
                bool hasIfcDef = interfaces.TryGetValue(ifcDefName, out var ifcDef) ||
                    (ifaceSpecOverrides.TryGetValue(ifcDefName, out var specOv) && interfaces.TryGetValue(specOv.BaseName, out ifcDef));
                if (hasIfcDef)
                {
                    var flatMembers = new List<MemberSyntax>();
                    FlattenGenRegions(ifcDef.Syntax.Members.Items, flatMembers);
                    bool shadowedByField = flatMembers.Any(m => m switch
                    {
                        DataDeclarationSyntax dd => dd.Declarators.Nodes.Any(d => d.Name.ValueText == memberName),
                        NetDeclarationSyntax nd => nd.Declarators.Nodes.Any(d => d.Name.ValueText == memberName),
                        PortDeclarationSyntax pd => pd.Declarators.Nodes.Any(d => d.Name.ValueText == memberName),
                        _ => false,
                    });
                    if (!shadowedByField &&
                        flatMembers.OfType<FunctionDeclarationSyntax>().Any(fd =>
                            fd.Kind == SyntaxKind.FunctionDeclaration &&
                            ExtractNameText(fd.Prototype.Name) == memberName))
                        return MakeNoArgMethodCall();
                }
            }
            UhdmNode? clsDefn = null;
            if (left.Kind == SyntaxKind.ThisHandle || left is IdentifierNameSyntax { Identifier.ValueText: "this" })
            {
                for (var sc = scope; sc is not null; sc = sc.Parent)
                    if (sc.ScopeNode?.ObjectType == UhdmObjectType.ClassDefn) { clsDefn = sc.ScopeNode; break; }
            }
            else if (left.Kind == SyntaxKind.SuperHandle || left is IdentifierNameSyntax { Identifier.ValueText: "super" })
            {
                for (var sc = scope; sc is not null; sc = sc.Parent)
                    if (sc.ScopeNode?.ObjectType == UhdmObjectType.ClassDefn)
                    {
                        clsDefn = sc.ScopeNode.GetFieldRef("Extends")?.GetFieldRef("Class_typespec")?
                            .GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn");
                        break;
                    }
            }
            else if (leftRawTs?.GetFieldRef("Class_defn") is { } cd)
            {
                clsDefn = cd;
            }
            if (clsDefn is not null)
            {
                for (var cur = clsDefn; cur is not null; cur = cur.GetFieldRef("Extends")?.GetFieldRef("Class_typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn"))
                {
                    if (cur.GetFieldList("Variables").Any(v => v.Name == memberName))
                        return null;
                    if (cur.GetFieldList("Task_funcs").Any(tf => tf.ObjectType == UhdmObjectType.Function && tf.Name == memberName))
                        return MakeNoArgMethodCall();
                }
                if (memberName == "randomize")
                    return MakeNoArgMethodCall();
            }
            return null;
        }

        private bool IsStreamableUnpackedExpr(ExpressionSyntax? e, ScopeContext scope, SourceManager? sm = null)
        {
            while (e is ParenthesizedExpressionSyntax pe) e = pe.Expression;
            if (e is null || e is LiteralExpressionSyntax { Kind: SyntaxKind.StringLiteralExpression })
                return false;
            if (e is not (ConcatenationExpressionSyntax or StreamingConcatenationExpressionSyntax) &&
                TryInferExprType(e, scope, null, sm ?? new SourceManager()) is { AliasKind: null, Typespec.ObjectType: UhdmObjectType.StringTypespec }) return true;
            if (e is IdentifierNameSyntax id)
            {
                var d = scope.LookupDecl(id.Identifier.ValueText);
                if (d?.ObjectType == UhdmObjectType.ArrayVar) return true;
                if (d?.ObjectType == UhdmObjectType.IoDecl && UnwrapRefTypespec(d.GetFieldRef("Typespec"))?.ObjectType == UhdmObjectType.ArrayTypespec) return true;
                if (d?.ObjectType == UhdmObjectType.StructVar &&
                    UnwrapRefTypespec(d.GetFieldRef("Typespec")) is { ObjectType: UhdmObjectType.StructTypespec } sts &&
                    !sts.GetFieldBool("VpiPacked"))
                    return true;
                return false;
            }
            if (e is IdentifierSelectNameSyntax isn)
            {
                if (scope.LookupDecl(isn.Identifier.ValueText)?.ObjectType != UhdmObjectType.ArrayVar)
                    return false;
                if (isn.Selectors.Items.Any(s => s.Selector is RangeSelectSyntax))
                    return true;
                return scope.LookupArrayDims(isn.Identifier.ValueText) is not { } ad || isn.Selectors.Count < ad.Dims.Length;
            }
            if (e is ElementSelectExpressionSyntax es)
                return IsStreamableUnpackedExpr(es.Left, scope, sm);
            if (e is ScopedNameSyntax { Separator.Kind: TokenKind.Dot } sc)
            {
                var parts = new List<string>();
                if (CollectDottedPartsEval(sc, scope, parts) && parts.Count >= 2 &&
                    InterfaceReceiver(scope, parts, parts.Count - 1) is { } rcv)
                    return rcv.DeclTypes.TryGetValue(parts[^1], out var it) && (it.AliasKind != null || rcv.ArrayDims.ContainsKey(parts[^1]));
                var lt = TryInferExprType(sc.Left, scope, null, sm ?? new SourceManager());
                if (lt?.Typespec?.GetFieldRef("Class_defn") is { } cls && sc.Right is IdentifierNameSyntax rn)
                {
                    var fv = cls.GetFieldList("Variables").FirstOrDefault(v => v.Name == rn.Identifier.ValueText);
                    if (fv?.ObjectType == UhdmObjectType.ArrayVar) return true;
                    if (fv?.ObjectType == UhdmObjectType.StructVar &&
                        UnwrapRefTypespec(fv.GetFieldRef("Typespec")) is { ObjectType: UhdmObjectType.StructTypespec } fsts &&
                        !fsts.GetFieldBool("VpiPacked"))
                        return true;
                }
                if (ResolveExprStructTypespec(sc.Left, scope) is { } sts && sc.Right is IdentifierNameSyntax srn)
                {
                    var mts = UnwrapRefTypespec(sts.GetFieldList("Members").FirstOrDefault(m => m.Name == srn.Identifier.ValueText)?.GetFieldRef("Typespec"));
                    if (mts?.ObjectType == UhdmObjectType.ArrayTypespec) return true;
                    if (mts?.ObjectType == UhdmObjectType.StructTypespec && !mts.GetFieldBool("VpiPacked")) return true;
                }
                if (TryInferExprType(sc, scope, null, sm ?? new SourceManager())?.Typespec is { } wt &&
                    UnwrapRefTypespec(wt) is { ObjectType: UhdmObjectType.StructTypespec } wsts &&
                    !wsts.GetFieldBool("VpiPacked"))
                    return true;
                return false;
            }
            if (e is MemberAccessExpressionSyntax ma)
            {
                var parts = new List<string>();
                if (CollectDottedPartsEval(ma, scope, parts) && parts.Count >= 2 &&
                    InterfaceReceiver(scope, parts, parts.Count - 1) is { } rcv)
                    return rcv.DeclTypes.TryGetValue(parts[^1], out var it) && (it.AliasKind != null || rcv.ArrayDims.ContainsKey(parts[^1]));
                var lt = TryInferExprType(ma.Left, scope, null, sm ?? new SourceManager());
                if (lt?.Typespec?.GetFieldRef("Class_defn") is { } cls)
                {
                    var fv = cls.GetFieldList("Variables").FirstOrDefault(v => v.Name == ma.Name.ValueText);
                    if (fv?.ObjectType == UhdmObjectType.ArrayVar) return true;
                    if (fv?.ObjectType == UhdmObjectType.StructVar &&
                        UnwrapRefTypespec(fv.GetFieldRef("Typespec")) is { ObjectType: UhdmObjectType.StructTypespec } fsts &&
                        !fsts.GetFieldBool("VpiPacked"))
                        return true;
                }
                if (ResolveExprStructTypespec(ma.Left, scope) is { } sts)
                {
                    var mts = UnwrapRefTypespec(sts.GetFieldList("Members").FirstOrDefault(m => m.Name == ma.Name.ValueText)?.GetFieldRef("Typespec"));
                    if (mts?.ObjectType == UhdmObjectType.ArrayTypespec) return true;
                    if (mts?.ObjectType == UhdmObjectType.StructTypespec && !mts.GetFieldBool("VpiPacked")) return true;
                }
                if (TryInferExprType(ma, scope, null, sm ?? new SourceManager())?.Typespec is { } mwt &&
                    UnwrapRefTypespec(mwt) is { ObjectType: UhdmObjectType.StructTypespec } msts &&
                    !msts.GetFieldBool("VpiPacked"))
                    return true;
                return false;
            }
            if (e is CastExpressionSyntax ce)
            {
                var src = sm ?? new SourceManager();
                if (TryResolveTypeExpr(ce.Left, scope, null, src) is { AliasKind: not null }) return true;
                return IsStreamableUnpackedExpr(ce.Right.Expression, scope, sm);
            }
            if (e is StreamingConcatenationExpressionSyntax) return true;
            if (e is ConcatenationExpressionSyntax cat)
            {
                bool anyUnpacked = false;
                foreach (var n in cat.Expressions.Nodes)
                {
                    if (IsStreamableUnpackedExpr(n, scope, sm)) anyUnpacked = true;
                    else if (EvalBitsOfExpr(n, scope) is not > 0) return false;
                }
                return anyUnpacked;
            }
            return false;
        }

        private UhdmNode LowerStreamItem(StreamExpressionSyntax se, ScopeContext scope, UhdmNode op, SourceManager sm)
        {
            if (se.WithRange is null)
                return LowerExpr(se.Expression, scope, op, sm);
            var call = db.Create(UhdmObjectType.SysFuncCall);
            call.Parent = op;
            SetLoc(call, se, sm);
            call.SetString("VpiName", "vfe.stream.with_range");
            call.AddListRef("Tf_call_args", LowerExpr(se.Expression, scope, call, sm));
            switch (se.WithRange.Range.Selector)
            {
                case BitSelectSyntax bs:
                    call.AddListRef("Tf_call_args", LowerExpr(bs.Expr, scope, call, sm));
                    break;
                case RangeSelectSyntax rs:
                    long kind = rs.Kind == SyntaxKind.SimpleRangeSelect ? 0 : rs.Kind == SyntaxKind.AscendingRangeSelect ? 1 : 2;
                    var kc = MakeUIntConst(kind);
                    kc.Parent = call;
                    call.AddListRef("Tf_call_args", kc);
                    call.AddListRef("Tf_call_args", LowerExpr(rs.Left, scope, call, sm));
                    call.AddListRef("Tf_call_args", LowerExpr(rs.Right, scope, call, sm));
                    break;
            }
            return call;
        }

        private long? PackedBits(ExpressionSyntax item, ScopeContext scope, SourceManager sm) => EvalBitsOfExpr(item, scope) ??
            (TryInferExprType(item, scope, null, sm) is { AliasKind: null, Typespec: { } type } inferred &&
                (IsIntegralTypespec(type) || UnwrapToStructTypespec(type)?.GetFieldBool("VpiPacked") == true) ? inferred.Width : null);

        private UhdmNode LowerStreamLhs(StreamingConcatenationExpressionSyntax stc, ScopeContext scope,
            UhdmNode parent, SourceManager sm)
        {
            bool isReverse = stc.OperatorToken.RawText == "<<";
            UhdmNode RejectStream(string reason)
            {
                var node = db.Create(UhdmObjectType.Operation);
                node.Parent = parent;
                SetLoc(node, stc, sm);
                AddError($"VFE_STREAM_SLICE {node.File}:{node.LineNo} {reason}");
                return node;
            }
            var items = new List<StreamExpressionSyntax>();
            foreach (var se in stc.Expressions.Nodes)
            {
                if (se.Expression is not null) items.Add(se);
            }
            if (items.Count == 0) return RejectStream("empty streaming target");
            long sliceW = 1;
            if (stc.SliceSize is not null)
            {
                if (EvalConst(stc.SliceSize, scope) is long sv)
                {
                    if (sv <= 0) return RejectStream("slice size must be positive");
                    sliceW = sv;
                }
                else if (EvalBitsOfExpr(stc.SliceSize, scope) is long bw && bw > 0) sliceW = bw;
            }
            if (sliceW > int.MaxValue) return RejectStream("slice size out of range");
            bool anyUnpackedOrWith = false;
            foreach (var se in items)
            {
                if (se.WithRange is not null || IsStreamableUnpackedExpr(se.Expression, scope, sm))
                    anyUnpackedOrWith = true;
                else if (HasPackedBits(se.Expression, scope, sm))
                    continue;
                else if (allInstancesKnown)
                    return RejectStream("unknown packed source width");
                else lateTargets.Add((se.Expression, scope, sm, () => RejectStream("unknown packed source width")));
            }
            var op = db.Create(UhdmObjectType.Operation);
            op.Parent = parent;
            SetLoc(op, stc, sm);
            op.SetInt("VpiOpType", isReverse ? UhdmVpi.VpiStreamRLOp : UhdmVpi.VpiStreamLROp);
            op.SetInt("VpiSize", (int)sliceW);
            if (anyUnpackedOrWith)
            {
                var attr = db.Create(UhdmObjectType.Attribute);
                attr.Parent = op;
                attr.SetString("VpiName", "vfe.stream_unpacked.1");
                attr.SetString("VpiValue", "1");
                op.AddListRef("Attributes", attr);
            }
            foreach (var se in items) op.AddListRef("Operands", LowerStreamItem(se, scope, op, sm));
            return op;
        }

        private bool IsZeroWidthExpr(ExpressionSyntax? expr, ScopeContext scope)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            if (expr is null) return true;
            if (expr is MultipleConcatenationExpressionSyntax mce)
            {
                if (EvalConst(mce.Expression, scope) is <= 0) return true;
                return IsEmptyConcat(mce.Concatenation, scope);
            }
            if (expr is ConcatenationExpressionSyntax ce) return IsEmptyConcat(ce, scope);
            return false;
        }

        private bool IsEmptyConcat(ConcatenationExpressionSyntax? ce, ScopeContext scope)
        {
            if (ce is null) return true;
            foreach (var e in ce.Expressions.Nodes)
                if (!IsZeroWidthExpr(e, scope)) return false;
            return true;
        }

        private void CollectConcatOperands(SeparatedSyntaxList<ExpressionSyntax> exprs, ScopeContext scope,
            List<ExpressionSyntax> active, bool elements = false)
        {
            foreach (var e in exprs.Nodes)
            {
                if (IsZeroWidthExpr(e, scope)) continue;
                if (elements)
                    active.Add(e);
                else if (e is ConcatenationExpressionSyntax innerCe)
                    CollectConcatOperands(innerCe.Expressions, scope, active);
                else if (e is MultipleConcatenationExpressionSyntax { OpenBrace.IsEmpty: true } mc &&
                         EvalConst(mc.Expression, scope) is long rep && rep >= 0 && rep <= 4096)
                {
                    for (long r = 0; r < rep; r++)
                        CollectConcatOperands(mc.Concatenation.Expressions, scope, active);
                }
                else
                    active.Add(e);
            }
        }

        // Whether bits of the result depend on the width of the surrounding expression, as the carry of a sum does.
        private static bool TakesContextWidth(ExpressionSyntax expr) => StripParens(expr) switch
        {
            PrefixUnaryExpressionSyntax unary => unary.Kind is SyntaxKind.UnaryMinusExpression or SyntaxKind.UnaryPlusExpression or SyntaxKind.UnaryBitwiseNotExpression,
            BinaryExpressionSyntax binary => binary.Kind is SyntaxKind.AddExpression or SyntaxKind.SubtractExpression or SyntaxKind.MultiplyExpression or
                SyntaxKind.DivideExpression or SyntaxKind.ModExpression or SyntaxKind.PowerExpression or SyntaxKind.BinaryAndExpression or
                SyntaxKind.BinaryOrExpression or SyntaxKind.BinaryXorExpression or SyntaxKind.BinaryXnorExpression or
                SyntaxKind.LogicalShiftLeftExpression or SyntaxKind.ArithmeticShiftLeftExpression or
                SyntaxKind.LogicalShiftRightExpression or SyntaxKind.ArithmeticShiftRightExpression,
            ConditionalExpressionSyntax choice => TakesContextWidth(choice.Left) || TakesContextWidth(choice.Right),
            _ => false,
        };

        // An operand of unknown type counts as signed: dropping its concatenation could change the value.
        private bool MayBeSigned(ExpressionSyntax expr, ScopeContext scope, SourceManager sm)
        {
            var bare = StripParens(expr);
            if (LookupContainer(bare, scope)?.ObjectType is UhdmObjectType.ArrayVar or UhdmObjectType.ArrayNet ||
                bare is IdentifierNameSyntax id && scope.LookupArrayDims(id.Identifier.ValueText) is not null)
                return false;
            return TryInferExprType(expr, scope, null, sm) is not { } known ||
                known is { IsSigned: true, AliasKind: null, Typespec: { } type } && IsIntegralTypespec(type);
        }

        private UhdmNode LowerConcatList(SeparatedSyntaxList<ExpressionSyntax> exprs, SyntaxNode locSyn,
            ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var active = new List<ExpressionSyntax>();
            // Each item of a pattern is the value of one element, also when the item is a concatenation.
            CollectConcatOperands(exprs, scope, active, locSyn is AssignmentPatternExpressionSyntax);
            if (active.Count == 0)
            {
                var z = MakeUIntConst(0, 0, false);
                z.Parent = parent;
                SetLoc(z, locSyn, sm);
                return z;
            }
            // IEEE 1800-2023 11.8.1: a concatenation is unsigned even when its only operand is
            // signed, and that operand keeps its own width. So it can't always stand in for it.
            if (active.Count == 1 && (locSyn is not ConcatenationExpressionSyntax ||
                !TakesContextWidth(active[0]) && !MayBeSigned(active[0], scope, sm) ||
                parent.ObjectType == UhdmObjectType.Operation && parent.GetFieldInt("VpiOpType") == UhdmVpi.VpiMultiConcatOp))
                return LowerExpr(active[0], scope, parent, sm);
            var op = db.Create(UhdmObjectType.Operation);
            op.Parent = parent;
            SetLoc(op, locSyn, sm);
            op.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
            foreach (var e in active) op.AddListRef("Operands", LowerExpr(e, scope, op, sm));
            return op;
        }

        private static bool IsEventNode(UhdmNode? node)
        {
            if (node is null) return false;
            if (node.ObjectType == UhdmObjectType.NamedEvent) return true;
            var actual = node.GetFieldRef("Actual_group");
            if (actual?.ObjectType == UhdmObjectType.NamedEvent) return true;
            var ts = actual?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")
                ?? node.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
            if (node.ObjectType is UhdmObjectType.BitSelect or UhdmObjectType.VarSelect)
                while (ts?.ObjectType == UhdmObjectType.ArrayTypespec) ts = UnwrapRefTypespec(ts.GetFieldRef("Elem_typespec"));
            if (ts?.ObjectType == UhdmObjectType.EventTypespec) return true;
            if (node.GetFieldRef("Function")?.GetFieldRef("Return")?.GetFieldRef("Typespec")?
                .GetFieldRef("Actual_typespec")?.ObjectType == UhdmObjectType.EventTypespec)
                return true;
            if (node.GetFieldRef("Function")?.GetFieldRef("Return")?.ObjectType == UhdmObjectType.NamedEvent)
                return true;
            if (node.ObjectType == UhdmObjectType.HierPath &&
                node.GetFieldList("Path_elems").LastOrDefault() is { } last)
                return IsEventNode(last);
            return false;
        }

        /// <summary>Whether an expression is an event in an object, an interface or an array, whose node doesn't show its type.</summary>
        private bool NamesEvent(ExpressionSyntax expr, ScopeContext scope, SourceManager sm)
        {
            if (TryInferExprType(expr, scope, null, sm)?.VarKind == UhdmObjectType.NamedEvent) return true;
            while (true)
            {
                if (expr is ParenthesizedExpressionSyntax inner) expr = inner.Expression;
                else if (expr is ElementSelectExpressionSyntax element) expr = element.Left;
                else if (expr is ScopedNameSyntax { Right: IdentifierSelectNameSyntax field } path)
                    expr = new ScopedNameSyntax(path.Left, path.Separator, new IdentifierNameSyntax(field.Identifier));
                else break;
            }
            if (MemberTypeInfo(expr, scope, arrays: true)?.VarKind == UhdmObjectType.NamedEvent) return true;
            // The interface may not have been elaborated yet, so its declarations are asked.
            return ClockingPath(expr) is var (owner, name) && VirtualInterface(owner, scope) is { } view && interfaces.TryGetValue(view, out var declared) &&
                declared.Syntax.Members.Items.Any(m => m is DataDeclarationSyntax { Type.Kind: SyntaxKind.EventType } events &&
                    events.Declarators.Nodes.Any(d => d.Name.ValueText == name));
        }

        private UhdmNode? TryLowerTriggered(ExpressionSyntax receiverExpr, SyntaxNode fullSyn,
            ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var probe = db.Create(UhdmObjectType.Operation);
            var recv = LowerSequenceEvent(receiverExpr, scope, probe, sm) ?? LowerExpr(receiverExpr, scope, probe, sm);
            if (!sequenceEventUses.Contains(recv) && !IsEventNode(recv) && !NamesEvent(receiverExpr, scope, sm)) return null;
            var op = db.Create(UhdmObjectType.Operation);
            op.Parent = parent;
            SetLoc(op, fullSyn, sm);
            op.SetInt("VpiOpType", UhdmVpi.VpiTriggeredOp);
            recv.Parent = op;
            op.AddListRef("Operands", recv);
            return op;
        }

        private UhdmNode LowerFlattenedArrayIndex(ArrayDimInfo adi, IReadOnlyList<ElementSelectSyntax> sels,
            ScopeContext scope, UhdmNode parent, SourceManager sm, bool keepAxes = false)
        {
            bool allConst = !keepAxes;
            bool oobConst = false;
            long flatConst = 0;
            for (int i = 0; allConst && i < adi.Dims.Length; i++)
            {
                var bs = (BitSelectSyntax)sels[i].Selector!;
                if (EvalConstIndex(bs.Expr, scope) is not long iv) { allConst = false; break; }
                var d = adi.Dims[i];
                if (iv < d.Low || iv >= d.Low + d.Length) oobConst = true;
                flatConst += (iv - d.Low) * d.Stride;
            }
            if (allConst)
            {
                var c = MakeUIntConst(oobConst ? adi.TotalDepth : flatConst);
                c.Parent = parent;
                return c;
            }

            if (adi.Dims.Length >= 2)
            {
                var md = db.Create(UhdmObjectType.Operation);
                md.Parent = parent;
                md.SetInt("VpiOpType", UhdmVpi.VpiListOp);
                md.SetString("VpiDecompile", "vfe.md_index");
                for (int i = 0; i < adi.Dims.Length; i++)
                {
                    var bs = (BitSelectSyntax)sels[i].Selector!;
                    UhdmNode ix = EvalConstIndex(bs.Expr, scope) is long iv
                        ? MakeUIntConst(iv, isSigned: iv < 0)
                        : LowerExpr(bs.Expr, scope, md, sm);
                    ix.Parent = md;
                    md.AddListRef("Operands", ix);
                }
                return md;
            }

            UhdmNode? acc = null;
            for (int i = 0; i < adi.Dims.Length; i++)
            {
                var bs = (BitSelectSyntax)sels[i].Selector!;
                var d = adi.Dims[i];
                UhdmNode term;
                if (EvalConstIndex(bs.Expr, scope) is long iv)
                {
                    long cval = (iv - d.Low) * d.Stride;
                    if (cval == 0) continue;
                    term = MakeUIntConst(cval);
                }
                else
                {
                    term = LowerExpr(bs.Expr, scope, parent, sm);
                    if ((d.Low != 0 || d.Stride != 1) && term.ObjectType != UhdmObjectType.Constant)
                        term = WrapSelfDetermined(term, parent);
                    if (d.Low != 0)
                    {
                        var sub = db.Create(UhdmObjectType.Operation);
                        sub.Parent = parent;
                        sub.SetInt("VpiOpType", UhdmVpi.VpiSubOp);
                        term.Parent = sub;
                        var loC = MakeUIntConst(d.Low);
                        loC.Parent = sub;
                        sub.AddListRef("Operands", term);
                        sub.AddListRef("Operands", loC);
                        term = sub;
                    }
                    if (d.Stride != 1)
                    {
                        var mul = db.Create(UhdmObjectType.Operation);
                        mul.Parent = parent;
                        mul.SetInt("VpiOpType", UhdmVpi.VpiMultOp);
                        term.Parent = mul;
                        var stC = MakeUIntConst(d.Stride);
                        stC.Parent = mul;
                        mul.AddListRef("Operands", term);
                        mul.AddListRef("Operands", stC);
                        term = mul;
                    }
                }
                if (acc is null)
                {
                    acc = term;
                }
                else
                {
                    var add = db.Create(UhdmObjectType.Operation);
                    add.Parent = parent;
                    add.SetInt("VpiOpType", UhdmVpi.VpiAddOp);
                    acc.Parent = add;
                    term.Parent = add;
                    add.AddListRef("Operands", acc);
                    add.AddListRef("Operands", term);
                    acc = add;
                }
            }
            if (acc is null)
            {
                acc = MakeUIntConst(0);
                acc.Parent = parent;
            }
            return acc;
        }

        // An unpacked structure that holds a string, class handle, real or resizable array has no
        // flat bit layout, so its members are reached by name. The reader applies the same rule.
        private static bool HasNoBitLayout(UhdmNode? ts, int depth = 0)
        {
            while (ts is { ObjectType: UhdmObjectType.RefTypespec }) ts = ts.GetFieldRef("Actual_typespec");
            if (ts is null || depth > 4000) return false;
            return ts.ObjectType switch
            {
                UhdmObjectType.StringTypespec or UhdmObjectType.ClassTypespec or
                    UhdmObjectType.RealTypespec or UhdmObjectType.ShortRealTypespec => true,
                UhdmObjectType.ArrayTypespec => ts.GetFieldInt("VpiArrayType") switch
                {
                    UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray or UhdmVpi.VpiAssocArray => true,
                    0 or UhdmVpi.VpiStaticArray => HasNoBitLayout(ts.GetFieldRef("Elem_typespec"), depth + 1),
                    _ => false,
                },
                UhdmObjectType.StructTypespec => !ts.GetFieldBool("VpiPacked") &&
                    ts.GetFieldList("Members").Any(m => HasNoBitLayout(m.GetFieldRef("Typespec"), depth + 1)),
                _ => false,
            };
        }

        private static UhdmNode? FindStructMemberTypespec(UhdmNode tsNode, string field)
        {
            foreach (var mn in tsNode.GetFieldList("Members"))
            {
                if (mn.GetFieldString("VpiName") == field)
                    return mn.GetFieldRef("Typespec");
            }
            return null;
        }

        private static (uint Hi, uint Lo, UhdmNode? MemberTs)? FindStructMemberRange(UhdmNode tsNode, string field)
        {
            if (HasNoBitLayout(tsNode))
                return null;
            bool isUnion = tsNode.ObjectType == UhdmObjectType.UnionTypespec;
            var members = tsNode.GetFieldList("Members");
            var widths = new List<(string Name, uint Width, UhdmNode? Ts)>(members.Count);
            uint total = 0;
            foreach (var mn in members)
            {
                string mname = mn.GetFieldString("VpiName");
                var mts = mn.GetFieldRef("Typespec");
                uint mw = mts is not null ? (uint)Math.Clamp(TypespecWidth(mts), 1L, 65536L) : 1u;
                total += mw;
                widths.Add((mname, mw, mts));
            }
            if (isUnion)
            {
                foreach (var (mname, mw, mts) in widths)
                {
                    if (mname == field) return (mw > 0 ? mw - 1 : 0u, 0u, mts);
                }
                return null;
            }
            uint hi = total;
            foreach (var (mname, mw, mts) in widths)
            {
                uint lo = hi - mw;
                if (mname == field) return (hi - 1, lo, mts);
                hi = lo;
            }
            return null;
        }

        private (long Left, long Right)[]? ResolveExprPackedDims(ExpressionSyntax? expr, ScopeContext scope) =>
            ResolveMemberTypespec(expr, scope) is { } mts ? packedDimsByTs.GetValueOrDefault(mts) ?? shiftedAxisByTs.GetValueOrDefault(mts) : null;

        private ExpressionSyntax? typedConstant;

        // A row of a member with several dimensions, such as `C.m[1]` of a constant structure C.
        private UhdmNode? ConstantRow(ExpressionSyntax expr, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var selects = new List<ElementSelectSyntax>();
            var part = StripParens(expr);
            for (; part is ElementSelectExpressionSyntax element; part = StripParens(element.Left)) selects.Add(element.Select);
            if (selects.Count == 0 || RecordArrayValue(part, scope, matrices: true) is not { } array || selects.Count >= array.Dims.Length) return null;
            selects.Reverse();
            long at = 0;
            for (int i = 0; i < selects.Count; i++)
            {
                var axis = array.Dims[i];
                if (selects[i].Selector is not BitSelectSyntax index || EvalConst(index.Expr, scope) is not long row || row < axis.Low || row > Math.Max(axis.Left, axis.Right))
                {
                    var rejected = db.Create(UhdmObjectType.UnsupportedExpr);
                    rejected.Parent = parent;
                    SetLoc(rejected, expr, sm);
                    AddError($"VFE_RECORD_ARRAY {rejected.File}:{rejected.LineNo} expected a constant row of a constant structure's member");
                    return rejected;
                }
                at += Math.Abs(row - axis.Left) * axis.Stride;
            }
            var bits = MakeBitsConst(ConstBits.Concat(array.Elems.AsSpan((int)at, (int)array.Dims[selects.Count - 1].Stride).ToArray()));
            bits.Parent = parent;
            SetLoc(bits, expr, sm);
            return bits;
        }

        // The type of a member or an element, if it is an unpacked structure or array.
        private UhdmNode? UnpackedPartType(ExpressionSyntax expr, ScopeContext scope)
        {
            var type = PartType(StripParens(expr));
            return type is { ObjectType: UhdmObjectType.ArrayTypespec } || type is { ObjectType: UhdmObjectType.StructTypespec } && !type.GetFieldBool("VpiPacked") ? type : null;

            UhdmNode? PartType(ExpressionSyntax part)
            {
                if (part is MemberAccessExpressionSyntax) return ResolveMemberTypespec(part, scope);
                if (ConstantArray(part, scope, out int selects) is { } array) return selects == array.Dims.Length ? UnwrapRefTypespec(array.ElemStructTs) : null;
                return part is ElementSelectExpressionSyntax { Select.Selector: BitSelectSyntax } element &&
                    PartType(StripParens(element.Left)) is { ObjectType: UhdmObjectType.ArrayTypespec } row ? UnwrapRefTypespec(row.GetFieldRef("Elem_typespec")) : null;
            }
        }

        private UhdmNode? ResolveMemberTypespec(ExpressionSyntax? expr, ScopeContext scope)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            if (expr is MemberAccessExpressionSyntax mae &&
                ResolveExprStructTypespec(mae.Left, scope) is { } parentTs &&
                FindStructMemberTypespec(parentTs, mae.Name.ValueText) is { } rawMts)
            {
                return UnwrapRefTypespec(rawMts);
            }
            return null;
        }

        private UhdmNode? ResolveExprStructTypespec(ExpressionSyntax? expr, ScopeContext scope)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            if (expr is IdentifierNameSyntax id)
            {
                string nm = id.Identifier.ValueText;
                if (scope.LookupDeclType(nm) is { } dt)
                {
                    if (UnwrapToStructTypespec(dt.Typespec) is { } sts) return sts;
                    if (UnwrapToStructTypespec(dt.ElemStructTs) is { } ests) return ests;
                }
                var ts = scope.LookupDecl(nm)?.GetFieldRef("Typespec");
                return UnwrapToStructTypespec(ts) ?? scope.LookupConstArray(nm)?.ElemStructTs;
            }
            if (expr is IdentifierSelectNameSyntax isn)
            {
                string nm = isn.Identifier.ValueText;
                if (scope.LookupDeclType(nm) is { } dt)
                {
                    if (UnwrapToStructTypespec(dt.Typespec) is { } sts) return sts;
                    if (UnwrapToStructTypespec(dt.ElemStructTs) is { } ests) return ests;
                }
                var ts = scope.LookupDecl(nm)?.GetFieldRef("Typespec");
                return UnwrapToStructTypespec(ts) ?? scope.LookupConstArray(nm)?.ElemStructTs;
            }
            if (expr is ScopedNameSyntax { Left: IdentifierNameSyntax pkg } sc)
            {
                string? sname = sc.Right switch
                {
                    IdentifierNameSyntax s => s.Identifier.ValueText,
                    IdentifierSelectNameSyntax is2 => is2.Identifier.ValueText,
                    _ => null,
                };
                if (sname is not null)
                {
                    string pn = pkg.Identifier.ValueText;
                    EnsurePackageElaborated(pn);
                    if (pkgConstArrays.TryGetValue(pn, out var cm) && cm.TryGetValue(sname, out var ca))
                        return ca.ElemStructTs;
                    if (pkgDeclTypes.TryGetValue(pn, out var pdt) && pdt.TryGetValue(sname, out var pti))
                        return UnwrapToStructTypespec(pti.Typespec) ?? UnwrapToStructTypespec(pti.ElemStructTs);
                }
                return null;
            }
            // The value of a call is a vector when its record is packed.
            if (expr is InvocationExpressionSyntax {Left:not SystemNameSyntax} call)
                return UnwrapToStructTypespec(TryInferExprType(call, scope, null, new SourceManager())?.Typespec) is { } returned &&
                    returned.GetFieldBool("VpiPacked") ? returned : null;
            if (expr is ElementSelectExpressionSyntax ese)
                return HierarchicalPackedType(ese.Left, scope) is { } remote
                    ? UnwrapToStructTypespec(remote.ElemStructTs) : ResolveExprStructTypespec(ese.Left, scope) ?? ClassFieldRecord(ese, scope);
            if (expr is MemberAccessExpressionSyntax mae)
            {
                if (ResolveExprStructTypespec(mae.Left, scope) is { } parentTs &&
                    FindStructMemberTypespec(parentTs, mae.Name.ValueText) is { } mts)
                    return UnwrapToStructTypespec(mts);
                return ClassFieldRecord(mae, scope) ?? (MemberTypeInfo(mae, scope, arrays: true) is { } declared
                    ? UnwrapToStructTypespec(declared.Typespec) ?? UnwrapToStructTypespec(declared.ElemStructTs) : null);
            }
            return null;
        }

        private UhdmNode? BuildPackedParamMux(
            ConstBits wb, (long Left, long Right)[] pdims,
            IReadOnlyList<ElementSelectSyntax> selectors, SyntaxNode locSyn,
            ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (pdims.Length < 2 || selectors.Count == 0) return null;
            if (selectors[0].Selector is not BitSelectSyntax bs0) return null;
            long dl = pdims[0].Left, dr = pdims[0].Right;
            long count = Math.Abs(dl - dr) + 1;
            if (count <= 0 || count > 256) return null;
            long elemW = 1;
            for (int d = 1; d < pdims.Length; d++)
                elemW *= Math.Abs(pdims[d].Left - pdims[d].Right) + 1;
            long loIdx = Math.Min(dl, dr);
            long hiIdx = Math.Max(dl, dr);
            var signs = ElementSigns(pdims);
            bool signed = selectors.Count == 1 && signs?[1] == true;
            var idxNode = LowerExpr(bs0.Expr, scope, parent, sm);
            UhdmNode? curExpr = null;
            for (long i = hiIdx; i >= loIdx; i--)
            {
                long off = dl >= dr ? (i - dr) : (dr - i);
                long lo = off * elemW;
                long hi = lo + elemW - 1;
                var elemBits = wb.Slice((uint)Math.Max(0L, hi), (uint)Math.Max(0L, lo));
                if (signed) elemBits = elemBits.Resize(elemBits.Width, true);
                var elemC = MakeBitsConst(in elemBits);
                if (curExpr is not null)
                {
                    var condOp = db.Create(UhdmObjectType.Operation);
                    condOp.SetInt("VpiOpType", UhdmVpi.VpiConditionOp);
                    var eqOp = db.Create(UhdmObjectType.Operation);
                    eqOp.Parent = condOp;
                    eqOp.SetInt("VpiOpType", UhdmVpi.VpiEqOp);
                    var idxC = MakeUIntConst(i, 32, true);
                    idxC.Parent = eqOp;
                    var idxDup = i == loIdx ? idxNode : LowerExpr(bs0.Expr, scope, eqOp, sm);
                    idxDup.Parent = eqOp;
                    eqOp.AddListRef("Operands", idxDup);
                    eqOp.AddListRef("Operands", idxC);
                    elemC.Parent = condOp;
                    curExpr.Parent = condOp;
                    condOp.AddListRef("Operands", eqOp);
                    condOp.AddListRef("Operands", elemC);
                    condOp.AddListRef("Operands", curExpr);
                    curExpr = condOp;
                }
                else
                {
                    curExpr = elemC;
                }
            }
            if (curExpr is null) return null;
            curExpr.Parent = parent;
            SetLoc(curExpr, locSyn, sm);
            if (selectors.Count == 1) return curExpr;
            var rem = new ElementSelectSyntax[selectors.Count - 1];
            for (int k = 1; k < selectors.Count; k++) rem[k - 1] = selectors[k];
            return LowerSelectorsOnDecl(string.Empty, curExpr, rem, locSyn, scope, parent, sm, baseSigns: signs?[1..], valueAxes: pdims[1..]);
        }

        private UhdmNode? TryLowerScopedPackedParamMux(
            ExpressionSyntax baseExpr, IReadOnlyList<ElementSelectSyntax> selectors,
            SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (baseExpr is not ScopedNameSyntax { Left: IdentifierNameSyntax p, Right: IdentifierNameSyntax s })
                return null;
            string pn = p.Identifier.ValueText, snm = s.Identifier.ValueText;
            EnsurePackageElaborated(pn);
            if (pkgWideParams.TryGetValue(pn, out var wm) && wm.TryGetValue(snm, out var wb) &&
                pkgParamPackedDims.TryGetValue(pn, out var pdm) && pdm.TryGetValue(snm, out var pdims))
            {
                return BuildPackedParamMux(wb, pdims, selectors, locSyn, scope, parent, sm);
            }
            if (pkgConstArrays.TryGetValue(pn, out var cam) && cam.TryGetValue(snm, out var carr))
            {
                return TryLowerConstArraySelect(carr, selectors, locSyn, scope, parent, sm);
            }
            return null;
        }

        private UhdmNode? LowerConstArrayPattern(LocalConstArray carr, SyntaxNode syn, UhdmNode parent, SourceManager sm)
        {
            if (carr.Dims.Length == 0 || carr.Elems.Length == 0 || carr.Elems.Length > 65536) return null;
            long expected = 1;
            foreach (var d in carr.Dims)
            {
                long count = Math.Abs(d.Left - d.Right) + 1;
                if (count <= 0 || expected > 65536 / count) return null;
                expected *= count;
            }
            if (expected != carr.Elems.Length) return null;
            int flatIdx = 0;
            UhdmNode Build(int dimIdx, UhdmNode curParent)
            {
                var op = db.Create(UhdmObjectType.Operation);
                op.Parent = curParent;
                SetLoc(op, syn, sm);
                op.SetInt("VpiOpType", UhdmVpi.VpiAssignmentPatternOp);
                long count = Math.Abs(carr.Dims[dimIdx].Left - carr.Dims[dimIdx].Right) + 1;
                if (dimIdx == carr.Dims.Length - 1)
                {
                    for (long i = 0; i < count; i++)
                        op.AddListRef("Operands", MakeWideOrIntConst(in carr.Elems[flatIdx++], syn, op, sm));
                }
                else
                {
                    for (long i = 0; i < count; i++)
                        op.AddListRef("Operands", Build(dimIdx + 1, op));
                }
                return op;
            }
            return Build(0, parent);
        }

        private UhdmNode? TryLowerConstArraySelect(
            LocalConstArray carr, IReadOnlyList<ElementSelectSyntax> selectors,
            SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            int nd = carr.Dims.Length;
            if (nd == 0 || selectors.Count < nd) return null;
            if (nd == 1 && selectors.Count == 1 && carr.ElemStructTs == null &&
                selectors[0].Selector is RangeSelectSyntax rs &&
                EvalConst(rs.Left, scope) is long rlv && EvalConst(rs.Right, scope) is long rrv)
            {
                bool desc = carr.Dims[0].Left > carr.Dims[0].Right;
                (long first, long last)? span = rs.Kind switch
                {
                    SyntaxKind.SimpleRangeSelect => (rlv, rrv),
                    SyntaxKind.AscendingRangeSelect when rrv > 0 => desc ? (rlv + rrv - 1, rlv) : (rlv, rlv + rrv - 1),
                    SyntaxKind.DescendingRangeSelect when rrv > 0 => desc ? (rlv, rlv - rrv + 1) : (rlv - rrv + 1, rlv),
                    _ => null
                };
                if (span is not var (first, last)) return null;
                long count = Math.Abs(first - last) + 1;
                if (count <= 0 || count > 65536) return null;
                var pat = db.Create(UhdmObjectType.Operation);
                pat.Parent = parent;
                SetLoc(pat, locSyn, sm);
                pat.SetInt("VpiOpType", UhdmVpi.VpiAssignmentPatternOp);
                long step = first <= last ? 1 : -1;
                Span<long> idxBuf = stackalloc long[1];
                for (long pos = first; ; pos += step)
                {
                    idxBuf[0] = pos;
                    var bits = carr.LinearIndex(idxBuf) is int fi
                        ? carr.Elems[fi]
                        : ConstBits.Zero(carr.ElemWidth, carr.IsSigned);
                    var c = MakeBitsConst(in bits);
                    c.Parent = pat;
                    SetLoc(c, locSyn, sm);
                    pat.AddListRef("Operands", c);
                    if (pos == last) break;
                }
                return pat;
            }
            for (int d = 0; d < nd; d++)
            {
                if (selectors[d].Selector is not BitSelectSyntax) return null;
            }
            Span<long> constIndices = nd <= 16 ? stackalloc long[nd] : new long[nd];
            bool allConst = true;
            for (int d = 0; d < nd; d++)
            {
                var bs = Unsafe.As<BitSelectSyntax>(selectors[d].Selector!);
                if (EvalConstIndex(bs.Expr, scope) is long iv)
                    constIndices[d] = iv;
                else
                {
                    allConst = false;
                    break;
                }
            }
            if (allConst)
            {
                var val = carr.LinearIndex(constIndices) is int fi
                    ? carr.Elems[fi]
                    : ConstBits.Zero(carr.ElemWidth, carr.IsSigned);
                int consumed = nd;
                if (carr.ElemDims is not null && selectors.Count > nd)
                {
                    // Keep the element for the general lowering when an index is not constant.
                    var whole = val;
                    if (TrySelectBits(ref whole, carr.ElemDims, selectors.Skip(nd).ToArray(), scope, null, 0))
                    {
                        val = whole;
                        consumed = selectors.Count;
                    }
                }
                while (carr.ElemDims is null && consumed < selectors.Count)
                {
                    if (selectors[consumed].Selector is BitSelectSyntax bse && EvalConst(bse.Expr, scope) is long bi)
                    {
                        bool bit = bi >= 0 && bi < val.Width && val.GetBit((uint)bi);
                        val = ConstBits.FromU64(bit ? 1UL : 0UL, 1, false);
                        consumed++;
                    }
                    else if (selectors[consumed].Selector is RangeSelectSyntax rse &&
                        EvalConst(rse.Left, scope) is long lv && EvalConst(rse.Right, scope) is long rv)
                    {
                        var (hi, lo) = rse.Kind switch
                        {
                            SyntaxKind.SimpleRangeSelect => (Math.Max(lv, rv), Math.Min(lv, rv)),
                            SyntaxKind.AscendingRangeSelect => (lv + rv - 1, lv),
                            _ => (lv, lv - rv + 1),
                        };
                        val = val.Slice((uint)Math.Max(0L, hi), (uint)Math.Max(0L, lo));
                        consumed++;
                    }
                    else break;
                }
                var c = MakeBitsConst(in val);
                c.Parent = parent;
                SetLoc(c, locSyn, sm);
                if (consumed == selectors.Count) return c;
                var rem = new ElementSelectSyntax[selectors.Count - consumed];
                for (int k = consumed; k < selectors.Count; k++) rem[k - consumed] = selectors[k];
                return LowerSelectorsOnDecl(string.Empty, c, rem, locSyn, scope, parent, sm,
                    valueAxes: consumed == nd ? carr.ElemDims : null, baseSigns: consumed == nd ? ElementSigns(carr.ElemDims) : null);
            }
            if (carr.Elems.Length == 0 || carr.Elems.Length > 1024) return null;
            var idxExprs = new UhdmNode[nd];
            for (int d = 0; d < nd; d++)
            {
                var bs = Unsafe.As<BitSelectSyntax>(selectors[d].Selector!);
                idxExprs[d] = LowerExpr(bs.Expr, scope, parent, sm);
            }
            var strides = new int[nd];
            int strideAcc = 1;
            for (int d = nd - 1; d >= 0; d--)
            {
                strides[d] = strideAcc;
                strideAcc *= (int)(Math.Abs(carr.Dims[d].Left - carr.Dims[d].Right) + 1);
            }
            var curNode = MakeBitsConst(in carr.Elems[^1]);
            curNode.Parent = parent;
            for (int flat = carr.Elems.Length - 2; flat >= 0; flat--)
            {
                int remFlat = flat;
                UhdmNode? condNode = null;
                for (int d = 0; d < nd; d++)
                {
                    int st = Math.Max(1, strides[d]);
                    int off = remFlat / st;
                    remFlat %= st;
                    long dLeft = carr.Dims[d].Left, dRight = carr.Dims[d].Right;
                    long rawIdx = dLeft <= dRight ? dLeft + off : dLeft - off;
                    var eqOp = db.Create(UhdmObjectType.Operation);
                    eqOp.SetInt("VpiOpType", UhdmVpi.VpiEqOp);
                    var idxC = MakeUIntConst(rawIdx, 32, true);
                    idxC.Parent = eqOp;
                    eqOp.AddListRef("Operands", idxExprs[d]);
                    eqOp.AddListRef("Operands", idxC);
                    if (condNode is null)
                        condNode = eqOp;
                    else
                    {
                        var andOp = db.Create(UhdmObjectType.Operation);
                        andOp.SetInt("VpiOpType", UhdmVpi.VpiLogAndOp);
                        condNode.Parent = andOp;
                        eqOp.Parent = andOp;
                        andOp.AddListRef("Operands", condNode);
                        andOp.AddListRef("Operands", eqOp);
                        condNode = andOp;
                    }
                }
                var elemC = MakeBitsConst(in carr.Elems[flat]);
                var mux = db.Create(UhdmObjectType.Operation);
                mux.Parent = parent;
                mux.SetInt("VpiOpType", UhdmVpi.VpiConditionOp);
                condNode!.Parent = mux;
                elemC.Parent = mux;
                curNode.Parent = mux;
                mux.AddListRef("Operands", condNode);
                mux.AddListRef("Operands", elemC);
                mux.AddListRef("Operands", curNode);
                curNode = mux;
            }
            SetLoc(curNode, locSyn, sm);
            if (selectors.Count == nd) return curNode;
            var remTail = new ElementSelectSyntax[selectors.Count - nd];
            for (int k = nd; k < selectors.Count; k++) remTail[k - nd] = selectors[k];
            return LowerSelectorsOnDecl(string.Empty, curNode, remTail, locSyn, scope, parent, sm, valueAxes: carr.ElemDims, baseSigns: ElementSigns(carr.ElemDims));
        }

        // The declared type of a packed array in a child instance, such as
        // `inst.lanes` in `inst.lanes[0].valid`. Its axes and record type are
        // known only in the child's scope.
        private TypeInfo? HierarchicalPackedType(ExpressionSyntax? receiver,ScopeContext scope) =>
            HierarchicalType(receiver,scope) is {PackedDims.Length:>=2} type ? type : null;

        // The type of a variable in another scope, such as port.record or block.instance.vector.
        // With `arrays`, the type of an element where the variable is an array.
        private TypeInfo? HierarchicalType(ExpressionSyntax? receiver,ScopeContext scope,bool arrays=false) =>
            HierarchicalOwner(receiver,scope) is var (home,name) &&
            (arrays || home.LookupDecl(name)?.ObjectType!=UhdmObjectType.ArrayVar && home.LookupArrayDims(name)==null) ? home.LookupDeclType(name) : null;

        // The scope that declares the signal which a dotted name means, and the signal's name there.
        private (ScopeContext Home,string Name)? HierarchicalOwner(ExpressionSyntax? receiver,ScopeContext scope)
        {
            if (receiver is not (MemberAccessExpressionSyntax or ScopedNameSyntax)) return null;
            if (ClockedSignal(receiver,scope) is { } clocked) return clocked;
            var path=new List<string>();
            if (!CollectDottedPartsEval(receiver,scope,path) || path.Count<2 || scope.LookupDecl(path[0])!=null) return null;
            // A signal of an interface port is declared in this scope under its dotted name.
            string member=string.Join('.',path);
            if (scope.LookupDecl(member) is { } signal && !escapedDotNames.Contains(signal))
                return (scope,member);
            var child=scope.LookupChildScope(path[0]);
            int first=1;
            if (child==null)
            {
                // Every element of an array of interfaces declares the same types.
                int bracket=path[0].IndexOf('[');
                if (scope.LookupBinding(bracket<0 ? path[0] : path[0][..bracket]) is { } binding)
                {
                    child=binding.Instance ?? binding.Elements?.FirstOrDefault();
                    if (path.Count>2 && interfaces.TryGetValue(binding.Type,out var definition) && InterfaceHasModport(definition,path[1])) first=2;
                }
                else child=InstanceNamed(path[0],scope);
            }
            for (int i=first;child!=null && i<path.Count-1;i++)
                child=child.ArrayChild(path[i]);
            return child!=null && child.Decls.ContainsKey(path[^1]) ? (child,path[^1]) : null;
        }

        // An element of a class property with several fixed dimensions of strings, reals, handles,
        // virtual interfaces or wide vectors, such as item.names[1][i]. It gets one index, like any other array.
        private UhdmNode? ClassArraySelect(ExpressionSyntax receiver, IReadOnlyList<ElementSelectSyntax> sels,
            SyntaxNode location, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (!options.FlattenMultidimArrays) return null;
            if (PropertyRow(receiver, sels, location, scope, parent, sm) is { } row) return row;
            if (sels.Count < 2) return null;
            List<string> path = [];
            if (!CollectDottedParts(receiver, path) || path.Count < 2) return null;
            var owner = scope;
            foreach (var part in path.Take(path.Count - 1))
            {
                if (UnwrapRefTypespec(owner.LookupDecl(part)?.GetFieldRef("Typespec"))?.GetFieldRef("Class_defn") is not { } type ||
                    !classEnvironments.TryGetValue(type, out var environment)) return null;
                owner = environment;
            }
            if (owner.LookupArrayDims(path[^1]) is not { Dims.Length: >= 2 } shape || sels.Count < shape.Dims.Length ||
                owner.LookupDecl(path[^1]) is not { ObjectType: UhdmObjectType.ArrayVar } array || sequenceAxes.ContainsKey(array) ||
                sels.Take(shape.Dims.Length).Any(s => s.Selector is not BitSelectSyntax) ||
                owner.LookupDeclType(path[^1]) is not { } own) return null;
            // The reader selects whole packed elements of up to 64 bits one dimension at a time.
            if (sels.Count == shape.Dims.Length && own.VarKind is not (UhdmObjectType.StringVar or UhdmObjectType.RealVar or UhdmObjectType.ShortRealVar or UhdmObjectType.ClassVar) &&
                UnwrapRefTypespec(own.Typespec)?.ObjectType != UhdmObjectType.InterfaceTypespec && own.Width <= 64) return null;
            var element = db.Create(UhdmObjectType.BitSelect);
            element.Parent = parent;
            SetLoc(element, location, sm);
            element.SetString("VpiName", path[^1]);
            element.SetRef("Actual_group", LowerExpr(receiver, scope, element, sm));
            element.SetRef("VpiIndex", LowerFlattenedArrayIndex(shape, sels, scope, element, sm, keepAxes: true));
            var rest = sels.Skip(shape.Dims.Length).ToList();
            return rest.Count == 0 ? element : LowerSelectorsOnDecl(string.Empty, element, rest, location, scope, parent, sm,
                own.PackedDims, baseSigns: own.PackedLevelSigned);
        }

        // A row of a fixed array with several dimensions that an object or a virtual interface holds, such as item.table[1].
        private UhdmNode? PropertyRow(ExpressionSyntax receiver, IReadOnlyList<ElementSelectSyntax> sels,
            SyntaxNode location, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (sels.Count > 1 && sels[^1].Selector is RangeSelectSyntax && PropertyRow(receiver, [.. sels.Take(sels.Count - 1)], location, scope, parent, sm) is { } whole)
                return LowerSelectorOn(string.Empty, whole, sels[^1], location, scope, parent, sm);
            if (sels.Count == 0 || !sels.All(s => s.Selector is BitSelectSyntax) || PropertyHome(receiver, scope) is not var (home, name) ||
                home.LookupArrayDims(name) is not { } shape || sels.Count >= shape.Dims.Length ||
                home.LookupDecl(name) is not { ObjectType: UhdmObjectType.ArrayVar } array || !IsFixedArray(array) || sequenceAxes.ContainsKey(array)) return null;
            var row = LowerExpr(receiver, scope, parent, sm);
            foreach (var select in sels) row = LowerSelectorOn(string.Empty, row, select, location, scope, parent, sm);
            row.SetString("VpiDecompile", $"vfe.subarray:{sels.Count}");
            return row;
        }

        // An element of a packed array that a class property holds, or that each element of the property
        // holds, such as item.lanes[2][7:4]. Its axes are known only where the class declares it.
        private UhdmNode? ClassPackedSelect(ExpressionSyntax receiver, IReadOnlyList<ElementSelectSyntax> sels,
            SyntaxNode location, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (ClassPackedType(receiver, scope) is not var (type, rank) || sels.Count <= rank) return null;
            var element = receiver;
            foreach (var select in sels.Take(rank)) element = new ElementSelectExpressionSyntax(element, select);
            return LowerSelectorsOnDecl(string.Empty, LowerExpr(element, scope, parent, sm), [.. sels.Skip(rank)], location,
                scope, parent, sm, type.PackedDims, baseSigns: type.PackedLevelSigned);
        }

        // The type of a class property or a signal behind a virtual interface made of packed arrays, and how many indexes come before the packed ones.
        private (TypeInfo Type, int Rank)? ClassPackedType(ExpressionSyntax receiver, ScopeContext scope)
        {
            var (owner, name) = receiver switch
            {
                ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierNameSyntax member } path => (path.Left, member.Identifier.ValueText),
                MemberAccessExpressionSyntax access => (access.Left, access.Name.ValueText),
                _ => ((ExpressionSyntax?)null, string.Empty),
            };
            if (owner is null) return null;
            var type = ReceiverClass(owner, scope);
            if (owner.Kind == SyntaxKind.SuperHandle || owner is IdentifierNameSyntax { Identifier.ValueText: "super" })
            {
                var derived = scope;
                while (derived is not null && derived.ScopeNode?.ObjectType != UhdmObjectType.ClassDefn) derived = derived.Parent;
                type = derived?.ScopeNode?.GetFieldRef("Extends")?.GetFieldRef("Class_typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn");
            }
            var members = type is not null ? classEnvironments.GetValueOrDefault(type)
                : VirtualInterface(owner, scope) is { } view ? interfaceScopes.GetValueOrDefault(view) : null;
            if (members?.LookupDecl(name) is not { } declaration || sequenceAxes.ContainsKey(declaration) ||
                members.LookupDeclType(name) is not { PackedDims.Length: >= 2 } own) return null;
            return (own, declaration.ObjectType != UhdmObjectType.ArrayVar ? 0 : members.LookupArrayDims(name)?.Dims.Length ?? 1);
        }

        // Resolve only the array declaration in the child. Select expressions
        // (including dynamic loop indices) are evaluated in the caller.
        private UhdmNode? HierarchicalArraySelect(ExpressionSyntax receiver,
            IReadOnlyList<ElementSelectSyntax> sels,SyntaxNode location,ScopeContext scope,
            UhdmNode parent,SourceManager sm)
        {
            if (receiver is not (MemberAccessExpressionSyntax or ScopedNameSyntax)) return null;
            if (ClockedSelect(receiver, sels, location, scope, parent, sm) is { } clocked) return clocked;
            if (ClassArraySelect(receiver, sels, location, scope, parent, sm) is { } property) return property;
            if (ClassPackedSelect(receiver, sels, location, scope, parent, sm) is { } packed) return packed;
            var path=new List<string>();
            if (!CollectDottedPartsEval(receiver,scope,path) || path.Count<2) return null;
            // An array of an interface port is declared in this scope under its dotted name.
            string member=string.Join('.',path);
            if (scope.LookupDecl(path[0])==null && scope.LookupDecl(member) is {ObjectType:UhdmObjectType.ArrayVar} own &&
                !escapedDotNames.Contains(own) && scope.LookupArrayDims(member) is { } ownShape &&
                sels.Take(ownShape.Dims.Length).All(s=>s.Selector is BitSelectSyntax))
                return LowerSelectorsOnDecl(member,own,sels,location,scope,parent,sm,resolvedShape:ownShape);
            var child=InstanceNamed(path[0],scope);
            for (int i=1;child!=null && i<path.Count-1;i++)
                child=child.ArrayChild(path[i]);
            if (child!=null && child.TextArrays.TryGetValue(path[^1],out var text))
                return SelectTextArray(text,sels,location,scope,parent,sm);
            if (child!=null && child.ConstArrays.TryGetValue(path[^1],out var constant))
                return TryLowerConstArraySelect(constant,sels,location,scope,parent,sm);
            if (child==null || !child.Decls.TryGetValue(path[^1],out var array) ||
                array.ObjectType!=UhdmObjectType.ArrayVar ||
                !child.ArrayDims.TryGetValue(path[^1],out var shape) || sels.Take(shape.Dims.Length).Any(s=>s.Selector is not BitSelectSyntax)) return null;
            var elemPdims = child.DeclTypes.TryGetValue(path[^1], out var elemDt) ? elemDt.PackedDims : null;
            return LowerSelectorsOnDecl(string.Join('.',path),array,sels,location,scope,parent,sm,
                basePdims:elemPdims,resolvedShape:shape);
        }

        // Selects whose indices are being lowered, the innermost last.
        private readonly List<(IReadOnlyList<ElementSelectSyntax> Selectors, Func<ElementSelectSyntax[], UhdmNode, UhdmNode> Lower)> openSelects = [];

        /// <summary>How many selects lead to an element of a queue, a dynamic array or a map. 0 for anything else.</summary>
        private static int ContainerDepth(UhdmNode? array)
        {
            if (array is { ObjectType: not UhdmObjectType.ArrayVar }) // An argument, or the result of a function
            {
                int levels = 0;
                for (var type = UnwrapRefTypespec(array.GetFieldRef("Typespec")); type is { ObjectType: UhdmObjectType.ArrayTypespec }; type = UnwrapRefTypespec(type.GetFieldRef("Elem_typespec")))
                {
                    if (type.GetFieldInt("VpiArrayType") == UhdmVpi.VpiStaticArray && levels == 0) return 0; // Its scope knows the dimensions.
                    levels += type.GetFieldInt("VpiArrayType") == UhdmVpi.VpiStaticArray ? Math.Max(1, type.GetFieldList("Ranges").Count) : 1;
                }
                return levels;
            }
            if (array is not { ObjectType: UhdmObjectType.ArrayVar } ||
                array.GetFieldInt("VpiArrayType") is not (UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray or UhdmVpi.VpiAssocArray) &&
                array.GetFieldList("Variables").FirstOrDefault()?.ObjectType != UhdmObjectType.ArrayVar) return 0; // Its scope knows the dimensions of a plain fixed array.
            int depth = 0;
            for (; array is { ObjectType: UhdmObjectType.ArrayVar }; array = array.GetFieldList("Variables").FirstOrDefault())
                depth += array.GetFieldInt("VpiArrayType") == UhdmVpi.VpiStaticArray ? Math.Max(1, array.GetFieldList("Ranges").Count) : 1;
            return depth;
        }

        /// <summary>The queue that $ is the end of when more selects follow, or when it is an element, as in map[key][$].</summary>
        private UhdmNode? RowOfQueueEnd(LiteralExpressionSyntax end, UhdmNode parent)
        {
            int at = end.Literal.Location.Offset;
            for (int i = openSelects.Count - 1; i >= 0; i--)
            {
                var (selectors, lower) = openSelects[i];
                for (int k = 0; k < selectors.Count; k++)
                    if (selectors[k].FirstToken() is { } first && selectors[k].LastToken() is { } last &&
                        first.Location.Offset <= at && at <= last.Location.Offset)
                        return lower([.. selectors.Take(k)], parent);
            }
            return null;
        }

        private UhdmNode LowerSelectorsOnDecl(string baseName, UhdmNode? baseActual,
            IReadOnlyList<ElementSelectSyntax> sels, SyntaxNode locSyn, ScopeContext scope,
            UhdmNode parent, SourceManager sm, (long Left, long Right)[]? basePdims = null,
            UhdmNode? baseMemberTs = null, ArrayDimInfo? resolvedShape = null, bool[]? baseSigns = null,
            (long Left, long Right)[]? valueAxes = null)
        {
            if (sels.Count < 2)
                return LowerSelectors(baseName, baseActual, sels, locSyn, scope, parent, sm, basePdims, baseMemberTs, resolvedShape, baseSigns, valueAxes);
            openSelects.Add((sels, (row, owner) => row.Length == 0 ? MakeRefObj(baseName, baseActual, owner) : LowerSelectors(baseName, baseActual, row, locSyn, scope, owner, sm, basePdims, baseMemberTs, resolvedShape, baseSigns, valueAxes)));
            try { return LowerSelectors(baseName, baseActual, sels, locSyn, scope, parent, sm, basePdims, baseMemberTs, resolvedShape, baseSigns, valueAxes); }
            finally { openSelects.RemoveAt(openSelects.Count - 1); }
        }

        private UhdmNode LowerSelectors(string baseName, UhdmNode? baseActual,
            IReadOnlyList<ElementSelectSyntax> sels, SyntaxNode locSyn, ScopeContext scope,
            UhdmNode parent, SourceManager sm, (long Left, long Right)[]? basePdims,
            UhdmNode? baseMemberTs, ArrayDimInfo? resolvedShape, bool[]? baseSigns,
            (long Left, long Right)[]? valueAxes)
        {
            if (detachedFork is not null && baseActual is not null) CheckDetachedReference(baseActual, parent);
            if (baseName.Length > 0 && sels.Count > 0)
            {
                if (baseActual!=null && associativeKeys.ContainsKey(baseActual) &&
                    (sparseRows.Contains(baseActual) ? SparseKey(sels,scope,parent,sm) :
                        stringAxes.ContainsKey(baseActual) ? StringPath(baseActual,sels,scope,parent,sm) :
                        LiteralKey(baseActual,sels,scope,parent,sm) ?? RuntimePairKey(baseActual,sels,scope,parent,sm)) is { } key)
                {
                    var access=db.Create(UhdmObjectType.BitSelect);
                    access.Parent=parent;
                    SetLoc(access,locSyn,sm);
                    access.SetString("VpiName",baseName);
                    access.SetRef("Actual_group",baseActual);
                    key.Parent=access;
                    access.SetRef("VpiIndex",key);
                    completePairAccess.Add(access);
                    return access;
                }
                if (baseActual!=null && sparseRows.Contains(baseActual))
                {
                    var invalid=db.Create(UhdmObjectType.UnsupportedExpr);
                    invalid.Parent=parent;
                    SetLoc(invalid,locSyn,sm);
                    AddError($"VFE_UNSUPPORTED_RECORD_MAP {invalid.File}:{invalid.LineNo} expected two simple int keys");
                    return invalid;
                }
                if (baseActual==null && scope.LookupTextArray(baseName) is { } text &&
                    SelectTextArray(text,sels,locSyn,scope,parent,sm) is { } value) return value;
                if (scope.LookupParamPackedDims(baseName) is { Length: >= 1 } ppDims &&
                    (ppDims.Length >= 2 || ppDims[0].Right != 0 || ppDims[0].Left < ppDims[0].Right))
                {
                    var selArr = sels as ElementSelectSyntax[] ?? [.. sels];
                    if (TryEvalSelectChainBits(baseName, null, selArr, scope, null, 0, out var foldedVal))
                    {
                        var c = MakeBitsConst(in foldedVal);
                        c.Parent = parent;
                        SetLoc(c, locSyn, sm);
                        return scope.LookupConstArray(baseName) is { } folded ? WithElementType(c, folded, sels, parent) : c;
                    }
                    if (ppDims.Length >= 2 && scope.TryLookupWideParam(baseName, out var wb) &&
                        BuildPackedParamMux(wb, ppDims, sels, locSyn, scope, parent, sm) is { } mux)
                        return mux;
                }
                // The receiver of a method keeps its type, such as an enumeration.
                if (!(baseActual is not null && parent.ObjectType == UhdmObjectType.MethodFuncCall) && scope.LookupConstArray(baseName) is { } carr &&
                    TryLowerConstArraySelect(carr, sels, locSyn, scope, parent, sm) is { } lutNode)
                    return WithElementType(lutNode, carr, sels, parent);
            }
            int idx = 0;
            UhdmNode? res = baseActual;
            int unpackedNd = 0;
            if (baseName.Length > 0)
            {
                var adiOpt = resolvedShape ?? scope.LookupArrayDims(baseName);
                unpackedNd = adiOpt is ArrayDimInfo adiVal ? adiVal.Dims.Length : ContainerDepth(baseActual);
                if (options.FlattenMultidimArrays && adiOpt is ArrayDimInfo adi && unpackedNd >= 2 && sels.Count >= unpackedNd)
                {
                    bool allBit = true;
                    for (int i = 0; i < unpackedNd; i++)
                    {
                        if (sels[i].Selector is not BitSelectSyntax) { allBit = false; break; }
                    }
                    if (allBit)
                    {
                        var node = db.Create(UhdmObjectType.BitSelect);
                        node.Parent = parent;
                        SetLoc(node, locSyn, sm);
                        node.SetString("VpiName", baseName);
                        if (baseActual is not null) node.SetRef("Actual_group", baseActual);
                        node.SetRef("VpiIndex", LowerFlattenedArrayIndex(adi, sels, scope, node, sm));
                        res = node;
                        idx = unpackedNd;
                    }
                }
                else if (idx == 0 && unpackedNd >= 1 && sels.Count >= unpackedNd)
                {
                    bool allBit = true;
                    for (int i = 0; i < unpackedNd; i++)
                    {
                        if (sels[i].Selector is not BitSelectSyntax) { allBit = false; break; }
                    }
                    if (allBit)
                    {
                        for (int i = 0; i < unpackedNd; i++)
                            res = LowerSelectorOn(i == 0 ? baseName : string.Empty, res, sels[i], locSyn, scope, parent, sm);
                        idx = unpackedNd;
                    }
                }
            }
            var declType = baseName.Length > 0 ? scope.LookupDeclType(baseName) : null;
            var multiPdims = declType?.PackedDims is { Length: >= 2 } dtPdims
                ? dtPdims
                : (basePdims is { Length: >= 2 } ? basePdims : valueAxes);
            bool[]? packedLevelSigned = declType?.PackedLevelSigned ??
                (baseMemberTs is not null ? packedSignsByTs.GetValueOrDefault(baseMemberTs) : baseSigns);
            bool isTwoState = declType?.IsTwoState ?? baseMemberTs?.ObjectType == UhdmObjectType.BitTypespec;
            if (idx == unpackedNd && multiPdims is { } pdims)
            {
                    int pdimIdx = 0;
                    while (pdimIdx < pdims.Length && idx < sels.Count &&
                           (pdimIdx + 1 < pdims.Length || pdims[pdimIdx].Right != 0 || pdims[pdimIdx].Left < pdims[pdimIdx].Right))
                    {
                        long elemW = 1;
                        for (int d = pdimIdx + 1; d < pdims.Length; d++)
                            elemW *= Math.Abs(pdims[d].Left - pdims[d].Right) + 1;
                        long l0 = pdims[pdimIdx].Left, r0 = pdims[pdimIdx].Right;
                        if (sels[idx].Selector is RangeSelectSyntax rs0)
                        {
                            long Norm(long iv) => l0 >= r0 ? (iv - r0) : (r0 - iv);
                            (long LoIdx, long HiIdx)? bounds = null;
                            if (EvalConstIndex(rs0.Left, scope) is long lv && EvalConst(rs0.Right, scope) is long rv)
                            {
                                if (rs0.Kind == SyntaxKind.SimpleRangeSelect)
                                {
                                    long a = Norm(lv), b = Norm(rv);
                                    bounds = (Math.Min(a, b), Math.Max(a, b));
                                }
                                else if (rs0.Kind == SyntaxKind.AscendingRangeSelect && rv > 0)
                                {
                                    long a = Norm(lv), b = Norm(lv + rv - 1);
                                    bounds = (Math.Min(a, b), Math.Max(a, b));
                                }
                                else if (rs0.Kind == SyntaxKind.DescendingRangeSelect && rv > 0)
                                {
                                    long a = Norm(lv), b = Norm(lv - rv + 1);
                                    bounds = (Math.Min(a, b), Math.Max(a, b));
                                }
                            }
                            if (bounds is var (loIdx, hiIdx))
                            {
                                if (hiIdx < 0 || loIdx > Math.Abs(l0 - r0)) (loIdx, hiIdx) = (loIdx - hiIdx - 1, -1); // all of it is outside
                                long lo = loIdx * elemW;
                                long hi = (hiIdx + 1) * elemW - 1;
                                var ps = db.Create(UhdmObjectType.PartSelect);
                                ps.Parent = parent;
                                SetLoc(ps, locSyn, sm);
                                if (idx == 0) ps.SetString("VpiName", baseName);
                                if (res is not null) ps.SetRef("Actual_group", res);
                                ps.SetBool("VpiConstantSelect", true);
                                var lc = MakeUIntConst(hi, isSigned: hi < 0); lc.Parent = ps;
                                var rc = MakeUIntConst(lo, isSigned: lo < 0); rc.Parent = ps;
                                ps.SetRef("Left_range", lc);
                                ps.SetRef("Right_range", rc);
                                res = ps;
                                idx++;
                            }
                            else if (rs0.Kind is SyntaxKind.AscendingRangeSelect or SyntaxKind.DescendingRangeSelect &&
                                     EvalConst(rs0.Right, scope) is long count && count > 0)
                            {
                                var ips = db.Create(UhdmObjectType.IndexedPartSelect);
                                ips.Parent = parent;
                                SetLoc(ips, locSyn, sm);
                                if (idx == 0) ips.SetString("VpiName", baseName);
                                if (res is not null) ips.SetRef("Actual_group", res);
                                bool isPos = (l0 >= r0)
                                    ? (rs0.Kind == SyntaxKind.AscendingRangeSelect)
                                    : (rs0.Kind == SyntaxKind.DescendingRangeSelect);
                                ips.SetInt("VpiIndexedPartSelectType", isPos ? UhdmVpi.VpiPosIndexed : UhdmVpi.VpiNegIndexed);
                                var idxExpr = LowerExpr(rs0.Left, scope, ips, sm);
                                if ((l0 < r0 || r0 != 0 || elemW != 1) && idxExpr.ObjectType != UhdmObjectType.Constant)
                                    idxExpr = WrapSelfDetermined(idxExpr, ips);
                                if (l0 < r0)
                                {
                                    var sub = db.Create(UhdmObjectType.Operation);
                                    sub.Parent = ips;
                                    sub.SetInt("VpiOpType", UhdmVpi.VpiSubOp);
                                    idxExpr.Parent = sub;
                                    var r0c = MakeUIntConst(r0, 32, true); r0c.Parent = sub;
                                    sub.AddListRef("Operands", r0c);
                                    sub.AddListRef("Operands", idxExpr);
                                    idxExpr = sub;
                                }
                                else if (r0 != 0)
                                {
                                    var sub = db.Create(UhdmObjectType.Operation);
                                    sub.Parent = ips;
                                    sub.SetInt("VpiOpType", UhdmVpi.VpiSubOp);
                                    idxExpr.Parent = sub;
                                    var r0c = MakeUIntConst(r0, 32, true); r0c.Parent = sub;
                                    sub.AddListRef("Operands", idxExpr);
                                    sub.AddListRef("Operands", r0c);
                                    idxExpr = sub;
                                }
                                if (elemW != 1)
                                {
                                    var mul = db.Create(UhdmObjectType.Operation);
                                    mul.Parent = ips;
                                    mul.SetInt("VpiOpType", UhdmVpi.VpiMultOp);
                                    idxExpr.Parent = mul;
                                    mul.AddListRef("Operands", idxExpr);
                                    var ew = MakeUIntConst(elemW, 32, true); ew.Parent = mul;
                                    mul.AddListRef("Operands", ew);
                                    idxExpr = mul;
                                }
                                if (!isPos && elemW > 1)
                                {
                                    var add = db.Create(UhdmObjectType.Operation);
                                    add.Parent = ips;
                                    add.SetInt("VpiOpType", UhdmVpi.VpiAddOp);
                                    idxExpr.Parent = add;
                                    add.AddListRef("Operands", idxExpr);
                                    var eo = MakeUIntConst(elemW - 1, 32, true); eo.Parent = add;
                                    add.AddListRef("Operands", eo);
                                    idxExpr = add;
                                }
                                ips.SetRef("Base_expr", idxExpr);
                                var wc = MakeUIntConst(count * elemW); wc.Parent = ips;
                                ips.SetRef("Width_expr", wc);
                                res = ips;
                                idx++;
                            }
                            break;
                        }
                        if (sels[idx].Selector is not BitSelectSyntax bs0)
                            break;
                        if (EvalConstIndex(bs0.Expr, scope) is long iv)
                        {
                            long idxFromLsb = l0 >= r0 ? (iv - r0) : (r0 - iv);
                            if (idxFromLsb > Math.Abs(l0 - r0)) idxFromLsb = -1; // outside, like any index below 0
                            idxFromLsb = Math.Max(idxFromLsb, -1);
                            long lo = idxFromLsb * elemW;
                            long hi = lo + elemW - 1;
                            var ps = db.Create(UhdmObjectType.PartSelect);
                            ps.Parent = parent;
                            SetLoc(ps, locSyn, sm);
                            if (idx == 0) ps.SetString("VpiName", baseName);
                            if (res is not null) ps.SetRef("Actual_group", res);
                            ps.SetBool("VpiConstantSelect", true);
                            var lc = MakeUIntConst(hi, isSigned: hi < 0); lc.Parent = ps;
                            var rc = MakeUIntConst(lo, isSigned: lo < 0); rc.Parent = ps;
                            ps.SetRef("Left_range", lc);
                            ps.SetRef("Right_range", rc);
                            res = ps;
                        }
                        else
                        {
                            var ips = db.Create(UhdmObjectType.IndexedPartSelect);
                            ips.Parent = parent;
                            SetLoc(ips, locSyn, sm);
                            if (idx == 0) ips.SetString("VpiName", baseName);
                            if (res is not null) ips.SetRef("Actual_group", res);
                            ips.SetInt("VpiIndexedPartSelectType", UhdmVpi.VpiPosIndexed);
                            var idxExpr = LowerExpr(bs0.Expr, scope, ips, sm);
                            if ((l0 < r0 || r0 != 0 || elemW != 1) && idxExpr.ObjectType != UhdmObjectType.Constant)
                                idxExpr = WrapSelfDetermined(idxExpr, ips);
                            if (l0 < r0)
                            {
                                var sub = db.Create(UhdmObjectType.Operation);
                                sub.Parent = ips;
                                sub.SetInt("VpiOpType", UhdmVpi.VpiSubOp);
                                idxExpr.Parent = sub;
                                var r0c = MakeUIntConst(r0, 32, true); r0c.Parent = sub;
                                sub.AddListRef("Operands", r0c);
                                sub.AddListRef("Operands", idxExpr);
                                idxExpr = sub;
                            }
                            else if (r0 != 0)
                            {
                                var sub = db.Create(UhdmObjectType.Operation);
                                sub.Parent = ips;
                                sub.SetInt("VpiOpType", UhdmVpi.VpiSubOp);
                                idxExpr.Parent = sub;
                                var r0c = MakeUIntConst(r0, 32, true); r0c.Parent = sub;
                                sub.AddListRef("Operands", idxExpr);
                                sub.AddListRef("Operands", r0c);
                                idxExpr = sub;
                            }
                            if (elemW != 1)
                            {
                                var mul = db.Create(UhdmObjectType.Operation);
                                mul.Parent = ips;
                                mul.SetInt("VpiOpType", UhdmVpi.VpiMultOp);
                                idxExpr.Parent = mul;
                                mul.AddListRef("Operands", idxExpr);
                                var ew = MakeUIntConst(elemW, 32, true); ew.Parent = mul;
                                mul.AddListRef("Operands", ew);
                                idxExpr = mul;
                            }
                            ips.SetRef("Base_expr", idxExpr);
                            var wc = MakeUIntConst(elemW); wc.Parent = ips;
                            ips.SetRef("Width_expr", wc);
                            res = ips;
                        }
                        idx++;
                        pdimIdx++;
                    }
                    if (idx == sels.Count && pdimIdx > 0 && idx > 0 && sels[idx - 1].Selector is BitSelectSyntax &&
                        packedLevelSigned is not null && pdimIdx < packedLevelSigned.Length && packedLevelSigned[pdimIdx] &&
                        res is { ObjectType: UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect })
                    {
                        // Selects have no VpiSigned field in UHDM. Carry the sign on a
                        // typespec, using the same marker as a packed member select.
                        long levelW = 1;
                        for (int d = pdimIdx; d < pdims.Length; d++)
                            levelW *= Math.Abs(pdims[d].Left - pdims[d].Right) + 1;
                        res.SetBool("VpiStructMember", true);
                        res.SetRef("Typespec", WrapRefTypespec(
                            MakeVecType(levelW, isSigned: true, isTwoState, res).Typespec!, res));
                    }
                    if (idx == sels.Count && pdimIdx > 0 && idx > 0 && sels[idx - 1].Selector is BitSelectSyntax &&
                        res is { ObjectType: UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect } &&
                        PackedElementEnum(baseActual, pdimIdx) is { } labels)
                        res.SetRef("Typespec", WrapRefTypespec(labels, res)); // %p prints the label of the element
                }
            for (; idx < sels.Count; idx++)
            {
                // A slice of a row, as in a[i][3:2].
                if (options.FlattenMultidimArrays && idx > 0 && idx < unpackedNd && sels[idx].Selector is RangeSelectSyntax &&
                    res is { ObjectType: UhdmObjectType.BitSelect } && sels.Take(idx).All(s => s.Selector is BitSelectSyntax))
                    res.SetString("VpiDecompile", $"vfe.subarray:{idx}");
                res = LowerSelectorOn(idx == 0 ? baseName : string.Empty, res, sels[idx], locSyn, scope, parent, sm);
            }
            if (options.FlattenMultidimArrays && unpackedNd >= 2 && sels.Count > 0 && sels.Count < unpackedNd &&
                res is { ObjectType: UhdmObjectType.BitSelect } &&
                sels.All(s => s.Selector is BitSelectSyntax))
            {
                res.SetString("VpiDecompile", $"vfe.subarray:{sels.Count}");
            }
            return res ?? MakeRefObj(baseName, null, parent);
        }

        private UhdmNode LowerSelectorOn(string baseName, UhdmNode? baseActual, ElementSelectSyntax? select,
            SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (select?.Selector is null) return MakeRefObj(baseName, baseActual, parent);
            if (select.Selector is BitSelectSyntax bs)
            {
                var node = db.Create(UhdmObjectType.BitSelect);
                node.Parent = parent;
                SetLoc(node, locSyn, sm);
                node.SetString("VpiName", baseName);
                if (baseActual is not null) node.SetRef("Actual_group", baseActual);
                // The selected value inherits the element type, never the
                // index domain (which may be another enum of the same size).
                if (baseActual?.ObjectType==UhdmObjectType.ArrayVar &&
                    baseActual.GetFieldInt("VpiArrayType")==UhdmVpi.VpiAssocArray &&
                    UnwrapRefTypespec(baseActual.GetFieldRef("Typespec")) is { } map &&
                    UnwrapRefTypespec(map.GetFieldRef("Elem_typespec")) is {ObjectType:UhdmObjectType.EnumTypespec} element)
                    node.SetRef("Typespec",WrapRefTypespec(element,node));
                // A class path may resolve to a wildcard or a wide associative
                // key only in the reader. Keep its self-determined width. A
                // fixed slot still uses the normalized decimal storage index
                // expected by the joint randomization path matcher.
                // A string key of an inner dimension is text, not its character codes.
                bool mapOrPath=baseActual?.ObjectType==UhdmObjectType.HierPath ||
                    baseActual?.ObjectType==UhdmObjectType.BitSelect && bs.Expr.Kind==SyntaxKind.StringLiteralExpression ||
                    baseActual?.ObjectType==UhdmObjectType.ArrayVar &&
                    baseActual.GetFieldInt("VpiArrayType")==UhdmVpi.VpiAssocArray;
                var index=mapOrPath || EvalConstIndex(bs.Expr,scope) is not long iv
                    ? MapIndex(baseActual,bs.Expr,scope,node,sm) : MakeUIntConst(iv,isSigned:iv<0);
                index.Parent=node;
                node.SetRef("VpiIndex",index);
                return node;
            }
            if (select.Selector is RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } rs)
            {
                var node = db.Create(UhdmObjectType.PartSelect);
                node.Parent = parent;
                SetLoc(node, locSyn, sm);
                node.SetString("VpiName", baseName);
                if (baseActual is not null) node.SetRef("Actual_group", baseActual);
                if (baseActual?.ObjectType == UhdmObjectType.ArrayVar &&
                    baseActual.GetFieldInt("VpiArrayType") == UhdmVpi.VpiQueueArray)
                {
                    // Unlike a packed part-select, both endpoints may be
                    // dynamic. Keep their signed type for clipping at runtime.
                    node.SetBool("VpiConstantSelect", EvalConst(rs.Left, scope) != null && EvalConst(rs.Right, scope) != null);
                    node.SetRef("Left_range", LowerExpr(rs.Left, scope, node, sm));
                    node.SetRef("Right_range", LowerExpr(rs.Right, scope, node, sm));
                    return node;
                }
                node.SetBool("VpiConstantSelect", true);
                node.SetRef("Left_range", EvalConst(rs.Left, scope) is long lv ? MakeUIntConst(lv, isSigned: lv < 0) : LowerExpr(rs.Left, scope, node, sm));
                node.SetRef("Right_range", EvalConst(rs.Right, scope) is long rv ? MakeUIntConst(rv, isSigned: rv < 0) : LowerExpr(rs.Right, scope, node, sm));
                return node;
            }
            if (select.Selector is RangeSelectSyntax { Kind: SyntaxKind.AscendingRangeSelect or SyntaxKind.DescendingRangeSelect } irs)
            {
                var node = db.Create(UhdmObjectType.IndexedPartSelect);
                node.Parent = parent;
                SetLoc(node, locSyn, sm);
                node.SetString("VpiName", baseName);
                if (baseActual is not null) node.SetRef("Actual_group", baseActual);
                node.SetInt("VpiIndexedPartSelectType", irs.Kind == SyntaxKind.AscendingRangeSelect ? UhdmVpi.VpiPosIndexed : UhdmVpi.VpiNegIndexed);
                if (EvalConstIndex(irs.Left, scope) is long bvBase)
                {
                    node.SetBool("VpiConstantSelect", true);
                    node.SetRef("Base_expr", MakeUIntConst(bvBase, isSigned: bvBase < 0));
                }
                else
                {
                    node.SetRef("Base_expr", LowerExpr(irs.Left, scope, node, sm));
                }
                node.SetRef("Width_expr", EvalConst(irs.Right, scope) is long wv ? MakeUIntConst(wv) : LowerExpr(irs.Right, scope, node, sm));
                return node;
            }
            return MakeRefObj(baseName, baseActual, parent);
        }

        private UhdmNode BuildHierPath(List<string> parts, SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (parts[0].StartsWith("$root.", StringComparison.Ordinal)) parts = ["$root", parts[0]["$root.".Length..], .. parts.Skip(1)];
            var hp = db.Create(UhdmObjectType.HierPath);
            hp.Parent = parent;
            SetLoc(hp, locSyn, sm);
            // A named modport member is a view of storage, not a nested
            // instance. Never collapse explicit aliases or unrelated paths.
            if (parts.Count==3 && scope.LookupBinding(parts[0]) is { Instance: { } receiver } binding &&
                interfaces.TryGetValue(binding.Type,out var definition) &&
                InterfaceHasModport(definition,parts[1]))
            {
                var named=definition.Syntax.Members.Items.OfType<ModportDeclarationSyntax>()
                    .SelectMany(m=>m.Items.Nodes).Where(m=>m.Name.ValueText==parts[1])
                    .SelectMany(m=>m.Ports.Ports.Nodes).OfType<ModportSimplePortListSyntax>()
                    .SelectMany(p=>p.Ports.Nodes).OfType<ModportNamedPortSyntax>();
                if (receiver.Decls.ContainsKey(parts[2]) && named.Any(p=>p.Name.ValueText==parts[2]))
                    parts=[parts[0],parts[2]];
                else
                    AddError($"VFE_MODPORT_MEMBER {hp.File}:{hp.LineNo} unresolved named member {string.Join('.',parts)}");
            }
            hp.SetString("VpiName", string.Join('.', parts));
            if (parts.Count > 0)
            {
                var rootDecl = scope.LookupDecl(parts[0]);
                hp.AddListRef("Path_elems", MakeRefObj(parts[0], rootDecl, hp));
                var curTs = UnwrapRefTypespec(scope.LookupDeclType(parts[0])?.Typespec);
                for (int i = 1; i < parts.Count; i++)
                {
                    curTs = UnwrapRefTypespec(curTs);
                    UhdmNode? memberActual = null;
                    if (rootDecl?.ObjectType == UhdmObjectType.ClockingBlock && i == 1)
                    {
                        foreach (var cio in rootDecl.GetFieldList("Clocking_io_decls"))
                        {
                            if (cio.Name == parts[1])
                            {
                                memberActual = cio;
                                break;
                            }
                        }
                    }
                    else if (curTs is not null && curTs.VpiType is UhdmVpi.VpiStructTypespec or UhdmVpi.VpiUnionTypespec)
                    {
                        foreach (var tm in curTs.Many(UhdmVpi.VpiTypespecMember))
                        {
                            if (tm.Name == parts[i])
                            {
                                memberActual = tm;
                                curTs = tm.One(UhdmVpi.VpiTypespec)?.One(UhdmVpi.VpiActual);
                                break;
                            }
                        }
                    }
                    else if (curTs is not null && curTs.ObjectType == UhdmObjectType.ClassTypespec)
                    {
                        var clsDef = curTs.One(UhdmVpi.VpiClassDefn);
                        if (clsDef is not null)
                        {
                            foreach (var fv in clsDef.GetFieldList("Variables"))
                            {
                                if (fv.Name == parts[i])
                                {
                                    memberActual = fv;
                                    curTs = fv.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec");
                                    break;
                                }
                            }
                        }
                    }
                    hp.AddListRef("Path_elems", MakeRefObj(parts[i], memberActual, hp));
                }
            }
            return hp;
        }

        private UhdmNode LowerVectorLiteral(IntegerVectorExpressionSyntax vec, UhdmNode parent, SourceManager sm)
        {
            var c = db.Create(UhdmObjectType.Constant);
            c.Parent = parent;
            SetLoc(c, vec, sm);
            long width = UnsizedVectorLiteralWidth(vec);
            c.SetInt("VpiSize", width);

            // The radix alone cannot communicate a signed exponent or
            // determine extension at a wider arithmetic use site.
            if (vec.Base.RawText.IndexOfAny(['s','S'])>=0)
            {
                var signedType=db.Create(UhdmObjectType.LogicTypespec);
                signedType.Parent=c;
                signedType.SetBool("VpiSigned",true);
                signedType.AddListRef("Ranges",MakeRange(width-1,0,signedType));
                c.SetRef("Typespec",WrapRefTypespec(signedType,c));
            }
            char fmt = 'd';
            foreach (char ch in vec.Base.RawText)
            {
                char lc = char.ToLowerInvariant(ch);
                if (lc is 'b' or 'o' or 'd' or 'h') fmt = lc;
            }
            string clean = vec.Value.RawText.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
            if (fmt == 'b') { c.SetInt("VpiConstType", UhdmVpi.VpiBinaryConst); c.SetString("VpiValue", "BIN:" + clean); }
            else if (fmt == 'h') { c.SetInt("VpiConstType", UhdmVpi.VpiHexConst); c.SetString("VpiValue", "HEX:" + clean); }
            else if (fmt == 'o') { c.SetInt("VpiConstType", UhdmVpi.VpiOctConst); c.SetString("VpiValue", "OCT:" + clean); }
            else { c.SetInt("VpiConstType", UhdmVpi.VpiDecConst); c.SetString("VpiValue", "DEC:" + clean); }
            c.SetString("VpiDecompile", vec.Size.RawText + vec.Base.RawText + vec.Value.RawText);
            return c;
        }

        private static long UnaryVpiOp(SyntaxKind k) => k switch
        {
            SyntaxKind.UnaryPlusExpression => UhdmVpi.VpiPlusOp,
            SyntaxKind.UnaryMinusExpression => UhdmVpi.VpiMinusOp,
            SyntaxKind.UnaryLogicalNotExpression => UhdmVpi.VpiNotOp,
            SyntaxKind.UnaryBitwiseNotExpression => UhdmVpi.VpiBitNegOp,
            SyntaxKind.UnaryBitwiseAndExpression => UhdmVpi.VpiUnaryAndOp,
            SyntaxKind.UnaryBitwiseNandExpression => UhdmVpi.VpiUnaryNandOp,
            SyntaxKind.UnaryBitwiseOrExpression => UhdmVpi.VpiUnaryOrOp,
            SyntaxKind.UnaryBitwiseNorExpression => UhdmVpi.VpiUnaryNorOp,
            SyntaxKind.UnaryBitwiseXorExpression => UhdmVpi.VpiUnaryXorOp,
            SyntaxKind.UnaryBitwiseXnorExpression => UhdmVpi.VpiUnaryXNorOp,
            _ => 0,
        };

        private static long BinaryVpiOp(SyntaxKind k) => k switch
        {
            SyntaxKind.AddExpression => UhdmVpi.VpiAddOp,
            SyntaxKind.SubtractExpression => UhdmVpi.VpiSubOp,
            SyntaxKind.MultiplyExpression => UhdmVpi.VpiMultOp,
            SyntaxKind.DivideExpression => UhdmVpi.VpiDivOp,
            SyntaxKind.ModExpression => UhdmVpi.VpiModOp,
            SyntaxKind.PowerExpression => UhdmVpi.VpiPowerOp,
            SyntaxKind.BinaryAndExpression => UhdmVpi.VpiBitAndOp,
            SyntaxKind.BinaryOrExpression => UhdmVpi.VpiBitOrOp,
            SyntaxKind.BinaryXorExpression => UhdmVpi.VpiBitXorOp,
            SyntaxKind.BinaryXnorExpression => UhdmVpi.VpiBitXNorOp,
            SyntaxKind.LogicalAndExpression => UhdmVpi.VpiLogAndOp,
            SyntaxKind.LogicalOrExpression => UhdmVpi.VpiLogOrOp,
            SyntaxKind.LogicalImplicationExpression => UhdmVpi.VpiImplyOp,
            SyntaxKind.LogicalEquivalenceExpression => UhdmVpi.VpiIffOp,
            SyntaxKind.EqualityExpression => UhdmVpi.VpiEqOp,
            SyntaxKind.InequalityExpression => UhdmVpi.VpiNeqOp,
            SyntaxKind.CaseEqualityExpression => UhdmVpi.VpiCaseEqOp,
            SyntaxKind.CaseInequalityExpression => UhdmVpi.VpiCaseNeqOp,
            SyntaxKind.WildcardEqualityExpression => UhdmVpi.VpiWildEqOp,
            SyntaxKind.WildcardInequalityExpression => UhdmVpi.VpiWildNeqOp,
            SyntaxKind.LessThanExpression => UhdmVpi.VpiLtOp,
            SyntaxKind.LessThanEqualExpression => UhdmVpi.VpiLeOp,
            SyntaxKind.GreaterThanExpression => UhdmVpi.VpiGtOp,
            SyntaxKind.GreaterThanEqualExpression => UhdmVpi.VpiGeOp,
            SyntaxKind.LogicalShiftLeftExpression => UhdmVpi.VpiLShiftOp,
            SyntaxKind.LogicalShiftRightExpression => UhdmVpi.VpiRShiftOp,
            SyntaxKind.ArithmeticShiftLeftExpression => UhdmVpi.VpiArithLShiftOp,
            SyntaxKind.ArithmeticShiftRightExpression => UhdmVpi.VpiArithRShiftOp,
            _ => 0,
        };

        private static bool IsPositionalOptionalSysCall(string fn) =>
            fn is "$past" or "$fread" or "$readmemh" or "$readmemb" or "$writememh" or "$writememb";

        private static bool IsDisplayTask(string fn) =>
            fn.TrimEnd('b', 'o', 'h') is "$display" or "$write" or "$fdisplay" or "$fwrite" or "$strobe" or "$fstrobe" or "$monitor" or "$fmonitor" or "$swrite";

        private UhdmNode WrapSelfDetermined(UhdmNode expr, UhdmNode parent)
        {
            var cast = db.Create(UhdmObjectType.Operation);
            cast.Parent = parent;
            cast.SetInt("VpiOpType", UhdmVpi.VpiCastOp);
            expr.Parent = cast;
            cast.AddListRef("Operands", expr);
            return cast;
        }
    }
}
