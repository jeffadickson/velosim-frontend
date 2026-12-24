using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // A runtime call may only be replaced by a constant pattern if its
        // entire body is a pure table constructor. The constant interpreter
        // independently checks termination, bounds and result completeness.
        private static bool IsTableConstructor(FunctionDeclarationSyntax function,string name)
        {
            HashSet<string> counters=new(StringComparer.Ordinal);
            bool Value(ExpressionSyntax? expr) => expr switch
            {
                LiteralExpressionSyntax {Kind:SyntaxKind.IntegerLiteralExpression} => true,
                IntegerVectorExpressionSyntax v => v.Value.RawText.IndexOfAny(['x','X','z','Z','?'])<0,
                IdentifierNameSyntax id => id.Identifier.ValueText!=name,
                IdentifierSelectNameSyntax sel => sel.Identifier.ValueText!=name &&
                    sel.Selectors.Count==1 && sel.Selectors[0].Selector is BitSelectSyntax bit && Value(bit.Expr),
                ElementSelectExpressionSyntax e => e.Select.Selector is BitSelectSyntax bit && Value(e.Left) && Value(bit.Expr),
                ParenthesizedExpressionSyntax paren => Value(paren.Expression),
                BinaryExpressionSyntax b when b.Kind is SyntaxKind.AddExpression or SyntaxKind.SubtractExpression
                    or SyntaxKind.MultiplyExpression or SyntaxKind.LessThanExpression or SyntaxKind.LessThanEqualExpression
                    or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanEqualExpression
                    => Value(b.Left) && Value(b.Right),
                _ => false
            };

            bool Statement(SyntaxNode node)
            {
                if (node is BlockStatementSyntax {Kind:SyntaxKind.SequentialBlockStatement} block)
                {
                    foreach (var sub in block.Items.Items)
                        if (!Statement(sub)) return false;
                    return true;
                }
                if (node is ForLoopStatementSyntax loop &&
                    loop.Initializers.Count==1 && loop.Initializers.FirstNode is ForVariableDeclarationSyntax
                    {Type.Kind:SyntaxKind.IntType,Declarator:var variable} &&
                    variable.Dimensions.Count==0 && Value(variable.Initializer?.Expr) && Value(loop.StopExpr) &&
                    loop.Steps.Count==1 && loop.Steps.FirstNode is PostfixUnaryExpressionSyntax
                    {Kind:SyntaxKind.PostincrementExpression or SyntaxKind.PostdecrementExpression,Operand:IdentifierNameSyntax step} &&
                    variable.Name.ValueText==step.Identifier.ValueText && variable.Name.ValueText!=name &&
                    counters.Add(variable.Name.ValueText))
                    return Statement(loop.Statement);
                if (node is not ExpressionStatementSyntax {Expr:BinaryExpressionSyntax
                    {Kind:SyntaxKind.AssignmentExpression} store} || !Value(store.Right)) return false;
                return store.Left switch
                {
                    IdentifierSelectNameSyntax s => s.Identifier.ValueText==name && s.Selectors.Count==1 &&
                        s.Selectors[0].Selector is BitSelectSyntax index && Value(index.Expr),
                    ElementSelectExpressionSyntax {Left:IdentifierNameSyntax id} e => id.Identifier.ValueText==name &&
                        e.Select.Selector is BitSelectSyntax index && Value(index.Expr),
                    _=>false
                };
            }

            foreach (var item in function.Items.Items)
                if (!Statement(item)) return false;
            return true;
        }

        private int inElementSelectBase;

        private UhdmNode? FixedArrayCall(InvocationExpressionSyntax call,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (call.Left is not IdentifierNameSyntax id ||
                scope.LookupFuncDecl(id.Identifier.ValueText) is not { } function ||
                function.Prototype.ReturnType is not NamedTypeSyntax {Name:IdentifierNameSyntax alias} ||
                scope.LookupTypedef(alias.Identifier.ValueText) is not TypeInfo {AliasRange:{ } range} type)
                return null;
            UhdmNode Unsupported(string why)
            {
                var node=db.Create(UhdmObjectType.UnsupportedExpr);
                SetLoc(node,call,sm);
                AddError($"VFE_ARRAY_RETURN {node.File}:{node.LineNo} {id.Identifier.ValueText} {why}");
                return node;
            }
            // An initialized array declaration owns the call itself. Its
            // result shape has already been checked by EmitSignalDecl.
            if (parent.ObjectType==UhdmObjectType.ArrayVar &&
                scope.LookupFunction(id.Identifier.ValueText)?.GetFieldRef("Return") is { } ret &&
                sequenceResults.ContainsKey(ret)) return null;
            // Allow call-site element selection (e.g. fn()[i]) to emit a real FuncCall.
            if (inElementSelectBase > 0 &&
                scope.LookupFunction(id.Identifier.ValueText)?.GetFieldRef("Return") is { } selRet &&
                sequenceResults.ContainsKey(selRet)) return null;
            // Only a pure constructor without arguments has one fixed result. Any
            // other function runs, and its result keeps the declared shape.
            bool Runs()
            {
                if (scope.LookupFunction(id.Identifier.ValueText) is not { } callee) return false;
                EnsureFunctionSignature(callee);
                return callee.GetFieldRef("Return") is { } runtime && sequenceResults.ContainsKey(runtime);
            }
            if ((call.Arguments?.Parameters.Count is > 0 || !IsTableConstructor(function,id.Identifier.ValueText)) && Runs()) return null;
            // Do not enter scalar call folding on any of the rejected paths.
            if (parent.ObjectType!=UhdmObjectType.Assignment || !parent.GetFieldBool("VpiBlocking") ||
                parent.GetFieldRef("Lhs")?.GetFieldRef("Actual_group") is not {ObjectType:UhdmObjectType.ArrayVar} target ||
                scope.LookupArrayDims(target.Name) is not ArrayDimInfo {Dims.Length:1} shape ||
                shape.TotalDepth is <1 or >4096 || target.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiStaticArray ||
                shape.TotalDepth!=Math.Abs((decimal)range.L-range.R)+1 ||
                scope.LookupDeclType(target.Name) is not TypeInfo leaf ||
                type.Width is <1 or >64 || type.Width!=leaf.Width || type.IsSigned!=leaf.IsSigned ||
                type.VarKind!=leaf.VarKind || type.ElemStructTs!=null || leaf.ElemStructTs!=null)
                return Unsupported("requires a compatible whole fixed-array destination");
            if (call.Arguments?.Parameters.Count!=0 || !IsTableConstructor(function,id.Identifier.ValueText))
                return Unsupported("requires a pure argument-free array constructor");

            var result=new LocalConstArray((uint)type.Width,type.IsSigned,shape.Dims,new ConstBits[shape.TotalDepth]);
            if (!FoldArrayCall(call,function,type,result,scope)) return Runs() ? null : Unsupported("could not establish all elements");
            var pattern=db.Create(UhdmObjectType.Operation);
            pattern.Parent=parent;
            SetLoc(pattern,call,sm);
            pattern.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
            foreach (var element in result.Elems)
            {
                var item=MakeBitsConst(element);
                item.Parent=pattern;
                SetLoc(item,call,sm);
                pattern.AddListRef("Operands",item);
            }
            return pattern;
        }
    }
}
