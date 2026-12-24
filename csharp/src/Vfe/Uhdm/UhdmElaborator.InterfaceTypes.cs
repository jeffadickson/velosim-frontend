using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Both the binding pass and port expansion must agree on elided
        // ANSI headers. A new direction or explicit data type ends a group.
        private (string Name,string? View)? InterfaceHeader(ImplicitAnsiPortSyntax port,
            (string Name,string? View)? previous)
        {
            if (port.Header is InterfacePortHeaderSyntax header)
                return (header.NameOrKeyword.ValueText,header.Modport?.Member.ValueText);
            if (port.Header is not VariablePortHeaderSyntax variable ||
                !variable.Direction.IsEmpty || !variable.VarKeyword.IsEmpty) return null;
            if (variable.DataType is ImplicitTypeSyntax empty && empty.Signing.IsEmpty && empty.Dimensions.Count==0)
                return previous;
            return ExtractIfaceFromDataType(variable.DataType) is { } name ? (name,null) : null;
        }

        // Type parameters can depend on instances before the behavior pass.
        // Materialize only the requested root using normal argument binding.
        private void RequireInterface(ExpressionSyntax path,List<MemberSyntax> members,
            ScopeContext scope,UhdmNode owner,SourceManager sm,int depth)
        {
            ExpressionSyntax first=path;
            // A post-dot index (rack.row[0].T) wraps the receiver in
            // a select. Unwind mixed paths before looking for the root.
            while (true)
            {
                if (first is MemberAccessExpressionSyntax member) first=member.Left;
                else if (first is ScopedNameSyntax dotted) first=dotted.Left;
                else if (first is ElementSelectExpressionSyntax element) first=element.Left;
                else break;
            }
            string? root=first switch
            {
                IdentifierNameSyntax id=>id.Identifier.ValueText,
                IdentifierSelectNameSyntax array=>array.Identifier.ValueText,
                _=>null
            };
            if (root==null || scope.LookupBinding(root)!=null) return;
            foreach (var member in members)
                if (member is HierarchyInstantiationSyntax hi && interfaces.ContainsKey(hi.Type.ValueText))
                    foreach (var item in hi.Instances.Nodes)
                        if (item.Decl?.Name.ValueText==root)
                        {
                            if ((scope.EarlyInterfaces??=new(ReferenceEqualityComparer.Instance)).Add(hi))
                                ElaborateInstantiation(hi,scope,owner,sm,depth);
                            return;
                        }
        }

        // Read the selected instance's parameter (possibly a struct field)
        // without substituting defaults from the interface definition.
        private static bool TryInterfaceConstant(ScopeContext scope,List<string> parts,out ConstBits value)
        {
            value=default;
            var receiver=scope.LookupBinding(parts[0])?.Instance;
            if (receiver==null) return false;
            int index=1;
            while (index<parts.Count-1 && receiver.IfaceBindings.GetValueOrDefault(parts[index])?.Instance is { } child)
            {
                receiver=child;
                index++;
            }
            return receiver.WideParams.TryGetValue(string.Join('.',parts.Skip(index)),out value);
        }

        // Traverse concrete receivers only. A missing member cannot fall back
        // to an alias of the same name in the caller or an unrelated sibling.
        private static ScopeContext? InterfaceReceiver(ScopeContext scope,List<string> parts,int receivers)
        {
            if (receivers<1 || receivers>parts.Count) return null;
            var receiver=scope.LookupBinding(parts[0])?.Instance;
            for (int i=1;receiver!=null && i<receivers;i++)
                receiver=receiver.IfaceBindings.GetValueOrDefault(parts[i])?.Instance;
            return receiver;
        }

        // The width of a structure member below an interface signal, such as bus.request.address.
        private static long? InterfaceFieldWidth(ScopeContext scope,List<string> path)
        {
            for (int at=path.Count-2;at>0;at--)
            {
                if (InterfaceReceiver(scope,path,at) is not { } receiver) continue;
                if (!receiver.DeclTypes.TryGetValue(path[at],out var signal) || signal.AliasKind!=null ||
                    receiver.ArrayDims.ContainsKey(path[at])) return null;
                var type=signal.Typespec;
                for (int i=at+1;type!=null && i<path.Count;i++) type=UnwrapRefTypespec(FindStructMemberTypespec(type,path[i]));
                return type!=null && TypespecWidth(type) is > 0 and var width ? width : null;
            }
            return null;
        }

        private TypeInfo? InterfaceMemberType(ScopedNameSyntax path,ScopeContext scope,
            out IdentifierSelectNameSyntax? dimensions)
        {
            dimensions=path.Right as IdentifierSelectNameSyntax;
            string? name=path.Right is IdentifierNameSyntax id ? id.Identifier.ValueText :
                dimensions?.Identifier.ValueText;
            var parts=new List<string>();
            if (name==null || !CollectDottedPartsEval(path.Left,scope,parts) || parts.Count==0)
                return null;
            if (InterfaceReceiver(scope,parts,parts.Count) is not { } receiver ||
                !receiver.Typedefs.TryGetValue(name,out var member)) return null;
            if (dimensions!=null)
                foreach (var select in dimensions.Selectors.Items)
                    if (select.Selector is not RangeSelectSyntax range ||
                        EvalConst(range.Left,scope)==null || EvalConst(range.Right,scope)==null) return null;
            return member;
        }
    }
}
