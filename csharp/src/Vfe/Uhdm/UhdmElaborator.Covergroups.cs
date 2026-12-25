using System.Globalization;
using System.Text;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

/// <summary>
/// Functional coverage (IEEE 1800-2023 clause 19). A covergroup is rewritten into ordinary classes and functions before
/// elaboration, so that every backend counts its bins. One that uses something not listed in <c>CovergroupWriter</c>
/// keeps methods that do nothing, and a warning says so.
/// </summary>
public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        private int covergroupScopes;
        private readonly Dictionary<SourceLocation, string> uncountedCovergroups = [];

        private sealed class UncountedException(string reason) : Exception(reason);

        /// <summary>The start of the name of the type of a covergroup that is declared in a class.</summary>
        private const string EmbeddedPrefix = "vfe_covergroup_";

        /// <summary>Replaces the covergroups of a module, interface, program or package that VeloSim can count.</summary>
        private ModuleDeclarationSyntax LowerCovergroups(ModuleDeclarationSyntax module, SourceManager sm) =>
            LowerCovergroups(module.Members.Items, module.Kind == SyntaxKind.PackageDeclaration, sm) is { } members
                ? new ModuleDeclarationSyntax(module.Kind, module.Attributes, module.Header, new SyntaxList<MemberSyntax>(members), module.Endmodule, module.BlockName)
                : module;

        private static bool HasCovergroup(ClassDeclarationSyntax type) =>
            type.Items.Items.Any(m => m is CovergroupDeclarationSyntax || m is ClassDeclarationSyntax nested && HasCovergroup(nested));

        /// <summary>The members of one scope with ordinary classes in place of its covergroups, or null when it has none.</summary>
        private List<MemberSyntax>? LowerCovergroups(IReadOnlyCollection<MemberSyntax> source, bool package, SourceManager sm)
        {
            if (!source.Any(m => m is CovergroupDeclarationSyntax || m is ClassDeclarationSyntax type && HasCovergroup(type) || IsGenerate(m))) return null;
            string prefix = "vfe_cov" + (covergroupScopes++).ToString(CultureInfo.InvariantCulture);
            bool runtime = false;
            var members = new List<MemberSyntax>();
            foreach (var member in source)
            {
                if (member is ClassDeclarationSyntax type && HasCovergroup(type))
                {
                    AddRuntime(type.ClassKeyword.Location);
                    members.Add(LowerCovergroups(type, prefix, sm));
                    continue;
                }
                if (IsGenerate(member))
                {
                    members.Add(LowerGenerate(member, sm));
                    continue;
                }
                if (member is not CovergroupDeclarationSyntax cg || cg.Name.ValueText.Length == 0 || HasMethod(cg))
                {
                    members.Add(member);
                    continue;
                }
                try
                {
                    string text = new CovergroupWriter(cg, prefix, package, null).Write();
                    AddRuntime(cg.Covergroup.Location);
                    members.AddRange(ParseGenerated(text, cg.Covergroup.Location, sm));
                }
                catch (UncountedException e)
                {
                    uncountedCovergroups[cg.Name.Location] = e.Message;
                    members.Add(member);
                }
            }
            return members;

            void AddRuntime(SourceLocation at)
            {
                if (!runtime) members.AddRange(ParseGenerated(CoverageRuntime.Replace("RT_", prefix + "_", StringComparison.Ordinal), at, sm));
                runtime = true;
            }
        }

        private static bool IsGenerate(MemberSyntax member) =>
            member is GenerateBlockSyntax or GenerateRegionSyntax or LoopGenerateSyntax or IfGenerateSyntax or CaseGenerateSyntax;

        // Every generate block is a scope of its own. Nodes without a covergroup stay the same objects.
        private MemberSyntax LowerGenerate(MemberSyntax member, SourceManager sm)
        {
            switch (member)
            {
                case GenerateBlockSyntax block when LowerCovergroups(block.Members.Items, false, sm) is { } members && !Same(members, block.Members.Items):
                    return new GenerateBlockSyntax(block.Attributes, block.Label, block.Begin, block.BeginName, new SyntaxList<MemberSyntax>(members), block.End, block.EndName);
                case GenerateRegionSyntax region when LowerCovergroups(region.Members.Items, false, sm) is { } members && !Same(members, region.Members.Items):
                    return new GenerateRegionSyntax(region.Attributes, region.Keyword, new SyntaxList<MemberSyntax>(members), region.Endgenerate);
                case LoopGenerateSyntax loop when LowerGenerate(loop.Block, sm) is var body && body != loop.Block:
                    return new LoopGenerateSyntax(loop.Attributes, loop.Keyword, loop.OpenParen, loop.Genvar, loop.Identifier, loop.EqualsToken, loop.InitialExpr, loop.Semi1,
                        loop.StopExpr, loop.Semi2, loop.IterationExpr, loop.CloseParen, body);
                case IfGenerateSyntax choice:
                {
                    var taken = LowerGenerate(choice.Block, sm);
                    var other = choice.ElseClause;
                    if (other?.Clause is MemberSyntax clause && LowerGenerate(clause, sm) is var lowered && lowered != clause)
                        other = new ElseClauseSyntax(other.ElseKeyword, lowered);
                    return taken == choice.Block && other == choice.ElseClause ? choice :
                        new IfGenerateSyntax(choice.Attributes, choice.Keyword, choice.OpenParen, choice.Condition, choice.CloseParen, taken, other);
                }
                case CaseGenerateSyntax choice:
                {
                    var items = choice.Items.Items.Select(item => item switch
                    {
                        StandardCaseItemSyntax { Clause: MemberSyntax clause } plain when LowerGenerate(clause, sm) is var lowered && lowered != clause =>
                            new StandardCaseItemSyntax(plain.Expressions, plain.Colon, lowered),
                        DefaultCaseItemSyntax { Clause: MemberSyntax clause } plain when LowerGenerate(clause, sm) is var lowered && lowered != clause =>
                            new DefaultCaseItemSyntax(plain.DefaultKeyword, plain.Colon, lowered),
                        _ => item,
                    }).ToArray();
                    return Same(items, choice.Items.Items) ? choice :
                        new CaseGenerateSyntax(choice.Attributes, choice.Keyword, choice.OpenParen, choice.Condition, choice.CloseParen, new SyntaxList<CaseItemSyntax>(items), choice.EndCase);
                }
                default: return member;
            }
            static bool Same<T>(IReadOnlyCollection<T> a, IReadOnlyCollection<T> b) where T : class => a.Count == b.Count && a.Zip(b).All(p => ReferenceEquals(p.First, p.Second));
        }

        // A method inside a covergroup is illegal and is reported where the declaration stays.
        private static bool HasMethod(CovergroupDeclarationSyntax cg) =>
            cg.Members.Items.Any(m => m is FunctionDeclarationSyntax or ClassMethodDeclarationSyntax or ClassMethodPrototypeSyntax);

        // A covergroup in a class declares a variable of a type without a name (19.4). The type becomes a nested class that keeps
        // the object it belongs to, and methods of that object read the values, so that they see its members.
        private ClassDeclarationSyntax LowerCovergroups(ClassDeclarationSyntax type, string prefix, SourceManager sm)
        {
            var members = new List<MemberSyntax>();
            foreach (var member in type.Items.Items)
            {
                if (member is ClassDeclarationSyntax nested && HasCovergroup(nested)) members.Add(LowerCovergroups(nested, prefix, sm));
                else if (member is CovergroupDeclarationSyntax cg && cg.Name.ValueText.Length > 0 && !HasMethod(cg))
                {
                    var at = cg.Covergroup.Location;
                    string text;
                    try
                    {
                        text = new CovergroupWriter(cg, prefix, false, type).Write();
                        members.AddRange(ParseEmbedded(text, at));
                    }
                    catch (UncountedException e)
                    {
                        uncountedCovergroups[cg.Name.Location] = e.Message;
                        WarnUncounted(cg, sm);
                        try { members.AddRange(ParseEmbedded(new CovergroupWriter(cg, prefix, false, type).WriteUncounted(), at)); }
                        catch (UncountedException) { members.Add(member); }
                    }
                }
                else members.Add(member);
            }
            return new ClassDeclarationSyntax(type.Attributes, type.VirtualOrInterface, type.ClassKeyword, type.FinalSpecifier, type.Name, type.Parameters,
                type.ExtendsClause, type.ImplementsClause, type.Semi, new SyntaxList<MemberSyntax>(members), type.EndClass, type.EndBlockName);

            // Class members need a class around them to be parsed as such.
            IEnumerable<MemberSyntax> ParseEmbedded(string text, SourceLocation at) =>
                ParseGenerated($"class vfe_members ; {text}\nendclass", at, sm).OfType<ClassDeclarationSyntax>().Single().Items.Items;
        }

        private readonly Dictionary<CompilationUnitSyntax, List<MemberSyntax>> unitMembers = [];

        // An anonymous program (IEEE 1800-2023 24.7) declares its items in the
        // enclosing compilation unit, without a scope of its own.
        private List<MemberSyntax> UnitMembers(CompilationUnitSyntax unit, SourceManager sm)
        {
            if (unitMembers.TryGetValue(unit, out var known)) return known;
            var members = unit.Members.Items.SelectMany(member => member is AnonymousProgramSyntax program ? program.Members.Items : [member]).ToList();
            members = LowerNetTypes(unit, members, sm);
            return unitMembers[unit] = LowerCovergroups(members, true, sm) ?? members;
        }

        private IEnumerable<MemberSyntax> ParseGenerated(string text, SourceLocation at, SourceManager sm)
        {
            // The name keeps the generated lines out of code coverage reports of the user's file.
            string name = $"<covergroup {sm.GetFileName(at)}>";
            var buffer = sm.AssignTextWithName(name, "\n" + text + "\n");
            sm.AddLineDirective(new SourceLocation(buffer.Id, 0), sm.GetLineNumber(at), name, 0);
            var tree = SyntaxTree.FromBuffer(buffer, sm, options.ParseOptions);
            if (tree.Root is not CompilationUnitSyntax unit || tree.Diagnostics.HasErrors)
                throw new UncountedException("an expression in it cannot be moved into a function");
            return unit.Members.Items;
        }

        // A covergroup of a class is created by the class's own constructor (19.4) and gets the object that it covers.
        private static ArgumentListSyntax? WithCoveredObject(NewClassExpressionSyntax create, UhdmNode? type)
        {
            if (type?.Name.Contains("::" + EmbeddedPrefix, StringComparison.Ordinal) != true) return create.ArgList;
            var at = create.FirstToken()!.Location;
            var self = new KeywordNameSyntax(SyntaxKind.ThisHandle, MakeToken(TokenKind.ThisKeyword, "this", at));
            List<SyntaxElement<ArgumentSyntax>> items = [new OrderedArgumentSyntax(new SimplePropertyExprSyntax(new SimpleSequenceExprSyntax(self, null)))];
            foreach (var argument in create.ArgList?.Parameters.Nodes ?? [])
            {
                items.Add(MakeToken(TokenKind.Comma, ",", at));
                items.Add(argument);
            }
            return new ArgumentListSyntax(MakeToken(TokenKind.OpenParenthesis, "(", at), new SeparatedSyntaxList<ArgumentSyntax>(items.ToArray()), MakeToken(TokenKind.CloseParenthesis, ")", at));
        }

        private void WarnUncounted(CovergroupDeclarationSyntax cg, SourceManager sm)
        {
            var at = cg.Name.Location;
            string reason = uncountedCovergroups.TryGetValue(at, out var known) ? known : "it stands where no class can be declared";
            string message = $"Warning: {sm.GetFileName(at)}:{sm.GetLineNumber(at)}: VFE_COVERGROUP_NOT_COUNTED covergroup " +
                $"'{cg.Name.ValueText}' is not counted: {reason}";
            if (!db.SeverityMessages.Contains(message)) db.SeverityMessages.Add(message);
        }

        // $vfe_cover_type(point, value) in generated code tells a coverpoint about the type of its value.
        private SyntaxTree? ExpandCoverType(ExpressionSyntax expression, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (expression is not InvocationExpressionSyntax { Left: SystemNameSyntax { SystemIdentifier.ValueText: "$vfe_cover_type" } } call ||
                call.Arguments?.Parameters.Nodes.ToArray() is not [OrderedArgumentSyntax target, OrderedArgumentSyntax value] ||
                UnwrapPropExpr(value.Expr) is not { } operand) return null;
            string point = CovergroupWriter.Text(target.Expr);
            var type = TryInferExprType(operand, scope, parent, sm);
            var text = new StringBuilder("begin ");
            if (type is not { } t || t.Width is < 1 or > 64 || t.VarKind is UhdmObjectType.RealVar or UhdmObjectType.ShortRealVar or
                UhdmObjectType.StringVar or UhdmObjectType.ClassVar || t.AliasKind is not null || t.AliasDims is not null || t.AliasRange is not null)
            {
                var at = call.FirstToken()!.Location;
                db.SeverityMessages.Add($"Warning: {sm.GetFileName(at)}:{sm.GetLineNumber(at)}: VFE_COVERPOINT_NOT_COUNTED " +
                    $"coverpoint '{point.Replace("vfe_self . ", "", StringComparison.Ordinal)}' needs an integral value of 1 to 64 bits");
                text.Append(CultureInfo.InvariantCulture, $"{point} . vfe_counted = 0 ; ");
            }
            else
            {
                text.Append(CultureInfo.InvariantCulture, $"{point} . vfe_shape ( {t.Width} , {(t.IsSigned ? 1 : 0)} ) ; ");
                if (t.Typespec is { ObjectType: UhdmObjectType.EnumTypespec } labels)
                    foreach (var label in labels.GetFieldList("Enum_consts"))
                        if (EnumLabelValue(label) is long number)
                            text.Append(CultureInfo.InvariantCulture, $"{point} . vfe_members . push_back ( 64'd{(ulong)number} ) ; ");
            }
            return SyntaxTree.ParseStatement(text.Append("end").ToString(), options.ParseOptions);
        }

        // The value as a coverpoint of the label's type holds it. A label with X or Z has none.
        private static long? EnumLabelValue(UhdmNode label)
        {
            string text = label.GetFieldString("VpiValue") ?? "";
            string digits = text[(text.IndexOf(':') + 1)..];
            try
            {
                return text.Split(':')[0] switch
                {
                    "UINT" => long.Parse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
                    "HEX" => long.Parse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    "BIN" => Convert.ToInt64(digits, 2),
                    _ => null,
                };
            }
            catch (Exception e) when (e is FormatException or OverflowException) { return null; }
        }

        /// <summary>
        /// Writes one covergroup as SystemVerilog. It takes coverpoints with value, range, wildcard, default, ignored, illegal and
        /// transition bins, bin arrays, <c>with</c> filters, <c>iff</c>, options, crosses and their bins, arguments,
        /// <c>with function sample</c> and a clocking event.
        /// </summary>
        private sealed class CovergroupWriter(CovergroupDeclarationSyntax cg, string prefix, bool package, ClassDeclarationSyntax? owner)
        {
            private readonly StringBuilder classes = new(), fields = new(), create = new(), setup = new(), finish = new(), sample = new();
            private readonly string name = cg.Name.ValueText;
            private readonly string type = (owner is null ? "" : EmbeddedPrefix) + cg.Name.ValueText;
            private readonly Dictionary<string, string> points = [], implicitPoints = [];
            private readonly HashSet<string> formalNames = [];
            private int unnamed;

            private static readonly HashSet<string> Reserved = ["option", "type_option", "sample", "start", "stop", "get_coverage", "get_inst_coverage", "set_inst_name"];

            public static string Text(SyntaxNode? node)
            {
                var words = new StringBuilder();
                if (node is not null) SyntaxPrinter.VisitTokens(node, token => { if (!token.IsEmpty) words.Append(token.RawText).Append(' '); });
                return words.ToString().TrimEnd();
            }

            private sealed record Formal(string Type, string Name, string Default);

            private static List<Formal> Formals(FunctionPortListSyntax? list)
            {
                List<Formal> formals = [];
                string type = "logic";
                if (list is null) return formals;
                foreach (var item in list.Ports.Nodes)
                {
                    if (item is not FunctionPortSyntax port) throw new UncountedException("an argument has no plain declaration");
                    if (port.Direction.Kind is TokenKind.RefKeyword or TokenKind.OutputKeyword or TokenKind.InOutKeyword)
                        throw new UncountedException("it has an argument that is not an input");
                    if (Text(port.DataType) is { Length: > 0 } declared) type = declared.StartsWith('[') || declared is "signed" or "unsigned" ? "logic " + declared : declared;
                    if (port.Declarator.Dimensions.Items.Length > 0) throw new UncountedException("it has an array argument");
                    formals.Add(new(type, port.Declarator.Name.RawText, Text(port.Declarator.Initializer)));
                }
                return formals;
            }

            private static string Declare(IEnumerable<Formal> formals) =>
                string.Concat(formals.Select(f => $", input {f.Type} {f.Name}"));

            private static string Pass(IEnumerable<Formal> formals) => string.Concat(formals.Select(f => ", " + f.Name));

            public string Write()
            {
                if (cg.Extends.Kind == TokenKind.ExtendsKeyword) throw new UncountedException("it extends another covergroup");
                var formals = Formals(cg.PortList);
                List<Formal> sampled = [];
                formalNames.UnionWith(formals.Select(f => f.Name));
                string always = "";
                switch (cg.Event)
                {
                    case null: break;
                    case WithFunctionSampleSyntax with: sampled = Formals(with.PortList); break;
                    case BlockCoverageEventSyntax: throw new UncountedException("it is sampled by the start or end of a block");
                    default:
                        if (package) throw new UncountedException("a package cannot hold the process that samples it");
                        bool usesFormal = false;
                        SyntaxPrinter.VisitTokens(cg.Event, token => usesFormal |= formals.Any(f => f.Name == token.RawText));
                        if (usesFormal) throw new UncountedException("its clocking event depends on an argument");
                        if (owner is not null) finish.Append(CultureInfo.InvariantCulture, $"fork forever begin {Text(cg.Event)} ; vfe_self . sample ( ) ; end join_none\n");
                        else always = $"always {Text(cg.Event)} foreach ( {name} :: vfe_all [ vfe_i ] ) {prefix}_sample_{name} ( {name} :: vfe_all [ vfe_i ] ) ;\n";
                        break;
                }
                // Options may stand after the coverpoints that take their defaults from them.
                foreach (var option in cg.Members.Items.OfType<CoverageOptionSyntax>()) setup.Append("vfe_self . ").Append(Text(option.Expr)).Append(" ;\n");
                // A cross samples what its coverpoints have just seen.
                foreach (var member in cg.Members.Items.OrderBy(m => m is CoverCrossSyntax))
                    switch (member)
                    {
                        case CoverageOptionSyntax or EmptyMemberSyntax: break;
                        case CoverpointSyntax point: Point(point); break;
                        case CoverCrossSyntax cross: Cross(cross); break;
                        default: throw new UncountedException("it has a member of an unknown kind");
                    }

                string stored = string.Concat(formals.Select(f => $"{f.Type} vfe_f_{f.Name} ;\n"));
                string store = string.Concat(formals.Select(f => $"this . vfe_f_{f.Name} = {f.Name} ;\n"));
                string load = string.Concat(formals.Select(f => $"automatic {f.Type} {f.Name} = vfe_self . vfe_f_{f.Name} ;\n"));
                string unset = string.Concat(sampled.Where(s => formals.All(f => f.Name != s.Name)).Select(f => $"automatic {f.Type} {f.Name} ;\n"));
                string header = string.Join(" , ", formals.Select(f => $"input {f.Type} {f.Name} {f.Default}"));
                string arguments = string.Join(" , ", sampled.Select(f => $"input {f.Type} {f.Name} {f.Default}"));
                string function = owner is null ? "function automatic void" : "function void";
                return $$"""
                    {{classes}}
                    class {{type}} extends {{prefix}}_group ;
                    static {{type}} vfe_all [ $ ] ;
                    {{fields}}{{stored}}{{Owner("vfe_owner ;")}}
                    function new ( {{ConstructorPorts(header)}} ) ;
                    super . new ( ) ;
                    {{create}}{{store}}vfe_all . push_back ( this ) ;
                    {{(owner is null ? "" : "vfe_owner = vfe_object ; vfe_owner . ")}}{{prefix}}_setup_{{name}} ( this{{Pass(formals)}} ) ;
                    endfunction
                    function void sample ( {{arguments}} ) ;
                    {{(owner is null ? "" : "vfe_owner . ")}}{{prefix}}_sample_{{name}} ( this{{Pass(sampled)}} ) ;
                    endfunction
                    static function real get_coverage ( output int covered = vfe_unused , output int total = vfe_unused ) ;
                    real sum = 0.0 ; int weight = 0 ;
                    covered = 0 ; total = 0 ;
                    foreach ( vfe_all [ i ] ) begin
                    sum += vfe_all [ i ] . option . weight * vfe_all [ i ] . vfe_ratio ( ) ;
                    weight += vfe_all [ i ] . option . weight ;
                    covered += vfe_all [ i ] . vfe_hit_bins ( ) ;
                    total += vfe_all [ i ] . vfe_all_bins ( ) ;
                    end
                    return weight == 0 ? 0.0 : sum / weight ;
                    endfunction
                    endclass
                    {{function}} {{prefix}}_setup_{{name}} ( {{type}} vfe_self{{Declare(formals)}} ) ;
                    {{unset}}{{setup}}{{finish}}endfunction
                    {{function}} {{prefix}}_sample_{{name}} ( {{type}} vfe_self{{Declare(sampled)}} ) ;
                    {{load}}if ( ! vfe_self . vfe_on ) return ;
                    {{sample}}endfunction
                    {{always}}{{(owner is null ? "" : $"{type} {name} ;")}}
                    """;
            }

            // The object that holds a covergroup of a class, declared under the given name.
            private string Owner(string declared)
            {
                if (owner is null) return "";
                // Inside a parameterized class its plain name can mean the default one, so every parameter is passed on.
                var parameters = owner.Parameters?.Declarations.Nodes.Where(p => p.Keyword.Kind != TokenKind.LocalParamKeyword).SelectMany(p => p switch
                {
                    ParameterDeclarationSyntax value => value.Declarators.Nodes.Select(d => d.Name.RawText),
                    TypeParameterDeclarationSyntax types => types.Declarators.Nodes.Select(d => d.Name.RawText),
                    _ => [],
                }).ToArray() ?? [];
                return $"{owner.Name.RawText} {(parameters.Length == 0 ? "" : $"# ( {string.Join(" , ", parameters)} )")} {declared}";
            }

            private string ConstructorPorts(string ports) =>
                owner is null ? ports : $"input {Owner("vfe_object")}{(ports.Length == 0 ? "" : " , " + ports)}";

            /// <summary>A covergroup of a class that has every method and coverpoint, but no bins.</summary>
            public string WriteUncounted()
            {
                string Ports(FunctionPortListSyntax? list) => list is null ? "" : string.Join(" , ", list.Ports.Nodes.Select(Text));
                var names = cg.Members.Items.Select(m => m switch
                {
                    CoverpointSyntax { Label: { } label } => label.Name.RawText,
                    CoverpointSyntax { Expr: IdentifierNameSyntax id } => id.Identifier.RawText,
                    CoverCrossSyntax { Label: { } label } => label.Name.RawText,
                    _ => "",
                }).Where(n => n.Length > 0 && !Reserved.Contains(n)).Distinct().ToArray();
                return $$"""
                    class {{type}} extends {{prefix}}_group ;
                    {{string.Concat(names.Select(n => $"{prefix}_point {n} ;\n"))}}
                    function new ( {{ConstructorPorts(Ports(cg.PortList))}} ) ;
                    super . new ( ) ; vfe_counted = 0 ;
                    {{string.Concat(names.Select(n => $"this . {n} = new ( ) ; this . {n} . vfe_counted = 0 ;\n"))}}
                    endfunction
                    function void sample ( {{Ports((cg.Event as WithFunctionSampleSyntax)?.PortList)}} ) ; endfunction
                    static function real get_coverage ( output int covered = vfe_unused , output int total = vfe_unused ) ;
                    covered = 0 ; total = 0 ; return 0.0 ;
                    endfunction
                    endclass
                    {{type}} {{name}} ;
                    """;
            }

            private string Item(string label, string kind, string methods = "")
            {
                string itemType = $"{prefix}_{name}_{label}";
                if (Reserved.Contains(label) || label == name) throw new UncountedException($"a member is named {label}");
                if (!points.TryAdd(label, kind)) throw new UncountedException($"two members are named {label}");
                classes.Append(CultureInfo.InvariantCulture, $$"""
                    class {{itemType}} extends {{prefix}}_{{kind}} ;
                    static {{itemType}} vfe_all [ $ ] ;
                    function new ( ) ; super . new ( ) ; vfe_all . push_back ( this ) ; endfunction
                    static function real get_coverage ( output int covered = vfe_unused , output int total = vfe_unused ) ;
                    real sum = 0.0 ;
                    covered = 0 ; total = 0 ;
                    foreach ( vfe_all [ i ] ) begin
                    sum += vfe_all [ i ] . get_inst_coverage ( ) ;
                    covered += vfe_all [ i ] . vfe_hit_bins ( ) ;
                    total += vfe_all [ i ] . vfe_all_bins ( ) ;
                    end
                    return vfe_all . size ( ) == 0 ? 0.0 : sum / vfe_all . size ( ) ;
                    endfunction
                    {{methods}}
                    endclass

                    """);
                fields.Append(CultureInfo.InvariantCulture, $"{itemType} {label} ;\n");
                create.Append(CultureInfo.InvariantCulture, $"this . {label} = new ( ) ; this . vfe_items . push_back ( this . {label} ) ;\n");
                string self = "vfe_self . " + label;
                setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_name = \"{name}.{label}\" ;\n");
                foreach (string option in (string[])["at_least", "auto_bin_max"]) setup.Append(CultureInfo.InvariantCulture, $"{self} . option . {option} = vfe_self . option . {option} ;\n");
                return self;
            }

            private void Point(CoverpointSyntax point)
            {
                Point(point, point.Label?.Name.RawText ?? (point.Expr is IdentifierNameSyntax id ? id.Identifier.RawText : $"vfe_p{unnamed++}"));
            }

            private void Point(CoverpointSyntax point, string label)
            {
                if (label.StartsWith('\\')) throw new UncountedException("a coverpoint has an escaped name");
                string value = Text(point.Expr);
                if (Text(point.Type) is { Length: > 0 } type)
                    value = type.StartsWith('[') || type is "signed" or "unsigned" ? throw new UncountedException("a coverpoint has an implicit type") : $"{type} ' ( {value} )";
                string self = Item(label, "point");
                setup.Append(CultureInfo.InvariantCulture, $"$vfe_cover_type ( {self} , {value} ) ;\n");
                foreach (var option in point.Members.Items.OfType<CoverageOptionSyntax>()) setup.Append(CultureInfo.InvariantCulture, $"{self} . {Text(option.Expr)} ;\n");
                var guards = new StringBuilder();
                int group = 0;
                foreach (var member in point.Members.Items)
                    switch (member)
                    {
                        case CoverageOptionSyntax or EmptyMemberSyntax: break;
                        case CoverageBinsSyntax bins:
                            if (bins.Iff is { } iff) guards.Append(CultureInfo.InvariantCulture, $"{self} . vfe_guard ( {group} , ( {Text(iff.Expr)} ) ? 1 : 0 ) ;\n");
                            Bins(bins, self, group++);
                            break;
                        default: throw new UncountedException("a coverpoint has a member of an unknown kind");
                    }
                finish.Append(CultureInfo.InvariantCulture, $"{self} . vfe_finish ( ) ;\n");
                if (point.Iff is { } condition) sample.Append(CultureInfo.InvariantCulture, $"if ( {Text(condition.Expr)} ) ");
                sample.Append(CultureInfo.InvariantCulture, $"begin\n{guards}if ( ! $isunknown ( {value} ) ) {self} . vfe_sample ( {value} ) ; else {self} . vfe_miss ( ) ;\nend\n");
                if (point.Iff is not null) sample.Append(CultureInfo.InvariantCulture, $"else {self} . vfe_miss ( ) ;\n");
            }

            private void Bins(CoverageBinsSyntax bins, string self, int group)
            {
                int kind = bins.Keyword.Kind switch { TokenKind.IgnoreBinsKeyword => 1, TokenKind.IllegalBinsKeyword => 2, _ => 0 };
                // One bin, one for each value, or a given number of them.
                string count = bins.Size is null ? "-1" : bins.Size.Expr is { } size ? Text(size) : "0";
                bool wildcard = bins.Wildcard.Kind == TokenKind.WildcardKeyword;
                setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_open ( {kind} , {count} , \"{bins.Name.RawText}\" ) ;\n");
                switch (bins.Initializer)
                {
                    case DefaultCoverageBinInitializerSyntax { SequenceKeyword.IsEmpty: false }:
                        setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_default_sequence ( ) ;\n");
                        return;
                    case DefaultCoverageBinInitializerSyntax:
                        setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_default ( ) ;\n");
                        return;
                    case RangeCoverageBinInitializerSyntax ranges:
                        foreach (var item in ranges.Ranges.ValueRanges.Nodes) Range(item, self, ranges.WithClause?.Expr, wildcard);
                        break;
                    case IdWithExprCoverageBinInitializerSyntax values when self.EndsWith(" " + values.Id.RawText, StringComparison.Ordinal):
                        setup.Append(CultureInfo.InvariantCulture, $"""
                            if ( {self} . vfe_members . size ( ) != 0 ) foreach ( {self} . vfe_members [ vfe_i ] ) begin
                            automatic longint item = {self} . vfe_members [ vfe_i ] ;
                            if ( {Text(values.WithClause.Expr)} ) {self} . vfe_range ( item , item ) ;
                            end else

                            """);
                        Walk($"{self} . vfe_min", $"{self} . vfe_max", self, values.WithClause.Expr);
                        break;
                    case ExpressionCoverageBinInitializerSyntax { Expr: IdentifierNameSyntax or ScopedNameSyntax } set:
                        setup.Append(CultureInfo.InvariantCulture, $"foreach ( {Text(set.Expr)} [ vfe_i ] ) {self} . vfe_range ( {Text(set.Expr)} [ vfe_i ] , {Text(set.Expr)} [ vfe_i ] ) ;\n");
                        break;
                    case TransListCoverageBinInitializerSyntax transitions:
                        foreach (var set in transitions.Sets.Nodes) Transition(set, self, wildcard);
                        break;
                    default: throw new UncountedException("a bin is defined by an expression or by another coverpoint");
                }
                setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_close ( ) ;\n");
            }

            // Each length that a repetition allows is a sequence of its own.
            private void Transition(TransSetSyntax set, string self, bool wildcard)
            {
                var steps = set.Ranges.Nodes.ToArray();
                for (int i = 0; i < steps.Length; i++)
                {
                    if (steps[i].Repeat is not { } repeat) continue;
                    var (low, high) = repeat.Selector switch
                    {
                        BitSelectSyntax once => (Text(once.Expr), Text(once.Expr)),
                        RangeSelectSyntax { Range.Kind: TokenKind.Colon } range => (Text(range.Left), Text(range.Right)),
                        _ => throw new UncountedException("a transition has a repetition without a number"),
                    };
                    setup.Append(CultureInfo.InvariantCulture, $"for ( int vfe_r{i} = {low} ; vfe_r{i} <= {high} ; vfe_r{i} ++ )\n");
                }
                setup.Append(CultureInfo.InvariantCulture, $"begin\n{self} . vfe_transition ( ) ;\n");
                for (int i = 0; i < steps.Length; i++)
                {
                    int kind = steps[i].Repeat?.Specifier.Kind switch { TokenKind.MinusArrow => 1, TokenKind.Equals => 2, _ => 0 };
                    setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_repeat ( {(steps[i].Repeat is null ? "1" : $"vfe_r{i}")} , {kind} ) ;\n");
                    foreach (var item in steps[i].Items.Nodes)
                    {
                        if (wildcard && item is not ValueRangeExpressionSyntax)
                        {
                            var (value, mask) = Wildcard(Text(item));
                            setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_step ( {value} , {value} , {mask} ) ;\n");
                            continue;
                        }
                        var (low, high) = Bounds(item, self);
                        setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_step ( {low} , {high} , - 64'sd1 ) ;\n");
                    }
                }
                setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_transition_end ( ) ;\nend\n");
            }

            private static (string Low, string High) Bounds(ExpressionSyntax item, string self)
            {
                if (item is not ValueRangeExpressionSyntax range) return (Text(item), Text(item));
                string left = Text(range.Left), right = Text(range.Right);
                return range.Op.Kind switch
                {
                    TokenKind.Colon => (left == "$" ? $"{self} . vfe_min" : left, right == "$" ? $"{self} . vfe_max" : right),
                    // IEEE 1800-2023 11.4.13: a value and how far around it the range goes, as it is or in percent.
                    TokenKind.PlusDivMinus => ($"longint ' ( {left} ) - longint ' ( {right} )", $"longint ' ( {left} ) + longint ' ( {right} )"),
                    TokenKind.PlusModMinus => ($"longint ' ( {left} ) - longint ' ( {left} ) * longint ' ( {right} ) / 100", $"longint ' ( {left} ) + longint ' ( {left} ) * longint ' ( {right} ) / 100"),
                    _ => throw new UncountedException("a bin has a range of an unknown kind"),
                };
            }

            private void Range(ExpressionSyntax item, string self, ExpressionSyntax? filter, bool wildcard)
            {
                if (wildcard && item is not ValueRangeExpressionSyntax)
                {
                    var (value, mask) = Wildcard(Text(item));
                    if (filter is null) setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_wild ( {value} , {mask} ) ;\n");
                    else setup.Append(CultureInfo.InvariantCulture, $"""
                        begin
                        longint item = {self} . vfe_wild_first ( {value} , {mask} ) ; longint vfe_first = item ;
                        forever begin
                        if ( {Text(filter)} ) {self} . vfe_range ( item , item ) ;
                        item = {self} . vfe_wild_next ( item , {value} , {mask} ) ;
                        if ( item == vfe_first ) break ;
                        end
                        end

                        """);
                    return;
                }
                var (low, high) = Bounds(item, self);
                if (filter is null) setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_range ( {low} , {high} ) ;\n");
                else Walk(low, high, self, filter);
            }

            // Keeps the values from low to high for which the filter holds.
            private void Walk(string low, string high, string self, ExpressionSyntax filter) =>
                setup.Append(CultureInfo.InvariantCulture, $$"""
                    begin
                    longint item = {{low}} ; longint vfe_end = {{high}} ;
                    if ( {{self}} . vfe_walk ( item , vfe_end ) ) forever begin
                    if ( {{Text(filter)}} ) {{self}} . vfe_range ( item , item ) ;
                    if ( item == vfe_end ) break ;
                    item ++ ;
                    end
                    end

                    """);

            // Splits a literal such as 4'b1??0 into its value and the mask of the digits that count.
            private static (string Value, string Mask) Wildcard(string literal)
            {
                string compact = literal.Replace(" ", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal);
                int quote = compact.IndexOf('\'');
                if (!compact.AsSpan().ContainsAny("xXzZ?")) return (literal, "- 64'sd1");
                int digits = quote + 1;
                if (digits < compact.Length && compact[digits] is 's' or 'S') digits++;
                char radix = digits < compact.Length ? char.ToLowerInvariant(compact[digits]) : ' ';
                string text = digits < compact.Length ? compact[(digits + 1)..] : "";
                char full = radix switch { 'b' => '1', 'o' => '7', 'h' => 'f', _ => ' ' };
                // The digits that are free, so that the bits above the literal still count as zero.
                if (full == ' ' || text.Length == 0 || !text.All(c => char.IsAsciiHexDigit(c) || "xXzZ?".Contains(c))) throw new UncountedException("a wildcard bin is not a binary, octal or hexadecimal literal");
                string Convert(Func<char, char> digit) => compact[..quote] + "'" + radix + string.Concat(text.Select(digit));
                return (Convert(c => "xXzZ?".Contains(c) ? '0' : c), $"~ 64 ' ( {Convert(c => "xXzZ?".Contains(c) ? full : '0')} )");
            }

            private void Cross(CoverCrossSyntax cross)
            {
                string label = cross.Label?.Name.RawText ?? $"vfe_p{unnamed++}";
                var items = cross.Items.Nodes.Select(Text).ToArray();
                var sources = new List<string>();
                foreach (var item in cross.Items.Nodes)
                {
                    string source = Text(item);
                    if (!points.TryGetValue(source, out string? kind))
                    {
                        // IEEE 1800-2023 19.6: a variable gets a coverpoint of its own, once.
                        if (!implicitPoints.TryGetValue(source, out string? made))
                        {
                            implicitPoints.Add(source, made = $"vfe_i{implicitPoints.Count}");
                            var at = item.FirstToken()!.Location;
                            Point(new CoverpointSyntax(new SyntaxList<AttributeInstanceSyntax>([]), new ImplicitTypeSyntax(Token.Empty, new SyntaxList<VariableDimensionSyntax>([]), Token.Empty), null,
                                MakeToken(TokenKind.CoverPointKeyword, "coverpoint", at), item, null, Token.Empty, new SyntaxList<MemberSyntax>([]), Token.Empty, Token.Empty), made);
                        }
                        source = made;
                    }
                    else if (kind != "point") throw new UncountedException($"a cross names {source}, which is not a coverpoint");
                    sources.Add(source);
                }

                var select = new StringBuilder();
                var sets = new StringBuilder();
                var guards = new StringBuilder();
                int number = 0, set = 0, filters = 0;
                var functions = new StringBuilder();
                foreach (var member in cross.Members.Items)
                {
                    if (member is CoverageOptionSyntax or EmptyMemberSyntax) continue;
                    if (member is not BinsSelectionSyntax bins) throw new UncountedException("a cross has a member of an unknown kind");
                    if (number == 63) throw new UncountedException("a cross defines more than 63 bins");
                    int kind = bins.Keyword.Kind switch { TokenKind.IgnoreBinsKeyword => 1, TokenKind.IllegalBinsKeyword => 2, _ => 0 };
                    select.Append(CultureInfo.InvariantCulture, $"{number} : return {Select(bins.Expr)} ;\n");
                    sets.Append(CultureInfo.InvariantCulture, $"vfe_self . {label} . vfe_open ( {kind} , \"{bins.Name.RawText}\" ) ;\n");
                    if (bins.Iff is { } iff) guards.Append(CultureInfo.InvariantCulture, $"vfe_self . {label} . vfe_guard ( {number} , ( {Text(iff.Expr)} ) ? 1 : 0 ) ;\n");
                    number++;
                }
                string self = Item(label, "cross", number == 0 ? "" :
                    $"{functions}virtual function bit vfe_select ( int vfe_which , int vfe_t [ $ ] ) ;\ncase ( vfe_which )\n{select}default : return 0 ;\nendcase\nendfunction");
                foreach (var source in sources) setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_points . push_back ( vfe_self . {source} ) ;\n");
                setup.Append(sets);
                foreach (var option in cross.Members.Items.OfType<CoverageOptionSyntax>()) setup.Append(CultureInfo.InvariantCulture, $"{self} . {Text(option.Expr)} ;\n");
                string serial = string.Join(" + ", sources.Select(s => $"vfe_self . {s} . vfe_serial"));
                string key = sources.Aggregate("64'sd0", (k, s) => $"{self} . vfe_key ( {k} , vfe_self . {s} . vfe_only , vfe_self . {s} . vfe_bins )");
                if (cross.Iff is { } condition) sample.Append(CultureInfo.InvariantCulture, $"if ( {Text(condition.Expr)} ) ");
                sample.Append(CultureInfo.InvariantCulture, $"begin\n{guards}if ( ! {self} . vfe_same ( {serial} ) ) {self} . vfe_sample ( {serial} , {key} ) ;\nend\n");

                // Whether a combination of bins is selected (19.6.1), as an expression in the class of the cross.
                string Select(BinsSelectExpressionSyntax expression)
                {
                    switch (expression)
                    {
                        // The parser keeps the ! before a parenthesis as skipped text of that token.
                        case ParenthesizedBinsSelectExprSyntax inner:
                            return $"{(inner.OpenParen.TriviaList.Any(t => t.SkippedTokens.Any(k => k.Kind == TokenKind.Exclamation)) ? "! " : "")}( {Select(inner.Expr)} )";
                        case UnaryBinsSelectExprSyntax not: return $"! {Select(not.Expr)}";
                        case BinaryBinsSelectExprSyntax both: return $"{Select(both.Left)} {both.Op.RawText} {Select(both.Right)}";
                        // The tree leaves out that && binds more tightly than ||, so the text has no parentheses.
                        case SimpleBinsSelectExprSyntax { Expr: var name, MatchesClause: null } when Text(name) == label: return "1";
                        case BinSelectWithFilterExprSyntax filter: return $"( {Select(filter.Expr)} && {Filter(filter.Filter, filter.MatchesClause)} )";
                        case SimpleBinsSelectExprSyntax { Expr: ArrayOrRandomizeMethodExpressionSyntax { Args.Expressions.Count: 1 } filtered } simple when Text(filtered.Method) == label:
                            return Filter(filtered.Args.Expressions.FirstNode!, simple.MatchesClause);
                        case BinsSelectConditionExprSyntax condition:
                        {
                            string name = Text(condition.Name);
                            string? bin = null;
                            int index = Array.IndexOf(items, name);
                            if (index < 0 && name.LastIndexOf(" . ", StringComparison.Ordinal) is > 0 and var dot)
                            {
                                index = Array.IndexOf(items, name[..dot]);
                                bin = name[(dot + 3)..];
                                if (bin.Contains('[')) throw new UncountedException("a cross selects one bin of an array");
                            }
                            if (index < 0) throw new UncountedException($"a cross selects bins of {name}, which it does not cross");
                            var terms = new List<string>();
                            if (bin is not null) terms.Add($"vfe_points [ {index} ] . vfe_bin_name ( vfe_t [ {index} ] ) == \"{bin}\"");
                            if (condition.Intersects is { } wanted)
                            {
                                foreach (var range in wanted.Ranges.ValueRanges.Nodes)
                                {
                                    var (low, high) = Bounds(range, $"vfe_self . {sources[index]}");
                                    sets.Append(CultureInfo.InvariantCulture, $"vfe_self . {label} . vfe_set ( {set} , {low} , {high} ) ;\n");
                                }
                                terms.Add($"vfe_meets ( {index} , vfe_t [ {index} ] , {set++} )");
                            }
                            return terms.Count == 0 ? "1" : $"( {string.Join(" && ", terms)} )";
                        }
                        default: throw new UncountedException("a cross selects bins with a set of values");
                    }
                }

                // Counts the combinations of values for which the filter holds. The names of the coverpoints stand for the values.
                string Filter(ExpressionSyntax filter, MatchesClauseSyntax? matching)
                {
                    HashSet<string> names = [];
                    SyntaxPrinter.VisitTokens(filter, token => names.Add(token.RawText));
                    if (formalNames.Overlaps(names)) throw new UncountedException("the filter of a cross bin uses an argument");
                    bool all = matching is { } every && Text(every.Pattern) == "$";
                    string wanted = matching is { } matches && !all ? Text(matches.Pattern) : "1";
                    string call = $"vfe_filter_{filters++}";
                    var body = new StringBuilder();
                    var loops = new StringBuilder();
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (!names.Contains(items[i])) continue;
                        body.Append(CultureInfo.InvariantCulture, $"longint vfe_v{i} [ $ ] = vfe_points [ {i} ] . vfe_values ( vfe_t [ {i} ] ) ; longint {items[i]} ;\n");
                        loops.Append(CultureInfo.InvariantCulture, $"foreach ( vfe_v{i} [ vfe_n{i} ] ) begin {items[i]} = vfe_v{i} [ vfe_n{i} ] ;\n");
                    }
                    int depth = items.Count(names.Contains);
                    string stop = all ? $"if ( ! ( {Text(filter)} ) ) return 0 ;" : $"if ( {Text(filter)} ) begin vfe_n ++ ; if ( vfe_n >= ( {wanted} ) ) return 1 ; end";
                    functions.Append(CultureInfo.InvariantCulture, $"function bit {call} ( int vfe_t [ $ ] ) ;\n{body}int vfe_n = 0 ;\n{loops}{stop}\n{string.Concat(Enumerable.Repeat("end ", depth))}\nreturn {(all ? 1 : 0)} ;\nendfunction\n");
                    return $"{call} ( vfe_t )";
                }
            }
        }

        // The classes behind every covergroup of one scope. RT_ becomes a prefix of that scope. All on one line per member,
        // so that the lines after it keep the numbers of the source.
        private const string CoverageRuntime = """
            class RT_option;
              string name = ""; string comment = ""; int weight = 1; int goal = 100; int at_least = 1; int auto_bin_max = 64;
              int cross_num_print_missing = 0; bit cross_retain_auto_bins = 1; bit detect_overlap = 0; bit per_instance = 0;
              bit get_inst_coverage = 0; bit merge_instances = 0; bit strobe = 0; bit distribute_first = 0; real real_interval = 1.0;
            endclass
            virtual class RT_item;
              RT_option option; RT_option type_option; string vfe_name; bit vfe_counted = 1; bit vfe_on = 1; static int vfe_unused;
              function new(); option = new; type_option = new; endfunction
              pure virtual function int vfe_hit_bins();
              pure virtual function int vfe_all_bins();
              function real get_inst_coverage(output int covered = vfe_unused, output int total = vfe_unused);
                covered = vfe_hit_bins(); total = vfe_all_bins();
                // Nothing is left to cover when every bin is ignored.
                return total == 0 ? (vfe_counted ? 100.0 : 0.0) : 100.0 * covered / total;
              endfunction
              function void start(); vfe_on = 1; endfunction
              function void stop(); vfe_on = 0; endfunction
              function void set_inst_name(string name); option.name = name; endfunction
            endclass
            class RT_point extends RT_item;
              int vfe_width = 64; bit vfe_signed = 0; longint vfe_min; longint vfe_max; longint vfe_members[$];
              int vfe_bins = 0; int unsigned vfe_hits[]; bit vfe_live[];
              bit vfe_enabled[$]; string vfe_names[$]; int vfe_kind; int vfe_count; bit vfe_explicit = 0; bit vfe_ordered = 0;
              longint vfe_lo[$]; longint vfe_hi[$]; longint vfe_mask[$]; int vfe_bin[$]; int vfe_group[$];
              longint vfe_new_lo[$]; longint vfe_new_hi[$]; longint vfe_new_mask[$]; int vfe_default_bin = -1; int vfe_default_group = 0; int vfe_default_kind = 0;
              int vfe_seq_bin[$]; int vfe_seq_group[$]; int vfe_seq_length[$]; longint vfe_seq_state[$]; longint vfe_seq_match[$];
              longint vfe_seq_next[$]; longint vfe_seq_self[$]; int vfe_bin_group[$]; int vfe_sequence_bin = -1; int vfe_sequence_group = 0;
              int vfe_step_seq[$]; int vfe_step_index[$]; longint vfe_step_lo[$]; longint vfe_step_hi[$]; longint vfe_step_mask[$];
              longint vfe_serial = 0; longint vfe_prev; int vfe_state = 0; int unsigned vfe_again = 0; bit vfe_simple = 0; bit vfe_illegal; int vfe_off = 0;
              int vfe_number = 0; int vfe_only = -1; int vfe_first; int vfe_others[$]; int vfe_direct[]; longint vfe_low[]; longint vfe_high[]; int vfe_to_bin[]; int vfe_to_group[];
              int vfe_t_length; int vfe_t_first; longint vfe_t_next; longint vfe_t_self; int vfe_t_index[$]; longint vfe_t_lo[$]; longint vfe_t_hi[$]; longint vfe_t_mask[$];
              function new(); super.new(); endfunction
              function bit vfe_le(longint a, longint b);
                return vfe_signed ? a <= b : $unsigned(a) <= $unsigned(b);
              endfunction
              function void vfe_shape(int width, bit is_signed);
                vfe_width = width; vfe_signed = is_signed;
                vfe_min = is_signed ? -(64'sd1 <<< (width - 1)) : 64'sd0;
                vfe_max = is_signed ? (64'sd1 <<< (width - 1)) - 64'sd1 : (width == 64 ? -64'sd1 : (64'sd1 <<< width) - 64'sd1);
              endfunction
              function void vfe_open(int kind, int count, string name);
                vfe_kind = kind; vfe_count = count; vfe_enabled.push_back(1); vfe_names.push_back(name);
                vfe_new_lo.delete(); vfe_new_hi.delete(); vfe_new_mask.delete();
                if (kind == 0) vfe_explicit = 1;
              endfunction
              function int vfe_add_bin();
                if (vfe_kind != 0) return -vfe_kind;
                vfe_bin_group.push_back(vfe_names.size() - 1);
                return vfe_bins++;
              endfunction
              function void vfe_put(longint low, longint high, longint mask, int bin);
                vfe_lo.push_back(low); vfe_hi.push_back(high); vfe_mask.push_back(mask); vfe_bin.push_back(bin); vfe_group.push_back(vfe_names.size() - 1);
              endfunction
              function void vfe_range(longint low, longint high);
                if (!vfe_le(low, high) || !vfe_le(low, vfe_max) || !vfe_le(vfe_min, high)) return;
                vfe_new_lo.push_back(vfe_le(low, vfe_min) ? vfe_min : low); vfe_new_hi.push_back(vfe_le(vfe_max, high) ? vfe_max : high);
                vfe_new_mask.push_back(-64'sd1);
              endfunction
              function bit vfe_walk(longint low, longint high);
                if (!vfe_le(low, high)) return 0;
                if ($unsigned(high - low) >> 34 != 0) $fatal(1, "the filter of covergroup bins %s.%s would try more than 2**34 values", vfe_name, vfe_names[$]);
                return 1;
              endfunction
              function longint vfe_ones(); return vfe_width == 64 ? -64'sd1 : (64'sd1 <<< vfe_width) - 64'sd1; endfunction
              function longint vfe_norm(longint value);
                if (vfe_width == 64) return value;
                return vfe_signed ? (value <<< (64 - vfe_width)) >>> (64 - vfe_width) : value & vfe_ones();
              endfunction
              function longint vfe_wild_first(longint value, longint mask); return vfe_norm(value & mask); endfunction
              function longint vfe_wild_next(longint item, longint value, longint mask);
                longint free = ~mask & vfe_ones();
                return vfe_norm((((item | ~free) + 1) & free) | (value & mask));
              endfunction
              function void vfe_wild(longint value, longint mask);
                longint item; longint first;
                if ((value & mask & ~vfe_ones()) != 0) return;
                if ((~mask & vfe_ones()) == 0) begin vfe_range(vfe_norm(value), vfe_norm(value)); return; end
                if (vfe_count >= 0 && vfe_kind == 0) begin
                  if ($countones(~mask & vfe_ones()) > 16) $fatal(1, "covergroup bins %s.%s[] would be more than 65536 bins", vfe_name, vfe_names[$]);
                  first = vfe_wild_first(value, mask); item = first;
                  do begin vfe_range(item, item); item = vfe_wild_next(item, value, mask); end while (item != first);
                  return;
                end
                vfe_new_lo.push_back(value & mask & vfe_ones()); vfe_new_hi.push_back(value & mask & vfe_ones()); vfe_new_mask.push_back(mask & vfe_ones());
              endfunction
              function void vfe_default();
                vfe_default_group = vfe_names.size() - 1; vfe_default_kind = vfe_kind; vfe_default_bin = vfe_add_bin();
              endfunction
              function void vfe_default_sequence();
                vfe_sequence_group = vfe_names.size() - 1; vfe_sequence_bin = vfe_add_bin();
              endfunction
              function void vfe_transition();
                vfe_t_length = 0; vfe_t_first = 0; vfe_t_next = 0; vfe_t_self = 0;
                vfe_t_index.delete(); vfe_t_lo.delete(); vfe_t_hi.delete(); vfe_t_mask.delete();
              endfunction
              // Kind 1 allows other values before each repetition, kind 2 after the last one as well.
              function void vfe_repeat(int count, int kind);
                vfe_t_first = vfe_t_length; vfe_t_length += count;
                if (vfe_t_length > 64) $fatal(1, "a transition of covergroup bins %s.%s has more than 64 steps", vfe_name, vfe_names[$]);
                if (kind == 0) return;
                for (int i = vfe_t_first; i < vfe_t_length; i++) if (i > 0) vfe_t_next |= 64'sd1 <<< (i - 1);
                if (kind == 2) vfe_t_self |= 64'sd1 <<< (vfe_t_length - 1);
              endfunction
              function void vfe_step(longint low, longint high, longint mask);
                for (int i = vfe_t_first; i < vfe_t_length; i++) begin
                  vfe_t_index.push_back(i); vfe_t_lo.push_back(low & mask); vfe_t_hi.push_back(high & mask); vfe_t_mask.push_back(mask);
                end
              endfunction
              function void vfe_new_sequence(int bin);
                vfe_seq_bin.push_back(bin); vfe_seq_group.push_back(vfe_names.size() - 1); vfe_seq_length.push_back(vfe_t_length); vfe_seq_state.push_back(0); vfe_seq_match.push_back(0);
                vfe_seq_next.push_back(vfe_t_next); vfe_seq_self.push_back(vfe_t_self);
              endfunction
              function void vfe_new_step(int index, longint low, longint high, longint mask);
                vfe_step_seq.push_back(vfe_seq_bin.size() - 1); vfe_step_index.push_back(index); vfe_step_lo.push_back(low); vfe_step_hi.push_back(high); vfe_step_mask.push_back(mask);
              endfunction
              function void vfe_transition_end();
                longint choices[$]; int first[$]; int at[$]; int number; int made; longint item; longint start;
                if (vfe_t_length == 0) return;
                if (vfe_count < 0) begin
                  vfe_new_sequence(vfe_seq_group.size() == 0 || vfe_seq_group[$] != vfe_names.size() - 1 ? vfe_add_bin() : vfe_seq_bin[$]);
                  foreach (vfe_t_index[i]) vfe_new_step(vfe_t_index[i], vfe_t_lo[i], vfe_t_hi[i], vfe_t_mask[i]);
                  return;
                end
                // An array has a bin for each way to choose one value in every step.
                for (int step = 0; step < vfe_t_length; step++) begin
                  first.push_back(choices.size()); at.push_back(0);
                  foreach (vfe_t_index[i]) if (vfe_t_index[i] == step) begin
                    if (vfe_t_mask[i] != -64'sd1) begin
                      start = vfe_wild_first(vfe_t_lo[i], vfe_t_mask[i]); item = start;
                      do begin choices.push_back(item); item = vfe_wild_next(item, vfe_t_lo[i], vfe_t_mask[i]); end while (item != start && choices.size() <= 65536);
                    end
                    else if (vfe_le(vfe_t_lo[i], vfe_t_hi[i])) begin
                      item = vfe_t_lo[i];
                      forever begin choices.push_back(item); if (item == vfe_t_hi[i] || choices.size() > 65536) break; item++; end
                    end
                  end
                  if (choices.size() == first[$]) return;
                end
                first.push_back(choices.size()); made = 0;
                forever begin
                  if (made++ >= 65536 || choices.size() > 65536) $fatal(1, "covergroup bins %s.%s[] would be more than 65536 bins", vfe_name, vfe_names[$]);
                  vfe_new_sequence(vfe_add_bin());
                  for (int step = 0; step < vfe_t_length; step++) vfe_new_step(step, choices[first[step] + at[step]], choices[first[step] + at[step]], -64'sd1);
                  number = vfe_t_length - 1;
                  while (number >= 0) begin
                    at[number]++;
                    if (at[number] < first[number + 1] - first[number]) break;
                    at[number] = 0; number--;
                  end
                  if (number < 0) break;
                end
              endfunction
              function void vfe_close();
                longint total; longint each_bin; longint used; int made; int bin; longint low; longint room;
                if (vfe_new_lo.size() == 0) return;
                if (vfe_count < 0 || vfe_kind != 0) begin
                  bin = vfe_add_bin();
                  foreach (vfe_new_lo[i]) vfe_put(vfe_new_lo[i], vfe_new_hi[i], vfe_new_mask[i], bin);
                  return;
                end
                total = 0;
                foreach (vfe_new_lo[i]) total += vfe_new_hi[i] - vfe_new_lo[i] + 1;
                if (vfe_count == 0 && (total > 65536 || total <= 0)) $fatal(1, "covergroup bins %s.%s[] would be more than 65536 bins", vfe_name, vfe_names[$]);
                each_bin = vfe_count == 0 ? 1 : total / vfe_count;
                if (each_bin == 0) each_bin = 1;
                made = 0; used = 0; bin = -1;
                foreach (vfe_new_lo[i]) begin
                  low = vfe_new_lo[i];
                  forever begin
                    // The last of a fixed number of bins takes the values that are left over.
                    if (used == 0 && (vfe_count == 0 || made < vfe_count)) begin bin = vfe_add_bin(); made++; end
                    room = vfe_count != 0 && made == vfe_count ? vfe_new_hi[i] - low + 1 : each_bin - used;
                    if (vfe_new_hi[i] - low + 1 <= room) begin
                      vfe_put(low, vfe_new_hi[i], -64'sd1, bin);
                      used += vfe_new_hi[i] - low + 1;
                      if (used >= each_bin) used = 0;
                      break;
                    end
                    vfe_put(low, low + room - 1, -64'sd1, bin);
                    low += room; used = 0;
                  end
                end
              endfunction
              function void vfe_finish();
                longint each_bin; longint low; int number; bit ignored; longint next;
                if (!vfe_explicit && vfe_counted) begin
                  vfe_kind = 0; vfe_enabled.push_back(1); vfe_names.push_back("auto");
                  if (vfe_members.size() != 0) foreach (vfe_members[i]) vfe_put(vfe_members[i], vfe_members[i], -64'sd1, vfe_add_bin());
                  else begin
                    number = option.auto_bin_max < 1 ? 1 : option.auto_bin_max;
                    if (vfe_width < 31 && (1 << vfe_width) < number) number = 1 << vfe_width;
                    each_bin = $unsigned(vfe_max - vfe_min) / $unsigned(64'(number));
                    // The division above works on one value less than there are, to stay within 64 bits.
                    if ($unsigned(vfe_max - vfe_min) % $unsigned(64'(number)) == number - 1) each_bin++;
                    low = vfe_min;
                    for (int i = 0; i < number; i++) begin
                      vfe_put(low, i == number - 1 ? vfe_max : low + each_bin - 1, -64'sd1, vfe_add_bin());
                      low += each_bin;
                    end
                  end
                end
                vfe_hits = new[vfe_bins]; vfe_live = new[vfe_bins];
                foreach (vfe_live[b]) vfe_live[b] = b != vfe_default_bin && b != vfe_sequence_bin;
                // A bin whose values are all ignored or illegal does not count.
                foreach (vfe_live[b]) if (vfe_live[b]) begin
                  ignored = 0;
                  foreach (vfe_bin[i]) if (vfe_bin[i] == b) begin
                    ignored = vfe_mask[i] == -64'sd1 && vfe_covered_by_ignored(vfe_lo[i], vfe_hi[i]);
                    if (!ignored) break;
                  end
                  if (ignored) vfe_live[b] = 0;
                end
                vfe_order();
                // The bins of a value are the same each time, except where sequences are counted.
                vfe_simple = vfe_seq_bin.size() == 0 && vfe_sequence_bin == -1;
                // Most coverpoints are narrow, and their bins can be read from a table.
                if (vfe_simple && vfe_counted && vfe_ordered && vfe_width <= 8) begin
                  vfe_direct = new[1 << vfe_width];
                  foreach (vfe_direct[v]) begin
                    number = vfe_find(vfe_norm(v));
                    if (number != -1) number = vfe_to_bin[number];
                    vfe_direct[v] = number >= 0 && vfe_live[number] ? number : -1;
                  end
                end
              endfunction
              // Whether the ranges are in order without overlap, so that a value belongs to one bin at most.
              function void vfe_order();
                vfe_ordered = 1;
                foreach (vfe_bin[i]) if (vfe_mask[i] != -64'sd1 || (i > 0 && vfe_le(vfe_lo[i], vfe_hi[i - 1]))) begin vfe_ordered = 0; return; end
                vfe_to_bin = new[vfe_bin.size()]; vfe_to_group = new[vfe_bin.size()];
                foreach (vfe_bin[i]) begin vfe_to_bin[i] = vfe_bin[i]; vfe_to_group[i] = vfe_group[i]; end
                vfe_low = new[vfe_bin.size()]; vfe_high = new[vfe_bin.size()];
                foreach (vfe_bin[i]) begin vfe_low[i] = vfe_lo[i]; vfe_high[i] = vfe_hi[i]; end
              endfunction
              function int vfe_find(longint v);
                int first = 0; int last = vfe_low.size() - 1; int middle;
                while (first <= last) begin
                  middle = (first + last) / 2;
                  if (!vfe_le(vfe_low[middle], v)) last = middle - 1;
                  else if (!vfe_le(v, vfe_high[middle])) first = middle + 1;
                  else return middle;
                end
                return -1;
              endfunction
              function bit vfe_covered_by_ignored(longint low, longint high);
                longint next = low; bit moved = 1;
                while (moved) begin
                  moved = 0;
                  foreach (vfe_bin[i]) if (vfe_bin[i] < 0 && vfe_mask[i] == -64'sd1 && vfe_le(vfe_lo[i], next) && vfe_le(next, vfe_hi[i])) begin
                    if (vfe_le(high, vfe_hi[i])) return 1;
                    next = vfe_hi[i] + 1; moved = 1;
                  end
                end
                return 0;
              endfunction
              function void vfe_count_bin(int bin, int group);
                if (bin == -2) begin vfe_illegal = 1; $error("illegal bin %s.%s was hit", vfe_name, vfe_names[group]); end
                if (bin < 0) return;
                vfe_hits[bin]++;
                if (!vfe_live[bin]) return;
                vfe_number++;
                if (vfe_number == 1) begin vfe_first = bin; vfe_only = bin; end
                else begin vfe_others.push_back(bin); vfe_only = -1; end
              endfunction
              // A value that stays the same only adds to vfe_again. vfe_flush gives these samples to the bins of the last one:
              // vfe_first, and vfe_others when there are more. vfe_only is the bin when there is just one, and -1 otherwise.
              // vfe_state: 1 when the last sample can be repeated, 2 when it was left out. vfe_serial tells crosses that the bins are new.
              function void vfe_sample(longint value);
                if (vfe_state == 1 && value == vfe_prev && vfe_on) vfe_again++; else vfe_sample_other(value);
              endfunction
              function void vfe_sample_other(longint value);
                int bin;
                if (vfe_direct.size() != 0 && vfe_off == 0 && vfe_on) begin
                  bin = vfe_direct[value & (vfe_direct.size() - 1)];
                  if (bin >= 0) begin
                    vfe_prev = value;
                    if (vfe_state == 1 && bin == vfe_only) begin vfe_again++; return; end
                    vfe_renew(1); vfe_number = 1; vfe_first = bin; vfe_only = bin; vfe_hits[bin]++;
                    return;
                  end
                end
                vfe_renew(0);
                if (!vfe_counted || !vfe_on) return;
                vfe_prev = value; vfe_illegal = 0;
                vfe_look(vfe_norm(value));
                if (vfe_simple && !vfe_illegal) vfe_state = 1;
              endfunction
              function void vfe_flush();
                if (vfe_again == 0) return;
                if (vfe_number != 0) vfe_hits[vfe_first] += vfe_again;
                if (vfe_number > 1) foreach (vfe_others[i]) vfe_hits[vfe_others[i]] += vfe_again;
                vfe_again = 0;
              endfunction
              function void vfe_renew(int state);
                vfe_flush();
                if (vfe_number > 1) vfe_others.delete();
                vfe_number = 0; vfe_only = -1; vfe_serial++; vfe_state = state;
              endfunction
              function void vfe_miss(); if (vfe_state != 2) vfe_renew(2); endfunction
              function void vfe_guard(int group, bit on); if (vfe_enabled[group] != on) begin vfe_enabled[group] = on; vfe_off += on ? -1 : 1; if (vfe_state == 1) vfe_state = 0; end endfunction
              function bit vfe_transitions(longint v);
                bit found = 0; bit pending = 0; int last_bin = -1; int last_group = -1; longint moved;
                foreach (vfe_seq_match[s]) vfe_seq_match[s] = 0;
                foreach (vfe_step_seq[i]) if (vfe_step_mask[i] == -64'sd1 ? vfe_le(vfe_step_lo[i], v) && vfe_le(v, vfe_step_hi[i])
                    : (v & vfe_step_mask[i] & vfe_ones()) == (vfe_step_lo[i] & vfe_ones())) vfe_seq_match[vfe_step_seq[i]] |= 64'sd1 <<< vfe_step_index[i];
                foreach (vfe_seq_state[s]) begin
                  moved = ((vfe_seq_state[s] <<< 1) | 64'sd1) & vfe_seq_match[s];
                  // A bin counts once, however many of its sequences end here.
                  if (vfe_enabled[vfe_seq_group[s]] && ((moved >> (vfe_seq_length[s] - 1)) & 64'sd1) != 0) begin
                    if (vfe_seq_bin[s] != last_bin || vfe_seq_group[s] != last_group) vfe_count_bin(vfe_seq_bin[s], vfe_seq_group[s]);
                    last_bin = vfe_seq_bin[s]; last_group = vfe_seq_group[s]; found = 1;
                  end
                  // Steps with gaps wait for as long as the repeated value stays away.
                  vfe_seq_state[s] = moved | (vfe_seq_state[s] & ((vfe_seq_next[s] & ~(vfe_seq_match[s] >> 1)) | (vfe_seq_self[s] & ~vfe_seq_match[s])));
                  if (vfe_seq_state[s] != 0) pending = 1;
                end
                if (vfe_sequence_bin != -1 && !found && !pending && vfe_enabled[vfe_sequence_group]) vfe_count_bin(vfe_sequence_bin, vfe_sequence_group);
                return found;
              endfunction
              function void vfe_look(longint v);
                int seen = -1; bit found = vfe_simple ? 0 : vfe_transitions(v);
                if (vfe_ordered) begin
                  seen = vfe_find(v);
                  if (seen != -1 && (vfe_off == 0 || vfe_enabled[vfe_to_group[seen]])) begin
                    vfe_count_bin(vfe_to_bin[seen], vfe_to_group[seen]);
                    if (vfe_to_bin[seen] < 0) return;
                    found = 1;
                  end
                end
                else begin
                foreach (vfe_bin[i]) if (vfe_bin[i] < 0 && vfe_enabled[vfe_group[i]] && vfe_le(vfe_lo[i], v & vfe_mask[i]) && vfe_le(v & vfe_mask[i], vfe_hi[i])) begin
                  vfe_count_bin(vfe_bin[i], vfe_group[i]);
                  return;
                end
                foreach (vfe_bin[i]) if (vfe_bin[i] >= 0 && vfe_bin[i] != seen && vfe_enabled[vfe_group[i]] && vfe_le(vfe_lo[i], v & vfe_mask[i]) && vfe_le(v & vfe_mask[i], vfe_hi[i])) begin
                  seen = vfe_bin[i]; found = 1;
                  vfe_count_bin(seen, vfe_group[i]);
                end
                end
                if (!found && vfe_default_bin != -1 && vfe_enabled[vfe_default_group]) vfe_count_bin(vfe_default_bin, vfe_default_group);
              endfunction
              function int vfe_next_live(int bin);
                for (int i = bin + 1; i < vfe_live.size(); i++) if (vfe_live[i]) return i;
                return -1;
              endfunction
              function string vfe_bin_name(int bin); return vfe_names[vfe_bin_group[bin]]; endfunction
              // Whether a value of the bin is between low and high. A transition ends with its last step.
              function bit vfe_bin_meets(int bin, longint low, longint high);
                longint item; longint start;
                foreach (vfe_bin[i]) if (vfe_bin[i] == bin) begin
                  if (vfe_mask[i] == -64'sd1) begin if (vfe_le(vfe_lo[i], high) && vfe_le(low, vfe_hi[i])) return 1; end
                  else begin
                    start = vfe_wild_first(vfe_lo[i], vfe_mask[i]); item = start;
                    do begin if (vfe_le(low, item) && vfe_le(item, high)) return 1; item = vfe_wild_next(item, vfe_lo[i], vfe_mask[i]); end while (item != start);
                  end
                end
                foreach (vfe_step_seq[i]) if (vfe_seq_bin[vfe_step_seq[i]] == bin && vfe_step_index[i] == vfe_seq_length[vfe_step_seq[i]] - 1 &&
                    vfe_le(vfe_step_lo[i], high) && vfe_le(low, vfe_step_hi[i])) return 1;
                return 0;
              endfunction
              typedef longint vfe_list[$];
              function vfe_list vfe_values(int bin);
                vfe_list all; longint item; longint start;
                foreach (vfe_bin[i]) if (vfe_bin[i] == bin) begin
                  start = vfe_mask[i] == -64'sd1 ? vfe_lo[i] : vfe_wild_first(vfe_lo[i], vfe_mask[i]); item = start;
                  forever begin
                    all.push_back(item);
                    if (all.size() > 65536) $fatal(1, "a filter of a cross would try more than 65536 values of %s.%s", vfe_name, vfe_bin_name(bin));
                    if (vfe_mask[i] == -64'sd1) begin if (item == vfe_hi[i]) break; item++; end
                    else begin item = vfe_wild_next(item, vfe_lo[i], vfe_mask[i]); if (item == start) break; end
                  end
                end
                return all;
              endfunction
              virtual function int vfe_hit_bins();
                int n = 0;
                vfe_flush();
                foreach (vfe_hits[i]) if (vfe_live[i] && vfe_hits[i] >= option.at_least) n++;
                return n;
              endfunction
              virtual function int vfe_all_bins();
                int n = 0;
                foreach (vfe_live[i]) if (vfe_live[i]) n++;
                return n;
              endfunction
            endclass
            class RT_cross extends RT_item;
              RT_point vfe_points[$]; int unsigned vfe_hits[longint];
              int vfe_kinds[$]; string vfe_names[$]; bit vfe_enabled[$]; int unsigned vfe_bin_hits[$]; int vfe_sizes[$]; int vfe_automatic = 0; bit vfe_ready = 0;
              int vfe_set_id[$]; longint vfe_set_lo[$]; longint vfe_set_hi[$]; longint vfe_chosen[longint];
              longint vfe_keys[$]; longint vfe_single = -1; longint vfe_seen; bit vfe_steady = 0; int unsigned vfe_again = 0; bit vfe_illegal; bit vfe_sized = 0; bit vfe_plain = 0; int unsigned vfe_dense[];
              function new(); super.new(); endfunction
              virtual function bit vfe_select(int vfe_which, int vfe_t[$]); return 0; endfunction
              function void vfe_open(int kind, string name);
                vfe_kinds.push_back(kind); vfe_names.push_back(name); vfe_enabled.push_back(1); vfe_bin_hits.push_back(0); vfe_sizes.push_back(0);
              endfunction
              function void vfe_set(int id, longint low, longint high); vfe_set_id.push_back(id); vfe_set_lo.push_back(low); vfe_set_hi.push_back(high); endfunction
              function bit vfe_meets(int point, int bin, int id);
                foreach (vfe_set_id[i]) if (vfe_set_id[i] == id && vfe_points[point].vfe_bin_meets(bin, vfe_set_lo[i], vfe_set_hi[i])) return 1;
                return 0;
              endfunction
              // The bins of the cross that hold a combination, one bit each. An illegal one hides an ignored one, which hides the rest.
              function longint vfe_choose(int t[$]);
                longint found = 0; int kind = 0;
                foreach (vfe_kinds[w]) if (vfe_kinds[w] >= kind && vfe_select(w, t)) begin
                  if (vfe_kinds[w] > kind) begin found = 0; kind = vfe_kinds[w]; end
                  found |= 64'sd1 <<< w;
                end
                return found;
              endfunction
              // Finds out once how many combinations each bin of the cross holds, and how many are left over.
              function void vfe_prepare();
                int at[$]; int t[$]; int number; longint found;
                if (vfe_ready || vfe_kinds.size() == 0) return;
                vfe_ready = 1;
                foreach (vfe_points[i]) begin
                  number = vfe_points[i].vfe_next_live(-1);
                  if (number < 0) return;
                  t.push_back(number);
                end
                forever begin
                  found = vfe_choose(t);
                  if (found == 0) vfe_automatic++;
                  else foreach (vfe_sizes[w]) if (((found >> w) & 64'sd1) != 0) vfe_sizes[w]++;
                  number = t.size() - 1;
                  while (number >= 0) begin
                    t[number] = vfe_points[number].vfe_next_live(t[number]);
                    if (t[number] >= 0) break;
                    t[number] = vfe_points[number].vfe_next_live(-1); number--;
                  end
                  if (number < 0) break;
                end
              endfunction
              function void vfe_choose_for(longint key);
                int t[$]; longint rest = key;
                for (int i = vfe_points.size() - 1; i >= 0; i--) begin t.push_front(int'(rest % vfe_points[i].vfe_bins)); rest = rest / vfe_points[i].vfe_bins; end
                vfe_chosen[key] = vfe_choose(t);
              endfunction
              function void vfe_hit(longint key, int unsigned times);
                longint found = 0;
                if (vfe_kinds.size() != 0) begin
                  if (!vfe_chosen.exists(key)) vfe_choose_for(key);
                  found = vfe_chosen[key];
                  if (found != 0) begin
                    foreach (vfe_kinds[w]) if (((found >> w) & 64'sd1) != 0 && vfe_enabled[w]) begin
                      vfe_bin_hits[w] += times;
                      if (vfe_kinds[w] == 2) begin vfe_illegal = 1; $error("illegal bin %s.%s was hit", vfe_name, vfe_names[w]); end
                    end
                    return;
                  end
                end
                if (vfe_dense.size() != 0) begin vfe_dense[key] += times; return; end
                if (!vfe_hits.exists(key)) vfe_hits[key] = 0;
                vfe_hits[key] += times;
              endfunction
              function void vfe_flush();
                int unsigned times = vfe_again;
                if (times == 0) return;
                vfe_again = 0;
                vfe_repeat(times);
              endfunction
              function void vfe_guard(int bin, bit on); if (vfe_enabled[bin] != on) begin vfe_flush(); vfe_enabled[bin] = on; vfe_steady = 0; end endfunction
              // A small cross keeps a counter for each combination, a large one only for those that were hit.
              function void vfe_size();
                longint total = 1;
                vfe_sized = 1;
                foreach (vfe_points[i]) begin total *= vfe_points[i].vfe_bins; if (total > 4096) return; end
                vfe_dense = new[total]; vfe_plain = vfe_kinds.size() == 0;
              endfunction
              // The serial numbers of the coverpoints add up to the same as last time when none of them has found other bins.
              function bit vfe_same(longint serial);
                if (!vfe_steady || serial != vfe_seen || !vfe_on) return 0;
                vfe_again++;
                return 1;
              endfunction
              // The number of a combination of one bin from each coverpoint, and -1 when some coverpoint has none or several.
              function longint vfe_key(longint key, int only, int size); return key < 0 || only < 0 ? -64'sd1 : key * size + only; endfunction
              function void vfe_sample(longint serial, longint key);
                if (vfe_plain && key >= 0 && vfe_on) begin vfe_dense[key]++; return; end
                vfe_flush(); vfe_steady = 0; vfe_single = key;
                if (!vfe_on) return;
                if (!vfe_sized) vfe_size();
                vfe_seen = serial; vfe_illegal = 0;
                if (key < 0) vfe_combine();
                vfe_repeat(1);
                vfe_steady = !vfe_illegal;
              endfunction
              function void vfe_repeat(int unsigned times);
                if (vfe_single >= 0) vfe_hit(vfe_single, times); else foreach (vfe_keys[k]) vfe_hit(vfe_keys[k], times);
              endfunction
              function void vfe_combine();
                longint grown[$]; RT_point p;
                vfe_keys.delete(); vfe_keys.push_back(0);
                foreach (vfe_points[i]) begin
                  p = vfe_points[i];
                  grown.delete();
                  foreach (vfe_keys[k]) for (int b = 0; b < p.vfe_number; b++) grown.push_back(vfe_keys[k] * p.vfe_bins + (b == 0 ? p.vfe_first : p.vfe_others[b - 1]));
                  vfe_keys = grown;
                end
              endfunction
              virtual function int vfe_hit_bins();
                int n = 0;
                vfe_prepare(); vfe_flush();
                if (vfe_kinds.size() == 0 || option.cross_retain_auto_bins) begin
                  foreach (vfe_hits[k]) if (vfe_hits[k] >= option.at_least) n++;
                  foreach (vfe_dense[k]) if (vfe_dense[k] != 0 && vfe_dense[k] >= option.at_least) n++;
                end
                foreach (vfe_kinds[w]) if (vfe_kinds[w] == 0 && vfe_sizes[w] != 0 && vfe_bin_hits[w] >= option.at_least) n++;
                return n;
              endfunction
              virtual function int vfe_all_bins();
                int n = 1;
                if (vfe_kinds.size() != 0) begin
                  vfe_prepare();
                  n = option.cross_retain_auto_bins ? vfe_automatic : 0;
                  foreach (vfe_kinds[w]) if (vfe_kinds[w] == 0 && vfe_sizes[w] != 0) n++;
                  return n;
                end
                foreach (vfe_points[i]) n *= vfe_points[i].vfe_all_bins();
                return n;
              endfunction
            endclass
            class RT_group;
              RT_option option; RT_option type_option; RT_item vfe_items[$]; bit vfe_on = 1; bit vfe_counted = 1; static int vfe_unused;
              function new(); option = new; type_option = new; endfunction
              function void start(); vfe_on = 1; endfunction
              function void stop(); vfe_on = 0; endfunction
              function void set_inst_name(string name); option.name = name; endfunction
              function real vfe_ratio();
                real sum = 0.0; int weight = 0;
                foreach (vfe_items[i]) if (vfe_items[i].vfe_all_bins() != 0) begin
                  sum += vfe_items[i].option.weight * vfe_items[i].get_inst_coverage(); weight += vfe_items[i].option.weight;
                end
                // A group without bins has nothing left to cover.
                return !vfe_counted ? 0.0 : vfe_all_bins() == 0 ? 100.0 : weight == 0 ? 0.0 : sum / weight;
              endfunction
              function int vfe_hit_bins(); int n = 0; foreach (vfe_items[i]) n += vfe_items[i].vfe_hit_bins(); return n; endfunction
              function int vfe_all_bins(); int n = 0; foreach (vfe_items[i]) n += vfe_items[i].vfe_all_bins(); return n; endfunction
              function real get_inst_coverage(output int covered = vfe_unused, output int total = vfe_unused);
                covered = vfe_hit_bins(); total = vfe_all_bins();
                return vfe_ratio();
              endfunction
            endclass
            """;
    }
}
