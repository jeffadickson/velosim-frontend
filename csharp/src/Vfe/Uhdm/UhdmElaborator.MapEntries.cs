using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Writing a cell creates its containing fixed row. Materialize
        // missing siblings with two-state defaults so they participate in
        // the next draw even if the user wrote only one cell.
        private UhdmNode WithFixedRow(UhdmNode statement,UhdmNode lhs,UhdmNode owner,SourceManager sm,SyntaxNode source)
        {
            if (lhs.ObjectType!=UhdmObjectType.BitSelect || lhs.GetFieldRef("Actual_group") is not { } map ||
                !fixedMapRows.TryGetValue(map,out var count) || !completePairAccess.Contains(lhs)) return statement;
            var key=lhs.GetFieldRef("VpiIndex")!.GetFieldString("VpiValue");
            var block=db.Create(UhdmObjectType.Begin);
            block.Parent=owner;
            SetLoc(block,source,sm);
            statement.Parent=block;
            block.AddListRef("Stmts",statement);
            if (!statement.GetFieldBool("VpiBlocking"))
                AddError($"VFE_UNSUPPORTED_ARRAY_SHAPE {block.File}:{block.LineNo} nonblocking map row assignment");
            for (int i=0;i<count;i++)
            {
                string id="STRING:"+FormattableString.Invariant($"{i:x16}:")+key[("STRING:".Length+16+1)..];
                if (id==key) continue;
                UhdmNode Index(UhdmNode parent)
                {
                    var c=db.Create(UhdmObjectType.Constant);
                    c.Parent=parent;
                    c.SetInt("VpiConstType",UhdmVpi.VpiStringConst);
                    c.SetString("VpiValue",id);
                    return c;
                }
                var guard=db.Create(UhdmObjectType.IfStmt);
                guard.Parent=block;
                var neg=db.Create(UhdmObjectType.Operation);
                neg.Parent=guard;
                neg.SetInt("VpiOpType",UhdmVpi.VpiNotOp);
                var exists=db.Create(UhdmObjectType.MethodFuncCall);
                exists.Parent=neg;
                exists.SetString("VpiName","exists");
                var reference=MakeRefObj(map.Name,map,exists);
                completePairAccess.Add(reference);
                exists.SetRef("Prefix",reference);
                exists.AddListRef("Tf_call_args",Index(exists));
                neg.AddListRef("Operands",exists);
                guard.SetRef("VpiCondition",neg);
                var assign=db.Create(UhdmObjectType.Assignment);
                assign.Parent=guard;
                assign.SetBool("VpiBlocking",true);
                var cell=db.Create(UhdmObjectType.BitSelect);
                cell.Parent=assign;
                cell.SetString("VpiName",map.Name);
                cell.SetRef("Actual_group",map);
                cell.SetRef("VpiIndex",Index(cell));
                completePairAccess.Add(cell);
                assign.SetRef("Lhs",cell);
                assign.SetRef("Rhs",MakeUIntConst(0));
                guard.SetRef("VpiStmt",assign);
                block.AddListRef("Stmts",guard);
            }
            return block;
        }

        // Signed int entries use the same independent interval predicates
        // as scalar draws. Two-key arithmetic is carried as a separate
        // modular equation, with both declarations preserved.
        private UhdmNode? MapRelations(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count==0) return null;
            UhdmNode? Map(ExpressionSyntax e)
            {
                if (e is not IdentifierSelectNameSyntax name ||
                    scope.LookupDecl(name.Identifier.ValueText) is not { } map || !associativeKeys.ContainsKey(map) ||
                    map.GetFieldList("Variables").SingleOrDefault() is not {ObjectType:UhdmObjectType.IntVar} elem ||
                    !elem.GetFieldBool("VpiSigned")) return null;
                return map;
            }
            static ExpressionSyntax? Target(ExpressionSyntax e)=>e switch
            {
                InsideExpressionSyntax inside=>inside.Expr,
                BinaryExpressionSyntax {Left:BinaryExpressionSyntax pair}=>pair.Left,
                BinaryExpressionSyntax simple=>simple.Left,
                _=>null
            };
            if (body.Items.Items.Any(row=>row is not ExpressionConstraintSyntax c || !c.Soft.IsEmpty ||
                Target(c.Expr) is not { } target || Map(target)==null)) return null;
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.hard_intervals.3");
            block.AddListRef("Attributes",tag);
            foreach (var item in body.Items.Items)
            {
                var expr=((ExpressionConstraintSyntax)item).Expr;
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,expr,sm);
                var access=db.Create(UhdmObjectType.SysFuncCall);
                access.Parent=op;
                access.SetString("VpiName","vfe.array.key");
                op.AddListRef("Operands",access);
                bool AddIndex(ExpressionSyntax e)
                {
                    if (e is not IdentifierSelectNameSyntax sel || Map(e) is not { } map ||
                        LiteralKey(map,sel.Selectors.Items,scope,access,sm) is not { } key) return false;
                    var reference=MakeRefObj(map.Name,map,access);
                    completePairAccess.Add(reference);
                    access.AddListRef("Tf_call_args",reference);
                    access.AddListRef("Tf_call_args",key);
                    return true;
                }
                if (!AddIndex(Target(expr)!)) return null;
                if (expr is InsideExpressionSyntax set)
                {
                    if (set.Ranges.ValueRanges.Count==0) return null;
                    op.SetInt("VpiOpType",UhdmVpi.VpiInsideOp);
                    foreach (var value in set.Ranges.ValueRanges.Nodes)
                    {
                        if (DecimalArgument(value) is not int n) return null;
                        var range=db.Create(UhdmObjectType.Range);
                        range.Parent=op;
                        range.SetRef("Left_expr",MakeUIntConst(n,32,true));
                        range.SetRef("Right_expr",MakeUIntConst(n,32,true));
                        op.AddListRef("Operands",range);
                    }
                }
                else if (expr is BinaryExpressionSyntax b && b.Attributes.Count==0 &&
                    b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.GreaterThanExpression or SyntaxKind.LessThanExpression &&
                    DecimalArgument(b.Right) is int number)
                {
                    if (b.Left is BinaryExpressionSyntax pair)
                    {
                        if (b.Kind!=SyntaxKind.EqualityExpression || pair.Attributes.Count!=0 ||
                            pair.Kind is not (SyntaxKind.AddExpression or SyntaxKind.SubtractExpression) ||
                            !AddIndex(pair.Right)) return null;
                        access.SetString("VpiName",pair.Kind==SyntaxKind.AddExpression ?
                            "vfe.array.key_sum" : "vfe.array.key_diff");
                    }
                    op.SetInt("VpiOpType",BinaryVpiOp(b.Kind));
                    var bound=MakeUIntConst(number,32,true);
                    bound.Parent=op;
                    op.AddListRef("Operands",bound);
                }
                else return null;
                block.AddListRef("Constraint_items",op);
            }
            return block;
        }

        // Mixed axes are direct selections only, like unsigned bit pairs.
        // A zero outer width means a string. The inner field is fixed-width
        // hexadecimal so separators inside a user string cannot alias rows.
        private readonly Dictionary<UhdmNode,int> fixedMapRows=new(ReferenceEqualityComparer.Instance);

        private bool BindMixedKey(DeclaratorSyntax decl,ScopeContext scope,UhdmNode map,TypeInfo element,SourceManager sm)
        {
            if (map.Parent?.ObjectType!=UhdmObjectType.ClassDefn || decl.Dimensions.Count!=2 ||
                element.VarKind!=UhdmObjectType.IntVar || !element.IsSigned ||
                decl.Dimensions[0].Specifier is not RangeDimensionSpecifierSyntax {Selector:BitSelectSyntax outer} ||
                decl.Dimensions[1].Specifier is not RangeDimensionSpecifierSyntax {Selector:BitSelectSyntax inner})
                return false;
            long Axis(ExpressionSyntax e)
            {
                if (e is not IntegerTypeSyntax t || t.Kind is not (SyntaxKind.IntType or SyntaxKind.BitType) ||
                    t.Dimensions.Items.Any(d=>EvalDimRange(d,scope,false)==null)) return -1;
                return ResolveDataType(t,scope,map,sm).Width;
            }
            long a=outer.Expr.Kind==SyntaxKind.StringType ? 0 : Axis(outer.Expr);
            long b=Axis(inner.Expr);
            if (a==0 && DecimalArgument(inner.Expr) is int count && count is >=1 and <=64)
            {
                fixedMapRows[map]=count;
                b=32;
            }
            if (a is <0 or >64 || b is <1 or >64) return false;
            var ts=db.Create(a==0 ? UhdmObjectType.StringTypespec : UhdmObjectType.BitTypespec);
            ts.Parent=map;
            if (a!=0) ts.AddListRef("Ranges",MakeRange(a+b-1,0,ts));
            var type=new TypeInfo {Typespec=ts,Width=a==0 ? 64 : a+b,IsTwoState=true,
                VarKind=a==0 ? UhdmObjectType.StringVar : UhdmObjectType.BitVar};
            SetAssociativeType(map,element,type,ts);
            pairedKeys.Add(map,(a,b));
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=map;
            attr.SetString("VpiName","vfe.paired_key.2");
            attr.SetString("VpiValue",FormattableString.Invariant($"{a},{b},{fixedMapRows.GetValueOrDefault(map)}"));
            map.AddListRef("Attributes",attr);
            return true;
        }

        private ConstBits? IntegralIndex(ExpressionSyntax expr,long width,ScopeContext scope)
        {
            if (width is <1 or >65536) return null;
            // Convert the signed decimal before checking duplicate keys.
            // For example, -4 and 32'hfffffffc name the same int slot.
            if (SignedDecimalArgument(expr) is int n) return ConstBits.FromI64(n,(uint)width,false);
            return KeyBits(expr,width,scope);
        }

        // A wildcard literal is an unsigned bit pattern of its own width.
        // Normalize to the supported 64-bit domain only after verifying that
        // the discarded bits are zero. This also catches duplicate spellings
        // such as "AB" and 16'h4142 before publishing an assignment pattern.
        private UhdmNode? WildcardLiteral(ExpressionSyntax expr,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (expr is IntegerVectorExpressionSyntax literal &&
                literal.Value.RawText.IndexOfAny(['x','X','z','Z','?'])>=0) return null;
            if (expr.Kind is not (SyntaxKind.StringLiteralExpression or SyntaxKind.IntegerLiteralExpression) &&
                expr is not IntegerVectorExpressionSyntax) return null;
            if (EvalConstBits(expr,scope,null) is not { } bits ||
                bits.Width>64 && bits.Slice(bits.Width-1,64).IsNonZero) return null;
            var key=MakeBitsConst(bits.ResizeWithExt(64,false,false));
            key.Parent=parent;
            SetLoc(key,expr,sm);
            return key;
        }

        private UhdmNode MapIndex(UhdmNode? map,ExpressionSyntax expr,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (IsWildcardMap(map) && expr.Kind==SyntaxKind.StringLiteralExpression)
            {
                if (WildcardLiteral(expr,scope,parent,sm) is { } key) return key;
                AddError($"VFE_UNSUPPORTED_WILDCARD_KEY {parent.File}:{parent.LineNo} packed literal exceeds 64 bits");
            }
            return LowerExpr(expr,scope,parent,sm);
        }

        private static bool IsWildcardMap(UhdmNode? map) =>
            map?.ObjectType==UhdmObjectType.ArrayVar && map.GetFieldString("VpiDecompile")=="wildcard";

        private bool HasMapDomain(UhdmNode map) => associativeKeys.ContainsKey(map) || IsWildcardMap(map);

        private UhdmNode? PatternKey(UhdmNode map,ExpressionSyntax left,ExpressionSyntax? right,ScopeContext scope,
            UhdmNode parent,SourceManager sm)
        {
            if (IsWildcardMap(map))
                return right==null ? WildcardLiteral(left,scope,parent,sm) : null;
            var type=associativeKeys[map];
            if (pairedKeys.TryGetValue(map,out var axes))
            {
                if (right==null || IntegralIndex(right,axes.Inner,scope) is not { } b) return null;
                if (axes.Outer==0)
                {
                    if (left is not LiteralExpressionSyntax {Kind:SyntaxKind.StringLiteralExpression} text ||
                        text.Literal.ValueText.Contains('\\') ||
                        fixedMapRows.TryGetValue(map,out var count) && b.Lo>=(ulong)count) return null;
                    var str=LowerExpr(left,scope,parent,sm);
                    str.SetString("VpiValue","STRING:"+FormattableString.Invariant($"{b.Lo:x16}:")+text.Literal.ValueText);
                    return str;
                }
                if (IntegralIndex(left,axes.Outer,scope) is not { } a) return null;
                return KeyNode(ConstBits.Concat([a,b]),left,parent,sm);
            }
            return right!=null ? null : PatternKey(type,left,scope,parent,sm);
        }

        private UhdmNode KeyNode(ConstBits key,ExpressionSyntax written,UhdmNode parent,SourceManager sm)
        {
            var result=MakeBitsConst(key);
            result.Parent=parent;
            SetLoc(result,written,sm);
            return result;
        }

        private UhdmNode? PatternKey(TypeInfo type,ExpressionSyntax left,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            ConstBits key;
            if (type.VarKind==UhdmObjectType.StringVar)
                return left.Kind==SyntaxKind.StringLiteralExpression ||
                    left is IdentifierNameSyntax parameter && scope.LookupDecl(parameter.Identifier.ValueText)==null &&
                    scope.LookupStringParam(parameter.Identifier.ValueText)!=null ? LowerExpr(left,scope,parent,sm) : null;
            else if (type.VarKind==UhdmObjectType.EnumVar)
            {
                // Compare declaration identity before extracting the bits. A
                // same-sized enum from a different scope is not this key type.
                if (left is not IdentifierNameSyntax id || type.Width is <1 or >64 ||
                    scope.LookupDecl(id.Identifier.ValueText)!=null ||
                    scope.LookupEnum(id.Identifier.ValueText) is not { } label ||
                    type.Typespec?.GetFieldList("Enum_consts").Contains(label.Node)!=true) return null;
                key=ConstBits.FromI64(label.Value,(uint)type.Width,type.IsSigned);
            }
            else if (left is IntegerVectorExpressionSyntax &&
                     KeyBits(left,type.Width,scope,convertIndex:true) is { } converted) key=converted;
            else if (IntegralIndex(left,type.Width,scope) is { } bits) key=bits;
            else return null;
            return KeyNode(key,left,parent,sm);
        }

        // A pattern for a map that is part of a larger value, such as a member of a structure.
        private UhdmNode? MapValue(AssignmentPatternExpressionSyntax pattern,UhdmNode map,ScopeContext scope,UhdmNode parent,SourceManager sm) => pattern.Pattern switch
        {
            StructuredAssignmentPatternSyntax entries => MapPattern(map,null,entries,scope,parent,sm),
            SimpleAssignmentPatternSyntax { Items.Count: 0 } => EmptyMap(pattern,parent,sm),
            _ => null,
        };

        // '{} clears a map, a queue or a dynamic array. A zero-width scalar
        // would lose the replacement operation and retain stale defaults.
        private UhdmNode EmptyMap(ExpressionSyntax syntax,UhdmNode parent,SourceManager sm)
        {
            var op=db.Create(UhdmObjectType.Operation);
            op.Parent=parent;
            SetLoc(op,syntax,sm);
            op.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
            return op;
        }

        // Stage every key and value in an assignment-pattern operation.
        // The consumer builds a fresh map before replacing old storage.
        private UhdmNode MapPattern(UhdmNode map,UhdmNode? lhs,StructuredAssignmentPatternSyntax pattern,
            ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            var op=db.Create(UhdmObjectType.Operation);
            op.Parent=parent;
            SetLoc(op,pattern,sm);
            op.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
            if (lhs!=null) completePairAccess.Add(lhs);
            HashSet<string> seen=new(StringComparer.Ordinal);
            bool Emit(ExpressionSyntax left,ExpressionSyntax? right,ExpressionSyntax value)
            {
                // A typed positional record is a single map value. A nested
                // untyped pattern still belongs to the paired-key path below.
                if (value is AssignmentPatternExpressionSyntax &&
                    !(value is AssignmentPatternExpressionSyntax {Type:NamedTypeSyntax named,Pattern:SimpleAssignmentPatternSyntax fields} &&
                      scope.LookupTypedef(ExtractNameText(named.Name)) is { } record && IsIteratorRecord(record) &&
                      map.ObjectType==UhdmObjectType.ArrayVar && map.GetFieldList("Variables").FirstOrDefault()?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")==record.Typespec &&
                      fields.Items.Nodes.Count()==record.Typespec!.GetFieldList("Members").Count &&
                      fields.Items.Nodes.All(item=>DecimalArgument(item)!=null))) return false;
                if (fixedMapRows.ContainsKey(map) ||
                    PatternKey(map,left,right,scope,op,sm) is not { } key ||
                    !seen.Add(key.GetFieldString("VpiValue"))) return false;
                op.AddListRef("Operands",key);
                op.AddListRef("Operands",LowerExpr(value,scope,op,sm));
                return true;
            }
            // The value of a map whose elements are structures or packed rows is a pattern for one of them, not for a row of the map.
            var record=pairedKeys.ContainsKey(map) || fixedMapRows.ContainsKey(map) || nestedAxes.ContainsKey(map) ? null : ElementType(map);
            bool Whole(ExpressionSyntax value) => record is not null && StripParens(value) is AssignmentPatternExpressionSyntax {Type:null};
            UhdmNode? fallback=null;
            foreach (var item in pattern.Items.Nodes)
            {
                if (item.Key.Kind==SyntaxKind.DefaultPatternKeyExpression)
                {
                    // A default is a missing-key value. The reader expects a
                    // terminal tag, never a synthetic key or an extra row.
                    if (fallback!=null || pairedKeys.ContainsKey(map) || stringAxes.ContainsKey(map) ||
                        item.Expr is AssignmentPatternExpressionSyntax && !Whole(item.Expr))
                    {
                        AddError($"VFE_UNSUPPORTED_MAP_PATTERN {op.File}:{op.LineNo} duplicate or unsupported default for {map.Name}");
                        continue;
                    }
                    fallback=db.Create(UhdmObjectType.TaggedPattern);
                    fallback.Parent=op;
                    SetLoc(fallback,item.Key,sm);
                    fallback.SetString("VpiName","default");
                    fallback.SetRef("Pattern",Whole(item.Expr) ? LowerTyped(item.Expr,record,scope,fallback,sm) : LowerExpr(item.Expr,scope,fallback,sm));
                    continue;
                }
                if (Whole(item.Expr))
                {
                    if (PatternKey(map,item.Key,null,scope,op,sm) is { } key && seen.Add(key.GetFieldString("VpiValue")))
                    {
                        op.AddListRef("Operands",key);
                        op.AddListRef("Operands",LowerTyped(item.Expr,record,scope,op,sm));
                        continue;
                    }
                }
                else if (item.Expr is AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax nested})
                {
                    if (nested.Items.Nodes.All(child=>Emit(item.Key,child.Key,child.Expr))) continue;
                }
                else if (Emit(item.Key,null,item.Expr)) continue;
                AddError($"VFE_UNSUPPORTED_MAP_PATTERN {op.File}:{op.LineNo} invalid or duplicate key for {map.Name}");
            }
            if (fallback!=null) op.AddListRef("Operands",fallback);
            return op;
        }
    }
}
