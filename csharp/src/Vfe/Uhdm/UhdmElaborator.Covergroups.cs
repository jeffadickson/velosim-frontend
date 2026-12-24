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
            if (!source.Any(m => m is CovergroupDeclarationSyntax || m is ClassDeclarationSyntax type && HasCovergroup(type))) return null;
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
            string reason = uncountedCovergroups.TryGetValue(at, out var known) ? known : "it is declared in a generate block";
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
        /// transition bins, bin arrays, <c>with</c> filters, <c>iff</c>, options, crosses without bins of their own, arguments,
        /// <c>with function sample</c> and a clocking event.
        /// </summary>
        private sealed class CovergroupWriter(CovergroupDeclarationSyntax cg, string prefix, bool package, ClassDeclarationSyntax? owner)
        {
            private readonly StringBuilder classes = new(), fields = new(), create = new(), setup = new(), finish = new(), sample = new();
            private readonly string name = cg.Name.ValueText;
            private readonly string type = (owner is null ? "" : EmbeddedPrefix) + cg.Name.ValueText;
            private readonly Dictionary<string, string> points = [];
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
                        else always = $"always {Text(cg.Event)} foreach ( {name} :: vfe_all [ vfe_i ] ) {name} :: vfe_all [ vfe_i ] . sample ( ) ;\n";
                        break;
                }
                // Options may stand after the coverpoints that take their defaults from them.
                foreach (var option in cg.Members.Items.OfType<CoverageOptionSyntax>()) setup.Append("vfe_self . ").Append(Text(option.Expr)).Append(" ;\n");
                foreach (var member in cg.Members.Items)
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
                    if ( vfe_on ) {{(owner is null ? "" : "vfe_owner . ")}}{{prefix}}_sample_{{name}} ( this{{Pass(sampled)}} ) ;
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
                    {{load}}{{sample}}endfunction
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

            private string Item(string label, string kind)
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
                string label = point.Label?.Name.RawText ?? (point.Expr is IdentifierNameSyntax id ? id.Identifier.RawText : $"vfe_p{unnamed++}");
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
                            if (bins.Iff is { } iff) guards.Append(CultureInfo.InvariantCulture, $"{self} . vfe_enabled [ {group} ] = ( {Text(iff.Expr)} ) ? 1 : 0 ;\n");
                            Bins(bins, self, group++);
                            break;
                        default: throw new UncountedException("a coverpoint has a member of an unknown kind");
                    }
                finish.Append(CultureInfo.InvariantCulture, $"{self} . vfe_finish ( ) ;\n");
                sample.Append(CultureInfo.InvariantCulture, $"{self} . vfe_last . delete ( ) ;\n");
                if (point.Iff is { } condition) sample.Append(CultureInfo.InvariantCulture, $"if ( {Text(condition.Expr)} ) ");
                sample.Append(CultureInfo.InvariantCulture, $"begin\n{guards}if ( ! $isunknown ( {value} ) ) {self} . vfe_sample ( {value} ) ;\nend\n");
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
                    case DefaultCoverageBinInitializerSyntax { SequenceKeyword.IsEmpty: false }: throw new UncountedException("a bin counts default sequences");
                    case DefaultCoverageBinInitializerSyntax:
                        setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_default ( ) ;\n");
                        return;
                    case RangeCoverageBinInitializerSyntax ranges:
                        foreach (var item in ranges.Ranges.ValueRanges.Nodes) Range(item, self, ranges.WithClause, wildcard, bins.Size is not null);
                        break;
                    case TransListCoverageBinInitializerSyntax transitions when !wildcard:
                        foreach (var set in transitions.Sets.Nodes)
                        {
                            var steps = set.Ranges.Nodes.ToArray();
                            if (steps.Length is < 2 or > 64) throw new UncountedException("a transition has fewer than 2 or more than 64 steps");
                            setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_transition ( {steps.Length} ) ;\n");
                            for (int i = 0; i < steps.Length; i++)
                            {
                                if (steps[i].Repeat is not null) throw new UncountedException("a transition has a repetition");
                                var items = steps[i].Items.Nodes.ToArray();
                                if (bins.Size is not null && (items.Length > 1 || items[0] is ValueRangeExpressionSyntax))
                                    throw new UncountedException("an array of transition bins has a step with several values");
                                foreach (var item in items)
                                {
                                    var (low, high) = Bounds(item, self);
                                    setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_step ( {i} , {low} , {high} ) ;\n");
                                }
                            }
                        }
                        break;
                    default: throw new UncountedException("a bin is defined by an expression or by another coverpoint");
                }
                setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_close ( ) ;\n");
            }

            private static (string Low, string High) Bounds(ExpressionSyntax item, string self)
            {
                if (item is not ValueRangeExpressionSyntax range) return (Text(item), Text(item));
                if (range.Op.Kind != TokenKind.Colon)
                    throw new UncountedException("a bin has a tolerance range");
                return (Bound(range.Left, "vfe_min"), Bound(range.Right, "vfe_max"));
                string Bound(ExpressionSyntax side, string limit) => Text(side) == "$" ? $"{self} . {limit}" : Text(side);
            }

            private void Range(ExpressionSyntax item, string self, WithClauseSyntax? filter, bool wildcard, bool array)
            {
                if (wildcard && item is not ValueRangeExpressionSyntax)
                {
                    if (array || filter is not null) throw new UncountedException("a wildcard bin is an array or has a filter");
                    var (value, mask) = Wildcard(Text(item));
                    setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_wild ( {value} , {mask} ) ;\n");
                    return;
                }
                var (low, high) = Bounds(item, self);
                if (filter is null)
                {
                    setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_range ( {low} , {high} ) ;\n");
                    return;
                }
                setup.Append(CultureInfo.InvariantCulture, $$"""
                    begin
                    longint item = {{low}} ; longint vfe_end = {{high}} ;
                    if ( {{self}} . vfe_le ( item , vfe_end ) ) forever begin
                    if ( {{Text(filter.Expr)}} ) {{self}} . vfe_range ( item , item ) ;
                    if ( item == vfe_end ) break ;
                    item ++ ;
                    end
                    end

                    """);
            }

            // Splits a literal such as 4'b1??0 into its value and the mask of the digits that count.
            private static (string Value, string Mask) Wildcard(string literal)
            {
                string compact = literal.Replace(" ", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal);
                int quote = compact.IndexOf('\'');
                if (!compact.AsSpan().ContainsAny("xXzZ?")) return (literal, "~ 64'd0");
                int digits = quote + 1;
                if (digits < compact.Length && compact[digits] is 's' or 'S') digits++;
                char radix = digits < compact.Length ? char.ToLowerInvariant(compact[digits]) : ' ';
                string text = digits < compact.Length ? compact[(digits + 1)..] : "";
                char full = radix switch { 'b' => '1', 'o' => '7', 'h' => 'f', _ => ' ' };
                if (full == ' ' || text.Length == 0 || !text.All(c => char.IsAsciiHexDigit(c) || "xXzZ?".Contains(c))) throw new UncountedException("a wildcard bin is not a binary, octal or hexadecimal literal");
                string Convert(Func<char, char> digit) => compact[..quote] + "'" + radix + string.Concat(text.Select(digit));
                return (Convert(c => "xXzZ?".Contains(c) ? '0' : c), Convert(c => "xXzZ?".Contains(c) ? '0' : full));
            }

            private void Cross(CoverCrossSyntax cross)
            {
                if (cross.Members.Items.Any(m => m is not (CoverageOptionSyntax or EmptyMemberSyntax))) throw new UncountedException("a cross defines its own bins");
                string label = cross.Label?.Name.RawText ?? $"vfe_p{unnamed++}";
                var items = cross.Items.Nodes.Select(Text).ToArray();
                foreach (var item in items)
                    if (!points.TryGetValue(item, out string? kind) || kind != "point") throw new UncountedException($"a cross names {item}, which is not a coverpoint above it");
                string self = Item(label, "cross");
                foreach (var item in items) setup.Append(CultureInfo.InvariantCulture, $"{self} . vfe_points . push_back ( vfe_self . {item} ) ;\n");
                foreach (var option in cross.Members.Items.OfType<CoverageOptionSyntax>()) setup.Append(CultureInfo.InvariantCulture, $"{self} . {Text(option.Expr)} ;\n");
                if (cross.Iff is { } condition) sample.Append(CultureInfo.InvariantCulture, $"if ( {Text(condition.Expr)} ) ");
                sample.Append(CultureInfo.InvariantCulture, $"{self} . vfe_sample ( ) ;\n");
            }
        }

        // The classes behind every covergroup of one scope. RT_ becomes a prefix of that scope. All on one line per member,
        // so that the lines after it keep the numbers of the source.
        private const string CoverageRuntime = """
            class RT_option;
              string name = ""; string comment = ""; int weight = 1; int goal = 100; int at_least = 1; int auto_bin_max = 64;
              int cross_num_print_missing = 0; bit cross_retain_auto_bins = 0; bit detect_overlap = 0; bit per_instance = 0;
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
              int unsigned vfe_hits[$]; bit vfe_live[$]; int vfe_last[$];
              bit vfe_enabled[$]; string vfe_names[$]; int vfe_kind; int vfe_count; bit vfe_explicit = 0;
              longint vfe_lo[$]; longint vfe_hi[$]; longint vfe_mask[$]; int vfe_bin[$]; int vfe_group[$];
              longint vfe_new_lo[$]; longint vfe_new_hi[$]; longint vfe_new_mask[$]; int vfe_default_bin = -1; int vfe_default_group = 0; int vfe_default_kind = 0;
              int vfe_seq_bin[$]; int vfe_seq_group[$]; int vfe_seq_length[$]; longint vfe_seq_state[$]; longint vfe_seq_match[$];
              int vfe_step_seq[$]; int vfe_step_index[$]; longint vfe_step_lo[$]; longint vfe_step_hi[$];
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
                vfe_hits.push_back(0); vfe_live.push_back(1);
                return vfe_hits.size() - 1;
              endfunction
              function void vfe_put(longint low, longint high, longint mask, int bin);
                vfe_lo.push_back(low); vfe_hi.push_back(high); vfe_mask.push_back(mask); vfe_bin.push_back(bin); vfe_group.push_back(vfe_names.size() - 1);
              endfunction
              function void vfe_range(longint low, longint high);
                if (!vfe_le(low, high) || !vfe_le(low, vfe_max) || !vfe_le(vfe_min, high)) return;
                vfe_new_lo.push_back(vfe_le(low, vfe_min) ? vfe_min : low); vfe_new_hi.push_back(vfe_le(vfe_max, high) ? vfe_max : high);
                vfe_new_mask.push_back(-64'sd1);
              endfunction
              function void vfe_wild(longint value, longint mask);
                vfe_new_lo.push_back(value & mask); vfe_new_hi.push_back(value & mask); vfe_new_mask.push_back(mask);
              endfunction
              function void vfe_default();
                vfe_default_group = vfe_names.size() - 1; vfe_default_kind = vfe_kind; vfe_default_bin = vfe_add_bin();
                if (vfe_kind == 0) vfe_live[vfe_default_bin] = 0;
              endfunction
              function void vfe_transition(int length);
                if (vfe_seq_group.size() == 0 || vfe_seq_group[$] != vfe_names.size() - 1 || vfe_count >= 0) vfe_seq_bin.push_back(vfe_add_bin());
                else vfe_seq_bin.push_back(vfe_seq_bin[$]);
                vfe_seq_group.push_back(vfe_names.size() - 1); vfe_seq_length.push_back(length); vfe_seq_state.push_back(0); vfe_seq_match.push_back(0);
              endfunction
              function void vfe_step(int index, longint low, longint high);
                vfe_step_seq.push_back(vfe_seq_bin.size() - 1); vfe_step_index.push_back(index); vfe_step_lo.push_back(low); vfe_step_hi.push_back(high);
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
                // A bin whose values are all ignored or illegal does not count.
                foreach (vfe_live[b]) if (vfe_live[b]) begin
                  ignored = 0;
                  foreach (vfe_bin[i]) if (vfe_bin[i] == b) begin
                    ignored = vfe_mask[i] == -64'sd1 && vfe_covered_by_ignored(vfe_lo[i], vfe_hi[i]);
                    if (!ignored) break;
                  end
                  if (ignored) vfe_live[b] = 0;
                end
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
                if (bin == -2) $error("illegal bin %s.%s was hit", vfe_name, vfe_names[group]);
                if (bin < 0) return;
                vfe_hits[bin]++;
                if (vfe_live[bin]) vfe_last.push_back(bin);
              endfunction
              function void vfe_sample(longint value);
                int seen = -1; bit found = 0; longint v = value;
                if (!vfe_counted || !vfe_on) return;
                if (vfe_width < 64) v = vfe_signed ? (v <<< (64 - vfe_width)) >>> (64 - vfe_width) : v & vfe_max;
                foreach (vfe_seq_match[s]) vfe_seq_match[s] = 0;
                foreach (vfe_step_seq[i]) if (vfe_le(vfe_step_lo[i], v) && vfe_le(v, vfe_step_hi[i])) vfe_seq_match[vfe_step_seq[i]] |= 64'sd1 <<< vfe_step_index[i];
                foreach (vfe_seq_state[s]) begin
                  vfe_seq_state[s] = ((vfe_seq_state[s] <<< 1) | 64'sd1) & vfe_seq_match[s];
                  if (vfe_enabled[vfe_seq_group[s]] && ((vfe_seq_state[s] >> (vfe_seq_length[s] - 1)) & 64'sd1) != 0) begin
                    vfe_count_bin(vfe_seq_bin[s], vfe_seq_group[s]); found = 1;
                  end
                end
                foreach (vfe_bin[i]) if (vfe_bin[i] < 0 && vfe_enabled[vfe_group[i]] && vfe_le(vfe_lo[i], v & vfe_mask[i]) && vfe_le(v & vfe_mask[i], vfe_hi[i])) begin
                  vfe_count_bin(vfe_bin[i], vfe_group[i]);
                  return;
                end
                foreach (vfe_bin[i]) if (vfe_bin[i] >= 0 && vfe_bin[i] != seen && vfe_enabled[vfe_group[i]] && vfe_le(vfe_lo[i], v & vfe_mask[i]) && vfe_le(v & vfe_mask[i], vfe_hi[i])) begin
                  seen = vfe_bin[i]; found = 1;
                  vfe_count_bin(seen, vfe_group[i]);
                end
                if (!found && vfe_default_bin != -1 && vfe_enabled[vfe_default_group]) vfe_count_bin(vfe_default_bin, vfe_default_group);
              endfunction
              virtual function int vfe_hit_bins();
                int n = 0;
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
              function new(); super.new(); endfunction
              function void vfe_sample();
                longint keys[$]; longint grown[$]; RT_point p;
                if (!vfe_on) return;
                keys.push_back(0);
                foreach (vfe_points[i]) begin
                  p = vfe_points[i];
                  grown.delete();
                  foreach (keys[k]) foreach (p.vfe_last[b]) grown.push_back(keys[k] * p.vfe_hits.size() + p.vfe_last[b]);
                  keys = grown;
                end
                foreach (keys[k]) begin
                  if (!vfe_hits.exists(keys[k])) vfe_hits[keys[k]] = 0;
                  vfe_hits[keys[k]]++;
                end
              endfunction
              virtual function int vfe_hit_bins();
                int n = 0;
                foreach (vfe_hits[k]) if (vfe_hits[k] >= option.at_least) n++;
                return n;
              endfunction
              virtual function int vfe_all_bins();
                int n = 1;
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
