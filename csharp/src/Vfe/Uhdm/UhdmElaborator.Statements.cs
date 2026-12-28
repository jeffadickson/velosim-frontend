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
        // Only the innermost generated loop represents the source jump target.
        // Allocate an escape bit lazily, so ordinary foreach costs no extra storage.
        private readonly Dictionary<UhdmNode,Func<UhdmNode>> foreachExits=new(ReferenceEqualityComparer.Instance);

        private UhdmNode SetForeachExit(UhdmNode owner,UhdmNode flag,int value)
        {
            var write=db.Create(UhdmObjectType.Assignment);
            write.Parent=owner;
            write.SetBool("VpiBlocking",true);
            write.SetRef("Lhs",MakeRefObj(flag.Name,flag,write));
            var rhs=MakeUIntConst(value,32,true);
            rhs.Parent=write;
            write.SetRef("Rhs",rhs);
            return write;
        }

        private readonly Dictionary<UhdmNode,(long Left,long Right)[]> packedFieldAxes=new(ReferenceEqualityComparer.Instance);

        // Foreach parses dotted names as ScopedNameSyntax. Walk the same
        // record typespec chain used for ordinary member reads. Static
        // bounds must never erase a receiver expression with side effects.
        private (long Left,long Right)[]? PackedForeachAxes(ExpressionSyntax path,ScopeContext scope,SourceManager? sm,ConstEvalFrame? frame=null)
        {
            Stack<string> fields=[];
            while (path is ScopedNameSyntax {Separator.Kind:TokenKind.Dot,Right:IdentifierNameSyntax field} part)
            {
                fields.Push(field.Identifier.ValueText);
                path=part.Left;
            }
            if (fields.Count==0 || path is not (IdentifierNameSyntax or IdentifierSelectNameSyntax)) return null;
            var record=ResolveExprStructTypespec(path,scope);
            while (fields.TryPop(out var name) && record!=null && record.GetFieldBool("VpiPacked"))
            {
                var member=record.GetFieldList("Members").FirstOrDefault(m=>m.Name==name);
                if (member==null) return null;
                if (fields.Count==0 && packedFieldAxes.TryGetValue(member,out var axes))
                {
                    string root=path is IdentifierSelectNameSyntax array ? array.Identifier.ValueText : ((IdentifierNameSyntax)path).Identifier.ValueText;
                    int rank=scope.LookupArrayDims(root)?.Dims.Length ?? 0;
                    bool valid=path is IdentifierSelectNameSyntax pick
                        ? rank>0 && pick.Selectors.Count==rank && pick.Selectors.Items.All(s=>
                            s.Selector is BitSelectSyntax bit && (bit.Expr is LiteralExpressionSyntax ||
                            bit.Expr is IdentifierNameSyntax id && (frame?.Vars.ContainsKey(id.Identifier.ValueText)==true ||
                                scope.LookupDecl(id.Identifier.ValueText)!=null ||
                                scope.LookupWideParam(id.Identifier.ValueText)!=null)))
                        : rank==0;
                    if (!valid)
                    {
                        if (sm==null) return null;
                        var loc=path.FirstToken()!.Location;
                        AddError($"VFE_UNSUPPORTED_FOREACH {sm.GetFileName(loc)}:{sm.GetLineNumber(loc)} expected simple fixed record selection");
                    }
                    return axes;
                }
                record=UnwrapToStructTypespec(member.GetFieldRef("Typespec"));
            }
            return null;
        }

        // The axes of a fixed array or a packed variable that an object, a virtual interface or another instance holds,
        // or of a structure member declared with fixed unpacked dimensions.
        private (ArrayDim[] Unpacked,(long Left,long Right)[] Packed)? MemberAxes(ExpressionSyntax array,ScopeContext scope)
        {
            // The dimensions left after the selected ones, as in item.rows[i].
            int selected=0;
            if (array is ScopedNameSyntax { Separator.Kind:TokenKind.Dot, Right:IdentifierSelectNameSyntax row } path &&
                row.Selectors.Items.All(s=>s.Selector is BitSelectSyntax))
            {
                selected=row.Selectors.Count;
                array=new ScopedNameSyntax(path.Left,path.Separator,new IdentifierNameSyntax(row.Identifier));
            }
            if (MemberHome(array,scope) is var (home,name))
            {
                if (home.LookupDecl(name) is not { } variable || sequenceAxes.ContainsKey(variable) || columns.ContainsKey(variable) ||
                    variable.GetFieldInt("VpiArrayType") is not (0 or UhdmVpi.VpiStaticArray) || home.LookupDeclType(name) is not { AliasKind:null } own) return null;
                var bits=own.PackedDims ?? (own.HasExplicitRange ? [(own.Left,own.Right)] :
                    UnwrapRefTypespec(own.Typespec) is { } type && IsIntegralTypespec(type) && own.Width>1 ? [(own.Width-1,0)] : []);
                var outer=home.LookupArrayDims(name)?.Dims ?? [];
                return selected<=outer.Length ? (outer[selected..],bits) : selected<=outer.Length+bits.Length ? ([],bits[(selected-outer.Length)..]) : null;
            }
            if (selected>0) return null;
            if (TypeOfOperand(array,scope) is not { Type.AliasKind:null, Declarator:{ Dimensions.Count:>0 } member } field) return null;
            var axes=new ArrayDim[member.Dimensions.Count];
            long stride=1;
            for (int i=axes.Length-1;i>=0;i--)
            {
                if (EvalDimRange(member.Dimensions[i],scope,false) is not var (left,right)) return null;
                axes[i]=new(left,right,Math.Min(left,right),Math.Abs(left-right)+1,stride);
                stride*=axes[i].Length;
            }
            return (axes,field.Type.PackedDims ?? (field.Type.HasExplicitRange ? [(field.Type.Left,field.Type.Right)] : []));
        }

        private readonly Dictionary<(SyntaxNode Syntax, ScopeContext Anchor), (UhdmNode Node, ScopeContext Scope)> precreatedNamedBlocks = [];

        private static ScopeContext AnchorScope(ScopeContext scope)
        {
            var cur = scope;
            while (cur.Parent is not null && string.IsNullOrEmpty(cur.ScopeNode?.GetFieldString("VpiName")))
                cur = cur.Parent;
            return cur;
        }

        private void RegisterNamedBlock(ScopeContext scope, string name, UhdmNode blockNode, ScopeContext blockScope)
        {
            scope.NamedBlocks[name] = blockNode;
            scope.NamedBlockScopes[name] = blockScope;
            for (var anc = scope; anc is not null && string.IsNullOrEmpty(anc.ScopeNode?.GetFieldString("VpiName")); anc = anc.Parent)
            {
                if (anc.Parent is { } pScope)
                {
                    pScope.NamedBlocks.TryAdd(name, blockNode);
                    pScope.NamedBlockScopes.TryAdd(name, blockScope);
                }
            }
        }

        private void PreRegisterNamedBlocks(StatementSyntax? stmt, ScopeContext scope, SourceManager sm)
        {
            if (stmt is null) return;
            if (stmt is not BlockStatementSyntax && stmt.Label is { } lbl && !lbl.Name.IsEmpty)
            {
                string lname = lbl.Name.ValueText;
                var anchor = AnchorScope(scope);
                if (!precreatedNamedBlocks.TryGetValue((stmt, anchor), out var entry))
                {
                    var b = db.Create(UhdmObjectType.NamedBegin);
                    SetLoc(b, stmt, sm);
                    b.SetString("VpiName", lname);
                    var lblScope = new ScopeContext
                    {
                        AutomaticLocals = scope.AutomaticLocals,
                        ScopeNode = b,
                        Parent = scope,
                        HierPath = scope.HierPath + "." + lname,
                    };
                    RegisterNamedBlock(scope, lname, b, lblScope);
                    entry = (b, lblScope);
                    precreatedNamedBlocks[(stmt, anchor)] = entry;
                }
                PreRegisterNamedBlocksCore(stmt, entry.Scope, sm);
                return;
            }
            PreRegisterNamedBlocksCore(stmt, scope, sm);
        }

        private void PreRegisterNamedBlocksCore(StatementSyntax? stmt, ScopeContext scope, SourceManager sm)
        {
            if (stmt is null) return;
            switch (stmt)
            {
                case BlockStatementSyntax blk:
                {
                    Token? nameTok = (blk.BlockName is not null && !blk.BlockName.Name.IsEmpty)
                        ? blk.BlockName.Name
                        : (blk.Label is not null && !blk.Label.Name.IsEmpty ? blk.Label.Name : null);
                    bool hasName = nameTok is { IsEmpty: false };
                    ScopeContext blkScope;
                    if (hasName)
                    {
                        var anchor = AnchorScope(scope);
                        if (!precreatedNamedBlocks.TryGetValue((blk, anchor), out var entry))
                        {
                            bool isFork = blk.Kind == SyntaxKind.ParallelBlockStatement;
                            var b = db.Create(isFork ? UhdmObjectType.NamedFork : UhdmObjectType.NamedBegin);
                            SetLoc(b, blk, sm);
                            if (isFork)
                                b.SetInt("VpiJoinType", blk.End.Kind switch
                                {
                                    TokenKind.JoinNoneKeyword => UhdmVpi.VpiJoinNone,
                                    TokenKind.JoinAnyKeyword => UhdmVpi.VpiJoinAny,
                                    _ => UhdmVpi.VpiJoin,
                                });
                            b.SetString("VpiName", nameTok!.ValueText);
                            if (blk.EndBlockName is { } ebn && !ebn.Name.IsEmpty)
                                b.SetString("VpiEndLabel", ebn.Name.ValueText);
                            var createdScope = new ScopeContext
                            {
                                AutomaticLocals = scope.AutomaticLocals,
                                ScopeNode = b,
                                Parent = scope,
                                HierPath = scope.HierPath + "." + nameTok!.ValueText,
                            };
                            RegisterNamedBlock(scope, nameTok!.ValueText, b, createdScope);
                            entry = (b, createdScope);
                            precreatedNamedBlocks[(blk, anchor)] = entry;
                        }
                        blkScope = entry.Scope;
                    }
                    else
                    {
                        blkScope = new ScopeContext
                        {
                            AutomaticLocals = scope.AutomaticLocals,
                            ScopeNode = null,
                            Parent = scope,
                            HierPath = scope.HierPath,
                        };
                    }
                    foreach (var item in blk.Items.Items)
                    {
                        if (item is StatementSyntax sub)
                            PreRegisterNamedBlocks(sub, blkScope, sm);
                        else if (item is PackageImportDeclarationSyntax import)
                            Import(import, blkScope);
                    }
                    blkScope.DropImports();
                    break;
                }
                case TimingControlStatementSyntax tcs:
                    PreRegisterNamedBlocks(tcs.Statement, scope, sm);
                    break;
                case RandCaseStatementSyntax weighted:
                    foreach (var item in weighted.Items.Items)
                        PreRegisterNamedBlocks(item.Statement, scope, sm);
                    break;
                case ConditionalStatementSyntax cs:
                {
                    var c0 = cs.Predicate.Conditions.FirstNode;
                    bool KnownString(ExpressionSyntax v) =>
                        v.Kind is (SyntaxKind.StringLiteralExpression or SyntaxKind.IdentifierName) &&
                        EvalConstString(v, scope) is not null;
                    if (cs.Predicate.Conditions.Count == 1 && c0 is { MatchesClause: null, Expr: { } predicate } &&
                        (predicate is IdentifierNameSyntax ||
                         (predicate is BinaryExpressionSyntax b &&
                          b.Kind is (SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression) &&
                          KnownString(b.Left) && KnownString(b.Right))) &&
                        EvalConst(predicate, scope) is long cv)
                    {
                        if (cv != 0) PreRegisterNamedBlocks(cs.Statement, scope, sm);
                        else if (cs.ElseClause?.Clause is StatementSyntax esConst)
                            PreRegisterNamedBlocks(esConst, scope, sm);
                        break;
                    }
                    PreRegisterNamedBlocks(cs.Statement, scope, sm);
                    if (cs.ElseClause?.Clause is StatementSyntax es)
                        PreRegisterNamedBlocks(es, scope, sm);
                    break;
                }
                case CaseStatementSyntax cs:
                    foreach (var item in cs.Items.Items)
                    {
                        if (item is StandardCaseItemSyntax sci && sci.Clause is StatementSyntax st)
                            PreRegisterNamedBlocks(st, scope, sm);
                        else if (item is DefaultCaseItemSyntax dci && dci.Clause is StatementSyntax st2)
                            PreRegisterNamedBlocks(st2, scope, sm);
                        else if (item is PatternCaseItemSyntax pci)
                            PreRegisterNamedBlocks(pci.Statement, scope, sm);
                    }
                    break;
                case ForLoopStatementSyntax fl:
                    PreRegisterNamedBlocks(fl.Statement, scope, sm);
                    break;
                case ForeachLoopStatementSyntax fe:
                    PreRegisterNamedBlocks(fe.Statement, scope, sm);
                    break;
                case LoopStatementSyntax lp:
                    PreRegisterNamedBlocks(lp.Statement, scope, sm);
                    break;
                case WaitStatementSyntax wait:
                    PreRegisterNamedBlocks(wait.Statement, scope, sm);
                    break;
                case DoWhileStatementSyntax dw:
                    PreRegisterNamedBlocks(dw.Statement, scope, sm);
                    break;
                case ForeverStatementSyntax fs:
                    PreRegisterNamedBlocks(fs.Statement, scope, sm);
                    break;
                case ImmediateAssertionStatementSyntax ia:
                    if (ia.Action is not null)
                    {
                        if (ia.Action.Statement is not null and not EmptyStatementSyntax)
                            PreRegisterNamedBlocks(ia.Action.Statement, scope, sm);
                        if (ia.Action.ElseClause?.Clause is StatementSyntax es)
                            PreRegisterNamedBlocks(es, scope, sm);
                    }
                    break;
            }
        }

        private UhdmNode? LowerStmt(StatementSyntax? stmt, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (stmt is null) return null;
            if (stmt is not BlockStatementSyntax && stmt.Label is { } lbl && !lbl.Name.IsEmpty)
            {
                string lname = lbl.Name.ValueText;
                UhdmNode b;
                ScopeContext lblScope;
                if (precreatedNamedBlocks.Remove((stmt, AnchorScope(scope)), out var pre))
                {
                    (b, lblScope) = pre;
                    b.Parent = parent;
                    lblScope.Parent = scope;
                    lblScope.AutomaticLocals = scope.AutomaticLocals;
                    lblScope.HierPath = scope.HierPath + "." + lname;
                    RegisterNamedBlock(scope, lname, b, lblScope);
                }
                else
                {
                    b = db.Create(UhdmObjectType.NamedBegin);
                    b.Parent = parent;
                    SetLoc(b, stmt, sm);
                    b.SetString("VpiName", lname);
                    lblScope = new ScopeContext
                    {
                        AutomaticLocals = scope.AutomaticLocals,
                        ScopeNode = b,
                        Parent = scope,
                        HierPath = scope.HierPath + "." + lname,
                    };
                    RegisterNamedBlock(scope, lname, b, lblScope);
                }
                if (LowerStmtCore(stmt, lblScope, b, sm) is { } inner)
                    b.AddListRef("Stmts", inner);
                return b;
            }
            return LowerStmtCore(stmt, scope, parent, sm);
        }

        private UhdmNode? LowerStmtCore(StatementSyntax? stmt, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (stmt is null) return null;
            switch (stmt)
            {
                // Preserve operand-free child controls for scheduler consumers.
                case WaitForkStatementSyntax:
                case DisableForkStatementSyntax:
                case EmptyStatementSyntax:
                {
                    var n = db.Create(stmt.Kind switch
                    {
                        SyntaxKind.WaitForkStatement => UhdmObjectType.WaitFork,
                        SyntaxKind.DisableForkStatement => UhdmObjectType.DisableFork,
                        _ => UhdmObjectType.NullStmt,
                    });
                    n.Parent = parent;
                    SetLoc(n, stmt, sm);
                    if (stmt is not EmptyStatementSyntax && !scope.TimingOff)
                        RequireTiming(stmt.FirstToken(), sm, "a fork control statement");
                    return n;
                }
                case BlockStatementSyntax blk:
                {
                    Token? nameTok = (blk.BlockName is not null && !blk.BlockName.Name.IsEmpty)
                        ? blk.BlockName.Name
                        : (blk.Label is not null && !blk.Label.Name.IsEmpty ? blk.Label.Name : null);
                    bool hasName = nameTok is { IsEmpty: false };
                    bool blkStartTimingOff = scope.TimingOff;
                    ScanTimingPragmasFromToken(blk.Begin, sm, ref blkStartTimingOff);
                    scope.TimingOff = blkStartTimingOff;
                    bool isFork = blk.Kind == SyntaxKind.ParallelBlockStatement && !scope.TimingOff;
                    if (isFork) CheckForkTiming(blk, sm);
                    var kind = isFork
                        ? (hasName ? UhdmObjectType.NamedFork : UhdmObjectType.ForkStmt)
                        : (hasName ? UhdmObjectType.NamedBegin : UhdmObjectType.Begin);
                    UhdmNode b;
                    ScopeContext blkScope;
                    if (hasName && precreatedNamedBlocks.Remove((blk, AnchorScope(scope)), out var pre))
                    {
                        (b, blkScope) = pre;
                        b.Parent = parent;
                        blkScope.Parent = scope;
                        blkScope.AutomaticLocals = scope.AutomaticLocals;
                        blkScope.TimingOff = scope.TimingOff;
                        blkScope.HierPath = scope.HierPath + "." + nameTok!.ValueText;
                        RegisterNamedBlock(scope, nameTok!.ValueText, b, blkScope);
                    }
                    else
                    {
                        b = db.Create(kind);
                        b.Parent = parent;
                        SetLoc(b, blk, sm);
                        // Preserve the parent barrier independently of the block name.
                        if (isFork)
                            b.SetInt("VpiJoinType", blk.End.Kind switch
                            {
                                TokenKind.JoinNoneKeyword => UhdmVpi.VpiJoinNone,
                                TokenKind.JoinAnyKeyword => UhdmVpi.VpiJoinAny,
                                _ => UhdmVpi.VpiJoin,
                            });
                        if (hasName) b.SetString("VpiName", nameTok!.ValueText);
                        else AttachBlockName(b, blk);
                        if (blk.EndBlockName is { } ebn && !ebn.Name.IsEmpty)
                        {
                            // Unnamed Begin and ForkStmt objects have no end label field, and
                            // IEEE 1800-2023 9.3.4 only allows the label after a named block.
                            if (hasName) b.SetString("VpiEndLabel", ebn.Name.ValueText);
                            else AddError($"VFE_END_LABEL_WITHOUT_NAME {sm.GetFileName(ebn.Name.Location)}:{sm.GetLineNumber(ebn.Name.Location)} end label '{ebn.Name.ValueText}' on an unnamed block");
                        }
                        blkScope = new ScopeContext
                        {
                            AutomaticLocals = scope.AutomaticLocals,
                            TimingOff = scope.TimingOff,
                            ScopeNode = b,
                            Parent = scope,
                            HierPath = hasName ? scope.HierPath + "." + nameTok!.ValueText : scope.HierPath,
                        };
                        if (hasName)
                            RegisterNamedBlock(scope, nameTok!.ValueText, b, blkScope);
                    }
                    bool prevBlkTimingOff = blkScope.TimingOff;
                    var outerFork = detachedFork;
                    bool detaches = isFork && blk.End.Kind is TokenKind.JoinAnyKeyword or TokenKind.JoinNoneKeyword;
                    try
                    {
                    bool arrayStores=false;
                    foreach (var item in blk.Items.Items.SelectMany(i => SplitTaggedInitializers(i, blkScope.AutomaticLocals)))
                    {
                        bool itemTimingOff = blkScope.TimingOff;
                        if (item is TimingControlStatementSyntax tcsItem)
                            ScanTimingPragmas(tcsItem.TimingControl, sm, ref itemTimingOff);
                        else if (item is not BlockStatementSyntax)
                            ScanTimingPragmas(item, sm, ref itemTimingOff);
                        blkScope.TimingOff = itemTimingOff;
                        detachedFork = detaches && item is StatementSyntax ? blk.End.ValueText : outerFork;
                        if (item is TypedefDeclarationSyntax or ParameterDeclarationStatementSyntax)
                            ElaborateLocalDeclaration(item, blkScope, b, sm);
                        else if (item is PackageImportDeclarationSyntax import)
                            Import(import, blkScope, sm);
                        else if (item is DataDeclarationSyntax dd)
                        {
                            var ti = ResolveDataType(dd.Type, blkScope, b, sm);
                            bool isExplicitStatic = dd.Modifiers.Tokens.Any(q => q.Kind == TokenKind.StaticKeyword) &&
                                !dd.Modifiers.Tokens.Any(q => q.Kind == TokenKind.AutomaticKeyword);
                            bool lasting=dd.Modifiers.Tokens.Any(q=>q.Kind==TokenKind.StaticKeyword) ||
                                !blkScope.AutomaticLocals && !dd.Modifiers.Tokens.Any(q=>q.Kind==TokenKind.AutomaticKeyword);
                            foreach (var declared in dd.Declarators.Nodes)
                            {
                                bool deferred=arrayStores && !lasting && declared.Initializer!=null;
                                var d=deferred ? WithoutInitializer(declared) : declared;
                                var variable=EmitSignalDecl(blkScope,b,d.Name.ValueText,ti,false,d,false,sm,automatic:!lasting);
                                if (deferred) InitializeByStatement(declared,blkScope,b,sm);
                                else if (InitializeArray(variable,d,!lasting,blkScope,b,sm)) arrayStores=true;
                                MarkConstant(variable,dd);
                                if (sequenceAxes.ContainsKey(variable) &&
                                    dd.Modifiers.Tokens.Any(q=>q.Kind==TokenKind.AutomaticKeyword))
                                    AddError($"VFE_UNSUPPORTED_ARRAY_SHAPE {variable.File}:{variable.LineNo} automatic nested array {variable.Name}");
                                if (isExplicitStatic)
                                {
                                    var storage=db.Create(UhdmObjectType.Attribute);
                                    storage.Parent=variable;
                                    storage.SetString("VpiName","vfe.static_local.1");
                                    variable.AddListRef("Attributes",storage);
                                }
                                // A static queue owns its initializer. Emitting
                                // a block statement would reset it on reentry.
                                if (isExplicitStatic &&
                                    variable.ObjectType==UhdmObjectType.ArrayVar &&
                                    variable.GetFieldInt("VpiArrayType")==UhdmVpi.VpiQueueArray)
                                {
                                    if (d.Initializer?.Expr is AssignmentPatternExpressionSyntax
                                        {Type:null,Pattern:SimpleAssignmentPatternSyntax} pattern)
                                        variable.SetRef("Expr",RowPattern(pattern,blkScope,variable,sm));
                                    else if (d.Initializer?.Expr is ConcatenationExpressionSyntax values)
                                        variable.SetRef("Expr",QueueValues(values,blkScope,variable,sm));
                                }
                                bool activation=dd.Modifiers.Tokens.Any(q=>q.Kind==TokenKind.AutomaticKeyword) ||
                                    blkScope.AutomaticLocals && (variable.ObjectType!=UhdmObjectType.ArrayVar ||
                                    HasMapDomain(variable) || IsSequence(variable) && HasActivationStorage(variable,blkScope)) &&
                                    !dd.Modifiers.Tokens.Any(q=>q.Kind==TokenKind.StaticKeyword);
                                if (!activation && IsSequence(variable) && variable.GetFieldRef("Expr")?.ObjectType==UhdmObjectType.FuncCall)
                                    AddError($"VFE_ARRAY_RETURN {variable.File}:{variable.LineNo} static block call initializer for {variable.Name}");
                                if (activation)
                                    variable.SetBool("VpiAutomatic",true);
                                if (variable.ObjectType == UhdmObjectType.NamedEvent && d.Initializer?.Expr is { } evInit)
                                {
                                    var assign = db.Create(UhdmObjectType.Assignment);
                                    assign.Parent = b;
                                    SetLoc(assign, d, sm);
                                    assign.SetBool("VpiBlocking", true);
                                    assign.SetRef("Lhs", MakeRefObj(variable.Name, variable, assign));
                                    assign.SetRef("Rhs", LowerExpr(evInit, blkScope, assign, sm));
                                    b.AddListRef("Stmts", assign);
                                }
                            }
                        }
                        else if (item is StatementSyntax sub && LowerStmt(sub, blkScope, b, sm) is { } lowered)
                        {
                            b.AddListRef("Stmts", lowered);
                        }
                    }
                    }
                    finally
                    {
                        bool endTimingOff = blkScope.TimingOff;
                        ScanTimingPragmasFromToken(blk.End, sm, ref endTimingOff);
                        blkScope.TimingOff = endTimingOff;
                        scope.TimingOff = blkScope.TimingOff;
                        detachedFork = outerFork;
                    }
                    return b;
                }
                case TimingControlStatementSyntax tcs:
                {
                    bool tcTimingOff = scope.TimingOff;
                    ScanTimingPragmas(tcs.TimingControl, sm, ref tcTimingOff);
                    scope.TimingOff = tcTimingOff;
                    if (scope.TimingOff)
                    {
                        if (tcs.Statement is BlockStatementSyntax subBlk)
                        {
                            bool subOff = scope.TimingOff;
                            ScanTimingPragmasFromToken(subBlk.Begin, sm, ref subOff);
                            scope.TimingOff = subOff;
                        }
                        return LowerStmt(tcs.Statement, scope, parent, sm);
                    }
                    if (tcs.TimingControl is DelaySyntax dc)
                    {
                        LintIgnoredDelay("STMTDLY", dc.Hash, sm);
                        var node = db.Create(UhdmObjectType.DelayControl);
                        node.Parent = parent;
                        SetLoc(node, tcs, sm);
                        bool isCycle = dc.Kind == SyntaxKind.CycleDelay;
                        node.SetString("VpiDelay", (isCycle ? "##" : "#") + new SyntaxPrinter().Print(dc.DelayValue).ToString());
                        node.SetRef("Delay", LowerExpr(dc.DelayValue, scope, node, sm));
                        if (isCycle)
                        {
                            var cdAttr = db.Create(UhdmObjectType.Attribute);
                            cdAttr.Parent = node;
                            SetLoc(cdAttr, tcs, sm);
                            cdAttr.SetString("VpiName", "vfe.cycle_delay.1");
                            cdAttr.SetString("VpiValue", "1");
                            node.AddListRef("Attributes", cdAttr);
                        }
                        if (LowerStmt(tcs.Statement, scope, node, sm) is { } body) node.SetRef("Stmt", body);
                        return node;
                    }
                    if (tcs.TimingControl is OneStepDelaySyntax)
                    {
                        var node = db.Create(UhdmObjectType.DelayControl);
                        node.Parent = parent;
                        SetLoc(node, tcs, sm);
                        node.SetString("VpiDelay", "#1step");
                        if (LowerStmt(tcs.Statement, scope, node, sm) is { } body1s) node.SetRef("Stmt", body1s);
                        return node;
                    }
                    // The event control that heads an always block only names its trigger.
                    if (parent.ObjectType != UhdmObjectType.Always)
                        RequireTiming(tcs.FirstToken(), sm, "an event control inside a process");
                    var ec = db.Create(UhdmObjectType.EventControl);
                    ec.Parent = parent;
                    SetLoc(ec, tcs, sm);
                    if (tcs.TimingControl is EventControlWithExpressionSyntax ecwe && LowerEventExpr(ecwe.Expr, scope, ec, sm) is { } cond)
                        ec.SetRef("VpiCondition", cond);
                    else if (tcs.TimingControl is EventControlSyntax ecn)
                        ec.SetRef("VpiCondition", LowerEventName(ecn.EventName, scope, ec, sm));
                    var prevClock = currentProcClock;
                    if (parent.ObjectType == UhdmObjectType.Always &&
                        tcs.TimingControl is EventControlWithExpressionSyntax or EventControlSyntax)
                        currentProcClock = tcs.TimingControl;
                    try
                    {
                        if (LowerStmt(tcs.Statement, scope, ec, sm) is { } body2) ec.SetRef("Stmt", body2);
                    }
                    finally
                    {
                        currentProcClock = prevClock;
                    }
                    return ec;
                }
                case RandCaseStatementSyntax weighted:
                {
                    // Match the weighted CaseStmt representation used by
                    // randsequence. Keep explicit empty arms in the draw.
                    var node=db.Create(UhdmObjectType.CaseStmt);
                    node.Parent=parent;
                    SetLoc(node,weighted,sm);
                    node.SetInt("VpiRandType",2);
                    foreach (var item in weighted.Items.Items)
                    {
                        var arm=db.Create(UhdmObjectType.CaseItem);
                        arm.Parent=node;
                        SetLoc(arm,item,sm);
                        arm.AddListRef("VpiExprs",LowerExpr(item.Expr,scope,arm,sm));
                        if (LowerStmt(item.Statement,scope,arm,sm) is { } action) arm.SetRef("Stmt",action);
                        else AddError($"VFE_UNSUPPORTED_RANDCASE {arm.File}:{arm.LineNo} missing action");
                        node.AddListRef("Case_items",arm);
                    }
                    if (node.GetFieldList("Case_items").Count==0)
                        AddError($"VFE_UNSUPPORTED_RANDCASE {node.File}:{node.LineNo} no weighted arms");
                    return node;
                }
                case RandSequenceStatementSyntax seq:
                    return LowerRandomSequence(seq,scope,parent,sm);
                case ConditionalStatementSyntax matching when matching.Predicate.Conditions.Nodes.Any(c => c.MatchesClause is not null):
                    return LowerMatchingIf(matching, scope, parent, sm);
                case ConditionalStatementSyntax cs:
                {
                    var c0 = cs.Predicate.Conditions.FirstNode;
                    // Direct constant string equality needs no numeric sizing.
                    bool KnownString(ExpressionSyntax v) =>
                        v.Kind is (SyntaxKind.StringLiteralExpression or SyntaxKind.IdentifierName) &&
                        EvalConstString(v, scope) is not null;
                    if (cs.Predicate.Conditions.Count == 1 && c0 is { MatchesClause: null, Expr: { } predicate } &&
                        (predicate is IdentifierNameSyntax ||
                         (predicate is BinaryExpressionSyntax b &&
                          b.Kind is (SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression) &&
                          KnownString(b.Left) && KnownString(b.Right))) &&
                        EvalConst(predicate, scope) is long cv)
                    {
                        if (cv != 0) return LowerStmt(cs.Statement, scope, parent, sm);
                        if (cs.ElseClause?.Clause is StatementSyntax esConst)
                            return LowerStmt(esConst, scope, parent, sm);
                        var n = db.Create(UhdmObjectType.NullStmt);
                        n.Parent = parent;
                        SetLoc(n, cs, sm);
                        return n;
                    }
                    bool hasElse = cs.ElseClause is not null;
                    var node = db.Create(hasElse ? UhdmObjectType.IfElse : UhdmObjectType.IfStmt);
                    node.Parent = parent;
                    SetLoc(node, cs, sm);
                    if (cs.UniqueOrPriority.Kind is TokenKind.UniqueKeyword or TokenKind.Unique0Keyword)
                        node.SetInt("VpiQualifier", UhdmVpi.VpiUniqueQualifier);
                    else if (cs.UniqueOrPriority.Kind == TokenKind.PriorityKeyword)
                        node.SetInt("VpiQualifier", UhdmVpi.VpiPriorityQualifier);
                    AttachAttributes(node, cs.Attributes, scope, sm);
                    if (cs.UniqueOrPriority.Kind == TokenKind.Unique0Keyword)
                    {
                        var u0 = db.Create(UhdmObjectType.Attribute);
                        u0.Parent = node;
                        u0.SetString("VpiName", "vfe.unique0.1");
                        node.AddListRef("Attributes", u0);
                    }
                    node.SetRef("VpiCondition", LowerPredicate(cs.Predicate, scope, node, sm, out _));
                    if (LowerStmt(cs.Statement, scope, node, sm) is { } thenS) node.SetRef("VpiStmt", thenS);
                    if (hasElse && cs.ElseClause!.Clause is StatementSyntax es && LowerStmt(es, scope, node, sm) is { } elseS)
                        node.SetRef("VpiElseStmt", elseS);
                    return node;
                }
                case CaseStatementSyntax { MatchesOrInside.Kind: TokenKind.MatchesKeyword } matching:
                    return LowerMatchingCase(matching, scope, parent, sm);
                case CaseStatementSyntax cs:
                {
                    ExpressionSyntax condUnw = cs.Expr;
                    while (condUnw is ParenthesizedExpressionSyntax peC) condUnw = peC.Expression;
                    if (condUnw is TypeReferenceSyntax)
                    {
                        StatementSyntax? chosen = null;
                        StatementSyntax? defArm = null;
                        foreach (var item in cs.Items.Items)
                        {
                            if (item is DefaultCaseItemSyntax dci) defArm = dci.Clause as StatementSyntax;
                            else if (item is StandardCaseItemSyntax sci && chosen is null)
                            {
                                foreach (var e in sci.Expressions.Nodes)
                                {
                                    if (TryCompareTypeRefs(condUnw, e, scope, out bool eq) && eq)
                                    {
                                        chosen = sci.Clause as StatementSyntax;
                                        break;
                                    }
                                }
                            }
                        }
                        if ((chosen ?? defArm) is { } bodyArm)
                            return LowerStmt(bodyArm, scope, parent, sm);
                        var emptyBlk = db.Create(UhdmObjectType.Begin);
                        emptyBlk.Parent = parent;
                        SetLoc(emptyBlk, cs, sm);
                        return emptyBlk;
                    }
                    var node = db.Create(UhdmObjectType.CaseStmt);
                    node.Parent = parent;
                    SetLoc(node, cs, sm);
                    long ctype = cs.MatchesOrInside.Kind == TokenKind.InsideKeyword
                        ? UhdmVpi.VpiCaseInside
                        : cs.CaseKeyword.Kind switch
                        {
                            TokenKind.CaseZKeyword => UhdmVpi.VpiCaseZ,
                            TokenKind.CaseXKeyword => UhdmVpi.VpiCaseX,
                            _ => UhdmVpi.VpiCaseExact,
                        };
                    node.SetInt("VpiCaseType", ctype);
                    AttachAttributes(node, cs.Attributes, scope, sm);
                    // Only comment pragmas become synthesis checks. Verilator ignores the
                    // (* full_case *) attribute form, which stays a plain attribute here.
                    bool fullPragma = false, parallelPragma = false;
                    {
                        void ScanCasePragma(Token tok)
                        {
                            if (tok.IsEmpty || tok.TriviaList.Length == 0) return;
                            foreach (var tr in tok.TriviaList)
                            {
                                // A comment before a compiler directive belongs to the directive.
                                if (tr.Payload is SyntaxTrivia directive) SyntaxPrinter.VisitTokens(directive.Node, ScanCasePragma);
                                if (tr.Kind is not (TriviaKind.LineComment or TriviaKind.BlockComment)) continue;
                                if (tr.Payload is not RawTextTrivia rt) continue;
                                string txt = rt.Text;
                                if (!txt.Contains("synopsys", StringComparison.OrdinalIgnoreCase) &&
                                    !txt.Contains("synthesis", StringComparison.OrdinalIgnoreCase) &&
                                    !txt.Contains("pragma", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                if (System.Text.RegularExpressions.Regex.IsMatch(txt, @"\bfull_case\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                                    fullPragma = true;
                                if (System.Text.RegularExpressions.Regex.IsMatch(txt, @"\bparallel_case\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                                    parallelPragma = true;
                            }
                        }
                        ScanCasePragma(cs.CaseKeyword);
                        ScanCasePragma(cs.OpenParen);
                        ScanCasePragma(cs.CloseParen);
                        if (cs.Items.Items.Length > 0)
                        {
                            bool firstTok = true;
                            SyntaxPrinter.VisitTokens(cs.Items.Items[0], tok =>
                            {
                                if (!firstTok) return;
                                firstTok = false;
                                ScanCasePragma(tok);
                            });
                        }
                    }
                    if (options.CaseDirectives is { } directives)
                    {
                        string file = sm.GetFileName(cs.CaseKeyword.Location);
                        int line = sm.GetLineNumber(cs.CaseKeyword.Location);
                        foreach (var directive in directives)
                            if (directive.Covers(file, line))
                            {
                                fullPragma |= directive.Full;
                                parallelPragma |= !directive.Full;
                            }
                    }
                    if (fullPragma)
                    {
                        var fa = db.Create(UhdmObjectType.Attribute);
                        fa.Parent = node;
                        fa.SetString("VpiName", "vfe.synth_full_case.1");
                        fa.SetString("VpiValue", "1");
                        node.AddListRef("Attributes", fa);
                    }
                    if (parallelPragma)
                    {
                        var pa = db.Create(UhdmObjectType.Attribute);
                        pa.Parent = node;
                        pa.SetString("VpiName", "vfe.synth_parallel_case.1");
                        pa.SetString("VpiValue", "1");
                        node.AddListRef("Attributes", pa);
                    }
                    if (cs.UniqueOrPriority.Kind == TokenKind.Unique0Keyword)
                    {
                        var u0 = db.Create(UhdmObjectType.Attribute);
                        u0.Parent = node;
                        u0.SetString("VpiName", "vfe.unique0.1");
                        node.AddListRef("Attributes", u0);
                    }
                    long qual = cs.UniqueOrPriority.Kind switch
                    {
                        TokenKind.UniqueKeyword or TokenKind.Unique0Keyword => UhdmVpi.VpiUniqueQualifier,
                        TokenKind.PriorityKeyword => UhdmVpi.VpiPriorityQualifier,
                        _ when fullPragma && parallelPragma => UhdmVpi.VpiUniqueQualifier,
                        _ when fullPragma => UhdmVpi.VpiPriorityQualifier,
                        _ => UhdmVpi.VpiNoQualifier,
                    };
                    if (qual != UhdmVpi.VpiNoQualifier)
                        node.SetInt("VpiQualifier", qual);
                    node.SetRef("VpiCondition", LowerExpr(cs.Expr, scope, node, sm));
                    foreach (var item in cs.Items.Items)
                    {
                        var ci = db.Create(UhdmObjectType.CaseItem);
                        ci.Parent = node;
                        SetLoc(ci, item, sm);
                        if (item is StandardCaseItemSyntax sci)
                        {
                            foreach (var e in sci.Expressions.Nodes)
                            {
                                if (e is ValueRangeExpressionSyntax vre)
                                {
                                    // Preserve order and dynamic bounds without enumerating.
                                    var range = db.Create(UhdmObjectType.Range);
                                    range.Parent = ci;
                                    SetLoc(range, e, sm);
                                    range.SetRef("Left_expr", LowerExpr(vre.Left, scope, range, sm));
                                    range.SetRef("Right_expr", LowerExpr(vre.Right, scope, range, sm));
                                    ci.AddListRef("VpiExprs", range);
                                }
                                else
                                {
                                    ci.AddListRef("VpiExprs", LowerExpr(e, scope, ci, sm));
                                }
                            }
                            if (sci.Clause is StatementSyntax st && LowerStmt(st, scope, ci, sm) is { } lowered) ci.SetRef("Stmt", lowered);
                        }
                        else if (item is DefaultCaseItemSyntax dci && dci.Clause is StatementSyntax st2 && LowerStmt(st2, scope, ci, sm) is { } lowered2)
                        {
                            ci.SetRef("Stmt", lowered2);
                        }
                        node.AddListRef("Case_items", ci);
                    }
                    return node;
                }
                case ForLoopStatementSyntax fl:
                {
                    var node = db.Create(UhdmObjectType.ForStmt);
                    node.Parent = parent;
                    SetLoc(node, fl, sm);
                    AttachBlockName(node, fl);
                    // A loop introduces a scope, not a new declaration lifetime.
                    var loopScope = new ScopeContext { ScopeNode = node, Parent = scope, HierPath = scope.HierPath, AutomaticLocals = scope.AutomaticLocals };
                    TypeInfo? lastForVarTi = null;
                    foreach (var initN in fl.Initializers.Nodes)
                    {
                        if (initN is ForVariableDeclarationSyntax fvd)
                        {
                            var ti = fvd.Type is not null
                                ? ResolveDataType(fvd.Type, loopScope, node, sm)
                                : (lastForVarTi ?? TypeInfo.Default);
                            if (fvd.Type is not null) lastForVarTi = ti;
                            string vname = fvd.Declarator.Name.ValueText;
                            var v = EmitSignalDecl(loopScope, node, vname, ti, false, fvd.Declarator, true, sm);
                            v.SetBool("VpiAutomatic", true);
                            if (fvd.Declarator.Initializer?.Expr is { } ie)
                            {
                                var asgn = db.Create(UhdmObjectType.Assignment);
                                asgn.Parent = node;
                                asgn.SetBool("VpiBlocking", true);
                                asgn.SetRef("Lhs", MakeRefObj(vname, v, asgn));
                                asgn.SetRef("Rhs", LowerExpr(ie, loopScope, asgn, sm));
                                node.AddListRef("VpiForInitStmts", asgn);
                                node.SetRef("VpiForInitStmt", asgn);
                            }
                        }
                        else if (initN is ExpressionSyntax ie && LowerExprAsStmt(ie, loopScope, node, sm) is { } asgn)
                        {
                            node.AddListRef("VpiForInitStmts", asgn);
                            node.SetRef("VpiForInitStmt", asgn);
                        }
                    }
                    if (fl.StopExpr is not null) node.SetRef("VpiCondition", LowerExpr(fl.StopExpr, loopScope, node, sm));
                    foreach (var stepN in fl.Steps.Nodes)
                    {
                        if (LowerExprAsStmt(stepN, loopScope, node, sm) is { } asgn)
                        {
                            node.AddListRef("VpiForIncStmts", asgn);
                            node.SetRef("VpiForIncStmt", asgn);
                        }
                    }
                    if (LowerStmt(fl.Statement, loopScope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case ForeachLoopStatementSyntax fe:
                {
                    if (fe.LoopList is null)
                    {
                        var invalid=db.Create(UhdmObjectType.UnsupportedStmt);
                        invalid.Parent=parent;
                        SetLoc(invalid,fe,sm);
                        AddError($"VFE_UNSUPPORTED_FOREACH {invalid.File}:{invalid.LineNo} missing iterator");
                        return invalid;
                    }
                    if (NestedLoop(fe,scope,parent,sm) is { } nestedLoop) return nestedLoop;
                    if (NamesLaterVariable(fe.LoopList.ArrayName,scope))
                    {
                        // Its dimensions are known once the interface or the instance has been elaborated.
                        var early=db.Create(UhdmObjectType.UnsupportedStmt);
                        early.Parent=parent;
                        SetLoc(early,fe,sm);
                        lateValues.Add((early,()=>LowerStmt(fe,scope,parent,sm)!));
                        return early;
                    }
                    bool isThisField = false;
                    string arrName = string.Empty;
                    if (fe.LoopList.ArrayName is IdentifierNameSyntax aid)
                        arrName = aid.Identifier.ValueText;
                    else if (fe.LoopList.ArrayName is ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierNameSyntax tfid } tsc &&
                             (tsc.Left.Kind == SyntaxKind.ThisHandle || (tsc.Left is IdentifierNameSyntax tid && tid.Identifier.ValueText == "this")))
                    {
                        arrName = tfid.Identifier.ValueText;
                        isThisField = true;
                    }
                    else if (fe.LoopList.ArrayName is MemberAccessExpressionSyntax tmae &&
                             (tmae.Left.Kind == SyntaxKind.ThisHandle || (tmae.Left is IdentifierNameSyntax tid2 && tid2.Identifier.ValueText == "this")))
                    {
                        arrName = tmae.Name.ValueText;
                        isThisField = true;
                    }
                    // A fixed unpacked foreach binds one private index per
                    // dimension in declaration order. Each inner loop sees
                    // the enclosing indices through its lexical parent.
                    var axes=fe.LoopList.LoopVariables.Nodes.ToArray();
                    if (axes.Any(v=>v is EmptyIdentifierNameSyntax) && IsWholeConstant(fe.LoopList.ArrayName,scope)) DeclareWholeConstant(fe.LoopList.ArrayName,scope);
                    if (RecordPath(fe.LoopList.ArrayName,scope) is { } view) arrName=view.Name;
                    var storage=scope.LookupDecl(arrName);
                    if (storage!=null && columns.ContainsKey(storage) && arrName!=storage.Name &&
                        fieldAxes[storage].Outer!=axes.Length)
                        AddError($"VFE_UNSUPPORTED_FOREACH {storage.File}:{storage.LineNo} expected complete record axes");
                    SequenceAxes lengths=default;
                    bool nested=axes.Length==2 && storage!=null && sequenceAxes.TryGetValue(storage,out lengths);
                    // Match iterator slots to physical axes before removing
                    // omissions. Unpacked dimensions precede packed ones.
                    List<(long Left,long Right)>? ranges=null;
                    bool invalidSlots=false;
                    ArrayDim[] unpacked=[];
                    var packed=PackedForeachAxes(fe.LoopList.ArrayName,scope,sm) ?? [];
                    // Column storage has already flattened both axes. Recover
                    // the unselected suffix for a row reached via this.field.
                    if (ColumnPath(fe.LoopList.ArrayName,scope) is {Outer.Length:0} path &&
                        fieldAxes[path.Field] is {Outer:0,Inner:2} &&
                        scope.LookupArrayDims(path.Field.Name) is {Dims.Length:2} shapeInfo)
                    {
                        if (path.Inner.Length>=2 || path.Inner.Any(s=>s.Selector is not BitSelectSyntax
                            {Expr:IdentifierNameSyntax or LiteralExpressionSyntax}))
                        {
                            AddError($"VFE_UNSUPPORTED_FOREACH {path.Field.File}:{path.Field.LineNo} expected simple matrix row");
                        }
                        else unpacked=shapeInfo.Dims[path.Inner.Length..];
                    }
                    if ((fe.LoopList.ArrayName is IdentifierNameSyntax || isThisField) && storage!=null &&
                        !sequenceAxes.ContainsKey(storage) && !columns.ContainsKey(storage) && !sequenceFormals.Contains(storage) &&
                        storage.GetFieldInt("VpiArrayType") is 0 or UhdmVpi.VpiStaticArray &&
                        scope.LookupDeclType(arrName) is TypeInfo element)
                    {
                        unpacked=scope.LookupArrayDims(arrName)?.Dims ?? [];
                        packed=element.PackedDims ?? (element.HasExplicitRange ? [(element.Left,element.Right)] : []);
                    }
                    if (unpacked.Length+packed.Length==0 && arrName.Length==0 && MemberAxes(fe.LoopList.ArrayName,scope) is { } memberAxes)
                        (unpacked,packed)=memberAxes;
                    if (unpacked.Length+packed.Length==0 && ClassPackedType(fe.LoopList.ArrayName,scope) is var (property,rank) && rank==0)
                        packed=property.PackedDims!;
                    if (unpacked.Length+packed.Length>0)
                    {
                        invalidSlots=axes.Length>unpacked.Length+packed.Length;
                        ranges=[];
                        for (int slot=0;!invalidSlots && slot<axes.Length;slot++)
                        {
                            if (axes[slot] is EmptyIdentifierNameSyntax) continue;
                            ranges.Add(slot<unpacked.Length ? (unpacked[slot].Left,unpacked[slot].Right)
                                : packed[slot-unpacked.Length]);
                        }
                        axes=axes.Where(v=>v is not EmptyIdentifierNameSyntax).ToArray();
                    }
                    bool allAxes=axes.Length>1 && (ranges!=null || arrName.Length>0) &&
                        (ranges!=null || nested || storage!=null && stringAxes.GetValueOrDefault(storage)==axes.Length ||
                         scope.LookupArrayDims(arrName) is ArrayDimInfo shape && axes.Length==shape.Dims.Length ||
                         scope.LookupConstArray(arrName) is { } constant && axes.Length>=constant.Dims.Length && axes.Length<=constant.Dims.Length+(constant.ElemDims?.Length ?? 0)) &&
                        axes.All(v=>v is IdentifierNameSyntax && ExtractNameText(v)!=arrName) &&
                        axes.Select(v=>ExtractNameText(v)).Distinct(StringComparer.Ordinal).Count()==axes.Length;
                    if (!invalidSlots && ranges!=null && axes.Length==0)
                    {
                        // All indices omitted means zero iterations. Keep the
                        // body in the graph so unsupported constructs still
                        // produce diagnostics, even though it cannot run.
                        var empty=db.Create(UhdmObjectType.IfStmt);
                        empty.Parent=parent;
                        SetLoc(empty,fe,sm);
                        var never=MakeUIntConst(0,1,false);
                        never.Parent=empty;
                        empty.SetRef("VpiCondition",never);
                        if (LowerStmt(fe.Statement,scope,empty,sm) is { } body) empty.SetRef("VpiStmt",body);
                        return empty;
                    }
                    if (invalidSlots || axes.Length==0 || axes.Length>1 && !allAxes)
                    {
                        var invalid=db.Create(UhdmObjectType.UnsupportedStmt);
                        invalid.Parent=parent;
                        SetLoc(invalid,fe,sm);
                        AddError($"VFE_UNSUPPORTED_FOREACH {invalid.File}:{invalid.LineNo} expected complete array axes");
                        return invalid;
                    }
                    UhdmNode? exitFlag=null;
                    // A string argument is declared as an argument, and a string of an object is reached by a path.
                    bool text=axes.Length==1 && ranges==null && (arrName.Length>0
                        ? storage?.ObjectType==UhdmObjectType.StringVar || storage?.ObjectType==UhdmObjectType.IoDecl &&
                            scope.LookupDeclType(arrName)?.VarKind==UhdmObjectType.StringVar && !sequenceFormals.Contains(storage)
                        : LookupContainer(fe.LoopList.ArrayName,scope)?.ObjectType==UhdmObjectType.StringVar);
                    return Axis(0,scope,parent);

                    UhdmNode Axis(int level,ScopeContext context,UhdmNode outer)
                    {
                        var indexVar=axes[level];
                        long leftB = 0, rightB = 0;
                        // A member path needs an evaluated receiver. Never turn
                        // an empty dynamic array into one unconditional iteration.
                        bool runtimeBound=text || ranges==null && arrName.Length==0 ||
                            storage!=null && sequenceFormals.Contains(storage) ||
                            context.LookupDecl(arrName)?.GetFieldInt("VpiArrayType") is
                                UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray;
                        if (ranges!=null)
                            (leftB,rightB)=ranges[level];
                        else if (axes.Length==1 && ColumnPath(fe.LoopList.ArrayName,context) is {Outer.Length:>0,Inner.Length:0} selectedMember &&
                            fieldAxes[selectedMember.Field].InnerExtent is long count)
                        {
                            runtimeBound=false;
                            rightB=count-1;
                        }
                        // A selected fixed row has its own declared direction.
                        // ArrayDims only describes the fixed outer prefix.
                        else if (axes.Length==1 && fe.LoopList.ArrayName is IdentifierSelectNameSyntax rowName &&
                            rowName.Selectors.Count==1 && context.LookupDecl(rowName.Identifier.ValueText) is { } root &&
                            sequenceAxes.TryGetValue(root,out var selected) && selected.Inner is { } innerAxis)
                        {
                            runtimeBound=false;
                            (leftB,rightB)=innerAxis;
                        }
                        else if (axes.Length==1 && fe.LoopList.ArrayName is IdentifierSelectNameSyntax slice &&
                            context.LookupArrayDims(slice.Identifier.ValueText) is ArrayDimInfo fixedShape &&
                            slice.Selectors.Count<fixedShape.Dims.Length)
                        {
                            var axis=fixedShape.Dims[slice.Selectors.Count];
                            runtimeBound=false;
                            leftB=axis.Left;
                            rightB=axis.Right;
                        }
                        else if (nested)
                        {
                            var bounds=level==0 ? lengths.Outer : lengths.Inner;
                            runtimeBound=bounds==null;
                            if (bounds is { } axis) (leftB,rightB)=axis;
                        }
                        else if (!runtimeBound && context.LookupArrayDims(arrName) is ArrayDimInfo ad && ad.Dims.Length > 0)
                        {
                            leftB = ad.Dims[level].Left; rightB = ad.Dims[level].Right;
                        }
                        else if (!runtimeBound && storage is null && context.LookupConstArray(arrName) is { } constant)
                        {
                            (leftB, rightB) = level < constant.Dims.Length ? (constant.Dims[level].Left, constant.Dims[level].Right) : constant.ElemDims![level - constant.Dims.Length];
                        }
                        else if (!runtimeBound && context.LookupDeclType(arrName) is TypeInfo dti)
                        {
                            leftB = dti.HasExplicitRange ? dti.Left : dti.Width - 1;
                            rightB = dti.HasExplicitRange ? dti.Right : 0;
                        }
                        string vname = ExtractNameText(indexVar);
                        if (vname.Length == 0) vname = "_fe_i";
                        var node = db.Create(UhdmObjectType.ForStmt);
                        node.Parent = outer;
                        SetLoc(node, fe, sm);
                        if (level == 0) AttachBlockName(node, fe);
                        var loopScope = new ScopeContext { ScopeNode = node, Parent = context, HierPath = context.HierPath, AutomaticLocals = context.AutomaticLocals };
                        UhdmNode modOwner = node;
                        // Every call of an automatic routine counts for itself, also while another call waits.
                        for (var sc = context.AutomaticLocals ? null : context; sc is not null; sc = sc.Parent)
                        {
                            if (sc.ScopeNode is not null && sc.ScopeNode.ObjectType == UhdmObjectType.ModuleInst)
                            {
                                modOwner = sc.ScopeNode;
                                break;
                            }
                        }
                        var intTs = db.Create(UhdmObjectType.IntTypespec);
                        intTs.Parent = modOwner;
                        intTs.SetBool("VpiSigned", true);
                        var intTi = new TypeInfo { Typespec = intTs, Width = 32, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.IntVar };
                        if (AssociativeLoop(fe,context,loopScope,node,intTi,vname,sm)) return node;
                        // The native reader coalesces same-name module declarations
                        // for non-ANSI ports. Give each lowered loop private storage,
                        // while lookup inside its lexical body still uses the source name.
                        var v = EmitSignalDecl(loopScope, modOwner, vname, intTi, false, null, true, sm);
                        foreachStorage.Add(v);
                        v.SetString("VpiName","$vfe$foreach$"+foreachStorage.Count+"$"+vname);
                        SetLoc(v,indexVar,sm);

                        var initA = db.Create(UhdmObjectType.Assignment);
                        initA.Parent = node;
                        initA.SetBool("VpiBlocking", true);
                        initA.SetRef("Lhs", MakeRefObj(vname, v, initA));
                        var initC = MakeUIntConst(leftB, 32, true);
                        initC.Parent = initA;
                        initA.SetRef("Rhs", initC);
                        node.AddListRef("VpiForInitStmts", initA);
                        node.SetRef("VpiForInitStmt", initA);

                        // Runtime-sized axes always start at zero and count upward.
                        bool asc = runtimeBound || leftB <= rightB;
                        var cond = db.Create(UhdmObjectType.Operation);
                        cond.Parent = node;
                        // A static foreach index is an int. Test the exclusive
                        // sentinel by bit pattern so a descending loop through
                        // zero terminates, including at signed range extrema.
                        int stop=unchecked((int)(rightB+(asc ? 1 : -1)));
                        cond.SetInt("VpiOpType", runtimeBound ? UhdmVpi.VpiLtOp : UhdmVpi.VpiNeqOp);
                        cond.AddListRef("Operands", MakeRefObj(vname, v, cond));
                        var boundC = runtimeBound ? db.Create(UhdmObjectType.MethodFuncCall) : MakeUIntConst(stop, 32, true);
                        if (runtimeBound)
                        {
                            SetLoc(boundC,fe,sm);
                            boundC.SetString("VpiName",text ? "len" : "size");
                            if (nested && level==1)
                            {
                                // Re-evaluate size on the current row, including
                                // rows of length zero, at every outer iteration.
                                var row=db.Create(UhdmObjectType.BitSelect);
                                row.Parent=boundC;
                                SetLoc(row,fe,sm);
                                row.SetString("VpiName",arrName);
                                row.SetRef("Actual_group",storage!);
                                row.SetRef("VpiIndex",LowerExpr(axes[0],context,row,sm));
                                boundC.SetRef("Prefix",row);
                            }
                            else if (storage!=null && columns.ContainsKey(storage))
                                boundC.SetRef("Prefix",MakeRefObj(storage.Name,storage,boundC));
                            else boundC.SetRef("Prefix",LowerExpr(fe.LoopList.ArrayName,context,boundC,sm));
                        }
                        boundC.Parent = cond;
                        cond.AddListRef("Operands", boundC);
                        node.SetRef("VpiCondition", cond);

                        var incA = db.Create(UhdmObjectType.Assignment);
                        incA.Parent = node;
                        incA.SetBool("VpiBlocking", true);
                        incA.SetRef("Lhs", MakeRefObj(vname, v, incA));
                        var stepOp = db.Create(UhdmObjectType.Operation);
                        stepOp.Parent = incA;
                        stepOp.SetInt("VpiOpType", asc ? UhdmVpi.VpiAddOp : UhdmVpi.VpiSubOp);
                        stepOp.AddListRef("Operands", MakeRefObj(vname, v, stepOp));
                        // A shrinking sequence shifts the successor into the
                        // current slot. Match the Verilator/UVM convention even
                        // when deletion happens in a callee or before continue.
                        // Only repeat a simple, side-effect-free receiver.
                        UhdmNode? capture=null;
                        if (runtimeBound && !nested && fe.LoopList.ArrayName is IdentifierNameSyntax &&
                            storage?.GetFieldInt("VpiArrayType") is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray)
                        {
                            var previous=EmitSignalDecl(loopScope,node,"$foreach_size",intTi,false,null,true,sm);
                            UhdmNode Size(UhdmNode owner)
                            {
                                var size=db.Create(UhdmObjectType.MethodFuncCall);
                                size.Parent=owner;
                                SetLoc(size,fe,sm);
                                size.SetString("VpiName","size");
                                size.SetRef("Prefix",MakeRefObj(arrName,storage,size));
                                return size;
                            }
                            capture=db.Create(UhdmObjectType.Begin);
                            capture.Parent=node;
                            SetLoc(capture,fe,sm);
                            var save=db.Create(UhdmObjectType.Assignment);
                            save.Parent=capture;
                            save.SetBool("VpiBlocking",true);
                            save.SetRef("Lhs",MakeRefObj(previous.Name,previous,save));
                            save.SetRef("Rhs",Size(save));
                            capture.AddListRef("Stmts",save);
                            var advance=db.Create(UhdmObjectType.Operation);
                            advance.Parent=stepOp;
                            advance.SetInt("VpiOpType",UhdmVpi.VpiGeOp);
                            advance.AddListRef("Operands",Size(advance));
                            advance.AddListRef("Operands",MakeRefObj(previous.Name,previous,advance));
                            stepOp.AddListRef("Operands",advance);
                        }
                        else
                        {
                            var oneC = MakeUIntConst(1, 32, false);
                            oneC.Parent = stepOp;
                            stepOp.AddListRef("Operands", oneC);
                        }
                        incA.SetRef("Rhs", stepOp);
                        node.AddListRef("VpiForIncStmts", incA);
                        node.SetRef("VpiForIncStmt", incA);

                        if (allAxes && level+1<axes.Length)
                        {
                            var child=Axis(level+1,loopScope,node);
                            if (exitFlag==null) node.SetRef("VpiStmt",child);
                            else
                            {
                                // Break exits every axis of one source foreach. Propagate
                                // before the enclosing increment or bound is evaluated.
                                if (level==0)
                                    node.AddListRef("VpiForInitStmts",SetForeachExit(node,exitFlag,0));
                                var block=db.Create(UhdmObjectType.Begin);
                                block.Parent=node;
                                node.SetRef("VpiStmt",block);
                                child.Parent=block;
                                block.AddListRef("Stmts",child);
                                var check=db.Create(UhdmObjectType.IfStmt);
                                check.Parent=block;
                                block.AddListRef("Stmts",check);
                                check.SetRef("VpiCondition",MakeRefObj(exitFlag.Name,exitFlag,check));
                                var escape=db.Create(UhdmObjectType.BreakStmt);
                                escape.Parent=check;
                                check.SetRef("VpiStmt",escape);
                            }
                        }
                        else if (capture!=null)
                        {
                            if (LowerStmt(fe.Statement,loopScope,capture,sm) is { } statement)
                                capture.AddListRef("Stmts",statement);
                            node.SetRef("VpiStmt",capture);
                        }
                        else
                        {
                            if (allAxes)
                                foreachExits[node]=()=>exitFlag??=EmitSignalDecl(loopScope,modOwner,
                                    "$vfe$foreach$exit$"+v.Name,intTi,false,null,true,sm);
                            try
                            {
                                if (LowerStmt(fe.Statement,loopScope,node,sm) is { } body)
                                    node.SetRef("VpiStmt",body);
                            }
                            finally { if (allAxes) foreachExits.Remove(node); }
                        }
                        return node;
                    }
                }
                case LoopStatementSyntax lp:
                {
                    var node = db.Create(lp.RepeatOrWhile.Kind == TokenKind.WhileKeyword ? UhdmObjectType.WhileStmt : UhdmObjectType.Repeat);
                    node.Parent = parent;
                    SetLoc(node, lp, sm);
                    node.SetRef("VpiCondition", LowerExpr(lp.Expr, scope, node, sm));
                    if (LowerStmt(lp.Statement, scope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case WaitStatementSyntax wait:
                {
                    if (scope.TimingOff)
                        return LowerStmt(wait.Statement, scope, parent, sm);
                    RequireTiming(wait.FirstToken(), sm, "a wait statement");
                    // Preserve the suspension point independently of the body.
                    var node = db.Create(UhdmObjectType.WaitStmt);
                    node.Parent = parent;
                    SetLoc(node, wait, sm);
                    node.SetRef("VpiCondition", LowerExpr(wait.Expr, scope, node, sm));
                    if (LowerStmt(wait.Statement, scope, node, sm) is { } body)
                        node.SetRef("VpiStmt", body);
                    return node;
                }
                case DoWhileStatementSyntax dw:
                {
                    var node = db.Create(UhdmObjectType.DoWhile);
                    node.Parent = parent;
                    SetLoc(node, dw, sm);
                    node.SetRef("VpiCondition", LowerExpr(dw.Expr, scope, node, sm));
                    if (LowerStmt(dw.Statement, scope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case ForeverStatementSyntax fs:
                {
                    var node = db.Create(UhdmObjectType.ForeverStmt);
                    node.Parent = parent;
                    SetLoc(node, fs, sm);
                    if (LowerStmt(fs.Statement, scope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case JumpStatementSyntax js:
                {
                    var node = db.Create(js.BreakOrContinue.Kind == TokenKind.BreakKeyword ? UhdmObjectType.BreakStmt : UhdmObjectType.ContinueStmt);
                    node.Parent = parent;
                    SetLoc(node, js, sm);
                    if (node.ObjectType==UhdmObjectType.BreakStmt)
                    {
                        for (var owner=parent;owner!=null;owner=owner.Parent)
                        {
                            if (foreachExits.TryGetValue(owner,out var flag))
                            {
                                var block=db.Create(UhdmObjectType.Begin);
                                block.Parent=parent;
                                SetLoc(block,js,sm);
                                block.AddListRef("Stmts",SetForeachExit(block,flag(),1));
                                node.Parent=block;
                                block.AddListRef("Stmts",node);
                                return block;
                            }
                            if (owner.ObjectType is UhdmObjectType.ForStmt or UhdmObjectType.Repeat or
                                UhdmObjectType.WhileStmt or UhdmObjectType.DoWhile or UhdmObjectType.ForeverStmt or
                                UhdmObjectType.NamedFork or UhdmObjectType.ForkStmt or UhdmObjectType.Task or
                                UhdmObjectType.Function) break;
                        }
                    }
                    return node;
                }
                case ImmediateAssertionStatementSyntax ia:
                {
                    var ot = ia.Kind switch
                    {
                        SyntaxKind.ImmediateAssertStatement => UhdmObjectType.ImmediateAssert,
                        SyntaxKind.ImmediateAssumeStatement => UhdmObjectType.ImmediateAssume,
                        _ => UhdmObjectType.ImmediateCover,
                    };
                    var node = db.Create(ot);
                    node.Parent = parent;
                    SetLoc(node, ia, sm);
                    if (ia.Label is not null && !ia.Label.Name.IsEmpty)
                        node.SetString("VpiName", ia.Label.Name.ValueText);
                    AttachAttributes(node, ia.Attributes, scope, sm);
                    if (ia.Expr?.Expression is { } ie)
                        node.SetRef("Expr", LowerExpr(ie, scope, node, sm));
                    if (ia.Action is not null)
                    {
                        if (ia.Action.Statement is not null and not EmptyStatementSyntax &&
                            LowerStmt(ia.Action.Statement, scope, node, sm) is { } st)
                            node.SetRef("Stmt", st);
                        if (ot != UhdmObjectType.ImmediateCover && ia.Action.ElseClause?.Clause is StatementSyntax es &&
                            LowerStmt(es, scope, node, sm) is { } est)
                            node.SetRef("Else_stmt", est);
                    }
                    return node;
                }
                case ConcurrentAssertionStatementSyntax cas:
                    return LowerConcurrentAssertion(cas, null, cas, scope, parent, sm);
                case ReturnStatementSyntax rs:
                {
                    var node = db.Create(UhdmObjectType.ReturnStmt);
                    node.Parent = parent;
                    SetLoc(node, rs, sm);
                    if (rs.ReturnValue is not null) node.SetRef("VpiCondition",
                        ArrayValue(rs.ReturnValue, ReturnType(scope), scope, node, sm) ?? LowerTyped(rs.ReturnValue, ReturnType(scope), scope, node, sm));
                    return node;
                }
                case VoidCastedCallStatementSyntax ignored:
                    // A discarded $cast is still a function. Its status may
                    // be ignored, but no task error can be raised on failure.
                    if (ignored.Expr is InvocationExpressionSyntax {Left:SystemNameSyntax system} &&
                        system.SystemIdentifier.ValueText=="$cast")
                        return LowerExpr(ignored.Expr,scope,parent,sm);
                    // Discarding a result still executes the call.
                    return LowerExprAsStmt(ignored.Expr, scope, parent, sm);
                case ExpressionStatementSyntax es:
                    if (ExpandCoverType(es.Expr, scope, parent, sm) is { Root: StatementSyntax expanded } told) return LowerStmt(expanded, scope, parent, told.SourceManager);
                    return LowerExprAsStmt(es.Expr, scope, parent, sm);
                case ProceduralAssignStatementSyntax pa:
                {
                    bool isForce = pa.Kind == SyntaxKind.ProceduralForceStatement;
                    if (pa.Expr is not BinaryExpressionSyntax { Kind: SyntaxKind.AssignmentExpression } bin)
                    {
                        AddError($"{(isForce ? "VFE_MALFORMED_FORCE" : "VFE_UNSUPPORTED_PROCEDURAL_ASSIGN")} {sm.GetFileName(pa.Keyword.Location)}:{sm.GetLineNumber(pa.Keyword.Location)} expected assignment expression in {pa.Keyword.ValueText}");
                        var errNode = db.Create(UhdmObjectType.NullStmt);
                        errNode.Parent = parent;
                        SetLoc(errNode, pa, sm);
                        return errNode;
                    }
                    return LowerOverride(bin.Left, bin.Right, isForce, pa.Keyword, pa, scope, parent, sm);
                }
                case ProceduralDeassignStatementSyntax pd:
                    return LowerOverride(pd.Variable, null, pd.Kind == SyntaxKind.ProceduralReleaseStatement, pd.Keyword, pd, scope, parent, sm);
                case EventTriggerStatementSyntax ev:
                {
                    var target = LowerExpr(ev.Name, scope, parent, sm);
                    bool isBlocking = ev.Kind == SyntaxKind.BlockingEventTriggerStatement;
                    if (ev.Timing == null && target.ObjectType == UhdmObjectType.RefObj &&
                        target.GetFieldRef("Actual_group") is { ObjectType: UhdmObjectType.NamedEvent } ne)
                    {
                        var node = db.Create(UhdmObjectType.EventStmt);
                        node.Parent = parent;
                        SetLoc(node, ev, sm);
                        node.SetBool("VpiBlocking", isBlocking);
                        node.SetRef("Named_event", ne);
                        return node;
                    }
                    var call = db.Create(UhdmObjectType.SysTaskCall);
                    call.Parent = parent;
                    SetLoc(call, ev, sm);
                    if (ev.Timing is DelaySyntax dc)
                    {
                        call.SetString("VpiName", "vfe.event.nbtrigger");
                        target.Parent = call;
                        call.AddListRef("Tf_call_args", target);
                        call.AddListRef("Tf_call_args", LowerExpr(dc.DelayValue, scope, call, sm));
                    }
                    else if (ev.Timing is EventControlWithExpressionSyntax ecwe &&
                             LowerEventExpr(ecwe.Expr, scope, call, sm) is { } evCond)
                    {
                        call.SetString("VpiName", "vfe.event.nbtrigger_ev");
                        target.Parent = call;
                        call.AddListRef("Tf_call_args", target);
                        evCond.Parent = call;
                        call.AddListRef("Tf_call_args", evCond);
                    }
                    else
                    {
                        call.SetString("VpiName", isBlocking ? "vfe.event.trigger" : "vfe.event.nbtrigger");
                        target.Parent = call;
                        call.AddListRef("Tf_call_args", target);
                    }
                    return call;
                }
                case DisableStatementSyntax ds:
                {
                    var node = db.Create(UhdmObjectType.Disable);
                    node.Parent = parent;
                    SetLoc(node, ds, sm);
                    var parts = new List<string>();
                    if (CollectDottedParts(ds.Name, parts) && parts.Count > 0 &&
                        scope.LookupNamedBlockPath(parts) is { } target)
                    {
                        node.SetRef("VpiExpr", MakeRefObj(target.Name.Length > 0 ? target.Name : string.Join('.', parts), target, node));
                    }
                    else pendingDisables.Add((node, ds, scope, sm));
                    return node;
                }
                case WaitOrderStatementSyntax wo:
                {
                    var passSyn = wo.Action?.Statement;
                    var elseSyn = wo.Action?.ElseClause?.Clause as StatementSyntax;
                    bool hasAction = (passSyn is not null and not EmptyStatementSyntax) || elseSyn is not null;
                    var check = db.Create(hasAction ? UhdmObjectType.SysFuncCall : UhdmObjectType.SysTaskCall);
                    check.Parent = parent;
                    SetLoc(check, wo, sm);
                    check.SetString("VpiName", "vfe.event.wait_order");
                    foreach (var evName in wo.Names.Nodes)
                        check.AddListRef("Tf_call_args", LowerExpr(evName, scope, check, sm));
                    if (!hasAction) return check;

                    if (elseSyn is not null)
                    {
                        var ifElse = db.Create(UhdmObjectType.IfElse);
                        ifElse.Parent = parent;
                        SetLoc(ifElse, wo, sm);
                        check.Parent = ifElse;
                        ifElse.SetRef("VpiCondition", check);
                        if (passSyn is not null and not EmptyStatementSyntax &&
                            LowerStmt(passSyn, scope, ifElse, sm) is { } pStmt)
                        {
                            ifElse.SetRef("VpiStmt", pStmt);
                        }
                        else
                        {
                            var ns = db.Create(UhdmObjectType.NullStmt);
                            ns.Parent = ifElse;
                            SetLoc(ns, wo, sm);
                            ifElse.SetRef("VpiStmt", ns);
                        }
                        if (LowerStmt(elseSyn, scope, ifElse, sm) is { } eStmt)
                            ifElse.SetRef("VpiElseStmt", eStmt);
                        return ifElse;
                    }

                    var ifStmt = db.Create(UhdmObjectType.IfStmt);
                    ifStmt.Parent = parent;
                    SetLoc(ifStmt, wo, sm);
                    check.Parent = ifStmt;
                    ifStmt.SetRef("VpiCondition", check);
                    if (LowerStmt(passSyn!, scope, ifStmt, sm) is { } tStmt)
                        ifStmt.SetRef("VpiStmt", tStmt);
                    return ifStmt;
                }
                default:
                {
                    var n = db.Create(UhdmObjectType.NullStmt);
                    n.Parent = parent;
                    SetLoc(n, stmt, sm);
                    AddError($"VFE_UNSUPPORTED_STMT {n.File}:{n.LineNo} unsupported statement {stmt.Kind}");
                    return n;
                }
            }
        }

        // A typed map's domain is its keys, not its element sequence.
        private static bool IsSequence(UhdmNode? declaration) =>
            declaration?.ObjectType==UhdmObjectType.ArrayVar &&
            declaration.GetFieldInt("VpiArrayType") is UhdmVpi.VpiQueueArray or
                UhdmVpi.VpiDynamicArray or UhdmVpi.VpiStaticArray;

        // Use the same class declaration walk for container assignments
        // and foreach. The receiver is evaluated once in the emitted access.
        // The declaration of a whole array that a name, an object, a virtual interface or another instance leads to.
        private UhdmNode? LookupContainer(ExpressionSyntax expression,ScopeContext outer) =>
            FieldContainer(expression,outer) ?? (MemberHome(expression,outer) is var (home,name) ? home.LookupDecl(name) : null);

        private UhdmNode? FieldContainer(ExpressionSyntax expression,ScopeContext outer)
        {
            if (RecordPath(expression,outer) is { } record) return record;
            List<string> parts=[];
            if (!CollectDottedParts(expression,parts) || parts.Count==0)
            {
                // "this", an indexed handle or a call in front of the member.
                var (owner,member)=expression switch
                {
                    ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierNameSyntax right } path => (path.Left,right.Identifier.ValueText),
                    MemberAccessExpressionSyntax access => (access.Left,access.Name.ValueText),
                    _ => ((ExpressionSyntax?)null,string.Empty)
                };
                return owner!=null && ReceiverClass(owner,outer) is { } receiver && classEnvironments.TryGetValue(receiver,out var members)
                    ? members.LookupDecl(member) : null;
            }
            var map=outer.LookupDecl(parts[0]);
            foreach (var part in parts.Skip(1))
            {
                if (map?.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn") is not { } cls ||
                    !classEnvironments.TryGetValue(cls,out var environment)) return null;
                map=environment.LookupDecl(part);
            }
            return map;
        }

        // One fixed unpacked array in a local record can share a single
        // array declaration for iteration, indexed reads and random draws.
        // Keep the original record typespec for its full member shape.
        private readonly Dictionary<UhdmNode,(TypeInfo Type,DeclaratorSyntax Decl)> arrayRecords=new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<UhdmNode> recordArrays=new(ReferenceEqualityComparer.Instance);
        private bool SingleArrayRecord(StructUnionTypeSyntax su,ScopeContext scope) =>
            su.Kind==SyntaxKind.StructType && su.Packed.IsEmpty && su.TaggedOrSoft.IsEmpty && su.Members.Count==1 &&
            su.Members[0].RandomQualifier.Kind==TokenKind.RandKeyword && su.Members[0].Type is IntegerTypeSyntax {Kind:SyntaxKind.BitType or SyntaxKind.IntType} &&
            su.Members[0].Declarators.Count==1 && su.Members[0].Declarators.FirstNode is {Dimensions.Count:1,Initializer:null} field &&
            EvalDimRange(field.Dimensions[0],scope,false) is {Left:0,Right:>=1 and <4096};

        private UhdmNode? RecordPath(ExpressionSyntax expr,ScopeContext scope)
        {
            if (ColumnPath(expr,scope) is {Outer.Length:0,Inner.Length:0} column) return column.Field;
            if (expr is not ScopedNameSyntax {Left:IdentifierNameSyntax name,Separator.Kind:TokenKind.Dot} sc ||
                scope.LookupDecl(name.Identifier.ValueText) is not { } field || !recordArrays.Contains(field)) return null;
            var part=sc.Right switch { IdentifierNameSyntax id=>id.Identifier.ValueText,IdentifierSelectNameSyntax sel=>sel.Identifier.ValueText,_=>"" };
            return field.Name==name.Identifier.ValueText+"."+part ? field:null;
        }

        // Only expand known literal defaults. A positional row consumes
        // one unpacked dimension before defaults replicate packed lanes.
        private UhdmNode? FixedDefaults(BinaryExpressionSyntax bin,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            var target=bin.Left is IdentifierNameSyntax id ? id.Identifier.ValueText : RecordPath(bin.Left,scope)?.Name;
            if (target==null || bin.Right is not AssignmentPatternExpressionSyntax top ||
                scope.LookupDeclType(target) is not TypeInfo info) return null;
            ExpressionSyntax? Default(ExpressionSyntax expr) =>
                expr is AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax st}
                    && st.Items.Count==1 && st.Items.FirstNode?.Key.Kind==SyntaxKind.DefaultPatternKeyExpression ?
                    st.Items.FirstNode.Expr : null;
            ConstBits? Packed(ExpressionSyntax expr,long width)
            {
                if (Default(expr) is not { } value || info.PackedDims is not { } packed) return null;
                long repeats=1;
                foreach (var axis in packed)
                {
                    repeats*=Math.Abs(axis.Left-axis.Right)+1;
                    if (repeats>width || width%repeats!=0) return null;
                    if (Default(value) is { } nested) {value=nested;continue;}
                    if (value is not IntegerVectorExpressionSyntax literal || literal.Value.RawText.IndexOfAny(['x','X','z','Z','?'])>=0 ||
                        EvalConstBits(value,scope,null) is not { } bits) return null;
                    return ConstBits.Replicate((uint)repeats,bits.Resize((uint)(width/repeats)));
                }
                return null;
            }
            if (scope.LookupArrayDims(target) is not ArrayDimInfo shape)
                return info.Width is >0 and <=4096 && Packed(top,info.Width) is { } word ?
                    MakeWideOrIntConst(word,top,parent,sm) : null;
            if (shape.Dims.Length==1 && info.Typespec?.ObjectType==UhdmObjectType.StructTypespec &&
                info.Width is >0 and <=64 && top.Pattern is SimpleAssignmentPatternSyntax records &&
                records.Items.Nodes.Count()==shape.TotalDepth &&
                info.Typespec.GetFieldList("Members").All(m=>m.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.ObjectType==UhdmObjectType.IntTypespec))
            {
                List<ConstBits> defaults=[];
                foreach (var record in records.Items.Nodes)
                {
                    if (Default(record) is not { } init || DecimalArgument(init) is not int v) return null;
                    defaults.Add(ConstBits.Replicate((uint)info.Width/32,ConstBits.FromI64(v,32,true)));
                }
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=parent;
                SetLoc(op,top,sm);
                op.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
                foreach (var item in defaults) op.AddListRef("Operands",MakeWideOrIntConst(item,top,op,sm));
                return op;
            }
            if (shape.Dims.Length!=2 || shape.Dims.Any(axis=>axis.Left>axis.Right) || shape.TotalDepth>4096 || top.Pattern is not SimpleAssignmentPatternSyntax list ||
                list.Items.Nodes.Count()!=shape.Dims[0].Length || info.Width is <=0 or >64) return null;
            List<ConstBits> words=[];
            foreach (var row in list.Items.Nodes)
            {
                if (Default(row) is not { } inner) return null;
                if (Packed(inner,info.Width) is { } bits) words.Add(bits);
                else if (DecimalArgument(inner) is int literal) words.Add(ConstBits.FromI64(literal,(uint)info.Width,info.IsSigned));
                else return null;
            }
            var result=db.Create(UhdmObjectType.Operation);
            result.Parent=parent;
            SetLoc(result,top,sm);
            result.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
            foreach (var item in words)
                for (int col=0;col<shape.Dims[1].Length;col++)
                    result.AddListRef("Operands",MakeWideOrIntConst(item,top,result,sm));
            return result;
        }

        // A positional unpacked pattern owns one node per dimension.
        // Even a row with one element is a row, not a scalar concat.
        private UhdmNode RowPattern(AssignmentPatternExpressionSyntax pattern,ScopeContext scope,
            UhdmNode owner,SourceManager sm,UhdmNode? target=null,TypeInfo? element=null)
        {
            var op=db.Create(UhdmObjectType.Operation);
            op.Parent=owner;
            SetLoc(op,pattern,sm);
            op.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
            if (pattern.Pattern is ReplicatedAssignmentPatternSyntax repeat)
            {
                // Keep the element shape intact. A packed multi-concat
                // cannot represent the difference between {} and '{0}.
                if (target==null || repeat.Items.Count!=1 ||
                    EvalConst(repeat.CountExpr,scope) is not long count || count is <1 or >int.MaxValue)
                {
                    AddError($"VFE_UNSUPPORTED_ROW_REPEAT {op.File}:{op.LineNo} expected one row and a positive constant count");
                    return op;
                }
                var value=SequenceRow(repeat.Items.FirstNode!,target,scope,op,sm,element);
                if (count>1)
                {
                    op.SetInt("VpiOpType",UhdmVpi.VpiMultiConcatOp);
                    var tag=db.Create(UhdmObjectType.Attribute);
                    tag.Parent=op;
                    tag.SetString("VpiName","vfe.pattern.repeat_one");
                    op.AddListRef("Attributes",tag);
                    var size=MakeUIntConst(count);
                    size.Parent=op;
                    op.AddListRef("Operands",size);
                }
                op.AddListRef("Operands",value);
                return op;
            }
            foreach (var value in ((SimpleAssignmentPatternSyntax)pattern.Pattern).Items.Nodes)
                op.AddListRef("Operands",target!=null && sequenceAxes.ContainsKey(target) ?
                    SequenceRow(value,target,scope,op,sm,element) :
                    value is AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax} row && !patternTypes.ContainsKey(row) && !patternShapes.ContainsKey(row) ?
                        RowPattern(row,scope,op,sm) : LowerExpr(value,scope,op,sm));
            return op;
        }

        // Preserve one unpacked level in both a constructor and a push.
        // Explicit row casts with different element semantics need their
        // own conversion before assignment. Reject them until supported.
        private UhdmNode SequenceRow(ExpressionSyntax value,UhdmNode target,ScopeContext scope,
            UhdmNode owner,SourceManager sm,TypeInfo? element=null)
        {
            if (value is ConcatenationExpressionSyntax concat) return QueueValues(concat,scope,owner,sm);
            if (value is not AssignmentPatternExpressionSyntax pattern)
                return LowerExpr(value,scope,owner,sm);
            if (pattern.Type is { } type)
            {
                var row=ResolveDataType(type,scope,owner,sm);
                var kind=target.GetFieldList("Variables").Single().GetFieldInt("VpiArrayType");
                if (row.AliasKind is not (UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray) ||
                    row.AliasKind!=kind || (element ?? scope.LookupDeclType(target.Name)) is not TypeInfo leaf ||
                    row.VarKind!=leaf.VarKind || row.Width!=leaf.Width || row.IsSigned!=leaf.IsSigned)
                    AddError($"VFE_UNSUPPORTED_ROW_TYPE {owner.File}:{owner.LineNo} incompatible typed pattern for {target.Name}");
            }
            if (pattern.Pattern is SimpleAssignmentPatternSyntax) return RowPattern(pattern,scope,owner,sm);
            AddError($"VFE_UNSUPPORTED_ROW_TYPE {owner.File}:{owner.LineNo} expected positional pattern for {target.Name}");
            return LowerExpr(value,scope,owner,sm);
        }

        // Each top-level item constructs one unpacked element, even for a singleton.
        // The ordinary scalar concatenation simplifier drops its braces.
        private UhdmNode QueueValues(ConcatenationExpressionSyntax values,ScopeContext scope,UhdmNode owner,SourceManager sm)
        {
            var op=db.Create(UhdmObjectType.Operation);
            op.Parent=owner;
            SetLoc(op,values,sm);
            op.SetInt("VpiOpType",UhdmVpi.VpiConcatOp);
            foreach (var value in values.Expressions.Nodes)
                op.AddListRef("Operands",LowerExpr(value,scope,op,sm));
            return op;
        }

        private UhdmNode LowerExprAsStmt(ExpressionSyntax expr, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (BankAccess(expr,scope,parent,sm,true) is { } bankWrite) return bankWrite;
            if (ColumnChange(expr,scope,parent,sm) is { } change) return change;
            // The parser represents super.new as a scoped construction,
            // but its receiver already exists. Retain it as the first
            // method task for the base-before-derived constructor prologue.
            if (expr is NewClassExpressionSyntax {ScopedNew:ScopedNameSyntax
                {Left.Kind:SyntaxKind.SuperHandle,Separator.Kind:TokenKind.Dot} receiver} init)
            {
                var ctor=db.Create(UhdmObjectType.MethodTaskCall);
                ctor.Parent=parent;
                SetLoc(ctor,init,sm);
                ctor.SetString("VpiName","new");
                ctor.SetRef("Prefix",LowerExpr(receiver.Left,scope,ctor,sm));
                var derived=scope;
                while (derived is not null && derived.ScopeNode?.ObjectType!=UhdmObjectType.ClassDefn) derived=derived.Parent;
                var baseClass=derived?.ScopeNode?.GetFieldRef("Extends")?.GetFieldRef("Class_typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn");
                if (!BindConstructor(ctor,baseClass,init.ArgList,scope,sm) && init.ArgList!=null)
                    foreach (var a in init.ArgList.Parameters.Nodes)
                        if (a is OrderedArgumentSyntax arg && UnwrapPropExpr(arg.Expr) is { } val)
                            ctor.AddListRef("Tf_call_args",LowerExpr(val,scope,ctor,sm));
                        else AddError($"VFE_UNSUPPORTED_CLASS_NEW {ctor.File}:{ctor.LineNo} named base constructor argument");
                return ctor;
            }
            // A zero-argument system task is legal without parentheses.
            // Dropping $stop here can turn a failed check into a success.
            if (expr is SystemNameSyntax system)
            {
                var task=db.Create(UhdmObjectType.SysTaskCall);
                task.Parent=parent;
                SetLoc(task,expr,sm);
                task.SetString("VpiName",system.SystemIdentifier.ValueText);
                return task;
            }
            if (expr is InvocationExpressionSyntax free &&
                ScopeTuple(free,null,scope,parent,sm,true) is { } tuple) return tuple;
            if (expr is ArrayOrRandomizeMethodExpressionSyntax aw &&
                (ProjectedMethod(aw,scope,parent,sm,true) ?? SelectedDraw(aw,scope,parent,sm,true)) is { } draw) return draw;
            if (expr is BinaryExpressionSyntax bin && bin.Kind is SyntaxKind.AssignmentExpression or SyntaxKind.NonblockingAssignmentExpression
                or SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression
                or SyntaxKind.MultiplyAssignmentExpression or SyntaxKind.DivideAssignmentExpression
                or SyntaxKind.ModAssignmentExpression or SyntaxKind.AndAssignmentExpression
                or SyntaxKind.OrAssignmentExpression or SyntaxKind.XorAssignmentExpression
                or SyntaxKind.LogicalLeftShiftAssignmentExpression or SyntaxKind.LogicalRightShiftAssignmentExpression
                or SyntaxKind.ArithmeticLeftShiftAssignmentExpression or SyntaxKind.ArithmeticRightShiftAssignmentExpression)
            {
                if (LowerTaggedAssignment(bin, scope, parent, sm) is { } tagged) return tagged;
                var intraTiming = (bin.Right as TimingControlExpressionSyntax)?.Timing;
                var rhsSyn = bin.Right is TimingControlExpressionSyntax tce ? tce.Expr : bin.Right;
                if (intraTiming == null && FixedPatternStores(bin,scope,parent,sm) is { } stores) return stores;
                rhsSyn = WrittenRows(bin.Left, OrderedPattern(rhsSyn, scope, sm), scope);
                var asgn = db.Create(UhdmObjectType.Assignment);
                asgn.Parent = parent;
                SetLoc(asgn, expr, sm);
                asgn.SetBool("VpiBlocking", bin.Kind != SyntaxKind.NonblockingAssignmentExpression);
                if (bin.Left is IdentifierNameSyntax simple && scope.LookupDecl(simple.Identifier.ValueText) is { } view &&
                    recordArrays.Contains(view) && bin.Kind==SyntaxKind.AssignmentExpression && rhsSyn is AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax items} &&
                    items.Items.Count==1 && items.Items.FirstNode is AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax values0} &&
                    values0.Items.Count==1 && values0.Items.FirstNode is {Key.Kind:SyntaxKind.DefaultPatternKeyExpression} defaultItem)
                {
                    asgn.SetRef("Lhs",MakeRefObj(view.Name,view,asgn));
                    asgn.SetRef("Rhs",LowerExpr(defaultItem.Expr,scope,asgn,sm));
                    return asgn;
                }
                var lhs = bin.Left is StreamingConcatenationExpressionSyntax lhsSt
                    ? LowerStreamLhs(lhsSt, scope, asgn, sm)
                    : LowerExpr(bin.Left, scope, asgn, sm);
                CheckModportWrite(lhs);
                if (bin.Kind==SyntaxKind.NonblockingAssignmentExpression) CheckLifetime(lhs,false);
                if (CompoundAssignOp(bin.Kind) == 0) CheckStreamWidths(bin.Left, rhsSyn, scope, sm);
                // A constructor argument pattern is typed by the destination.
                asgn.SetRef("Lhs",lhs);
                var destination=lhs.ObjectType==UhdmObjectType.RefObj && lhs.GetFieldRef("Actual_group") is {ObjectType:UhdmObjectType.ArrayVar} named
                    ? named : LookupContainer(bin.Left,scope);
                bool sequential=IsSequence(destination) && !IsFixedArray(destination!) && !sequenceAxes.ContainsKey(destination!);
                if (sequential) TypePatterns(rhsSyn,ElementType(destination),1,sm);
                else if (lhs.ObjectType==UhdmObjectType.RefObj && lhs.GetFieldRef("Actual_group") is { } formal && sequenceFormals.Contains(formal))
                    TypePatterns(rhsSyn,PatternType(formal.GetFieldRef("Typespec")),1,sm);
                else if (CompoundAssignOp(bin.Kind)==0 && StripParens(rhsSyn) is ConcatenationExpressionSyntax) RejectConcatenation(rhsSyn,RecordTarget(bin.Left,scope),sm);
                // The elements of a fixed array, or of a row of one.
                UhdmNode? WholePattern(ExpressionSyntax pattern, UhdmNode owner) =>
                    (FixedArrayRow(bin.Left, scope) is var (row, axes) ?
                        FixedArrayPattern(row, pattern, scope, owner, sm, axes) :
                        lhs.ObjectType==UhdmObjectType.RefObj && lhs.GetFieldRef("Actual_group") is { } whole ?
                        FixedArrayPattern(whole, pattern, scope, owner, sm) : null) ??
                    RecordElements(bin.Left, pattern, scope, owner, sm);
                var nested=CompoundAssignOp(bin.Kind)==0 && StripParens(rhsSyn) is ConcatenationExpressionSyntax or
                    AssignmentPatternExpressionSyntax &&
                    lhs.ObjectType is not (UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect)
                    ? NestedTarget(bin.Left,scope) : null;
                if (nested is { } place)
                    TypePatterns(rhsSyn,ElementType(place.Array),nestedAxes[place.Array].Length-place.Selected,sm);
                var rhs = (nested is { } outer ? NestedValue(rhsSyn,outer.Array,outer.Selected,scope,asgn,sm) : null) ??
                    (bin.Kind==SyntaxKind.AssignmentExpression && lhs.ObjectType==UhdmObjectType.RefObj
                    ? ByteLiteral(lhs.GetFieldRef("Actual_group"),rhsSyn,scope,asgn,sm) : null) ??
                    (intraTiming == null ? RecordFieldPattern(bin,scope,asgn,sm) : null) ??
                    (intraTiming == null ? PackedRecord(bin,scope,asgn,sm) : null) ??
                    (intraTiming == null ? PackedFields(bin,scope,asgn,sm) : null) ??
                    (intraTiming == null ? FixedDefaults(bin,scope,asgn,sm) : null) ??
                    (rhsSyn is AssignmentPatternExpressionSyntax {Type:null,Pattern:ReplicatedAssignmentPatternSyntax} repeated &&
                     lhs.ObjectType==UhdmObjectType.RefObj && lhs.GetFieldRef("Actual_group") is { } dest &&
                     sequenceAxes.ContainsKey(dest) ? RowPattern(repeated,scope,asgn,sm,dest) :
                    rhsSyn is AssignmentPatternExpressionSyntax
                    {Type:null,Pattern:SimpleAssignmentPatternSyntax} rows &&
                    // A one-element or empty queue pattern is still a
                    // sequence. Do not collapse it into a scalar concat.
                    ((lhs.ObjectType is UhdmObjectType.RefObj or UhdmObjectType.PartSelect &&
                      lhs.GetFieldRef("Actual_group") is { ObjectType: UhdmObjectType.ArrayVar } queueTarget &&
                      (queueTarget.GetFieldInt("VpiArrayType")==UhdmVpi.VpiQueueArray || sequenceAxes.ContainsKey(queueTarget))) ||
                     sequential ||
                     (lhs.ObjectType==UhdmObjectType.BitSelect && lhs.GetFieldRef("Actual_group") is { } rowTarget &&
                      sequenceAxes.ContainsKey(rowTarget)) ||
                     LookupContainer(bin.Left,scope)?.GetFieldList("Variables").FirstOrDefault()?.ObjectType==UhdmObjectType.ArrayVar) ?
                    RowPattern(rows,scope,asgn,sm,lhs.ObjectType==UhdmObjectType.RefObj ? lhs.GetFieldRef("Actual_group") : null) :
                    rhsSyn is ConcatenationExpressionSyntax values &&
                    // A fixed unpacked destination, like a queue, consumes
                    // each top-level item as one element. Scalar flattening
                    // would split packed subexpressions into extra elements.
                    ((lhs.ObjectType==UhdmObjectType.RefObj &&
                      lhs.GetFieldRef("Actual_group") is {ObjectType:UhdmObjectType.ArrayVar} fixedArray &&
                      fixedArray.GetFieldInt("VpiArrayType")==UhdmVpi.VpiStaticArray &&
                      scope.LookupArrayDims(lhs.Name) is {Dims.Length:1}) ||
                     (lhs.ObjectType is UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect &&
                      lhs.GetFieldRef("Actual_group") is {ObjectType:UhdmObjectType.ArrayVar} fixedSliceArr &&
                      fixedSliceArr.GetFieldInt("VpiArrayType")==UhdmVpi.VpiStaticArray &&
                      scope.LookupArrayDims(fixedSliceArr.Name) is {Dims.Length:1}) ||
                     LookupContainer(bin.Left,scope)?.GetFieldInt("VpiArrayType")==UhdmVpi.VpiQueueArray ||
                     ColumnPath(bin.Left,scope) is {Outer.Length:1,Inner.Length:0} member &&
                     sequenceAxes.ContainsKey(member.Field) &&
                     member.Field.GetFieldList("Variables").Single().GetFieldInt("VpiArrayType")==UhdmVpi.VpiQueueArray ||
                     bin.Left is IdentifierSelectNameSyntax selected && selected.Selectors.Count==1 &&
                     scope.LookupDecl(selected.Identifier.ValueText) is { } container &&
                     sequenceAxes.ContainsKey(container) &&
                     container.GetFieldList("Variables").Single().GetFieldInt("VpiArrayType")==UhdmVpi.VpiQueueArray) ?
                    QueueValues(values,scope,asgn,sm) :
                    rhsSyn is AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax pattern} &&
                    (lhs.ObjectType==UhdmObjectType.RefObj ? lhs.GetFieldRef("Actual_group") : LookupContainer(bin.Left,scope)) is { } map &&
                    HasMapDomain(map) ? MapPattern(map,lhs,pattern,scope,asgn,sm) :
                    rhsSyn is AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax {Items.Count:0}} empty &&
                    (lhs.ObjectType==UhdmObjectType.RefObj ? lhs.GetFieldRef("Actual_group") : LookupContainer(bin.Left,scope)) is { } target &&
                    HasMapDomain(target) ? EmptyMap(empty,asgn,sm) :
                    bin.Kind is SyntaxKind.AssignmentExpression or SyntaxKind.NonblockingAssignmentExpression &&
                    rhsSyn is AssignmentPatternExpressionSyntax {Type:null} ?
                    WholePattern(rhsSyn, asgn) ??
                    LowerAssigned(rhsSyn, bin.Left, scope, asgn, sm) :
                    bin.Kind is SyntaxKind.AssignmentExpression or SyntaxKind.NonblockingAssignmentExpression &&
                    StripParens(rhsSyn) is ConditionalExpressionSyntax && !sequential ?
                    EachResult(rhsSyn, WholePattern, scope, asgn, sm) ??
                    (IsSequence(destination) ? LowerExpr(rhsSyn, scope, asgn, sm) : LowerAssigned(rhsSyn, bin.Left, scope, asgn, sm)) :
                    sequential ? AsSequence(rhsSyn, () => LowerExpr(rhsSyn, scope, asgn, sm)) : LowerExpr(rhsSyn, scope, asgn, sm));
                if (nestedAxes.Count != 0) CheckRowTypes(bin.Left, rhsSyn, scope, asgn, sm);
                long compOp = CompoundAssignOp(bin.Kind);
                if (compOp != 0)
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = asgn;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", compOp);
                    // The assignment owns the lvalue. Reuse its identity for the implicit read.
                    op.AddListRef("Operands", lhs);
                    op.AddListRef("Operands", rhs);
                    rhs = op;
                }
                // Dynamic strings discard zero bytes on conversion. Leave
                // packed values and unpacked byte patterns untouched.
                if ((lhs.ObjectType==UhdmObjectType.RefObj &&
                    lhs.GetFieldRef("Actual_group")?.ObjectType==UhdmObjectType.StringVar ||
                    TryInferExprType(bin.Left, scope, asgn, sm)?.VarKind == UhdmObjectType.StringVar) &&
                    bin.Kind==SyntaxKind.AssignmentExpression &&
                    rhsSyn is LiteralExpressionSyntax {Kind:SyntaxKind.StringLiteralExpression} textLiteral &&
                    textLiteral.Literal.ValueText.Contains('\0'))
                    rhs.SetString("VpiValue","STRING:"+textLiteral.Literal.ValueText.Replace("\0",string.Empty));
                asgn.SetRef("Rhs", rhs);
                if (intraTiming != null && !scope.TimingOff)
                {
                    again:
                    switch (intraTiming)
                    {
                        case DelaySyntax dc:
                        {
                            LintIgnoredDelay("ASSIGNDLY", dc.Hash, sm);
                            var dnode = db.Create(UhdmObjectType.DelayControl);
                            dnode.Parent = asgn;
                            SetLoc(dnode, dc, sm);
                            bool isCycle = dc.Kind == SyntaxKind.CycleDelay;
                            dnode.SetString("VpiDelay", (isCycle ? "##" : "#") + new SyntaxPrinter().Print(dc.DelayValue).ToString());
                            dnode.SetRef("Delay", LowerExpr(dc.DelayValue, scope, dnode, sm));
                            if (isCycle)
                            {
                                var cdAttr = db.Create(UhdmObjectType.Attribute);
                                cdAttr.Parent = dnode;
                                SetLoc(cdAttr, dc, sm);
                                cdAttr.SetString("VpiName", "vfe.cycle_delay.1");
                                cdAttr.SetString("VpiValue", "1");
                                dnode.AddListRef("Attributes", cdAttr);
                            }
                            asgn.SetRef("Delay_control", dnode);
                            break;
                        }
                        case OneStepDelaySyntax:
                        {
                            var dnode = db.Create(UhdmObjectType.DelayControl);
                            dnode.Parent = asgn;
                            SetLoc(dnode, intraTiming, sm);
                            dnode.SetString("VpiDelay", "#1step");
                            asgn.SetRef("Delay_control", dnode);
                            break;
                        }
                        case RepeatedEventControlSyntax { EventControl: EventControlWithExpressionSyntax or EventControlSyntax } counted:
                        {
                            // The count goes where a delay would be, with a mark. No other assignment has both a delay and an event.
                            var times = db.Create(UhdmObjectType.DelayControl);
                            times.Parent = asgn;
                            SetLoc(times, counted, sm);
                            times.SetRef("Delay", LowerExpr(counted.Expr, scope, times, sm));
                            var mark = db.Create(UhdmObjectType.Attribute);
                            mark.Parent = times;
                            SetLoc(mark, counted, sm);
                            mark.SetString("VpiName", "vfe.repeat_event.1");
                            mark.SetString("VpiValue", "1");
                            times.AddListRef("Attributes", mark);
                            asgn.SetRef("Delay_control", times);
                            intraTiming = counted.EventControl;
                            goto again;
                        }
                        case EventControlWithExpressionSyntax ecwe:
                        {
                            var ec = db.Create(UhdmObjectType.EventControl);
                            ec.Parent = asgn;
                            SetLoc(ec, ecwe, sm);
                            if (LowerEventExpr(ecwe.Expr, scope, ec, sm) is { } cond)
                                ec.SetRef("VpiCondition", cond);
                            asgn.SetRef("Event_control", ec);
                            break;
                        }
                        case EventControlSyntax ecn:
                        {
                            var ec = db.Create(UhdmObjectType.EventControl);
                            ec.Parent = asgn;
                            SetLoc(ec, ecn, sm);
                            ec.SetRef("VpiCondition", LowerEventName(ecn.EventName, scope, ec, sm));
                            asgn.SetRef("Event_control", ec);
                            break;
                        }
                        default:
                            AddError($"VFE_UNSUPPORTED_TIMING_CONTROL {asgn.File}:{asgn.LineNo} unsupported intra-assignment timing control");
                            break;
                    }
                }
                return WithFixedRow(asgn,lhs,parent,sm,expr);
            }
            if (expr.Kind is SyntaxKind.PostincrementExpression or SyntaxKind.PostdecrementExpression
                or SyntaxKind.UnaryPreincrementExpression or SyntaxKind.UnaryPredecrementExpression)
            {
                return LowerUpdate(expr, scope, parent, sm, statement:true);
            }
            // A bare procedure name is a call statement. Preserve the same
            // task-call convention used for an explicit empty argument list.
            if (expr is IdentifierNameSyntax bare)
            {
                string name=bare.Identifier.ValueText;
                var hiding=HidingMethod(name,scope);
                var call=db.Create(hiding?.ObjectType==UhdmObjectType.Function ? UhdmObjectType.FuncCall : UhdmObjectType.TaskCall);
                call.Parent=parent;
                SetLoc(call,bare,sm);
                call.SetString("VpiName",name);
                if (hiding?.ObjectType==UhdmObjectType.Function) call.SetRef("Function",hiding);
                var target=scope.LookupDecl(name) is { ObjectType: UhdmObjectType.Task or UhdmObjectType.Function } procedure
                    ? procedure : scope.LookupFunction(name);
                if (target?.ObjectType==UhdmObjectType.Task) call.SetRef("Task",target);
                else if (target?.ObjectType!=UhdmObjectType.Function)
                    AddError($"VFE_UNRESOLVED_PROCEDURE {call.File}:{call.LineNo} {name}");
                BindCallArguments(call, target?.ObjectType is UhdmObjectType.Function or UhdmObjectType.Task ? target : null, null, scope, sm);
                return call;
            }
            if (expr is MemberAccessExpressionSyntax &&
                MethodCall(expr,null,scope,parent,sm,true) is { } shorthand) return shorthand;
            if (expr is InvocationExpressionSyntax inv)
            {
                if (MethodCall(inv.Left,inv.Arguments,scope,parent,sm,true) is { } method) return method;
                bool unitCall = inv.Left is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: var unitL, Right: IdentifierNameSyntax } &&
                    IsUnitScopeRef(unitL);
                string fn = unitCall
                    ? ((IdentifierNameSyntax)((ScopedNameSyntax)inv.Left).Right).Identifier.ValueText
                    : inv.Left switch
                    {
                        SystemNameSyntax sn => sn.SystemIdentifier.ValueText,
                        IdentifierNameSyntax id => id.Identifier.ValueText,
                        ScopedNameSyntax sc => ExtractNameText(sc),
                        _ => string.Empty,
                    };
                if (fn.Length > 0)
                {
                    // `import "DPI-C" ... \$name` declares an ordinary subroutine that is called as $name.
                    var named = unitCall || inv.Left is not SystemNameSyntax ? null : scope.LookupFunction(fn);
                    bool isSys = fn.StartsWith('$') && named is null;
                    // A discarded static function is still a Function in packed UHDM.
                    var target = isSys || unitCall ? null : named ??
                        (inv.Left is IdentifierNameSyntax ? HidingMethod(fn, scope) : StaticMember(inv.Left, scope, "Task_funcs", sm));
                    bool isFunction = target?.ObjectType==UhdmObjectType.Function ||
                        (unitCall && rootScope.LookupFunction(fn)?.ObjectType == UhdmObjectType.Function);
                    if (isSys && fn == "$sdf_annotate") WarnIgnored("$sdf_annotate does nothing, so delays from the file are missing", inv, sm);
                    var call = db.Create(isSys ? UhdmObjectType.SysTaskCall :
                        isFunction ? UhdmObjectType.FuncCall : UhdmObjectType.TaskCall);
                    call.Parent = parent;
                    SetLoc(call, inv, sm);
                    call.SetString("VpiName", fn);
                    if (unitCall)
                    {
                        var uTarget = rootScope.LookupFunction(fn) ?? (rootScope.LookupDecl(fn) is { ObjectType: UhdmObjectType.Task } utd ? utd : null);
                        if (uTarget != null) call.SetRef(uTarget.ObjectType == UhdmObjectType.Function ? "Function" : "Task", uTarget);
                    }
                    else if (target!=null)
                    {
                        call.SetRef(isFunction ? "Function" : "Task", target);
                        if (inv.Left is ScopedNameSyntax { Left: ClassNameSyntax })
                            call.SetString("VpiName",target.Parent!.Name+"::"+target.Name);
                    }
                    // Inside a function its name is also the result variable, and a recursive call finds that first.
                    else if (!isSys && scope.LookupDecl(fn) is { ObjectType: UhdmObjectType.Task } td)
                        call.SetRef("Task", td);
                    if (!isSys)
                    {
                        var sigTarget = target;
                        if (sigTarget is null && unitCall)
                            sigTarget = rootScope.LookupFunction(fn) ?? (rootScope.LookupDecl(fn) is { ObjectType: UhdmObjectType.Task } utd2 ? utd2 : null);
                        if (sigTarget is null && !unitCall && inv.Left is ScopedNameSyntax { Left: IdentifierNameSyntax fp, Right: IdentifierNameSyntax fs })
                        {
                            string pn = fp.Identifier.ValueText, snm = fs.Identifier.ValueText;
                            EnsurePackageElaborated(pn);
                            if (pkgFunctions.TryGetValue(pn, out var fm) && fm.TryGetValue(snm, out var ptf))
                                sigTarget = ptf;
                        }
                        sigTarget ??= scope.LookupFunction(fn) ?? (scope.LookupDecl(fn) is { ObjectType: UhdmObjectType.Task } td2 ? td2 : null);
                        BindCallArguments(call, sigTarget, inv.Arguments, scope, sm);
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
                            // A null argument of a display task prints one space (21.2.1).
                            if (a is EmptyArgumentSyntax && inv.Arguments.Parameters.Count > 1 && IsDisplayTask(fn))
                            {
                                var space = db.Create(UhdmObjectType.Constant);
                                space.Parent = call;
                                SetLoc(space, a, sm);
                                space.SetInt("VpiConstType", UhdmVpi.VpiStringConst);
                                space.SetString("VpiValue", "STRING: ");
                                space.SetString("VpiDecompile", " ");
                                space.SetInt("VpiSize", 8);
                                call.AddListRef("Tf_call_args", space);
                                continue;
                            }
                            ExpressionSyntax? e = a switch
                            {
                                OrderedArgumentSyntax oa => UnwrapPropExpr(oa.Expr),
                                NamedArgumentSyntax na => UnwrapPropExpr(na.Expr),
                                _ => null,
                            };
                            if (e is not null)
                                call.AddListRef("Tf_call_args", LowerExpr(e, scope, call, sm));
                        }
                    }
                    return call;
                }
            }
            var nullStmt = db.Create(UhdmObjectType.NullStmt);
            nullStmt.Parent = parent;
            SetLoc(nullStmt, expr, sm);
            return nullStmt;
        }

        private static long CompoundAssignOp(SyntaxKind k) => k switch
        {
            SyntaxKind.AddAssignmentExpression => UhdmVpi.VpiAddOp,
            SyntaxKind.SubtractAssignmentExpression => UhdmVpi.VpiSubOp,
            SyntaxKind.MultiplyAssignmentExpression => UhdmVpi.VpiMultOp,
            SyntaxKind.DivideAssignmentExpression => UhdmVpi.VpiDivOp,
            SyntaxKind.ModAssignmentExpression => UhdmVpi.VpiModOp,
            SyntaxKind.AndAssignmentExpression => UhdmVpi.VpiBitAndOp,
            SyntaxKind.OrAssignmentExpression => UhdmVpi.VpiBitOrOp,
            SyntaxKind.XorAssignmentExpression => UhdmVpi.VpiBitXorOp,
            SyntaxKind.LogicalLeftShiftAssignmentExpression => UhdmVpi.VpiLShiftOp,
            SyntaxKind.LogicalRightShiftAssignmentExpression => UhdmVpi.VpiRShiftOp,
            SyntaxKind.ArithmeticLeftShiftAssignmentExpression => UhdmVpi.VpiArithLShiftOp,
            SyntaxKind.ArithmeticRightShiftAssignmentExpression => UhdmVpi.VpiArithRShiftOp,
            _ => 0,
        };

        private UhdmNode EnsureGlobalClock(ScopeContext scope, SyntaxNode locSyn, SourceManager sm)
        {
            var modScope = scope;
            while (modScope.Parent is not null &&
                   (modScope.ScopeNode is null || modScope.ScopeNode.ObjectType != UhdmObjectType.ModuleInst))
            {
                modScope = modScope.Parent;
            }
            const string gclkName = "__vf_gbl_clk";
            if (modScope.Decls.TryGetValue(gclkName, out var existing))
                return existing;

            var owner = modScope.ScopeNode!;
            var ti = ResolveDataType(null, modScope, owner, sm);
            var gclk = EmitSignalDecl(modScope, owner, gclkName, ti, isNet: false, null, isPort: false, sm);
            SetLoc(gclk, locSyn, sm);
            var attr = db.Create(UhdmObjectType.Attribute);
            attr.Parent = gclk;
            SetLoc(attr, locSyn, sm);
            attr.SetString("VpiName", "gclk");
            gclk.AddListRef("Attributes", attr);
            if (owner.GetBool(UhdmVpi.VpiTopModule))
            {
                long nextIdx = owner.Many(UhdmVpi.VpiPort).Count;
                var port = CreatePort(owner, gclkName, UhdmVpi.VpiInput, gclk, ti, nextIdx, locSyn, sm);
                var pattr = db.Create(UhdmObjectType.Attribute);
                pattr.Parent = port;
                SetLoc(pattr, locSyn, sm);
                pattr.SetString("VpiName", "gclk");
                port.AddListRef("Attributes", pattr);
            }
            return gclk;
        }

        private UhdmNode LowerEventName(ExpressionSyntax name, ScopeContext scope, UhdmNode parent, SourceManager sm) =>
            (IsGlobalClock(name) ? LowerEventExpr(new SignalEventExpressionSyntax(Token.Empty, name, null), scope, parent, sm) : null) ??
            LowerSequenceEvent(name, scope, parent, sm) ?? LowerExpr(name, scope, parent, sm);

        private UhdmNode? LowerEventExpr(EventExpressionSyntax? ev, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (ev is null) return null;
            switch (ev)
            {
                case ParenthesizedEventExpressionSyntax pev:
                    return LowerEventExpr(pev.Expr, scope, parent, sm);
                case SignalEventExpressionSyntax se:
                {
                    UhdmNode? evNode;
                    if (se.Expr is SystemNameSyntax sn && IsGlobalClock(sn))
                    {
                        if (LowerGlobalClock(sn, scope, parent, sm) is { } declared) return declared;
                        var gclk = EnsureGlobalClock(scope, sn, sm);
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, se, sm);
                        op.SetInt("VpiOpType", se.Edge.Kind == TokenKind.NegEdgeKeyword ? UhdmVpi.VpiNegedgeOp : UhdmVpi.VpiPosedgeOp);
                        var r = MakeRefObj("__vf_gbl_clk", gclk, op);
                        SetLoc(r, sn, sm);
                        op.AddListRef("Operands", r);
                        evNode = op;
                    }
                    else if (se.Edge.Kind is TokenKind.PosEdgeKeyword or TokenKind.NegEdgeKeyword)
                    {
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, se, sm);
                        op.SetInt("VpiOpType", se.Edge.Kind == TokenKind.PosEdgeKeyword ? UhdmVpi.VpiPosedgeOp : UhdmVpi.VpiNegedgeOp);
                        op.AddListRef("Operands", LowerExpr(se.Expr, scope, op, sm));
                        evNode = op;
                    }
                    else if (se.Edge.Kind == TokenKind.EdgeKeyword)
                    {
                        var orOp = db.Create(UhdmObjectType.Operation);
                        orOp.Parent = parent;
                        SetLoc(orOp, se, sm);
                        orOp.SetInt("VpiOpType", UhdmVpi.VpiEventOrOp);
                        foreach (int ot in new[] { UhdmVpi.VpiPosedgeOp, UhdmVpi.VpiNegedgeOp })
                        {
                            var subOp = db.Create(UhdmObjectType.Operation);
                            subOp.Parent = orOp;
                            SetLoc(subOp, se, sm);
                            subOp.SetInt("VpiOpType", ot);
                            subOp.AddListRef("Operands", LowerExpr(se.Expr, scope, subOp, sm));
                            orOp.AddListRef("Operands", subOp);
                        }
                        evNode = orOp;
                    }
                    else
                    {
                        evNode = LowerSequenceEvent(se.Expr, scope, parent, sm) ?? LowerExpr(se.Expr, scope, parent, sm);
                    }
                    if (evNode is null) return null;
                    if (se.IffClause?.Expr is { } iffExpr)
                    {
                        if (evNode.ObjectType == UhdmObjectType.Operation &&
                            evNode.GetFieldInt("VpiOpType") is UhdmVpi.VpiPosedgeOp or UhdmVpi.VpiNegedgeOp)
                        {
                            evNode.AddListRef("Operands", LowerExpr(iffExpr, scope, evNode, sm));
                            return evNode;
                        }
                        var iffOp = db.Create(UhdmObjectType.Operation);
                        iffOp.Parent = parent;
                        SetLoc(iffOp, se, sm);
                        iffOp.SetInt("VpiOpType", UhdmVpi.VpiIffOp);
                        evNode.Parent = iffOp;
                        iffOp.AddListRef("Operands", evNode);
                        iffOp.AddListRef("Operands", LowerExpr(iffExpr, scope, iffOp, sm));
                        return iffOp;
                    }
                    return evNode;
                }
                case BinaryEventExpressionSyntax be:
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, be, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiEventOrOp);
                    if (LowerEventExpr(be.Left, scope, op, sm) is { } l) op.AddListRef("Operands", l);
                    if (LowerEventExpr(be.Right, scope, op, sm) is { } r) op.AddListRef("Operands", r);
                    return op;
                }
                default:
                    return null;
            }
        }
    }
}
