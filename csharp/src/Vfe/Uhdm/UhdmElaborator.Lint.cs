using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

// Warnings about legal code that is easily misread. They are off unless
// ElaborationOptions.Lint is set, use Verilator's codes, and obey its
// lint_off and lint_on comments.
public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        private readonly List<(string Code, string File, int Line, string Message)> lintWarnings = [];

        private void AddLint(string code, Token at, SourceManager sm, string message)
        {
            if (options.Lint) lintWarnings.Add((code, sm.GetFileName(at.Location), sm.GetLineNumber(at.Location), message));
        }

        private void LintIgnoredDelay(string code, Token at, SourceManager sm)
        {
            if (options.NoTiming) AddLint(code, at, sm, "Ignoring delay due to --no-timing");
        }

        // IEEE 1800-2023 6.21: a static variable is initialized once, before time
        // zero, and not at each call. The standard wants that spelled out.
        private void LintImplicitStatic(FunctionDeclarationSyntax fd, bool automatic, ScopeContext parentScope, SourceManager sm)
        {
            if (!options.Lint || automatic || !fd.Prototype.Lifetime.IsEmpty) return;
            for (ScopeContext? s = parentScope; s != null; s = s.Parent)
                if (s.AutomaticUnit) return;
            bool instance = parentScope.ScopeNode?.ObjectType == UhdmObjectType.ModuleInst;
            foreach (var item in fd.Items.Items)
                if (item is DataDeclarationSyntax data &&
                    !data.Modifiers.Tokens.Any(x => x.Kind is TokenKind.StaticKeyword or TokenKind.AutomaticKeyword or TokenKind.ConstKeyword))
                    foreach (var variable in data.Declarators.Nodes)
                        if (variable.Initializer != null)
                            AddLint("IMPLICITSTATIC", instance ? fd.Prototype.Name.FirstToken()! : variable.Name, sm,
                                $"Lifetime of '{variable.Name.ValueText}' is implicitly set to static, so its initial value is only set once (IEEE 1800-2023 6.21)");
        }

        // Continuous assignments and port connections that feed a signal back to
        // itself. The model has to repeat them until the value settles. Whole
        // signals are compared, so a vector whose bits form a chain counts too.
        private void LintCombinationalLoops()
        {
            var next = new Dictionary<UhdmNode, HashSet<UhdmNode>>(ReferenceEqualityComparer.Instance);
            void Connect(UhdmNode? target, UhdmNode? source)
            {
                var reads = new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance);
                var writes = new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance);
                CollectSignals(source, reads);
                CollectSignals(target, writes);
                foreach (var read in reads)
                {
                    if (!next.TryGetValue(read, out var targets)) next[read] = targets = new(ReferenceEqualityComparer.Instance);
                    targets.UnionWith(writes);
                }
            }
            foreach (var assign in db.GetFactory(UhdmObjectType.ContAssign))
                if (assign.GetFieldRef("Delay") == null) Connect(assign.GetFieldRef("Lhs"), assign.GetFieldRef("Rhs"));
            foreach (var port in db.GetFactory(UhdmObjectType.Port))
            {
                var (high, low) = (port.GetFieldRef("High_conn"), port.GetFieldRef("Low_conn"));
                long direction = port.GetFieldInt("VpiDirection");
                if (direction == UhdmVpi.VpiInput) Connect(low, high);
                else if (direction == UhdmVpi.VpiOutput) Connect(high, low);
            }

            // Tarjan's algorithm with an explicit stack, since a chain can be long.
            var order = new Dictionary<UhdmNode, int>(ReferenceEqualityComparer.Instance);
            var lowest = new Dictionary<UhdmNode, int>(ReferenceEqualityComparer.Instance);
            var open = new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance);
            var component = new Stack<UhdmNode>();
            var path = new Stack<(UhdmNode Node, IEnumerator<UhdmNode> Targets)>();
            void Enter(UhdmNode node)
            {
                order[node] = lowest[node] = order.Count;
                component.Push(node);
                open.Add(node);
                path.Push((node, (next.TryGetValue(node, out var targets) ? targets : []).GetEnumerator()));
            }
            foreach (var start in next.Keys)
            {
                if (order.ContainsKey(start)) continue;
                Enter(start);
                while (path.TryPeek(out var top))
                {
                    if (top.Targets.MoveNext())
                    {
                        var target = top.Targets.Current;
                        if (!order.TryGetValue(target, out int seen)) Enter(target);
                        else if (open.Contains(target)) lowest[top.Node] = Math.Min(lowest[top.Node], seen);
                        continue;
                    }
                    path.Pop();
                    if (path.TryPeek(out var caller)) lowest[caller.Node] = Math.Min(lowest[caller.Node], lowest[top.Node]);
                    if (lowest[top.Node] != order[top.Node]) continue;
                    var members = new List<UhdmNode>();
                    UhdmNode member;
                    do { member = component.Pop(); open.Remove(member); members.Add(member); } while (!ReferenceEquals(member, top.Node));
                    if (members.Count == 1 && !(next.TryGetValue(member, out var self) && self.Contains(member))) continue;
                    // Name the signal closest to the top of the design.
                    var signal = members.OrderBy(Depth).ThenBy(x => x.LineNo).First();
                    lintWarnings.Add(("UNOPTFLAT", signal.File, (int)signal.LineNo, $"Circular combinational logic: '{signal.Name}'"));
                }
            }
        }

        private static int Depth(UhdmNode node)
        {
            int depth = 0;
            for (var parent = node.Parent; parent != null; parent = parent.Parent) depth++;
            return depth;
        }

        private static void CollectSignals(UhdmNode? expression, HashSet<UhdmNode> signals)
        {
            if (expression == null) return;
            switch (expression.ObjectType)
            {
                case UhdmObjectType.RefObj or UhdmObjectType.BitSelect or UhdmObjectType.PartSelect or UhdmObjectType.IndexedPartSelect:
                    if (expression.GetFieldRef("Actual_group") is { ObjectType: UhdmObjectType.LogicNet or UhdmObjectType.LogicVar or
                        UhdmObjectType.BitVar or UhdmObjectType.IntVar or UhdmObjectType.IntegerVar } signal) signals.Add(signal);
                    break;
                case UhdmObjectType.Operation:
                    foreach (var operand in expression.GetFieldList("Operands")) CollectSignals(operand, signals);
                    break;
                case UhdmObjectType.FuncCall or UhdmObjectType.SysFuncCall:
                    foreach (var argument in expression.GetFieldList("Tf_call_args")) CollectSignals(argument, signals);
                    break;
            }
        }

        private void ReportLint()
        {
            if (!options.Lint) return;
            LintCombinationalLoops();
            if (db.Errors.Count > 0 || lintWarnings.Count == 0) return;
            // A comment takes effect at the token that follows it.
            var changes = new Dictionary<(string File, string Code), List<(int Line, bool Off)>>();
            foreach (var tree in trees)
                SyntaxPrinter.VisitTokens(tree.Root, token =>
                {
                    foreach (var trivia in token.TriviaList)
                    {
                        if (trivia.Kind is not (TriviaKind.LineComment or TriviaKind.BlockComment) || trivia.Payload is not RawTextTrivia raw) continue;
                        var words = raw.Text.Trim('/', '*', ' ', '\t').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (words is not ["verilator", "lint_off" or "lint_on", ..]) continue;
                        string file = tree.SourceManager.GetFileName(token.Location);
                        foreach (string code in words.Skip(2))
                        {
                            if (!changes.TryGetValue((file, code), out var list)) changes[(file, code)] = list = [];
                            list.Add((tree.SourceManager.GetLineNumber(token.Location), words[1] == "lint_off"));
                        }
                    }
                });
            foreach (var (code, file, line, message) in lintWarnings.OrderBy(x => x.File, StringComparer.Ordinal).ThenBy(x => x.Line))
            {
                bool off = changes.TryGetValue((file, code), out var list) && list.LastOrDefault(x => x.Line <= line).Off;
                string warning = $"%Warning-{code}: {file}:{line}: {message}";
                if (!off && illegalReported.Add(warning)) AddError(warning);
            }
        }
    }
}
