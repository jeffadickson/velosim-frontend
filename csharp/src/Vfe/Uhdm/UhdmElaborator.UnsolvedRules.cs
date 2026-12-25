using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Constraints that no solver covers, with the refusal to report if their class is randomized.
        private readonly List<(UhdmNode Class,string Message)> unsolvedRules=[];
        private readonly HashSet<UhdmNode> randomizedClasses=new(ReferenceEqualityComparer.Instance);

        private void NoteRandomized(UhdmNode? cls)
        {
            if (cls!=null) randomizedClasses.Add(cls);
        }

        private static bool InPackage(UhdmNode? node)
        {
            for (;node!=null;node=node.Parent)
                if (node.ObjectType==UhdmObjectType.Package) return true;
            return false;
        }

        // The refusal belongs at compile time when the design randomizes the class itself, or one
        // derived from it. A call inside a package can be library code that never runs.
        private void ReportRandomizedRules()
        {
            if (unsolvedRules.Count==0) return;
            foreach (var call in new[]{UhdmObjectType.MethodFuncCall,UhdmObjectType.MethodTaskCall,UhdmObjectType.FuncCall,UhdmObjectType.TaskCall}
                .SelectMany(db.NodesOf))
            {
                if (call.Name!="randomize" || InPackage(call)) continue;
                var receiver=call.ObjectType is UhdmObjectType.MethodFuncCall or UhdmObjectType.MethodTaskCall ? call.GetFieldRef("Prefix") : null;
                if (receiver is not null and not {ObjectType:UhdmObjectType.RefObj,Name:"this" or "super"})
                {
                    NoteRandomized(InferReceiverClass(receiver,rootScope));
                    continue;
                }
                var owner=call.Parent;
                while (owner!=null && owner.ObjectType!=UhdmObjectType.ClassDefn) owner=owner.Parent;
                NoteRandomized(owner);
            }
            HashSet<UhdmNode> bases=new(ReferenceEqualityComparer.Instance);
            foreach (var used in randomizedClasses)
                for (var cls=used;cls!=null && bases.Add(cls);cls=BaseClass(cls)) { }
            foreach (var (cls,message) in unsolvedRules)
                if (bases.Contains(cls)) AddError(message);
        }

        // A nonblocking assignment outlives the call, so the variables of its subroutine are static
        // and keep their values from one call to the next.
        private void MarkStaticStorage()
        {
            HashSet<UhdmNode> done=new(ReferenceEqualityComparer.Instance);
            foreach (var assignment in db.NodesOf(UhdmObjectType.Assignment).ToArray())
            {
                if (assignment.GetFieldBool("VpiBlocking") ||
                    assignment.GetFieldRef("Lhs")?.GetFieldRef("Actual_group") is not { Parent: { } owner } ||
                    owner.ObjectType is not (UhdmObjectType.Function or UhdmObjectType.Task) ||
                    owner.Parent?.ObjectType==UhdmObjectType.ClassDefn || owner.GetFieldBool("VpiAutomatic") || !done.Add(owner)) continue;
                foreach (var local in owner.GetFieldList("Variables"))
                {
                    if (local.ObjectType==UhdmObjectType.ArrayVar || local.GetFieldBool("VpiAutomatic") ||
                        local.GetFieldList("Attributes").Any(tag=>tag.Name=="vfe.static_local.1")) continue;
                    var storage=db.Create(UhdmObjectType.Attribute);
                    storage.Parent=local;
                    storage.SetString("VpiName","vfe.static_local.1");
                    local.AddListRef("Attributes",storage);
                }
            }
        }
    }
}
