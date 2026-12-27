using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // The index variable that goes with an iterator, for item.index (7.12.4).
        private readonly Dictionary<UhdmNode,UhdmNode> iteratorPositions=new(ReferenceEqualityComparer.Instance);

        // An array method whose with clause is lowered as an ordinary expression, in a scope
        // that declares the iterator. It serves every element type, receiver and expression.
        private UhdmNode? GeneralProjection(ArrayOrRandomizeMethodExpressionSyntax aw,ScopeContext scope,
            UhdmNode owner,SourceManager sm,bool task)
        {
            var invocation=aw.Method as InvocationExpressionSyntax;
            if ((invocation?.Left ?? aw.Method) is not MemberAccessExpressionSyntax method || invocation?.Attributes.Count>0 ||
                aw.Args?.Expressions.Count!=1 || aw.Args.Expressions.FirstNode is not { } predicate) return null;
            var name=method.Name.ValueText;
            if (task ? name is not ("sort" or "rsort") :
                name is not ("find" or "find_index" or "find_first" or "find_last" or "find_first_index" or
                    "find_last_index" or "unique" or "unique_index" or "min" or "max" or
                    "sum" or "product" or "and" or "or" or "xor")) return null;
            string iterator="item";
            if (invocation?.Arguments?.Parameters.Count>0)
            {
                if (invocation.Arguments.Parameters.Count!=1 ||
                    invocation.Arguments.Parameters.FirstNode is not OrderedArgumentSyntax argument ||
                    UnwrapPropExpr(argument.Expr) is not IdentifierNameSyntax symbol) return null;
                iterator=symbol.Identifier.ValueText;
            }
            if (ReceiverElement(method.Left,scope,sm) is not ({ } element,var key,int kind) || element.Typespec==null) return null;
            // Fixed dimensions are kept as one flat block, so an element of several is not a value yet.
            if (kind==UhdmVpi.VpiStaticArray && !(ReceiverRow(method.Left,scope) is { } row && row.GetFieldList("Ranges").Count==1) || kind==UhdmVpi.VpiAssocArray && key==null && name.EndsWith("_index",StringComparison.Ordinal)) return null;

            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            SetLoc(call,aw,sm);
            call.SetString("VpiName",name);
            call.SetRef("Prefix",LowerExpr(method.Left,scope,call,sm));
            var item=CreateVarNode(element,iterator,call);
            item.SetBool("VpiAutomatic",true);
            SetLoc(item,aw,sm);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=item;
            tag.SetString("VpiName","vfe.projection.1");
            item.AddListRef("Attributes",tag);
            var body=new ScopeContext {Parent=scope,HierPath=scope.HierPath,AutomaticLocals=true};
            body.Decls[iterator]=item;
            body.DeclTypes[iterator]=element;
            if (kind!=UhdmVpi.VpiAssocArray || key!=null)
            {
                var position=CreateVarNode(kind==UhdmVpi.VpiAssocArray ? key!.Value : IntType(call),iterator+".index",call);
                position.SetBool("VpiAutomatic",true);
                SetLoc(position,aw,sm);
                iteratorPositions[item]=position;
            }
            var clause=LowerExpr(predicate,body,call,sm);
            call.SetRef("With",clause);
            // The reductions need a value that has the operator (7.12.3).
            if (name is "sum" or "product" or "and" or "or" or "xor" && IsText(clause)) return null;
            return InvalidClause(clause,scope,0) ? null : call;
        }

        // A clause that names something undeclared, or that changes a variable while the method visits the array.
        private bool InvalidClause(UhdmNode? node,ScopeContext scope,int depth)
        {
            if (node==null || depth>64) return false;
            switch (node.ObjectType)
            {
                case UhdmObjectType.Assignment: return true;
                case UhdmObjectType.RefObj:
                    return node.GetFieldRef("Actual_group")==null && node.Name is not ("this" or "super" or "null");
                case UhdmObjectType.HierPath:
                {
                    var path=node.GetFieldList("Path_elems");
                    if (path.Count==0 || path[0].ObjectType==UhdmObjectType.RefObj && InvalidClause(path[0],scope,depth+1)) return path.Count>0;
                    for (int i=1;i<path.Count;i++)
                    {
                        if (path[i].GetFieldRef("Actual_group")!=null) continue;
                        // Only a class known to lack the member proves the name wrong.
                        if (path[i].ObjectType!=UhdmObjectType.RefObj || path[i-1].ObjectType!=UhdmObjectType.RefObj ||
                            path[i-1].GetFieldRef("Actual_group") is not { } holder) return false;
                        if (UnwrapRefTypespec(holder.GetFieldRef("Typespec")) is not { } type) return false;
                        return type.ObjectType switch
                        {
                            UhdmObjectType.ClassTypespec=>type.GetFieldRef("Class_defn") is { } cls && !HasMember(cls,path[i].Name),
                            // Enumerations, strings and arrays have methods. Other integral types have no members.
                            UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec or UhdmObjectType.IntTypespec or
                                UhdmObjectType.IntegerTypespec or UhdmObjectType.ShortIntTypespec or UhdmObjectType.LongIntTypespec or
                                UhdmObjectType.ByteTypespec or UhdmObjectType.BitTypespec or UhdmObjectType.LogicTypespec=>true,
                            _=>false
                        };
                    }
                    return false;
                }
                case UhdmObjectType.Operation:
                    if (node.GetFieldInt("VpiOpType") is UhdmVpi.VpiPreIncOp or UhdmVpi.VpiPreDecOp or UhdmVpi.VpiPostIncOp or
                        UhdmVpi.VpiPostDecOp or UhdmVpi.VpiAssignmentOp || InvalidTextOperand(node)) return true;
                    return node.GetFieldList("Operands").Any(operand=>InvalidClause(operand,scope,depth+1));
                case UhdmObjectType.BitSelect: return InvalidClause(node.GetFieldRef("VpiIndex"),scope,depth+1);
                case UhdmObjectType.MethodFuncCall:
                    // Integral variables have no methods. An iterator's index was replaced before this point.
                    if (node.GetFieldRef("Prefix") is { ObjectType:UhdmObjectType.RefObj } receiver &&
                        receiver.GetFieldRef("Actual_group")?.ObjectType is UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or
                            UhdmObjectType.ShortIntVar or UhdmObjectType.LongIntVar or UhdmObjectType.ByteVar or
                            UhdmObjectType.BitVar or UhdmObjectType.LogicVar) return true;
                    if (node.GetFieldList("Tf_call_args").Count>0 && node.Name is "len" or "toupper" or "tolower" &&
                        IsText(node.GetFieldRef("Prefix"))) return true;
                    return InvalidClause(node.GetFieldRef("Prefix"),scope,depth+1) ||
                        node.GetFieldList("Tf_call_args").Any(argument=>InvalidClause(argument,scope,depth+1));
                case UhdmObjectType.FuncCall or UhdmObjectType.SysFuncCall:
                    if (node.GetFieldRef("Function") is { } function)
                    {
                        var formals=function.GetFieldList("Io_decls");
                        // A static function has no reference arguments (13.5.2).
                        if (node.GetFieldList("Tf_call_args").Count>formals.Count ||
                            !function.GetFieldBool("VpiAutomatic") && formals.Any(formal=>formal.GetFieldInt("VpiDirection")==UhdmVpi.VpiRef)) return true;
                    }
                    return node.GetFieldList("Tf_call_args").Any(argument=>InvalidClause(argument,scope,depth+1));
                default: return false;
            }
        }

        // Whether an expression is certainly a string. A literal also converts to an integral value.
        private static bool IsText(UhdmNode? node) => node?.ObjectType switch
        {
            UhdmObjectType.RefObj=>node.GetFieldRef("Actual_group")?.ObjectType==UhdmObjectType.StringVar,
            UhdmObjectType.MethodFuncCall=>node.Name is "toupper" or "tolower" or "substr" && IsText(node.GetFieldRef("Prefix")),
            _=>false
        };

        // Strings can be compared with strings, concatenated and selected, but not calculated with (6.16).
        private static bool InvalidTextOperand(UhdmNode operation)
        {
            var operands=operation.GetFieldList("Operands");
            if (!operands.Any(IsText)) return false;
            return operation.GetFieldInt("VpiOpType") switch
            {
                UhdmVpi.VpiEqOp or UhdmVpi.VpiNeqOp or UhdmVpi.VpiCaseEqOp or UhdmVpi.VpiCaseNeqOp or
                    UhdmVpi.VpiGtOp or UhdmVpi.VpiGeOp or UhdmVpi.VpiLtOp or UhdmVpi.VpiLeOp=>operands.Any(operand=>
                    operand.ObjectType==UhdmObjectType.Constant && operand.GetFieldInt("VpiConstType")!=UhdmVpi.VpiStringConst ||
                    operand.ObjectType==UhdmObjectType.RefObj && operand.GetFieldRef("Actual_group")?.ObjectType is
                        UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or UhdmObjectType.BitVar or UhdmObjectType.LogicVar or UhdmObjectType.ByteVar),
                UhdmVpi.VpiConditionOp=>IsText(operands[0]),
                UhdmVpi.VpiConcatOp or UhdmVpi.VpiMultiConcatOp or UhdmVpi.VpiInsideOp or UhdmVpi.VpiListOp or
                    UhdmVpi.VpiStreamLROp or UhdmVpi.VpiStreamRLOp or UhdmVpi.VpiCastOp=>false,
                _=>true
            };
        }

        private static bool HasMember(UhdmNode? cls,string name)
        {
            for (int hop=0;hop<MaxBaseClasses && cls!=null;hop++,cls=BaseClass(cls))
                if (cls.GetFieldList("Variables").Concat(cls.GetFieldList("Task_funcs")).Concat(cls.GetFieldList("Parameters"))
                    .Any(member=>member.Name==name)) return true;
            return false;
        }

        // The declaration of the array that a receiver names, if the indexes after the name leave one dimension.
        private UhdmNode? ReceiverRow(ExpressionSyntax receiver,ScopeContext scope)
        {
            var array=ReceiverStep(receiver,scope).Declaration;
            int left=SelectCount(receiver);
            if (left==0 || array?.ObjectType!=UhdmObjectType.ArrayVar) return array;
            // The declaration holds its fixed dimensions as one, and the scope has the shape.
            var members=array.Parent is { } owner ? classEnvironments.GetValueOrDefault(owner) : null;
            return array.GetFieldInt("VpiArrayType") is 0 or UhdmVpi.VpiStaticArray &&
                (PackageShape(receiver) ?? (members ?? scope).LookupArrayDims(array.Name)) is { } shape && shape.Dims.Length==left+1 ? array : null;

            ArrayDimInfo? PackageShape(ExpressionSyntax name)
            {
                while (StripParens(name) is ElementSelectExpressionSyntax select) name=select.Left;
                return StripParens(name) is ScopedNameSyntax {Separator.Kind:TokenKind.DoubleColon,Left:IdentifierNameSyntax package} &&
                    pkgArrayDims.TryGetValue(package.Identifier.ValueText,out var shapes) && shapes.TryGetValue(array.Name,out var own) ? own : null;
            }

            static int SelectCount(ExpressionSyntax name)=>StripParens(name) switch
            {
                IdentifierSelectNameSyntax select=>select.Selectors.Count,
                ScopedNameSyntax {Right:IdentifierSelectNameSyntax select}=>select.Selectors.Count,
                ElementSelectExpressionSyntax select=>SelectCount(select.Left)+1,
                _=>0
            };
        }

        // Element type, key type and kind of the array that an expression denotes.
        private (TypeInfo Element,TypeInfo? Key,int Kind)? ReceiverElement(ExpressionSyntax receiver,ScopeContext scope,SourceManager sm)
        {
            var type=TryInferExprType(receiver,scope,null,sm);
            if (type is not { AliasKind: not null })
            {
                // A member path carries no array shape, so read it from the class declaration.
                var declaration=ReceiverRow(receiver,scope);
                if (declaration?.ObjectType!=UhdmObjectType.ArrayVar || nestedAxes.ContainsKey(declaration) ||
                    declaration.GetFieldList("Variables").FirstOrDefault() is not { } value || value.ObjectType==UhdmObjectType.ArrayVar) return null;
                var element=TypeInfoFromTypespec(value.GetFieldRef("Typespec"),null);
                return (element,associativeKeys.TryGetValue(declaration,out var key) ? key : null,(int)declaration.GetFieldInt("VpiArrayType"));
            }
            var info=type.Value;
            if (info.InnerAxes!=null || info.FixedRow!=null || info.AliasDims is { Length: >1 }) return null;
            return (WithAxes(info,default),info.MapAlias?.Key,info.AliasKind!.Value);
        }

        private UhdmNode? IteratorPosition(ExpressionSyntax expression,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (iteratorPositions.Count==0) return null;
            if (expression is InvocationExpressionSyntax {Attributes.Count:0} call && call.Arguments?.Parameters.Count is null or 0) expression=call.Left;
            var root=expression switch
            {
                MemberAccessExpressionSyntax {Name.ValueText:"index"} access=>access.Left,
                ScopedNameSyntax {Separator.Kind:TokenKind.Dot,Right:IdentifierNameSyntax {Identifier.ValueText:"index"}} path=>path.Left,
                _=>null
            };
            if (root is not IdentifierNameSyntax id || scope.LookupDecl(id.Identifier.ValueText) is not { } item ||
                !iteratorPositions.TryGetValue(item,out var position)) return null;
            var reference=MakeRefObj(position.Name,position,parent);
            SetLoc(reference,expression,sm);
            return reference;
        }
    }
}
