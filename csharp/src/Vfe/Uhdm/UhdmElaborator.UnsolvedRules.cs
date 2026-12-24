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

        // A library package can declare constrained classes that a design never randomizes. Keep such a
        // class usable: the block carries the checked expressions and a tag that makes the
        // simulator stop with an error if an object of the class is randomized after all.
        private UhdmNode? UnsolvedRule(ConstraintDeclarationSyntax rule,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (!InPackage(cls)) return null;
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            SetLoc(block,rule,sm);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.unsolved_constraint.1");
            block.AddListRef("Attributes",tag);
            int errors=db.Errors.Count;
            bool Lower(ConstraintItemSyntax item,ScopeContext context)
            {
                switch (item)
                {
                    case ConstraintBlockSyntax group: return group.Items.Items.All(child=>Lower(child,context));
                    case ExpressionConstraintSyntax {Expr:not ExpressionOrDistSyntax} term:
                        block.AddListRef("Constraint_items",LowerExpr(term.Expr,context,block,sm));
                        return true;
                    case ConditionalConstraintSyntax branch:
                        block.AddListRef("Constraint_items",LowerExpr(branch.Condition,context,block,sm));
                        return Lower(branch.Constraints,context) && (branch.ElseClause==null || Lower(branch.ElseClause.Constraints,context));
                    case ImplicationConstraintSyntax implication:
                        block.AddListRef("Constraint_items",LowerExpr(implication.Left,context,block,sm));
                        return Lower(implication.Constraints,context);
                    case LoopConstraintSyntax loop when loop.LoopList.LoopVariables.Count==1 &&
                        loop.LoopList.LoopVariables.FirstNode is IdentifierNameSyntax index &&
                        LookupContainer(loop.LoopList.ArrayName,context) is {ObjectType:UhdmObjectType.ArrayVar} array && !nestedAxes.ContainsKey(array):
                    {
                        var type=associativeKeys.TryGetValue(array,out var key) ? key : IntType(block);
                        var variable=CreateVarNode(type,index.Identifier.ValueText,block);
                        var inner=new ScopeContext {Parent=context,HierPath=context.HierPath,AutomaticLocals=true};
                        inner.Decls[variable.Name]=variable;
                        inner.DeclTypes[variable.Name]=type;
                        return Lower(loop.Constraints,inner);
                    }
                    default: return false;
                }
            }
            if (!Lower(rule.Block,scope) || db.Errors.Count!=errors) return null;
            unsolvedRules.Add((cls,$"VFE_UNSUPPORTED_CLASS_CONSTRAINT {sm.GetFileName(rule.Keyword.Location)}:{sm.GetLineNumber(rule.Keyword.Location)} {cls.Name}.{ExtractNameText(rule.Name)}"));
            return block;
        }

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
