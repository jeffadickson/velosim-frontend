using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Preserve one evaluation of an integral call across all
        // alternatives and both endpoints of an inclusive inside range.
        private UhdmNode? CallMembership(InsideExpressionSyntax test,ScopeContext scope,
            UhdmNode owner,SourceManager sm,UhdmNode? iterator=null)
        {
            if (test.Expr is not InvocationExpressionSyntax {Attributes.Count:0} invoke ||
                invoke.Arguments?.Parameters.Count!=0 || test.Ranges.ValueRanges.Count==0) return null;
            // Only a declared no-argument scalar function can use the
            // simple call ABI below. Keep an iterator receiver call-bound.
            UhdmNode? handle=null;
            UhdmNode? method;
            if (iterator==null && invoke.Left is IdentifierNameSyntax fn)
            {
                method=scope.LookupFunction(fn.Identifier.ValueText);
                if (method?.Parent?.ObjectType!=UhdmObjectType.ModuleInst) return null;
            }
            else
            {
                var parts=new List<string>();
                if (!CollectDottedParts(invoke.Left,parts) || parts.Count!=2) return null;
                handle=iterator ?? scope.LookupDecl(parts[0]);
                if (handle?.ObjectType!=UhdmObjectType.ClassVar || handle.Name!=parts[0] ||
                    handle.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn") is not { } cls)
                    return null;
                method=cls.GetFieldList("Task_funcs").FirstOrDefault(f=>f.Name==parts[1]);
            }
            if (method?.ObjectType!=UhdmObjectType.Function || method.GetFieldList("Io_decls").Count!=0 ||
                method.GetFieldInt("VpiSize") is <1 or >32 ||
                method.GetFieldRef("Return")?.ObjectType is not (UhdmObjectType.IntVar or UhdmObjectType.BitVar or
                    UhdmObjectType.LogicVar or UhdmObjectType.ByteVar or UhdmObjectType.ShortIntVar or UhdmObjectType.IntegerVar))
                return null;
            if (!test.Ranges.ValueRanges.Nodes.All(item=>item is ValueRangeExpressionSyntax span
                ? SignedDecimalArgument(span.Left)!=null && SignedDecimalArgument(span.Right)!=null
                : SignedDecimalArgument(item)!=null)) return null;
            var membership=db.Create(UhdmObjectType.Operation);
            membership.Parent=owner;
            SetLoc(membership,test,sm);
            membership.SetInt("VpiOpType",UhdmVpi.VpiInsideOp);
            var call=db.Create(handle==null ? UhdmObjectType.FuncCall : UhdmObjectType.MethodFuncCall);
            call.Parent=membership;
            SetLoc(call,invoke,sm);
            call.SetString("VpiName",method.Name);
            if (handle!=null) call.SetRef("Prefix",MakeRefObj(handle.Name,handle,call));
            else call.SetRef("Function",method);
            membership.AddListRef("Operands",call);
            UhdmNode Bound(ExpressionSyntax expr,UhdmNode parent)
            {
                var literal=MakeUIntConst(SignedDecimalArgument(expr)!.Value,32,true);
                literal.Parent=parent;
                SetLoc(literal,expr,sm);
                return literal;
            }
            foreach (var item in test.Ranges.ValueRanges.Nodes)
            {
                if (item is ValueRangeExpressionSyntax interval)
                {
                    var range=db.Create(UhdmObjectType.Range);
                    range.Parent=membership;
                    SetLoc(range,item,sm);
                    range.SetRef("Left_expr",Bound(interval.Left,range));
                    range.SetRef("Right_expr",Bound(interval.Right,range));
                    membership.AddListRef("Operands",range);
                }
                else membership.AddListRef("Operands",Bound(item,membership));
            }
            return membership;
        }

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
                if (GeneralProjection(aw,scope,owner,sm,task) is { } general) return general;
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
            if (task ? name is not ("sort" or "rsort" or "find" or "find_first" or "find_last") :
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
            bool locate=name is "find" or "find_first" or "find_last";
            bool locateIndex=name is "find_index" or "find_first_index" or "find_last_index";
            // A discarded locator must still walk and evaluate its predicate.
            // Only integral sequence values have a statement emitter here.
            if (task && locate && (!IsSequence(array) || !Integral(element)))
                return Reject("discarded locator requires integral sequence elements");
            bool wildcard=IsWildcardMap(array);
            if (wildcard)
            {
                if (task || name.EndsWith("_index",StringComparison.Ordinal))
                    return Reject($"{name} requires a declared key type");
            }
            else if (!IsSequence(array))
            {
                if (task || !associativeKeys.TryGetValue(array,out key) ||
                    !(Integral(key) && key.Width<=32 || locateIndex && key.VarKind==UhdmObjectType.StringVar && Integral(element)))
                    return Reject($"{name} requires a sequence or a supported associative key");
            }
            else if (array.GetFieldInt("VpiArrayType")==UhdmVpi.VpiStaticArray &&
                scope.LookupArrayDims(source.Identifier.ValueText) is not {Dims:[{Left:0,Right:>=0}]})
            {
                // For identical associative reductions with an identity leaf
                // projection, grouping cannot change the result modulo 2^width.
                // Each axis needs its own explicit reduction. Mixing operators,
                // casts between levels and references to a row are different.
                if (!options.FlattenMultidimArrays || task || !Integral(element) ||
                    name is not ("sum" or "product" or "and" or "or" or "xor") ||
                    scope.LookupArrayDims(source.Identifier.ValueText) is not {Dims.Length:>=2} shape ||
                    shape.Dims.Any(axis=>axis.Length<=0))
                    return Reject($"{name} requires a zero-based ascending dimension");
                for (int axis=1;axis<shape.Dims.Length;++axis)
                {
                    if (UnwrapIterator(predicate) is not ArrayOrRandomizeMethodExpressionSyntax
                        {Constraints:null,Method:MemberAccessExpressionSyntax inner,Args.Expressions.Count:1} fold ||
                        inner.Name.ValueText!=name || inner.Left is not IdentifierNameSyntax row ||
                        row.Identifier.ValueText!=iterator || fold.Args.Expressions.FirstNode is not { } next)
                        return Reject($"{name} requires one matching reduction per fixed axis");
                    predicate=next;
                    iterator="item";
                }
                if (UnwrapIterator(predicate) is not IdentifierNameSyntax leaf || leaf.Identifier.ValueText!=iterator)
                    return Reject($"expected {iterator} as the leaf of {name}");
            }
            // A packed record may span several words. Restrict the extended
            // domain to value locators that preserve the complete element.
            bool packedLocator=locate && IsSequence(array) && element.VarKind==UhdmObjectType.StructVar &&
                element.Width is >0 and <=65536 && element.Typespec is { } packing &&
                packing.GetFieldBool("VpiPacked") && scalarLayouts.Contains(packing);
            bool record=!task && (IsIteratorRecord(element) || packedLocator);
            bool strings=element.VarKind==UhdmObjectType.StringVar;
            bool handles=element.VarKind==UhdmObjectType.ClassVar && IsSequence(array) &&
                name is "find" or "unique" or "unique_index";
            bool reduction=name is "sum" or "product" or "and" or "or" or "xor";
            if (strings ? !IsSequence(array) || !(locate || locateIndex || reduction || name=="unique")
                        : !handles && !record && !Integral(element))
                return Reject($"unsupported {name} element type");

            call.SetString("VpiName",name);
            call.SetRef("Prefix",LowerExpr(method.Left,scope,call,sm));
            var value=CreateVarNode(element,iterator,call);
            var position=wildcard ? null : CreateVarNode(key,iterator+".index",call);
            value.SetBool("VpiAutomatic",true);
            position?.SetBool("VpiAutomatic",true);
            SetLoc(value,aw,sm);
            if (position!=null) SetLoc(position,aw,sm);
            bool IsIterator(ExpressionSyntax e)=>e is IdentifierNameSyntax id && id.Identifier.ValueText==iterator;
            bool Index(ExpressionSyntax e)=>e switch
            {
                ScopedNameSyntax {Right:IdentifierNameSyntax part} path => path.Separator.Kind==TokenKind.Dot &&
                    IsIterator(path.Left) && part.Identifier.ValueText=="index",
                MemberAccessExpressionSyntax m => IsIterator(m.Left) && m.Name.ValueText=="index",
                _ => false
            };
            // Empty parentheses are optional on these built-in string methods.
            // Keep value-returning transformations distinct from integer lengths.
            string? TextMethod(ExpressionSyntax expr)
            {
                if (expr is InvocationExpressionSyntax invocation)
                {
                    if (invocation.Attributes.Count!=0 || invocation.Arguments?.Parameters.Count!=0) return null;
                    expr=invocation.Left;
                }
                var parts=new List<string>();
                return CollectDottedParts(expr,parts) && parts.Count==2 && parts[0]==iterator &&
                    parts[1] is "tolower" or "toupper" or "len" ? parts[1] : null;
            }
            bool TextKey(ExpressionSyntax expr)=>IsIterator(expr) || TextMethod(expr) is "toupper" or "tolower";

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
                    if (handles) return null; // Only typed fields can serve as handle keys here.
                    // For a text key the result queue carries the original
                    // key. Numeric expressions cannot coerce it to a rank.
                    if (local==position && key.VarKind==UhdmObjectType.StringVar) return null;
                    var reference=MakeRefObj(local.Name,local,parent);
                    SetLoc(reference,e,sm);
                    return reference;
                }
                if (handles && name is "unique" or "unique_index")
                {
                    // Select a field on the iterator instance, not on a
                    // same-named handle from the caller's lexical scope.
                    var parts=new List<string>();
                    if (CollectDottedParts(e,parts) && parts.Count==2 && parts[0]==iterator &&
                        element.Typespec?.GetFieldRef("Class_defn") is { } cls &&
                        cls.GetFieldList("Variables").FirstOrDefault(v=>v.Name==parts[1]) is { } fieldDecl &&
                        fieldDecl.ObjectType is UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or UhdmObjectType.BitVar or
                            UhdmObjectType.LogicVar or UhdmObjectType.ByteVar or UhdmObjectType.ShortIntVar &&
                        fieldDecl.GetFieldInt("VpiSize") is >=1 and <=64 && fieldDecl.GetFieldBool("VpiAutomatic"))
                    {
                        var path=db.Create(UhdmObjectType.HierPath);
                        path.Parent=parent;
                        SetLoc(path,e,sm);
                        path.SetString("VpiName",string.Join('.',parts));
                        path.AddListRef("Path_elems",MakeRefObj(iterator,value,path));
                        path.AddListRef("Path_elems",MakeRefObj(parts[1],fieldDecl,path));
                        return path;
                    }
                }
                if (strings && TextMethod(e) is { } textMethod)
                {
                    var methodCall=db.Create(UhdmObjectType.MethodFuncCall);
                    methodCall.Parent=parent;
                    SetLoc(methodCall,e,sm);
                    methodCall.SetString("VpiName",textMethod);
                    methodCall.SetRef("Prefix",MakeRefObj(iterator,value,methodCall));
                    return methodCall;
                }
                if (Integral(element) && !element.HasExplicitRange &&
                    e is IdentifierSelectNameSyntax selected && selected.Identifier.ValueText==iterator &&
                    selected.Selectors.Count==1 && selected.Selectors[0].Selector is BitSelectSyntax bit &&
                    DecimalArgument(bit.Expr) is int offset && offset<element.Width)
                {
                    var select=db.Create(UhdmObjectType.BitSelect);
                    select.Parent=parent;
                    SetLoc(select,e,sm);
                    select.SetString("VpiName",iterator);
                    select.SetRef("Actual_group",value);
                    var positionBit=MakeUIntConst(offset,32,false);
                    positionBit.Parent=select;
                    select.SetRef("VpiIndex",positionBit);
                    return select;
                }
                // Bind fields to the call-local iterator even when a variable
                // with the same name is visible outside the projection.
                if (record && element.Typespec is { } layout)
                {
                    var fields=new List<string>();
                    if (CollectDottedParts(e,fields) && fields.Count is >=2 and <=32 && fields[0]==iterator)
                    {
                        // Each member range is relative to its enclosing
                        // packed record. Accumulate lows before taking a
                        // single slice from the original iterator.
                        uint hi=0,lo=0;
                        UhdmNode? memberType=null;
                        for (int i=1;i<fields.Count;i++)
                        {
                            if (FindStructMemberRange(layout,fields[i]) is not { } range) return null;
                            hi=lo+range.Hi;
                            lo+=range.Lo;
                            memberType=range.MemberTs;
                            if (i+1<fields.Count)
                            {
                                if (!packedLocator || UnwrapToStructTypespec(memberType) is not { } nested ||
                                    !nested.GetFieldBool("VpiPacked")) return null;
                                layout=nested;
                            }
                        }
                        if (hi>=element.Width || hi-lo>=64 || UnwrapToStructTypespec(memberType)!=null) return null;
                        var slice=db.Create(UhdmObjectType.PartSelect);
                        slice.Parent=parent;
                        SetLoc(slice,e,sm);
                        slice.SetBool("VpiStructMember",true);
                        slice.SetRef("Typespec",WrapRefTypespec(UnwrapRefTypespec(memberType),slice));
                        slice.SetRef("Actual_group",MakeRefObj(iterator,value,slice));
                        var l=MakeUIntConst(hi,32,true);
                        var r=MakeUIntConst(lo,32,true);
                        l.Parent=r.Parent=slice;
                        slice.SetRef("Left_range",l);
                        slice.SetRef("Right_range",r);
                        slice.SetInt("VpiSize",hi-lo+1);
                        return slice;
                    }
                    // A reduction may call the function once per value. A
                    // comparison sort cannot provide that evaluation contract.
                    if (name is "sum" or "product" or "and" or "or" or "xor" &&
                        e is InvocationExpressionSyntax {Left:IdentifierNameSyntax fn,Attributes.Count:0} invoke &&
                        invoke.Arguments?.Parameters.Count==1 &&
                        invoke.Arguments.Parameters.FirstNode is OrderedArgumentSyntax argument &&
                        UnwrapPropExpr(argument.Expr) is { } actual && IsIterator(actual) &&
                        scope.LookupFunction(fn.Identifier.ValueText) is {ObjectType:UhdmObjectType.Function} target &&
                        target.GetFieldRef("Return")?.ObjectType==UhdmObjectType.IntVar &&
                        target.GetFieldList("Io_decls") is [var port] &&
                        port.GetFieldInt("VpiDirection")==UhdmVpi.VpiInput &&
                        port.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")==layout)
                    {
                        var apply=db.Create(UhdmObjectType.FuncCall);
                        apply.Parent=parent;
                        SetLoc(apply,e,sm);
                        apply.SetString("VpiName",target.Name);
                        apply.SetRef("Function",target);
                        apply.AddListRef("Tf_call_args",MakeRefObj(iterator,value,apply));
                        return apply;
                    }
                    // Retain one subject. Expanding membership into a chain
                    // of comparisons would repeat a side-effecting call.
                    if (e is InsideExpressionSyntax inside && inside.Ranges.ValueRanges.Count>0 &&
                        inside.Ranges.ValueRanges.Nodes.All(x=>DecimalArgument(x)!=null))
                    {
                        var test=db.Create(UhdmObjectType.Operation);
                        test.Parent=parent;
                        SetLoc(test,e,sm);
                        test.SetInt("VpiOpType",UhdmVpi.VpiInsideOp);
                        if (Bind(inside.Expr,test,depth+1) is not {ObjectType:UhdmObjectType.FuncCall} subject) return null;
                        test.AddListRef("Operands",subject);
                        foreach (var entry in inside.Ranges.ValueRanges.Nodes)
                            test.AddListRef("Operands",LowerExpr(entry,scope,test,sm));
                        return test;
                    }
                }
                // A scalar predicate receives the iterator value. Restrict
                // evaluation to a side-effect-free return expression so the
                // traversal may stop as soon as a first match is known.
                static bool ScalarTest(UhdmNode? expr,UhdmNode input,int level=0)
                {
                    if (level>40 || expr==null) return false;
                    if (expr.ObjectType==UhdmObjectType.Constant) return true;
                    if (expr.ObjectType==UhdmObjectType.RefObj) return expr.GetFieldRef("Actual_group")==input;
                    return expr.ObjectType==UhdmObjectType.Operation &&
                        expr.GetFieldInt("VpiOpType") is not (UhdmVpi.VpiPostIncOp or UhdmVpi.VpiPostDecOp or
                            UhdmVpi.VpiPreIncOp or UhdmVpi.VpiPreDecOp) &&
                        expr.GetFieldList("Operands").All(child=>ScalarTest(child,input,level+1));
                }
                if (locateIndex && element.VarKind==UhdmObjectType.IntVar &&
                    e is InvocationExpressionSyntax {Left:IdentifierNameSyntax testName,Attributes.Count:0} invokeTest &&
                    invokeTest.Arguments?.Parameters.Count==1 &&
                    invokeTest.Arguments.Parameters.FirstNode is OrderedArgumentSyntax testArg &&
                    UnwrapPropExpr(testArg.Expr) is { } testValue && IsIterator(testValue) &&
                    scope.LookupFunction(testName.Identifier.ValueText) is {ObjectType:UhdmObjectType.Function} fnTest &&
                    fnTest.GetFieldRef("Return")?.ObjectType is UhdmObjectType.IntVar or UhdmObjectType.BitVar or UhdmObjectType.LogicVar &&
                    fnTest.GetFieldList("Io_decls") is [var input] &&
                    input.GetFieldInt("VpiDirection")==UhdmVpi.VpiInput &&
                    input.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.ObjectType==UhdmObjectType.IntTypespec &&
                    fnTest.GetFieldRef("Stmt") is { } body && body.GetFieldList("Variables").Count==0 &&
                    body.GetFieldList("Stmts") is [{ObjectType:UhdmObjectType.ReturnStmt} result] &&
                    ScalarTest(result.GetFieldRef("VpiCondition"),input))
                {
                    var predicateCall=db.Create(UhdmObjectType.FuncCall);
                    predicateCall.Parent=parent;
                    SetLoc(predicateCall,e,sm);
                    predicateCall.SetString("VpiName",fnTest.Name);
                    predicateCall.SetRef("Function",fnTest);
                    predicateCall.AddListRef("Tf_call_args",MakeRefObj(iterator,value,predicateCall));
                    return predicateCall;
                }
                // Lower the three branches under the same lexical binding.
                // Recursing through Bind also keeps updates out of sort keys.
                if (Integral(element) && e is ConditionalExpressionSyntax {Attributes.Count:0} choice &&
                    choice.Predicate.Conditions.Count==1 &&
                    choice.Predicate.Conditions.FirstNode is {MatchesClause:null} condition)
                {
                    var conditional=db.Create(UhdmObjectType.Operation);
                    conditional.Parent=parent;
                    SetLoc(conditional,e,sm);
                    conditional.SetInt("VpiOpType",UhdmVpi.VpiConditionOp);
                    foreach (var arm in new[]{condition.Expr,choice.Left,choice.Right})
                    {
                        if (Bind(arm,conditional,depth+1) is not { } part) return null;
                        conditional.AddListRef("Operands",part);
                    }
                    return conditional;
                }
                // Resolve the cast type in the enclosing scope but lower
                // its operand against the call, even if an outer item exists.
                if (Integral(element) && e is CastExpressionSyntax cast &&
                    name is "sum" or "product" or "and" or "or" or "xor")
                {
                    var converted=db.Create(UhdmObjectType.Operation);
                    converted.Parent=parent;
                    SetLoc(converted,e,sm);
                    if (TryResolveTypeExpr(cast.Left,scope,converted,sm) is not { } targetType ||
                        targetType.Typespec is not {ObjectType:UhdmObjectType.IntTypespec} ts ||
                        Bind(cast.Right.Expression,converted,depth+1) is not { } sourceValue) return null;
                    converted.SetInt("VpiOpType",UhdmVpi.VpiCastOp);
                    converted.SetInt("VpiSize",targetType.Width);
                    converted.SetRef("Typespec",ts);
                    converted.AddListRef("Operands",sourceValue);
                    return converted;
                }
                if (Integral(element) && e is PrefixUnaryExpressionSyntax {Kind:SyntaxKind.UnaryMinusExpression} minus)
                {
                    var negate=db.Create(UhdmObjectType.Operation);
                    negate.Parent=parent;
                    SetLoc(negate,e,sm);
                    negate.SetInt("VpiOpType",UhdmVpi.VpiMinusOp);
                    if (Bind(minus.Operand,negate,depth+1) is not { } operand) return null;
                    negate.AddListRef("Operands",operand);
                    return negate;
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
            if (handles && name=="find")
            {
                if (UnwrapIterator(predicate) is not InsideExpressionSyntax membership ||
                    CallMembership(membership,scope,call,sm,value) is not { } filter)
                    return Reject("expected an integral iterator method of at most 32 bits inside a literal set");
                call.SetRef("With",filter);
                return call;
            }
            if (strings)
            {
                var expression=UnwrapIterator(predicate);
                // The subject here is a pure iterator read. Do not duplicate a
                // general expression across membership alternatives.
                if (name!="unique" && expression is InsideExpressionSyntax set && IsIterator(set.Expr) &&
                    set.Ranges.ValueRanges.Count is >0 and <=32 &&
                    set.Ranges.ValueRanges.Nodes.All(x=>x.Kind==SyntaxKind.StringLiteralExpression))
                {
                    UhdmNode? any=null;
                    foreach (var entry in set.Ranges.ValueRanges.Nodes)
                    {
                        var eq=db.Create(UhdmObjectType.Operation);
                        SetLoc(eq,entry,sm);
                        eq.SetInt("VpiOpType",UhdmVpi.VpiEqOp);
                        eq.AddListRef("Operands",MakeRefObj(iterator,value,eq));
                        eq.AddListRef("Operands",LowerExpr(entry,scope,eq,sm));
                        if (any==null) any=eq;
                        else
                        {
                            var either=db.Create(UhdmObjectType.Operation);
                            SetLoc(either,set,sm);
                            either.SetInt("VpiOpType",UhdmVpi.VpiLogOrOp);
                            any.Parent=eq.Parent=either;
                            either.AddListRef("Operands",any);
                            either.AddListRef("Operands",eq);
                            any=either;
                        }
                    }
                    any!.Parent=call;
                    call.SetRef("With",any);
                    return call;
                }
                bool comparison=expression is BinaryExpressionSyntax
                    {Kind:SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression} cmp &&
                    (TextKey(cmp.Left) && cmp.Right.Kind==SyntaxKind.StringLiteralExpression ||
                     TextKey(cmp.Right) && cmp.Left.Kind==SyntaxKind.StringLiteralExpression);
                if (name=="unique" ? !TextKey(expression) : !comparison && !(reduction && TextMethod(expression)=="len"))
                    return Reject("expected a text key, literal predicate or length reduction");
            }
            if (Bind(predicate,call,0) is not { } projection)
                return Reject($"unsupported {name} expression for iterator {iterator}");
            call.SetRef("With",projection);
            return call;
        }
    }
}
