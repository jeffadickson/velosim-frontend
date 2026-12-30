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
        // A bare generate region has no scope. Conditional and loop generate
        // constructs still require their own elaboration and instance paths.
        private void FlattenGenRegions(IReadOnlyList<MemberSyntax> mems, List<MemberSyntax> dst)
        {
            foreach (var mem in mems)
            {
                if (mem is GenerateRegionSyntax gr) FlattenGenRegions(gr.Members.Items, dst);
                else if (mem is SpecparamDeclarationSyntax sp) dst.Add(SpecparamConstant(sp));
                else
                {
                    if (mem is SpecifyBlockSyntax block)
                        foreach (var item in block.Items.Items)
                            if (item is SpecparamDeclarationSyntax inner) dst.Add(SpecparamConstant(inner));
                    dst.Add(mem);
                }
            }
        }

        private readonly Dictionary<SpecparamDeclarationSyntax, ParameterDeclarationStatementSyntax> specparamConstants =
            new(ReferenceEqualityComparer.Instance);

        // A specify parameter is a constant of its module that no instance can override (IEEE 1800-2017 6.20.5), so
        // the rest of the elaborator sees a local parameter. Of a pulse limit's pair it is the first, the reject limit.
        private ParameterDeclarationStatementSyntax SpecparamConstant(SpecparamDeclarationSyntax specparam)
        {
            if (specparamConstants.TryGetValue(specparam, out var known)) return known;
            List<SyntaxElement<DeclaratorSyntax>> declarators = [];
            foreach (var declarator in specparam.Declarators.Nodes)
                declarators.Add(new DeclaratorSyntax(declarator.Name, SyntaxList<VariableDimensionSyntax>.Empty,
                    new EqualsValueClauseSyntax(declarator.EqualsToken, declarator.Value1)));
            var keyword = new Token(TokenKind.LocalParamKeyword, "localparam", specparam.Keyword.Location, specparam.Keyword.TriviaList);
            return specparamConstants[specparam] = new ParameterDeclarationStatementSyntax(specparam.Attributes,
                new ParameterDeclarationSyntax(keyword, specparam.Type, new SeparatedSyntaxList<DeclaratorSyntax>(declarators)), specparam.Semi);
        }

        private sealed record PendingDefParam(string[] Path, ExpressionSyntax Expr, ScopeContext SrcScope, SourceManager SrcSm);
        private readonly Dictionary<UhdmNode, List<PendingDefParam>> pendingDefParamsByParent = new(ReferenceEqualityComparer.Instance);

        private void RegisterDefParams(IReadOnlyList<MemberSyntax> members, ScopeContext scope, UhdmNode scopeNode,
            SourceManager sm, string? instName = null, string? defName = null, bool isTop = false)
        {
            HashSet<string>? childNames = null;
            foreach (var mem in members)
            {
                if (mem is not DefParamSyntax dps) continue;
                foreach (var assign in dps.Assignments.Nodes)
                {
                    if (assign.Setter?.Expr is not { } rhsExpr) continue;
                    var parts = new List<string>();
                    if (!CollectDottedParts(assign.Name, parts) || parts.Count < 2) continue;
                    if (isTop && (parts[0] == instName || parts[0] == defName))
                    {
                        childNames ??= new HashSet<string>(StringComparer.Ordinal);
                        if (childNames.Count == 0) CollectHierInstNames(members, childNames);
                        if (!childNames.Contains(parts[0]) && parts.Count >= 3)
                            parts.RemoveAt(0);
                    }
                    if (!pendingDefParamsByParent.TryGetValue(scopeNode, out var list))
                        pendingDefParamsByParent[scopeNode] = list = [];
                    list.Add(new PendingDefParam([.. parts], rhsExpr, scope, sm));
                }
            }
        }

        private bool instanceDepthExceeded;

        private UhdmNode? ElaborateModule(ModuleDef def, string instName, string hierPath, bool isTop,
            UhdmNode parentNode, IReadOnlyDictionary<string, long> namedOverrides, List<long?> orderedOverrides, int depth,
            IReadOnlyDictionary<string, TypeInfo>? namedTypeOverrides = null, List<TypeInfo?>? orderedTypeOverrides = null,
            IReadOnlyDictionary<string, string>? namedStrOverrides = null, List<string?>? orderedStrOverrides = null,
            IReadOnlyDictionary<string, ConstBits>? namedBitsOverrides = null, List<ConstBits?>? orderedBitsOverrides = null,
            IReadOnlyDictionary<string, Dictionary<string, (long Val, ConstBits? Bits)>>? ifaceParamOverrides = null,
            ScopeContext? callerScope = null,
            IReadOnlyDictionary<string,InterfaceBinding>? genericBindings = null,ParameterActuals? actuals=null,
            IReadOnlyList<PendingDefParam>? childDefParams = null,
            IReadOnlyDictionary<string, double>? namedRealOverrides = null, List<double?>? orderedRealOverrides = null,
            IReadOnlyList<string>? activeLiblist = null)
        {
            // A module that instantiates itself twice would otherwise build 2^MaxDepth
            // instances. The first path to reach the limit already fails the design.
            if (instanceDepthExceeded) return null;
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (depth > options.MaxDepth)
            {
                instanceDepthExceeded = true;
                AddError("module instantiation depth exceeded at " + hierPath);
                return null;
            }

            var mod = def.Syntax;
            var sm = def.Sm;
            string defName = mod.Header.Name.ValueText;
            if (mod.Kind == SyntaxKind.InterfaceDeclaration && !InterfaceHasDeclaredParams(def))
                elaboratedIfaceDefs.Add(defName);

            var inst = db.Create(UhdmObjectType.ModuleInst);
            inst.Parent = parentNode;
            SetLoc(inst, mod, sm);
            string modLib = string.IsNullOrEmpty(def.Library) ? "work" : def.Library;
            inst.SetString("VpiLibrary", modLib);
            inst.SetString("VpiDefName", modLib + "@" + defName);
            inst.SetString("VpiName", instName);
            inst.SetString("VpiFullName", hierPath);
            inst.SetBool("VpiTopModule", isTop);
            if (def.UnconnectedDrive is TokenKind.Pull0Keyword or TokenKind.Pull1Keyword)
                unconnectedDriveByInst[inst] = def.UnconnectedDrive;
            if (childDefParams is { Count: > 0 })
                pendingDefParamsByParent[inst] = [.. childDefParams];
            if (mod.Kind == SyntaxKind.ProgramDeclaration)
            {
                var progTag = db.Create(UhdmObjectType.Attribute);
                progTag.Parent = inst;
                progTag.SetString("VpiName", "vfe.program.1");
                progTag.SetString("VpiValue", "1");
                inst.AddListRef("Attributes", progTag);
            }

            var scope = new ScopeContext { ScopeNode = inst, Parent = ModuleTypeParent(def), HierPath = hierPath, Body = mod.Members.Items,
                Instance = instName, Definition = defName, Caller = callerScope, Library = modLib, ActiveLiblist = activeLiblist, AutomaticLocals = mod.Header.Lifetime.Kind==TokenKind.AutomaticKeyword,
                AutomaticUnit = mod.Header.Lifetime.Kind==TokenKind.AutomaticKeyword };
            {
                bool hdrTracingOff = false;
                ScanTracingPragmasFromToken(mod.Header.ModuleKeyword, ref hdrTracingOff);
                ScanTracingPragmasFromToken(mod.Header.Lifetime, ref hdrTracingOff);
                ScanTracingPragmasFromToken(mod.Header.Name, ref hdrTracingOff);
                foreach (var imp in mod.Header.Imports.Items) ScanTracingPragmas(imp, ref hdrTracingOff);
                ScanTracingPragmas(mod.Header.Parameters, ref hdrTracingOff);
                scope.TracingOff = hdrTracingOff;
            }

            ExtractLocalTimeUnits(mod.Members.Items, out var localTu, out var localTp);
            var (effTu, effTp) = ResolveEffectiveTimeScale(localTu, localTp, def.CuUnitExp, def.CuPrecExp, def.DirUnitExp, def.DirPrecExp);
            if (effTu.HasValue || effTp.HasValue)
            {
                scope.SetTimescale(effTu, effTp);
                AttachTimeScale(inst, effTu, effTp, sm, mod);
            }

            // Explicit interface headers and bare named interface ports share
            // the same receiver. Narrow the method view at a declared modport.
            if (genericBindings!=null)
                foreach (var (port,binding) in genericBindings) scope.IfaceBindings[port]=binding;

            foreach (var imp in mod.Header.Imports.Items)
                Import(imp, scope);

            var flatMembers = new List<MemberSyntax>();
            FlattenGenRegions(mod.Members.Items, flatMembers);
            if (bindEntries.Count > 0) moduleOfInstance[hierPath] = defName;
            DeclareGlobalClock(flatMembers, scope, sm);
            foreach (var m in flatMembers)
            {
                if (m is PackageImportDeclarationSyntax imp)
                {
                    Import(imp, scope);
                }
                else if (m is FunctionDeclarationSyntax fd)
                {
                    string fname = ExtractNameText(fd.Prototype.Name);
                    if (fname.Length > 0) scope.FuncDecls[fname] = fd;
                }
                else if (m is LetDeclarationSyntax ld)
                {
                    string lname = ld.Identifier.ValueText;
                    if (lname.Length > 0) scope.LetDecls[lname] = new LetInfo(ld, scope);
                }
            }

            int paramPos = 0;
            if (mod.Header.Parameters is not null)
            {
                Token? lastParamKw = null;
                DataTypeSyntax? lastParamType = null;
                foreach (var pbase in mod.Header.Parameters.Declarations.Nodes)
                {
                    if (pbase is ParameterDeclarationSyntax pd)
                    {
                        Token effKw = pd.Keyword;
                        DataTypeSyntax effType = pd.Type;
                        if (!pd.Keyword.IsEmpty)
                        {
                            lastParamKw = pd.Keyword;
                            lastParamType = pd.Type;
                        }
                        else
                        {
                            if (lastParamKw is { } prevKw) effKw = prevKw;
                            if (pd.Type is ImplicitTypeSyntax { Signing.IsEmpty: true, Dimensions.Count: 0 } && lastParamType is not null)
                                effType = lastParamType;
                        }
                        effType = BasicType(effType, scope);
                        bool isLocal = effKw.Kind == TokenKind.LocalParamKeyword;
                        var explicitTypeInfo = ResolveExplicitParamType(effType, scope);
                        (uint? Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            if (explicitTypeInfo is { PackedDims.Length: >= 1 } eti2)
                                scope.ParamPackedDims[pname] = eti2.PackedDims;
                            int curPos = paramPos;
                            if (!isLocal) paramPos++;
                            if (StoreConstant(effType, decl, isLocal ? null : actuals?.Find(pname, curPos), callerScope, scope, inst, sm)) continue;
                            if (BindTextArray(pd,decl,isLocal ? null : actuals?.Find(pname,curPos),callerScope,scope,sm)) continue;

                            bool isRealType = effType.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType;
                            bool overridden = false;
                            if (!isLocal)
                            {
                                if (BindArrayActual(pd,decl,actuals,curPos,callerScope,scope,inst,effType,sm)) continue;
                                if (namedStrOverrides is not null && namedStrOverrides.TryGetValue(pname, out var sov)) { BindTextParameter(scope,inst,effType,decl,sov,isLocal,true,sm,explicitWs); continue; }
                                if (orderedStrOverrides is not null && curPos < orderedStrOverrides.Count && orderedStrOverrides[curPos] is string osov) { BindTextParameter(scope,inst,effType,decl,osov,isLocal,true,sm,explicitWs); continue; }
                                if (namedRealOverrides is not null && namedRealOverrides.TryGetValue(pname, out double rov))
                                {
                                    if (isRealType || (effType is ImplicitTypeSyntax && explicitWs is null))
                                        EmitRealParameter(scope, inst, effType, decl, pname, rov, isLocal, true, sm);
                                    else
                                    {
                                        long riv = (long)Math.Round(rov, MidpointRounding.AwayFromZero);
                                        ConstBits? cbOpt = explicitWs is (uint ewR, bool esR) ? ConstBits.FromI64(riv, ewR, esR)
                                            : explicitWs is (null, bool esR2) ? ConstBits.FromI64(riv, 32, esR2) : null;
                                        EmitParameter(scope, inst, effType, decl, pname, riv, isLocal, true, sm, cbOpt);
                                    }
                                    continue;
                                }
                                if (orderedRealOverrides is not null && curPos < orderedRealOverrides.Count && orderedRealOverrides[curPos] is double orov)
                                {
                                    if (isRealType || (effType is ImplicitTypeSyntax && explicitWs is null))
                                        EmitRealParameter(scope, inst, effType, decl, pname, orov, isLocal, true, sm);
                                    else
                                    {
                                        long riv = (long)Math.Round(orov, MidpointRounding.AwayFromZero);
                                        ConstBits? cbOpt = explicitWs is (uint ewR, bool esR) ? ConstBits.FromI64(riv, ewR, esR)
                                            : explicitWs is (null, bool esR2) ? ConstBits.FromI64(riv, 32, esR2) : null;
                                        EmitParameter(scope, inst, effType, decl, pname, riv, isLocal, true, sm, cbOpt);
                                    }
                                    continue;
                                }
                                if (namedBitsOverrides is not null && namedBitsOverrides.TryGetValue(pname, out var bov))
                                {
                                    if (isRealType) { EmitRealParameter(scope, inst, effType, decl, pname, (double)bov.ToI64(), isLocal, true, sm); continue; }
                                    if (!isLocal && OverridesWithUnknown(bov, explicitWs, actuals, pname, curPos, callerScope) &&
                                        BindParameterActual(actuals?.Find(pname, curPos), callerScope, scope, inst, effType, explicitTypeInfo, decl, sm)) continue;
                                    var cb = CoerceOverride(bov, explicitWs, actuals, pname, curPos, callerScope);
                                    EmitParameter(scope, inst, effType, decl, pname, cb.ToI64(), isLocal, true, sm, cb);
                                    continue;
                                }
                                if (orderedBitsOverrides is not null && curPos < orderedBitsOverrides.Count && orderedBitsOverrides[curPos] is ConstBits obov)
                                {
                                    if (isRealType) { EmitRealParameter(scope, inst, effType, decl, pname, (double)obov.ToI64(), isLocal, true, sm); continue; }
                                    if (!isLocal && OverridesWithUnknown(obov, explicitWs, actuals, pname, curPos, callerScope) &&
                                        BindParameterActual(actuals?.Find(pname, curPos), callerScope, scope, inst, effType, explicitTypeInfo, decl, sm)) continue;
                                    var cb = CoerceOverride(obov, explicitWs, actuals, pname, curPos, callerScope);
                                    EmitParameter(scope, inst, effType, decl, pname, cb.ToI64(), isLocal, true, sm, cb);
                                    continue;
                                }
                                if (namedOverrides.TryGetValue(pname, out long ov))
                                {
                                    if (isRealType) { EmitRealParameter(scope, inst, effType, decl, pname, (double)ov, isLocal, true, sm); continue; }
                                    ConstBits? cbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(ov, ew, es)
                                        : explicitWs is (null, bool es2h) ? ConstBits.FromI64(ov, 32, es2h) : null;
                                    EmitParameter(scope, inst, effType, decl, pname, ov, isLocal, true, sm, cbOpt);
                                    continue;
                                }
                                if (curPos < orderedOverrides.Count && orderedOverrides[curPos] is long ov2)
                                {
                                    if (isRealType) { EmitRealParameter(scope, inst, effType, decl, pname, (double)ov2, isLocal, true, sm); continue; }
                                    ConstBits? cbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(ov2, ew, es)
                                        : explicitWs is (null, bool es2h) ? ConstBits.FromI64(ov2, 32, es2h) : null;
                                    EmitParameter(scope, inst, effType, decl, pname, ov2, isLocal, true, sm, cbOpt);
                                    continue;
                                }
                            }
                            if (!isLocal && BindParameterActual(actuals?.Find(pname, curPos), callerScope, scope, inst, effType, explicitTypeInfo, decl, sm)) continue;
                            if (EvalConstArrayParam(pd, decl, scope, sm, effType) is { } carr)
                            {
                                scope.ConstArrays[pname] = carr;
                                carr.Declared = (effType, decl, scope, inst, sm);
                                continue;
                            }
                            if (TryEvalConstFormatParam(effType, decl, scope) is string fmtVal)
                            {
                                scope.FormatParams[pname] = fmtVal;
                                if (!HasPackedParamValue(decl, effType, scope)) continue;
                            }
                            if (effType.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType)
                            {
                                double rval = RealParameterValue(decl, pname, scope, sm);
                                EmitRealParameter(scope, inst, effType, decl, pname, rval, isLocal, false, sm);
                                continue;
                            }
                            if (decl.Initializer?.Expr is { } ie)
                            {
                                if (IsUnboundedExpr(ie, scope))
                                {
                                    scope.UnboundedParams.Add(pname);
                                    ConstBits? cbOpt = explicitWs is (uint ewU, bool esU) ? ConstBits.FromI64(0, ewU, esU)
                                        : explicitWs is (null, bool esU2) ? ConstBits.FromI64(0, 32, esU2) : null;
                                    EmitParameter(scope, inst, effType, decl, pname, 0, isLocal, false, sm, cbOpt);
                                    continue;
                                }
                                if (EvalParamText(ie, scope, inst, sm) is string sv) { BindTextParameter(scope,inst,effType,decl,sv,isLocal,false,sm,explicitWs); continue; }
                                if (IsStringCall(ie,scope))
                                {
                                    var location=decl.Name.Location;
                                    AddError($"VFE_CONST_STRING {sm.GetFileName(location)}:{sm.GetLineNumber(location)} cannot evaluate string initializer for {pname}");
                                    continue;
                                }
                                if (effType is ImplicitTypeSyntax && explicitWs is null && EvalConstReal(ie, scope) is double irv)
                                {
                                    EmitRealParameter(scope, inst, effType, decl, pname, irv, isLocal, false, sm);
                                    continue;
                                }
                                if (explicitWs is not null && EvalConstReal(ie, scope) is double irvInt && double.IsFinite(irvInt))
                                {
                                    long riv = (long)Math.Round(irvInt, MidpointRounding.AwayFromZero);
                                    var cb = CoerceParamBits(ie, ConstBits.FromI64(riv, 64, true), explicitWs);
                                    EmitParameter(scope, inst, effType, decl, pname, cb.ToI64(), isLocal, overridden, sm, cb);
                                    continue;
                                }
                                if (EvalConstStructParam(effType, ie, scope) is { } stVal)
                                {
                                    EmitParameter(scope, inst, effType, decl, pname, stVal.Full.ToI64(), isLocal, overridden, sm, stVal.Full);
                                    foreach (var (fname, fb) in stVal.Fields)
                                    {
                                        string fk = $"{pname}.{fname}";
                                        scope.Params[fk] = fb.ToI64();
                                        scope.WideParams[fk] = fb;
                                    }
                                    continue;
                                }
                                if (UnassignedFunctionResult(ie, scope, inst, explicitWs, sm) is { } unassigned)
                                {
                                    EmitParameter(scope, inst, effType, decl, pname, 0, isLocal, overridden, sm, null, unassigned);
                                    continue;
                                }
                                if (EvalParamBits(ie, scope, explicitTypeInfo, pd.Type) is ConstBits bv)
                                {
                                    var cb = CoerceParamBits(ie, bv, explicitWs);
                                    EmitParameter(scope, inst, effType, decl, pname, cb.ToI64(), isLocal, overridden, sm, cb);
                                    continue;
                                }
                            }
                            long? headerVal = decl.Initializer?.Expr is { } ie2 ? EvalParamNumber(ie2, scope, explicitTypeInfo, pd.Type) : null;
                            if (headerVal is null && decl.Initializer?.Expr is { } ie4 &&
                                TryLowerFourStateParamConst(ie4, scope, inst, explicitWs, sm, pd.Type, explicitTypeInfo) is { } raw4)
                            {
                                EmitParameter(scope, inst, effType, decl, pname, 0, isLocal, overridden, sm, null, raw4);
                                continue;
                            }
                            if (headerVal is null && decl.Initializer?.Expr is not null) ReportUnresolvedParameter(decl, pname, sm);
                            long val = headerVal ?? 0;
                            ConstBits? fbOpt = explicitWs is (uint ew2, bool es2) ? ConstBits.FromI64(val, ew2, es2)
                                : explicitWs is (null, bool es2b) ? ConstBits.FromI64(val, 32, es2b) : null;
                            EmitParameter(scope, inst, effType, decl, pname, val, isLocal, overridden, sm, fbOpt);
                        }
                    }
                    else if (pbase is TypeParameterDeclarationSyntax tpd)
                    {
                        if (!tpd.Keyword.IsEmpty) lastParamKw = tpd.Keyword;
                        lastParamType = null;
                        bool isLocal = (tpd.Keyword.IsEmpty ? lastParamKw : tpd.Keyword)?.Kind == TokenKind.LocalParamKeyword;
                        foreach (var decl in tpd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            var ti = TypeInfo.Default;
                            bool overridden = false;
                            if (!isLocal)
                            {
                                if (namedTypeOverrides is not null && namedTypeOverrides.TryGetValue(pname, out var ov)) { ti = ov; overridden = true; }
                                else if (orderedTypeOverrides is not null && paramPos < orderedTypeOverrides.Count && orderedTypeOverrides[paramPos] is TypeInfo ovi) { ti = ovi; overridden = true; }
                                paramPos++;
                            }
                            if (!overridden && decl.Assignment?.Type is { } dt)
                                ti = ResolveDataType(dt, scope, inst, sm);
                            EmitTypeParameter(scope, inst, decl, pname, ti, isLocal, sm);
                        }
                    }
                }
            }

            RegisterDefParams(flatMembers, scope, inst, sm, instName, defName, isTop);

            // Seed class identities before resolving aliases and data declarations.
            // Bind class bodies once the module's storage identities exist.
            var scopedClasses=DeclareScopedClasses(flatMembers,scope,inst,sm);
            bool OutsideBody(FunctionDeclarationSyntax fd) =>
                fd.Prototype.Name is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon } path &&
                ExternalOwner(path.Left) is { } owner && scopedClasses.ContainsKey(owner);
            foreach (var method in flatMembers.OfType<FunctionDeclarationSyntax>())
                if (OutsideBody(method) && method.Prototype.Name is ScopedNameSyntax methodPath)
                    RegisterExternal(scope.HierPath + "::", methodPath, method, sm);
            // A variable below can specialize one of these classes. Its methods wait until
            // the classes it derives from have their members.
            bool holdsBodies = unitBound && scopedClasses.Count != 0;
            if (holdsBodies) unitBound = false;
            bool hasTaskFuncs = false;
            var moduleFuncDecls = new List<FunctionDeclarationSyntax>();
            var moduleDpiExports = new List<DPIExportSyntax>();
            foreach (var m in flatMembers)
            {
                if (m is DPIImportSyntax dpiImp)
                {
                    ElaborateDpiImport(dpiImp, scope, inst, hierPath + ".", sm, deferSignature: true);
                    hasTaskFuncs = true;
                    continue;
                }
                if (m is DPIExportSyntax dpiExp)
                {
                    moduleDpiExports.Add(dpiExp);
                    continue;
                }
                if (m is ExternInterfaceMethodSyntax external)
                {
                    DeclareExternMethod(external.Prototype, !external.ForkJoin.IsEmpty, scope, inst, sm);
                    continue;
                }
                // The body of an interface method is bound once the ports are known.
                if (m is not FunctionDeclarationSyntax fd || IsExportedMethod(fd) || OutsideBody(fd)) continue;
                string fname = ExtractNameText(fd.Prototype.Name);
                bool isTask = fd.Kind == SyntaxKind.TaskDeclaration;
                var tf = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
                tf.Parent = inst;
                SetLoc(tf, fd, sm);
                tf.SetString("VpiName", fname);
                tf.SetString("VpiFullName", hierPath + "." + fname);
                inst.AddListRef("Task_funcs", tf);
                scope.Functions[fname] = tf;
                moduleFuncDecls.Add(fd);
                pendingFuncSigs[tf] = (fd, scope, sm);
                hasTaskFuncs = true;
            }
            foreach (var dpiExp in moduleDpiExports)
                ApplyDpiExport(dpiExp, scope, sm);
            var portMap = new Dictionary<string, UhdmNode>(StringComparer.Ordinal);
            var modLogicalPorts = new List<LogicalPort>();
            var nonAnsiPortNames = new List<string>();
            var nonAnsiPortSet = new HashSet<string>(StringComparer.Ordinal);
            long nonAnsiIfacePortIdx = 0;
            var untypedAnsiPorts = new HashSet<string>(StringComparer.Ordinal);
            if (mod.Header.Ports is AnsiPortListSyntax apl)
            {
                long curDir = UhdmVpi.VpiInput;
                bool curIsNet = false;
                int curNetType = UhdmVpi.VpiWire;
                var curTi = TypeInfo.Default;
                bool seenHeaderTypeOrDir = false;
                long portIdx = 0;
                (string Name,string? View)? currentInterface=null;
                foreach (var pm in apl.Ports.Nodes)
                {
                    {
                        bool pTracingOff = scope.TracingOff;
                        ScanTracingPragmas(pm, ref pTracingOff);
                        scope.TracingOff = pTracingOff;
                    }
                    if (pm is not ImplicitAnsiPortSyntax iap) { currentInterface=null; continue; }
                    currentInterface=InterfaceHeader(iap,currentInterface);
                    if (currentInterface is { } header)
                    {
                        seenHeaderTypeOrDir = true;
                        var (ifaceName,modportName)=header;
                        string ipname = iap.Declarator.Name.ValueText;
                        if (ifaceName=="interface")
                        {
                            if (genericBindings==null || !genericBindings.TryGetValue(ipname,out var bound) ||
                                !interfaces.TryGetValue(bound.Type,out var actual) ||
                                modportName!=null && !InterfaceHasModport(actual,modportName))
                            {
                                AddError($"VFE_GENERIC_INTERFACE {inst.File}:{inst.LineNo} unresolved actual or modport for {ipname}");
                                continue;
                            }
                            ifaceName=bound.Type;

                        }
                        if (interfaces.TryGetValue(ifaceName, out var ifaceDef))
                        {
                            if (genericBindings?.TryGetValue(ipname,out var methods)==true)
                                scope.IfaceBindings[ipname]=methods.Restrict(ifaceDef,modportName);
                            Dictionary<string, (long Val, ConstBits? Bits)>? pov = null;
                            ifaceParamOverrides?.TryGetValue(ipname, out pov);
                            var info = ElaborateInterfaceAnsiPort(ifaceName, ifaceDef, modportName, ipname,
                                iap.Declarator.Dimensions, iap, scope, inst, ref portIdx, sm, pov);
                            if (!ifacePorts.TryGetValue(inst, out var ifMap))
                                ifacePorts[inst] = ifMap = new Dictionary<string, IfacePortInfo>(StringComparer.Ordinal);
                            ifMap[ipname] = info;
                            modLogicalPorts.Add(new LogicalPort(null, ipname));
                            continue;
                        }
                    }
                    DataTypeSyntax? dt = null;
                    bool isUntypedBarePort = false;
                    if (iap.Header is VariablePortHeaderSyntax vph)
                    {
                        bool isEmptyImplicit = vph.DataType is ImplicitTypeSyntax imp
                            && imp.Signing.IsEmpty && imp.Dimensions.Count == 0;
                        if (!(vph.Direction.IsEmpty && vph.VarKeyword.IsEmpty && isEmptyImplicit))
                        {
                            seenHeaderTypeOrDir = true;
                            if (!vph.Direction.IsEmpty) curDir = TokenToVpiDir(vph.Direction.Kind);
                            curIsNet = false;
                            curNetType = UhdmVpi.VpiWire;
                            dt = vph.DataType;
                        }
                        else if (!seenHeaderTypeOrDir)
                        {
                            isUntypedBarePort = true;
                        }
                    }
                    else if (iap.Header is NetPortHeaderSyntax nph)
                    {
                        seenHeaderTypeOrDir = true;
                        if (!nph.Direction.IsEmpty) curDir = TokenToVpiDir(nph.Direction.Kind);
                        curIsNet = true;
                        curNetType = NetTypeFromToken(nph.NetType.Kind);
                        dt = nph.DataType;
                    }
                    if (dt is not null) curTi = ResolveDataType(dt, scope, inst, sm);
                    string pname = iap.Declarator.Name.ValueText;
                    if (isUntypedBarePort) untypedAnsiPorts.Add(pname);
                    var sig = EmitSignalDecl(scope, inst, pname, curTi, curIsNet, iap.Declarator, isPort: true, sm, netType: curNetType);
                    AttachAttributes(sig, iap.Attributes, scope, sm);
                    var port = CreatePort(inst, pname, curDir, sig, curTi, portIdx++, iap, sm);
                    AttachAttributes(port, iap.Attributes, scope, sm);
                    if (iap.Declarator.Initializer?.Expr is { } defExpr)
                    {
                        if (curDir == UhdmVpi.VpiInput)
                            portDefaults[port] = (defExpr, sm);
                        else if (curDir == UhdmVpi.VpiOutput && !curIsNet)
                        {
                            if (RecordInitialValue(curTi, iap.Declarator, scope, sig, sm) is { } initVal)
                                sig.SetRef("Expr", initVal);
                            else
                                sig.SetRef("Expr", LowerExpr(defExpr, scope, sig, sm));
                        }
                        else if (curDir == UhdmVpi.VpiOutput && curIsNet)
                        {
                            pendingNetInits.Add(new PendingNetInit(inst, sig, pname, defExpr, sm));
                        }
                    }
                    portMap[pname] = port;
                    modLogicalPorts.Add(new LogicalPort(port, null));
                }
                if (modLogicalPorts.Count > 0)
                    logicalPorts[inst] = modLogicalPorts;
            }
            else if (mod.Header.Ports is NonAnsiPortListSyntax napl)
            {
                foreach (var np in napl.Ports.Nodes)
                {
                    string pname = np switch
                    {
                        ImplicitNonAnsiPortSyntax { Expr: PortReferenceSyntax pr } => pr.Name.ValueText,
                        ExplicitNonAnsiPortSyntax enap => enap.Name.ValueText,
                        _ => string.Empty,
                    };
                    if (pname.Length == 0) continue;
                    nonAnsiPortNames.Add(pname);
                    nonAnsiPortSet.Add(pname);
                    var port = db.Create(UhdmObjectType.Port);
                    port.Parent = inst;
                    SetLoc(port, np, sm);
                    port.SetString("VpiName", pname);
                    portMap[pname] = port;
                }
            }

            var nonAnsiIfacePorts = new HashSet<string>(StringComparer.Ordinal);
            var pendingBodyParams = new HashSet<string>(StringComparer.Ordinal);
            var bodyParamOverridePos = new Dictionary<SyntaxNode, int>(ReferenceEqualityComparer.Instance);
            {
                int scanPos = paramPos;
                foreach (var fm in flatMembers)
                {
                    if (fm is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax spd })
                    {
                        bool isLoc = spd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        foreach (var d in spd.Declarators.Nodes)
                        {
                            string nm = d.Name.ValueText;
                            if (!scope.Decls.ContainsKey(nm) && !scope.Params.ContainsKey(nm) &&
                                !scope.WideParams.ContainsKey(nm) && !scope.RealParams.ContainsKey(nm) &&
                                !scope.StringParams.ContainsKey(nm) && !scope.Typedefs.ContainsKey(nm))
                                pendingBodyParams.Add(nm);
                            if (!isLoc) bodyParamOverridePos[d] = scanPos++;
                        }
                    }
                    else if (fm is ParameterDeclarationStatementSyntax { Parameter: TypeParameterDeclarationSyntax stpd })
                    {
                        bool isLoc = stpd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        foreach (var d in stpd.Declarators.Nodes)
                        {
                            string nm = d.Name.ValueText;
                            if (!scope.Typedefs.ContainsKey(nm))
                                pendingBodyParams.Add(nm);
                            if (!isLoc) bodyParamOverridePos[d] = scanPos++;
                        }
                    }
                }
            }
            var deferredBodyParams = new List<(ParameterDeclarationSyntax? Pd, DeclaratorSyntax? ValDecl, TypeParameterDeclarationSyntax? Tpd, TypeAssignmentSyntax? TypeDecl, int CurPos)>();

            static bool HasPendingParamRef(SyntaxNode? node, HashSet<string> pending)
            {
                if (node is null || pending.Count == 0) return false;
                string src = node.ToSourceString();
                bool afterDotOrScope = false;
                for (int i = 0; i < src.Length; )
                {
                    char c = src[i];
                    if (char.IsWhiteSpace(c)) { i++; continue; }
                    if (c == '/' && i + 1 < src.Length && src[i + 1] == '/')
                    {
                        while (i < src.Length && src[i] != '\n') i++;
                        continue;
                    }
                    if (c == '/' && i + 1 < src.Length && src[i + 1] == '*')
                    {
                        i += 2;
                        while (i + 1 < src.Length && !(src[i] == '*' && src[i + 1] == '/')) i++;
                        i = Math.Min(i + 2, src.Length);
                        continue;
                    }
                    if (c == '"')
                    {
                        i++;
                        while (i < src.Length && src[i] != '"')
                        {
                            if (src[i] == '\\' && i + 1 < src.Length) i += 2;
                            else i++;
                        }
                        if (i < src.Length) i++;
                        afterDotOrScope = false;
                        continue;
                    }
                    if (c == '.') { afterDotOrScope = true; i++; continue; }
                    if (c == ':' && i + 1 < src.Length && src[i + 1] == ':') { afterDotOrScope = true; i += 2; continue; }
                    if (c == '\'' && i + 1 < src.Length)
                    {
                        i += 2;
                        while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] == '_' || src[i] == '?')) i++;
                        afterDotOrScope = false;
                        continue;
                    }
                    if (char.IsLetter(c) || c == '_' || c == '$')
                    {
                        int s = i;
                        i++;
                        while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] == '_' || src[i] == '$')) i++;
                        string id = src.Substring(s, i - s);
                        int j = i;
                        while (j < src.Length && char.IsWhiteSpace(src[j])) j++;
                        bool isCall = j < src.Length && src[j] == '(';
                        if (!afterDotOrScope && !isCall && id[0] != '$' && pending.Contains(id))
                            return true;
                        afterDotOrScope = false;
                        continue;
                    }
                    afterDotOrScope = false;
                    i++;
                }
                return false;
            }

            void ElaborateBodyValueParam(ParameterDeclarationSyntax pd, DeclaratorSyntax decl, int curPos)
            {
                pd = WithBasicType(pd, scope);
                bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                var explicitTypeInfo = ResolveExplicitParamType(pd.Type, scope);
                (uint? Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
                string pname = decl.Name.ValueText;
                if (isLocal && decl.Initializer?.Expr is MemberAccessExpressionSyntax field)
                    RequireInterface(field,flatMembers,scope,inst,sm,depth);
                // A width demand can precede the behavior pass,
                // just like an explicit interface typedef import.
                if (isLocal && decl.Initializer?.Expr is InvocationExpressionSyntax
                    {Left:SystemNameSyntax query,Arguments.Parameters.Count:1} request &&
                    query.SystemIdentifier.ValueText=="$bits" &&
                    request.Arguments.Parameters.FirstNode is OrderedArgumentSyntax arg &&
                    UnwrapPropExpr(arg.Expr) is { } operand)
                    RequireInterface(operand,flatMembers,scope,inst,sm,depth);
                if (explicitTypeInfo is { PackedDims.Length: >= 1 } eti2)
                    scope.ParamPackedDims[pname] = eti2.PackedDims;
                if (StoreConstant(pd.Type, decl, isLocal ? null : actuals?.Find(pname, curPos), callerScope, scope, inst, sm)) return;
                if (BindTextArray(pd,decl,isLocal ? null : actuals?.Find(pname,curPos),callerScope,scope,sm)) return;

                bool isRealType = pd.Type.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType;
                if (!isLocal)
                {
                    if (BindArrayActual(pd,decl,actuals,curPos,callerScope,scope,inst,pd.Type,sm)) return;
                    if (namedStrOverrides is not null && namedStrOverrides.TryGetValue(pname, out var sov)) { BindTextParameter(scope,inst,pd.Type,decl,sov,isLocal,true,sm,explicitWs); return; }
                    if (orderedStrOverrides is not null && curPos < orderedStrOverrides.Count && orderedStrOverrides[curPos] is string osov) { BindTextParameter(scope,inst,pd.Type,decl,osov,isLocal,true,sm,explicitWs); return; }
                    if (namedRealOverrides is not null && namedRealOverrides.TryGetValue(pname, out double rov))
                    {
                        if (isRealType || (pd.Type is ImplicitTypeSyntax && explicitWs is null))
                            EmitRealParameter(scope, inst, pd.Type, decl, pname, rov, isLocal, true, sm);
                        else
                        {
                            long riv = (long)Math.Round(rov, MidpointRounding.AwayFromZero);
                            ConstBits? cbOpt = explicitWs is (uint ewR, bool esR) ? ConstBits.FromI64(riv, ewR, esR)
                                : explicitWs is (null, bool esR2) ? ConstBits.FromI64(riv, 32, esR2) : null;
                            EmitParameter(scope, inst, pd.Type, decl, pname, riv, isLocal, true, sm, cbOpt);
                        }
                        return;
                    }
                    if (orderedRealOverrides is not null && curPos < orderedRealOverrides.Count && orderedRealOverrides[curPos] is double orov)
                    {
                        if (isRealType || (pd.Type is ImplicitTypeSyntax && explicitWs is null))
                            EmitRealParameter(scope, inst, pd.Type, decl, pname, orov, isLocal, true, sm);
                        else
                        {
                            long riv = (long)Math.Round(orov, MidpointRounding.AwayFromZero);
                            ConstBits? cbOpt = explicitWs is (uint ewR, bool esR) ? ConstBits.FromI64(riv, ewR, esR)
                                : explicitWs is (null, bool esR2) ? ConstBits.FromI64(riv, 32, esR2) : null;
                            EmitParameter(scope, inst, pd.Type, decl, pname, riv, isLocal, true, sm, cbOpt);
                        }
                        return;
                    }
                    if (namedBitsOverrides is not null && namedBitsOverrides.TryGetValue(pname, out var bov))
                    {
                        if (isRealType) { EmitRealParameter(scope, inst, pd.Type, decl, pname, (double)bov.ToI64(), isLocal, true, sm); return; }
                        if (!isLocal && OverridesWithUnknown(bov, explicitWs, actuals, pname, curPos, callerScope) &&
                            BindParameterActual(actuals?.Find(pname, curPos), callerScope, scope, inst, pd.Type, explicitTypeInfo, decl, sm)) return;
                        var cb = CoerceOverride(bov, explicitWs, actuals, pname, curPos, callerScope);
                        EmitParameter(scope, inst, pd.Type, decl, pname, cb.ToI64(), isLocal, true, sm, cb);
                        return;
                    }
                    if (orderedBitsOverrides is not null && curPos < orderedBitsOverrides.Count && orderedBitsOverrides[curPos] is ConstBits obov)
                    {
                        if (isRealType) { EmitRealParameter(scope, inst, pd.Type, decl, pname, (double)obov.ToI64(), isLocal, true, sm); return; }
                        if (!isLocal && OverridesWithUnknown(obov, explicitWs, actuals, pname, curPos, callerScope) &&
                            BindParameterActual(actuals?.Find(pname, curPos), callerScope, scope, inst, pd.Type, explicitTypeInfo, decl, sm)) return;
                        var cb = CoerceOverride(obov, explicitWs, actuals, pname, curPos, callerScope);
                        EmitParameter(scope, inst, pd.Type, decl, pname, cb.ToI64(), isLocal, true, sm, cb);
                        return;
                    }
                    if (namedOverrides.TryGetValue(pname, out long ov))
                    {
                        if (isRealType) { EmitRealParameter(scope, inst, pd.Type, decl, pname, (double)ov, isLocal, true, sm); return; }
                        ConstBits? cbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(ov, ew, es)
                            : explicitWs is (null, bool es2n) ? ConstBits.FromI64(ov, 32, es2n) : null;
                        EmitParameter(scope, inst, pd.Type, decl, pname, ov, isLocal, true, sm, cbOpt);
                        return;
                    }
                    if (curPos < orderedOverrides.Count && orderedOverrides[curPos] is long ov2)
                    {
                        if (isRealType) { EmitRealParameter(scope, inst, pd.Type, decl, pname, (double)ov2, isLocal, true, sm); return; }
                        ConstBits? cbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(ov2, ew, es)
                            : explicitWs is (null, bool es2n) ? ConstBits.FromI64(ov2, 32, es2n) : null;
                        EmitParameter(scope, inst, pd.Type, decl, pname, ov2, isLocal, true, sm, cbOpt);
                        return;
                    }
                }
                if (!isLocal && BindParameterActual(actuals?.Find(pname, curPos), callerScope, scope, inst, pd.Type, explicitTypeInfo, decl, sm)) return;
                if (EvalConstArrayParam(pd, decl, scope,sm) is { } carr)
                {
                    scope.ConstArrays[pname] = carr;
                    carr.Declared = (pd.Type, decl, scope, inst, sm);
                    return;
                }
                if (TryEvalConstFormatParam(pd.Type, decl, scope) is string fmtVal)
                {
                    scope.FormatParams[pname] = fmtVal;
                    if (!HasPackedParamValue(decl, pd.Type, scope)) return;
                }
                if (pd.Type.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType)
                {
                    double rval = RealParameterValue(decl, pname, scope, sm);
                    EmitRealParameter(scope, inst, pd.Type, decl, pname, rval, isLocal, false, sm);
                    return;
                }
                if (decl.Initializer?.Expr is { } ie)
                {
                    if (IsUnboundedExpr(ie, scope))
                    {
                        scope.UnboundedParams.Add(pname);
                        ConstBits? cbOpt = explicitWs is (uint ewU, bool esU) ? ConstBits.FromI64(0, ewU, esU)
                            : explicitWs is (null, bool esU2) ? ConstBits.FromI64(0, 32, esU2) : null;
                        EmitParameter(scope, inst, pd.Type, decl, pname, 0, isLocal, false, sm, cbOpt);
                        return;
                    }
                    if (EvalParamText(ie, scope, inst, sm) is string sv) { BindTextParameter(scope,inst,pd.Type,decl,sv,isLocal,false,sm,explicitWs); return; }
                    if (IsStringCall(ie,scope))
                    {
                        var location=decl.Name.Location;
                        AddError($"VFE_CONST_STRING {sm.GetFileName(location)}:{sm.GetLineNumber(location)} cannot evaluate string initializer for {pname}");
                        return;
                    }
                    if (pd.Type is ImplicitTypeSyntax && explicitWs is null && EvalConstReal(ie, scope) is double irv)
                    {
                        EmitRealParameter(scope, inst, pd.Type, decl, pname, irv, isLocal, false, sm);
                        return;
                    }
                    if (explicitWs is not null && EvalConstReal(ie, scope) is double irvInt && double.IsFinite(irvInt))
                    {
                        long riv = (long)Math.Round(irvInt, MidpointRounding.AwayFromZero);
                        var cb = CoerceParamBits(ie, ConstBits.FromI64(riv, 64, true), explicitWs);
                        EmitParameter(scope, inst, pd.Type, decl, pname, cb.ToI64(), isLocal, false, sm, cb);
                        return;
                    }
                    if (EvalConstStructParam(pd.Type, ie, scope) is { } stVal)
                    {
                        EmitParameter(scope, inst, pd.Type, decl, pname, stVal.Full.ToI64(), isLocal, false, sm, stVal.Full);
                        foreach (var (fname, fb) in stVal.Fields)
                        {
                            string fk = $"{pname}.{fname}";
                            scope.Params[fk] = fb.ToI64();
                            scope.WideParams[fk] = fb;
                        }
                        return;
                    }
                    if (UnassignedFunctionResult(ie, scope, inst, explicitWs, sm) is { } unassigned)
                    {
                        EmitParameter(scope, inst, pd.Type, decl, pname, 0, isLocal, false, sm, null, unassigned);
                        return;
                    }
                    // Class-qualified actuals need the caller's source
                    // manager only during parameter evaluation.
                    ConstBits? evaluated;
                    scope.ParameterSource=sm;
                    try { evaluated=EvalParamBits(ie, scope, explicitTypeInfo, pd.Type); }
                    finally { scope.ParameterSource=null; }
                    if (evaluated is ConstBits bv)
                    {
                        var cb = CoerceParamBits(ie, bv, explicitWs);
                        EmitParameter(scope, inst, pd.Type, decl, pname, cb.ToI64(), isLocal, false, sm, cb);
                        return;
                    }
                }
                long? fallback = decl.Initializer?.Expr is { } ie2 ? EvalParamNumber(ie2, scope, explicitTypeInfo, pd.Type) : null;
                if (fallback is null && decl.Initializer?.Expr is { } ie4 &&
                    TryLowerFourStateParamConst(ie4, scope, inst, explicitWs, sm, pd.Type, explicitTypeInfo) is { } raw4)
                {
                    EmitParameter(scope, inst, pd.Type, decl, pname, 0, isLocal, false, sm, null, raw4);
                    return;
                }
                // A failed constant loop is not a successful zero-valued call.
                if (fallback==null && decl.Initializer?.Expr is InvocationExpressionSyntax {Left:IdentifierNameSyntax call} &&
                    scope.LookupFuncDecl(call.Identifier.ValueText) is { } fn &&
                    fn.Items.Items.Any(item=>item is ForeachLoopStatementSyntax))
                {
                    AddError($"VFE_CONST_FOREACH {inst.File}:{sm.GetLineNumber(decl.Name.Location)} cannot evaluate {call.Identifier.ValueText} for {pname}");
                    return;
                }
                if (fallback is null && decl.Initializer?.Expr is not null) ReportUnresolvedParameter(decl, pname, sm);
                long val=fallback ?? 0;
                ConstBits? fbOpt = explicitWs is (uint ew2, bool es2) ? ConstBits.FromI64(val, ew2, es2)
                    : explicitWs is (null, bool es2b) ? ConstBits.FromI64(val, 32, es2b) : null;
                EmitParameter(scope, inst, pd.Type, decl, pname, val, isLocal, false, sm, fbOpt);
            }

            void ElaborateBodyTypeParam(TypeParameterDeclarationSyntax tpd, TypeAssignmentSyntax decl, int curPos)
            {
                bool isLocal = tpd.Keyword.Kind == TokenKind.LocalParamKeyword;
                string pname = decl.Name.ValueText;
                var ti = TypeInfo.Default;
                bool overridden = false;
                if (!isLocal)
                {
                    if (namedTypeOverrides is not null && namedTypeOverrides.TryGetValue(pname, out var ov)) { ti = ov; overridden = true; }
                    else if (orderedTypeOverrides is not null && curPos < orderedTypeOverrides.Count && orderedTypeOverrides[curPos] is TypeInfo ovi) { ti = ovi; overridden = true; }
                }
                if (!overridden && decl.Assignment?.Type is { } dt)
                {
                    if (dt is NamedTypeSyntax { Name: ScopedNameSyntax { Separator.Kind: TokenKind.Dot } path })
                        RequireInterface(path,flatMembers,scope,inst,sm,depth);
                    ti = ResolveDataType(dt, scope, inst, sm);
                }
                EmitTypeParameter(scope, inst, decl, pname, ti, isLocal, sm);
            }

            void DrainDeferredBodyParams(bool forceRemaining)
            {
                bool progressed = true;
                while (progressed && deferredBodyParams.Count > 0)
                {
                    progressed = false;
                    for (int di = 0; di < deferredBodyParams.Count; )
                    {
                        var entry = deferredBodyParams[di];
                        string pname = entry.ValDecl?.Name.ValueText ?? entry.TypeDecl!.Name.ValueText;
                        bool blocked = entry.Pd is { } pd2 && entry.ValDecl is { } vd2
                            ? (HasPendingParamRef(pd2.Type, pendingBodyParams) || HasPendingParamRef(vd2.Initializer?.Expr, pendingBodyParams))
                            : HasPendingParamRef(entry.TypeDecl?.Assignment?.Type, pendingBodyParams);
                        if (blocked) { di++; continue; }
                        deferredBodyParams.RemoveAt(di);
                        if (entry.Pd is { } readyPd && entry.ValDecl is { } readyVd) ElaborateBodyValueParam(readyPd, readyVd, entry.CurPos);
                        else if (entry.Tpd is { } readyTpd && entry.TypeDecl is { } readyTd) ElaborateBodyTypeParam(readyTpd, readyTd, entry.CurPos);
                        pendingBodyParams.Remove(pname);
                        progressed = true;
                    }
                }
                if (forceRemaining && deferredBodyParams.Count > 0)
                {
                    var rem = deferredBodyParams.ToArray();
                    deferredBodyParams.Clear();
                    foreach (var entry in rem)
                    {
                        string pname = entry.ValDecl?.Name.ValueText ?? entry.TypeDecl!.Name.ValueText;
                        pendingBodyParams.Remove(pname);
                        if (entry.Pd is { } remPd && entry.ValDecl is { } remVd) ElaborateBodyValueParam(remPd, remVd, entry.CurPos);
                        else if (entry.Tpd is { } remTpd && entry.TypeDecl is { } remTd) ElaborateBodyTypeParam(remTpd, remTd, entry.CurPos);
                    }
                }
            }

            foreach (var m in flatMembers)
            {
                {
                    bool mTracingOff = scope.TracingOff;
                    ScanTracingPragmas(m, ref mTracingOff);
                    scope.TracingOff = mTracingOff;
                }
                if (deferredBodyParams.Count > 0 &&
                    m is not (ParameterDeclarationStatementSyntax or TypedefDeclarationSyntax or FunctionDeclarationSyntax
                        or PackageImportDeclarationSyntax or LetDeclarationSyntax or ForwardTypedefDeclarationSyntax))
                {
                    DrainDeferredBodyParams(forceRemaining: true);
                }
                switch (m)
                {
                    // Bind typedefs alongside values. Earlier ports, storage and
                    // parameters supply their dimensions and enum constants.
                    case TypedefDeclarationSyntax td:
                    {
                        string tname = td.Name.ValueText;
                        var path=(td.Type as NamedTypeSyntax)?.Name as ScopedNameSyntax;
                        bool imported=path?.Separator.Kind==TokenKind.Dot;
                        if (imported) RequireInterface(path!,flatMembers,scope,inst,sm,depth);
                        var ti = ResolveAlias(td, scope, inst, sm);
                        // An imported alias must not rename a shared type owned
                        // by another instance or change any sibling bindings.
                        if (!imported && ti.Typespec is not null && ti.VarKind!=UhdmObjectType.ClassVar)
                        {
                            ti.Typespec.SetString("VpiName", tname);
                            inst.AddListRef("Typespecs", ti.Typespec);
                        }
                        scope.Typedefs[tname] = ti;
                        break;
                    }
                    case ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd }:
                    {
                        bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            int curPos = !isLocal && bodyParamOverridePos.TryGetValue(decl, out int op) ? op : paramPos;
                            if (!isLocal) paramPos++;
                            bool hasOverride = !isLocal && (
                                (namedStrOverrides is not null && namedStrOverrides.ContainsKey(pname)) ||
                                (orderedStrOverrides is not null && curPos < orderedStrOverrides.Count) ||
                                (namedBitsOverrides is not null && namedBitsOverrides.ContainsKey(pname)) ||
                                (orderedBitsOverrides is not null && curPos < orderedBitsOverrides.Count) ||
                                namedOverrides.ContainsKey(pname) ||
                                curPos < orderedOverrides.Count);
                            pendingBodyParams.Remove(pname);
                            if (!hasOverride && (HasPendingParamRef(pd.Type, pendingBodyParams) || HasPendingParamRef(decl.Initializer?.Expr, pendingBodyParams)))
                            {
                                pendingBodyParams.Add(pname);
                                deferredBodyParams.Add((pd, decl, null, null, curPos));
                                continue;
                            }
                            ElaborateBodyValueParam(pd, decl, curPos);
                            DrainDeferredBodyParams(forceRemaining: false);
                        }
                        break;
                    }
                    case ParameterDeclarationStatementSyntax { Parameter: TypeParameterDeclarationSyntax tpd }:
                    {
                        bool isLocal = tpd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        foreach (var decl in tpd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            int curPos = !isLocal && bodyParamOverridePos.TryGetValue(decl, out int op) ? op : paramPos;
                            if (!isLocal) paramPos++;
                            bool hasOverride = !isLocal && (
                                (namedTypeOverrides is not null && namedTypeOverrides.ContainsKey(pname)) ||
                                (orderedTypeOverrides is not null && curPos < orderedTypeOverrides.Count));
                            pendingBodyParams.Remove(pname);
                            if (!hasOverride && HasPendingParamRef(decl.Assignment?.Type, pendingBodyParams))
                            {
                                pendingBodyParams.Add(pname);
                                deferredBodyParams.Add((null, null, tpd, decl, curPos));
                                continue;
                            }
                            ElaborateBodyTypeParam(tpd, decl, curPos);
                            DrainDeferredBodyParams(forceRemaining: false);
                        }
                        break;
                    }
                    case PortDeclarationSyntax pd:
                    {
                        if (pd.Header is InterfacePortHeaderSyntax iph)
                        {
                            string ifaceName = iph.NameOrKeyword.ValueText;
                            string? modportName = iph.Modport?.Member.ValueText;
                            if (interfaces.TryGetValue(ifaceName, out var ifaceDef))
                            {
                                foreach (var decl in pd.Declarators.Nodes)
                                {
                                    string pname = decl.Name.ValueText;
                                    Dictionary<string, (long Val, ConstBits? Bits)>? pov = null;
                                    ifaceParamOverrides?.TryGetValue(pname, out pov);
                                    if (genericBindings?.TryGetValue(pname,out var methods)==true)
                                        scope.IfaceBindings[pname]=methods.Restrict(ifaceDef,modportName);
                                    var info = ElaborateInterfaceAnsiPort(ifaceName, ifaceDef, modportName, pname,
                                        decl.Dimensions, pd, scope, inst, ref nonAnsiIfacePortIdx, sm, pov);
                                    if (!ifacePorts.TryGetValue(inst, out var ifMap))
                                        ifacePorts[inst] = ifMap = new Dictionary<string, IfacePortInfo>(StringComparer.Ordinal);
                                    ifMap[pname] = info;
                                    nonAnsiIfacePorts.Add(pname);
                                }
                                break;
                            }
                        }
                        long dir = UhdmVpi.VpiInput;
                        bool isNet = true;
                        int portNetType = UhdmVpi.VpiWire;
                        DataTypeSyntax? dt = null;
                        if (pd.Header is VariablePortHeaderSyntax vph)
                        {
                            dir = TokenToVpiDir(vph.Direction.Kind);
                            isNet = vph.VarKeyword.IsEmpty && vph.DataType is ImplicitTypeSyntax;
                            dt = vph.DataType;
                        }
                        else if (pd.Header is NetPortHeaderSyntax nph)
                        {
                            dir = TokenToVpiDir(nph.Direction.Kind);
                            isNet = true;
                            portNetType = NetTypeFromToken(nph.NetType.Kind);
                            dt = nph.DataType;
                        }
                        bool implicitPortType = dt is null ||
                            (dt is ImplicitTypeSyntax impP && impP.Dimensions.Items.Length == 0 && impP.Signing.IsEmpty);
                        var ti = ResolveDataType(dt, scope, inst, sm);
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            // Non-ANSI port direction after an explicit type declaration (e.g. `int i; output i;`).
                            if (implicitPortType && !untypedAnsiPorts.Contains(pname) &&
                                scope.Decls.TryGetValue(pname, out var preSig) &&
                                scope.DeclTypes.TryGetValue(pname, out var preTi) &&
                                preSig.ObjectType != UhdmObjectType.Parameter)
                            {
                                AttachAttributes(preSig, pd.Attributes, scope, sm);
                                if (portMap.TryGetValue(pname, out var prePort))
                                {
                                    prePort.SetInt("VpiDirection", dir);
                                    prePort.SetInt("VpiSize", preTi.Width);
                                    if (preTi.Typespec is not null)
                                        prePort.SetRef("Typespec", WrapRefTypespec(preTi.Typespec, prePort));
                                    prePort.SetRef("Low_conn", MakeRefObj(pname, preSig, prePort));
                                    AttachAttributes(prePort, pd.Attributes, scope, sm);
                                }
                                continue;
                            }
                            IReadOnlyList<UhdmNode>? oldAttrs = null;
                            if (untypedAnsiPorts.Remove(pname) && scope.Decls.TryGetValue(pname, out var oldSig))
                            {
                                oldAttrs = oldSig.GetFieldList("Attributes");
                                inst.RemoveListRef("Variables", oldSig);
                                inst.RemoveListRef("Nets", oldSig);
                                inst.RemoveListRef("Array_vars", oldSig);
                            }
                            var sig = EmitSignalDecl(scope, inst, pname, ti, isNet, decl, isPort: true, sm, netType: portNetType);
                            if (dir == UhdmVpi.VpiOutput && !isNet && decl.Initializer?.Expr is { } outInit)
                            {
                                if (RecordInitialValue(ti, decl, scope, sig, sm) is { } initVal)
                                    sig.SetRef("Expr", initVal);
                                else
                                    sig.SetRef("Expr", LowerExpr(outInit, scope, sig, sm));
                            }
                            else if (dir == UhdmVpi.VpiOutput && isNet && decl.Initializer?.Expr is { } outNetInit)
                            {
                                var ca = db.Create(UhdmObjectType.ContAssign);
                                ca.Parent = inst;
                                SetLoc(ca, decl, sm);
                                ca.SetRef("Lhs", MakeRefObj(pname, sig, ca));
                                ca.SetRef("Rhs", LowerExpr(outNetInit, scope, ca, sm));
                                inst.AddListRef("Cont_assigns", ca);
                            }
                            if (oldAttrs is { Count: > 0 })
                                foreach (var oa in oldAttrs)
                                {
                                    oa.Parent = sig;
                                    sig.AddListRef("Attributes", oa);
                                }
                            AttachAttributes(sig, pd.Attributes, scope, sm);
                            if (portMap.TryGetValue(pname, out var port))
                            {
                                port.SetInt("VpiDirection", dir);
                                port.SetInt("VpiSize", ti.Width);
                                if (ti.Typespec is not null)
                                    port.SetRef("Typespec", WrapRefTypespec(ti.Typespec, port));
                                port.SetRef("Low_conn", MakeRefObj(pname, sig, port));
                                AttachAttributes(port, pd.Attributes, scope, sm);
                            }
                        }
                        break;
                    }
                    case NetDeclarationSyntax nd:
                    {
                        var ti = ResolveDataType(nd.Type, scope, inst, sm);
                        int netType = NetTypeFromToken(nd.NetType.Kind);
                        foreach (var decl in nd.Declarators.Nodes)
                        {
                            string name = decl.Name.ValueText;
                            if (nonAnsiPortSet.Contains(name) && portMap.TryGetValue(name, out var existingPort) &&
                                scope.Decls.TryGetValue(name, out var prevSig) && prevSig.ObjectType == UhdmObjectType.LogicNet)
                            {
                                var oldAttrs = prevSig.GetFieldList("Attributes");
                                inst.RemoveListRef("Nets", prevSig);
                                inst.RemoveListRef("Variables", prevSig);
                                inst.RemoveListRef("Array_vars", prevSig);
                                var netPort = EmitSignalDecl(scope, inst, name, ti, isNet: true, decl, isPort: true, sm, netType: netType);
                                foreach (var oa in oldAttrs) { oa.Parent = netPort; netPort.AddListRef("Attributes", oa); }
                                AttachAttributes(netPort, nd.Attributes, scope, sm);
                                existingPort.SetInt("VpiSize", ti.Width);
                                if (ti.Typespec is not null)
                                    existingPort.SetRef("Typespec", WrapRefTypespec(ti.Typespec, existingPort));
                                existingPort.SetRef("Low_conn", MakeRefObj(name, netPort, existingPort));
                                AttachDriverDelay(netPort, nd.Delay, scope, sm, true);
                                AttachDriveStrength(netPort, nd.Strength);
                                if (decl.Initializer?.Expr is { } iePort)
                                    pendingNetInits.Add(new PendingNetInit(inst, netPort, name, iePort, sm));
                                continue;
                            }
                            var net = EmitSignalDecl(scope, inst, name, ti, isNet: true, decl, isPort: false, sm, netType: netType);
                            AttachAttributes(net, nd.Attributes, scope, sm);
                            AttachDriverDelay(net, nd.Delay, scope, sm, true);
                            AttachDriveStrength(net, nd.Strength);
                            if (decl.Initializer?.Expr is { } ie)
                                pendingNetInits.Add(new PendingNetInit(inst, net, name, ie, sm));
                            else if (netType is UhdmVpi.VpiSupply0 or UhdmVpi.VpiSupply1 && decl.Dimensions.Count == 0 && ti.FixedRow == null)
                                EmitSupplyDriver(inst, net, name, ti, nd.NetType.Kind, decl, sm);
                        }
                        break;
                    }
                    case DataDeclarationSyntax dd:
                    {
                        if (nonAnsiPortSet.Count > 0 && ExtractIfaceFromDataType(dd.Type) is { } ifaceName &&
                            interfaces.TryGetValue(ifaceName, out var ifaceDef))
                        {
                            bool anyPort = false;
                            foreach (var decl in dd.Declarators.Nodes)
                                if (nonAnsiPortSet.Contains(decl.Name.ValueText)) { anyPort = true; break; }
                            if (anyPort)
                            {
                                foreach (var decl in dd.Declarators.Nodes)
                                {
                                    string pname = decl.Name.ValueText;
                                    if (!nonAnsiPortSet.Contains(pname)) continue;
                                    Dictionary<string, (long Val, ConstBits? Bits)>? pov = null;
                                    ifaceParamOverrides?.TryGetValue(pname, out pov);
                                    var info = ElaborateInterfaceAnsiPort(ifaceName, ifaceDef, null, pname,
                                        decl.Dimensions, dd, scope, inst, ref nonAnsiIfacePortIdx, sm, pov);
                                    if (!ifacePorts.TryGetValue(inst, out var ifMap))
                                        ifacePorts[inst] = ifMap = new Dictionary<string, IfacePortInfo>(StringComparer.Ordinal);
                                    ifMap[pname] = info;
                                    nonAnsiIfacePorts.Add(pname);
                                }
                                break;
                            }
                        }
                        var ti = ResolveDataType(dd.Type, scope, inst, sm);
                        bool isWrealNet = IsWrealTypeSyntax(dd.Type);
                        foreach (var decl in dd.Declarators.Nodes)
                        {
                            string dname = decl.Name.ValueText;
                            bool wrealContInit = isWrealNet && decl.Dimensions.Count == 0 && decl.Initializer?.Expr is not null;
                            if (nonAnsiPortSet.Contains(dname) && portMap.TryGetValue(dname, out var existingPort) &&
                                scope.Decls.TryGetValue(dname, out var prevSig) && prevSig.ObjectType == UhdmObjectType.LogicNet)
                            {
                                var oldAttrs = prevSig.GetFieldList("Attributes");
                                inst.RemoveListRef("Nets", prevSig);
                                inst.RemoveListRef("Variables", prevSig);
                                inst.RemoveListRef("Array_vars", prevSig);
                                var pv = EmitSignalDecl(scope, inst, dname, ti, isNet: false, decl, isPort: true, sm, skipScalarInit: wrealContInit);
                                foreach (var oa in oldAttrs) { oa.Parent = pv; pv.AddListRef("Attributes", oa); }
                                MarkConstant(pv, dd);
                                AttachAttributes(pv, dd.Attributes, scope, sm);
                                if (wrealContInit)
                                    pendingNetInits.Add(new PendingNetInit(inst, pv, dname, decl.Initializer!.Expr, sm));
                                existingPort.SetInt("VpiSize", ti.Width);
                                if (ti.Typespec is not null)
                                    existingPort.SetRef("Typespec", WrapRefTypespec(ti.Typespec, existingPort));
                                existingPort.SetRef("Low_conn", MakeRefObj(dname, pv, existingPort));
                                continue;
                            }
                            if (ti.Typespec!=null && sparseLayouts.TryGetValue(ti.Typespec,out var sparse) &&
                                decl.Dimensions.Count==1 && UnsignedRowAxis(decl.Dimensions[0]))
                            {
                                if (dd.Modifiers.Tokens.Any() || dd.Attributes.Items.Any() ||
                                    !EmitColumns(sparse,decl,ti,scope,inst,sm))
                                    AddError($"VFE_UNSUPPORTED_RECORD_MAP {inst.File}:{sm.GetLineNumber(decl.Name.Location)} invalid sparse record");
                                continue;
                            }
                            // A dynamic member has independent storage. Flatten
                            // only the member names, never its runtime extent.
                            if (dd.Type is StructUnionTypeSyntax {Kind:SyntaxKind.StructType,Packed.IsEmpty:true} record &&
                                decl.Dimensions.Count==0 &&
                                record.Members.Items.Any(g=>g.Declarators.Nodes.Any(f=>
                                    f.Dimensions.Count==1 && f.Dimensions[0].Specifier is null or QueueDimensionSpecifierSyntax)))
                            {
                                if (dd.Modifiers.Tokens.Any() || dd.Attributes.Items.Any() ||
                                    !EmitColumns(record,decl,ti,scope,inst,sm))
                                    AddError($"VFE_UNSUPPORTED_RECORD {inst.File}:{sm.GetLineNumber(decl.Name.Location)} unsupported module record {decl.Name.ValueText}");
                                continue;
                            }
                            var v = EmitSignalDecl(scope, inst, dname, ti, isNet: false, decl, isPort: false, sm, skipScalarInit: wrealContInit);
                            MarkConstant(v,dd);
                            AttachAttributes(v, dd.Attributes, scope, sm);
                            if (wrealContInit)
                                pendingNetInits.Add(new PendingNetInit(inst, v, dname, decl.Initializer!.Expr, sm));
                        }
                        break;
                    }
                    case ForwardTypedefDeclarationSyntax:
                        break;
                    case FunctionDeclarationSyntax fd:
                        EnsureFunctionSignature(scope.Functions.GetValueOrDefault(ExtractNameText(fd.Prototype.Name)));
                        break;
                    case DPIImportSyntax dpi:
                        EnsureFunctionSignature(scope.Functions.GetValueOrDefault(ExtractNameText(dpi.Method.Name)));
                        break;
                }
            }
            if (deferredBodyParams.Count > 0)
                DrainDeferredBodyParams(forceRemaining: true);

            foreach (var fd in moduleFuncDecls)
                EnsureFunctionSignature(scope.Functions.GetValueOrDefault(ExtractNameText(fd.Prototype.Name)));
            foreach (var dpi in flatMembers.OfType<DPIImportSyntax>())
                EnsureFunctionSignature(scope.Functions.GetValueOrDefault(ExtractNameText(dpi.Method.Name)));

            if (holdsBodies) unitBound = true;
            if (scopedClasses.Count!=0) PopulateClasses(scope,scopedClasses);
            if (nonAnsiPortNames.Count > 0)
            {
                var naLports = new List<LogicalPort>(nonAnsiPortNames.Count);
                long sidx = 0;
                foreach (var pname in nonAnsiPortNames)
                {
                    if (nonAnsiIfacePorts.Contains(pname))
                        naLports.Add(new LogicalPort(null, pname));
                    else if (portMap.TryGetValue(pname, out var port))
                    {
                        port.SetInt("VpiPortIndex", sidx++);
                        inst.AddListRef("Ports", port);
                        naLports.Add(new LogicalPort(port, null));
                    }
                }
                if (naLports.Count > 0) logicalPorts[inst] = naLports;
            }

            if (hasTaskFuncs)
            {
                var attr = db.Create(UhdmObjectType.Attribute);
                attr.Parent = inst;
                attr.SetString("VpiName", "velosim frontend argument slots v4");
                inst.AddListRef("Attributes", attr);
            }

            // A process may select an unpacked declaration inside a later
            // instance. Build instance scopes before lowering those reads
            // and writes. Preserve the source order within both groups.
            var behavior=flatMembers.OrderBy(m=>m is ProceduralBlockSyntax or ContinuousAssignSyntax or NetAliasSyntax).ToArray();
            ElaborateScopeBehavior(behavior, scope, inst, sm, depth);

            var placeAround = behaviorPlace;
            behaviorPlace = new BehaviorPlace(scope, inst, depth);
            for (int i = 0; i < pendingNetInits.Count; i++)
            {
                var pni = pendingNetInits[i];
                if (!ReferenceEquals(pni.ScopeNode, inst)) continue;
                var ca = db.Create(UhdmObjectType.ContAssign);
                ca.Parent = inst;
                ca.SetBool("VpiNetDeclAssign", true);
                CopyDriveStrength(pni.NetNode, ca);
                SetLoc(ca, pni.RhsExpr, pni.Sm);
                ca.SetRef("Lhs", MakeRefObj(pni.Name, pni.NetNode, ca));
                ca.SetRef("Rhs", NetValue(pni.RhsExpr, pni.NetNode, scope, ca, pni.Sm));
                inst.AddListRef("Cont_assigns", ca);
            }
            behaviorPlace = placeAround;
            pendingNetInits.RemoveAll(p => ReferenceEquals(p.ScopeNode, inst));

            foreach (var be in bindEntries)
            {
                string rawDef = defName;
                int atPos = rawDef.IndexOf('@');
                if (atPos >= 0) rawDef = rawDef[(atPos + 1)..];
                string baseDef = rawDef;
                int specPos = baseDef.IndexOf('#');
                if (specPos >= 0) baseDef = baseDef[..specPos];
                if (be.Instance is not null
                    ? (be.TargetModule == defName || be.TargetModule == rawDef || be.TargetModule == baseDef) && BindsInstance(be, hierPath)
                    : be.TargetModule == defName || be.TargetModule == rawDef || be.TargetModule == baseDef ||
                    be.RawTarget == hierPath ||
                    (be.RawTarget.Contains('.') && hierPath.EndsWith("." + be.RawTarget, StringComparison.Ordinal)))
                {
                    be.Used = true;
                    PredeclareImplicitPortNetsHi(be.Instantiation, scope, inst, be.Sm);
                    ElaborateInstantiation(be.Instantiation, scope, inst, be.Sm, depth + 1);
                }
            }
            AttachAttributes(inst, mod.Attributes, scope, sm);

            if (mod.Kind == SyntaxKind.InterfaceDeclaration)
            {
                string specName = FormatIfaceSpecName(defName, def, scope);
                elaboratedIfaceDefs.Add(specName);
                interfaceScopes.TryAdd(specName, scope);
                var iattr = db.Create(UhdmObjectType.Attribute);
                iattr.Parent = inst;
                iattr.SetString("VpiName", "vfe.interface_inst.1");
                iattr.SetString("VpiValue", "1");
                inst.AddListRef("Attributes", iattr);
                if (specName != defName)
                    inst.SetString("VpiDefName", "work@" + specName);
                var iparams = new Dictionary<string, (long Val, ConstBits? Bits)>(StringComparer.Ordinal);
                foreach (var (k, v) in scope.Params)
                {
                    scope.WideParams.TryGetValue(k, out var wb);
                    iparams[k] = (v, scope.WideParams.ContainsKey(k) ? wb : null);
                }
                if (callerScope is not null)
                {
                    callerScope.IfaceInstParams[instName] = iparams;
                    var methods=new Dictionary<string,UhdmNode>(StringComparer.Ordinal);
                    foreach (var routine in inst.GetFieldList("Task_funcs"))
                        if (routine.ObjectType is UhdmObjectType.Task or UhdmObjectType.Function)
                            methods[routine.Name]=routine;
                    foreach (var (name,routine) in scope.ExternMethods ?? []) methods[name]=routine;
                    DeclareModportExports(mod, methods, scope, inst, sm);
                    callerScope.IfaceBindings[instName]=new InterfaceBinding(defName,methods,scope);
                }
                ifaceInstParamsByHier[hierPath] = iparams;
            }
            if (callerScope!=null) callerScope.ChildScopes[instName]=scope;
            else topScopes[instName]=scope;

            DeclareRemainingParameters(scope, inst, def.Syntax.Members.Items, def.Syntax.Header.Parameters, sm);
            if (mod.Kind == SyntaxKind.InterfaceDeclaration) CheckModportNames(mod, scope, sm);
            return inst;
        }

        private bool IsKnownInScope(string name, ScopeContext scope) =>
            scope.LookupDecl(name) is not null ||
            scope.LookupParam(name) is not null ||
            scope.TryLookupWideParam(name, out _) ||
            scope.LookupConstArray(name) is not null ||
            scope.LookupEnum(name) is not null ||
            scope.LookupFuncDecl(name) is not null ||
            scope.LookupTypedef(name) is not null ||
            scope.LookupStringParam(name) is not null ||
            // An enclosing interface is already declared. Synthesizing
            // an implicit wire in a generate block would hide the receiver.
            scope.LookupBinding(name) is not null ||
            scope.LookupIfaceArray(name) is not null || scope.HasModuleArray(name) ||
            interfaces.ContainsKey(name);

        // Net declaration controls belong to Exprs. Driver controls
        // have their own Delay slot and may coexist with net delays.
        private void AttachDriverDelay(UhdmNode owner, TimingControlSyntax? delay,
                                       ScopeContext scope, SourceManager sm, bool net)
        {
            if (delay is null) return;
            LintIgnoredDelay(net ? "STMTDLY" : "ASSIGNDLY", delay.FirstToken()!, sm);
            string delayText = new SyntaxPrinter().Print(delay).ToString().TrimStart();
            if (net && owner.ObjectType == UhdmObjectType.ArrayVar)
            {
                var attr = db.Create(UhdmObjectType.Attribute);
                attr.Parent = owner;
                SetLoc(attr, delay, sm);
                attr.SetString("VpiName", "vfe.net_delay.1");
                attr.SetString("VpiValue", delayText);
                owner.AddListRef("Attributes", attr);
            }
            var control = db.Create(UhdmObjectType.DelayControl);
            control.Parent = owner;
            SetLoc(control, delay, sm);
            if (net && owner.ObjectType is not (UhdmObjectType.LogicNet or UhdmObjectType.ArrayVar))
            {
                AddError($"VFE_UNSUPPORTED_NET_DELAY {control.File}:{control.LineNo} requires a packed logic net");
                return;
            }
            control.SetString("VpiDelay", delayText);
            if (delay is DelaySyntax dc)
                control.SetRef("Delay", LowerExpr(dc.DelayValue, scope, control, sm));
            else if (delay is Delay3Syntax d3)
            {
                var list = db.Create(UhdmObjectType.Operation);
                list.Parent = control;
                SetLoc(list, d3, sm);
                list.SetInt("VpiOpType", UhdmVpi.VpiListOp);
                list.AddListRef("Operands", LowerExpr(d3.Delay1, scope, list, sm));
                if (d3.Delay2 is not null)
                    list.AddListRef("Operands", LowerExpr(d3.Delay2, scope, list, sm));
                if (d3.Delay3 is not null)
                    list.AddListRef("Operands", LowerExpr(d3.Delay3, scope, list, sm));
                control.SetRef("Delay", list);
            }
            // An array net is stored as an array variable, which has no Exprs.
            // Its declaration delay applies to every driver of its elements.
            if (net) owner.AddListRef(owner.ObjectType == UhdmObjectType.ArrayVar ? "Variable_drivers" : "Exprs", control);
            else owner.SetRef("Delay", control);
        }

        private static int ParseStrengthValue(string tok) => tok switch
        {
            "highz0" or "highz1" => 1,
            "small" => 2,
            "medium" => 4,
            "weak0" or "weak1" => 8,
            "large" => 16,
            "pull0" or "pull1" => 32,
            "strong0" or "strong1" => 64,
            "supply0" or "supply1" => 128,
            _ => 0,
        };

        private static void AttachDriveStrength(UhdmNode owner, NetStrengthSyntax? strength)
        {
            if (strength is null) return;
            if (strength is DriveStrengthSyntax ds)
            {
                string a = ds.Strength0.ValueText;
                string b = ds.Strength1.ValueText;
                foreach (string t in (string[])[a, b])
                {
                    int v = ParseStrengthValue(t);
                    if (v == 0) continue;
                    if (t.EndsWith('0')) owner.SetInt("VpiStrength0", v);
                    else if (t.EndsWith('1')) owner.SetInt("VpiStrength1", v);
                }
            }
            else if (strength is PullStrengthSyntax ps)
            {
                string t = ps.Strength.ValueText;
                int v = ParseStrengthValue(t);
                if (v == 0) return;
                if (t.EndsWith('0')) owner.SetInt("VpiStrength0", v);
                else if (t.EndsWith('1')) owner.SetInt("VpiStrength1", v);
                else { owner.SetInt("VpiStrength0", v); owner.SetInt("VpiStrength1", v); }
            }
            else if (strength is ChargeStrengthSyntax cs)
            {
                int v = ParseStrengthValue(cs.Strength.ValueText);
                if (v != 0 && owner.ObjectType == UhdmObjectType.LogicNet)
                    owner.SetInt("VpiChargeStrength", v);
            }
        }

        private static void CopyDriveStrength(UhdmNode src, UhdmNode dst)
        {
            long s0 = src.GetFieldInt("VpiStrength0");
            long s1 = src.GetFieldInt("VpiStrength1");
            if (s0 != 0) dst.SetInt("VpiStrength0", s0);
            if (s1 != 0) dst.SetInt("VpiStrength1", s1);
        }

        // Every undeclared name in a port connection, a terminal or the target of a continuous assignment is a net of
        // the default type (6.10), also inside brackets, concatenations and operators.
        private void EnsureImplicitNetExpr(ExpressionSyntax? expr, ScopeContext scope,
            UhdmNode scopeNode, SourceManager sm, HashSet<string>? instNames = null)
        {
            void Visit(ExpressionSyntax? part) => EnsureImplicitNetExpr(part, scope, scopeNode, sm, instNames);
            switch (expr)
            {
                case IdentifierNameSyntax id:
                    string nm = id.Identifier.ValueText;
                    if (string.IsNullOrEmpty(nm) || instNames?.Contains(nm) == true || IsKnownInScope(nm, scope)) return;
                    foreach (var child in scopeNode.Many(UhdmVpi.VpiModule))
                        if (child.Name == nm) return;
                    var ti = ResolveDataType(null, scope, scopeNode, sm);
                    var net = EmitSignalDecl(scope, scopeNode, nm, ti, isNet: true, decl: null, isPort: false, sm);
                    SetLoc(net, expr, sm);
                    break;
                case ParenthesizedExpressionSyntax brackets: Visit(brackets.Expression); break;
                case ConcatenationExpressionSyntax concat:
                    foreach (var item in concat.Expressions.Nodes) Visit(item);
                    break;
                case MultipleConcatenationExpressionSyntax repeat: Visit(repeat.Concatenation); break;
                case PrefixUnaryExpressionSyntax unary: Visit(unary.Operand); break;
                case BinaryExpressionSyntax binary: Visit(binary.Left); Visit(binary.Right); break;
            }
        }

        private static void CollectHierInstNames(IReadOnlyList<MemberSyntax> members, HashSet<string> outNames)
        {
            foreach (var m in members)
            {
                if (m is GenerateRegionSyntax gr)
                {
                    CollectHierInstNames(gr.Members.Items, outNames);
                }
                else if (m is HierarchyInstantiationSyntax hi)
                {
                    foreach (var instSyn in hi.Instances.Nodes)
                    {
                        if (instSyn.Decl is { } decl)
                            outNames.Add(decl.Name.ValueText);
                    }
                }
            }
        }

        private void PredeclareImplicitPortNetsHi(HierarchyInstantiationSyntax hi, ScopeContext scope,
            UhdmNode scopeNode, SourceManager sm, HashSet<string>? instNames = null)
        {
            foreach (var instSyn in hi.Instances.Nodes)
            {
                foreach (var conn in instSyn.Connections.Nodes)
                {
                    ExpressionSyntax? portExpr = conn switch
                    {
                        NamedPortConnectionSyntax npc => UnwrapPropExpr(npc.Expr),
                        OrderedPortConnectionSyntax opc => UnwrapPropExpr(opc.Expr),
                        _ => null,
                    };
                    EnsureImplicitNetExpr(portExpr, scope, scopeNode, sm, instNames);
                }
            }
        }

        private void PredeclareImplicitPortNetsInner(IReadOnlyList<MemberSyntax> members, ScopeContext scope,
            UhdmNode scopeNode, SourceManager sm, HashSet<string> instNames)
        {
            foreach (var m in members)
            {
                if (m is GenerateRegionSyntax gr)
                {
                    PredeclareImplicitPortNetsInner(gr.Members.Items, scope, scopeNode, sm, instNames);
                }
                else if (m is HierarchyInstantiationSyntax hi)
                {
                    PredeclareImplicitPortNetsHi(hi, scope, scopeNode, sm, instNames);
                }
            }
        }

        private void PredeclareImplicitPortNets(IReadOnlyList<MemberSyntax> members, ScopeContext scope,
            UhdmNode scopeNode, SourceManager sm)
        {
            var instNames = new HashSet<string>(StringComparer.Ordinal);
            CollectHierInstNames(members, instNames);
            PredeclareImplicitPortNetsInner(members, scope, scopeNode, sm, instNames);
        }

        private static void HoistDefaultDisable(IReadOnlyList<MemberSyntax> members, ScopeContext scope)
        {
            foreach (var m in members)
            {
                if (m is DefaultDisableDeclarationSyntax dd)
                {
                    scope.DefaultDisableExpr = dd.Expr;
                    scope.DefaultDisableScope = scope;
                }
                else if (m is GenerateRegionSyntax gr)
                {
                    HoistDefaultDisable(gr.Members.Items, scope);
                }
            }
        }

        private void ElaborateScopeBehavior(IReadOnlyList<MemberSyntax> members, ScopeContext scope,
            UhdmNode scopeNode, SourceManager sm, int depth)
        {
            var outerPlace = behaviorPlace;
            behaviorPlace = new BehaviorPlace(scope, scopeNode, depth);
            PredeclareImplicitPortNets(members, scope, scopeNode, sm);
            HoistDefaultDisable(members, scope);
            foreach (var m in members)
            {
                if (m is LetDeclarationSyntax ld)
                {
                    string name = ld.Identifier.ValueText;
                    if (!string.IsNullOrEmpty(name)) scope.LetDecls[name] = new LetInfo(ld, scope);
                }
            }
            foreach (var m in members)
            {
                if (m is SequenceDeclarationSyntax sd)
                {
                    string name = sd.Name.ValueText;
                    if (!string.IsNullOrEmpty(name))
                    {
                        scope.SeqDecls[name] = sd;
                        if (sd.PortList is not null) continue;
                        var sdecl = db.Create(UhdmObjectType.SequenceDecl);
                        sdecl.Parent = scopeNode;
                        SetLoc(sdecl, sd, sm);
                        sdecl.SetString("VpiName", name);
                        sdecl.SetString("VpiFullName", name);
                        AttachAttributes(sdecl, sd.Attributes, scope, sm);
                        var sdScope = sd.Variables.Items.Length > 0
                            ? LowerSvaLocalVars(sd.Variables, scope, sdecl, sm)
                            : scope;
                        if (sd.SeqExpr is not null)
                            sdecl.SetRef("Sequence_expr_multiclock_group", LowerPropertyExpr(sd.SeqExpr, sdScope, sdecl, sm));
                        scopeNode.AddListRef("Sequence_decls", sdecl);
                        scope.Decls[name] = sdecl;
                    }
                }
            }
            foreach (var m in members)
            {
                if (m is PropertyDeclarationSyntax pd)
                {
                    string name = pd.Name.ValueText;
                    if (!string.IsNullOrEmpty(name))
                    {
                        scope.PropDecls[name] = pd;
                        if (pd.PortList is not null) continue;
                        var pdecl = db.Create(UhdmObjectType.PropertyDecl);
                        pdecl.Parent = scopeNode;
                        SetLoc(pdecl, pd, sm);
                        pdecl.SetString("VpiName", name);
                        pdecl.SetString("VpiFullName", name);
                        AttachAttributes(pdecl, pd.Attributes, scope, sm);
                        var pdScope = pd.Variables.Items.Length > 0
                            ? LowerSvaLocalVars(pd.Variables, scope, pdecl, sm)
                            : scope;
                        if (pd.PropertySpec is not null)
                            pdecl.SetRef("Property_spec", LowerPropertySpec(pd.PropertySpec, pdScope, pdecl, sm));
                        scopeNode.AddListRef("Property_decls", pdecl);
                        scope.Decls[name] = pdecl;
                    }
                }
            }
            void PreRegisterModuleNamedBlocks(IReadOnlyList<MemberSyntax> ms, ScopeContext sc)
            {
                foreach (var mem in ms)
                {
                    if (mem is ProceduralBlockSyntax pbPre) PreRegisterNamedBlocks(pbPre.Statement, sc, sm);
                    else if (mem is GenerateRegionSyntax grPre) PreRegisterModuleNamedBlocks(grPre.Members.Items, sc);
                }
            }
            PreRegisterModuleNamedBlocks(members, scope);
            var delayedTargetsSeen = new HashSet<string>(StringComparer.Ordinal);
            bool savedBehaviorTimingOff = scope.TimingOff;
            bool curBehaviorTimingOff = savedBehaviorTimingOff;
            scope.TimingOff = curBehaviorTimingOff;
            try
            {
            foreach (var m in members)
            {
                if (m is ProceduralBlockSyntax pbScan)
                {
                    // Scan only the procedural header keyword trivia so inner timing_off/timing_on
                    // toggles inside the statement body are handled sequentially by LowerStmt.
                    ScanTimingPragmasFromToken(pbScan.Keyword, sm, ref curBehaviorTimingOff);
                    scope.TimingOff = curBehaviorTimingOff;
                }
                else
                {
                    ScanTimingPragmas(m, sm, ref curBehaviorTimingOff);
                    scope.TimingOff = curBehaviorTimingOff;
                }
                switch (m)
                {
                    case ElabSystemTaskSyntax severity:
                        ElaborateSeverityTask(severity, scope, sm);
                        break;
                    case CheckerDeclarationSyntax chkDecl:
                        if (!string.IsNullOrEmpty(chkDecl.Name.ValueText))
                            scope.Checkers.Add(chkDecl.Name.ValueText);
                        break;
                    case SpecifyBlockSyntax sb:
                    {
                        foreach (var item in sb.Items.Items)
                            if (item is SystemTimingCheckSyntax) WarnIgnored("timing checks such as $setup and $hold do nothing", item, sm);
                            else if (item is PathDeclarationSyntax or ConditionalPathDeclarationSyntax or IfNonePathDeclarationSyntax)
                                WarnIgnored("path delays of specify blocks are ignored, and the paths have no delay", item, sm);
                        var inputPortDecls = new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance);
                        foreach (var pNode in scopeNode.Many(UhdmVpi.VpiPort))
                        {
                            if (pNode.GetFieldInt("VpiDirection") != UhdmVpi.VpiInput) continue;
                            if (pNode.One(UhdmVpi.VpiLowConn) is { } lc && lc.GetFieldRef("Actual_group") is { } ag)
                                inputPortDecls.Add(ag);
                        }
                        ExpressionSyntax? GetTimingCheckExpr(TimingCheckArgSyntax arg) => arg switch
                        {
                            ExpressionTimingCheckArgSyntax ea => ea.Expr,
                            TimingCheckEventArgSyntax ta => ta.Terminal,
                            _ => null,
                        };
                        foreach (var sbItem in sb.Items.Items)
                        {
                            if (sbItem is not SystemTimingCheckSyntax stc) continue;
                            string tcName = stc.Name.ValueText;
                            if (tcName is not ("$setuphold" or "$recrem")) continue;
                            var tcArgs = stc.Args.Nodes.ToList();
                            for (int ai = 7; ai <= 8 && ai < tcArgs.Count; ai++)
                            {
                                var dstExpr = GetTimingCheckExpr(tcArgs[ai]);
                                var srcExpr = GetTimingCheckExpr(tcArgs[ai - 7]);
                                if (dstExpr is null || srcExpr is null) continue;
                                if (dstExpr is IdentifierNameSyntax dnm)
                                    EnsureImplicitNetExpr(dnm, scope, scopeNode, sm);
                                string key = new SyntaxPrinter { IncludeTrivia = false }.Print(dstExpr).ToString().Trim();
                                if (string.IsNullOrEmpty(key) || !delayedTargetsSeen.Add(key)) continue;
                                var ca = db.Create(UhdmObjectType.ContAssign);
                                ca.Parent = scopeNode;
                                SetLoc(ca, stc, sm);
                                var lhsNode = LowerExpr(dstExpr, scope, ca, sm);
                                if (lhsNode.ObjectType == UhdmObjectType.RefObj &&
                                    lhsNode.GetFieldRef("Actual_group") is { } targetDecl &&
                                    inputPortDecls.Contains(targetDecl))
                                    continue;
                                ca.SetRef("Lhs", lhsNode);
                                ca.SetRef("Rhs", LowerExpr(srcExpr, scope, ca, sm));
                                scopeNode.AddListRef("Cont_assigns", ca);
                            }
                        }
                        break;
                    }
                    case ContinuousAssignSyntax caSyn:
                        foreach (var expr in caSyn.Assignments.Nodes)
                        {
                            if (expr is BinaryExpressionSyntax { Kind: SyntaxKind.AssignmentExpression } bin)
                            {
                                EnsureImplicitNetExpr(bin.Left, scope, scopeNode, sm);
                                if (DriveConstantArray(caSyn,bin,scope,scopeNode,sm)) continue;
                                var ca = db.Create(UhdmObjectType.ContAssign);
                                ca.Parent = scopeNode;
                                SetLoc(ca, caSyn, sm);
                                AttachDriverDelay(ca, caSyn.Delay, scope, sm, false);
                                AttachDriveStrength(ca, caSyn.Strength);
                                var target = bin.Left is StreamingConcatenationExpressionSyntax lhsSt
                                    ? LowerStreamLhs(lhsSt, scope, ca, sm)
                                    : LowerExpr(bin.Left, scope, ca, sm);
                                CheckModportWrite(target);
                                CheckLifetime(target,true);
                                CheckStreamWidths(bin.Left, bin.Right, scope, sm);
                                ca.SetRef("Lhs",target);
                                bool isFixed1dUnpackedTarget =
                                    (target.ObjectType == UhdmObjectType.RefObj &&
                                     target.GetFieldRef("Actual_group") is { ObjectType: UhdmObjectType.ArrayVar or UhdmObjectType.ArrayNet } contFixedArr &&
                                     contFixedArr.GetFieldInt("VpiArrayType") == UhdmVpi.VpiStaticArray &&
                                     scope.LookupArrayDims(target.Name) is { Dims.Length: 1 }) ||
                                    (target.ObjectType is UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect &&
                                     target.GetFieldRef("Actual_group") is { ObjectType: UhdmObjectType.ArrayVar or UhdmObjectType.ArrayNet } contFixedSliceArr &&
                                     contFixedSliceArr.GetFieldInt("VpiArrayType") == UhdmVpi.VpiStaticArray &&
                                     scope.LookupArrayDims(contFixedSliceArr.Name) is { Dims.Length: 1 });
                                UhdmNode? contRhs = PackedRecord(bin, scope, ca, sm);
                                if (contRhs is null && isFixed1dUnpackedTarget && bin.Right is ConcatenationExpressionSyntax contValues)
                                    contRhs = QueueValues(contValues, scope, ca, sm);
                                else if (contRhs is null && isFixed1dUnpackedTarget && bin.Right is MultipleConcatenationExpressionSyntax contRep &&
                                    EvalConst(contRep.Expression, scope) is long contCnt && contCnt > 0)
                                {
                                    if (contCnt == 1)
                                    {
                                        contRhs = QueueValues(contRep.Concatenation, scope, ca, sm);
                                    }
                                    else
                                    {
                                        var mc = db.Create(UhdmObjectType.Operation);
                                        mc.Parent = ca;
                                        SetLoc(mc, contRep, sm);
                                        mc.SetInt("VpiOpType", UhdmVpi.VpiMultiConcatOp);
                                        var cntNode = MakeUIntConst(contCnt, 32, true);
                                        cntNode.Parent = mc;
                                        mc.AddListRef("Operands", cntNode);
                                        mc.AddListRef("Operands", QueueValues(contRep.Concatenation, scope, mc, sm));
                                        contRhs = mc;
                                    }
                                }
                                UhdmNode? WholePattern(ExpressionSyntax pattern, UhdmNode owner) =>
                                    target.ObjectType == UhdmObjectType.RefObj && target.GetFieldRef("Actual_group") is { } whole
                                        ? FixedArrayPattern(whole, pattern, scope, owner, sm)
                                        : FixedArrayRow(bin.Left, scope) is var (row, rowAxes) ? FixedArrayPattern(row, pattern, scope, owner, sm, rowAxes) : null;
                                if (contRhs is null && StripParens(bin.Right) is AssignmentPatternExpressionSyntax { Type: null })
                                    contRhs = WholePattern(bin.Right, ca);
                                else contRhs ??= EachResult(bin.Right, WholePattern, scope, ca, sm);
                                contRhs ??= NeedsShape(bin.Right) ? LowerAssigned(bin.Right, bin.Left, scope, ca, sm) : LowerExpr(bin.Right, scope, ca, sm);
                                ca.SetRef("Rhs", contRhs);
                                scopeNode.AddListRef("Cont_assigns", ca);
                            }
                        }
                        break;
                    case NetAliasSyntax na:
                        LowerNetAlias(na, scope, scopeNode, sm);
                        break;
                    case ConcurrentAssertionMemberSyntax cam:
                        if (cam.Statement is not null)
                        {
                            var anode = LowerConcurrentAssertion(cam.Statement, cam.Attributes, cam, scope, scopeNode, sm);
                            scopeNode.AddListRef("Assertions", anode);
                        }
                        break;
                    case ClockingDeclarationSyntax cd:
                    {
                        if (cd.GlobalOrDefault.Kind == TokenKind.DefaultKeyword ||
                            (cd.GlobalOrDefault.Kind == TokenKind.GlobalKeyword && scope.DefaultClockingEvent is null))
                        {
                            scope.DefaultClockingEvent = cd.Event;
                        }
                        var cb = db.Create(UhdmObjectType.ClockingBlock);
                        cb.Parent = scopeNode;
                        SetLoc(cb, cd, sm);
                        string cbName = !cd.BlockName.IsEmpty ? cd.BlockName.ValueText : string.Empty;
                        if (cbName.Length > 0)
                        {
                            cb.SetString("VpiName", cbName);
                            scope.Decls[cbName] = cb;
                        }
                        if (cd.Event is not null)
                            cb.SetRef("Clocking_event", LowerClockingEvent(cd.Event, scope, cb, sm));
                        string? FormatClockingSkew(ClockingSkewSyntax? skew)
                        {
                            // Such a skew waits for an edge of the clock, which would silently be left out.
                            if (skew is { Edge.IsEmpty: false })
                                AddError($"VFE_UNSUPPORTED_CLOCKING_SKEW {cb.File}:{sm.GetLineNumber(skew.Edge.Location)} {skew.Edge.ValueText} as the skew of clocking block '{cbName}'");
                            if (skew?.Delay is OneStepDelaySyntax) return "#1step";
                            if (skew?.Delay is DelaySyntax ds)
                            {
                                if (ds.DelayValue is LiteralExpressionSyntax { Kind: SyntaxKind.TimeLiteralExpression } tlit)
                                    return "#" + tlit.Literal.RawText.Trim();
                                if (EvalConst(ds.DelayValue, scope) is long iv)
                                    return "#" + iv.ToString(CultureInfo.InvariantCulture);
                                if (EvalConstReal(ds.DelayValue, scope) is double rv)
                                    return "#" + rv.ToString("G", CultureInfo.InvariantCulture);
                                var sp = new SyntaxPrinter { IncludeTrivia = false };
                                return "#" + sp.Print(ds.DelayValue).ToString().Trim();
                            }
                            return null;
                        }
                        string defaultInputSkew = "#1step";
                        string defaultOutputSkew = "#0";
                        foreach (var cmem in cd.Items.Items)
                        {
                            if (cmem is DefaultSkewItemSyntax dsi)
                            {
                                if (FormatClockingSkew(dsi.Direction.InputSkew) is { } dis)
                                    defaultInputSkew = dis;
                                if (FormatClockingSkew(dsi.Direction.OutputSkew) is { } dos)
                                    defaultOutputSkew = dos;
                                continue;
                            }
                            if (cmem is not ClockingItemSyntax ci) continue;
                            bool isInoutKw = ci.Direction.Input.Kind == TokenKind.InOutKeyword || ci.Direction.Output.Kind == TokenKind.InOutKeyword;
                            bool hasIn = isInoutKw || !ci.Direction.Input.IsEmpty;
                            bool hasOut = isInoutKw || !ci.Direction.Output.IsEmpty;
                            int dir = hasIn && hasOut ? UhdmVpi.VpiInout : hasOut ? UhdmVpi.VpiOutput : UhdmVpi.VpiInput;
                            string? effInputSkew = (dir == UhdmVpi.VpiInput || dir == UhdmVpi.VpiInout)
                                ? (FormatClockingSkew(ci.Direction.InputSkew) ?? defaultInputSkew)
                                : null;
                            string? effOutputSkew = (dir == UhdmVpi.VpiOutput || dir == UhdmVpi.VpiInout)
                                ? (FormatClockingSkew(ci.Direction.OutputSkew) ?? defaultOutputSkew)
                                : null;
                            foreach (var spec in ci.Decls.Nodes)
                            {
                                string sname = spec.Name.ValueText;
                                if (string.IsNullOrEmpty(sname)) continue;
                                var cio = db.Create(UhdmObjectType.ClockingIoDecl);
                                cio.Parent = cb;
                                SetLoc(cio, spec, sm);
                                cio.SetString("VpiName", sname);
                                cio.SetInt("VpiDirection", dir);
                                if (effInputSkew is not null)
                                {
                                    var skewDc = db.Create(UhdmObjectType.DelayControl);
                                    skewDc.Parent = cio;
                                    SetLoc(skewDc, spec, sm);
                                    skewDc.SetString("VpiDelay", effInputSkew);
                                    cio.SetRef("Input_skew", skewDc);
                                }
                                if (effOutputSkew is not null)
                                {
                                    var outSkewDc = db.Create(UhdmObjectType.DelayControl);
                                    outSkewDc.Parent = cio;
                                    SetLoc(outSkewDc, spec, sm);
                                    outSkewDc.SetString("VpiDelay", effOutputSkew);
                                    cio.SetRef("Output_skew", outSkewDc);
                                }
                                var sigExpr = spec.Value?.Expr is { } ve
                                    ? LowerExpr(ve, scope, cio, sm)
                                    : MakeRefObj(sname, scope.LookupDecl(sname), cio);
                                cio.SetRef("Expr", sigExpr);
                                cb.AddListRef("Clocking_io_decls", cio);
                            }
                        }
                        scopeNode.AddListRef("Clocking_blocks", cb);
                        break;
                    }
                    case DefParamSyntax dps:
                    {
                        foreach (var assign in dps.Assignments.Nodes)
                        {
                            var parts = new List<string>();
                            if (!CollectDottedParts(assign.Name, parts) || parts.Count < 2) continue;
                            var dpNode = db.Create(UhdmObjectType.DefParam);
                            dpNode.Parent = scopeNode;
                            SetLoc(dpNode, assign, sm);
                            ScopeContext? targetScope = scope;
                            for (int i = 0; i < parts.Count - 1 && targetScope != null; i++)
                                targetScope = targetScope.ChildScopes.GetValueOrDefault(parts[i]);
                            if (targetScope?.Decls.GetValueOrDefault(parts[^1]) is { ObjectType: UhdmObjectType.Parameter } targetParam)
                                dpNode.SetRef("Lhs", targetParam);
                            if (assign.Setter?.Expr is { } rhsExpr)
                                dpNode.SetRef("Rhs", LowerExpr(rhsExpr, scope, dpNode, sm));
                            scopeNode.AddListRef("Def_params", dpNode);
                        }
                        break;
                    }
                    case DefaultDisableDeclarationSyntax dd:
                        scope.DefaultDisableExpr = dd.Expr;
                        scope.DefaultDisableScope = scope;
                        break;
                    case ProceduralBlockSyntax pb:
                    {
                        UhdmNode proc;
                        if (pb.Kind == SyntaxKind.InitialBlock) proc = db.Create(UhdmObjectType.Initial);
                        else if (pb.Kind == SyntaxKind.FinalBlock) proc = db.Create(UhdmObjectType.FinalStmt);
                        else
                        {
                            proc = db.Create(UhdmObjectType.Always);
                            long atype = pb.Kind switch
                            {
                                SyntaxKind.AlwaysCombBlock => UhdmVpi.VpiAlwaysComb,
                                SyntaxKind.AlwaysFFBlock => UhdmVpi.VpiAlwaysFF,
                                SyntaxKind.AlwaysLatchBlock => UhdmVpi.VpiAlwaysLatch,
                                _ => UhdmVpi.VpiAlways,
                            };
                            proc.SetInt("VpiAlwaysType", atype);
                        }
                        proc.Parent = scopeNode;
                        SetLoc(proc, pb, sm);
                        AttachAttributes(proc, pb.Attributes, scope, sm);
                        var prevProcClk = currentProcClock;
                        if (proc.ObjectType == UhdmObjectType.Always &&
                            pb.Statement is TimingControlStatementSyntax tcsTop &&
                            tcsTop.TimingControl is EventControlWithExpressionSyntax or EventControlSyntax)
                            currentProcClock = tcsTop.TimingControl;
                        try
                        {
                            if (LowerStmt(pb.Statement, scope, proc, sm) is { } stmt) proc.SetRef("Stmt", stmt);
                            curBehaviorTimingOff = scope.TimingOff;
                        }
                        finally
                        {
                            currentProcClock = prevProcClk;
                        }
                        scopeNode.AddListRef("Process", proc);
                        break;
                    }
                    case FunctionDeclarationSyntax fd:
                        ElaborateFunctionBody(fd, scope, sm);
                        break;
                    case HierarchyInstantiationSyntax hi:
                        if (scope.EarlyInterfaces?.Contains(hi)!=true)
                            ElaborateInstantiation(hi, scope, scopeNode, sm, depth);
                        break;
                    case PrimitiveInstantiationSyntax pi:
                        LowerPrimitiveInstantiation(pi, scope, scopeNode, sm);
                        break;
                    case ForwardTypedefDeclarationSyntax:
                        break;
                    case GenerateRegionSyntax gr:
                        ElaborateScopeBehavior(gr.Members.Items, scope, scopeNode, sm, depth);
                        break;
                    case GenerateBlockSyntax gb:
                        ElaborateGenerateBlock(gb, scope, scopeNode, string.Empty, null, sm, depth);
                        break;
                    case LoopGenerateSyntax lg:
                        ElaborateLoopGenerate(lg, scope, scopeNode, sm, depth);
                        break;
                    case IfGenerateSyntax ig:
                        ElaborateIfGenerate(ig, scope, scopeNode, sm, depth);
                        break;
                    case CaseGenerateSyntax cg:
                        ElaborateCaseGenerate(cg, scope, scopeNode, sm, depth);
                        break;
                }
            }
            }
            finally
            {
                scope.TimingOff = savedBehaviorTimingOff;
                behaviorPlace = outerPlace;
            }
        }

        // Validate the source type before scalar lowering loses key identity.
        private readonly Dictionary<UhdmNode,TypeInfo> sequenceResults=new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode,TypeInfo> mapResults=new(ReferenceEqualityComparer.Instance);

        private bool MatchesMapResult(UhdmNode map,TypeInfo element,UhdmNode call)
        {
            if (call.ObjectType!=UhdmObjectType.FuncCall) return false;
            EnsureFunctionSignature(call.GetFieldRef("Function"));
            if (call.GetFieldRef("Function")?.GetFieldRef("Return") is not { } result ||
                !mapResults.TryGetValue(result,out var source) || stringAxes.ContainsKey(map)) return false;
            static bool Same(TypeInfo a,TypeInfo b) => a.VarKind==b.VarKind && a.Width==b.Width &&
                a.IsSigned==b.IsSigned && a.IsTwoState==b.IsTwoState &&
                (a.VarKind is UhdmObjectType.StringVar or UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or UhdmObjectType.ByteVar or
                    UhdmObjectType.ShortIntVar or UhdmObjectType.LongIntVar or UhdmObjectType.BitVar or UhdmObjectType.LogicVar);
            return Same(source,element) && (source.MapAlias is { } alias
                ? associativeKeys.TryGetValue(map,out var key) && Same(alias.Key,key) : IsWildcardMap(map));
        }

        // A pure interface method has a real signature, but no Begin
        // node. Share return and formal type resolution with definitions.
        private ScopeContext ElaborateSignature(FunctionPrototypeSyntax prototype,bool function,
            UhdmNode tf,string fname,ScopeContext parentScope,SourceManager sm)
        {
            var fnScope = new ScopeContext { ScopeNode = tf, Parent = parentScope, HierPath = parentScope.HierPath + "." + fname };
            if (function)
            {
                var rti = ResolveDataType(prototype.ReturnType, fnScope, tf, sm);
                tf.SetInt("VpiSize", rti.Width);
                tf.SetBool("VpiSigned", rti.IsSigned);
                var retVar = CreateVarNode(rti, fname, tf);
                // Keep the scalar kind for the ABI and carry the unpacked
                // domain on the return variable's typespec, as on formals.
                if (rti.AliasKind==UhdmVpi.VpiAssocArray)
                {
                    SetLoc(retVar,prototype,sm);
                    if (rti.MapAlias is { } domain)
                        SetAssociativeType(retVar,rti,domain.Key,domain.Key.Typespec!);
                    else WriteMapType(retVar,rti,"wildcard",null);
                    mapResults.Add(retVar,rti);
                }
                else if (rti.AliasKind is UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray or UhdmVpi.VpiStaticArray &&
                    rti.FixedRow==null && rti.Typespec!=null &&
                    tf.Parent?.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.ClassDefn or UhdmObjectType.Package or UhdmObjectType.InterfaceInst or UhdmObjectType.GenScope &&
                    rti.VarKind is UhdmObjectType.ClassVar or UhdmObjectType.StringVar or UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or UhdmObjectType.ByteVar or
                        UhdmObjectType.ShortIntVar or UhdmObjectType.LongIntVar or UhdmObjectType.BitVar or UhdmObjectType.LogicVar or
                        UhdmObjectType.EnumVar or UhdmObjectType.StructVar or UhdmObjectType.UnionVar or UhdmObjectType.ChandleVar or
                        UhdmObjectType.RealVar or UhdmObjectType.ShortRealVar or UhdmObjectType.VirtualInterfaceVar)
                {
                    // The unpacked dimension belongs to the result. Keep it
                    // separate from any packed ranges on the element.
                    var result=db.Create(UhdmObjectType.ArrayTypespec);
                    result.Parent=retVar;
                    SetLoc(result,prototype,sm);
                    result.SetInt("VpiArrayType",rti.AliasKind.Value);
                    result.SetRef("Elem_typespec",WrapRefTypespec(rti.Typespec,result));
                    if (rti.AliasKind == UhdmVpi.VpiStaticArray && rti.AliasDims is { Length: >= 2 } adims)
                    {
                        foreach (var (dl, dr) in adims)
                            result.AddListRef("Ranges", MakeRange(dl, dr, result));
                    }
                    else if (rti.AliasRange is { } axis)
                        result.AddListRef("Ranges",MakeRange(axis.L,axis.R,result));
                    retVar.SetRef("Typespec",WrapRefTypespec(result,retVar));
                    sequenceResults.Add(retVar,rti);
                    if (rti.AliasKind == UhdmVpi.VpiStaticArray && (rti.AliasDims ?? (rti.AliasRange is { } only ? [only] : null)) is { Length: > 0 } bounds)
                        fnScope.ArrayDims[fname] = RowMajor(bounds);
                }
                // The implicit result of an explicitly static function has
                // one lifetime across all its call sites within an instance.
                if (prototype.Lifetime.Kind==TokenKind.StaticKeyword &&
                    tf.Parent?.ObjectType==UhdmObjectType.ModuleInst && rti.AliasKind==null &&
                    rti.VarKind is UhdmObjectType.StringVar or UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or UhdmObjectType.ByteVar or
                        UhdmObjectType.ShortIntVar or UhdmObjectType.LongIntVar or UhdmObjectType.BitVar or UhdmObjectType.LogicVar)
                {
                    var storage=db.Create(UhdmObjectType.Attribute);
                    storage.Parent=retVar;
                    storage.SetString("VpiName","vfe.static_result.1");
                    retVar.AddListRef("Attributes",storage);
                }
                tf.SetRef("Return", retVar);
                fnScope.Decls[fname] = retVar;
                fnScope.DeclTypes[fname] = rti;
            }
            if (prototype.PortList is not null)
            {
                // IEEE 1800 §13.3/§13.5: a port with neither direction nor type inherits both from the previous port.
                long lastDir = UhdmVpi.VpiInput;
                DataTypeSyntax? lastDt = null;
                foreach (var pb in prototype.PortList.Ports.Nodes)
                {
                    if (pb is not FunctionPortSyntax fp) continue;
                    bool hasDir = !fp.Direction.IsEmpty;
                    long dir = hasDir ? TokenToVpiDir(fp.Direction.Kind) : lastDir;
                    lastDir = dir;
                    bool plainImplicit = fp.DataType is null ||
                        (fp.DataType is ImplicitTypeSyntax imp && imp.Dimensions.Items.Length == 0 && imp.Signing.Kind == TokenKind.Unknown);
                    DataTypeSyntax? effDt = (!hasDir && plainImplicit && lastDt is not null) ? lastDt : fp.DataType;
                    lastDt = effDt;
                    var pti = ResolveDataType(effDt, fnScope, tf, sm);
                    string pname = fp.Declarator.Name.ValueText;
                    var io = db.Create(UhdmObjectType.IoDecl);
                    io.Parent = tf;
                    SetLoc(io, fp, sm);
                    io.SetString("VpiName", pname);
                    io.SetInt("VpiDirection", dir);
                    io.SetInt("VpiSize", pti.Width);
                    io.SetBool("VpiSigned", pti.IsSigned);
                    if (!fp.StaticKeyword.IsEmpty) staticReferences.Add(io);
                    pti=BindFormalType(io,fp.Declarator,pti,fnScope,sm);
                    tf.AddListRef("Io_decls", io);
                    fnScope.Decls[pname] = nestedFormals.GetValueOrDefault(io, io);
                    fnScope.DeclTypes[pname] = pti;
                }
            }
            MarkFormatFormal(prototype, tf, fname);
            return fnScope;
        }

        /// <summary>The dimensions of an array whose last index changes fastest.</summary>
        private static ArrayDimInfo RowMajor((long Left, long Right)[] bounds)
        {
            var dims = new ArrayDim[bounds.Length];
            long stride = 1;
            for (int i = bounds.Length - 1; i >= 0; i--)
            {
                var (left, right) = bounds[i];
                long count = Math.Abs(left - right) + 1;
                dims[i] = new ArrayDim(left, right, Math.Min(left, right), count, stride);
                stride *= count;
            }
            return new ArrayDimInfo(dims, stride);
        }

        private TypeInfo BindFormalType(UhdmNode io,DeclaratorSyntax decl,TypeInfo pti,ScopeContext fnScope,SourceManager sm)
        {
            long dir=io.GetFieldInt("VpiDirection");
            // IoDecl.VpiSize remains the element width. The sequence
            // dimension belongs to the type, never to the packed bits.
            var dims=decl.Dimensions;
            bool isDpi = io.Parent is not null && io.Parent.GetFieldList("Attributes")
                .Any(a => a.Name is "vfe.dpi_import.1" or "vfe.dpi_export.1");
            if (isDpi && dims.Count > 0 && dims.Items.All(d => d.Specifier is null) && pti.Typespec is not null)
            {
                var array = db.Create(UhdmObjectType.ArrayTypespec);
                array.Parent = io;
                SetLoc(array, decl, sm);
                array.SetInt("VpiArrayType", UhdmVpi.VpiDynamicArray);
                array.SetRef("Elem_typespec", WrapRefTypespec(pti.Typespec, array));
                io.SetRef("Typespec", WrapRefTypespec(array, io));
                var oaAttr = db.Create(UhdmObjectType.Attribute);
                // IoDecl has no attribute relation, so the function names each open formal.
                oaAttr.Parent = io.Parent;
                oaAttr.SetString("VpiName", "vfe.dpi_open_array.1");
                oaAttr.SetString("VpiValue", string.Create(CultureInfo.InvariantCulture, $"{io.Name}:{dims.Count}"));
                io.Parent!.AddListRef("Attributes", oaAttr);
                pti.AliasKind = UhdmVpi.VpiDynamicArray;
                sequenceFormals.Add(io);
                return pti;
            }
            if (!isDpi && NestedFormal(io, decl, pti, fnScope, sm) is { } nested) return nested;
            bool sequence=dims.Count>0 && dims[0].Specifier is null or QueueDimensionSpecifierSyntax ||
                pti.AliasKind is UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray;
            if (sequence)
            {
                bool simple=pti.Typespec?.ObjectType is UhdmObjectType.BitTypespec or UhdmObjectType.LogicTypespec or
                    UhdmObjectType.ByteTypespec or UhdmObjectType.ShortIntTypespec or UhdmObjectType.IntTypespec or
                    UhdmObjectType.IntegerTypespec or UhdmObjectType.LongIntTypespec or
                    UhdmObjectType.StringTypespec or UhdmObjectType.ClassTypespec or
                    UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec or
                    UhdmObjectType.EnumTypespec or UhdmObjectType.RealTypespec or
                    UhdmObjectType.ShortRealTypespec or UhdmObjectType.EventTypespec or
                    UhdmObjectType.ChandleTypespec or UhdmObjectType.InterfaceTypespec;
                if (dir is not (UhdmVpi.VpiInput or UhdmVpi.VpiOutput or UhdmVpi.VpiInout or UhdmVpi.VpiRef) ||
                    !simple || pti.FixedRow!=null || pti.MapAlias!=null ||
                    (!isDpi && dims.Count!=0 && (dims.Count!=1 || pti.AliasKind!=null ||
                        dims[0].Specifier is QueueDimensionSpecifierSyntax {MaxSizeClause:not null})))
                    AddError($"VFE_SEQUENCE_FORMAL {io.File}:{io.LineNo} {io.Name} requires a one-dimensional integral input queue or dynamic array");
                else
                {
                    var array=db.Create(UhdmObjectType.ArrayTypespec);
                    array.Parent=io;
                    SetLoc(array,decl,sm);
                    var kind=pti.AliasKind ?? (dims[0].Specifier==null ? UhdmVpi.VpiDynamicArray : UhdmVpi.VpiQueueArray);
                    array.SetInt("VpiArrayType",kind);
                    array.SetRef("Elem_typespec",WrapRefTypespec(pti.Typespec,array));
                    io.SetRef("Typespec",WrapRefTypespec(array,io));
                    pti.AliasKind=kind;
                }
            }
            if (!sequence && dims.Count==1 && pti.AliasKind==null && AssociativeDomain(dims[0],fnScope,io,sm) is { } domain)
            {
                pti.AliasKind=UhdmVpi.VpiAssocArray;
                pti.MapAlias=new AssociativeAlias(domain);
                dims=default;
            }
            bool fixedArrayFormal = !sequence &&
                ((dims.Count > 0 && dims.Items.All(d => d.Specifier is RangeDimensionSpecifierSyntax)) ||
                 (dims.Count == 0 && pti.AliasKind == UhdmVpi.VpiStaticArray));
            if (fixedArrayFormal && pti.Typespec is not null)
            {
                var resolvedDims = new List<(long Left, long Right)>();
                bool dimsOk = true;
                foreach (var dim in dims.Items)
                {
                    if (EvalDimRange(dim, fnScope, false) is { } rng)
                        resolvedDims.Add(rng);
                    else
                    {
                        dimsOk = false;
                        break;
                    }
                }
                if (dimsOk)
                {
                    if (pti.AliasDims is { Length: > 0 } inheritedDims) resolvedDims.AddRange(inheritedDims);
                    else if (pti.AliasRange is { } inheritedRange) resolvedDims.Add(inheritedRange);
                }
                if (dimsOk && resolvedDims.Count > 0)
                {
                    var array = db.Create(UhdmObjectType.ArrayTypespec);
                    array.Parent = io;
                    SetLoc(array, decl, sm);
                    array.SetInt("VpiArrayType", UhdmVpi.VpiStaticArray);
                    array.SetRef("Elem_typespec", WrapRefTypespec(pti.Typespec, array));
                    foreach (var (dl, dr) in resolvedDims)
                        array.AddListRef("Ranges", MakeRange(dl, dr, array));
                    io.SetRef("Typespec", WrapRefTypespec(array, io));
                    pti.AliasKind = UhdmVpi.VpiStaticArray;
                    pti.AliasRange = resolvedDims[0];
                    pti.AliasDims = resolvedDims.ToArray();
                    fnScope.ArrayDims[io.Name] = RowMajor(pti.AliasDims);
                }
                else
                {
                    io.SetRef("Typespec", WrapRefTypespec(pti.Typespec, io));
                }
            }
            else if (pti.MapAlias is { } mapAlias && pti.InnerAxes==null && dims.Count==0)
                SetAssociativeType(io,pti,mapAlias.Key,mapAlias.Key.Typespec!);
            else if (!sequence && (dims.Count>0 || pti.InnerAxes!=null))
                AddError($"VFE_UNSUPPORTED_FORMAL {io.File}:{io.LineNo} array dimensions of {io.Name}");
            else if (!sequence) io.SetRef("Typespec", WrapRefTypespec(pti.Typespec, io));
            // A missing formal default must remain distinguishable from explicit zero.
            if (sequence) sequenceFormals.Add(io);
            if (decl.Initializer?.Expr is { } defaultExpr)
            {
                formalDefaultAst[io] = (defaultExpr, fnScope, sm);
                // QueueValues retains the braces of a singleton unpacked
                // concatenation. A scalar default has a different contract.
                io.SetRef("Expr", sequence
                    ? SequenceValue(defaultExpr, PatternType(io.GetFieldRef("Typespec")), fnScope, io, sm) :
                        ArrayValue(defaultExpr, io.GetFieldRef("Typespec"), fnScope, io, sm) ?? LowerTyped(defaultExpr, io.GetFieldRef("Typespec"), fnScope, io, sm));
            }
            return pti;
        }

        private void AddFunctionNonAnsiPorts(PortDeclarationSyntax pd, ScopeContext fnScope, UhdmNode tf, SourceManager sm,
            HashSet<string>? implicitFormals = null)
        {
            long dir = UhdmVpi.VpiInput;
            DataTypeSyntax? dt = null;
            if (pd.Header is VariablePortHeaderSyntax vph)
            {
                dir = TokenToVpiDir(vph.Direction.Kind);
                dt = vph.DataType;
            }
            else if (pd.Header is NetPortHeaderSyntax nph)
            {
                dir = TokenToVpiDir(nph.Direction.Kind);
                dt = nph.DataType;
            }
            bool isImplicit = dt is null ||
                (dt is ImplicitTypeSyntax imp && imp.Dimensions.Items.Length == 0 && imp.Signing.IsEmpty);
            var pti = ResolveDataType(dt, fnScope, tf, sm);
            foreach (var decl in pd.Declarators.Nodes)
            {
                string pname = decl.Name.ValueText;
                if (isImplicit) implicitFormals?.Add(pname);
                var io = db.Create(UhdmObjectType.IoDecl);
                io.Parent = tf;
                SetLoc(io, decl, sm);
                io.SetString("VpiName", pname);
                io.SetInt("VpiDirection", dir);
                io.SetInt("VpiSize", pti.Width);
                io.SetBool("VpiSigned", pti.IsSigned);
                fnScope.DeclTypes[pname] = BindFormalType(io, decl, pti, fnScope, sm);
                tf.AddListRef("Io_decls", io);
                fnScope.Decls[pname] = nestedFormals.GetValueOrDefault(io, io);
            }
        }

        private void ApplyFunctionNonAnsiPortRefinements(FunctionDeclarationSyntax fd, ScopeContext fnScope, UhdmNode tf,
            HashSet<string> implicitFormals, SourceManager sm)
        {
            if (implicitFormals.Count == 0) return;
            foreach (var item in fd.Items.Items)
            {
                if (item is not DataDeclarationSyntax dd) continue;
                foreach (var decl in dd.Declarators.Nodes)
                {
                    string pname = decl.Name.ValueText;
                    if (!implicitFormals.Remove(pname)) continue;
                    if (!fnScope.Decls.TryGetValue(pname, out var io) || io.ObjectType != UhdmObjectType.IoDecl || io.Parent != tf)
                        continue;
                    var ti = ResolveDataType(dd.Type, fnScope, tf, sm);
                    io.SetInt("VpiSize", ti.Width);
                    io.SetBool("VpiSigned", ti.IsSigned);
                    fnScope.DeclTypes[pname] = BindFormalType(io, decl, ti, fnScope, sm);
                    fnScope.Decls[pname] = nestedFormals.GetValueOrDefault(io, io);
                }
            }
        }

        private void ElaborateDpiImport(DPIImportSyntax dpi, ScopeContext scope, UhdmNode owner,
            string fullNamePrefix, SourceManager sm, bool deferSignature = false)
        {
            string fname = ExtractNameText(dpi.Method.Name);
            if (fname.Length == 0) return;
            bool isTask = dpi.Method.Keyword.Kind == TokenKind.TaskKeyword;
            var tf = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
            tf.Parent = owner;
            SetLoc(tf, dpi, sm);
            tf.SetString("VpiName", fname);
            tf.SetString("VpiFullName", fullNamePrefix + fname);
            if (dpi.Property.Kind == TokenKind.PureKeyword)
                tf.SetBool("VpiDPIPure", true);
            else if (dpi.Property.Kind == TokenKind.ContextKeyword)
                tf.SetBool("VpiDPIContext", true);
            string cname = !dpi.CIdentifier.IsEmpty ? dpi.CIdentifier.ValueText : fname;
            tf.SetString("VpiDPICIdentifier", cname);
            var impAttr = db.Create(UhdmObjectType.Attribute);
            impAttr.Parent = tf;
            impAttr.SetString("VpiName", "vfe.dpi_import.1");
            impAttr.SetString("VpiValue", "1");
            tf.AddListRef("Attributes", impAttr);
            var cnameAttr = db.Create(UhdmObjectType.Attribute);
            cnameAttr.Parent = tf;
            cnameAttr.SetString("VpiName", "vfe.dpi_cname");
            cnameAttr.SetString("VpiValue", cname);
            tf.AddListRef("Attributes", cnameAttr);
            // A module body registers its functions before its typedefs and
            // parameters are bound. Wait for those, as native functions do.
            if (deferSignature) pendingDpiSigs[tf] = (dpi, scope, sm);
            else ElaborateDpiSignature(dpi, scope, tf, sm);
            owner.AddListRef("Task_funcs", tf);
            scope.Functions[fname] = tf;
        }

        private void ElaborateDpiSignature(DPIImportSyntax dpi, ScopeContext scope, UhdmNode tf, SourceManager sm)
        {
            bool isTask = tf.ObjectType == UhdmObjectType.Task;
            ElaborateSignature(dpi.Method, !isTask, tf, tf.Name, scope, sm);
            if (!isTask && dpi.Method.ReturnType?.Kind == SyntaxKind.VoidType)
            {
                tf.SetInt("VpiSize", 0);
                var voidAttr = db.Create(UhdmObjectType.Attribute);
                voidAttr.Parent = tf;
                voidAttr.SetString("VpiName", "vfe.void_return.1");
                voidAttr.SetString("VpiValue", "1");
                tf.AddListRef("Attributes", voidAttr);
            }
        }

        private void ApplyDpiExport(DPIExportSyntax exp, ScopeContext scope, SourceManager sm)
        {
            string svName = exp.Name.ValueText;
            if (svName.Length == 0) return;
            string cname = !exp.CIdentifier.IsEmpty ? exp.CIdentifier.ValueText : svName;
            var tf = scope.Functions.TryGetValue(svName, out var localTf) ? localTf : scope.LookupFunction(svName);
            if (tf is null) return;
            tf.SetString("VpiDPICIdentifier", cname);
            var expAttr = db.Create(UhdmObjectType.Attribute);
            expAttr.Parent = tf;
            expAttr.SetString("VpiName", "vfe.dpi_export.1");
            expAttr.SetString("VpiValue", "1");
            tf.AddListRef("Attributes", expAttr);
            var cnameAttr = db.Create(UhdmObjectType.Attribute);
            cnameAttr.Parent = tf;
            cnameAttr.SetString("VpiName", "vfe.dpi_cname");
            cnameAttr.SetString("VpiValue", cname);
            tf.AddListRef("Attributes", cnameAttr);
        }

        private void EnsureFunctionSignature(UhdmNode? tf)
        {
            if (tf is not null && pendingFuncSigs.Remove(tf, out var info))
                PreElaborateFunctionSignature(info.Fd, info.Scope, info.Sm);
            else if (tf is not null && pendingDpiSigs.Remove(tf, out var import))
                ElaborateDpiSignature(import.Dpi, import.Scope, tf, import.Sm);
        }

        private void PreElaborateFunctionSignature(FunctionDeclarationSyntax fd, ScopeContext parentScope, SourceManager sm)
        {
            string fname = parentScope.ScopeNode?.ObjectType == UhdmObjectType.ClassDefn &&
                fd.Prototype.Name is ScopedNameSyntax scoped ? ExtractNameText(scoped.Right) : ExtractNameText(fd.Prototype.Name);
            var tf = parentScope.LookupFunction(fname);
            if (tf is null) return;
            pendingFuncSigs.Remove(tf);
            if (preBuiltFnScopes.ContainsKey(tf)) return;
            var fnScope = externalSignatures.TryGetValue(tf, out var declared)
                ? ElaborateSignature(declared.Prototype, fd.Kind == SyntaxKind.FunctionDeclaration, tf, fname, parentScope, declared.Sm)
                : ElaborateSignature(fd.Prototype, fd.Kind == SyntaxKind.FunctionDeclaration, tf, fname, parentScope, sm);
            bool member = tf.Parent?.ObjectType == UhdmObjectType.ClassDefn;
            fnScope.AutomaticLocals = member || fd.Prototype.Lifetime.Kind == TokenKind.AutomaticKeyword ||
                fd.Prototype.Lifetime.IsEmpty && parentScope.AutomaticLocals;
            if (!member) tf.SetBool("VpiAutomatic", fnScope.AutomaticLocals);
            CheckReferenceLifetime(fd, tf, member, parentScope, sm);
            LintImplicitStatic(fd, fnScope.AutomaticLocals, parentScope, sm);
            var implicitFormals = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in fd.Items.Items)
            {
                if (item is PortDeclarationSyntax pd)
                    AddFunctionNonAnsiPorts(pd, fnScope, tf, sm, implicitFormals);
            }
            ApplyFunctionNonAnsiPortRefinements(fd, fnScope, tf, implicitFormals, sm);
            preBuiltFnScopes[tf] = fnScope;
        }

        private void ElaborateFunctionBody(FunctionDeclarationSyntax fd, ScopeContext parentScope, SourceManager sm)
        {
            string fname = parentScope.ScopeNode?.ObjectType==UhdmObjectType.ClassDefn &&
                fd.Prototype.Name is ScopedNameSyntax scoped ? ExtractNameText(scoped.Right) : ExtractNameText(fd.Prototype.Name);
            var tf = IsExportedMethod(fd) ? BindExportedMethod(fd, parentScope, sm, out fname) : parentScope.LookupFunction(fname);
            if (tf is null) return;

            pendingFuncSigs.Remove(tf);
            bool member=tf.Parent?.ObjectType==UhdmObjectType.ClassDefn;
            ScopeContext fnScope;
            bool preBuilt = preBuiltFnScopes.Remove(tf, out var cachedScope);
            var implicitFormals = new HashSet<string>(StringComparer.Ordinal);
            if (preBuilt && cachedScope is not null)
            {
                fnScope = cachedScope;
            }
            else
            {
                // The declaration names the current class's type parameters.
                // Resolve it in that environment but keep the definition's source
                // manager for body statements, which may come from another file.
                fnScope = externalSignatures.TryGetValue(tf,out var declared)
                    ? ElaborateSignature(declared.Prototype,fd.Kind==SyntaxKind.FunctionDeclaration,tf,fname,parentScope,declared.Sm)
                    : ElaborateSignature(fd.Prototype,fd.Kind==SyntaxKind.FunctionDeclaration,tf,fname,parentScope,sm);
                // A static class method has no receiver but still defaults to
                // automatic locals. Only module routines use the lifetime flag
                // on the subroutine itself as a declaration default.
                fnScope.AutomaticLocals=member || fd.Prototype.Lifetime.Kind==TokenKind.AutomaticKeyword ||
                    fd.Prototype.Lifetime.IsEmpty && parentScope.AutomaticLocals;
                if (!member) tf.SetBool("VpiAutomatic",fnScope.AutomaticLocals);
                CheckReferenceLifetime(fd,tf,member,parentScope,sm);
                LintImplicitStatic(fd, fnScope.AutomaticLocals, parentScope, sm);
                foreach (var item in fd.Items.Items)
                    if (item is PortDeclarationSyntax pdPre)
                        AddFunctionNonAnsiPorts(pdPre, fnScope, tf, sm, implicitFormals);
                ApplyFunctionNonAnsiPortRefinements(fd, fnScope, tf, implicitFormals, sm);
            }
            var bodyBlk = db.Create(UhdmObjectType.Begin);
            bodyBlk.Parent = tf;
            SetLoc(bodyBlk, fd, sm);
            foreach (var item in fd.Items.Items)
            {
                if (item is StatementSyntax stPre) PreRegisterNamedBlocks(stPre, fnScope, sm);
                else if (item is PackageImportDeclarationSyntax import) Import(import, fnScope);
            }
            fnScope.DropImports();
            bool arrayStores=false;
            foreach (var item in fd.Items.Items)
            {
                if (item is DataDeclarationSyntax dd)
                {
                    var ti = ResolveDataType(dd.Type, fnScope, tf, sm);
                    foreach (var declared in dd.Declarators.Nodes)
                    {
                        var decl=declared;
                        // Non-ANSI formal type redeclarations (e.g. `input num; real num;`) refine the IoDecl;
                        // do not emit a shadowing local variable for the formal.
                        if (fnScope.Decls.TryGetValue(decl.Name.ValueText, out var existingDecl) &&
                            existingDecl.ObjectType == UhdmObjectType.IoDecl && existingDecl.Parent == tf)
                            continue;
                        if (fd.Kind == SyntaxKind.FunctionDeclaration &&
                            decl.Name.ValueText == fname &&
                            decl.Dimensions.Count == 0 &&
                            !dd.Modifiers.Tokens.Any(q => q.Kind == TokenKind.StaticKeyword) &&
                            tf.GetFieldRef("Return") is { } retVar &&
                            retVar.ObjectType != UhdmObjectType.ArrayVar)
                        {
                            if (decl.Initializer?.Expr is { } retInit)
                            {
                                var assign = db.Create(UhdmObjectType.Assignment);
                                assign.Parent = bodyBlk;
                                SetLoc(assign, decl, sm);
                                assign.SetBool("VpiBlocking", true);
                                assign.SetRef("Lhs", MakeRefObj(fname, retVar, assign));
                                assign.SetRef("Rhs", LowerExpr(retInit, fnScope, assign, sm));
                                bodyBlk.AddListRef("Stmts", assign);
                            }
                            continue;
                        }
                        // An explicitly automatic subroutine supplies the default
                        // lifetime, while a static local overrides that default.
                        bool activation=dd.Modifiers.Tokens.Any(q=>q.Kind==TokenKind.AutomaticKeyword) ||
                            fnScope.AutomaticLocals &&
                            !dd.Modifiers.Tokens.Any(q=>q.Kind==TokenKind.StaticKeyword);
                        bool deferred=arrayStores && activation && decl.Initializer!=null;
                        if (deferred) decl=WithoutInitializer(decl);
                        var local=EmitSignalDecl(fnScope,tf,decl.Name.ValueText,ti,false,decl,false,sm,
                            activationRows:activation,automatic:activation);
                        if (deferred) InitializeByStatement(declared,fnScope,bodyBlk,sm);
                        else if (InitializeArray(local,decl,activation,fnScope,bodyBlk,sm)) arrayStores=true;
                        MarkConstant(local,dd);
                        // Static on the method controls the receiver. A local
                        // has activation lifetime unless declared static.
                        bool sequence=IsSequence(local) && (local.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiStaticArray ||
                            ti.AliasRange!=null && tf.GetFieldRef("Return") is { } ret && sequenceResults.ContainsKey(ret));
                        if (activation && (local.ObjectType!=UhdmObjectType.ArrayVar ||
                            sequence || HasMapDomain(local) || sequenceAxes.ContainsKey(local) ||
                            tf.Parent?.ObjectType==UhdmObjectType.ClassDefn || HasActivationStorage(local,fnScope) ||
                            dd.Modifiers.Tokens.Any(q=>q.Kind==TokenKind.AutomaticKeyword)))
                            local.SetBool("VpiAutomatic",true);
                        else if (!member && local.ObjectType!=UhdmObjectType.ArrayVar &&
                            (dd.Modifiers.Tokens.Any(m=>m.Kind==TokenKind.StaticKeyword) ||
                             fd.Prototype.Lifetime.Kind==TokenKind.StaticKeyword || decl.Initializer!=null))
                        {
                            // Older graphs lack local lifetime metadata. Mark
                            // explicit static storage without changing their ABI.
                            // An initial value of a static subroutine's local is
                            // stored once, not on every call.
                            var storage=db.Create(UhdmObjectType.Attribute);
                            storage.Parent=local;
                            storage.SetString("VpiName","vfe.static_local.1");
                            local.AddListRef("Attributes",storage);
                        }
                        if (local.ObjectType == UhdmObjectType.NamedEvent && decl.Initializer?.Expr is { } evInit)
                        {
                            var assign = db.Create(UhdmObjectType.Assignment);
                            assign.Parent = bodyBlk;
                            SetLoc(assign, decl, sm);
                            assign.SetBool("VpiBlocking", true);
                            assign.SetRef("Lhs", MakeRefObj(local.Name, local, assign));
                            assign.SetRef("Rhs", LowerExpr(evInit, fnScope, assign, sm));
                            bodyBlk.AddListRef("Stmts", assign);
                        }
                    }
                }
                else if (item is TypedefDeclarationSyntax or ParameterDeclarationStatementSyntax)
                    ElaborateLocalDeclaration(item, fnScope, tf, sm);
                else if (item is PackageImportDeclarationSyntax import)
                    Import(import, fnScope, sm);
                else if (item is PortDeclarationSyntax)
                {
                    // Non-ANSI ports were already added in PreElaborateFunctionSignature or above.
                }
                else if (item is StatementSyntax st && LowerStmt(st, fnScope, bodyBlk, sm) is { } lowered)
                {
                    bodyBlk.AddListRef("Stmts", lowered);
                }
            }
            tf.SetRef("Stmt", bodyBlk);
        }

        // Types and parameters declared in a function body or a procedural block.
        private void ElaborateLocalDeclaration(SyntaxNode item, ScopeContext scope, UhdmNode owner, SourceManager sm)
        {
            if (item is TypedefDeclarationSyntax alias)
            {
                // Keep a class alias attached to its canonical typespec.
                var resolved = ResolveAlias(alias, scope, owner, sm);
                if (resolved.Typespec == null || !scope.Typedefs.TryAdd(alias.Name.ValueText, resolved))
                    AddError($"VFE_UNSUPPORTED_BLOCK_TYPEDEF {owner.File}:{owner.LineNo} {alias.Name.ValueText}");
                return;
            }
            if (item is ParameterDeclarationStatementSyntax { Parameter: TypeParameterDeclarationSyntax types })
            {
                foreach (var type in types.Declarators.Nodes)
                    if (type.Assignment?.Type is { } named)
                        scope.Typedefs[type.Name.ValueText] = ResolveDataType(named, scope, owner, sm);
                return;
            }
            if (item is not ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd }) return;
            pd = WithBasicType(pd, scope);
            var explicitTypeInfo = ResolveExplicitParamType(pd.Type, scope);
            (uint? Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
            foreach (var decl in pd.Declarators.Nodes)
            {
                string name = decl.Name.ValueText;
                if (explicitTypeInfo is { PackedDims.Length: >= 1 } eti2)
                    scope.ParamPackedDims[name] = eti2.PackedDims;
                if (EvalConstArrayParam(pd, decl, scope, sm) is { } array)
                {
                    scope.ConstArrays[name] = array;
                    continue;
                }
                if (TryEvalConstFormatParam(pd.Type, decl, scope) is string format)
                {
                    scope.FormatParams[name] = format;
                    if (!HasPackedParamValue(decl, pd.Type, scope)) continue;
                }
                if (decl.Initializer?.Expr is not { } value) continue;
                if (EvalParamText(value, scope, owner, sm) is string text)
                {
                    if (explicitWs != null && IsPackedText(pd.Type, scope, owner, sm))
                    {
                        var packed = CoerceParamBits(null, StringToConstBits(text), explicitWs);
                        scope.Params[name] = packed.ToI64();
                        scope.WideParams[name] = packed;
                    }
                    else
                    {
                        if (pd.Type.Kind == SyntaxKind.StringType) scope.DynamicTextParameters.Add(name);
                        scope.StringParams[name] = text;
                    }
                }
                else if (pd.Type.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType)
                    scope.RealParams[name] = pd.Type.Kind == SyntaxKind.ShortRealType ? (float)RealParameterValue(decl, name, scope, sm) : RealParameterValue(decl, name, scope, sm);
                else if (pd.Type is ImplicitTypeSyntax && explicitWs is null && EvalConstReal(value, scope) is double number)
                    scope.RealParams[name] = number;
                else if (EvalConstStructParam(pd.Type, value, scope) is { } record)
                {
                    scope.Params[name] = record.Full.ToI64();
                    scope.WideParams[name] = record.Full;
                    var type = ResolveDataType(pd.Type, scope, owner, sm);
                    if (UnwrapToStructTypespec(type.Typespec) is not null) scope.DeclTypes[name] = type;
                    foreach (var (member, bits) in record.Fields)
                    {
                        string key = $"{name}.{member}";
                        scope.Params[key] = bits.ToI64();
                        scope.WideParams[key] = bits;
                    }
                }
                else if (EvalParamBits(value, scope, explicitTypeInfo, pd.Type) is ConstBits bits)
                {
                    var typed = CoerceParamBits(value, bits, explicitWs);
                    scope.Params[name] = typed.ToI64();
                    scope.WideParams[name] = typed;
                }
                else if (EvalParamNumber(value, scope, explicitTypeInfo, pd.Type) is long whole)
                {
                    scope.Params[name] = whole;
                    if (explicitWs is (uint width, bool signed))
                        scope.WideParams[name] = ConstBits.FromI64(whole, width, signed);
                }
                else if (TryLowerFourStateParamConst(value, scope, owner, explicitWs, sm, pd.Type, explicitTypeInfo) is { } raw)
                    EmitParameter(scope, owner, pd.Type, decl, name, 0, true, false, sm, null, raw);
                else if (!scope.FormatParams.ContainsKey(name))
                    ReportUnresolvedParameter(decl, name, sm);
            }
        }

        // Parameters of a generate block or a class. Nothing can override them.
        private void ElaborateParameters(ParameterDeclarationSyntax pd, ScopeContext scope, UhdmNode owner, SourceManager sm)
        {
            pd = WithBasicType(pd, scope);
            bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
            var explicitTypeInfo = ResolveExplicitParamType(pd.Type, scope);
            (uint? Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
            foreach (var d in pd.Declarators.Nodes)
            {
                string pname = d.Name.ValueText;
                if (explicitTypeInfo is { PackedDims.Length: >= 1 } eti2)
                    scope.ParamPackedDims[pname] = eti2.PackedDims;
                if (StoreConstant(pd.Type, d, null, null, scope, owner, sm)) continue;
                if (EvalConstArrayParam(pd, d, scope,sm) is { } carr)
                {
                    scope.ConstArrays[pname] = carr;
                    carr.Declared = (pd.Type, d, scope, owner, sm);
                    continue;
                }
                if (TryEvalConstFormatParam(pd.Type, d, scope) is string gfmt)
                {
                    scope.FormatParams[pname] = gfmt;
                    if (!HasPackedParamValue(d, pd.Type, scope)) continue;
                }
                if (pd.Type.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType)
                {
                    double rval = RealParameterValue(d, pname, scope, sm);
                    EmitRealParameter(scope, owner, pd.Type, d, pname, rval, isLocal, false, sm);
                    continue;
                }
                if (d.Initializer?.Expr is { } ie)
                {
                    if (IsUnboundedExpr(ie, scope))
                    {
                        scope.UnboundedParams.Add(pname);
                        ConstBits? cbOpt = explicitWs is (uint ewU, bool esU) ? ConstBits.FromI64(0, ewU, esU)
                            : explicitWs is (null, bool esU2) ? ConstBits.FromI64(0, 32, esU2) : null;
                        EmitParameter(scope, owner, pd.Type, d, pname, 0, isLocal, false, sm, cbOpt);
                        continue;
                    }
                    if (EvalParamText(ie, scope, owner, sm) is string sv) { BindTextParameter(scope,owner,pd.Type,d,sv,isLocal,false,sm,explicitWs); continue; }
                    if (pd.Type is ImplicitTypeSyntax && explicitWs is null && EvalConstReal(ie, scope) is double irv)
                    {
                        EmitRealParameter(scope, owner, pd.Type, d, pname, irv, isLocal, false, sm);
                        continue;
                    }
                    if (explicitWs is not null && EvalConstReal(ie, scope) is double irvInt && double.IsFinite(irvInt))
                    {
                        long riv = (long)Math.Round(irvInt, MidpointRounding.AwayFromZero);
                        var cb = CoerceParamBits(ie, ConstBits.FromI64(riv, 64, true), explicitWs);
                        EmitParameter(scope, owner, pd.Type, d, pname, cb.ToI64(), isLocal, false, sm, cb);
                        continue;
                    }
                    if (EvalConstStructParam(pd.Type, ie, scope) is { } stVal)
                    {
                        EmitParameter(scope, owner, pd.Type, d, pname, stVal.Full.ToI64(), isLocal, false, sm, stVal.Full);
                        foreach (var (fname, fb) in stVal.Fields)
                        {
                            string fk = $"{pname}.{fname}";
                            scope.Params[fk] = fb.ToI64();
                            scope.WideParams[fk] = fb;
                        }
                        continue;
                    }
                    if (EvalParamBits(ie, scope, explicitTypeInfo, pd.Type) is ConstBits bv)
                    {
                        var cb = CoerceParamBits(ie, bv, explicitWs);
                        EmitParameter(scope, owner, pd.Type, d, pname, cb.ToI64(), isLocal, false, sm, cb);
                        continue;
                    }
                }
                long? known = d.Initializer?.Expr is { } ie2 ? EvalParamNumber(ie2, scope, explicitTypeInfo, pd.Type) : null;
                if (known is null && d.Initializer?.Expr is { } wildcard &&
                    TryLowerFourStateParamConst(wildcard, scope, owner, explicitWs, sm, pd.Type, explicitTypeInfo) is { } raw)
                {
                    EmitParameter(scope, owner, pd.Type, d, pname, 0, isLocal, false, sm, null, raw);
                    continue;
                }
                long val = known ?? (d.Initializer?.Expr is null ? 0 : ReportUnresolvedParameter(d, pname, sm));
                ConstBits? fbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(val, ew, es)
                    : explicitWs is (null, bool es2) ? ConstBits.FromI64(val, 32, es2) : null;
                EmitParameter(scope, owner, pd.Type, d, pname, val, isLocal, false, sm, fbOpt);
            }
        }

        private void ElaborateGenerateMember(MemberSyntax mem, ScopeContext scope, UhdmNode gs, SourceManager sm, int depth)
        {
            void ElaborateGenData(DataDeclarationSyntax dd)
            {
                var ti = ResolveDataType(dd.Type, scope, gs, sm);
                bool isWrealNet = IsWrealTypeSyntax(dd.Type);
                foreach (var d in dd.Declarators.Nodes)
                {
                    bool wrealContInit = isWrealNet && d.Dimensions.Count == 0 && d.Initializer?.Expr is not null;
                    var v = EmitSignalDecl(scope, gs, d.Name.ValueText, ti, false, d, false, sm, skipScalarInit: wrealContInit);
                    MarkConstant(v, dd);
                    if (wrealContInit)
                    {
                        var ca = db.Create(UhdmObjectType.ContAssign);
                        ca.Parent = gs;
                        ca.SetBool("VpiNetDeclAssign", true);
                        SetLoc(ca, d.Initializer!.Expr, sm);
                        ca.SetRef("Lhs", MakeRefObj(d.Name.ValueText, v, ca));
                        ca.SetRef("Rhs", LowerExpr(d.Initializer.Expr, scope, ca, sm));
                        gs.AddListRef("Cont_assigns", ca);
                    }
                }
            }

            if (mem is GenerateBlockSyntax gb)
            {
                foreach (var import in gb.Members.Items.OfType<PackageImportDeclarationSyntax>()) Import(import, scope);
                var genClasses = DeclareScopedClasses(gb.Members.Items, scope, gs, sm);
                foreach (var method in gb.Members.Items.OfType<FunctionDeclarationSyntax>())
                    if (method.Prototype.Name is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon } mpath)
                        RegisterExternal(scope.HierPath + "::", mpath, method, sm);
                var genFuncs = new List<FunctionDeclarationSyntax>();
                foreach (var m in gb.Members.Items)
                {
                    if (m is TypedefDeclarationSyntax td)
                    {
                        string tname = td.Name.ValueText;
                        var ti = ResolveAlias(td, scope, gs, sm);
                        if (ti.Typespec is not null)
                        {
                            ti.Typespec.SetString("VpiName", tname);
                            gs.AddListRef("Typespecs", ti.Typespec);
                        }
                        scope.Typedefs[tname] = ti;
                    }
                    else if (m is LetDeclarationSyntax ld)
                    {
                        string lname = ld.Identifier.ValueText;
                        if (lname.Length > 0) scope.LetDecls[lname] = new LetInfo(ld, scope);
                    }
                    else if (m is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd })
                    {
                        ElaborateParameters(pd, scope, gs, sm);
                    }
                    else if (m is DPIImportSyntax dpiImp)
                    {
                        ElaborateDpiImport(dpiImp, scope, gs, scope.HierPath + ".", sm);
                    }
                    else if (m is ParameterDeclarationStatementSyntax { Parameter: TypeParameterDeclarationSyntax tpd })
                    {
                        bool isLocal = tpd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        foreach (var decl in tpd.Declarators.Nodes)
                        {
                            var ti = decl.Assignment?.Type is { } dt ? ResolveDataType(dt, scope, gs, sm) : TypeInfo.Default;
                            EmitTypeParameter(scope, gs, decl, decl.Name.ValueText, ti, isLocal, sm);
                        }
                    }
                    else if (m is FunctionDeclarationSyntax { Prototype.Name: ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon } })
                    {
                        // External class method inside generate block; registered via RegisterExternal above.
                    }
                    else if (m is FunctionDeclarationSyntax fd)
                    {
                        string fname = ExtractNameText(fd.Prototype.Name);
                        if (fname.Length > 0)
                        {
                            scope.FuncDecls[fname] = fd;
                            bool isTask = fd.Kind == SyntaxKind.TaskDeclaration;
                            var tf = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
                            tf.Parent = gs;
                            SetLoc(tf, fd, sm);
                            tf.SetString("VpiName", fname);
                            tf.SetString("VpiFullName", scope.HierPath + "." + fname);
                            gs.AddListRef("Task_funcs", tf);
                            scope.Functions[fname] = tf;
                            genFuncs.Add(fd);
                            // A class of this block can call it before its signature is read below.
                            pendingFuncSigs[tf] = (fd, scope, sm);
                        }
                    }
                }
                if (genClasses.Count != 0) PopulateClasses(scope, genClasses);
                foreach (var fd in genFuncs)
                    EnsureFunctionSignature(scope.Functions[ExtractNameText(fd.Prototype.Name)]);
                foreach (var dpiExp in gb.Members.Items.OfType<DPIExportSyntax>())
                    ApplyDpiExport(dpiExp, scope, sm);
                bool prevGbTracingOff = scope.TracingOff;
                try
                {
                    foreach (var m in gb.Members.Items)
                    {
                        bool gmTracingOff = scope.TracingOff;
                        ScanTracingPragmas(m, ref gmTracingOff);
                        scope.TracingOff = gmTracingOff;
                        if (m is NetDeclarationSyntax nd)
                        {
                            var ti = ResolveDataType(nd.Type, scope, gs, sm);
                            int netType = NetTypeFromToken(nd.NetType.Kind);
                            foreach (var d in nd.Declarators.Nodes)
                            {
                                string n = d.Name.ValueText;
                                var net = EmitSignalDecl(scope, gs, n, ti, isNet: true, d, isPort: false, sm, netType: netType);
                                AttachDriverDelay(net, nd.Delay, scope, sm, true);
                                AttachDriveStrength(net, nd.Strength);
                                if (d.Initializer?.Expr is { } ie)
                                {
                                    var ca = db.Create(UhdmObjectType.ContAssign);
                                    ca.Parent = gs;
                                    ca.SetBool("VpiNetDeclAssign", true);
                                    CopyDriveStrength(net, ca);
                                    ca.SetRef("Lhs", MakeRefObj(n, net, ca));
                                    ca.SetRef("Rhs", NetValue(ie, net, scope, ca, sm));
                                    gs.AddListRef("Cont_assigns", ca);
                                }
                                else if (netType is UhdmVpi.VpiSupply0 or UhdmVpi.VpiSupply1 && d.Dimensions.Count == 0 && ti.FixedRow == null)
                                    EmitSupplyDriver(gs, net, n, ti, nd.NetType.Kind, d, sm);
                            }
                        }
                        else if (m is DataDeclarationSyntax dd)
                            ElaborateGenData(dd);
                    }
                    ElaborateScopeBehavior(gb.Members.Items, scope, gs, sm, depth);
                }
                finally
                {
                    scope.TracingOff = prevGbTracingOff;
                }
            }
            else if (mem is TypedefDeclarationSyntax td)
            {
                string tname = td.Name.ValueText;
                var ti = ResolveAlias(td, scope, gs, sm);
                if (ti.Typespec is not null)
                {
                    ti.Typespec.SetString("VpiName", tname);
                    gs.AddListRef("Typespecs", ti.Typespec);
                }
                scope.Typedefs[tname] = ti;
            }
            else if (mem is LetDeclarationSyntax ld)
            {
                string lname = ld.Identifier.ValueText;
                if (lname.Length > 0) scope.LetDecls[lname] = new LetInfo(ld, scope);
            }
            else if (mem is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd })
            {
                ElaborateParameters(pd, scope, gs, sm);
            }
            else if (mem is ClassDeclarationSyntax clsMem)
            {
                var genClasses = DeclareScopedClasses([clsMem], scope, gs, sm);
                if (genClasses.Count != 0) PopulateClasses(scope, genClasses);
            }
            else if (mem is NetDeclarationSyntax nd)
            {
                var ti = ResolveDataType(nd.Type, scope, gs, sm);
                int netType = NetTypeFromToken(nd.NetType.Kind);
                foreach (var d in nd.Declarators.Nodes)
                {
                    string n = d.Name.ValueText;
                    var net = EmitSignalDecl(scope, gs, n, ti, true, d, false, sm, netType: netType);
                    AttachDriverDelay(net, nd.Delay, scope, sm, true);
                    AttachDriveStrength(net, nd.Strength);
                    if (d.Initializer?.Expr is { } ie)
                    {
                        var ca = db.Create(UhdmObjectType.ContAssign);
                        ca.Parent = gs;
                        ca.SetBool("VpiNetDeclAssign", true);
                        CopyDriveStrength(net, ca);
                        ca.SetRef("Lhs", MakeRefObj(n, net, ca));
                        ca.SetRef("Rhs", NetValue(ie, net, scope, ca, sm));
                        gs.AddListRef("Cont_assigns", ca);
                    }
                    else if (netType is UhdmVpi.VpiSupply0 or UhdmVpi.VpiSupply1 && d.Dimensions.Count == 0 && ti.FixedRow == null)
                        EmitSupplyDriver(gs, net, n, ti, nd.NetType.Kind, d, sm);
                }
            }
            else if (mem is DataDeclarationSyntax dd)
                ElaborateGenData(dd);
            else if (mem is DPIImportSyntax genDpiImp)
            {
                ElaborateDpiImport(genDpiImp, scope, gs, scope.HierPath + ".", sm);
            }
            else if (mem is DPIExportSyntax genDpiExp)
            {
                ApplyDpiExport(genDpiExp, scope, sm);
            }
            else if (mem is FunctionDeclarationSyntax fd)
            {
                string fname = ExtractNameText(fd.Prototype.Name);
                if (fname.Length > 0)
                {
                    scope.FuncDecls[fname] = fd;
                    bool isTask = fd.Kind == SyntaxKind.TaskDeclaration;
                    var tf = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
                    tf.Parent = gs;
                    SetLoc(tf, fd, sm);
                    tf.SetString("VpiName", fname);
                    tf.SetString("VpiFullName", scope.HierPath + "." + fname);
                    gs.AddListRef("Task_funcs", tf);
                    scope.Functions[fname] = tf;
                    PreElaborateFunctionSignature(fd, scope, sm);
                    ElaborateFunctionBody(fd, scope, sm);
                }
            }
            else
            {
                ElaborateScopeBehavior([mem], scope, gs, sm, depth);
            }
        }

        private static string GetGenBlockName(MemberSyntax? mem, string fallback)
        {
            if (mem is GenerateBlockSyntax gb)
            {
                if (gb.BeginName is not null && !gb.BeginName.Name.IsEmpty) return gb.BeginName.Name.ValueText;
                if (gb.Label is not null && !gb.Label.Name.IsEmpty) return gb.Label.Name.ValueText;
            }
            return fallback;
        }

        private void PrepareGenerateDefParams(UhdmNode parentNode, string scopeKey, MemberSyntax? branch,
            ScopeContext child, UhdmNode gs, SourceManager sm)
        {
            if (pendingDefParamsByParent.TryGetValue(parentNode, out var parentDps))
            {
                foreach (var dp in parentDps)
                {
                    if (dp.Path.Length >= 2 && dp.Path[0] == scopeKey)
                    {
                        if (!pendingDefParamsByParent.TryGetValue(gs, out var gsDps))
                            pendingDefParamsByParent[gs] = gsDps = [];
                        gsDps.Add(new PendingDefParam(dp.Path[1..], dp.Expr, dp.SrcScope, dp.SrcSm));
                    }
                }
            }
            if (branch is GenerateBlockSyntax gb && gb.Members.Items.Length > 0)
                RegisterDefParams(gb.Members.Items, child, gs, sm);
            else if (branch is DefParamSyntax dp)
                RegisterDefParams([dp], child, gs, sm);
        }

        // Whether the block declares a name its parent already uses, so that both can only
        // exist when the block keeps a scope of its own.
        private static bool HidesNames(GenerateBlockSyntax gb, ScopeContext parent)
        {
            bool Used(string name) => name.Length > 0 && (parent.Decls.ContainsKey(name) || parent.Params.ContainsKey(name) ||
                parent.Functions.ContainsKey(name) || parent.Typedefs.ContainsKey(name) || parent.ModuleArrays.Contains(name) ||
                parent.ChildScopes.ContainsKey(name));
            return gb.Members.Items.Any(m => m switch
            {
                NetDeclarationSyntax nd => nd.Declarators.Nodes.Any(d => Used(d.Name.ValueText)),
                DataDeclarationSyntax dd => dd.Declarators.Nodes.Any(d => Used(d.Name.ValueText)),
                ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd } => pd.Declarators.Nodes.Any(d => Used(d.Name.ValueText)),
                TypedefDeclarationSyntax td => Used(td.Name.ValueText),
                ClassDeclarationSyntax cd => Used(cd.Name.ValueText),
                FunctionDeclarationSyntax fd => Used(ExtractNameText(fd.Prototype.Name)),
                HierarchyInstantiationSyntax hi => hi.Instances.Nodes.Any(i => i.Decl is { } decl && Used(decl.Name.ValueText)),
                LoopGenerateSyntax lg => Used(GetGenBlockName(lg.Block, string.Empty)),
                IfGenerateSyntax ig => Used(GetGenBlockName(ig.Block, string.Empty)),
                GenerateBlockSyntax inner => Used(GetGenBlockName(inner, string.Empty)) || GetGenBlockName(inner, string.Empty).Length == 0 && HidesNames(inner, parent),
                _ => false,
            });
        }

        private void ElaborateGenerateBlock(GenerateBlockSyntax gb, ScopeContext parent, UhdmNode parentNode,
            string explicitName, long? index, SourceManager sm, int depth)
        {
            string named = explicitName.Length > 0 ? explicitName : GetGenBlockName(gb, string.Empty);
            // A bare, unnamed begin...end only groups its items, as in Verilator: it adds no
            // scope and does not advance the genblk numbering of its parent.
            if (named.Length == 0 && index is null && !HidesNames(gb, parent))
            {
                RegisterDefParams(gb.Members.Items, parent, parentNode, sm);
                ElaborateGenerateMember(gb, parent, parentNode, sm, depth);
                return;
            }
            string bname = named.Length > 0 ? named : "genblk" + (++parent.GenBlockCounter);
            var gsa = db.Create(UhdmObjectType.GenScopeArray);
            gsa.Parent = parentNode;
            SetLoc(gsa, gb, sm);
            gsa.SetString("VpiName", bname);
            gsa.SetString("VpiFullName", parent.HierPath + "." + bname);
            parentNode.AddListRef("Gen_scope_arrays", gsa);

            var gs = db.Create(UhdmObjectType.GenScope);
            gs.Parent = gsa;
            SetLoc(gs, gb, sm);
            gs.SetString("VpiName", bname);
            gs.SetString("VpiFullName", parent.HierPath + "." + bname);
            if (index is long idx) gs.SetRef("VpiIndex", MakeUIntConst(idx));
            gsa.AddListRef("Gen_scopes", gs);

            var child = new ScopeContext { ScopeNode = gs, Parent = parent, HierPath = parent.HierPath + "." + bname, Body = gb.Members.Items };
            parent.ChildScopes[bname]=child;
            PrepareGenerateDefParams(parentNode, bname, gb, child, gs, sm);
            ElaborateGenerateMember(gb, child, gs, sm, depth + 1);
            DeclareRemainingParameters(child, gs, gb.Members.Items, null, sm);
            // Verilator exposes the named loop in a bare, unnamed wrapper.
            // Preserve the actual generated scope. Only add a lookup alias
            // for an otherwise unambiguous single-loop wrapper.
            if (explicitName.Length==0 && GetGenBlockName(gb,"").Length==0 &&
                gb.Members.Items is [LoopGenerateSyntax loop] &&
                GetGenBlockName(loop.Block,"") is {Length:>0} loopName)
            {
                // Repeated loop names remain legal under their distinct
                // genblk paths. In that case there is no short alias.
                parent.WrappedLoops ??= new(StringComparer.Ordinal);
                if (!parent.WrappedLoops.TryAdd(loopName,child))
                    parent.WrappedLoops[loopName]=null;
            }
        }

        // Whether the name of a loop's counter means a variable or net of a module or generate block. Genvars aren't in the tables.
        private static bool CountsVariable(string name, ScopeContext scope)
        {
            if (scope.LookupDecl(name) is null or { ObjectType: UhdmObjectType.Parameter }) return false;
            for (ScopeContext? at = scope; at != null; at = at.Parent)
            {
                if (at.Body?.OfType<GenvarDeclarationSyntax>().Any(list => list.Identifiers.Nodes.Any(id => id.Identifier.ValueText == name)) == true) return false;
                if (at.Decls.ContainsKey(name)) return at.Body != null;
            }
            return false;
        }

        private void ElaborateLoopGenerate(LoopGenerateSyntax lg, ScopeContext parent, UhdmNode parentNode, SourceManager sm, int depth)
        {
            ulong genNum = ++parent.GenBlockCounter;
            string varName = lg.Identifier.ValueText;
            if (lg.Genvar.IsEmpty && CountsVariable(varName, parent))
            {
                GenerateError(lg, $"{varName} is a variable, but a generate loop counts a genvar (IEEE 1800-2023 27.4)", parentNode, sm);
                return;
            }
            if (EvalConst(lg.InitialExpr, parent) is not long initV)
            {
                GenerateError(lg.InitialExpr, "the first value of a generate loop isn't a constant", parentNode, sm);
                return;
            }

            string arrName = GetGenBlockName(lg.Block, "genblk" + genNum);
            var gsa = db.Create(UhdmObjectType.GenScopeArray);
            gsa.Parent = parentNode;
            SetLoc(gsa, lg, sm);
            gsa.SetString("VpiName", arrName);
            gsa.SetString("VpiFullName", parent.HierPath + "." + arrName);
            parentNode.AddListRef("Gen_scope_arrays", gsa);

            parent.ModuleArrays.Add(arrName);
            long cur = initV;
            HashSet<long> used = [];
            while (true)
            {
                var iterScope = new ScopeContext { Parent = parent };
                cur = (int)cur; // A genvar has the size and sign of an integer (IEEE 1800-2023 27.4)
                iterScope.Params[varName] = cur;
                iterScope.WideParams[varName] = ConstBits.FromI64(cur, 32, true);
                if (GenerateCondition(lg.StopExpr, iterScope) is not bool more)
                {
                    GenerateError(lg.StopExpr, "the condition of a generate loop isn't a constant", parentNode, sm);
                    break;
                }
                if (!more) break;
                if (!used.Add(cur))
                {
                    GenerateError(lg, $"the generate loop reaches {varName} = {cur} twice (IEEE 1800-2023 27.4)", parentNode, sm);
                    break;
                }
                if (used.Count > options.MaxGenerateIterations)
                {
                    GenerateError(lg, $"the generate loop runs more than {options.MaxGenerateIterations} times; VFE_GENERATE_LIMIT sets another limit", parentNode, sm);
                    break;
                }

                string scName = $"{arrName}[{cur}]";
                var gs = db.Create(UhdmObjectType.GenScope);
                gs.Parent = gsa;
                SetLoc(gs, (SyntaxNode?)lg.Block ?? lg, sm);
                gs.SetString("VpiName", scName);
                gs.SetString("VpiFullName", parent.HierPath + "." + scName);
                gs.SetBool("VpiArrayMember", true);
                gs.SetRef("VpiIndex", MakeUIntConst(cur));
                gsa.AddListRef("Gen_scopes", gs);

                parent.ChildScopes[scName]=iterScope;
                iterScope.ScopeNode = gs;
                iterScope.HierPath = parent.HierPath + "." + scName;
                iterScope.Body = BlockBody(lg.Block);

                var p = db.Create(UhdmObjectType.Parameter);
                p.Parent = gs;
                SetLoc(p, lg.Identifier, sm);
                p.SetString("VpiName", varName);
                p.SetBool("VpiLocalParam", true);
                var pa = db.Create(UhdmObjectType.ParamAssign);
                pa.Parent = gs;
                SetLoc(pa, lg.Identifier, sm);
                pa.SetRef("Lhs", p);
                pa.SetRef("Rhs", MakeUIntConst(cur, 32, true));
                gs.AddListRef("Param_assigns", pa);
                iterScope.Decls[varName] = p;

                PrepareGenerateDefParams(parentNode, scName, lg.Block, iterScope, gs, sm);
                if (lg.Block is not null)
                {
                    ElaborateGenerateMember(lg.Block, iterScope, gs, sm, depth + 1);
                    if (lg.Block is GenerateBlockSyntax body) DeclareRemainingParameters(iterScope, gs, body.Members.Items, null, sm);
                }

                long? next = lg.IterationExpr switch
                {
                    BinaryExpressionSyntax { Kind: SyntaxKind.AssignmentExpression } b => EvalConst(b.Right, iterScope),
                    BinaryExpressionSyntax { Kind: SyntaxKind.AddAssignmentExpression } b => EvalConst(b.Right, iterScope) is long r ? cur + r : null,
                    BinaryExpressionSyntax { Kind: SyntaxKind.SubtractAssignmentExpression } b => EvalConst(b.Right, iterScope) is long r ? cur - r : null,
                    BinaryExpressionSyntax { Kind: SyntaxKind.MultiplyAssignmentExpression } b => EvalConst(b.Right, iterScope) is long r ? cur * r : null,
                    BinaryExpressionSyntax { Kind: SyntaxKind.DivideAssignmentExpression } b => EvalConst(b.Right, iterScope) is long r && r != 0 ? cur / r : null,
                    BinaryExpressionSyntax { Kind: SyntaxKind.ModAssignmentExpression } b => EvalConst(b.Right, iterScope) is long r && r != 0 ? cur % r : null,
                    BinaryExpressionSyntax { Kind: SyntaxKind.AndAssignmentExpression } b => EvalConst(b.Right, iterScope) is long r ? cur & r : null,
                    BinaryExpressionSyntax { Kind: SyntaxKind.OrAssignmentExpression } b => EvalConst(b.Right, iterScope) is long r ? cur | r : null,
                    BinaryExpressionSyntax { Kind: SyntaxKind.XorAssignmentExpression } b => EvalConst(b.Right, iterScope) is long r ? cur ^ r : null,
                    BinaryExpressionSyntax { Kind: SyntaxKind.LogicalLeftShiftAssignmentExpression or SyntaxKind.ArithmeticLeftShiftAssignmentExpression } b =>
                        EvalConst(b.Right, iterScope) is long r && r >= 0 ? (r >= 64 ? 0L : cur << (int)r) : null,
                    BinaryExpressionSyntax { Kind: SyntaxKind.LogicalRightShiftAssignmentExpression } b =>
                        EvalConst(b.Right, iterScope) is long r && r >= 0 ? (r >= 64 ? 0L : (long)((ulong)cur >> (int)r)) : null,
                    BinaryExpressionSyntax { Kind: SyntaxKind.ArithmeticRightShiftAssignmentExpression } b =>
                        EvalConst(b.Right, iterScope) is long r && r >= 0 ? cur >> (int)Math.Min(r, 63L) : null,
                    { Kind: SyntaxKind.PostincrementExpression or SyntaxKind.UnaryPreincrementExpression } => cur + 1,
                    { Kind: SyntaxKind.PostdecrementExpression or SyntaxKind.UnaryPredecrementExpression } => cur - 1,
                    _ => null,
                };
                if (next is not long nv)
                {
                    GenerateError(lg.IterationExpr, "the next value of a generate loop isn't a constant", parentNode, sm);
                    break;
                }
                cur = nv;
            }
        }

        // Each instance of a module meets the same error again.
        private readonly HashSet<string> generateErrors = new(StringComparer.Ordinal);

        // Leaving the generated part out without a word would change the design.
        private void GenerateError(SyntaxNode at, string why, UhdmNode parentNode, SourceManager sm)
        {
            var place = at.FirstToken() is { } token ? sm.GetLineNumber(token.Location) : 0;
            string message = $"VFE_GENERATE {parentNode.File}:{place} {why}";
            if (generateErrors.Add(message)) AddError(message);
        }

        // The condition of a generate construct: a vector of any width, or a real. An unknown value is false (12.4).
        private bool? GenerateCondition(ExpressionSyntax condition, ScopeContext scope)
        {
            // The 64-bit value of a wider vector lacks its upper bits.
            if (EvalConst(condition, scope) is not (null or 0)) return true;
            if (EvalConstBits(condition, scope, null) is ConstBits bits) return bits.IsNonZero;
            if (EvalConst(condition, scope) is not null) return false;
            if (TryEvalConstRealBool(condition, scope, 0, null, null, out bool truth)) return truth;
            return EvalUnknownBits(() => EvalConstBits(condition, scope, null)) is { } unknown ? unknown.Bin.Contains('1') : EvalConstString(condition, scope) is string text ? text.Length > 0 : null;
        }

        // Whether an item of a case generate has the selected value: text, a real, or bits compared with ===.
        private bool? GenerateItemMatches(ExpressionSyntax selector, ExpressionSyntax item, ScopeContext scope)
        {
            if (EvalConstString(selector, scope) is string text && EvalConstString(item, scope) is string other)
                return text.TrimStart('\0') == other.TrimStart('\0');
            double? real = EvalConstReal(selector, scope), otherReal = EvalConstReal(item, scope);
            if (real is not null || otherReal is not null)
                return (real ?? EvalConst(selector, scope)) is double a && (otherReal ?? EvalConst(item, scope)) is double b ? a == b : null;
            if (EvalConstBits(selector, scope, null) is ConstBits bits && EvalConstBits(item, scope, null) is ConstBits otherBits)
            {
                uint width = Math.Max(bits.Width, otherBits.Width);
                bool signed = bits.IsSigned && otherBits.IsSigned;
                if (EvalConstBits(selector, scope, null, 0, width) is ConstBits wide) bits = wide;
                if (EvalConstBits(item, scope, null, 0, width) is ConstBits otherWide) otherBits = otherWide;
                bits = bits.ResizeWithExt(width, signed, false);
                otherBits = otherBits.ResizeWithExt(width, signed, false);
                for (uint i = 0; i < width; i++)
                    if (bits.GetBit(i) != otherBits.GetBit(i)) return false;
                return true;
            }
            // Digits x and z have to be the same in both.
            if (EvalUnknownBits(() => EvalConstBits(selector, scope, null)) is { } one && EvalUnknownBits(() => EvalConstBits(item, scope, null)) is { } two)
            {
                uint width = (uint)Math.Max(one.Bin.Length, two.Bin.Length);
                bool signed = one.IsSigned && two.IsSigned;
                string? Extended(ExpressionSyntax value) => EvalUnknownBits(() => EvalConstBits(value, scope, null, 0, width)?.ResizeWithExt(width, signed, false))?.Bin;
                return Extended(selector) is { } left && Extended(item) is { } right ? left == right : null;
            }
            if (EvalConst(selector, scope) is long known && EvalConst(item, scope) is long otherKnown) return known == otherKnown;
            return null;
        }

        private void ElaborateIfGenerate(IfGenerateSyntax ig, ScopeContext parent, UhdmNode parentNode, SourceManager sm, int depth, ulong? inheritedGenNum = null)
        {
            ulong genNum = inheritedGenNum ?? ++parent.GenBlockCounter;
            if (GenerateCondition(ig.Condition, parent) is not bool cond)
            {
                GenerateError(ig.Condition, "the condition of a generate block isn't a constant", parentNode, sm);
                return;
            }
            MemberSyntax? branch = cond ? ig.Block : ig.ElseClause?.Clause as MemberSyntax;
            if (branch is null) return;
            if (branch is IfGenerateSyntax nested) { ElaborateIfGenerate(nested, parent, parentNode, sm, depth, genNum); return; }

            string bname = GetGenBlockName(branch, "genblk" + genNum);
            var gsa = db.Create(UhdmObjectType.GenScopeArray);
            gsa.Parent = parentNode;
            SetLoc(gsa, ig, sm);
            gsa.SetString("VpiName", bname);
            gsa.SetString("VpiFullName", parent.HierPath + "." + bname);
            parentNode.AddListRef("Gen_scope_arrays", gsa);

            var gs = db.Create(UhdmObjectType.GenScope);
            gs.Parent = gsa;
            SetLoc(gs, branch, sm);
            gs.SetString("VpiName", bname);
            gs.SetString("VpiFullName", parent.HierPath + "." + bname);
            gsa.AddListRef("Gen_scopes", gs);

            var child = new ScopeContext { ScopeNode = gs, Parent = parent, HierPath = parent.HierPath + "." + bname, Body = BlockBody(branch) };
            parent.ChildScopes[bname]=child;
            PrepareGenerateDefParams(parentNode, bname, branch, child, gs, sm);
            ElaborateGenerateMember(branch, child, gs, sm, depth + 1);
        }

        private void ElaborateCaseGenerate(CaseGenerateSyntax cg, ScopeContext parent, UhdmNode parentNode, SourceManager sm, int depth)
        {
            ulong genNum = ++parent.GenBlockCounter;
            ExpressionSyntax condUnw = cg.Condition;
            while (condUnw is ParenthesizedExpressionSyntax peC) condUnw = peC.Expression;
            MemberSyntax? matched = null, defBranch = null;
            if (condUnw is TypeReferenceSyntax)
            {
                foreach (var item in cg.Items.Items)
                {
                    if (item is DefaultCaseItemSyntax dci) defBranch = dci.Clause as MemberSyntax;
                    else if (item is StandardCaseItemSyntax sci)
                    {
                        foreach (var e in sci.Expressions.Nodes)
                            if (TryCompareTypeRefs(condUnw, e, parent, out bool eq) && eq) { matched = sci.Clause as MemberSyntax; break; }
                        if (matched is not null) break;
                    }
                }
            }
            else
            {
                foreach (var item in cg.Items.Items)
                {
                    if (item is DefaultCaseItemSyntax dci) defBranch = dci.Clause as MemberSyntax;
                    else if (item is StandardCaseItemSyntax sci)
                    {
                        foreach (var e in sci.Expressions.Nodes)
                            if (GenerateItemMatches(cg.Condition, e, parent) is not bool same)
                            {
                                GenerateError(e, "a case generate compares values that aren't constants", parentNode, sm);
                                return;
                            }
                            else if (same) { matched = sci.Clause as MemberSyntax; break; }
                        if (matched is not null) break;
                    }
                }
            }
            var branch = matched ?? defBranch;
            if (branch is null) return;

            string bname = GetGenBlockName(branch, "genblk" + genNum);
            var gsa = db.Create(UhdmObjectType.GenScopeArray);
            gsa.Parent = parentNode;
            SetLoc(gsa, cg, sm);
            gsa.SetString("VpiName", bname);
            gsa.SetString("VpiFullName", parent.HierPath + "." + bname);
            parentNode.AddListRef("Gen_scope_arrays", gsa);

            var gs = db.Create(UhdmObjectType.GenScope);
            gs.Parent = gsa;
            SetLoc(gs, branch, sm);
            gs.SetString("VpiName", bname);
            gs.SetString("VpiFullName", parent.HierPath + "." + bname);
            gsa.AddListRef("Gen_scopes", gs);

            var child = new ScopeContext { ScopeNode = gs, Parent = parent, HierPath = parent.HierPath + "." + bname, Body = BlockBody(branch) };
            parent.ChildScopes[bname]=child;
            PrepareGenerateDefParams(parentNode, bname, branch, child, gs, sm);
            ElaborateGenerateMember(branch, child, gs, sm, depth + 1);
        }

        private static (HierarchyInstantiationSyntax? Hi, HierarchicalInstanceSyntax? Inst) FindHiInstInMembers(
            IReadOnlyList<MemberSyntax> members, string targetName)
        {
            foreach (var mem in members)
            {
                if (mem is HierarchyInstantiationSyntax hi)
                {
                    foreach (var inst in hi.Instances.Nodes)
                        if (inst.Decl?.Name.ValueText == targetName) return (hi, inst);
                }
                else if (mem is GenerateRegionSyntax gr)
                {
                    var r = FindHiInstInMembers(gr.Members.Items, targetName);
                    if (r.Hi is not null) return r;
                }
                else if (mem is GenerateBlockSyntax gb)
                {
                    var r = FindHiInstInMembers(gb.Members.Items, targetName);
                    if (r.Hi is not null) return r;
                }
            }
            return (null, null);
        }

        private List<(string PortName, string IfaceName)> CollectTargetIfacePorts(ModuleDef targetDef)
        {
            var res = new List<(string, string)>();
            if (targetDef.Syntax.Header.Ports is AnsiPortListSyntax apl)
            {
                (string Name,string? View)? currentInterface=null;
                foreach (var pm in apl.Ports.Nodes)
                {
                    // Preserve every logical ordinal, including ordinary ports
                    // between interfaces. Expansion happens later in the child.
                    if (pm is not ImplicitAnsiPortSyntax iap)
                    {
                        currentInterface=null;
                        res.Add((string.Empty,string.Empty));
                        continue;
                    }
                    currentInterface=InterfaceHeader(iap,currentInterface);
                    res.Add((iap.Declarator.Name.ValueText,currentInterface?.Name ?? string.Empty));
                }
            }
            else if (targetDef.Syntax.Header.Ports is NonAnsiPortListSyntax napl)
            {
                var portIfaces = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var mem in targetDef.Syntax.Members.Items)
                {
                    if (mem is PortDeclarationSyntax { Header: InterfacePortHeaderSyntax iph } pd)
                    {
                        string iname = iph.NameOrKeyword.ValueText;
                        if (interfaces.ContainsKey(iname))
                            foreach (var d in pd.Declarators.Nodes) portIfaces[d.Name.ValueText] = iname;
                    }
                    else if (mem is DataDeclarationSyntax dd && ExtractIfaceFromDataType(dd.Type) is { } iname)
                    {
                        foreach (var d in dd.Declarators.Nodes) portIfaces[d.Name.ValueText] = iname;
                    }
                }
                foreach (var np in napl.Ports.Nodes)
                {
                    string pname = np switch
                    {
                        ImplicitNonAnsiPortSyntax { Expr: PortReferenceSyntax pr } => pr.Name.ValueText,
                        ExplicitNonAnsiPortSyntax enap => enap.Name.ValueText,
                        _ => string.Empty,
                    };
                    res.Add((pname,portIfaces.GetValueOrDefault(pname,string.Empty)));
                }
            }
            return res.Any(entry=>entry.Item2.Length!=0) ? res : [];
        }

        private Dictionary<string, (long Val, ConstBits? Bits)> ResolveHiParamMap(
            HierarchyInstantiationSyntax hi, ModuleDef targetDef, ScopeContext evalScope)
        {
            var posVals = new List<(long Val, ConstBits? Bits)>();
            var namedVals = new Dictionary<string, (long Val, ConstBits? Bits)>(StringComparer.Ordinal);
            if (hi.Parameters is not null)
            {
                foreach (var pa in hi.Parameters.Parameters.Nodes)
                {
                    if (pa is OrderedParamAssignmentSyntax oa)
                    {
                        if (EvalConstBits(oa.Expr, evalScope, null, 0) is ConstBits bv) posVals.Add((bv.ToI64(), bv));
                        else if (EvalConst(oa.Expr, evalScope) is long v) posVals.Add((v, null));
                        else posVals.Add((0, null));
                    }
                    else if (pa is NamedParamAssignmentSyntax { Expr: { } e } na)
                    {
                        string pn = na.Name.ValueText;
                        if (EvalConstBits(e, evalScope, null, 0) is ConstBits bv) namedVals[pn] = (bv.ToI64(), bv);
                        else if (EvalConst(e, evalScope) is long v) namedVals[pn] = (v, null);
                    }
                }
            }
            int pidx = 0;
            void FillPd(ParameterDeclarationSyntax pd)
            {
                if (pd.Keyword.Kind == TokenKind.LocalParamKeyword) return;
                foreach (var d in pd.Declarators.Nodes)
                {
                    string pn = d.Name.ValueText;
                    if (!namedVals.ContainsKey(pn) && pidx < posVals.Count) namedVals[pn] = posVals[pidx];
                    pidx++;
                }
            }
            if (targetDef.Syntax.Header.Parameters is not null)
                foreach (var pnode in targetDef.Syntax.Header.Parameters.Declarations.Nodes)
                    if (pnode is ParameterDeclarationSyntax pd) FillPd(pd);
            foreach (var mem in targetDef.Syntax.Members.Items)
                if (mem is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd }) FillPd(pd);
            return namedVals;
        }

        private Dictionary<string, (long Val, ConstBits? Bits)>? ResolveActualIfaceParams(
            ExpressionSyntax actualExpr, string ifaceName, UhdmNode parentNode, string hierPath, ScopeContext scope)
        {
            var parts = new List<string>();
            if (!CollectDottedPartsEval(actualExpr, scope, parts) || parts.Count == 0) return null;
            if (parts.Count >= 2 && interfaces.TryGetValue(ifaceName, out var idef) && InterfaceHasModport(idef, parts[^1]))
                parts.RemoveAt(parts.Count - 1);
            if (parts.Count == 1 && scope.LookupIfaceInstParams(parts[0]) is { } lp) return lp;
            string fullHier = hierPath + "." + string.Join('.', parts);
            if (ifaceInstParamsByHier.TryGetValue(fullHier, out var hp)) return hp;

            string? parentDefName = parentNode.GetFieldString("VpiDefName");
            if (parentDefName is null) return null;
            if (parentDefName.StartsWith("work@", StringComparison.Ordinal)) parentDefName = parentDefName[5..];
            if (!modules.TryGetValue(parentDefName, out var curDef)) return null;
            var curScope = scope;
            for (int i = 0; i < parts.Count; i++)
            {
                string part = parts[i];
                int br = part.IndexOf('[');
                if (br >= 0) part = part[..br];
                var (hi, _) = FindHiInstInMembers(curDef.Syntax.Members.Items, part);
                if (hi is null) return null;
                string subType = hi.Type.ValueText;
                if (i + 1 == parts.Count)
                {
                    if (!interfaces.TryGetValue(subType, out var subIfaceDef)) return null;
                    var ov = ResolveHiParamMap(hi, subIfaceDef, curScope);
                    var iscope = EvalIfaceScopeParams(subIfaceDef, ov);
                    var outP = new Dictionary<string, (long Val, ConstBits? Bits)>(StringComparer.Ordinal);
                    foreach (var (k, v) in iscope.Params)
                    {
                        iscope.WideParams.TryGetValue(k, out var wb);
                        outP[k] = (v, iscope.WideParams.ContainsKey(k) ? wb : null);
                    }
                    return outP;
                }
                if (!modules.TryGetValue(subType, out var nextDef)) return null;
                var nov = ResolveHiParamMap(hi, nextDef, curScope);
                var nextScope = new ScopeContext { Parent = rootScope };
                foreach (var (k, pr) in nov)
                {
                    nextScope.Params[k] = pr.Val;
                    nextScope.WideParams[k] = pr.Bits ?? ConstBits.FromI64(pr.Val, 32, true);
                }
                curDef = nextDef;
                curScope = nextScope;
            }
            return null;
        }

        private void ElaborateInstantiation(HierarchyInstantiationSyntax hi, ScopeContext parent, UhdmNode parentNode, SourceManager sm, int depth)
        {
            string modType = hi.Type.ValueText;
            ModuleDef def;
            bool isIface = false;
            IReadOnlyList<string>? instLiblist = parent.ActiveLiblist;
            string firstInstName = hi.Instances.Nodes.FirstOrDefault()?.Decl?.Name.ValueText ?? modType;
            string firstInstPath = parent.HierPath + "." + firstInstName;
            if (ResolveConfiguredModule(firstInstPath, modType, parent, out var mdef, out var nextLl))
            {
                def = mdef;
                instLiblist = nextLl;
            }
            else if (interfaces.TryGetValue(modType, out var idef))
            {
                def = idef;
                isIface = true;
            }
            else if (checkers.TryGetValue(modType, out var cdef))
            {
                var csm = cdef.Sm;
                ExtractLocalTimeUnits(cdef.Syntax.Members.Items, out var chkLocalTu, out var chkLocalTp);
                var (chkTu, chkTp) = ResolveEffectiveTimeScale(chkLocalTu, chkLocalTp, cdef.CuUnitExp, cdef.CuPrecExp, cdef.DirUnitExp, cdef.DirPrecExp);
                var chkFlat = new List<MemberSyntax>();
                FlattenGenRegions(cdef.Syntax.Members.Items, chkFlat);
                foreach (var instSyn in hi.Instances.Nodes)
                {
                    string instName = instSyn.Decl?.Name.ValueText ?? modType;
                    string cPath = parent.HierPath + "." + instName;
                    var chkInst = db.Create(UhdmObjectType.ModuleInst);
                    chkInst.Parent = parentNode;
                    SetLoc(chkInst, cdef.Syntax, csm);
                    chkInst.SetString("VpiDefName", "work@" + modType);
                    chkInst.SetString("VpiName", instName);
                    chkInst.SetString("VpiFullName", cPath);
                    var chkScope = new ScopeContext { ScopeNode = chkInst, Parent = rootScope, HierPath = cPath };
                    if (chkTu.HasValue || chkTp.HasValue)
                    {
                        chkScope.SetTimescale(chkTu, chkTp);
                        AttachTimeScale(chkInst, chkTu, chkTp, csm, cdef.Syntax);
                    }
                    var chkPorts = new List<(string Name, UhdmNode Port, EqualsAssertionArgClauseSyntax? DefaultValue)>();
                    if (cdef.Syntax.PortList is { } cpl)
                    {
                        long lastDir = UhdmVpi.VpiInput;
                        DataTypeSyntax? lastDt = null;
                        foreach (var portSyn in cpl.Ports.Nodes)
                        {
                            long dir = !portSyn.Direction.IsEmpty ? TokenToVpiDir(portSyn.Direction.Kind) : lastDir;
                            lastDir = dir;
                            bool plainImp = portSyn.Type is ImplicitTypeSyntax imp &&
                                            imp.Dimensions.Items.Length == 0 && imp.Signing.IsEmpty;
                            DataTypeSyntax effDt = (portSyn.Direction.IsEmpty && plainImp && lastDt is not null)
                                ? lastDt
                                : portSyn.Type;
                            lastDt = effDt;
                            var pti = ResolveDataType(effDt, chkScope, chkInst, csm);
                            string pname = portSyn.Name.ValueText;
                            var pdecl = new DeclaratorSyntax(portSyn.Name, portSyn.Dimensions, null);
                            var sig = EmitSignalDecl(chkScope, chkInst, pname, pti, isNet: false, pdecl, isPort: true, csm);
                            var port = db.Create(UhdmObjectType.Port);
                            port.Parent = chkInst;
                            SetLoc(port, portSyn, csm);
                            port.SetString("VpiName", pname);
                            port.SetInt("VpiDirection", dir);
                            port.SetInt("VpiSize", pti.Width);
                            if (pti.Typespec is not null)
                                port.SetRef("Typespec", WrapRefTypespec(pti.Typespec, port));
                            port.SetRef("Low_conn", MakeRefObj(pname, sig, port));
                            chkInst.AddListRef("Ports", port);
                            chkPorts.Add((pname, port, portSyn.DefaultValue));
                        }
                    }
                    var chkFuncs = new List<FunctionDeclarationSyntax>();
                    foreach (var m in chkFlat)
                    {
                        if (m is FunctionDeclarationSyntax fd)
                        {
                            string fname = ExtractNameText(fd.Prototype.Name);
                            bool isTask = fd.Kind == SyntaxKind.TaskDeclaration;
                            var tf = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
                            tf.Parent = chkInst;
                            SetLoc(tf, fd, csm);
                            tf.SetString("VpiName", fname);
                            tf.SetString("VpiFullName", cPath + "." + fname);
                            chkInst.AddListRef("Task_funcs", tf);
                            chkScope.Functions[fname] = tf;
                            chkScope.FuncDecls[fname] = fd;
                            pendingFuncSigs[tf] = (fd, chkScope, csm);
                            chkFuncs.Add(fd);
                        }
                        else if (m is DataDeclarationSyntax dd)
                        {
                            var dti = ResolveDataType(dd.Type, chkScope, chkInst, csm);
                            foreach (var decl in dd.Declarators.Nodes)
                                EmitSignalDecl(chkScope, chkInst, decl.Name.ValueText, dti, false, decl, isPort: false, csm);
                        }
                        else if (m is CheckerDataDeclarationSyntax cdd)
                        {
                            var dti = ResolveDataType(cdd.Data.Type, chkScope, chkInst, csm);
                            foreach (var decl in cdd.Data.Declarators.Nodes)
                                EmitSignalDecl(chkScope, chkInst, decl.Name.ValueText, dti, false, decl, isPort: false, csm);
                        }
                    }
                    var chkWired = new HashSet<string>(StringComparer.Ordinal);
                    var chkExplicitNames = instSyn.Connections.Nodes.OfType<NamedPortConnectionSyntax>()
                        .Select(x => x.Name.ValueText).ToHashSet(StringComparer.Ordinal);
                    int chkOrdIdx = 0;
                    foreach (var conn in instSyn.Connections.Nodes)
                    {
                        if (conn is EmptyPortConnectionSyntax) { chkOrdIdx++; continue; }
                        if (conn is NamedPortConnectionSyntax npc)
                        {
                            string pname = npc.Name.ValueText;
                            var match = chkPorts.FirstOrDefault(p => p.Name == pname);
                            if (match.Port is not null)
                            {
                                match.Port.SetBool("VpiConnByName", true);
                                if (UnwrapPropExpr(npc.Expr) is { } e)
                                    match.Port.SetRef("High_conn", PortValue(e, parent, match.Port, sm));
                                else if (npc.OpenParen.IsEmpty && parent.LookupDecl(pname) is { } d)
                                    match.Port.SetRef("High_conn", MakeRefObj(pname, d, match.Port));
                                chkWired.Add(pname);
                            }
                        }
                        else if (conn is OrderedPortConnectionSyntax opc)
                        {
                            if (chkOrdIdx < chkPorts.Count && UnwrapPropExpr(opc.Expr) is { } e)
                            {
                                var cp = chkPorts[chkOrdIdx];
                                cp.Port.SetRef("High_conn", PortValue(e, parent, cp.Port, sm));
                                chkWired.Add(cp.Name);
                            }
                            chkOrdIdx++;
                        }
                        else if (conn is WildcardPortConnectionSyntax)
                        {
                            foreach (var cp in chkPorts)
                            {
                                if (!chkExplicitNames.Contains(cp.Name) && !chkWired.Contains(cp.Name) &&
                                    parent.LookupDecl(cp.Name) is { } d)
                                {
                                    cp.Port.SetBool("VpiConnByName", true);
                                    cp.Port.SetRef("High_conn", MakeRefObj(cp.Name, d, cp.Port));
                                    chkWired.Add(cp.Name);
                                }
                            }
                        }
                    }
                    foreach (var cp in chkPorts)
                    {
                        if (!chkWired.Contains(cp.Name) && cp.DefaultValue?.Expr is { } de &&
                            UnwrapPropExpr(de) is { } defExpr)
                        {
                            cp.Port.SetRef("High_conn", PortValue(defExpr, chkScope, cp.Port, csm));
                        }
                    }
                    foreach (var fd in chkFuncs)
                        EnsureFunctionSignature(chkScope.Functions.GetValueOrDefault(ExtractNameText(fd.Prototype.Name)));
                    var behavior = chkFlat.OrderBy(m => m is ProceduralBlockSyntax or ContinuousAssignSyntax or NetAliasSyntax).ToArray();
                    ElaborateScopeBehavior(behavior, chkScope, chkInst, csm, depth + 1);
                    parentNode.AddListRef("Modules", chkInst);
                    parent.ChildScopes[instName] = chkScope;
                }
                return;
            }
            else if (udpDefnNodes.TryGetValue(modType, out var udpDefDirect))
            {
                LowerUdpInstances(modType, udpDefDirect, null, hi.Instances, parent, parentNode, sm);
                return;
            }
            else if (TryLoadLibraryDefinition(modType))
            {
                if (!udpDefnNodes.ContainsKey(modType) && udps.ContainsKey(modType) && designNode is not null)
                    ElaborateUdpDefinitions(designNode);
                if (modules.TryGetValue(modType, out mdef))
                {
                    def = mdef;
                }
                else if (interfaces.TryGetValue(modType, out idef))
                {
                    def = idef;
                    isIface = true;
                }
                else if (udpDefnNodes.TryGetValue(modType, out var udpDefLib))
                {
                    LowerUdpInstances(modType, udpDefLib, null, hi.Instances, parent, parentNode, sm);
                    return;
                }
                else
                {
                    if (!knownNonModules.Contains(modType) && !parent.HasChecker(modType))
                        AddError($"unknown module '{modType}'");
                    return;
                }
            }
            else
            {
                if (!knownNonModules.Contains(modType) && !parent.HasChecker(modType))
                    AddError($"unknown module '{modType}'");
                return;
            }

            var namedOverrides = new Dictionary<string, long>(StringComparer.Ordinal);
            var orderedOverrides = new List<long?>();
            var actuals=hi.Parameters==null ? null : new ParameterActuals();
            var namedTypeOverrides = new Dictionary<string, TypeInfo>(StringComparer.Ordinal);
            var orderedTypeOverrides = new List<TypeInfo?>();
            var namedStrOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
            var orderedStrOverrides = new List<string?>();
            var namedBitsOverrides = new Dictionary<string, ConstBits>(StringComparer.Ordinal);
            var orderedBitsOverrides = new List<ConstBits?>();
            var namedRealOverrides = new Dictionary<string, double>(StringComparer.Ordinal);
            var orderedRealOverrides = new List<double?>();
            if (hi.Parameters is not null)
            {
                foreach (var pa in hi.Parameters.Parameters.Nodes)
                {
                    if (pa is NamedParamAssignmentSyntax npa)
                    {
                        string pname = npa.Name.ValueText;
                        if (npa.Expr!=null) actuals!.Named[pname]=npa.Expr;
                        if (EvalConstString(npa.Expr, parent) is string sv)
                            namedStrOverrides[pname] = sv;
                        else if (EvalConstReal(npa.Expr, parent) is double rv)
                            namedRealOverrides[pname] = rv;
                        else if (EvalConstBits(npa.Expr, parent, null, 0) is ConstBits bv)
                        {
                            namedBitsOverrides[pname] = bv;
                            namedOverrides[pname] = bv.ToI64();
                        }
                        else if (EvalConst(npa.Expr, parent) is long nv)
                            namedOverrides[pname] = nv;
                        else if (TryResolveTypeExpr(npa.Expr, parent, parentNode, sm) is TypeInfo ti)
                            namedTypeOverrides[pname] = ti;
                    }
                    else if (pa is OrderedParamAssignmentSyntax opa)
                    {
                        actuals!.Ordered.Add(opa.Expr);
                        if (EvalConstString(opa.Expr, parent) is string sv)
                        {
                            orderedOverrides.Add(0);
                            orderedTypeOverrides.Add(null);
                            orderedStrOverrides.Add(sv);
                            orderedBitsOverrides.Add(null);
                            orderedRealOverrides.Add(null);
                        }
                        else if (EvalConstReal(opa.Expr, parent) is double orv)
                        {
                            orderedOverrides.Add(null);
                            orderedTypeOverrides.Add(null);
                            orderedStrOverrides.Add(null);
                            orderedBitsOverrides.Add(null);
                            orderedRealOverrides.Add(orv);
                        }
                        else if (EvalConstBits(opa.Expr, parent, null, 0) is ConstBits bv)
                        {
                            orderedOverrides.Add(bv.ToI64());
                            orderedTypeOverrides.Add(null);
                            orderedStrOverrides.Add(null);
                            orderedBitsOverrides.Add(bv);
                            orderedRealOverrides.Add(null);
                        }
                        else if (EvalConst(opa.Expr, parent) is long ov)
                        {
                            orderedOverrides.Add(ov);
                            orderedTypeOverrides.Add(null);
                            orderedStrOverrides.Add(null);
                            orderedBitsOverrides.Add(null);
                            orderedRealOverrides.Add(null);
                        }
                        else if (TryResolveTypeExpr(opa.Expr, parent, parentNode, sm) is TypeInfo ti)
                        {
                            orderedOverrides.Add(0);
                            orderedTypeOverrides.Add(ti);
                            orderedStrOverrides.Add(null);
                            orderedBitsOverrides.Add(null);
                            orderedRealOverrides.Add(null);
                        }
                        else
                        {
                            // A deferred array occupies one slot in all five
                            // projections, including when scalars follow it.
                            orderedOverrides.Add(null);
                            orderedTypeOverrides.Add(null);
                            orderedStrOverrides.Add(null);
                            orderedBitsOverrides.Add(null);
                            orderedRealOverrides.Add(null);
                        }
                    }
                }
            }

            var targetIfacePorts = !isIface ? CollectTargetIfacePorts(def) : [];

            foreach (var instSyn in hi.Instances.Nodes)
            {
                string instName = instSyn.Decl?.Name.ValueText ?? modType;
                Dictionary<string, Dictionary<string, (long Val, ConstBits? Bits)>>? ifacePortParamOv = null;
                Dictionary<string,InterfaceBinding>? bindings = null;
                Dictionary<string,InterfaceBinding>? unrestrictedBindings = null;
                if (instSyn.Decl is not null && EvalUnpackedDimIndices(instSyn.Decl.Dimensions, parent, parentNode, instName) is { } arrIndices)
                {
                    if (isIface)
                    {
                        // A whole interface array carries common parameters. A
                        // module array only contributes indexed lexical scopes.
                        parent.IfaceArrays[instName] = (modType, arrIndices);
                        parent.IfaceBindings[instName]=new InterfaceBinding(modType,new Dictionary<string,UhdmNode>());
                    }
                    else
                    {
                        parent.ModuleArrays.Add(instName);
                    }
                    for (int position=0;position<arrIndices.Suffixes.Length;position++)
                    {
                        string suffix=arrIndices.Suffixes[position];
                        string elemName = instName+suffix;
                        string ePath = parent.HierPath + "." + elemName;
                        BindInterfacePorts(position,arrIndices.Suffixes.Length);
                        var subMod = ElaborateModule(def, elemName, ePath, isTop: false, parentNode,
                            namedOverrides, orderedOverrides, depth + 1, namedTypeOverrides, orderedTypeOverrides,
                            namedStrOverrides, orderedStrOverrides, namedBitsOverrides, orderedBitsOverrides,
                            ifacePortParamOv, parent, bindings, actuals,
                            namedRealOverrides: namedRealOverrides, orderedRealOverrides: orderedRealOverrides);
                        if (subMod is not null)
                        {
                            PublishExportedMethods(subMod);
                            parentNode.AddListRef("Modules",subMod);
                            ConnectInstancePorts(instSyn,subMod,parent,sm,position,arrIndices.Suffixes.Length);
                        }
                        if (isIface && position==0 && parent.IfaceInstParams.TryGetValue(elemName,out var values))
                            parent.IfaceInstParams[instName]=values;
                    }
                    continue;
                }

                BindInterfacePorts(0,0);
                string childPath = parent.HierPath + "." + instName;
                IReadOnlyDictionary<string, long> effNamedOv = namedOverrides;
                IReadOnlyDictionary<string, ConstBits>? effNamedBitsOv = namedBitsOverrides;
                IReadOnlyDictionary<string, string>? effNamedStrOv = namedStrOverrides;
                IReadOnlyDictionary<string, double>? effNamedRealOv = namedRealOverrides;
                List<PendingDefParam>? childDefParams = null;
                if (pendingDefParamsByParent.TryGetValue(parentNode, out var parentDps))
                {
                    Dictionary<string, long>? modNum = null;
                    Dictionary<string, ConstBits>? modBits = null;
                    Dictionary<string, string>? modStr = null;
                    Dictionary<string, double>? modReal = null;
                    foreach (var dp in parentDps)
                    {
                        if (dp.Path.Length < 2 || dp.Path[0] != instName) continue;
                        if (dp.Path.Length == 2)
                        {
                            string pName = dp.Path[1];
                            if (EvalConstString(dp.Expr, dp.SrcScope) is string dsv)
                            {
                                modStr ??= namedStrOverrides != null ? new(namedStrOverrides, StringComparer.Ordinal) : new(StringComparer.Ordinal);
                                modStr[pName] = dsv;
                            }
                            else if (EvalConstReal(dp.Expr, dp.SrcScope) is double drv)
                            {
                                modReal ??= new(namedRealOverrides, StringComparer.Ordinal);
                                modReal[pName] = drv;
                            }
                            else if (EvalConstBits(dp.Expr, dp.SrcScope, null, 0) is ConstBits dcb)
                            {
                                modBits ??= namedBitsOverrides != null ? new(namedBitsOverrides, StringComparer.Ordinal) : new(StringComparer.Ordinal);
                                modBits[pName] = dcb;
                                modNum ??= new(namedOverrides, StringComparer.Ordinal);
                                modNum[pName] = dcb.ToI64();
                            }
                            else if (EvalConst(dp.Expr, dp.SrcScope) is long dv)
                            {
                                modNum ??= new(namedOverrides, StringComparer.Ordinal);
                                modNum[pName] = dv;
                            }
                            else
                            {
                                var location = dp.Expr.FirstToken()?.Location ?? default;
                                AddError($"VFE_UNRESOLVED_PARAMETER {dp.SrcSm.GetFileName(location)}:{dp.SrcSm.GetLineNumber(location)} cannot evaluate the value given to {pName}");
                            }
                        }
                        else
                        {
                            childDefParams ??= [];
                            childDefParams.Add(new PendingDefParam(dp.Path[1..], dp.Expr, dp.SrcScope, dp.SrcSm));
                        }
                    }
                    if (modNum != null) effNamedOv = modNum;
                    if (modBits != null) effNamedBitsOv = modBits;
                    if (modStr != null) effNamedStrOv = modStr;
                    if (modReal != null) effNamedRealOv = modReal;
                }
                var childDef = def;
                var childLiblist = instLiblist;
                if (!isIface && ResolveConfiguredModule(childPath, modType, parent, out var perInstDef, out var perInstLl))
                {
                    childDef = perInstDef;
                    childLiblist = perInstLl;
                }
                var child = ElaborateModule(childDef, instName, childPath, isTop: false, parentNode,
                    effNamedOv, orderedOverrides, depth + 1, namedTypeOverrides, orderedTypeOverrides,
                    effNamedStrOv, orderedStrOverrides, effNamedBitsOv, orderedBitsOverrides,
                    ifacePortParamOv, parent, bindings, actuals, childDefParams,
                    effNamedRealOv, orderedRealOverrides, childLiblist);
                if (child is null) continue;
                PublishExportedMethods(child);
                parentNode.AddListRef("Modules", child);

                ConnectInstancePorts(instSyn,child,parent,sm,0,0);

                // Count is zero unless this declares an array of instances. Each element
                // of an array specializes its own interface ports.
                void BindInterfacePorts(int position,int count)
                {
                    ifacePortParamOv=null;
                    bindings=null;
                    unrestrictedBindings=null;
                    if (targetIfacePorts.Count==0) return;
                    // Specialize before the child expands its ports. The same definition
                    // may be instantiated with unrelated interfaces in adjacent siblings.
                    void BindPort(string port, string type, PropertyExprSyntax? expression)
                    {
                        if (type.Length==0) return;
                        var inner=expression==null ? null : UnwrapPropExpr(expression);
                        var parts=new List<string>();
                        // A view has its array's common interface parameters.
                        // WireInterfacePortConn validates the selected shape
                        // once the formal has been specialized.
                        var view=InterfaceView(inner,parent);
                        if (count>0 && !HasArrayPort(def,port) &&
                            InterfaceLane(inner,port,view,parent,position,count) is { } lane) parts.Add(lane);
                        else if (view!=null) parts.Add(view.Identifier.ValueText);
                        else if (inner==null) parts.Add(port);
                        else if (!CollectDottedPartsEval(inner,parent,parts)) return;
                        var concrete=parent.LookupBinding(string.Join('.',parts));
                        InterfaceBinding? rootUnrestricted = concrete;
                        // A qualified actual can narrow the interface even if the
                        // formal itself is unqualified. Apply both restrictions.
                        if (concrete==null && parts.Count==2 && parent.LookupBinding(parts[0]) is { } root &&
                            interfaces.TryGetValue(root.Type,out var definition) && InterfaceHasModport(definition,parts[1]))
                        {
                            concrete=root.Restrict(definition,parts[1]);
                            rootUnrestricted = root;
                        }
                        if (concrete!=null)
                        {
                            if (type!="interface" && type!=concrete.Type)
                            {
                                AddError($"VFE_INTERFACE_TYPE {parentNode.File}:{parentNode.LineNo} {port} expects {type}, got {concrete.Type}");
                                return;
                            }
                            type=concrete.Type;
                            bindings ??= new(StringComparer.Ordinal);
                            unrestrictedBindings ??= new(StringComparer.Ordinal);
                            // Use declaration positions, including slices and
                            // forwarded formals with different source bounds.
                            if (parts.Count==1 && parent.LookupIfaceArray(parts[0]) is { } array)
                            {
                                var shape=view==null ? array.Shape : SelectInterfaceView(view,array.Shape,parent);
                                if (shape!=null)
                                {
                                    var elements=new List<ScopeContext>(shape.Suffixes.Length);
                                    foreach (var suffix in shape.Suffixes)
                                        if (parent.LookupBinding(parts[0]+suffix)?.Instance is { } element)
                                            elements.Add(element);
                                    if (elements.Count==shape.Suffixes.Length)
                                        concrete=concrete with { Elements=elements };
                                }
                            }
                            bindings[port]=concrete;
                            if (rootUnrestricted != null) unrestrictedBindings[port] = rootUnrestricted;
                        }
                        var values=view!=null ? parent.LookupIfaceInstParams(view.Identifier.ValueText) :
                            inner==null ? parent.LookupIfaceInstParams(port) :
                            ResolveActualIfaceParams(inner,type,parentNode,parent.HierPath,parent);
                        if (values==null) return;
                        ifacePortParamOv ??= new(StringComparer.Ordinal);
                        ifacePortParamOv[port]=values;
                    }

                    var byPort = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var (pn, itype) in targetIfacePorts)
                        if (itype.Length!=0) byPort[pn] = itype;
                    int ordinal=0;
                    foreach (var conn in instSyn.Connections.Nodes)
                    {
                        if (conn is NamedPortConnectionSyntax npc && byPort.Remove(npc.Name.ValueText,out var itype))
                            BindPort(npc.Name.ValueText,itype,npc.Expr);
                        else if (conn is OrderedPortConnectionSyntax opc && ordinal<targetIfacePorts.Count)
                        {
                            var (port,type)=targetIfacePorts[ordinal];
                            BindPort(port,type,opc.Expr);
                        }
                        ordinal++;
                    }
                    if (instSyn.Connections.Nodes.Any(c=>c is WildcardPortConnectionSyntax))
                        foreach (var (name,type) in byPort) BindPort(name,type,null);
                }

                void PublishExportedMethods(UhdmNode child)
                {
                    if (unrestrictedBindings == null) return;
                    foreach (var routine in child.GetFieldList("Task_funcs"))
                    {
                        if (routine.ObjectType is not (UhdmObjectType.Task or UhdmObjectType.Function)) continue;
                        int dot = routine.Name.IndexOf('.');
                        if (dot <= 0) continue;
                        string portName = routine.Name[..dot];
                        string methName = routine.Name[(dot + 1)..];
                        if (unrestrictedBindings.TryGetValue(portName, out var ub) &&
                            ub.Methods is Dictionary<string, UhdmNode> mutableMethods &&
                            !mutableMethods.ContainsKey(methName))
                            mutableMethods[methName] = routine;
                    }
                }
            }
        }

        private void ConnectInstancePorts(HierarchicalInstanceSyntax instSyn,UhdmNode child,
            ScopeContext parent,SourceManager sm,int position,int count)
        {
            var childPorts = child.Many(UhdmVpi.VpiPort);
            var childPortMap = new Dictionary<string, UhdmNode>(StringComparer.Ordinal);
            foreach (var p in childPorts) childPortMap[p.Name] = p;
            ifacePorts.TryGetValue(child, out var subIfacePorts);
            logicalPorts.TryGetValue(child, out var subLogicalPorts);
            var connected = new Dictionary<UhdmNode, ExpressionSyntax>(ReferenceEqualityComparer.Instance);
            void Connect(UhdmNode port, ExpressionSyntax value)
            {
                connected[port] = value;
                port.SetRef("High_conn", PortValue(value, parent, port, sm));
            }

            // Explicit opens such as .clk() take priority over .* in
            // either order. An empty positional slot also consumes a port.
            var explicitNames=instSyn.Connections.Nodes.OfType<NamedPortConnectionSyntax>()
                .Select(x=>x.Name.ValueText).ToHashSet(StringComparer.Ordinal);
            int ordIdx = 0;
            foreach (var conn in instSyn.Connections.Nodes)
            {
                if (conn is EmptyPortConnectionSyntax) { ++ordIdx; continue; }
                if (conn is NamedPortConnectionSyntax npc)
                {
                    string pname = npc.Name.ValueText;
                    if (subIfacePorts is not null && subIfacePorts.TryGetValue(pname, out var ifEntry))
                    {
                        WireInterfacePortConn(ifEntry, npc.Expr, pname, parent, sm, position, count);
                    }
                    else if (childPortMap.TryGetValue(pname, out var port))
                    {
                        port.SetBool("VpiConnByName", true);
                        if (UnwrapPropExpr(npc.Expr) is { } e) Connect(port, e);
                        else if (npc.OpenParen.IsEmpty && parent.LookupDecl(pname) is { } d)
                            port.SetRef("High_conn", MakeRefObj(pname, d, port));
                    }
                }
                else if (conn is OrderedPortConnectionSyntax opc)
                {
                    if (subLogicalPorts is not null)
                    {
                        if (ordIdx < subLogicalPorts.Count)
                        {
                            var lp = subLogicalPorts[ordIdx];
                            if (lp.ScalarPort is { } sp)
                            {
                                if (UnwrapPropExpr(opc.Expr) is { } e) Connect(sp, e);
                            }
                            else if (lp.InterfaceName is { } ifName && subIfacePorts is not null && subIfacePorts.TryGetValue(ifName, out var ifEntry))
                            {
                                WireInterfacePortConn(ifEntry, opc.Expr, ifName, parent, sm, position, count);
                            }
                        }
                    }
                    else if (ordIdx < childPorts.Count && UnwrapPropExpr(opc.Expr) is { } e)
                    {
                        Connect(childPorts[ordIdx], e);
                    }
                    ordIdx++;
                }
                else if (conn is WildcardPortConnectionSyntax)
                {
                    if (subIfacePorts is not null)
                    {
                        foreach (var (pname, ifEntry) in subIfacePorts)
                        {
                            if (!explicitNames.Contains(pname) && ifEntry.Expanded.All(mp => mp.Port.One(UhdmVpi.VpiHighConn) is null))
                                WireInterfacePortConn(ifEntry, null, pname, parent, sm, position, count);
                        }
                    }
                    foreach (var p2 in childPorts)
                    {
                        if (!explicitNames.Contains(p2.Name) && p2.One(UhdmVpi.VpiHighConn) is null && parent.LookupDecl(p2.Name) is { } d)
                        {
                            p2.SetBool("VpiConnByName", true);
                            p2.SetRef("High_conn", MakeRefObj(p2.Name, d, p2));
                        }
                    }
                }
            }

            var interfaceMembers=new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance);
            if (count>1 && subIfacePorts is not null)
                foreach (var entry in subIfacePorts.Values) interfaceMembers.UnionWith(entry.Expanded.Select(x=>x.Port));
            foreach (var p2 in childPorts)
            {
                // Interface members were already wired to their own element.
                if (count>1 && !interfaceMembers.Contains(p2) && p2.GetFieldRef("High_conn") is { } actual)
                    BindInstanceLane(p2,actual,connected.GetValueOrDefault(p2),parent,position,count,sm);
                if (p2.One(UhdmVpi.VpiHighConn) is null && portDefaults.TryGetValue(p2, out var defInfo))
                {
                    p2.SetRef("High_conn", PortValue(defInfo.Expr, parent, p2, defInfo.Sm));
                }
                else if (p2.One(UhdmVpi.VpiHighConn) is null &&
                    p2.GetFieldInt("VpiDirection") == UhdmVpi.VpiInput &&
                    unconnectedDriveByInst.TryGetValue(child, out var ud) &&
                    ud is TokenKind.Pull0Keyword or TokenKind.Pull1Keyword)
                {
                    uint pw = (uint)Math.Max(1L, p2.GetFieldInt("VpiSize"));
                    var pullBits = ud == TokenKind.Pull1Keyword ? ConstBits.Ones(pw, false) : ConstBits.Zero(pw, false);
                    var pullConst = MakeBitsConst(in pullBits);
                    pullConst.Parent = p2;
                    p2.SetRef("High_conn", pullConst);
                }
            }
        }

        // The first array element takes the leftmost packed lane, even
        // for ascending ranges or nonzero bounds. Equal-width inputs are
        // broadcast. Output slices must remain writable in the parent.
        private void BindInstanceLane(UhdmNode port,UhdmNode actual,ExpressionSyntax? value,ScopeContext parent,int position,int count,SourceManager sm)
        {
            long width=port.GetFieldInt("VpiSize");
            long direction=port.GetFieldInt("VpiDirection");
            void Reject(string reason)
            {
                // Each array uses the same actual and port shape.
                if (position==0) AddError($"VFE_INSTANCE_PORT_WIDTH {port.File}:{port.LineNo} {port.Name}: {reason}");
            }
            if (actual.ObjectType==UhdmObjectType.Constant && direction==UhdmVpi.VpiInput &&
                width>0 && actual.GetFieldInt("VpiSize")==width) return;
            if (actual.ObjectType!=UhdmObjectType.RefObj && value is not null && NextUnpackedAxis(value,parent) is { } row)
            {
                // A row of an array, or an array in a structure, hands one element to each instance.
                var element=ElementSyntax(value,row.Left,row.Right);
                if (Math.Abs(row.Left-row.Right)+1!=count || NextUnpackedAxis(element,parent) is not null || PackedBits(element,parent,sm)!=width)
                {
                    Reject($"expected {count} unpacked elements of {width} bits");
                    return;
                }
                port.SetRef("High_conn",PortValue(element,parent,port,sm));
                return;
            }
            if (actual.ObjectType is UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect &&
                parent.LookupArrayDims(actual.Name) is {Dims.Length:1} words)
            {
                // A slice of an unpacked array hands one whole element to each instance.
                var bounds=words.Dims[0];
                if (parent.LookupDecl(actual.Name) is not { } storage ||
                    parent.LookupDeclType(actual.Name) is not {AliasKind:null} word || word.Width!=width ||
                    direction is not (UhdmVpi.VpiInput or UhdmVpi.VpiOutput) ||
                    !SelectedRange(actual,bounds.Left,bounds.Right,out long from,out long to) || Math.Abs(to-from)+1!=count)
                {
                    Reject($"expected a constant slice of {count} unpacked elements of {width} bits, in declaration order");
                    return;
                }
                ConnectElement(storage,from+(from<=to ? position : -position));
                return;
            }
            if (actual.ObjectType is UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect ||
                actual.ObjectType==UhdmObjectType.Operation && actual.GetFieldInt("VpiOpType")==UhdmVpi.VpiConcatOp)
            {
                if (width>0 && direction is (UhdmVpi.VpiInput or UhdmVpi.VpiOutput) &&
                    BindSelectedLane(port,actual,parent,position,count,width,direction==UhdmVpi.VpiInput)) return;
                if (direction!=UhdmVpi.VpiInput || actual.ObjectType==UhdmObjectType.PartSelect && parent.LookupDecl(actual.Name) is not null &&
                    parent.LookupArrayDims(actual.Name) is null && !PackedPortRange(actual,parent,out _,out _))
                {
                    Reject("expected constant, in-range packed slices aligned to whole instance ports");
                    return;
                }
            }
            if (actual.ObjectType!=UhdmObjectType.RefObj && direction==UhdmVpi.VpiInput && width>0 && value is not null)
            {
                // The value of an expression is divided like a vector: the last instance gets its lowest bits.
                long bits=actual.ObjectType==UhdmObjectType.Constant ? actual.GetFieldInt("VpiSize") : PackedBits(value,parent,sm) ?? 0;
                if (bits==width) return;
                if (bits!=(Int128)width*count)
                {
                    Reject($"expected a {width}-bit broadcast input or {count} packed lanes of {width} bits, got {bits} bits");
                    return;
                }
                var lane=db.Create(UhdmObjectType.Operation);
                lane.Parent=port;
                lane.File=port.File;
                lane.LineNo=port.LineNo;
                lane.SetInt("VpiOpType",UhdmVpi.VpiRShiftOp);
                // Braces keep the width of the expression away from the width of the port.
                var whole=db.Create(UhdmObjectType.Operation);
                whole.Parent=lane;
                whole.SetInt("VpiOpType",UhdmVpi.VpiConcatOp);
                actual.Parent=whole;
                whole.AddListRef("Operands",actual);
                lane.AddListRef("Operands",whole);
                var distance=MakeUIntConst(width*(count-1-position));
                distance.Parent=lane;
                lane.AddListRef("Operands",distance);
                port.SetRef("High_conn",lane);
                return;
            }
            if (direction==UhdmVpi.VpiOutput && value is not null && width>0 && ResolveMemberTypespec(StripParens(value),parent) is not null &&
                PackedBits(value,parent,sm)==(Int128)width*count && (ResolveExprPackedDims(StripParens(value),parent) ?? [(width*count-1,0)]) is [var extent])
            {
                // A member of a structure is driven in parts.
                long turn=extent.Left<=extent.Right ? 1 : -1,left=extent.Left+turn*width*position;
                port.SetRef("High_conn",PortValue(Selected(value,at=>new RangeSelectSyntax(SyntaxKind.SimpleRangeSelect,MakeInteger(left,at),
                    MakeToken(TokenKind.Colon,":",at),MakeInteger(left+turn*(width-1),at))),parent,port,sm));
                return;
            }
            if (actual.ObjectType!=UhdmObjectType.RefObj ||
                actual.GetFieldRef("Actual_group") is not { } decl ||
                parent.LookupDeclType(actual.Name) is not { } shape || shape.AliasKind!=null || width<=0 ||
                direction is not (UhdmVpi.VpiInput or UhdmVpi.VpiOutput))
            {
                Reject("expected a packed signal or a matching input literal");
                return;
            }
            // A port that is an array itself takes one element of the first dimension, or the whole array if the shapes match.
            if (port.One(UhdmVpi.VpiLowConn)?.GetFieldRef("Actual_group") is { } formal && arrayShapes.TryGetValue(formal,out var rows))
            {
                long[] inner=[.. rows.Shape.Dims.Select(axis=>axis.Length)];
                long[] outer=[.. (parent.LookupArrayDims(actual.Name)?.Dims ?? []).Select(axis=>axis.Length)];
                if (shape.Width==width && direction==UhdmVpi.VpiInput && outer.SequenceEqual(inner)) return;
                if (shape.Width!=width || !IsFixedArray(decl) || !outer.SequenceEqual([count,.. inner]))
                {
                    Reject($"expected an array of {count} by {string.Join(" by ",inner)} elements of {width} bits");
                    return;
                }
                var lead=parent.LookupArrayDims(actual.Name)!.Value.Dims[0];
                port.SetRef("High_conn",PortValue(ElementSyntax(value ?? new IdentifierNameSyntax(MakeToken(TokenKind.Identifier,actual.Name,default)),
                    lead.Left,lead.Right),parent,port,sm));
                return;
            }
            // A single unpacked dimension denotes one whole word per
            // instance. Use the bus's declared indices, never storage offsets.
            if (parent.LookupArrayDims(actual.Name) is { } array)
            {
                if (array.Dims.Length!=1 || array.TotalDepth!=count || shape.Width!=width)
                {
                    Reject($"expected {count} unpacked elements of {width} bits");
                    return;
                }
                var axis=array.Dims[0];
                ConnectElement(decl,axis.Left+(axis.Left<=axis.Right ? position : -position));
                return;
            }
            if (decl.ObjectType==UhdmObjectType.ArrayVar)
            {
                Reject("expected a fixed unpacked array");
                return;
            }
            if (shape.Width==width && direction==UhdmVpi.VpiInput) return;
            if ((Int128)width*count!=shape.Width)
            {
                Reject($"expected a {width}-bit broadcast input or {count} packed lanes of {width} bits, got {shape.Width} bits");
                return;
            }
            bool plain=shape.HasExplicitRange && shape.PackedDims is not {Length:>1};
            long first=plain ? shape.Left : shape.Width-1;
            long step=plain && shape.Left<shape.Right ? 1 : -1;
            SetPackedLane(port,actual,first,step,width,position);

            // The element of an array for this instance: the first instance gets the leftmost one.
            ExpressionSyntax ElementSyntax(ExpressionSyntax array,long left,long right) => Selected(array,at=>
                new BitSelectSyntax(MakeInteger(left+(left<=right ? position : -position),at)));

            ExpressionSyntax Selected(ExpressionSyntax whole,Func<SourceLocation,SelectorSyntax> selector)
            {
                whole=StripParens(whole)!;
                var location=whole.FirstToken()?.Location ?? default;
                var select=new ElementSelectSyntax(MakeToken(TokenKind.OpenBracket,"[",location),selector(location),
                    MakeToken(TokenKind.CloseBracket,"]",location));
                return whole switch
                {
                    IdentifierNameSyntax name => new IdentifierSelectNameSyntax(name.Identifier,new SyntaxList<ElementSelectSyntax>([select])),
                    IdentifierSelectNameSyntax part => new IdentifierSelectNameSyntax(part.Identifier,new SyntaxList<ElementSelectSyntax>([.. part.Selectors.Items,select])),
                    _ => new ElementSelectExpressionSyntax(whole,select),
                };
            }

            void ConnectElement(UhdmNode array,long index)
            {
                var element=db.Create(UhdmObjectType.BitSelect);
                element.Parent=port;
                element.SetString("VpiName",actual.Name);
                element.SetRef("Actual_group",array);
                var subscript=MakeUIntConst(index,isSigned:index<0);
                subscript.Parent=element;
                element.SetRef("VpiIndex",subscript);
                port.SetRef("High_conn",element);
            }
        }

        // The bounds of the dimension that a further select of the value takes, if the value is an unpacked array.
        private (long Left,long Right)? NextUnpackedAxis(ExpressionSyntax value,ScopeContext scope)
        {
            int selects=0;
            var array=StripParens(value);
            for (; array is ElementSelectExpressionSyntax {Select.Selector: BitSelectSyntax} element; array=StripParens(element.Left)) selects++;
            string? name=(array as IdentifierNameSyntax)?.Identifier.ValueText;
            if (array is IdentifierSelectNameSyntax variable)
            {
                if (variable.Selectors.Items.Any(select=>select.Selector is not BitSelectSyntax)) return null;
                selects+=variable.Selectors.Items.Count();
                name=variable.Identifier.ValueText;
            }
            if (name is not null)
                return scope.LookupArrayDims(name) is { } shape && shape.Dims.Length>selects ? (shape.Dims[selects].Left,shape.Dims[selects].Right) : null;
            return ResolveMemberTypespec(array,scope) is {ObjectType: UhdmObjectType.ArrayTypespec} type && type.GetFieldList("Ranges") is { } ranges &&
                ranges.Count>selects && TryReadRangeBounds(ranges[selects],out var bounds) ? bounds : null;
        }

        // A concatenation can target several independent parent signals.
        // Compute offsets from its left edge, retaining each leaf's direction.
        // Require a lane to fit one leaf so the output is a single lvalue.
        private bool BindSelectedLane(UhdmNode port,UhdmNode actual,ScopeContext parent,
            int position,int count,long width,bool input)
        {
            var parts=actual.ObjectType==UhdmObjectType.Operation ? actual.GetFieldList("Operands") : [actual];
            long consumed=0;
            UhdmNode? target=null;
            long start=0,stride=0;
            foreach(var part in parts)
            {
                if (!PackedPortRange(part,parent,out long first,out long last)) return false;
                long size=Math.Abs(last-first)+1;
                if (size%width!=0) return false;
                long lanes=size/width;
                if (consumed<=position && position<consumed+lanes)
                {
                    target=part;
                    stride=first<=last ? 1 : -1;
                    start=first+stride*width*(position-consumed);
                }
                consumed+=lanes;
            }
            if (consumed==1 && input) return true; // broadcast the complete original selection
            if (consumed!=count || target==null) return false;
            SetPackedLane(port,MakeRefObj(target.Name,parent.LookupDecl(target.Name),port),start,stride,width,0);
            return true;
        }

        private static bool PackedPortRange(UhdmNode part,ScopeContext parent,out long first,out long last)
        {
            first=last=0;
            if (parent.LookupDecl(part.Name)==null || parent.LookupArrayDims(part.Name)!=null ||
                parent.LookupDeclType(part.Name) is not {Width:>0,AliasKind:null} type) return false;
            // The places in several packed dimensions are counted from the lowest bit.
            bool plain=type.HasExplicitRange && type.PackedDims is not {Length:>1};
            long left=plain ? type.Left : type.Width-1;
            long right=plain ? type.Right : 0;
            return SelectedRange(part,left,right,out first,out last);
        }

        private static bool SelectedRange(UhdmNode part,long left,long right,out long first,out long last)
        {
            first=last=0;
            if (left is <int.MinValue or >int.MaxValue || right is <int.MinValue or >int.MaxValue) return false;
            // LowerSelectorOn emits evaluated bounds as decimal constants.
            // Reject runtime operands rather than interpreting their spelling.
            long? Bound(string name)
            {
                if (part.GetFieldRef(name) is not {ObjectType:UhdmObjectType.Constant} value) return null;
                string raw=value.GetFieldString("VpiValue");
                return raw.StartsWith("UINT:",StringComparison.Ordinal) &&
                    int.TryParse(raw.AsSpan(5),System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture,out int v) ? v : null;
            }
            if (part.ObjectType==UhdmObjectType.RefObj)
            {
                first=left;
                last=right;
            }
            else if (part.ObjectType==UhdmObjectType.PartSelect &&
                Bound("Left_range") is long a && Bound("Right_range") is long b)
            {
                first=a;
                last=b;
            }
            else if (part.ObjectType==UhdmObjectType.IndexedPartSelect &&
                Bound("Base_expr") is long index && Bound("Width_expr") is long length && length>0)
            {
                long low=part.GetFieldInt("VpiIndexedPartSelectType")==UhdmVpi.VpiPosIndexed
                    ? index : index-length+1;
                long high=low+length-1;
                (first,last)=left<=right ? (low,high) : (high,low);
            }
            else return false;
            return left<=right ? left<=first && first<=last && last<=right
                               : left>=first && first>=last && last>=right;
        }

        private void SetPackedLane(UhdmNode port,UhdmNode actual,long first,long step,long width,long position)
        {
            long left=first+step*width*position;
            long right=left+step*(width-1);
            var lane=db.Create(UhdmObjectType.PartSelect);
            lane.Parent=port;
            lane.SetString("VpiName",actual.Name);
            lane.SetInt("VpiSize",width);
            actual.Parent=lane;
            lane.SetRef("Actual_group",actual);
            var l=MakeUIntConst(left,32,true);
            var r=MakeUIntConst(right,32,true);
            l.Parent=r.Parent=lane;
            lane.SetRef("Left_range",l);
            lane.SetRef("Right_range",r);
            port.SetRef("High_conn",lane);
        }

        private static long TokenToVpiDir(TokenKind k) => k switch
        {
            TokenKind.InputKeyword => UhdmVpi.VpiInput,
            TokenKind.OutputKeyword => UhdmVpi.VpiOutput,
            TokenKind.InOutKeyword => UhdmVpi.VpiInout,
            TokenKind.RefKeyword => UhdmVpi.VpiRef,
            _ => UhdmVpi.VpiNoDirection,
        };

        private bool IsPackedText(DataTypeSyntax? type,ScopeContext scope,UhdmNode owner,SourceManager sm) =>
            type is IntegerTypeSyntax or ImplicitTypeSyntax || type is NamedTypeSyntax &&
                ResolveDataType(type,scope,owner,sm) is {AliasKind:null,Typespec:{ } packed} && IsIntegralTypespec(packed);

        // The destination decides whether a quoted initializer keeps its
        // byte count, loses NULs as a dynamic string, or resizes as bits.
        private void BindTextParameter(ScopeContext scope,UhdmNode owner,DataTypeSyntax? type,
            DeclaratorSyntax decl,string value,bool local,bool actual,SourceManager sm,
            (uint? Width,bool IsSigned)? size)
        {
            string name=decl.Name.ValueText;
            if (size!=null && IsPackedText(type,scope,owner,sm))
            {
                var bits=CoerceParamBits(null,StringToConstBits(value),size);
                EmitParameter(scope,owner,type,decl,name,bits.ToI64(),local,actual,sm,bits);
                return;
            }
            if (type?.Kind==SyntaxKind.StringType)
            {
                value=value.Replace("\0",string.Empty);
                scope.DynamicTextParameters.Add(name);
            }
            scope.StringParams[name]=value;
        }

        private void EmitRealParameter(ScopeContext scope, UhdmNode owner, DataTypeSyntax? dt, DeclaratorSyntax decl,
            string pname, double rval, bool isLocal, bool overridden, SourceManager sm)
        {
            bool isShort = dt?.Kind == SyntaxKind.ShortRealType;
            if (isShort) rval = (float)rval;
            scope.RealParams[pname] = rval;
            TypeInfo ti;
            if (dt is not null && dt.Kind is SyntaxKind.RealType or SyntaxKind.RealTimeType or SyntaxKind.ShortRealType)
            {
                ti = ResolveDataType(dt, scope, owner, sm);
            }
            else
            {
                var rts = db.Create(UhdmObjectType.RealTypespec);
                rts.Parent = owner;
                ti = new TypeInfo { Typespec = rts, Width = 64, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.RealVar };
            }
            long psize = isShort ? 32 : 64;
            string valStr = "REAL:" + rval.ToString("R", CultureInfo.InvariantCulture);

            var rhs = db.Create(UhdmObjectType.Constant);
            rhs.SetInt("VpiConstType", UhdmVpi.VpiRealConst);
            rhs.SetString("VpiValue", valStr);
            rhs.SetString("VpiDecompile", rval.ToString("G", CultureInfo.InvariantCulture));
            rhs.SetInt("VpiSize", psize);
            if (ti.Typespec is not null) rhs.SetRef("Typespec", WrapRefTypespec(ti.Typespec, rhs));

            var p = db.Create(UhdmObjectType.Parameter);
            p.Parent = owner;
            SetLoc(p, decl, sm);
            p.SetString("VpiName", pname);
            p.SetString("VpiFullName", scope.HierPath + "." + pname);
            p.SetBool("VpiLocalParam", isLocal);
            p.SetBool("VpiSigned", true);
            p.SetInt("VpiSize", psize);
            p.SetString("VpiValue", valStr);
            if (ti.Typespec is not null) p.SetRef("Typespec", WrapRefTypespec(ti.Typespec, p));

            rhs.Parent = p;
            p.SetRef("Expr", rhs);

            var pa = db.Create(UhdmObjectType.ParamAssign);
            pa.Parent = owner;
            SetLoc(pa, decl, sm);
            pa.SetBool("VpiOverriden", overridden);
            pa.SetRef("Lhs", p);
            pa.SetRef("Rhs", rhs);
            owner.AddListRef("Param_assigns", pa);
            owner.AddListRef("Parameters", p);
            scope.DeclTypes[pname] = ti;
            scope.Decls[pname] = p;
        }

        // \a.b is one name. Without this it would capture the hierarchical name a.b, which
        // names something else.
        private readonly HashSet<UhdmNode> escapedDotNames = new(ReferenceEqualityComparer.Instance);

        private void NoteEscapedName(DeclaratorSyntax? decl, UhdmNode node)
        {
            if (decl?.Name is { } name && name.RawText.StartsWith('\\') && name.ValueText.Contains('.')) escapedDotNames.Add(node);
        }

        // A constant function without statements returns the initial value of its result, which is
        // X in every bit of a four-state type (IEEE 1800-2023 13.4.1).
        private UhdmNode? UnassignedFunctionResult(ExpressionSyntax expr, ScopeContext scope, UhdmNode parent,
            (uint? Width, bool IsSigned)? explicitWs, SourceManager sm)
        {
            if (StripParens(expr) is not InvocationExpressionSyntax { Left: IdentifierNameSyntax name } ||
                CalledFunction(name, scope, out var home) is not { Prototype.ReturnType: { } type } function ||
                !function.Items.Items.All(i => i is DataDeclarationSyntax or PortDeclarationSyntax or EmptyStatementSyntax) ||
                ResolveDataType(type, home, parent, sm) is not { IsTwoState: false, VarKind: UhdmObjectType.LogicVar or UhdmObjectType.IntegerVar } result) return null;
            long width = explicitWs?.Width ?? result.Width;
            if (width is < 1 or > 65536) return null;
            var value = db.Create(UhdmObjectType.Constant);
            value.Parent = parent;
            SetLoc(value, expr, sm);
            string bits = new string('x', (int)Math.Min(width, result.Width)).PadLeft((int)width, result.IsSigned ? 'x' : '0');
            value.SetInt("VpiSize", width);
            value.SetInt("VpiConstType", UhdmVpi.VpiBinaryConst);
            value.SetString("VpiValue", "BIN:" + bits);
            value.SetString("VpiDecompile", FormattableString.Invariant($"{width}'b{bits}"));
            if (explicitWs is { Width: not null } typed ? typed.IsSigned : result.IsSigned) value.SetRef("Typespec", WrapRefTypespec(GetSignedConstTs(), value));
            return value;
        }

        // The parameter keeps every bit, so that narrower and wider values extend by
        // the rules for the expression and not by those for an unfinished literal.
        private UhdmNode? TryLowerFourStateParamConst(ExpressionSyntax expr, ScopeContext scope, UhdmNode parent,
            (uint? Width, bool IsSigned)? explicitWs, SourceManager sm, DataTypeSyntax type,
            (uint? Width, bool IsSigned, (long Left, long Right)[] PackedDims)? typeInfo, ScopeContext? typeScope = null)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            bool isSigned = explicitWs is { IsSigned: true };
            string? digits = null;
            if (TryEvalFourStatePart(expr, scope, (int?)explicitWs?.Width) is { } four &&
                TryEvalFourStateEnumInit(expr, scope, (int)Math.Clamp(explicitWs?.Width ?? (long)four.Bin.Length, 1L, 65536L)) is { } bits)
            {
                digits = bits;
                isSigned = explicitWs is { Width: not null } typed ? typed.IsSigned : four.IsSigned || isSigned;
            }
            else
            {
                var record = ResolveStructTypespecNode(type, typeScope ?? scope);
                var value = EvalUnknownBits(() => record is null
                    ? EvalParamBits(expr, scope, typeInfo, type) is ConstBits bits ? CoerceParamBits(expr, bits, explicitWs) : null
                    : EvalConstStructByTs(record, expr, scope, 0) is { } fields ? fields.Full
                    : EvalConstBits(expr, scope, null) is ConstBits whole ? CoerceParamBits(expr, whole, explicitWs) : null);
                if (value is { } parts) (digits, isSigned) = (parts.Bin, parts.IsSigned);
            }
            if (digits is not null)
            {
                // A two-state type has no X or Z.
                if (type is not ImplicitTypeSyntax && ResolveDataType(type, typeScope ?? scope, null, sm).IsTwoState)
                    digits = digits.Replace('x', '0').Replace('z', '0');
                return MakeUnknownConst(digits, isSigned, expr, parent, sm);
            }
            if (expr is IntegerVectorExpressionSyntax vec &&
                vec.Value.RawText.IndexOfAny(['x', 'X', 'z', 'Z', '?']) >= 0)
            {
                var c = LowerVectorLiteral(vec, parent, sm);
                if (explicitWs is (var maybeEw, bool es))
                {
                    if (maybeEw is uint ew) c.SetInt("VpiSize", ew);
                    if (es) c.SetRef("Typespec", WrapRefTypespec(GetSignedConstTs(), c));
                }
                return c;
            }
            if (expr is LiteralExpressionSyntax { Kind: SyntaxKind.UnbasedUnsizedLiteralExpression } lit &&
                lit.Literal.RawText.Length >= 2)
            {
                char ch = char.ToLowerInvariant(lit.Literal.RawText[1]);
                if (ch is 'x' or 'z' or '?')
                {
                    var c = db.Create(UhdmObjectType.Constant);
                    c.Parent = parent;
                    SetLoc(c, lit, sm);
                    c.SetInt("VpiSize", explicitWs?.Width ?? 1);
                    c.SetInt("VpiConstType", UhdmVpi.VpiBinaryConst);
                    c.SetString("VpiValue", "BIN:" + ch);
                    c.SetString("VpiDecompile", lit.Literal.RawText);
                    if (explicitWs is { IsSigned: true })
                        c.SetRef("Typespec", WrapRefTypespec(GetSignedConstTs(), c));
                    return c;
                }
            }
            if (expr is IdentifierNameSyntax id &&
                scope.LookupDecl(id.Identifier.ValueText) is { ObjectType: UhdmObjectType.Parameter } p &&
                p.GetFieldRef("Expr") is { ObjectType: UhdmObjectType.Constant } src)
            {
                string val = src.GetFieldString("VpiValue");
                int colon = val.IndexOf(':');
                if (colon >= 0 && val.AsSpan(colon + 1).IndexOfAny("xXzZ?") >= 0)
                {
                    var c = db.Create(UhdmObjectType.Constant);
                    c.Parent = parent;
                    SetLoc(c, id, sm);
                    c.SetInt("VpiSize", explicitWs?.Width ?? Math.Max(1L, src.GetFieldInt("VpiSize")));
                    c.SetInt("VpiConstType", src.GetFieldInt("VpiConstType"));
                    c.SetString("VpiValue", val);
                    c.SetString("VpiDecompile", src.GetFieldString("VpiDecompile"));
                    if (src.GetFieldRef("Typespec") is { } ts)
                        c.SetRef("Typespec", WrapRefTypespec(ts, c));
                    return c;
                }
            }
            return null;
        }

        private void EmitParameter(ScopeContext scope, UhdmNode owner, DataTypeSyntax? dt, DeclaratorSyntax decl,
            string pname, long val, bool isLocal, bool overridden, SourceManager sm, ConstBits? wideVal = null,
            UhdmNode? rawConstRhs = null)
        {
            var ti = dt is not null ? ResolveDataType(dt, scope, owner, sm) : TypeInfo.Default;
            long psize;
            bool isSigned;
            UhdmNode rhs;
            if (rawConstRhs is not null)
            {
                // Preserve 4-state X/Z constants without poisoning scope.Params or scope.WideParams with 0.
                rhs = rawConstRhs;
                // A two-state type or an operator can have dropped all of them.
                if (rhs.GetFieldString("VpiValue") is { } digits && digits.StartsWith("BIN:", StringComparison.Ordinal) && digits.AsSpan(4).IndexOfAnyExcept('0', '1') < 0)
                {
                    var known = FromDigits(digits[4..], rhs.GetFieldRef("Typespec") is not null);
                    scope.Params[pname] = known.ToI64();
                    scope.WideParams[pname] = known;
                }
                psize = Math.Max(1L, rhs.GetFieldInt("VpiSize"));
                isSigned = rhs.GetFieldInt("VpiConstType") == UhdmVpi.VpiIntConst || rhs.GetFieldRef("Typespec") is not null;
            }
            else if (wideVal is ConstBits wb)
            {
                scope.Params[pname] = val;
                scope.WideParams[pname] = wb;
                psize = wb.Width;
                isSigned = wb.IsSigned;
                if (wb.Width != 32 || !wb.IsSigned)
                {
                    rhs = MakeBitsConst(wb);
                }
                else
                {
                    rhs = MakeUIntConst(val, 32, true);
                    rhs.SetRef("Typespec", GetSignedConstTs());
                }
            }
            else
            {
                scope.Params[pname] = val;
                scope.WideParams[pname] = ConstBits.FromI64(val, 32, true);
                psize = 32;
                isSigned = true;
                rhs = MakeUIntConst(val, 32, true);
                rhs.SetRef("Typespec", GetSignedConstTs());
            }
            if (dt is ImplicitTypeSyntax impP && impP.Dimensions.Items.Length == 0)
            {
                var pTs = db.Create(UhdmObjectType.LogicTypespec);
                pTs.Parent = owner;
                pTs.SetBool("VpiSigned", isSigned);
                if (psize > 1)
                {
                    var rng = db.Create(UhdmObjectType.Range);
                    rng.Parent = pTs;
                    var lr = MakeUIntConst(psize - 1, 32, true);
                    var rr = MakeUIntConst(0, 32, true);
                    lr.Parent = rng;
                    rr.Parent = rng;
                    rng.SetRef("Left_expr", lr);
                    rng.SetRef("Right_expr", rr);
                    pTs.AddListRef("Ranges", rng);
                }
                ti.Typespec = pTs;
                ti.HasExplicitRange = psize > 1;
                ti.Left = psize - 1;
                ti.Right = 0;
            }
            ti.Width = psize;
            ti.IsSigned = isSigned;

            var p = db.Create(UhdmObjectType.Parameter);
            p.Parent = owner;
            SetLoc(p, decl, sm);
            p.SetString("VpiName", pname);
            p.SetString("VpiFullName", scope.HierPath + "." + pname);
            p.SetBool("VpiLocalParam", isLocal);
            p.SetBool("VpiSigned", isSigned);
            p.SetInt("VpiSize", psize);
            if (rhs.GetFieldString("VpiValue") is { Length: > 0 } rhsVal)
                p.SetString("VpiValue", rhsVal);
            if (ti.Typespec is not null) p.SetRef("Typespec", WrapRefTypespec(ti.Typespec, p));

            rhs.Parent = p;
            p.SetRef("Expr", rhs);

            var pa = db.Create(UhdmObjectType.ParamAssign);
            pa.Parent = owner;
            SetLoc(pa, decl, sm);
            pa.SetBool("VpiOverriden", overridden);
            pa.SetRef("Lhs", p);
            pa.SetRef("Rhs", rhs);
            owner.AddListRef("Param_assigns", pa);
            owner.AddListRef("Parameters", p);
            scope.DeclTypes[pname] = ti;
            scope.Decls[pname] = p;
            if (wideVal is ConstBits swb && swb.Width > 0 && UnwrapToStructTypespec(ti.Typespec) is { } sts)
            {
                var subfields = new List<(string Field, ConstBits Value)>();
                CollectStructSubfields(sts, in swb, pname, subfields, 0);
                foreach (var (fk, sfb) in subfields)
                {
                    if (!scope.WideParams.ContainsKey(fk))
                    {
                        scope.Params[fk] = sfb.ToI64();
                        scope.WideParams[fk] = sfb;
                    }
                }
            }
        }

        private UhdmNode CreateVarNode(TypeInfo ti, string name, UhdmNode owner)
        {
            if (ti.VarKind == UhdmObjectType.NamedEvent)
            {
                var ne = db.Create(UhdmObjectType.NamedEvent);
                ne.Parent = owner;
                ne.SetString("VpiName", name);
                if (ti.Typespec is not null) ne.SetRef("Event_typespec", WrapRefTypespec(ti.Typespec, ne));
                return ne;
            }
            var v = db.Create(ti.VarKind);
            v.Parent = owner;
            v.SetString("VpiName", name);
            v.SetInt("VpiSize", ti.Width);
            v.SetBool("VpiSigned", ti.IsSigned);
            if (ti.Typespec is not null) v.SetRef("Typespec", WrapRefTypespec(ti.Typespec, v));
            if (ti.HasExplicitRange && ti.VarKind is UhdmObjectType.LogicVar or UhdmObjectType.BitVar)
            {
                v.SetBool("VpiVector", true);
            }
            return v;
        }

        // Selected writes must reject constant storage even through an index.
        private static void MarkConstant(UhdmNode variable, DataDeclarationSyntax declaration)
        {
            if (variable.ObjectType == UhdmObjectType.NamedEvent) return;
            foreach (var modifier in declaration.Modifiers.Tokens)
                if (modifier.Kind == TokenKind.ConstKeyword) variable.SetBool("VpiConstantVariable",true);
        }

        // A zero extent here means runtime-sized. Keys are declarations,
        // so a local of the same name never inherits another field's axes.
        // A null axis uses the live container length. A fixed axis needs
        // both declared bounds so foreach can preserve direction and origin.
        private readonly record struct SequenceAxes((long Left,long Right)? Outer,(long Left,long Right)? Inner);
        private readonly Dictionary<UhdmNode,SequenceAxes> sequenceAxes=new(ReferenceEqualityComparer.Instance);

        private static bool IsWrealTypeSyntax(DataTypeSyntax dt) =>
            dt is NamedTypeSyntax { Name: IdentifierNameSyntax { Identifier.ValueText: "wreal" } };

        private UhdmNode EmitSignalDecl(ScopeContext scope, UhdmNode owner, string name, TypeInfo ti,
            bool isNet, DeclaratorSyntax? decl, bool isPort, SourceManager sm, bool recordColumn=false, bool activationRows=false, int netType=UhdmVpi.VpiWire, ScopeContext? dimScope=null, bool skipScalarInit=false, bool automatic=false)
        {
            var evalScope = dimScope ?? scope;
            if (decl is not null && (decl.Dimensions.Items.Length > 0 || ti.AliasKind!=null))
            {
                var declared=ti;
                UhdmNode? Nested() => !isPort && !isNet && !recordColumn && NestedShape(decl,declared,evalScope,owner,sm) is { } axes
                    ? EmitNested(NewArray(),axes,declared,name,scope,owner,decl,sm) : null;
                // A partly typed node can't be reused for another shape.
                UhdmNode NewArray()
                {
                    var fresh=db.Create(UhdmObjectType.ArrayVar);
                    fresh.Parent=owner;
                    SetLoc(fresh,decl,sm);
                    fresh.SetString("VpiName",name);
                    fresh.SetString("VpiFullName",scope.HierPath+"."+name);
                    return fresh;
                }
                // Fields of classes may be random, and the constraints know only the shapes below. So do maps of maps.
                if ((owner.ObjectType!=UhdmObjectType.ClassDefn || decl.Initializer!=null) && !isPort && !isNet && !recordColumn &&
                    NestedShape(decl,declared,evalScope,owner,sm) is { } levels &&
                    (levels.Any(level => level.Kind is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray) ||
                        levels.Any(level => level.Kind == UhdmVpi.VpiStaticArray)))
                    return EmitNested(NewArray(),levels,declared,name,scope,owner,decl,sm);
                var arr = db.Create(UhdmObjectType.ArrayVar);
                arr.Parent = owner;
                SetLoc(arr, decl, sm);
                arr.SetString("VpiName", name);
                arr.SetString("VpiFullName", scope.HierPath + "." + name);
                // A runtime-sized dimension has no fixed [0:0] range.
                int shape=ti.AliasKind ?? UhdmVpi.VpiStaticArray;
                // Declarator dimensions precede typedef dimensions. Do not
                // change the cached typedef when constructing the inner row.
                bool rowScope=activationRows || owner.ObjectType is UhdmObjectType.ModuleInst or
                    UhdmObjectType.Begin or UhdmObjectType.NamedBegin;
                bool rowElement=rowScope && !isPort && !isNet && !recordColumn && ti.Width is >0 and <=64 &&
                    ti.VarKind is UhdmObjectType.BitVar or UhdmObjectType.LogicVar or UhdmObjectType.IntVar or
                        UhdmObjectType.ByteVar or UhdmObjectType.ShortIntVar or UhdmObjectType.LongIntVar or UhdmObjectType.IntegerVar;
                bool patternRows=decl.Initializer==null || (activationRows || owner.ObjectType==UhdmObjectType.ModuleInst) &&
                    decl.Initializer.Expr is AssignmentPatternExpressionSyntax
                        {Type:null,Pattern:SimpleAssignmentPatternSyntax or ReplicatedAssignmentPatternSyntax};
                // A queue of fixed typedef rows has two distinct dimensions
                // even when the declarator itself has no brackets.
                var fixedAlias=ti.FixedRow;
                if (fixedAlias!=null && (!rowScope || isPort || isNet || recordColumn || ti.AliasKind!=UhdmVpi.VpiQueueArray ||
                    decl.Dimensions.Count!=0 || decl.Initializer!=null ||
                    fixedAlias is not {Left:>=0 and <65536,Right:>=0 and <65536} ||
                    !rowElement && ti.VarKind!=UhdmObjectType.StringVar &&
                        !(ti.VarKind is UhdmObjectType.BitVar or UhdmObjectType.LogicVar && ti.Width is >64 and <=65536)))
                {
                    if (Nested() is { } rowQueue) return rowQueue;
                    AddError($"VFE_UNSUPPORTED_ARRAY_SHAPE {arr.File}:{arr.LineNo} unsupported fixed row queue {name}");
                    fixedAlias=null;
                }
                ti.FixedRow=null;
                int? aliasRow=fixedAlias==null && rowElement && patternRows && decl.Dimensions.Count==1 &&
                    decl.Dimensions[0].Specifier is null or QueueDimensionSpecifierSyntax {MaxSizeClause:null} &&
                    ti.AliasKind is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray ? ti.AliasKind : null;
                bool fixedOuterAlias = fixedAlias == null && !isPort && !isNet && !recordColumn && rowScope &&
                    decl.Dimensions.Count == 1 && decl.Dimensions[0].Specifier is RangeDimensionSpecifierSyntax &&
                    ti.AliasKind is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray && ti.AliasRange == null &&
                    (rowElement || ti.VarKind is UhdmObjectType.ClassVar or UhdmObjectType.StringVar or UhdmObjectType.EnumVar) &&
                    EvalDimRange(decl.Dimensions[0], evalScope, false) is { Left: >= 0 and < 65536, Right: >= 0 and < 65536 };
                // The key type of a map has the same syntax as a size.
                bool staticAliasMulti = ti.AliasKind == UhdmVpi.VpiStaticArray && decl.Dimensions.Count > 0 &&
                    decl.Dimensions.Items.All(d => d.Specifier is RangeDimensionSpecifierSyntax && AssociativeDomain(d, evalScope, owner, sm) is null);
                if (ti.AliasKind!=null && decl.Dimensions.Count!=0 && aliasRow==null && !staticAliasMulti && !fixedOuterAlias)
                {
                    if (Nested() is { } aliased) return aliased;
                    AddError($"VFE_UNSUPPORTED_ARRAY_SHAPE {arr.File}:{arr.LineNo} multidimensional alias {name}");
                }
                if (ti.MapAlias is { } alias)
                {
                    ti.MapAlias=null;
                    SetAssociativeType(arr,ti,alias.Key,alias.Key.Typespec!);
                }
                else if (shape==UhdmVpi.VpiAssocArray)
                    WriteMapType(arr,ti,"wildcard",null);
                // Preserve both sequence axes for native class storage.
                // Fixed axes must be explicit, ascending and zero-based.
                // Runtime axes use live lengths, never singleton ranges.
                bool mapRow=owner.ObjectType==UhdmObjectType.ClassDefn && recordColumn &&
                    decl.Dimensions.Count==2 && EvalDimRange(decl.Dimensions[1],evalScope,false) is {Left:0,Right:>=0 and <4096} &&
                    BindAssociativeKey(decl.Dimensions[0],evalScope,arr,ti,sm);
                // Static-lifetime module and procedural sequences use the same
                // nested ArrayVar graph as class storage, without imposing
                // the randomization subsystem's zero-based row restriction.
                bool pair=rowElement && ti.AliasKind==null && decl.Dimensions.Count==2;
                bool runtimeOuter = pair && decl.Dimensions[0].Specifier is null or QueueDimensionSpecifierSyntax {MaxSizeClause:null};
                bool runtimeInner = pair && decl.Dimensions[1].Specifier is null or QueueDimensionSpecifierSyntax {MaxSizeClause:null};
                // A fixed extent and an associative domain are alternatives.
                // Bind only the outer key and preserve the row as its value.
                bool fixedOuter = runtimeInner && decl.Initializer==null &&
                    EvalDimRange(decl.Dimensions[0],evalScope,false) is {Left:0,Right:>=0 and <65536};
                if (runtimeInner && !fixedOuter && !runtimeOuter && decl.Initializer==null)
                {
                    mapRow=BindAssociativeKey(decl.Dimensions[0],evalScope,arr,ti,sm);
                    // A wildcard changes the outer key conversion only.
                    // Never introduce a synthetic typed foreach cursor.
                    if (!mapRow && decl.Dimensions[0].Specifier is WildcardDimensionSpecifierSyntax &&
                        ti.VarKind is UhdmObjectType.IntVar or UhdmObjectType.IntegerVar)
                    {
                        WriteMapType(arr,ti,"wildcard",null);
                        mapRow=true;
                    }
                }
                bool localRows = fixedAlias!=null || aliasRow!=null || fixedOuterAlias || fixedOuter || runtimeOuter && patternRows &&
                    (runtimeInner || EvalDimRange(decl.Dimensions[1],evalScope,false) is {Left:>=0 and <65536,Right:>=0 and <65536});
                bool rows=localRows || mapRow || owner.ObjectType==UhdmObjectType.ClassDefn && decl.Initializer==null &&
                    ti.AliasKind==null && ti.Width is >0 and <=64 &&
                    (ti.VarKind is UhdmObjectType.BitVar or UhdmObjectType.LogicVar or UhdmObjectType.IntVar ||
                     ti.VarKind==UhdmObjectType.StructVar && ti.Typespec!=null && scalarLayouts.Contains(ti.Typespec)) &&
                    decl.Dimensions.Count==2 && decl.Dimensions.Items.Any(axis=>
                        axis.Specifier is null or QueueDimensionSpecifierSyntax) &&
                    decl.Dimensions.Items.All(axis=>
                        axis.Specifier is null or QueueDimensionSpecifierSyntax {MaxSizeClause:null} ||
                        axis.Specifier is RangeDimensionSpecifierSyntax &&
                        EvalDimRange(axis,evalScope,false) is {Left:0,Right:>=0 and <65536}) &&
                    // A projected fixed row is allocated in lockstep with
                    // every scalar field in its enclosing record.
                    (decl.Dimensions[1].Specifier is not RangeDimensionSpecifierSyntax ||
                        decl.Dimensions[0].Specifier is QueueDimensionSpecifierSyntax || recordColumn && decl.Dimensions[0].Specifier==null) &&
                    (decl.Dimensions[0].Specifier is not RangeDimensionSpecifierSyntax ||
                        decl.Dimensions[1].Specifier is null or QueueDimensionSpecifierSyntax);
                foreach (var axis in decl.Dimensions.Items)
                {
                    if (rows)
                    {
                        shape=mapRow ? UhdmVpi.VpiAssocArray : axis.Specifier==null ? UhdmVpi.VpiDynamicArray :
                            axis.Specifier is RangeDimensionSpecifierSyntax ? UhdmVpi.VpiStaticArray : UhdmVpi.VpiQueueArray;
                        break;
                    }
                    if (axis.Specifier is not (null or QueueDimensionSpecifierSyntax)) continue;
                    if (decl.Dimensions.Items.Length!=1)
                    {
                        if (Nested() is { } resizable) return resizable;
                        AddError($"VFE_UNSUPPORTED_ARRAY_SHAPE {arr.File}:{arr.LineNo} nested dynamic dimension {name}");
                    }
                    else if (axis.Specifier is QueueDimensionSpecifierSyntax {MaxSizeClause:{ } maximum})
                    {
                        // Keep the inclusive maximum, including zero, distinct
                        // from both the live length and an unbounded queue.
                        // An unknown literal must not fold into a zero bound.
                        if (isPort || isNet || owner.ObjectType is not (UhdmObjectType.ModuleInst or UhdmObjectType.GenScope or
                                UhdmObjectType.Begin or UhdmObjectType.NamedBegin))
                            AddError($"VFE_UNSUPPORTED_ARRAY_SHAPE {arr.File}:{arr.LineNo} unsupported bounded queue owner for {name}");
                        else if (EvalConst(maximum.Expr,evalScope)==null ||
                            EvalConstBits(maximum.Expr,evalScope,null,0) is not ConstBits bits ||
                            bits.Width is 0 or >64 || bits.ToI64() is not (>=0 and <int.MaxValue))
                            AddError($"VFE_UNSUPPORTED_QUEUE_BOUND {arr.File}:{arr.LineNo} expected a constant maximum index in 0..2147483646 for local queue {name}");
                        else arr.AddListRef("Ranges",MakeRange(0,bits.ToI64(),arr));
                    }
                    shape=mapRow ? UhdmVpi.VpiAssocArray : axis.Specifier==null ? UhdmVpi.VpiDynamicArray : UhdmVpi.VpiQueueArray;
                }
                if (!rows && shape==UhdmVpi.VpiStaticArray &&
                    (decl.Dimensions.Count==1 && BindAssociativeKey(decl.Dimensions[0],evalScope,arr,ti,sm) ||
                     recordColumn && BindSparseRows(decl,arr,ti) ||
                     BindPairedKey(decl,evalScope,arr,ti,sm) ||
                     BindMixedKey(decl,evalScope,arr,ti,sm) ||
                     BindWildcardKey(decl,arr,ti) ||
                     !isPort && !isNet && BindStringAxes(decl,arr,ti)))
                    shape=UhdmVpi.VpiAssocArray;
                // Class randomization currently supports only int wildcard values.
                // Check aliases too, since their declaration may be outside the class.
                if (IsWildcardMap(arr) && owner.ObjectType==UhdmObjectType.ClassDefn && ti.VarKind!=UhdmObjectType.IntVar)
                    AddError($"VFE_UNSUPPORTED_ARRAY_SHAPE {arr.File}:{arr.LineNo} wildcard class field {name} requires int values");
                arr.SetInt("VpiArrayType",shape);
                if (shape==UhdmVpi.VpiQueueArray && ti.Typespec!=null && stringRecords.Contains(ti.Typespec) &&
                    owner.ObjectType==UhdmObjectType.ClassDefn && decl.Dimensions.Count==1 &&
                    decl.Dimensions[0].Specifier is QueueDimensionSpecifierSyntax {MaxSizeClause:null} &&
                    decl.Initializer==null && ti.AliasKind==null)
                {
                    var layout=db.Create(UhdmObjectType.Attribute);
                    layout.Parent=arr;
                    layout.SetString("VpiName","vfe.string_record.1");
                    layout.SetString("VpiValue",ti.Typespec.GetFieldList("Members").Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    arr.AddListRef("Attributes",layout);
                }

                var evalRanges = new List<(long L, long R)>(decl.Dimensions.Items.Length);
                foreach (var dim in decl.Dimensions.Items)
                {
                    if (shape!=UhdmVpi.VpiStaticArray || rows && evalRanges.Count!=0) break;
                    // A type key or an unresolved bound cannot be safely
                    // represented by singleton storage. Keep the diagnostic
                    // and never publish a partial stride table.
                    if (EvalDimRange(dim,evalScope,allowZeroCount:owner.ObjectType!=UhdmObjectType.ClassDefn) is not { } range)
                    {
                        if (Nested() is { } mapped) return mapped;
                        AddError($"VFE_UNSUPPORTED_ARRAY_SHAPE {arr.File}:{arr.LineNo} unresolved dimension or associative key on {name}");
                        evalRanges.Clear();
                        break;
                    }
                    evalRanges.Add(range);
                }

                if (ti.AliasDims is { Length: > 0 } inheritedDims) evalRanges.AddRange(inheritedDims);
                else if (ti.AliasRange is { } inherited) evalRanges.Add(inherited);
                int? innerAliasKind = fixedOuterAlias ? ti.AliasKind : null;
                // Only the array binding owns the dimension, never its element.
                ti.AliasDims=null;
                ti.AliasRange=null;
                ti.AliasKind=null;
                if (evalRanges.Count > 0)
                {
                    var dims = new ArrayDim[evalRanges.Count];
                    long stride = 1;
                    for (int i = evalRanges.Count - 1; i >= 0; i--)
                    {
                        long l = evalRanges[i].L, r = evalRanges[i].R;
                        long len = Math.Abs(l - r) + 1;
                        dims[i] = new ArrayDim(l, r, Math.Min(l, r), len, stride);
                        stride *= len;
                    }
                    if (options.FlattenMultidimArrays && evalRanges.Count > 1)
                    {
                        // Preserve each original subscript domain alongside flat storage.
                        foreach (var (left,right) in evalRanges)
                        {
                            var axis = db.Create(UhdmObjectType.Attribute);
                            axis.Parent = arr;
                            axis.SetString("VpiName","vfe.fixed_axis.1");
                            axis.SetString("VpiValue",FormattableString.Invariant($"{left}:{right}"));
                            arr.AddListRef("Attributes",axis);
                        }
                        arr.AddListRef("Ranges", MakeRange(0, Math.Max(0, stride - 1), arr));
                    }
                    else
                    {
                        foreach (var (l, r) in evalRanges)
                            arr.AddListRef("Ranges", MakeRange(l, r, arr));
                    }
                    scope.ArrayDims[name] = new ArrayDimInfo(dims, stride);
                }
                var container=arr;
                if (rows)
                {
                    container=db.Create(UhdmObjectType.ArrayVar);
                    container.Parent=arr;
                    SetLoc(container,decl,sm);
                    var inner=fixedAlias ?? (fixedOuterAlias || aliasRow!=null ? null : EvalDimRange(decl.Dimensions[1],evalScope,false));
                    if (inner is { } fixedRow)
                    {
                        container.SetInt("VpiArrayType",UhdmVpi.VpiStaticArray);
                        container.AddListRef("Ranges",MakeRange(fixedRow.Left,fixedRow.Right,container));
                    }
                    else container.SetInt("VpiArrayType", innerAliasKind ?? (aliasRow ?? (decl.Dimensions[1].Specifier==null ?
                        UhdmVpi.VpiDynamicArray : UhdmVpi.VpiQueueArray)));
                    sequenceAxes[arr]=new SequenceAxes(evalRanges.Count==1 ? evalRanges[0] : null,inner);
                    arr.AddListRef("Variables",container);
                    if (localRows && decl.Initializer?.Expr is AssignmentPatternExpressionSyntax pattern)
                        arr.SetRef("Expr",RowPattern(pattern,scope,arr,sm,arr,ti));
                }
                var elem = CreateVarNode(ti, name, container);
                SetLoc(elem, decl, sm);
                container.AddListRef("Variables", elem);
                owner.AddListRef("Variables", arr);
                scope.Decls[name] = arr;
                NoteEscapedName(decl, arr);
                scope.DeclTypes[name] = ti;
                if (scope.ArrayDims.TryGetValue(name, out var declaredShape)) arrayShapes[arr] = (declaredShape, ti);
                if (!isPort && !isNet && owner.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.GenScope &&
                    shape==UhdmVpi.VpiStaticArray && scope.ArrayDims.TryGetValue(name,out var dimensions) &&
                    (ti.VarKind is UhdmObjectType.IntVar or UhdmObjectType.ByteVar or UhdmObjectType.ShortIntVar or
                        UhdmObjectType.LongIntVar or UhdmObjectType.IntegerVar or UhdmObjectType.LogicVar or UhdmObjectType.BitVar or
                        UhdmObjectType.TimeVar or UhdmObjectType.EnumVar or UhdmObjectType.RealVar or
                        UhdmObjectType.ShortRealVar or UhdmObjectType.StringVar ||
                     ti.VarKind is UhdmObjectType.StructVar or UhdmObjectType.UnionVar &&
                        UnwrapToStructTypespec(ti.Typespec)?.GetFieldBool("VpiPacked")==true) &&
                    decl.Initializer?.Expr is AssignmentPatternExpressionSyntax or ConcatenationExpressionSyntax)
                    BindFixedInitializer(arr,decl.Initializer.Expr,dimensions,scope,sm);
                else if (!isPort && !isNet && owner.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.GenScope &&
                    ByteLiteral(arr,decl.Initializer?.Expr,scope,arr,sm) is { } bytes)
                    arr.SetRef("Expr",bytes);
                else if (!isPort && !isNet && owner.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.GenScope or UhdmObjectType.Package &&
                    IsFixedArray(arr) && decl.Initializer?.Expr is { } fixedValue && fixedValue is not InvocationExpressionSyntax)
                    BindArrayValue(arr,fixedValue,scope,sm);
                // Static declarations initialize once. Automatic block maps are
                // reconstructed by the reader on every entry into their scope.
                if (!isPort && !isNet && owner.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.GenScope or UhdmObjectType.Begin or UhdmObjectType.NamedBegin &&
                    shape==UhdmVpi.VpiAssocArray && HasMapDomain(arr) && decl.Initializer?.Expr is { } mapInit)
                {
                    if (mapInit is AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax entries})
                        arr.SetRef("Expr",MapPattern(arr,null,entries,scope,arr,sm));
                    else if (mapInit is AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax {Items.Count:0}})
                        arr.SetRef("Expr",EmptyMap(mapInit,arr,sm));
                    else if (mapInit is InvocationExpressionSyntax invoke)
                    {
                        var call=LowerExpr(invoke,scope,arr,sm);
                        if (MatchesMapResult(arr,ti,call)) arr.SetRef("Expr",call);
                        else AddError($"VFE_MAP_RESULT_TYPE {arr.File}:{arr.LineNo} expected matching associative index and element for {name}");
                    }
                    // A copy of another map.
                    else if (owner.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.GenScope && StripParens(mapInit) is NameSyntax &&
                        LowerExpr(mapInit,scope,arr,sm) is { } source && LookupContainer(mapInit,scope)?.GetFieldInt("VpiArrayType")==UhdmVpi.VpiAssocArray)
                        arr.SetRef("Expr",source);
                    // The other values of a variable in a block become a statement, see InitializeArray.
                    else if (owner.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.GenScope)
                        AddError($"VFE_UNSUPPORTED_MAP_PATTERN {arr.File}:{arr.LineNo} expected keyed initializer for {name}");
                }
                // An automatic declaration initializer runs at its lexical
                // entry. Attach the call to the array so the reader can
                // materialize the value once and preserve all its elements.
                if (!rows && owner.ObjectType is UhdmObjectType.Begin or UhdmObjectType.NamedBegin or UhdmObjectType.ModuleInst or UhdmObjectType.GenScope or UhdmObjectType.ForkStmt or UhdmObjectType.NamedFork or UhdmObjectType.Package or UhdmObjectType.Function or UhdmObjectType.Task &&
                    shape!=UhdmVpi.VpiAssocArray && decl.Initializer?.Expr is InvocationExpressionSyntax invocation)
                {
                    UhdmNode? calleeTf = null;
                    if (invocation.Left is IdentifierNameSyntax callee)
                        calleeTf = scope.LookupFunction(callee.Identifier.ValueText);
                    else if (invocation.Left is ScopedNameSyntax scCallee)
                    {
                        calleeTf = StaticMember(scCallee, scope, "Task_funcs", sm);
                        if (calleeTf is null && scCallee is { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax pkgId, Right: IdentifierNameSyntax fnId })
                        {
                            string pn = pkgId.Identifier.ValueText;
                            EnsurePackageElaborated(pn);
                            if (pkgFunctions.TryGetValue(pn, out var pfm))
                                pfm.TryGetValue(fnId.Identifier.ValueText, out calleeTf);
                        }
                    }
                    if (calleeTf is not null)
                    {
                        EnsureFunctionSignature(calleeTf);
                        if (calleeTf.GetFieldRef("Return") is { } ret && sequenceResults.TryGetValue(ret,out var source))
                        {
                            bool needsAuto = owner.ObjectType is not (UhdmObjectType.ModuleInst or UhdmObjectType.GenScope or UhdmObjectType.Package);
                            if ((needsAuto && !scope.AutomaticLocals && !automatic) || shape!=source.AliasKind || source.VarKind!=ti.VarKind ||
                                source.Width!=ti.Width || source.IsSigned!=ti.IsSigned ||
                                shape==UhdmVpi.VpiStaticArray && (evalRanges.Count!=1 || source.AliasRange!=evalRanges[0]))
                                AddError($"VFE_ARRAY_RETURN {arr.File}:{arr.LineNo} expected matching automatic array for {name}");
                            else arr.SetRef("Expr",LowerExpr(invocation,scope,arr,sm));
                        }
                    }
                }
                // Preserve the unpacked shape even for one item. A scalar
                // concatenation would collapse it, losing its cardinality.
                if (!isPort && !isNet && owner.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.GenScope or UhdmObjectType.Function &&
                    !rows && decl.Dimensions.Count==1 &&
                    shape is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray &&
                    ti.VarKind is UhdmObjectType.IntVar or UhdmObjectType.ByteVar or UhdmObjectType.ShortIntVar or
                        UhdmObjectType.LongIntVar or UhdmObjectType.IntegerVar or UhdmObjectType.LogicVar or UhdmObjectType.BitVar or
                        UhdmObjectType.TimeVar or UhdmObjectType.EnumVar &&
                    decl.Initializer?.Expr is { } init)
                {
                    if (init is AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax entries})
                    {
                        var pattern=db.Create(UhdmObjectType.Operation);
                        pattern.Parent=arr;
                        SetLoc(pattern,init,sm);
                        pattern.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
                        foreach (var item in entries.Items.Nodes)
                            pattern.AddListRef("Operands",LowerExpr(item,scope,pattern,sm));
                        arr.SetRef("Expr",pattern);
                    }
                    else if (init is ConcatenationExpressionSyntax items)
                        arr.SetRef("Expr",QueueValues(items,scope,arr,sm));
                    else if (init is ArrayOrRandomizeMethodExpressionSyntax {Constraints:null} query)
                    {
                        var projection=ProjectedMethod(query,scope,arr,sm,false);
                        if (projection?.Name is "find_index" or "find_first_index" or "find_last_index" &&
                            ti.VarKind==UhdmObjectType.IntVar)
                            arr.SetRef("Expr",projection);
                        else AddError($"VFE_UNSUPPORTED_ARRAY_INITIALIZER {arr.File}:{arr.LineNo} expected integral indices for {name}");
                    }
                    else if (init is AssignmentPatternExpressionSyntax)
                        AddError($"VFE_UNSUPPORTED_ARRAY_INITIALIZER {arr.File}:{arr.LineNo} expected positional elements for {name}");
                }
                // Allocation at module initialization has the same source
                // and cardinality contract as a procedural new expression.
                if (!isPort && !isNet && !rows && owner.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.GenScope &&
                    shape==UhdmVpi.VpiDynamicArray && decl.Initializer?.Expr is NewArrayExpressionSyntax allocation)
                    arr.SetRef("Expr",LowerExpr(allocation,scope,arr,sm));
                // Preserve text boundaries, including a singleton or empty
                // string. Declaration lifetime controls when the pattern runs.
                if (!isPort && !isNet && !rows && owner.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.GenScope or UhdmObjectType.Function &&
                    shape is UhdmVpi.VpiQueueArray or UhdmVpi.VpiDynamicArray &&
                    ti.VarKind==UhdmObjectType.StringVar && decl.Dimensions.Count==1 &&
                    decl.Initializer?.Expr is { } textInit &&
                    textInit is ConcatenationExpressionSyntax or AssignmentPatternExpressionSyntax)
                {
                    if (textInit is ConcatenationExpressionSyntax words &&
                        words.Expressions.Nodes.All(word=>word.Kind==SyntaxKind.StringLiteralExpression))
                        arr.SetRef("Expr",QueueValues(words,scope,arr,sm));
                    else if (textInit is AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax literals} &&
                        literals.Items.Nodes.All(item=>item.Kind==SyntaxKind.StringLiteralExpression))
                    {
                        var pattern=db.Create(UhdmObjectType.Operation);
                        pattern.Parent=arr;
                        SetLoc(pattern,textInit,sm);
                        pattern.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
                        foreach (var literal in literals.Items.Nodes)
                            pattern.AddListRef("Operands",LowerExpr(literal,scope,pattern,sm));
                        arr.SetRef("Expr",pattern);
                    }
                    else BindArrayValue(arr,textInit,scope,sm);
                }
                if (isNet) MarkNetArray(arr);
                // No declaration may lose its initial value.
                if (!isPort && !isNet && owner.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.GenScope or UhdmObjectType.Package &&
                    IsSequence(arr) && arr.GetFieldRef("Expr")==null && decl.Initializer?.Expr is { } remaining && remaining is not InvocationExpressionSyntax)
                    BindArrayValue(arr,remaining,scope,sm);
                return arr;
            }

            UhdmNode sig;
            if (isNet)
            {
                sig = db.Create(UhdmObjectType.LogicNet);
                sig.Parent = owner;
                if (decl is not null) SetLoc(sig, decl, sm);
                sig.SetString("VpiName", name);
                sig.SetString("VpiFullName", scope.HierPath + "." + name);
                sig.SetInt("VpiNetType", netType);
                sig.SetInt("VpiSize", ti.Width);
                sig.SetBool("VpiSigned", ti.IsSigned);
                if (ti.Typespec is not null) sig.SetRef("Typespec", WrapRefTypespec(ti.Typespec, sig));
                if (ti.HasExplicitRange)
                {
                    sig.SetBool("VpiVector", true);
                }
                owner.AddListRef("Nets", sig);
            }
            else if (ti.VarKind == UhdmObjectType.NamedEvent)
            {
                sig = CreateVarNode(ti, name, owner);
                if (decl is not null) SetLoc(sig, decl, sm);
                sig.SetString("VpiFullName", scope.HierPath + "." + name);
                var neOwner = owner.ObjectType == UhdmObjectType.ClassDefn
                    ? owner.GetFieldList("Class_typespecs").FirstOrDefault()
                    : owner.ObjectType == UhdmObjectType.Design ? null : owner;
                neOwner?.AddListRef("Named_events", sig);
                if (!isPort && decl?.Initializer?.Expr is { } evInit)
                {
                    if (owner.ObjectType is UhdmObjectType.ModuleInst or UhdmObjectType.GenScope)
                    {
                        var initProc = db.Create(UhdmObjectType.Initial);
                        initProc.Parent = owner;
                        SetLoc(initProc, decl, sm);
                        var tag = db.Create(UhdmObjectType.Attribute);
                        tag.Parent = initProc;
                        tag.SetString("VpiName", "vfe.event.init.1");
                        tag.SetString("VpiValue", "1");
                        initProc.AddListRef("Attributes", tag);
                        var assign = db.Create(UhdmObjectType.Assignment);
                        assign.Parent = initProc;
                        SetLoc(assign, decl, sm);
                        assign.SetBool("VpiBlocking", true);
                        assign.SetRef("Lhs", MakeRefObj(name, sig, assign));
                        assign.SetRef("Rhs", LowerExpr(evInit, scope, assign, sm));
                        initProc.SetRef("Stmt", assign);
                        owner.AddListRef("Process", initProc);
                    }
                    else if (owner.ObjectType == UhdmObjectType.ClassDefn)
                    {
                        var tag = db.Create(UhdmObjectType.Attribute);
                        tag.Parent = sig;
                        if (evInit.Kind == SyntaxKind.NullLiteralExpression)
                        {
                            tag.SetString("VpiName", "vfe.event.init_null.1");
                            tag.SetString("VpiValue", "1");
                        }
                        else
                        {
                            tag.SetString("VpiName", "vfe.event.init.1");
                            tag.SetString("VpiValue", evInit is NameSyntax evName ? ExtractNameText(evName) : new SyntaxPrinter().Print(evInit).ToString().Trim());
                        }
                        sig.AddListRef("Attributes", tag);
                    }
                }
            }
            else
            {
                sig = CreateVarNode(ti, name, owner);
                if (decl is not null) SetLoc(sig, decl, sm);
                sig.SetString("VpiFullName", scope.HierPath + "." + name);
                if (!isPort && !skipScalarInit && decl!=null && RecordInitialValue(ti,decl,scope,sig,sm) is { } initial)
                    sig.SetRef("Expr",initial);
                else if (!isPort && !skipScalarInit && decl?.Initializer?.Expr is { } ie)
                    sig.SetRef("Expr", LowerTyped(ie, ti.AliasKind is null ? ti.Typespec : null, scope, sig, sm));
                owner.AddListRef("Variables", sig);
            }
            if (scope.TracingOff)
            {
                var toff = db.Create(UhdmObjectType.Attribute);
                toff.Parent = sig;
                toff.SetString("VpiName", "vfe.tracing_off.1");
                toff.SetString("VpiValue", "1");
                sig.AddListRef("Attributes", toff);
            }
            scope.Decls[name] = sig;
            NoteEscapedName(decl, sig);
            scope.DeclTypes[name] = ti;
            return sig;
        }

        // IEEE 1800 5.9: unpacked byte assignments start at the left
        // endpoint. The reader maps declaration order to storage order.
        // Preserve embedded NULs and octal bytes from the lexer without
        // routing the literal through packed integer or runtime string casts.
        private UhdmNode? ByteLiteral(UhdmNode? array,ExpressionSyntax? value,ScopeContext scope,
            UhdmNode parent,SourceManager sm)
        {
            if (value is not LiteralExpressionSyntax {Kind:SyntaxKind.StringLiteralExpression} literal ||
                array?.ObjectType!=UhdmObjectType.ArrayVar ||
                array.GetFieldInt("VpiArrayType")!=UhdmVpi.VpiStaticArray ||
                array.GetFieldList("Variables").FirstOrDefault()?.ObjectType!=UhdmObjectType.ByteVar)
                return null;

            var pattern=db.Create(UhdmObjectType.Operation);
            pattern.Parent=parent;
            SetLoc(pattern,literal,sm);
            pattern.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
            var text=TextBytes.Get(literal.Literal.ValueText);
            if (scope.LookupArrayDims(array.Name) is not {Dims.Length:1,TotalDepth:>0 and <=65536} shape)
            {
                AddError($"VFE_UNSUPPORTED_BYTE_LITERAL {pattern.File}:{pattern.LineNo} expected one fixed byte dimension through 65536 elements for {array.Name}");
                return pattern;
            }
            for (int i=0;i<shape.TotalDepth;i++)
            {
                var item=MakeUIntConst(i<text.Length ? text[i] : 0U,8,false);
                item.Parent=pattern;
                pattern.AddListRef("Operands",item);
            }
            return pattern;
        }

        // Leaves are listed in declaration order for every rank. The reader maps
        // each one to its slot from the bounds in vfe.fixed_axis.1, so reversing
        // a descending axis here would apply the order twice.
        private void BindFixedInitializer(UhdmNode array,ExpressionSyntax init,ArrayDimInfo shape,
            ScopeContext scope,SourceManager sm)
        {
            init=OrderedPattern(init,scope,sm);
            var pattern=db.Create(UhdmObjectType.Operation);
            pattern.Parent=array;
            SetLoc(pattern,init,sm);
            pattern.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
            var kind=scope.LookupDeclType(array.Name)?.VarKind;
            bool Visit(ExpressionSyntax item,int level,bool filling=false)
            {
                if (level==shape.Dims.Length)
                {
                    if (kind is UhdmObjectType.RealVar or UhdmObjectType.ShortRealVar)
                    {
                        if (EvalConstReal(item,scope) is null && EvalConstBits(item,scope,null,0) is null) return false;
                        pattern.AddListRef("Operands",LowerExpr(item,scope,pattern,sm));
                        return true;
                    }
                    if (kind==UhdmObjectType.StringVar)
                    {
                        if (EvalConstString(item,scope) is null) return false;
                        pattern.AddListRef("Operands",LowerExpr(item,scope,pattern,sm));
                        return true;
                    }
                    if (item is ConcatenationExpressionSyntax packed)
                    {
                        // At the leaf a concatenation forms one packed word,
                        // even when enclosing braces enumerate unpacked axes.
                        // Retain self-determined operand widths until the reader
                        // converts the completed unsigned word to the element type.
                        var pieces=new List<ConstBits>();
                        long remaining=65536;
                        bool Collect(ExpressionSyntax part,int depth)
                        {
                            if (depth>64) return false;
                            if (part is ConcatenationExpressionSyntax nested)
                                return nested.Expressions.Count>0 && nested.Expressions.Nodes.All(x=>Collect(x,depth+1));
                            if (part is not IntegerVectorExpressionSyntax vector ||
                                ParseIntText(vector.Size.RawText) is not long size || size<1 || size>remaining ||
                                ParseVectorLiteralBits(vector) is not ConstBits bits) return false;
                            remaining-=size;
                            pieces.Add(bits);
                            return true;
                        }
                        if (!Collect(packed,0)) return false;
                        var word=ConstBits.Concat(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pieces));
                        pattern.AddListRef("Operands",MakeWideOrIntConst(word,item,pattern,sm));
                        return true;
                    }
                    // A visible enumerator is an integral constant. Reuse scalar
                    // lowering to retain the declared base width and signedness.
                    bool label=item is IdentifierNameSyntax id && scope.LookupDecl(id.Identifier.ValueText)==null &&
                        scope.LookupEnum(id.Identifier.ValueText) is {Width:>=1 and <=64};
                    if (!label && item is not (LiteralExpressionSyntax {Kind:SyntaxKind.IntegerLiteralExpression or
                            SyntaxKind.UnbasedUnsizedLiteralExpression} or IntegerVectorExpressionSyntax or
                            PrefixUnaryExpressionSyntax {Kind:SyntaxKind.UnaryMinusExpression,
                                Operand.Kind:SyntaxKind.IntegerLiteralExpression}))
                    {
                        // Parameters and genvars are constant here. Fold them at the
                        // element width that an assignment would give the item.
                        if (scope.LookupDeclType(array.Name) is not { Width: >0 and <=65536 } leaf ||
                            EvalConstBits(item,scope,null,0,(uint)leaf.Width) is not ConstBits value) return false;
                        pattern.AddListRef("Operands",MakeWideOrIntConst(value,item,pattern,sm));
                        return true;
                    }
                    pattern.AddListRef("Operands",LowerExpr(item,scope,pattern,sm));
                    return true;
                }
                var axis=shape.Dims[level];
                var items=item switch
                {
                    AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax p} => p.Items.Nodes.ToArray(),
                    AssignmentPatternExpressionSyntax {Type:null,Pattern:ReplicatedAssignmentPatternSyntax repeat}
                        when EvalConst(repeat.CountExpr,scope) is >0 and <=65536 and long count &&
                            count*repeat.Items.Nodes.ToArray().Length==axis.Length =>
                        Enumerable.Repeat(repeat.Items.Nodes.ToArray(),(int)count).SelectMany(x=>x).ToArray(),
                    AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax keyed}
                        when keyed.Items.Count==1 && shape.TotalDepth<=65536 &&
                            keyed.Items.FirstNode is {Key.Kind:SyntaxKind.DefaultPatternKeyExpression} fill =>
                        Enumerable.Repeat(fill.Expr,(int)axis.Length).ToArray(),
                    // A default scalar fills every remaining axis.
                    not (AssignmentPatternExpressionSyntax or ConcatenationExpressionSyntax) when filling =>
                        Enumerable.Repeat(item,(int)axis.Length).ToArray(),
                    ConcatenationExpressionSyntax concat => concat.Expressions.Nodes.ToArray(),
                    _ => null
                };
                if (items==null || items.Length!=axis.Length) return false;
                filling=filling && item is not AssignmentPatternExpressionSyntax ||
                    item is AssignmentPatternExpressionSyntax {Pattern:StructuredAssignmentPatternSyntax};
                foreach (var next in items)
                    if (!Visit(next,level+1,filling)) return false;
                return true;
            }
            if ((shape.Dims.Length==1 || options.FlattenMultidimArrays) &&
                Visit(init,0) && pattern.GetFieldList("Operands").Count==shape.TotalDepth)
                array.SetRef("Expr",pattern);
            else if (FixedArrayPattern(array,init,scope,array,sm) is { } values)
                array.SetRef("Expr",values);
            else
                AddError($"VFE_UNSUPPORTED_ARRAY_INITIALIZER {pattern.File}:{pattern.LineNo} expected a complete positional, repeated or default pattern of constants for {array.Name}");
        }

        private UhdmNode CreatePort(UhdmNode inst, string name, long dir, UhdmNode sig, TypeInfo ti, long index, SyntaxNode syn, SourceManager sm)
        {
            var port = db.Create(UhdmObjectType.Port);
            port.Parent = inst;
            SetLoc(port, syn, sm);
            port.SetString("VpiName", name);
            port.SetInt("VpiDirection", dir);
            port.SetInt("VpiSize", ti.Width);
            port.SetInt("VpiPortIndex", index);
            if (ti.Typespec is not null) port.SetRef("Typespec", WrapRefTypespec(ti.Typespec, port));
            port.SetRef("Low_conn", MakeRefObj(name, sig, port));
            inst.AddListRef("Ports", port);
            return port;
        }

        private readonly HashSet<UhdmNode> foreachStorage = new(ReferenceEqualityComparer.Instance);

        private static int NetTypeFromToken(TokenKind kind) => kind switch
        {
            TokenKind.Supply0Keyword => UhdmVpi.VpiSupply0,
            TokenKind.Supply1Keyword => UhdmVpi.VpiSupply1,
            TokenKind.WOrKeyword => UhdmVpi.VpiWor,
            TokenKind.TriOrKeyword => UhdmVpi.VpiTriOr,
            TokenKind.WAndKeyword => UhdmVpi.VpiWand,
            TokenKind.TriAndKeyword => UhdmVpi.VpiTriAnd,
            TokenKind.Tri0Keyword => UhdmVpi.VpiTri0,
            TokenKind.Tri1Keyword => UhdmVpi.VpiTri1,
            TokenKind.TriKeyword => UhdmVpi.VpiTri,
            TokenKind.TriRegKeyword => UhdmVpi.VpiTriReg,
            TokenKind.UWireKeyword => UhdmVpi.VpiUwire,
            _ => UhdmVpi.VpiWire,
        };

        private void EmitSupplyDriver(UhdmNode owner, UhdmNode net, string name, TypeInfo ti, TokenKind netKind, DeclaratorSyntax decl, SourceManager sm)
        {
            uint w = (uint)Math.Max(1, ti.Width);
            var bits = netKind == TokenKind.Supply1Keyword ? ConstBits.Ones(w, ti.IsSigned) : ConstBits.Zero(w, ti.IsSigned);
            var ca = db.Create(UhdmObjectType.ContAssign);
            ca.Parent = owner;
            ca.SetBool("VpiNetDeclAssign", true);
            ca.SetInt("VpiStrength0", 128);
            ca.SetInt("VpiStrength1", 128);
            SetLoc(ca, decl, sm);
            ca.SetRef("Lhs", MakeRefObj(name, net, ca));
            var rhs = MakeBitsConst(in bits);
            rhs.Parent = ca;
            SetLoc(rhs, decl, sm);
            ca.SetRef("Rhs", rhs);
            owner.AddListRef(owner.ObjectType == UhdmObjectType.Package ? "Instance_items" : "Cont_assigns", ca);
        }

        private void LowerNetAlias(NetAliasSyntax na, ScopeContext scope, UhdmNode scopeNode, SourceManager sm)
        {
            var items = na.Nets.Nodes.ToArray();
            if (items.Length < 2)
            {
                AddError($"VFE_UNSUPPORTED_NET_ALIAS {scopeNode.File}:{sm.GetLineNumber(na.Keyword.Location)} expected at least two nets");
                return;
            }
            var resolved = new List<UhdmNode>(items.Length);
            long width = -1;
            foreach (var expr in items)
            {
                ExpressionSyntax inner = expr;
                while (inner is ParenthesizedExpressionSyntax pe) inner = pe.Expression;
                if (inner is not IdentifierNameSyntax id)
                {
                    var tok = expr.FirstToken() ?? na.Keyword;
                    AddError($"VFE_UNSUPPORTED_NET_ALIAS {scopeNode.File}:{sm.GetLineNumber(tok.Location)} expected whole net identifier");
                    return;
                }
                EnsureImplicitNetExpr(id, scope, scopeNode, sm);
                string nm = id.Identifier.ValueText;
                var target = scope.LookupDecl(nm);
                if (target is null || target.ObjectType != UhdmObjectType.LogicNet || sequenceAxes.ContainsKey(target))
                {
                    AddError($"VFE_UNSUPPORTED_NET_ALIAS {scopeNode.File}:{sm.GetLineNumber(id.Identifier.Location)} '{nm}' is not a scalar/vector logic net");
                    return;
                }
                long nw = Math.Max(1, target.GetFieldInt("VpiSize"));
                if (width < 0) width = nw;
                else if (width != nw)
                {
                    AddError($"VFE_UNSUPPORTED_NET_ALIAS {scopeNode.File}:{sm.GetLineNumber(id.Identifier.Location)} mismatched net width in alias for '{nm}'");
                    return;
                }
                resolved.Add(target);
            }
            for (int i = 0; i + 1 < resolved.Count; i++)
            {
                var ca = db.Create(UhdmObjectType.ContAssign);
                ca.Parent = scopeNode;
                SetLoc(ca, na, sm);
                ca.SetString("VpiValue", "alias");
                var lhs = MakeRefObj(resolved[i].Name, resolved[i], ca);
                var rhs = MakeRefObj(resolved[i + 1].Name, resolved[i + 1], ca);
                CheckModportWrite(lhs);
                CheckModportWrite(rhs);
                ca.SetRef("Lhs", lhs);
                ca.SetRef("Rhs", rhs);
                scopeNode.AddListRef(scopeNode.ObjectType == UhdmObjectType.Package ? "Instance_items" : "Cont_assigns", ca);
            }
        }

        private bool IsUnboundedExpr(ExpressionSyntax? expr, ScopeContext scope)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            if (expr is LiteralExpressionSyntax lit &&
                (lit.Kind == SyntaxKind.WildcardLiteralExpression || lit.Literal.Kind == TokenKind.Dollar))
                return true;
            if (expr is IdentifierNameSyntax id)
                return scope.LookupUnboundedParam(id.Identifier.ValueText);
            if (expr is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym, Separator.Kind: TokenKind.DoubleColon })
            {
                string pn = pkg.Identifier.ValueText, sn = sym.Identifier.ValueText;
                EnsurePackageElaborated(pn);
                return pkgUnboundedParams.TryGetValue(pn, out var up) && up.Contains(sn);
            }
            return false;
        }

        private void BindCallArguments(UhdmNode call, UhdmNode? targetTf, ArgumentListSyntax? arguments,
            ScopeContext scope, SourceManager sm, Func<ExpressionSyntax, UhdmNode>? customActual = null)
        {
            string list = call.ObjectType == UhdmObjectType.Extends ? "Arguments" : "Tf_call_args";   // extends holds what the base constructor gets
            if (targetTf is null)
            {
                if (arguments is null) return;
                foreach (var a in arguments.Parameters.Nodes)
                {
                    ExpressionSyntax? inner = a switch
                    {
                        OrderedArgumentSyntax oa => UnwrapPropExpr(oa.Expr),
                        NamedArgumentSyntax na => UnwrapPropExpr(na.Expr),
                        _ => null,
                    };
                    if (inner is not null)
                        call.AddListRef(list, customActual != null ? customActual(inner) : LowerExpr(inner, scope, call, sm));
                }
                return;
            }
            EnsureFunctionSignature(targetTf);
            var ioDecls = targetTf.GetFieldList("Io_decls");
            int formalCount = ioDecls.Count;
            var boundExpr = new ExpressionSyntax?[formalCount];
            var boundAssigned = new bool[formalCount];
            var explicitDefault = new bool[formalCount];
            List<ExpressionSyntax>? formatValues = formalCount > 0 && formatFormals.Contains(ioDecls[^1]) ? [] : null;
            if (arguments is not null)
            {
                int posIdx = 0;
                bool sawNamed = false;
                foreach (var a in arguments.Parameters.Nodes)
                {
                    switch (a)
                    {
                        case OrderedArgumentSyntax oa:
                            if (sawNamed)
                            {
                                AddError($"VFE_INVALID_CALL_ARGUMENT {call.File}:{call.LineNo} positional argument after named argument");
                                return;
                            }
                            if (posIdx >= formalCount && formatValues is not null && UnwrapPropExpr(oa.Expr) is { } formatValue)
                            {
                                formatValues.Add(formatValue);
                                break;
                            }
                            if (posIdx >= formalCount)
                            {
                                AddError($"VFE_INVALID_CALL_ARGUMENT {call.File}:{call.LineNo} too many arguments");
                                return;
                            }
                            boundExpr[posIdx] = UnwrapPropExpr(oa.Expr);
                            boundAssigned[posIdx] = true;
                            posIdx++;
                            break;
                        case EmptyArgumentSyntax:
                            if (sawNamed)
                            {
                                AddError($"VFE_INVALID_CALL_ARGUMENT {call.File}:{call.LineNo} positional argument after named argument");
                                return;
                            }
                            if (posIdx >= formalCount)
                            {
                                AddError($"VFE_INVALID_CALL_ARGUMENT {call.File}:{call.LineNo} too many arguments");
                                return;
                            }
                            explicitDefault[posIdx] = true;
                            boundAssigned[posIdx] = true;
                            posIdx++;
                            break;
                        case NamedArgumentSyntax na:
                            sawNamed = true;
                            string fname = na.Name.ValueText;
                            int matchIdx = -1;
                            for (int k = 0; k < formalCount; k++)
                            {
                                if (ioDecls[k].Name == fname) { matchIdx = k; break; }
                            }
                            if (matchIdx < 0)
                            {
                                AddError($"VFE_INVALID_CALL_ARGUMENT {call.File}:{call.LineNo} unknown formal argument '{fname}'");
                                return;
                            }
                            if (boundAssigned[matchIdx])
                            {
                                AddError($"VFE_INVALID_CALL_ARGUMENT {call.File}:{call.LineNo} duplicate argument for formal '{fname}'");
                                return;
                            }
                            boundAssigned[matchIdx] = true;
                            if (UnwrapPropExpr(na.Expr) is { } ne)
                                boundExpr[matchIdx] = ne;
                            else
                                explicitDefault[matchIdx] = true;
                            break;
                        default:
                            AddError($"VFE_INVALID_CALL_ARGUMENT {call.File}:{call.LineNo} unsupported argument form");
                            return;
                    }
                }
            }
            int lastProvided = -1;
            for (int i = formalCount - 1; i >= 0; i--)
            {
                if (boundAssigned[i]) { lastProvided = i; break; }
            }
            for (int i = 0; i < formalCount; i++)
            {
                if (formatValues is not null && i == formalCount - 1 && boundExpr[i] is { } format)
                {
                    call.AddListRef(list, FormatActual(format, formatValues, scope, call, sm));
                }
                else if (boundExpr[i] is { } actualExpr)
                {
                    call.AddListRef(list, LowerActual(actualExpr, ioDecls[i], scope, call, sm, customActual));
                }
                else if (formalDefaultAst.TryGetValue(ioDecls[i], out var def))
                {
                    var loweredDefault = sequenceFormals.Contains(ioDecls[i])
                        ? SequenceValue(def.Expr, PatternType(ioDecls[i].GetFieldRef("Typespec")), def.DefScope, call, def.Sm)
                        : LowerActual(def.Expr, ioDecls[i], def.DefScope, call, def.Sm, null);
                    if (targetTf.Name == "new" && targetTf.Parent?.ObjectType == UhdmObjectType.ClassDefn && ReadsObject(loweredDefault))
                    {
                        AddError($"VFE_UNSUPPORTED_DEFAULT_ARGUMENT {call.File}:{call.LineNo} default of constructor argument '{ioDecls[i].Name}' reads the object under construction");
                        return;
                    }
                    // "this" is the receiver there, not the caller. The simulator evaluates such a
                    // default from the formal, on the object the method is called on.
                    if (call.GetFieldRef("Prefix") is { } receiver && receiver is not {ObjectType:UhdmObjectType.RefObj,Name:"this" or "super"} &&
                        targetTf.Parent?.ObjectType == UhdmObjectType.ClassDefn && ReadsObject(loweredDefault))
                    {
                        loweredDefault = db.Create(UhdmObjectType.SysFuncCall);
                        loweredDefault.Parent = call;
                        loweredDefault.SetString("VpiName", "vfe.default_argument.1");
                    }
                    if (AddNamedFormals(call, ioDecls, i, boundExpr, loweredDefault, scope, sm, customActual, targetTf.Name == "new" && targetTf.Parent?.ObjectType == UhdmObjectType.ClassDefn) is not { } boundDefault) return;
                    call.AddListRef(list, boundDefault);
                }
                else if (builtinFormalDefaults.TryGetValue(ioDecls[i], out long defVal))
                {
                    var cDef = MakeUIntConst(defVal, 32, true);
                    cDef.Parent = call;
                    call.AddListRef(list, cDef);
                }
                else if (explicitDefault[i] || i < lastProvided)
                {
                    AddError($"VFE_INVALID_CALL_ARGUMENT {call.File}:{call.LineNo} missing required argument '{ioDecls[i].Name}'");
                    return;
                }
                else
                {
                    break;
                }
            }
        }

        // A default argument may name formals before its own, as UVM's uvm_report does. The caller has
        // no such names, so the marker carries each of those formals followed by its value in this call.
        private UhdmNode? AddNamedFormals(UhdmNode call, IReadOnlyList<UhdmNode> formals, int index, ExpressionSyntax?[] actuals,
            UhdmNode lowered, ScopeContext scope, SourceManager sm, Func<ExpressionSyntax, UhdmNode>? customActual, bool constructor)
        {
            var named = new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance);
            // The marker for a default that reads the object no longer holds its expression, and the
            // declaration's own copy cannot see a formal declared after it.
            foreach (var expression in new[] { formals[index].GetFieldRef("Expr"), lowered })
                FindFormals(expression, formals, named, new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance));
            if (named.Count == 0) return lowered;
            var marker = lowered;
            if (marker is not { ObjectType: UhdmObjectType.SysFuncCall, Name: "vfe.default_argument.1" })
            {
                marker = db.Create(UhdmObjectType.SysFuncCall);
                marker.Parent = call;
                marker.SetString("VpiName", "vfe.default_argument.1");
            }
            for (int k = 0; k < formals.Count; k++)
            {
                if (!named.Contains(formals[k])) continue;
                string where = $"{call.File}:{call.LineNo} default of argument '{formals[index].Name}'";
                if (k >= index)
                {
                    AddError($"VFE_INVALID_CALL_ARGUMENT {where} needs '{formals[k].Name}', which does not come before it");
                    return null;
                }
                UhdmNode value;
                if (constructor)
                {
                    // Reuse the already lowered argument. Require a reader that binds
                    // constructor temporaries when replaying the expression is unsafe.
                    if (actuals[k] is { } input && !IsPureReadExpr(input))
                        marker.SetString("VpiName", "vfe.constructor_default.1");
                    value = call.GetFieldList(call.ObjectType == UhdmObjectType.Extends ? "Arguments" : "Tf_call_args")[k];
                }
                else if (actuals[k] is { } actual)
                {
                    // The value is computed for the formal and again for the default.
                    if (!IsPureReadExpr(actual))
                    {
                        AddError($"VFE_UNSUPPORTED_DEFAULT_ARGUMENT {where} needs '{formals[k].Name}', whose actual calls a function or has side effects. Store it in a variable first");
                        return null;
                    }
                    value = LowerActual(actual, formals[k], scope, call, sm, customActual);
                }
                else value = call.GetFieldList(call.ObjectType == UhdmObjectType.Extends ? "Arguments" : "Tf_call_args")[k];
                marker.AddListRef("Tf_call_args", MakeRefObj(formals[k].Name, formals[k], marker));
                marker.AddListRef("Tf_call_args", value);
            }
            return marker;
        }

        private static void FindFormals(UhdmNode? node, IReadOnlyList<UhdmNode> formals, HashSet<UhdmNode> named, HashSet<UhdmNode> seen)
        {
            if (node is null || !seen.Add(node)) return;
            foreach (ref readonly var slot in node.SetSlots)
            {
                if (slot.Ref is UhdmNode target) Follow(target);
                else if (slot.Ref is IEnumerable<UhdmNode> targets)
                    foreach (var item in targets) Follow(item);
            }
            void Follow(UhdmNode target)
            {
                if (formals.Contains(target)) named.Add(target);
                // A select of a select belongs to the expression around both.
                else if (target.Parent == node || target.ObjectType is UhdmObjectType.BitSelect or UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect or
                    UhdmObjectType.VarSelect or UhdmObjectType.HierPath) FindFormals(target, formals, named, seen);
            }
        }

        // Whether an expression names a member of the object whose method evaluates it.
        private static bool ReadsObject(UhdmNode? node, int depth = 0)
        {
            if (node == null || depth > 4000) return false;
            static bool Member(UhdmNode? declaration) =>
                declaration is { Parent.ObjectType: UhdmObjectType.ClassDefn } && declaration.GetFieldBool("VpiAutomatic");
            if (node is { ObjectType: UhdmObjectType.RefObj, Name: "this" or "super" } ||
                node.ObjectType == UhdmObjectType.RefObj && Member(node.GetFieldRef("Actual_group")) ||
                node.ObjectType == UhdmObjectType.FuncCall && Member(node.GetFieldRef("Function"))) return true;
            return ReadsObject(node.GetFieldRef("Prefix"), depth + 1) || ReadsObject(node.GetFieldRef("VpiIndex"), depth + 1) ||
                node.ObjectType is UhdmObjectType.BitSelect or UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect &&
                    ReadsObject(node.GetFieldRef("Actual_group"), depth + 1) ||
                new[] { "Operands", "Tf_call_args", "Path_elems" }.Any(list => node.GetFieldList(list).Any(child => ReadsObject(child, depth + 1)));
        }

        private UhdmNode MakeRefObj(string name, UhdmNode? actual, UhdmNode parent)
        {
            var r = db.Create(UhdmObjectType.RefObj);
            r.Parent = parent;
            // Follow the private storage name of a lowered foreach iterator.
            if (actual!=null && foreachStorage.Contains(actual))
                name=actual.Name;
            r.SetString("VpiName", name);
            if (actual is not null)
            {
                if (detachedFork is not null) CheckDetachedReference(actual, parent);
                r.SetRef("Actual_group", actual);
                if (actual.ObjectType == UhdmObjectType.Parameter)
                {
                    long sz = actual.GetFieldInt("VpiSize");
                    if (sz > 0) r.SetInt("VpiSize", sz);
                }
            }
            return r;
        }
        private bool TryEvalInstanceArrayRange(HierarchicalInstanceSyntax instSyn, ScopeContext scope, out long left, out long right)
        {
            left = right = 0;
            if (instSyn.Decl is not { Dimensions.Items.Length: 1 } dn) return false;
            if (EvalDimRange(dn.Dimensions[0], scope, allowZeroCount: false) is not (long l, long r)) return false;
            long count = Math.Abs(l - r) + 1;
            if (count <= 0 || count > 65536) return false;
            left = l;
            right = r;
            return true;
        }

        private long InferPrimTermWidth(ExpressionSyntax expr, ScopeContext scope, SourceManager sm)
        {
            switch (expr)
            {
                case ParenthesizedExpressionSyntax pe:
                    return InferPrimTermWidth(pe.Expression, scope, sm);
                case ConcatenationExpressionSyntax cc:
                {
                    long sum = 0;
                    foreach (var item in cc.Expressions.Nodes)
                    {
                        long w = InferPrimTermWidth(item, scope, sm);
                        if (w <= 0) return 0;
                        sum += w;
                    }
                    return sum;
                }
                case PrefixUnaryExpressionSyntax pu when pu.Kind is SyntaxKind.UnaryBitwiseNotExpression:
                    return InferPrimTermWidth(pu.Operand, scope, sm);
                case MultipleConcatenationExpressionSyntax mce when EvalConst(mce.Expression, scope) is long rc && rc > 0:
                    return rc * InferPrimTermWidth(mce.Concatenation, scope, sm);
                case ElementSelectExpressionSyntax ese when ese.Select.Selector is BitSelectSyntax:
                    return TryInferExprType(ese, scope, null, sm) is { Width: > 0 } bti ? bti.Width : 1;
                case ElementSelectExpressionSyntax ese when ese.Select.Selector is RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } rs
                    && EvalConst(rs.Left, scope) is long lv && EvalConst(rs.Right, scope) is long rv:
                    return Math.Abs(lv - rv) + 1;
                case ElementSelectExpressionSyntax ese when ese.Select.Selector is RangeSelectSyntax { Kind: SyntaxKind.AscendingRangeSelect or SyntaxKind.DescendingRangeSelect } irs
                    && EvalConst(irs.Right, scope) is long rw && rw > 0:
                    return rw;
                case IdentifierNameSyntax id when scope.LookupDeclType(id.Identifier.ValueText) is TypeInfo dt && dt.Width > 0:
                    return dt.Width;
                default:
                    return TryInferExprType(expr, scope, null, sm) is { Width: > 0 } ti ? ti.Width : 0;
            }
        }

        private UhdmNode LowerPrimTermBit(ExpressionSyntax expr, long exprW, int bitFromLsb, int count,
            ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (count <= 1 || exprW == 1)
                return LowerExpr(expr, scope, parent, sm);
            if (expr is ParenthesizedExpressionSyntax pe)
                return LowerPrimTermBit(pe.Expression, exprW, bitFromLsb, count, scope, parent, sm);
            if (expr is ConcatenationExpressionSyntax cc)
            {
                var items = cc.Expressions.Nodes.ToList();
                long accW = 0;
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    long ow = InferPrimTermWidth(items[i], scope, sm);
                    if (ow <= 0) break;
                    if (bitFromLsb < accW + ow)
                        return LowerPrimTermBit(items[i], ow, (int)(bitFromLsb - accW), (int)ow, scope, parent, sm);
                    accW += ow;
                }
            }
            if (expr is ElementSelectExpressionSyntax ese &&
                ese.Select.Selector is RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } rs &&
                EvalConst(rs.Left, scope) is long lv && EvalConst(rs.Right, scope) is long rv)
            {
                long bitIdx = lv >= rv ? (rv + bitFromLsb) : (rv - bitFromLsb);
                var bs = db.Create(UhdmObjectType.BitSelect);
                bs.Parent = parent;
                SetLoc(bs, expr, sm);
                var baseNode = LowerExpr(ese.Left, scope, bs, sm);
                if (baseNode.ObjectType == UhdmObjectType.RefObj)
                {
                    bs.SetString("VpiName", baseNode.Name);
                    if (baseNode.GetFieldRef("Actual_group") is { } ag) bs.SetRef("Actual_group", ag);
                }
                else
                {
                    bs.SetRef("Actual_group", baseNode);
                }
                var idxC = MakeUIntConst(bitIdx, isSigned: bitIdx < 0);
                idxC.Parent = bs;
                bs.SetRef("VpiIndex", idxC);
                return bs;
            }
            if (expr is IdentifierNameSyntax id && scope.LookupDeclType(id.Identifier.ValueText) is TypeInfo dt && dt.Width == count)
            {
                long r0 = dt.HasExplicitRange ? dt.Right : 0;
                long l0 = dt.HasExplicitRange ? dt.Left : (count - 1);
                long bitIdx = l0 >= r0 ? (r0 + bitFromLsb) : (r0 - bitFromLsb);
                var bs = db.Create(UhdmObjectType.BitSelect);
                bs.Parent = parent;
                SetLoc(bs, expr, sm);
                bs.SetString("VpiName", id.Identifier.ValueText);
                if (scope.LookupDecl(id.Identifier.ValueText) is { } dn) bs.SetRef("Actual_group", dn);
                var idxC = MakeUIntConst(bitIdx, isSigned: bitIdx < 0);
                idxC.Parent = bs;
                bs.SetRef("VpiIndex", idxC);
                return bs;
            }
            var wrap = db.Create(UhdmObjectType.BitSelect);
            wrap.Parent = parent;
            SetLoc(wrap, expr, sm);
            var inner = LowerExpr(expr, scope, wrap, sm);
            wrap.SetRef("Actual_group", inner);
            var bi = MakeUIntConst(bitFromLsb);
            bi.Parent = wrap;
            wrap.SetRef("VpiIndex", bi);
            return wrap;
        }

        private void LowerPrimitiveInstantiation(PrimitiveInstantiationSyntax pi, ScopeContext scope, UhdmNode owner, SourceManager sm)
        {
            string kindName = pi.Type.ValueText;
            if (udpDefnNodes.TryGetValue(kindName, out var udpDef))
            {
                LowerUdpInstances(kindName, udpDef, pi.Delay, pi.Instances, scope, owner, sm);
                return;
            }
            if (!udpDefnNodes.ContainsKey(kindName) && udps.ContainsKey(kindName) && designNode is not null)
            {
                ElaborateUdpDefinitions(designNode);
                if (udpDefnNodes.TryGetValue(kindName, out var udpDefLoaded))
                {
                    LowerUdpInstances(kindName, udpDefLoaded, pi.Delay, pi.Instances, scope, owner, sm);
                    return;
                }
            }

            bool multiOutLastIn = kindName is "buf" or "not";
            bool allOut = kindName is "pullup" or "pulldown";
            foreach (var instSyn in pi.Instances.Nodes)
            {
                var conns = instSyn.Connections.Nodes.ToList();
                bool isArray = TryEvalInstanceArrayRange(instSyn, scope, out long arrL, out long arrR);
                int count = isArray ? (int)(Math.Abs(arrL - arrR) + 1) : 1;
                var termExprs = new ExpressionSyntax?[conns.Count];
                var termWidths = new long[conns.Count];
                for (int idx = 0; idx < conns.Count; idx++)
                {
                    var expr = conns[idx] is OrderedPortConnectionSyntax opc ? UnwrapPropExpr(opc.Expr) : null;
                    termExprs[idx] = expr;
                    if (expr is not null)
                    {
                        EnsureImplicitNetExpr(expr, scope, owner, sm);
                        if (isArray) termWidths[idx] = InferPrimTermWidth(expr, scope, sm);
                    }
                }
                for (int k = 0; k < count; k++)
                {
                    var gate = db.Create(UhdmObjectType.Gate);
                    gate.Parent = owner;
                    SetLoc(gate, instSyn, sm);
                    string baseName = instSyn.Decl is { } dn && !dn.Name.IsEmpty ? dn.Name.ValueText : $"_prim_{gate.UhdmId}";
                    string instName = isArray ? $"{baseName}[{(arrL >= arrR ? arrR + k : arrR - k)}]" : baseName;
                    gate.SetString("VpiDefName", kindName);
                    gate.SetString("VpiName", instName);
                    gate.SetString("VpiFullName", scope.HierPath + "." + instName);
                    if (pi.Delay is not null) AttachDriverDelay(gate, pi.Delay, scope, sm, false);
                    AttachDriveStrength(gate, pi.Strength);
                    if (kindName == "pullup" && gate.GetFieldInt("VpiStrength1") == 0)
                    {
                        gate.SetInt("VpiStrength0", 1);
                        gate.SetInt("VpiStrength1", 32);
                    }
                    else if (kindName == "pulldown" && gate.GetFieldInt("VpiStrength0") == 0)
                    {
                        gate.SetInt("VpiStrength0", 32);
                        gate.SetInt("VpiStrength1", 1);
                    }

                    for (int idx = 0; idx < conns.Count; idx++)
                    {
                        var expr = termExprs[idx];
                        if (expr is null) continue;
                        var term = db.Create(UhdmObjectType.PrimTerm);
                        term.Parent = gate;
                        SetLoc(term, conns[idx], sm);
                        term.SetInt("VpiTermIndex", idx);
                        int dir = allOut
                            ? UhdmVpi.VpiOutput
                            : multiOutLastIn
                                ? (idx == conns.Count - 1 ? UhdmVpi.VpiInput : UhdmVpi.VpiOutput)
                                : (idx == 0 ? UhdmVpi.VpiOutput : UhdmVpi.VpiInput);
                        term.SetInt("VpiDirection", dir);
                        term.SetRef("Expr", isArray
                            ? LowerPrimTermBit(expr, termWidths[idx], k, count, scope, term, sm)
                            : LowerExpr(expr, scope, term, sm));
                        gate.AddListRef("Prim_terms", term);
                    }
                    owner.AddListRef("Primitives", gate);
                }
            }
        }

        private void LowerUdpInstances(string udpName, UhdmNode udpDef, TimingControlSyntax? delay,
            SeparatedSyntaxList<HierarchicalInstanceSyntax> instances, ScopeContext scope, UhdmNode owner, SourceManager sm)
        {
            foreach (var instSyn in instances.Nodes)
            {
                var conns = instSyn.Connections.Nodes.ToList();
                bool isArray = TryEvalInstanceArrayRange(instSyn, scope, out long arrL, out long arrR);
                int count = isArray ? (int)(Math.Abs(arrL - arrR) + 1) : 1;
                var termExprs = new ExpressionSyntax?[conns.Count];
                var termWidths = new long[conns.Count];
                for (int idx = 0; idx < conns.Count; idx++)
                {
                    var expr = conns[idx] is OrderedPortConnectionSyntax opc ? UnwrapPropExpr(opc.Expr) : null;
                    termExprs[idx] = expr;
                    if (expr is not null)
                    {
                        EnsureImplicitNetExpr(expr, scope, owner, sm);
                        if (isArray) termWidths[idx] = InferPrimTermWidth(expr, scope, sm);
                    }
                }
                for (int k = 0; k < count; k++)
                {
                    var udp = db.Create(UhdmObjectType.Udp);
                    udp.Parent = owner;
                    SetLoc(udp, instSyn, sm);
                    string baseName = instSyn.Decl is { } dn && !dn.Name.IsEmpty ? dn.Name.ValueText : $"_udp_{udp.UhdmId}";
                    string instName = isArray ? $"{baseName}[{(arrL >= arrR ? arrR + k : arrR - k)}]" : baseName;
                    udp.SetString("VpiDefName", udpName);
                    udp.SetString("VpiName", instName);
                    udp.SetString("VpiFullName", scope.HierPath + "." + instName);
                    udp.SetRef("Udp_defn", udpDef);
                    if (delay is not null) AttachDriverDelay(udp, delay, scope, sm, false);

                    for (int idx = 0; idx < conns.Count; idx++)
                    {
                        var expr = termExprs[idx];
                        if (expr is null) continue;
                        var term = db.Create(UhdmObjectType.PrimTerm);
                        term.Parent = udp;
                        SetLoc(term, conns[idx], sm);
                        term.SetInt("VpiTermIndex", idx);
                        term.SetInt("VpiDirection", idx == 0 ? UhdmVpi.VpiOutput : UhdmVpi.VpiInput);
                        term.SetRef("Expr", isArray
                            ? LowerPrimTermBit(expr, termWidths[idx], k, count, scope, term, sm)
                            : LowerExpr(expr, scope, term, sm));
                        udp.AddListRef("Prim_terms", term);
                    }
                    owner.AddListRef("Primitives", udp);
                }
            }
        }
    }
}
