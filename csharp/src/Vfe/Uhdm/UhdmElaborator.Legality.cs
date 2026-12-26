using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

// Checks that refuse code the standard makes illegal and that would otherwise
// elaborate into a model with silently wrong behavior.
public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        private readonly HashSet<string> illegalReported = new(StringComparer.Ordinal);

        // One definition can be elaborated for many instances. Report each source fault once.
        private void ReportIllegal(string code, Token? at, SourceManager sm, string message)
        {
            string where = at is { Location.Valid: true } token
                ? $"{sm.GetFileName(token.Location)}:{sm.GetLineNumber(token.Location)} " : string.Empty;
            ReportIllegalAt(code, where, message);
        }

        private void ReportIllegalAt(string code, string where, string message)
        {
            string error = $"{code} {where}{message}";
            if (illegalReported.Add(error)) AddError(error);
        }

        // IEEE 1800-2023 10.6.2: a force or release cannot select its target with an index
        // that varies. The index is read when the statement runs, so a release could
        // miss the bit that was forced. Report only an index that reads a variable or
        // a random number, not every one that this front end cannot fold.
        private void CheckOverrideSelects(ExpressionSyntax target, Token keyword, ScopeContext scope, SourceManager sm)
        {
            void Index(ExpressionSyntax index)
            {
                if (TryEvalConstBits(index, scope, null, 0, out _)) return;
                bool varies = false;
                SyntaxPrinter.VisitTokens(index, token => varies |= token.Kind switch
                {
                    TokenKind.Identifier => scope.LookupDecl(token.ValueText) is not (null or { ObjectType: UhdmObjectType.Parameter }) &&
                        scope.LookupDeclType(token.ValueText) is not null && scope.LookupParam(token.ValueText) is null,
                    TokenKind.SystemIdentifier => token.ValueText is "$random" or "$urandom" or "$urandom_range",
                    _ => false,
                });
                if (varies)
                    ReportIllegal("VFE_FORCE_SELECT", keyword, sm,
                        $"{keyword.ValueText} must not select its target with a variable index (IEEE 1800-2023 10.6.2)");
            }
            void Selector(ElementSelectSyntax select)
            {
                if (select.Selector is BitSelectSyntax bit) Index(bit.Expr);
                else if (select.Selector is RangeSelectSyntax range) { Index(range.Left); Index(range.Right); }
            }
            switch (StripParens(target))
            {
                case ConcatenationExpressionSyntax parts:
                    foreach (var part in parts.Expressions.Nodes) CheckOverrideSelects(part, keyword, scope, sm);
                    break;
                case IdentifierSelectNameSyntax name:
                    foreach (var select in name.Selectors.Items) Selector(select);
                    break;
                case ElementSelectExpressionSyntax element:
                    CheckOverrideSelects(element.Left, keyword, scope, sm);
                    Selector(element.Select);
                    break;
                case MemberAccessExpressionSyntax member:
                    CheckOverrideSelects(member.Left, keyword, scope, sm);
                    break;
                case ScopedNameSyntax path:
                    CheckOverrideSelects(path.Left, keyword, scope, sm);
                    CheckOverrideSelects(path.Right, keyword, scope, sm);
                    break;
            }
        }

        // IEEE 1800-2023 13.5.2: a static subroutine cannot take arguments by
        // reference. Much working code omits "automatic" on subroutines that return
        // at once, where the reference cannot outlive its call. Refuse only those that
        // can suspend, as Verilator does. Class methods are always automatic, and
        // others take the default lifetime of the enclosing design unit.
        private void CheckReferenceLifetime(FunctionDeclarationSyntax fd, UhdmNode routine, bool member, ScopeContext parentScope, SourceManager sm)
        {
            if (member || fd.Prototype.Lifetime.Kind == TokenKind.AutomaticKeyword) return;
            if (fd.Prototype.Lifetime.IsEmpty)
                for (ScopeContext? s = parentScope; s != null; s = s.Parent)
                    if (s.AutomaticUnit || s.AutomaticLocals) return;
            if (!CanSuspend(fd)) return;
            void Report(Token at, string name)
            {
                refusedReferences.Add(routine);
                ReportIllegal("VFE_STATIC_REF_ARGUMENT", at, sm,
                    $"argument '{name}' cannot be passed by reference to a static subroutine that can suspend (IEEE 1800-2023 13.5.2)");
            }
            foreach (var port in fd.Prototype.PortList?.Ports.Nodes ?? [])
                if (port is FunctionPortSyntax { Direction.Kind: TokenKind.RefKeyword } formal)
                    Report(formal.Direction, formal.Declarator.Name.ValueText);
            foreach (var item in fd.Items.Items)
                if (item is PortDeclarationSyntax { Header: VariablePortHeaderSyntax { Direction.Kind: TokenKind.RefKeyword } header } old)
                    foreach (var decl in old.Declarators.Nodes) Report(header.Direction, decl.Name.ValueText);
        }

        // The fork ... join_any or join_none whose processes are being lowered, and formals declared `ref static`.
        private string? detachedFork;
        private readonly HashSet<UhdmNode> staticReferences = new(ReferenceEqualityComparer.Instance);
        // Subroutines whose references are refused already. Their use in a fork is the same fault.
        private readonly HashSet<UhdmNode> refusedReferences = new(ReferenceEqualityComparer.Instance);

        // IEEE 1800-2023 13.5.2: such a process can outlive the variable that the caller passed.
        private void CheckDetachedReference(UhdmNode variable, UhdmNode user)
        {
            if (variable.ObjectType != UhdmObjectType.IoDecl || variable.GetFieldInt("VpiDirection") != UhdmVpi.VpiRef ||
                staticReferences.Contains(variable) || variable.Parent is { } routine && refusedReferences.Contains(routine)) return;
            // An event is a handle. It outlives the task, so nothing can go wrong, and t_timing_localevent does this.
            if (IsEventNode(variable)) return;
            ReportIllegalAt("VFE_DETACHED_REFERENCE", $"{user.File}:{user.LineNo} ",
                $"argument '{variable.Name}' is passed by reference, so fork ... {detachedFork} cannot use it unless it is declared 'ref static' (IEEE 1800-2023 13.5.2)");
        }

        private static bool CanSuspend(FunctionDeclarationSyntax fd)
        {
            bool found = false;
            var previous = TokenKind.Unknown;
            foreach (var item in fd.Items.Items)
                SyntaxPrinter.VisitTokens(item, tok =>
                {
                    // A # after a name passes class parameters, as in C#(int)::f().
                    found |= tok.Kind is TokenKind.At or TokenKind.DoubleHash or TokenKind.WaitKeyword or TokenKind.WaitOrderKeyword ||
                        tok.Kind == TokenKind.Hash && previous != TokenKind.Identifier;
                    previous = tok.Kind;
                });
            return found;
        }

        // IEEE 1800-2023 A.8.2: only a task, a void function or a class method
        // can be called without parentheses.
        private void CheckCallParentheses(IdentifierNameSyntax id, ScopeContext scope, SourceManager sm)
        {
            string name = id.Identifier.ValueText;
            if (scope.LookupDecl(name) != null || scope.LookupFunction(name) is not { ObjectType: UhdmObjectType.Function } target ||
                target.Parent?.ObjectType == UhdmObjectType.ClassDefn) return;
            ReportIllegal("VFE_CALL_PARENTHESES", id.Identifier, sm,
                $"function '{name}' must be called with parentheses (IEEE 1800-2023 A.8.2)");
        }

        // Width of a streaming operand whose size is certain. Dynamic, class,
        // string and record operands return null and are left to later stages.
        private long? FixedStreamOperandBits(ExpressionSyntax? expr, ScopeContext scope)
        {
            switch (expr)
            {
                case ParenthesizedExpressionSyntax paren:
                    return FixedStreamOperandBits(paren.Expression, scope);
                case StreamingConcatenationExpressionSyntax stream:
                {
                    long sum = 0;
                    foreach (var item in stream.Expressions.Nodes)
                    {
                        if (item.WithRange != null || FixedStreamOperandBits(item.Expression, scope) is not long width) return null;
                        sum += width;
                    }
                    return sum > 0 ? sum : null;
                }
                case ConcatenationExpressionSyntax concat:
                {
                    long sum = 0;
                    foreach (var item in concat.Expressions.Nodes)
                    {
                        if (FixedStreamOperandBits(item, scope) is not long width) return null;
                        sum += width;
                    }
                    return sum > 0 ? sum : null;
                }
                case IdentifierNameSyntax id:
                {
                    string name = id.Identifier.ValueText;
                    if (scope.LookupDecl(name) is not { } decl || sequenceAxes.ContainsKey(decl) || HasMapDomain(decl) ||
                        decl.ObjectType == UhdmObjectType.ArrayVar && decl.GetFieldInt("VpiArrayType") != UhdmVpi.VpiStaticArray ||
                        scope.LookupDeclType(name) is not { AliasKind: null, Width: > 0 } type ||
                        type.VarKind is UhdmObjectType.StringVar or UhdmObjectType.ClassVar or UhdmObjectType.StructVar or UhdmObjectType.UnionVar)
                        return null;
                    return EvalBitsOfExpr(id, scope) is > 0 and long bits ? bits : null;
                }
                default:
                    return null;
            }
        }

        // IEEE 1800-2023 11.4.14: a fixed-size target must hold the whole stream,
        // and a stream target cannot need more bits than its source provides.
        private void CheckStreamWidths(ExpressionSyntax target, ExpressionSyntax source, ScopeContext scope, SourceManager sm)
        {
            bool unpack = target is StreamingConcatenationExpressionSyntax;
            if (!unpack && source is not StreamingConcatenationExpressionSyntax) return;
            if (FixedStreamOperandBits(target, scope) is not long want || FixedStreamOperandBits(source, scope) is not long have) return;
            if (unpack && have < want)
                ReportIllegal("VFE_STREAM_WIDTH", target.FirstToken(), sm,
                    $"streaming target needs {want} bits but its source provides {have} (IEEE 1800-2023 11.4.14.3)");
            else if (!unpack && want < have)
                ReportIllegal("VFE_STREAM_WIDTH", target.FirstToken(), sm,
                    $"target of {want} bits cannot hold a stream of {have} bits (IEEE 1800-2023 11.4.14)");
        }

        // A modport can only name items of its interface. Collect every identifier
        // written outside the modports, so that only a name that appears nowhere
        // else in the interface and resolves in no enclosing scope is refused.
        private void CheckModportNames(ModuleDeclarationSyntax iface, ScopeContext scope, SourceManager sm)
        {
            HashSet<string>? known = null;
            bool Known(string name)
            {
                if (known == null)
                {
                    known = new(StringComparer.Ordinal);
                    void Add(Token tok) { if (tok.Kind == TokenKind.Identifier) known.Add(tok.ValueText); }
                    SyntaxPrinter.VisitTokens(iface.Header, Add);
                    foreach (var member in iface.Members.Items)
                        if (member is not ModportDeclarationSyntax) SyntaxPrinter.VisitTokens(member, Add);
                }
                return known.Contains(name) || scope.LookupDecl(name) != null || scope.LookupParam(name) != null ||
                    scope.LookupFunction(name) != null;
            }
            foreach (var port in iface.Members.Items.OfType<ModportDeclarationSyntax>().SelectMany(m => m.Items.Nodes)
                .SelectMany(m => m.Ports.Ports.Nodes).OfType<ModportSimplePortListSyntax>().SelectMany(m => m.Ports.Nodes))
            {
                Token? name = port switch
                {
                    ModportNamedPortSyntax named => named.Name,
                    ModportExplicitPortSyntax { Expr: { } expr } => RootIdentifier(expr),
                    _ => null,
                };
                if (name is { IsEmpty: false } root && !Known(root.ValueText))
                    ReportIllegal("VFE_MODPORT_NAME", root, sm, $"modport refers to undeclared '{root.ValueText}'");
            }
        }

        private static Token? RootIdentifier(ExpressionSyntax expr) => expr switch
        {
            ParenthesizedExpressionSyntax paren => RootIdentifier(paren.Expression),
            IdentifierNameSyntax id => id.Identifier,
            IdentifierSelectNameSyntax select => select.Identifier,
            ElementSelectExpressionSyntax { Left: { } left } => RootIdentifier(left),
            MemberAccessExpressionSyntax { Left: { } left } => RootIdentifier(left),
            ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Left: ExpressionSyntax left } => RootIdentifier(left),
            _ => null,
        };

        // IEEE 1800-2023 33.4.1.3: an instance rule starts at a top cell of the design.
        private void CheckConfigInstances(ConfigDeclarationSyntax cfg, HashSet<string> tops, SourceManager sm)
        {
            foreach (var rule in cfg.Rules.Items.OfType<InstanceConfigRuleSyntax>())
                if (!rule.TopModule.IsEmpty && !tops.Contains(rule.TopModule.ValueText))
                    ReportIllegal("VFE_CONFIG_INSTANCE", rule.TopModule, sm,
                        $"configuration '{cfg.Name.ValueText}' has no top cell '{rule.TopModule.ValueText}'");
        }

        // Text of a $fatal or $error that stopped a constant function. It explains
        // why the parameter that called the function has no value.
        private (string Function, string Message)? constantFatal;

        private string SeverityText(ArgumentListSyntax? arguments, bool fatal, ScopeContext scope, ConstEvalFrame? frame, int depth)
        {
            List<ExpressionSyntax> operands = [];
            foreach (var arg in arguments?.Parameters.Nodes ?? [])
                if (arg is OrderedArgumentSyntax ordered && UnwrapPropExpr(ordered.Expr) is { } operand) operands.Add(operand);
            // The first argument of $fatal is an optional finish number.
            if (fatal && operands.Count > 0 && EvalConstString(operands[0], scope, frame, depth) == null) operands.RemoveAt(0);
            if (operands.Count == 0) return string.Empty;
            return FormatConstText(operands, scope, frame, depth, scopeNames: frame == null) ?? string.Join(", ", operands.Select(x => x.ToSourceString().Trim()));
        }

        // IEEE 1800-2023 20.11: $fatal and $error in a generate context stop elaboration.
        // $info and $warning only print, with the place and the scope of the task.
        private void ElaborateSeverityTask(ElabSystemTaskSyntax task, ScopeContext scope, SourceManager sm)
        {
            string name = task.Name.ValueText;
            string text = SeverityText(task.Arguments, name == "$fatal", scope, null, 0);
            if (name is "$info" or "$warning")
            {
                string severity = name == "$info" ? "-Info" : "%Warning";
                string place = $"{sm.GetFileName(task.Name.Location)}:{sm.GetLineNumber(task.Name.Location)}";
                db.SeverityMessages.Add($"{severity}: {place}: {scope.HierPath}{(text.Length > 0 ? ": " + text : "")}");
                return;
            }
            if (name is not ("$fatal" or "$error")) return;
            ReportIllegal("VFE_USER_ERROR", task.Name, sm, text.Length > 0 ? $"{name}: {text}" : name);
        }

        private bool ReportConstantFatal(DeclaratorSyntax decl, SourceManager sm)
        {
            if (constantFatal is not { } fatal) return false;
            constantFatal = null;
            bool called = false;
            SyntaxPrinter.VisitTokens(decl, tok => called |= tok.ValueText == fatal.Function);
            if (called) ReportIllegal("VFE_USER_FATAL", decl.Name, sm, $"{fatal.Function} called $fatal: \"{fatal.Message}\"");
            return called;
        }

        // Without timing support a process cannot suspend. The model would run past
        // these statements, so they are refused instead of being dropped.
        private void RequireTiming(Token? at, SourceManager sm, string construct)
        {
            if (options.NoTiming) ReportIllegal("VFE_NO_TIMING", at, sm, $"{construct} cannot be built with --no-timing");
        }

        private void CheckForkTiming(BlockStatementSyntax fork, SourceManager sm)
        {
            if (!options.NoTiming) return;
            int branches = fork.Items.Items.Count(x => x is StatementSyntax and not EmptyStatementSyntax);
            // One branch that the parent waits for behaves like a sequential block.
            if (branches > 1 || branches == 1 && fork.End.Kind == TokenKind.JoinNoneKeyword)
                RequireTiming(fork.Begin, sm, "a fork");
        }

        // Built-in process control has no meaning without suspendable processes.
        private void CheckBuiltinTiming(UhdmNode call, ScopeContext scope)
        {
            string? owner = InferReceiverClass(call.GetFieldRef("Prefix"), scope)?.Name;
            string? type = owner switch
            {
                "std::process" => "process",
                "std::semaphore" when call.Name == "get" => "semaphore",
                { } name when name.StartsWith("std::mailbox", StringComparison.Ordinal) && call.Name is "put" or "get" or "peek" => "mailbox",
                _ => null,
            };
            if (type != null)
                ReportIllegalAt("VFE_NO_TIMING", $"{call.File}:{call.LineNo} ", $"{type}::{call.Name}() cannot be built with --no-timing");
        }
    }
}
