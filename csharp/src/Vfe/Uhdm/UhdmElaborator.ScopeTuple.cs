using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Keep a scope draw distinct from object.randomize(). A bare call
        // inside a class is an implicit method, including inherited methods.
        private UhdmNode? ScopeTuple(InvocationExpressionSyntax inv, ConstraintBlockSyntax? body,
            ScopeContext scope,UhdmNode owner,SourceManager sm,bool task)
        {
            if (inv.Arguments==null || inv.Attributes.Count!=0) return null;
            if (body==null && !(inv.Left is ScopedNameSyntax s && s.Separator.Kind==TokenKind.DoubleColon &&
                ExtractNameText(s.Left)=="std" && ExtractNameText(s.Right)=="randomize") &&
                !(inv.Left is IdentifierNameSyntax id && id.Identifier.ValueText=="randomize" &&
                  !InClass(scope) && scope.LookupDecl("randomize")==null &&
                  scope.LookupFunction("randomize")==null && scope.LookupFuncDecl("randomize")==null)) return null;

            // Empty scope draws have neither a target nor an implicit
            // receiver. Keep the empty argument list distinct from a
            // damaged nonempty graph, and never discard a with clause.
            if (inv.Arguments.Parameters.Count==0)
            {
                if (body!=null) return null;
                var empty=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
                empty.Parent=owner;
                SetLoc(empty,inv,sm);
                empty.SetString("VpiName","vfe.std.empty.1");
                return empty;
            }

            // One-dimensional fixed array selects must retain their index,
            // including the identity of the loop variable in a foreach.
            static bool Split(ExpressionSyntax e,out string name,out ExpressionSyntax? index)
            {
                name="";
                index=null;
                if (e is IdentifierSelectNameSyntax select && select.Selectors.Count==1 &&
                    select.Selectors[0].Selector is BitSelectSyntax bit)
                {
                    name=select.Identifier.ValueText;
                    index=bit.Expr;
                }
                else if (e is ElementSelectExpressionSyntax {Left:IdentifierNameSyntax root} el &&
                         el.Select.Selector is BitSelectSyntax sub)
                {
                    name=root.Identifier.ValueText;
                    index=sub.Expr;
                }
                return index?.Kind is SyntaxKind.IdentifierName or SyntaxKind.IntegerLiteralExpression;
            }
            string? Key(ExpressionSyntax expr, bool writable)
            {
                List<string> parts=[];
                string suffix="";
                if (Split(expr,out var name,out var sub))
                {
                    if (scope.LookupDecl(name)?.ObjectType!=UhdmObjectType.ArrayVar) return null;
                    parts.Add(name);
                    suffix="["+(sub is IdentifierNameSyntax ix ? ix.Identifier.ValueText :
                        ((LiteralExpressionSyntax)sub!).Literal.RawText)+"]";
                }
                else if (!CollectDottedParts(expr,parts) || parts.Count==0) return null;
                var root=scope.LookupDecl(parts[0]);
                if (root==null || (writable && root.GetFieldBool("VpiConstantVariable"))) return null;
                return string.Join(".",parts)+suffix;
            }
            List<ExpressionSyntax> args=[];
            HashSet<string> targets=[];
            foreach (var arg in inv.Arguments.Parameters.Nodes)
            {
                // SeparatedSyntaxList.Count includes comma tokens. Bound the
                // actual destinations consumed by both native draw paths.
                if (args.Count==8)
                {
                    var bad=db.Create(task ? UhdmObjectType.UnsupportedStmt : UhdmObjectType.UnsupportedExpr);
                    bad.Parent=owner;
                    SetLoc(bad,inv,sm);
                    AddError($"VFE_UNSUPPORTED_SCOPE_RANDOMIZE {bad.File}:{bad.LineNo} more than eight scope targets");
                    return bad;
                }
                if (arg is not OrderedArgumentSyntax a || UnwrapPropExpr(a.Expr) is not { } value ||
                    Key(value,true) is not { } key || !targets.Add(key)) return null;
                args.Add(value);
            }
            // Reuse the array interval union for a scalar, retaining its
            // declaration so a mixed comparison cannot bind a namesake.
            if (body!=null && args.Count==1 && args[0] is IdentifierNameSyntax scalar &&
                scope.LookupDecl(scalar.Identifier.ValueText) is { } decl && decl.ObjectType!=UhdmObjectType.ArrayVar &&
                body.Items.Items.Any(t=>t is ExpressionConstraintSyntax { Expr:InsideExpressionSyntax inside } &&
                    (body.Items.Count>1 || inside.Ranges.ValueRanges.FirstNode is not ValueRangeExpressionSyntax ||
                     inside.Ranges.ValueRanges.Nodes.Skip(1).Any())))
            {
                List<SequenceClause> clauses=[];
                foreach (var row in body.Items.Items)
                {
                    if (row is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty) return null;
                    var clause=term.Expr switch
                    {
                        InsideExpressionSyntax set=>SequenceInside(set,null,null),
                        BinaryExpressionSyntax b when DecimalArgument(b.Right)!=null=>SequenceRelation(b,null,null,scalarLiteral:true),
                        _=>null
                    };
                    if (clause==null || clause.Left.Kind!="" || clause.Left.Field!=scalar.Identifier.ValueText ||
                        clause.Right!=null || clause.Typed!=null) return null;
                    clauses.Add(clause);
                }
                var draw=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
                draw.Parent=owner;
                SetLoc(draw,inv,sm);
                draw.SetString("VpiName","vfe.std.randomize.1");
                draw.SetRef("Prefix",LowerExpr(scalar,scope,draw,sm));
                draw.SetRef("With",EmitSequence(body,draw,sm,clauses,decl));
                return draw;
            }
            var loop=body?.Items.Count==1 ? body.Items[0] as LoopConstraintSyntax : null;
            var iterator=loop?.LoopList.LoopVariables.FirstNode as IdentifierNameSyntax;
            if (loop!=null)
            {
                if (args.Count!=1 || args[0] is not IdentifierNameSyntax arr ||
                    scope.LookupDecl(arr.Identifier.ValueText)?.ObjectType!=UhdmObjectType.ArrayVar ||
                    loop.LoopList.ArrayName is not IdentifierNameSyntax other ||
                    arr.Identifier.ValueText!=other.Identifier.ValueText || iterator==null ||
                    loop.LoopList.LoopVariables.Count!=1 || iterator.Identifier.ValueText==arr.Identifier.ValueText) return null;
                targets.Clear();
                targets.Add(arr.Identifier.ValueText+"["+iterator.Identifier.ValueText+"]");
            }
            var items=loop?.Constraints ?? body;
            List<BinaryExpressionSyntax> terms=[];
            if (items!=null)
            {
                IEnumerable<ConstraintItemSyntax> rows=items is ConstraintBlockSyntax set ? set.Items.Items : [items];
                foreach (var term in rows)
                {
                    if (term is not ExpressionConstraintSyntax {Expr: BinaryExpressionSyntax b} rule ||
                        !rule.Soft.IsEmpty || b.Attributes.Count!=0 ||
                        b.Kind is not (SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression or
                            SyntaxKind.LessThanEqualExpression or SyntaxKind.GreaterThanEqualExpression or SyntaxKind.EqualityExpression) ||
                        Key(b.Left,false) is not { } key || !targets.Contains(key)) return null;
                    if (b.Right is IntegerVectorExpressionSyntax vec)
                    {
                        if (vec.Size.IsEmpty || !vec.Base.RawText.Equals("'d",StringComparison.OrdinalIgnoreCase) ||
                            !ulong.TryParse(vec.Value.RawText.Replace("_",""),out _)) return null;
                    }
                    else if (loop!=null) return null;
                    else if (b.Right is CastExpressionSyntax cast)
                    {
                        if (DecimalArgument(cast.Left) is not >0 || Key(cast.Right.Expression,false) is not { } k ||
                            !targets.Contains(k)) return null;
                    }
                    else if (Key(b.Right,false)==null && DecimalArgument(b.Right)==null &&
                             !(b.Right is IdentifierNameSyntax param && scope.LookupParam(param.Identifier.ValueText)!=null))
                        return null;
                    terms.Add(b);
                }
                if (terms.Count==0) return null;
            }
            bool fixedRange=loop!=null || (args.Count==1 && Split(args[0],out _,out _) &&
                terms.Count!=0 && terms.All(t=>t.Right is IntegerVectorExpressionSyntax));
            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            SetLoc(call,inv,sm);
            // Unrestricted draws over a whole queue or dynamic array
            // still replace its existing elements transactionally.
            bool whole=body==null && args.Count==1 && args[0] is IdentifierNameSyntax wholeName &&
                scope.LookupDecl(wholeName.Identifier.ValueText) is { ObjectType:UhdmObjectType.ArrayVar } wholeArray &&
                wholeArray.GetFieldInt("VpiArrayType") is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray;
            call.SetString("VpiName",whole ? "vfe.std.randomize.1" : body==null ? "vfe.std.free.1" :
                fixedRange ? "vfe.std.fixed.1" : "vfe.std.joint.2");
            call.SetRef("Prefix",LowerExpr(args[0],scope,call,sm));
            foreach (var arg in args.Skip(1)) call.AddListRef("Tf_call_args",LowerExpr(arg,scope,call,sm));
            if (body==null) return call;
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=call;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            call.SetRef("With",block);
            var parent=block;
            if (loop!=null)
            {
                parent=db.Create(UhdmObjectType.ConstrForeach);
                parent.Parent=block;
                SetLoc(parent,loop,sm);
                parent.SetRef("Variable",LowerExpr(args[0],scope,parent,sm));
                block.AddListRef("Constraint_items",parent);
                var ix=db.Create(UhdmObjectType.IntVar);
                ix.Parent=parent;
                ix.SetString("VpiName",iterator!.Identifier.ValueText);
                ix.SetInt("VpiSize",32);
                ix.SetBool("VpiSigned",true);
                parent.AddListRef("VpiLoopVars",ix);
                scope=new ScopeContext { ScopeNode=parent,Parent=scope,HierPath=scope.HierPath };
                scope.Decls[ix.Name]=ix;
            }
            foreach (var term in terms)
                parent.AddListRef(loop==null ? "Constraint_items" : "Constraint_exprs",LowerExpr(term,scope,parent,sm));
            return call;
        }
    }
}
