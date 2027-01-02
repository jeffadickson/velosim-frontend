using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

// A variable that is named through a clocking block, as in `cb.lanes[1]`, `bus.cb.lanes[1]` or `driver.bus.cb.lanes[1]`
// (IEEE 1800-2023 14.8). It has the dimensions of the variable behind the block's input or output.
public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // One instance of each interface with each set of parameters, for what its declarations say.
        private readonly Dictionary<string, ScopeContext> interfaceScopes = new(StringComparer.Ordinal);

        // Every dotted name asks for the variable behind a clocking block, and that looks up each part of the name again.
        private bool hasClockingBlocks;

        // The scope and the name of the variable behind a clocking input or output.
        private (ScopeContext Home, string Name)? ClockedSignal(ExpressionSyntax? receiver, ScopeContext scope)
        {
            if (!hasClockingBlocks || ClockingPath(receiver) is not var (block, member)) return null;
            if (block is IdentifierNameSyntax local)
            {
                for (var home = scope; home is not null; home = home.Parent)
                    if (home.Decls.TryGetValue(local.Identifier.ValueText, out var declared))
                        return SignalBehind(home, declared, member);
                return null;
            }
            if (ClockingPath(block) is not var (owner, name)) return null;
            if (VirtualInterface(owner, scope) is { } type)
                return interfaceScopes.TryGetValue(type, out var home) && home.Decls.TryGetValue(name, out var declared) ? SignalBehind(home, declared, member) : null;
            return HierarchicalOwner(block, scope) is var (instance, own) && instance.LookupDecl(own) is { } found
                ? SignalBehind(instance, found, member) : null;
        }

        private static (ExpressionSyntax Owner, string Member)? ClockingPath(ExpressionSyntax? path) => path switch
        {
            MemberAccessExpressionSyntax access => (access.Left, access.Name.ValueText),
            ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierNameSyntax member } name => (name.Left, member.Identifier.ValueText),
            _ => null,
        };

        private static (ScopeContext, string)? SignalBehind(ScopeContext home, UhdmNode block, string member)
        {
            if (block.ObjectType != UhdmObjectType.ClockingBlock) return null;
            var item = block.GetFieldList("Clocking_io_decls").FirstOrDefault(i => i.Name == member);
            return item?.GetFieldRef("Expr") is { ObjectType: UhdmObjectType.RefObj } signal && home.LookupDecl(signal.Name) is not null ? (home, signal.Name) : null;
        }

        // The scope and the name of the variable that a dotted path names: a signal of another instance,
        // a property of a class, or a signal behind a virtual interface.
        private (ScopeContext Home, string Name)? MemberHome(ExpressionSyntax? target, ScopeContext scope)
        {
            return HierarchicalOwner(target, scope) ?? PropertyHome(target, scope);
        }

        // The same for a variable that an object or a virtual interface holds.
        private (ScopeContext Home, string Name)? PropertyHome(ExpressionSyntax? target, ScopeContext scope)
        {
            if (target is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Right: IdentifierNameSyntax shared } path)
            {
                var member = shared.Identifier.ValueText;
                for (var cls = ClassReceiver(path, scope, new SourceManager()); cls is not null;
                     cls = cls.GetFieldRef("Extends")?.GetFieldRef("Class_typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn"))
                    if (classEnvironments.TryGetValue(cls, out var members) && members.Decls.ContainsKey(member)) return (members, member);
                return null;
            }
            if (ClockingPath(target) is not var (owner, name)) return null;
            var home = ReceiverClass(owner, scope) is { } type ? classEnvironments.GetValueOrDefault(type)
                : VirtualInterface(owner, scope) is { } view ? interfaceScopes.GetValueOrDefault(view) : null;
            return home?.LookupDecl(name) is not null ? (home, name) : null;
        }

        private TypeInfo? MemberTypeInfo(ExpressionSyntax? target, ScopeContext scope, bool arrays = false) =>
            MemberHome(target, scope) is var (home, name) &&
            (arrays || home.LookupDecl(name)?.ObjectType != UhdmObjectType.ArrayVar && home.LookupArrayDims(name) is null) ? home.LookupDeclType(name) : null;

        // The interface that the type of a virtual interface names.
        private string? VirtualInterface(ExpressionSyntax owner, ScopeContext scope)
        {
            if (referencedVifDefs.Count == 0) return null;
            var type = UnwrapRefTypespec(owner is IdentifierNameSyntax id ? scope.LookupDecl(id.Identifier.ValueText)?.GetFieldRef("Typespec")
                : TryInferExprType(owner, scope, null, new SourceManager())?.Typespec ??
                    (PropertyHome(owner, scope) is var (home, member) ? home.LookupDecl(member)?.GetFieldRef("Typespec") : null));
            if (type is not { ObjectType: UhdmObjectType.InterfaceTypespec }) return null;
            string name = type.GetFieldString("VpiDefName");
            if (name.Length == 0) name = type.Name;
            int view = name.IndexOf('.');
            return view < 0 ? name : name[..view];
        }

        // Whether the interface behind a virtual interface may not have been elaborated yet.
        private bool AwaitsClockedSignal(ExpressionSyntax receiver, ScopeContext scope) =>
            ClockingPath(receiver) is var (block, _) && (ClockingPath(block) is var (owner, _) && VirtualInterface(owner, scope) is not null ||
                VirtualInterface(block, scope) is { } view && !interfaceScopes.ContainsKey(view));

        // An element or bits of such a variable. The path stays, so that the reader finds the clocking block.
        private UhdmNode? ClockedSelect(ExpressionSyntax receiver, IReadOnlyList<ElementSelectSyntax> sels, SyntaxNode location, ScopeContext scope,
            UhdmNode parent, SourceManager sm)
        {
            if (ClockedSignal(receiver, scope) is not var (home, name) || home.LookupDeclType(name) is not { } type) return null;
            var shape = home.LookupArrayDims(name);
            int rank = shape?.Dims.Length ?? 0;
            if (rank < 2 && type.PackedDims is not { Length: >= 2 }) return null; // Selected like any other name
            if (sels.Count < rank || sels.Take(rank).Any(s => s.Selector is not BitSelectSyntax)) return null;
            UhdmNode value;
            if (rank >= 2 && options.FlattenMultidimArrays)
            {
                value = db.Create(UhdmObjectType.BitSelect);
                value.Parent = parent;
                SetLoc(value, location, sm);
                value.SetString("VpiName", name);
                value.SetRef("Actual_group", LowerExpr(receiver, scope, value, sm));
                value.SetRef("VpiIndex", LowerFlattenedArrayIndex(shape!.Value, sels, scope, value, sm));
            }
            else
            {
                value = LowerExpr(receiver, scope, parent, sm);
                foreach (var select in sels.Take(rank)) value = LowerSelectorOn(string.Empty, value, select, location, scope, parent, sm);
            }
            return sels.Count == rank ? value : LowerSelectorsOnDecl(string.Empty, value, [.. sels.Skip(rank)], location, scope, parent, sm,
                type.PackedDims, baseSigns: type.PackedLevelSigned);
        }
    }
}
