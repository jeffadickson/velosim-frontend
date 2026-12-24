using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Unpacked records carry storage per member, including
        // the member's own array axes. Never size this as one packed word.
        // A fixed matrix inside a nonrandom record has the same physical
        // layout as a standalone class array. Keep both source bounds.
        private readonly Dictionary<UhdmNode,StructUnionTypeSyntax> matrixLayouts=new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode,StructUnionTypeSyntax> columnTypes=new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode,Dictionary<string,UhdmNode>> columns=new(ReferenceEqualityComparer.Instance);

        private sealed record FieldAxes(UhdmNode Root,string Name,int Outer,int Inner,long? InnerExtent);
        private readonly Dictionary<UhdmNode,FieldAxes> fieldAxes=new(ReferenceEqualityComparer.Instance);
        // Each fixed owner has its own sparse dictionary and default.
        // Bound expansion so an untrusted extent cannot inflate the graph.
        private readonly Dictionary<UhdmNode,UhdmNode[]> mapBanks=new(ReferenceEqualityComparer.Instance);
        private bool EmitColumns(StructUnionTypeSyntax syntax,DeclaratorSyntax decl,TypeInfo type,
            ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (decl.Dimensions.Count>2 || decl.Initializer!=null || scope.Decls.ContainsKey(decl.Name.ValueText)) return false;
            string name=decl.Name.ValueText;
            Dictionary<string,UhdmNode> fields=new(StringComparer.Ordinal);
            int outer=decl.Dimensions.Count;
            bool module=cls.ObjectType==UhdmObjectType.ModuleInst;
            UhdmNode? scalar=null;
            List<(UhdmNode Field,int Inner,long? InnerExtent)> members=[];
            foreach (var group in syntax.Members.Items)
            {
                if (!group.RandomQualifier.IsEmpty && group.RandomQualifier.Kind!=TokenKind.RandKeyword) return false;
                bool draw=!group.RandomQualifier.IsEmpty;
                var ti=ResolveDataType(group.Type,scope,cls,sm);
                if (module && !group.RandomQualifier.IsEmpty) return false;
                if (ti.Width is <1 or >32 || ti.VarKind is not (UhdmObjectType.BitVar or UhdmObjectType.IntVar) &&
                    !(module && ti.VarKind==UhdmObjectType.IntegerVar)) return false;
                foreach (var leaf in group.Declarators.Nodes)
                {
                    int inner=leaf.Dimensions.Count+(ti.AliasKind!=null ? 1 : 0);
                    if (leaf.Initializer!=null || (!module && outer+inner==0) || module && inner>1 || outer!=0 && (inner>1 || ti.AliasKind!=null)) return false;
                    var storage=outer==0 ? leaf : new DeclaratorSyntax(leaf.Name,
                        new SyntaxList<VariableDimensionSyntax>(decl.Dimensions.Items.Concat(leaf.Dimensions.Items).ToArray()),null);
                    var id=leaf.Name.ValueText;
                    if (outer==1 && inner==1 && leaf.Dimensions[0].Specifier is RangeDimensionSpecifierSyntax
                        {Selector:BitSelectSyntax {Expr.Kind:SyntaxKind.StringType}})
                    {
                        if (EvalDimRange(decl.Dimensions[0],scope,false) is not {Left:0,Right:>=0 and <64} ownerRange ||
                            ti.VarKind!=UhdmObjectType.IntVar || !ti.IsSigned) return false;
                        var bank=new UhdmNode[ownerRange.Right+1];
                        for (int row=0;row<bank.Length;row++)
                        {
                            var entry=EmitSignalDecl(scope,cls,FormattableString.Invariant($"{name}[{row}].{id}"),ti,false,leaf,false,sm);
                            entry.SetBool("VpiAutomatic",true);
                            entry.SetInt("VpiRandType",draw ? 2 : 1);
                            entry.SetBool("VpiIsRandomized",draw);
                            bank[row]=entry;
                        }
                        if (!fields.TryAdd(id,bank[0])) return false;
                        mapBanks.Add(bank[0],bank);
                        members.Add((bank[0],1,null));
                        continue;
                    }
                    var field=EmitSignalDecl(scope,cls,name+"."+id,ti,false,storage,false,sm,recordColumn:true);
                    if (inner==0) scalar??=field;
                    long? extent=inner==1 && leaf.Dimensions.Count==1 &&
                        EvalDimRange(leaf.Dimensions[0],scope,false) is {Left:0,Right:>=0 and <4096} fixedAxis ?
                            fixedAxis.Right+1 : null;
                    members.Add((field,inner,extent));
                    if (!fields.TryAdd(id,field)) return false;
                    if (module) continue; // No class lifetime or random-field metadata.
                    field.SetBool("VpiAutomatic",true);
                    field.SetInt("VpiRandType",draw ? 2 : 1);
                    field.SetBool("VpiIsRandomized",draw);
                    if (outer!=0)
                    {
                        var identity=db.Create(UhdmObjectType.Attribute);
                        identity.Parent=field;
                        identity.SetString("VpiName","vfe.record_columns.1");
                        identity.SetString("VpiValue",name);
                        field.AddListRef("Attributes",identity);
                    }
                    if (draw && field.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiAssocArray)
                    {
                        var tag=db.Create(UhdmObjectType.Attribute);
                        tag.Parent=field;
                        tag.SetString("VpiName",field.GetFieldInt("VpiArrayType")==UhdmVpi.VpiStaticArray ?
                            "vfe.fixed_sequence.1" : "vfe.unbounded_sequence.1");
                        field.AddListRef("Attributes",tag);
                    }
                }
            }
            if (fields.Count==0 || outer>0 && scalar==null && !(fields.Count==1 && sparseRows.Contains(fields.Values.First()))) return false;
            var root=scalar ?? fields.Values.First();
            foreach (var (field,inner,extent) in members)
                fieldAxes.Add(field,new(root,name,outer,inner,extent));
            if (outer>0 && scope.LookupArrayDims(root.Name) is { } axes) scope.ArrayDims[name]=axes;
            columns.Add(root,fields);
            scope.Decls[name]=root;
            scope.DeclTypes[name]=type;
            return true;
        }

        // The parser uses names in foreach lists and expression chains
        // in predicates. Resolve both against the same lexical declaration.
        private sealed record ColumnUse(UhdmNode Field,ElementSelectSyntax[] Outer,ElementSelectSyntax[] Inner);
        private ColumnUse? ColumnPath(ExpressionSyntax expr,ScopeContext scope)
        {
            if (columns.Count==0 || expr is not (MemberAccessExpressionSyntax or ScopedNameSyntax or ElementSelectExpressionSyntax)) return null;
            List<ElementSelectSyntax> inside=[];
            while (expr is ElementSelectExpressionSyntax pick) { inside.Add(pick.Select); expr=pick.Left; }
            ExpressionSyntax owner;
            string member;
            if (expr is MemberAccessExpressionSyntax m) { owner=m.Left; member=m.Name.ValueText; }
            else if (expr is ScopedNameSyntax {Separator.Kind:TokenKind.Dot} sc)
            {
                owner=sc.Left;
                if (sc.Right is IdentifierNameSyntax id) member=id.Identifier.ValueText;
                else if (sc.Right is IdentifierSelectNameSyntax sel)
                {
                    member=sel.Identifier.ValueText;
                    inside.AddRange(sel.Selectors.Items.Reverse());
                }
                else return null;
            }
            else return null;
            inside.Reverse();
            List<ElementSelectSyntax> outside=[];
            while (owner is ElementSelectExpressionSyntax index) { outside.Add(index.Select); owner=index.Left; }
            string name;
            // Explicit this bypasses block locals and method arguments.
            if (owner is ScopedNameSyntax {Left.Kind:SyntaxKind.ThisHandle,Separator.Kind:TokenKind.Dot,Right:IdentifierNameSyntax} ||
                owner is MemberAccessExpressionSyntax {Left.Kind:SyntaxKind.ThisHandle})
            {
                while (scope.ScopeNode?.ObjectType!=UhdmObjectType.ClassDefn)
                {
                    if (scope.Parent==null) return null;
                    scope=scope.Parent;
                }
                name=owner is ScopedNameSyntax path ? ((IdentifierNameSyntax)path.Right).Identifier.ValueText
                    : ((MemberAccessExpressionSyntax)owner).Name.ValueText;
            }
            else if (owner is IdentifierNameSyntax root) name=root.Identifier.ValueText;
            else if (owner is IdentifierSelectNameSyntax indexed)
            {
                name=indexed.Identifier.ValueText;
                outside.AddRange(indexed.Selectors.Items.Reverse());
            }
            else return null;
            outside.Reverse();
            if (scope.LookupDecl(name) is not { } head || !columns.TryGetValue(head,out var fields) ||
                !fields.TryGetValue(member,out var field)) return null;
            return new(field,outside.ToArray(),inside.ToArray());
        }

        private UhdmNode? ColumnBlock(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            List<(InsideExpressionSyntax Set,UhdmNode Field,ElementSelectSyntax[]? Key)> terms=[];
            static string[] Indices(LoopConstraintSyntax loop) =>
                loop.LoopList.LoopVariables.Nodes.Select(x=>x is IdentifierNameSyntax v ? v.Identifier.ValueText : "").ToArray();
            static bool Same(ElementSelectSyntax[] selectors,string[] names) =>
                selectors.Length==names.Length && selectors.Select((s,i)=>s.Selector is BitSelectSyntax
                    {Expr:IdentifierNameSyntax id} && id.Identifier.ValueText==names[i]).All(x=>x);
            foreach (var item in body.Items.Items)
            {
                UhdmNode? owner=null;
                string[] outside=[];
                var entry=item;
                if (item is LoopConstraintSyntax outer && outer.LoopList.ArrayName is IdentifierNameSyntax root)
                {
                    owner=scope.LookupDecl(root.Identifier.ValueText);
                    outside=Indices(outer);
                    if (outside.Length==0 || outside.Contains("") || owner==null || !columns.ContainsKey(owner) || outside.Length!=fieldAxes[owner].Outer ||
                        outside.Contains(root.Identifier.ValueText)) return null;
                    entry=outer.Constraints;
                }
                if (owner!=null && entry is ConstraintBlockSyntax group)
                {
                    foreach (var child in group.Items.Items)
                    {
                        if (child is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty ||
                            term.Expr is not InsideExpressionSyntax test || test.Ranges.ValueRanges.Count==0 ||
                            ColumnPath(test.Expr,scope) is not {Field:var map,Outer:var selected,Inner.Length:1} path ||
                            !mapBanks.TryGetValue(map,out var bank) || map.GetFieldInt("VpiRandType")!=2 ||
                            fieldAxes[map].Root!=owner || !Same(selected,outside)) return null;
                        foreach (var each in bank) terms.Add((test,each,path.Inner));
                    }
                    continue;
                }
                var loop=entry as LoopConstraintSyntax;
                if ((loop?.Constraints ?? entry) is not ExpressionConstraintSyntax c || !c.Soft.IsEmpty ||
                    c.Expr is not InsideExpressionSyntax set ||
                    ColumnPath(set.Expr,scope) is not {Field:var field,Outer:var prefix,Inner:var sel} || field.Parent!=cls ||
                    field.GetFieldInt("VpiRandType")!=2 || set.Ranges.ValueRanges.Count==0) return null;
                var layout=fieldAxes[field];
                if (layout.Outer!=outside.Length || owner!=null && owner!=layout.Root || !Same(prefix,outside)) return null;
                string[] inside=[];
                if (loop!=null)
                {
                    if (ColumnPath(loop.LoopList.ArrayName,scope) is not {Field:var receiver,Outer:var first,Inner.Length:0} ||
                        receiver!=field || !Same(first,outside)) return null;
                    inside=Indices(loop);
                }
                var names=outside.Concat(inside).ToArray();
                if (names.Contains("") || names.Contains(layout.Name) || names.Distinct().Count()!=names.Length) return null;
                if (mapBanks.ContainsKey(field)) return null;
                if (inside.Length==layout.Inner && Same(sel,inside)) terms.Add((set,field,null));
                else if (owner==null && loop==null && associativeKeys.ContainsKey(field)) terms.Add((set,field,sel));
                else return null;
            }
            if (terms.Count==0) return null;
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.hard_intervals.3");
            block.AddListRef("Attributes",tag);
            foreach (var (set,field,key) in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,set,sm);
                op.SetInt("VpiOpType",UhdmVpi.VpiInsideOp);
                var access=db.Create(UhdmObjectType.SysFuncCall);
                access.Parent=op;
                access.SetString("VpiName",key==null ? "vfe.array.each" : "vfe.array.key");
                access.AddListRef("Tf_call_args",MakeRefObj(field.Name,field,access));
                if (key!=null)
                {
                    if (LiteralKey(field,key,scope,access,sm) is not { } literal) return null;
                    access.AddListRef("Tf_call_args",literal);
                }
                op.AddListRef("Operands",access);
                foreach (var value in set.Ranges.ValueRanges.Nodes)
                {
                    var pair=value as ValueRangeExpressionSyntax;
                    if (pair!=null && pair.Op.Kind!=TokenKind.Colon ||
                        DecimalArgument(pair?.Left ?? value) is not int lo ||
                        DecimalArgument(pair?.Right ?? value) is not int hi || hi<lo) return null;
                    var range=db.Create(UhdmObjectType.Range);
                    range.Parent=op;
                    range.SetRef("Left_expr",MakeUIntConst(lo,32,true));
                    range.SetRef("Right_expr",MakeUIntConst(hi,32,true));
                    op.AddListRef("Operands",range);
                }
                block.AddListRef("Constraint_items",op);
            }
            return block;
        }

        // Select a row only through a side-effect-free index. Out-of-range
        // reads use the int default and out-of-range writes touch no map.
        private UhdmNode? BankAccess(ExpressionSyntax expr,ScopeContext scope,UhdmNode parent,SourceManager sm,bool store)
        {
            if (mapBanks.Count==0) return null;
            var put=store ? expr as BinaryExpressionSyntax : null;
            if (store && put?.Kind!=SyntaxKind.AssignmentExpression) return null;
            var query=expr as InvocationExpressionSyntax;
            var method=query?.Left as MemberAccessExpressionSyntax;
            if (ColumnPath(put?.Left ?? method?.Left ?? expr,scope) is not { } path ||
                !mapBanks.TryGetValue(path.Field,out var rows)) return null;
            UhdmNode Reject()
            {
                var invalid=db.Create(store ? UhdmObjectType.UnsupportedStmt : UhdmObjectType.UnsupportedExpr);
                invalid.Parent=parent;
                SetLoc(invalid,expr,sm);
                AddError($"VFE_UNSUPPORTED_RECORD_MAP {invalid.File}:{invalid.LineNo} {path.Field.Name}");
                return invalid;
            }
            if (path.Outer.Length!=1 || path.Outer[0].Selector is not BitSelectSyntax bit ||
                bit.Expr is not IdentifierNameSyntax && DecimalArgument(bit.Expr)==null || path.Inner.Length>1) return Reject();
            UhdmNode Match(int row,UhdmNode owner)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=owner;
                op.SetInt("VpiOpType",UhdmVpi.VpiEqOp);
                op.AddListRef("Operands",LowerExpr(bit.Expr,scope,op,sm));
                op.AddListRef("Operands",MakeUIntConst(row,32,true));
                return op;
            }
            UhdmNode Value(UhdmNode map,UhdmNode owner)
            {
                if (path.Inner.Length==1 && method==null)
                    return LowerSelectorsOnDecl(map.Name,map,path.Inner,expr,scope,owner,sm);
                if (path.Inner.Length==0 && method?.Name.ValueText=="exists" &&
                    query?.Arguments?.Parameters.Count==1 && query.Arguments.Parameters.FirstNode is OrderedArgumentSyntax arg &&
                    UnwrapPropExpr(arg.Expr) is { } key)
                {
                    var call=db.Create(UhdmObjectType.MethodFuncCall);
                    SetLoc(call,expr,sm);
                    call.Parent=owner;
                    call.SetString("VpiName","exists");
                    call.SetRef("Prefix",MakeRefObj(map.Name,map,call));
                    call.AddListRef("Tf_call_args",LowerExpr(key,scope,call,sm));
                    return call;
                }
                return Reject();
            }
            if (put==null)
            {
                var choice=MakeUIntConst(0,32,true);
                for (int row=rows.Length-1;row>=0;--row)
                {
                    var mux=db.Create(UhdmObjectType.Operation);
                    SetLoc(mux,expr,sm);
                    mux.SetInt("VpiOpType",UhdmVpi.VpiConditionOp);
                    mux.AddListRef("Operands",Match(row,mux));
                    mux.AddListRef("Operands",Value(rows[row],mux));
                    choice.Parent=mux;
                    mux.AddListRef("Operands",choice);
                    choice=mux;
                }
                choice.Parent=parent;
                return choice;
            }
            var block=db.Create(UhdmObjectType.Begin);
            block.Parent=parent;
            SetLoc(block,expr,sm);
            for (int row=0;row<rows.Length;row++)
            {
                var branch=db.Create(UhdmObjectType.IfStmt);
                branch.Parent=block;
                branch.SetRef("VpiCondition",Match(row,branch));
                block.AddListRef("Stmts",branch);
                var assign=db.Create(UhdmObjectType.Assignment);
                assign.Parent=branch;
                SetLoc(assign,expr,sm);
                assign.SetBool("VpiBlocking",true);
                branch.SetRef("VpiStmt",assign);
                var map=rows[row];
                var lhs=path.Inner.Length==0 ? MakeRefObj(map.Name,map,assign) : Value(map,assign);
                assign.SetRef("Lhs",lhs);
                if (path.Inner.Length==1) assign.SetRef("Rhs",LowerExpr(put.Right,scope,assign,sm));
                else if (put.Right is AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax items})
                    assign.SetRef("Rhs",MapPattern(map,lhs,items,scope,assign,sm));
                else return Reject();
            }
            return block;
        }

        // Only accept complete, side-effect-free record constructors. A
        // resize or push updates every member, including non-rand state.
        private UhdmNode? ColumnChange(ExpressionSyntax expr,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (columns.Count==0) return null;
            bool resize=expr is BinaryExpressionSyntax {Kind:SyntaxKind.AssignmentExpression,Right:NewArrayExpressionSyntax};
            var name=expr switch
            {
                BinaryExpressionSyntax {Left:IdentifierNameSyntax a} when resize=>a.Identifier.ValueText,
                InvocationExpressionSyntax {Left:MemberAccessExpressionSyntax {Left:IdentifierNameSyntax a} m}
                    when m.Name.ValueText=="push_back"=>a.Identifier.ValueText,
                _=>""
            };
            if (name=="" || scope.LookupDecl(name) is not { } head || !columns.TryGetValue(head,out var fields) ||
                fieldAxes[head].Outer!=1) return null;
            var block=db.Create(UhdmObjectType.Begin);
            block.Parent=parent;
            SetLoc(block,expr,sm);
            if (resize && expr is BinaryExpressionSyntax {Right:NewArrayExpressionSyntax {Initializer:null} size} &&
                DecimalArgument(size.SizeExpr)!=null && head.GetFieldInt("VpiArrayType")==UhdmVpi.VpiDynamicArray)
            {
                foreach (var field in fields.Values)
                {
                    var assign=db.Create(UhdmObjectType.Assignment);
                    assign.Parent=block;
                    SetLoc(assign,expr,sm);
                    assign.SetBool("VpiBlocking",true);
                    assign.SetRef("Lhs",MakeRefObj(field.Name,field,assign));
                    assign.SetRef("Rhs",LowerExpr(size,scope,assign,sm));
                    block.AddListRef("Stmts",assign);
                }
                return block;
            }
            static bool Simple(ExpressionSyntax x) => DecimalArgument(x)!=null || x is IdentifierNameSyntax ||
                x is BinaryExpressionSyntax {Kind:SyntaxKind.AddExpression} add && Simple(add.Left) && Simple(add.Right);
            if (expr is InvocationExpressionSyntax {Arguments.Parameters.Count:1} call &&
                head.GetFieldInt("VpiArrayType")==UhdmVpi.VpiQueueArray &&
                call.Arguments.Parameters.FirstNode is OrderedArgumentSyntax arg &&
                UnwrapPropExpr(arg.Expr) is AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax pattern})
            {
                HashSet<string> bound=new(StringComparer.Ordinal);
                foreach (var item in pattern.Items.Nodes)
                {
                    if (item.Key is not IdentifierNameSyntax id || !bound.Add(id.Identifier.ValueText) ||
                        !fields.TryGetValue(id.Identifier.ValueText,out var field)) return null;
                    var push=db.Create(UhdmObjectType.MethodTaskCall);
                    SetLoc(push,item,sm);
                    push.Parent=block;
                    push.SetString("VpiName","push_back");
                    push.SetRef("Prefix",MakeRefObj(field.Name,field,push));
                    if (fieldAxes[field].Inner==0 && Simple(item.Expr))
                        push.AddListRef("Tf_call_args",LowerExpr(item.Expr,scope,push,sm));
                    else if (item.Expr is AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax items} row &&
                        items.Items.Nodes.Count()==fieldAxes[field].InnerExtent && items.Items.Nodes.All(Simple))
                        push.AddListRef("Tf_call_args",RowPattern(row,scope,push,sm));
                    else return null;
                    block.AddListRef("Stmts",push);
                }
                if (bound.Count==fields.Count) return block;
            }
            return null;
        }
    }
}
