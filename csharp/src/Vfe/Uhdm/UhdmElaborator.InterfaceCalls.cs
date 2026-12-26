using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    // The subroutine target is an elaborated instance member. Never rebuild
    // a method table from the definition when passing on a restricted view.
    private sealed record InterfaceBinding(string Type, IReadOnlyDictionary<string,UhdmNode> Methods, ScopeContext? Instance=null,
        IReadOnlyList<ScopeContext>? Elements=null)
    {
        public InterfaceBinding Restrict(ModuleDef definition,string? view)
        {
            if (view==null) return this;
            var visible=new Dictionary<string,UhdmNode>(StringComparer.Ordinal);
            foreach (var member in definition.Syntax.Members.Items)
                if (member is ModportDeclarationSyntax declaration)
                    foreach (var item in declaration.Items.Nodes)
                        if (item.Name.ValueText==view)
                            foreach (var port in item.Ports.Ports.Nodes)
                                if (port is ModportSubroutinePortListSyntax subList &&
                                    subList.ImportExport.Kind is TokenKind.ImportKeyword or TokenKind.ExportKeyword)
                                    foreach (var entry in subList.Ports.Nodes)
                                    {
                                        string? entryName = entry switch
                                        {
                                            ModportNamedPortSyntax named => named.Name.ValueText,
                                            ModportSubroutinePortSyntax sub => sub.Prototype.Name is IdentifierNameSyntax sid ? sid.Identifier.ValueText : null,
                                            _ => null,
                                        };
                                        if (entryName != null && Methods.TryGetValue(entryName, out var target))
                                            visible[entryName] = target;
                                    }
            return this with { Methods=visible };
        }
    }

    private sealed partial class Impl
    {
        // IEEE 1800-2023 25.7.4: an interface may declare a subroutine whose body is in
        // a module, as in "function int port.name(...)". The routine is shared by every
        // user of the interface instance but reads the names of the module.
        private readonly Dictionary<UhdmNode, (ScopeContext Scope, bool Function)> externBodies = new(ReferenceEqualityComparer.Instance);

        private static bool IsExportedMethod(FunctionDeclarationSyntax fd) =>
            fd.Prototype.Name is ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Left: IdentifierNameSyntax, Right: IdentifierNameSyntax };

        private void DeclareExternMethod(FunctionPrototypeSyntax prototype, bool forkJoin, ScopeContext scope, UhdmNode inst, SourceManager sm)
        {
            string name = ExtractNameText(prototype.Name);
            bool function = prototype.Keyword.Kind == TokenKind.FunctionKeyword;
            var routine = db.Create(function ? UhdmObjectType.Function : UhdmObjectType.Task);
            routine.Parent = inst;
            SetLoc(routine, prototype, sm);
            routine.SetString("VpiName", name);
            routine.SetString("VpiFullName", scope.HierPath + "." + name);
            if (forkJoin)
                AddError($"VFE_EXTERN_METHOD {routine.File}:{routine.LineNo} extern forkjoin task '{name}' is not supported");
            externBodies[routine] = (ElaborateSignature(prototype, function, routine, name, scope, sm), function);
            (scope.ExternMethods ??= new(StringComparer.Ordinal))[name] = routine;
        }

        // "export task name(...)" in a modport, with the full prototype, also declares
        // the method when the interface itself does not (IEEE 1800-2023 25.7.3).
        private void DeclareModportExports(ModuleDeclarationSyntax definition, Dictionary<string, UhdmNode> methods,
            ScopeContext scope, UhdmNode inst, SourceManager sm)
        {
            foreach (var list in definition.Members.Items.OfType<ModportDeclarationSyntax>().SelectMany(x => x.Items.Nodes)
                         .SelectMany(x => x.Ports.Ports.Nodes).OfType<ModportSubroutinePortListSyntax>()
                         .Where(x => x.ImportExport.Kind == TokenKind.ExportKeyword))
                foreach (var entry in list.Ports.Nodes.OfType<ModportSubroutinePortSyntax>())
                {
                    string name = ExtractNameText(entry.Prototype.Name);
                    if (methods.ContainsKey(name)) continue;
                    DeclareExternMethod(entry.Prototype, false, scope, inst, sm);
                    methods[name] = scope.ExternMethods![name];
                }
        }

        private UhdmNode? BindExportedMethod(FunctionDeclarationSyntax fd, ScopeContext scope, SourceManager sm, out string name)
        {
            var path = (ScopedNameSyntax)fd.Prototype.Name;
            string port = ExtractNameText(path.Left);
            name = ExtractNameText(path.Right);
            bool function = fd.Kind == SyntaxKind.FunctionDeclaration;
            UhdmNode? routine = null;
            if (scope.ScopeNode is not { ObjectType: UhdmObjectType.ModuleInst } owner || !scope.IfaceBindings.TryGetValue(port, out var binding) ||
                !binding.Methods.TryGetValue(name, out routine) || !externBodies.Remove(routine, out var declared) || declared.Function != function ||
                !routine.GetFieldList("Io_decls").Select(x => x.Name).SequenceEqual(
                    (fd.Prototype.PortList?.Ports.Nodes ?? []).OfType<FunctionPortSyntax>().Select(x => x.Declarator.Name.ValueText)))
            {
                ReportIllegal("VFE_EXTERN_METHOD", fd.Prototype.Name.FirstToken(), sm,
                    $"{port}.{name} needs one matching extern declaration in the interface, visible through the port, and only one body");
                return null;
            }
            routine.Parent = owner;
            SetLoc(routine, fd, sm);
            routine.SetString("VpiFullName", scope.HierPath + "." + name);
            owner.AddListRef("Task_funcs", routine);
            declared.Scope.Parent = scope;
            declared.Scope.HierPath = scope.HierPath + "." + name;
            declared.Scope.AutomaticLocals = fd.Prototype.Lifetime.Kind == TokenKind.AutomaticKeyword ||
                fd.Prototype.Lifetime.IsEmpty && scope.AutomaticLocals;
            routine.SetBool("VpiAutomatic", declared.Scope.AutomaticLocals);
            preBuiltFnScopes[routine] = declared.Scope;
            return routine;
        }

        // Calls through a virtual interface whose interface is elaborated later, as in a class of a package.
        // Their arguments wait for it, because the types of the formals say how a pattern is read.
        private readonly List<Action> lateArguments = [];
        private bool interfacesKnown;

        private UhdmNode? RoutineBehind(string view, string name) => interfaceScopes.GetValueOrDefault(view)?.Functions.GetValueOrDefault(name);

        private void PassLateArguments()
        {
            interfacesKnown = true;
            foreach (var pass in lateArguments) pass();
            lateArguments.Clear();
        }

        // The flattened data ports alias signals in the caller. A routine call
        // must instead refer to the original task/function and its own scope.
        private UhdmNode InterfaceCall(InterfaceBinding binding, MemberAccessExpressionSyntax member,
            ArgumentListSyntax? args, ScopeContext scope,UhdmNode owner,SourceManager sm,bool statement)
        {
            string name=member.Name.ValueText;
            binding.Methods.TryGetValue(name,out var target);
            bool function=target?.ObjectType==UhdmObjectType.Function;
            var call=db.Create(function ? UhdmObjectType.FuncCall : UhdmObjectType.TaskCall);
            call.Parent=owner;
            SetLoc(call,member,sm);
            call.SetString("VpiName",name);
            UhdmNode Reject(string reason)
            {
                AddError($"VFE_INTERFACE_CALL {call.File}:{call.LineNo} {binding.Type}.{name} {reason}");
                return call;
            }
            if (target==null) return Reject("missing or hidden by modport");
            if (!statement && !function) return Reject("task cannot return a value");
            call.SetRef(function ? "Function" : "Task",target);
            var formals=target.GetFieldList("Io_decls");
            var bound=new ExpressionSyntax?[formals.Count];
            var assigned=new bool[formals.Count];
            int pos=0;
            bool sawNamed=false;
            if (args!=null)
            {
                foreach (var arg in args.Parameters.Nodes)
                {
                    // An argument left out between two commas takes its default (IEEE 1800-2023 13.5.3).
                    if (arg is OrderedArgumentSyntax or EmptyArgumentSyntax)
                    {
                        if (sawNamed) return Reject("positional argument follows named argument");
                        if (pos>=formals.Count) return Reject("too many arguments");
                        if (arg is OrderedArgumentSyntax ordered && UnwrapPropExpr(ordered.Expr) is { } expr) bound[pos]=expr;
                        assigned[pos]=true;
                        pos++;
                    }
                    else if (arg is NamedArgumentSyntax named)
                    {
                        sawNamed=true;
                        string aname=named.Name.ValueText;
                        int idx=-1;
                        for (int k=0;k<formals.Count;k++)
                            if (formals[k].Name==aname) { idx=k; break; }
                        if (idx<0) return Reject($"unknown named argument '{aname}'");
                        if (assigned[idx]) return Reject($"duplicate argument '{aname}'");
                        if (UnwrapPropExpr(named.Expr) is { } expr) bound[idx]=expr;
                        assigned[idx]=true;
                    }
                    else
                    {
                        return Reject("unsupported argument syntax");
                    }
                }
            }
            for (int i=0;i<formals.Count;i++)
            {
                if (bound[i] is { } expr)
                {
                    call.AddListRef("Tf_call_args",LowerActual(expr,formals[i],scope,call,sm,null));
                }
                else if (formals[i].GetFieldRef("Expr") is { } defExpr)
                {
                    call.AddListRef("Tf_call_args",defExpr);
                }
                else
                {
                    return Reject($"missing required argument '{formals[i].Name}'");
                }
            }
            return call;
        }
    }
}
