using Vfe.Syntax;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Verilator shows an unnamed procedural block that declares something as unnamedblkN
        // in %m and in waveforms. N counts such blocks in source order within the module,
        // interface, package or class, whether or not the block is ever elaborated.
        private readonly Dictionary<SyntaxNode, int> unnamedBlocks = new(ReferenceEqualityComparer.Instance);

        private void NumberUnnamedBlocks(IEnumerable<MemberSyntax> members)
        {
            int count = 0;
            foreach (var member in members) NumberMember(member, ref count);
        }

        private void NumberMember(SyntaxNode? member, ref int count)
        {
            switch (member)
            {
                case ModuleDeclarationSyntax module: NumberUnnamedBlocks(module.Members.Items); break;
                case ClassDeclarationSyntax type: NumberUnnamedBlocks(type.Items.Items); break;
                case ClassMethodDeclarationSyntax method: NumberMember(method.Declaration, ref count); break;
                case FunctionDeclarationSyntax function:
                    foreach (var item in function.Items.Items) NumberStatement(item, ref count);
                    break;
                case ProceduralBlockSyntax process: NumberStatement(process.Statement, ref count); break;
                case ImmediateAssertionMemberSyntax immediate: NumberStatement(immediate.Statement, ref count); break;
                case ConcurrentAssertionMemberSyntax concurrent: NumberStatement(concurrent.Statement, ref count); break;
                case GenerateRegionSyntax region:
                    foreach (var item in region.Members.Items) NumberMember(item, ref count);
                    break;
                case GenerateBlockSyntax block:
                    foreach (var item in block.Members.Items) NumberMember(item, ref count);
                    break;
                case LoopGenerateSyntax loop: NumberMember(loop.Block, ref count); break;
                case IfGenerateSyntax choice:
                    NumberMember(choice.Block, ref count);
                    NumberMember(choice.ElseClause?.Clause, ref count);
                    break;
                case CaseGenerateSyntax choice:
                    foreach (var item in choice.Items.Items)
                        NumberMember(item switch { StandardCaseItemSyntax s => s.Clause, DefaultCaseItemSyntax d => d.Clause, _ => null }, ref count);
                    break;
            }
        }

        private void NumberStatement(SyntaxNode? node, ref int count)
        {
            switch (node)
            {
                case BlockStatementSyntax block:
                    bool named = block.BlockName is { Name.IsEmpty: false } || block.Label is { Name.IsEmpty: false };
                    if (!named && block.Items.Items.Any(i => i is DataDeclarationSyntax)) unnamedBlocks[block] = ++count;
                    foreach (var item in block.Items.Items) NumberStatement(item, ref count);
                    break;
                case ForLoopStatementSyntax loop:
                    if (loop.Initializers.Nodes.Any(i => i is ForVariableDeclarationSyntax)) unnamedBlocks[loop] = ++count;
                    NumberStatement(loop.Statement, ref count);
                    break;
                case ForeachLoopStatementSyntax loop:
                    unnamedBlocks[loop] = ++count;
                    NumberStatement(loop.Statement, ref count);
                    break;
                case TimingControlStatementSyntax timing: NumberStatement(timing.Statement, ref count); break;
                case ConditionalStatementSyntax choice:
                    NumberStatement(choice.Statement, ref count);
                    NumberStatement(choice.ElseClause?.Clause, ref count);
                    break;
                case CaseStatementSyntax choice:
                    foreach (var item in choice.Items.Items)
                        NumberStatement(item switch
                        {
                            StandardCaseItemSyntax s => s.Clause,
                            DefaultCaseItemSyntax d => d.Clause,
                            PatternCaseItemSyntax p => p.Statement,
                            _ => null,
                        }, ref count);
                    break;
                case RandCaseStatementSyntax choice:
                    foreach (var item in choice.Items.Items) NumberStatement(item.Statement, ref count);
                    break;
                case LoopStatementSyntax loop: NumberStatement(loop.Statement, ref count); break;
                case ForeverStatementSyntax loop: NumberStatement(loop.Statement, ref count); break;
                case DoWhileStatementSyntax loop: NumberStatement(loop.Statement, ref count); break;
                case WaitStatementSyntax wait: NumberStatement(wait.Statement, ref count); break;
                case WaitOrderStatementSyntax wait: NumberAction(wait.Action, ref count); break;
                case ImmediateAssertionStatementSyntax immediate: NumberAction(immediate.Action, ref count); break;
                case ConcurrentAssertionStatementSyntax concurrent: NumberAction(concurrent.Action, ref count); break;
            }
        }

        private void NumberAction(ActionBlockSyntax? action, ref int count)
        {
            NumberStatement(action?.Statement, ref count);
            NumberStatement(action?.ElseClause?.Clause, ref count);
        }

        private void AttachBlockName(UhdmNode node, SyntaxNode syntax)
        {
            if (!unnamedBlocks.TryGetValue(syntax, out int number)) return;
            var name = db.Create(UhdmObjectType.Attribute);
            name.Parent = node;
            name.SetString("VpiName", "vfe.unnamed_block.1");
            name.SetString("VpiValue", $"unnamedblk{number}");
            node.AddListRef("Attributes", name);
        }
    }
}
