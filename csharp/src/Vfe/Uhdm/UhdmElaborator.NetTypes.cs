using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

/// <summary>
/// User-defined net types (IEEE 1800-2023 6.6.7). The name becomes an alias of the data type, so a net of that type
/// becomes a variable driven by its assignments. When the type has a resolution function, the drivers become the elements
/// of an array and the net gets what the function returns for them. Drivers that can't be collected are errors.
/// </summary>
public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        private sealed record NetTypeDef(DataTypeSyntax Type, string? Function, string Package);

        // By package ("" for the compilation unit) and name.
        private readonly Dictionary<(string Package, string Name), NetTypeDef> netTypes = [];
        private readonly Dictionary<string, ModuleDeclarationSyntax> moduleSyntax = new(StringComparer.Ordinal);
        private bool anyNetTypes;

        private void CollectNetTypes(CompilationUnitSyntax unit)
        {
            Collect(unit.Members.Items, "");
            foreach (var module in unit.Members.Items.OfType<ModuleDeclarationSyntax>())
            {
                string name = module.Header.Name.ValueText;
                if (module.Kind == SyntaxKind.PackageDeclaration) Collect(module.Members.Items, name);
                else
                {
                    moduleSyntax[name] = module;
                    anyNetTypes |= module.Members.Items.Any(m => m is NetTypeDeclarationSyntax);
                }
            }

            void Collect(IEnumerable<MemberSyntax> members, string package)
            {
                foreach (var declared in members.OfType<NetTypeDeclarationSyntax>())
                {
                    netTypes[(package, declared.Name.ValueText)] = Define(declared, package);
                    anyNetTypes = true;
                }
            }
        }

        // A function without a package in its name comes from the package of the net type.
        private static NetTypeDef Define(NetTypeDeclarationSyntax declared, string package)
        {
            string? function = declared.WithFunction is { } with ? CovergroupWriter.Text(with.Name) : null;
            if (package.Length > 0 && declared.WithFunction?.Name is IdentifierNameSyntax) function = $"{package} :: {function}";
            return new(declared.Type, function, package);
        }

        private List<MemberSyntax> LowerNetTypes(CompilationUnitSyntax unit, List<MemberSyntax> source, SourceManager sm)
        {
            if (!netTypesCollected)
                foreach (var tree in trees)
                    if (tree.Root is CompilationUnitSyntax known) CollectNetTypes(known);
            netTypesCollected = true;
            // The units of a library arrive later.
            CollectNetTypes(unit);
            if (!anyNetTypes) return source;
            var imports = new List<PackageImportDeclarationSyntax>();
            return source.ConvertAll(member =>
            {
                if (member is PackageImportDeclarationSyntax import) imports.Add(import);
                return member is ModuleDeclarationSyntax module ? new NetTypeLowering(this, module, imports, sm).Lower() : WithoutNetType(member);
            });
        }

        private bool netTypesCollected;

        private static MemberSyntax WithoutNetType(MemberSyntax member) => member is not NetTypeDeclarationSyntax declared ? member :
            new TypedefDeclarationSyntax(declared.Attributes, MakeToken(TokenKind.TypedefKeyword, "typedef", declared.Keyword.Location), declared.Type, declared.Name,
                SyntaxList<VariableDimensionSyntax>.Empty, declared.Semi);

        private sealed class NetTypeLowering
        {
            private sealed record ResolvedNet(string Type, string Function, bool Port)
            {
                public readonly List<string> Drivers = [];
            }

            private readonly Impl owner;
            private readonly ModuleDeclarationSyntax module;
            private readonly SourceManager sm;
            private readonly Dictionary<string, NetTypeDef> visible = new(StringComparer.Ordinal);
            private readonly Dictionary<string, ResolvedNet> resolved = new(StringComparer.Ordinal);
            private readonly List<MemberSyntax> members = [];

            public NetTypeLowering(Impl owner, ModuleDeclarationSyntax module, IEnumerable<PackageImportDeclarationSyntax> unitImports, SourceManager sm)
            {
                (this.owner, this.module, this.sm) = (owner, module, sm);
                foreach (var ((package, name), type) in owner.netTypes)
                    if (package.Length == 0) visible[name] = type;
                var imports = unitImports.Concat(module.Header.Imports.Items).Concat(module.Members.Items.OfType<PackageImportDeclarationSyntax>());
                foreach (var item in imports.SelectMany(i => i.Items.Nodes))
                    foreach (var ((package, name), type) in owner.netTypes)
                        if (package == item.Package.ValueText && (item.Item.RawText == "*" || item.Item.ValueText == name)) visible[name] = type;
                foreach (var declared in module.Members.Items.OfType<NetTypeDeclarationSyntax>())
                    visible[declared.Name.ValueText] = Define(declared, "");
            }

            public ModuleDeclarationSyntax Lower()
            {
                if (module.Kind == SyntaxKind.PackageDeclaration) members.AddRange(module.Members.Items.Select(WithoutNetType));
                else
                {
                    FindResolvedNets();
                    foreach (var member in module.Members.Items) Lower(member);
                    foreach (var (name, net) in resolved) Resolve(name, net);
                }
                return new ModuleDeclarationSyntax(module.Kind, module.Attributes, module.Header, new SyntaxList<MemberSyntax>(members), module.Endmodule, module.BlockName);
            }

            private void FindResolvedNets()
            {
                foreach (var port in PortsOf(module))
                    if (port.Type is { } type && FunctionOf(type) is { } function)
                    {
                        if (port.Direction != TokenKind.InputKeyword) Refuse(port.Name.Location, $"port '{port.Name.ValueText}', which has drivers in more than one module");
                        else resolved[port.Name.ValueText] = new(CovergroupWriter.Text(type), function, true);
                    }
                foreach (var member in module.Members.Items)
                    if (NetsOf(member) is var (type, _, nets) && FunctionOf(type) is { } function)
                        foreach (var net in nets.Nodes)
                            if (module.Kind == SyntaxKind.InterfaceDeclaration) Refuse(net.Name.Location, $"net '{net.Name.ValueText}' of an interface");
                            else if (net.Dimensions.Count > 0) Refuse(net.Name.Location, $"array of nets '{net.Name.ValueText}'");
                            else resolved[net.Name.ValueText] = new(CovergroupWriter.Text(type), function, false);
            }

            private void Lower(MemberSyntax member)
            {
                switch (member)
                {
                    case var _ when NetsOf(member) is var (type, delay, nets):
                        if (delay is not null) Refuse(member.FirstToken()!.Location, "net with a delay");
                        if (delay is null && nets.Nodes.All(net => net.Initializer is null)) { members.Add(member); return; }
                        foreach (var net in nets.Nodes)
                        {
                            Generate($"{CovergroupWriter.Text(type)} {CovergroupWriter.Text(new DeclaratorSyntax(net.Name, net.Dimensions, null))} ;", net.Name.Location);
                            // The initializer of a net is a driver.
                            if (net.Initializer is not { } value) continue;
                            string driver = CovergroupWriter.Text(value.Expr);
                            if (resolved.TryGetValue(net.Name.ValueText, out var known)) known.Drivers.Add(driver);
                            else Generate($"assign {net.Name.RawText} = {driver} ;", net.Name.Location);
                        }
                        return;
                    case ContinuousAssignSyntax assign when assign.Assignments.Nodes.Any(a => Mentioned(TargetOf(a)) is not null):
                        foreach (var assignment in assign.Assignments.Nodes)
                        {
                            if (assignment is BinaryExpressionSyntax { Left: IdentifierNameSyntax { Identifier: var name }, Right: var value } && assign.Delay is null &&
                                resolved.TryGetValue(name.ValueText, out var net)) net.Drivers.Add(CovergroupWriter.Text(value));
                            else if (Mentioned(TargetOf(assignment)) is { } part) Refuse(assign.Assign.Location, $"net '{part}' driven in part or with a delay");
                            else members.Add(new ContinuousAssignSyntax(assign.Attributes, assign.Assign, assign.Strength, assign.Delay, new SeparatedSyntaxList<ExpressionSyntax>([assignment]), assign.Semi));
                        }
                        return;
                    default:
                        CheckDrivers(member, false);
                        members.Add(WithoutNetType(member));
                        return;
                }
            }

            // Drivers inside generate blocks, and those of instances and gates, can't be collected.
            private void CheckDrivers(SyntaxNode? member, bool generated)
            {
                switch (member)
                {
                    case ContinuousAssignSyntax assign when generated:
                        foreach (var assignment in assign.Assignments.Nodes)
                            if (Mentioned(TargetOf(assignment)) is { } net) Refuse(assign.Assign.Location, $"net '{net}' driven in a generate block");
                        break;
                    case PrimitiveInstantiationSyntax gate:
                        if (Mentioned(gate) is { } driven) Refuse(gate.Type.Location, $"net '{driven}' connected to a gate");
                        break;
                    case HierarchyInstantiationSyntax instances:
                        foreach (var instance in instances.Instances.Nodes) CheckConnections(instances, instance);
                        break;
                    case GenerateRegionSyntax region:
                        foreach (var item in region.Members.Items) CheckDrivers(item, true);
                        break;
                    case GenerateBlockSyntax block:
                        foreach (var item in block.Members.Items) CheckDrivers(item, true);
                        break;
                    case LoopGenerateSyntax loop: CheckDrivers(loop.Block, true); break;
                    case IfGenerateSyntax choice:
                        CheckDrivers(choice.Block, true);
                        CheckDrivers(choice.ElseClause?.Clause, true);
                        break;
                    case CaseGenerateSyntax choice:
                        foreach (var item in choice.Items.Items)
                            CheckDrivers(item switch { StandardCaseItemSyntax s => s.Clause, DefaultCaseItemSyntax d => d.Clause, _ => null }, true);
                        break;
                    case MemberSyntax nets when generated && NetsOf(nets) is var (type, _, declared):
                        if (FunctionOf(type) is not null) Refuse(nets.FirstToken()!.Location, "net in a generate block");
                        else if (declared.Nodes.Any(net => net.Initializer is not null)) Refuse(nets.FirstToken()!.Location, "net with an assignment in its declaration in a generate block");
                        break;
                }
            }

            private void CheckConnections(HierarchyInstantiationSyntax type, HierarchicalInstanceSyntax instance)
            {
                if (resolved.Count == 0) return;
                var ports = owner.moduleSyntax.TryGetValue(type.Type.ValueText, out var target) ? PortsOf(target).ToArray() : [];
                int position = 0;
                foreach (var connection in instance.Connections.Nodes)
                {
                    var (net, port) = connection switch
                    {
                        OrderedPortConnectionSyntax ordered => (Mentioned(ordered.Expr), ports.ElementAtOrDefault(position)),
                        NamedPortConnectionSyntax named => (named.OpenParen.IsEmpty ? Mentioned(named) : named.Expr is null ? null : Mentioned(named.Expr),
                            ports.FirstOrDefault(p => p.Name.ValueText == named.Name.ValueText)),
                        WildcardPortConnectionSyntax => ports.FirstOrDefault(p => p.Direction != TokenKind.InputKeyword && resolved.ContainsKey(p.Name.ValueText)) is { Name.IsEmpty: false } found
                            ? (found.Name.ValueText, found) : (null, default),
                        _ => (null, default),
                    };
                    position++;
                    if (net is not null && port.Direction != TokenKind.InputKeyword) Refuse(type.Type.Location, $"net '{net}' driven by an instance of '{type.Type.ValueText}'");
                }
            }

            private void Resolve(string name, ResolvedNet net)
            {
                var at = module.Header.Name.Location;
                if (net.Drivers.Count == 0) return;
                if (net.Port) { Refuse(at, $"input port '{name}', which is also driven inside the module"); return; }
                string array = "vfe_drivers_" + name;
                Generate($"{net.Type} {array} [ {net.Drivers.Count} ] ; {string.Concat(net.Drivers.Select((driver, i) => $"assign {array} [ {i} ] = {driver} ; "))}" +
                    $"assign {name} = {net.Function} ( {array} ) ;", at);
            }

            private void Generate(string text, SourceLocation at) => members.AddRange(owner.ParseGenerated(text, at, sm));

            private void Refuse(SourceLocation at, string what) =>
                owner.AddError($"VFE_NETTYPE {sm.GetFileName(at)}:{sm.GetLineNumber(at)} a net type with a resolution function is not supported for the {what}");

            private static SyntaxNode TargetOf(ExpressionSyntax assignment) => assignment is BinaryExpressionSyntax { Left: var target } ? target : assignment;

            // The first net with a resolution function in the text of a node.
            private string? Mentioned(SyntaxNode? node)
            {
                string? found = null, last = null;
                if (node is not null && resolved.Count > 0)
                    SyntaxPrinter.VisitTokens(node, token =>
                    {
                        if (token.Kind == TokenKind.Identifier && resolved.ContainsKey(token.ValueText) && (last != "." || node is NamedPortConnectionSyntax)) found ??= token.ValueText;
                        last = token.RawText;
                    });
                return found;
            }

            private (NamedTypeSyntax Type, TimingControlSyntax? Delay, SeparatedSyntaxList<DeclaratorSyntax> Nets)? NetsOf(MemberSyntax member) => member switch
            {
                DataDeclarationSyntax { Type: NamedTypeSyntax type } data when Find(type) is not null => (type, null, data.Declarators),
                UserDefinedNetDeclarationSyntax net => (new NamedTypeSyntax(new IdentifierNameSyntax(net.NetType)), net.Delay, net.Declarators),
                _ => null,
            };

            private NetTypeDef? Find(NamedTypeSyntax type) => type.Name switch
            {
                IdentifierNameSyntax { Identifier.ValueText: var name } => visible.GetValueOrDefault(name),
                ScopedNameSyntax { Left: IdentifierNameSyntax package, Right: IdentifierNameSyntax name } => owner.netTypes.GetValueOrDefault((package.Identifier.ValueText, name.Identifier.ValueText)),
                _ => null,
            };

            // A net type made from another one keeps its function.
            private string? FunctionOf(NamedTypeSyntax type)
            {
                var found = Find(type);
                for (int depth = 0; found is { Function: null, Type: NamedTypeSyntax origin } && depth < 100_000; depth++)
                    found = found.Package.Length > 0 && origin.Name is IdentifierNameSyntax { Identifier.ValueText: var name } && owner.netTypes.TryGetValue((found.Package, name), out var sibling)
                        ? sibling : Find(origin);
                return found?.Function;
            }

            private readonly record struct Port(Token Name, TokenKind Direction, NamedTypeSyntax? Type);

            private static IEnumerable<Port> PortsOf(ModuleDeclarationSyntax module)
            {
                var direction = TokenKind.InOutKeyword;
                NamedTypeSyntax? type = null;
                if (module.Header.Ports is AnsiPortListSyntax ansi)
                    foreach (var port in ansi.Ports.Nodes)
                    {
                        if (port is ImplicitAnsiPortSyntax plain)
                        {
                            Follow(plain.Header);
                            yield return new(plain.Declarator.Name, direction, type);
                        }
                        else if (port is ExplicitAnsiPortSyntax named)
                        {
                            if (!named.Direction.IsEmpty) direction = named.Direction.Kind;
                            yield return new(named.Name, direction, null);
                        }
                    }
                else if (module.Header.Ports is NonAnsiPortListSyntax list)
                    foreach (var port in list.Ports.Nodes)
                    {
                        string name = CovergroupWriter.Text(port);
                        foreach (var declared in module.Members.Items.OfType<PortDeclarationSyntax>())
                            foreach (var item in declared.Declarators.Nodes)
                                if (item.Name.RawText == name)
                                {
                                    (direction, type) = (TokenKind.InOutKeyword, null);
                                    Follow(declared.Header);
                                    yield return new(item.Name, direction, type);
                                }
                    }

                // A port without a direction or a type takes those of the port before it.
                void Follow(PortHeaderSyntax header)
                {
                    var (given, data) = header switch
                    {
                        VariablePortHeaderSyntax v => (v.Direction, v.DataType),
                        NetPortHeaderSyntax n => (n.Direction, n.DataType),
                        _ => (default, null),
                    };
                    if (given is { IsEmpty: false }) direction = given.Kind;
                    if (given is { IsEmpty: false } || data is not ImplicitTypeSyntax) type = data as NamedTypeSyntax;
                }
            }
        }
    }
}
