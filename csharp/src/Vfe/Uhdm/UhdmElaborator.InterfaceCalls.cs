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
                    if (arg is OrderedArgumentSyntax ordered)
                    {
                        if (sawNamed) return Reject("positional argument follows named argument");
                        if (pos>=formals.Count) return Reject("too many arguments");
                        if (UnwrapPropExpr(ordered.Expr) is { } expr) bound[pos]=expr;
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
                    call.AddListRef("Tf_call_args",LowerExpr(expr,scope,call,sm));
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
