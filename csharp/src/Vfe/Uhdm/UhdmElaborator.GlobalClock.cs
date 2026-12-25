using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

/// <summary>
/// <c>$global_clock</c> stands for the event of the <c>global clocking</c> declared in the module around it, or else in
/// the nearest instance above (IEEE 1800-2023 14.14).
/// </summary>
public sealed partial class UhdmElaborator
{
    private readonly record struct GlobalClock(EventExpressionSyntax Event, ScopeContext Scope, SourceManager Sm);

    private sealed partial class Impl
    {
        // The clock of the property being lowered.
        private SyntaxNode? propertyClock;

        private static bool IsGlobalClock(ExpressionSyntax? name) => name is SystemNameSyntax { SystemIdentifier.ValueText: "$global_clock" };

        private void DeclareGlobalClock(IEnumerable<MemberSyntax> members, ScopeContext scope, SourceManager sm)
        {
            foreach (var clocking in members.OfType<ClockingDeclarationSyntax>().Where(c => c.GlobalOrDefault.Kind == TokenKind.GlobalKeyword))
            {
                if (scope.GlobalClock is not null)
                    ReportIllegal("VFE_GLOBAL_CLOCK", clocking.FirstToken(), sm, $"{scope.HierPath} already has a global clocking");
                else scope.GlobalClock = new GlobalClock(clocking.Event, scope, sm);
            }
        }

        private static GlobalClock? FindGlobalClock(ScopeContext scope)
        {
            for (ScopeContext? at = scope; at is not null; at = at.Caller ?? at.Parent)
                if (at.GlobalClock is { } found) return found;
            return null;
        }

        /// <summary>The event that <c>$global_clock</c> stands for, or null when formal tools supply it through a gclk port.</summary>
        private UhdmNode? LowerGlobalClock(SyntaxNode use, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (FindGlobalClock(scope) is { } clock) return LowerEventExpr(clock.Event, clock.Scope, parent, clock.Sm);
            if (!HasFormalGlobalClock())
                ReportIllegal("VFE_GLOBAL_CLOCK", use.FirstToken(), sm, $"$global_clock is used, but neither {scope.HierPath} nor an instance above it declares a global clocking");
            return null;
        }

        // Yosys and other formal tools mark the port that drives every $global_clock with (* gclk *).
        private bool HasFormalGlobalClock() => modules.Values.Any(module =>
        {
            bool marked = false, inside = false;
            string last = "";
            SyntaxPrinter.VisitTokens(module.Syntax, token =>
            {
                string text = token.RawText;
                if (last == "(" && text == "*") inside = true;
                else if (last == "*" && text == ")") inside = false;
                else if (inside && text == "gclk") marked = true;
                last = text;
            });
            return marked;
        });

        /// <summary>
        /// Whether a call is about the last global clock tick and needs samples of its own. In code on the global clock itself
        /// the last tick is that of the code, and calls about the next tick work only there.
        /// </summary>
        private bool FollowsGlobalClock(ref string function, InvocationExpressionSyntax call, ScopeContext scope, SourceManager sm)
        {
            bool past = function is "$past_gclk" or "$rose_gclk" or "$fell_gclk" or "$stable_gclk" or "$changed_gclk";
            if (!past && function is not ("$future_gclk" or "$rising_gclk" or "$falling_gclk" or "$steady_gclk" or "$changing_gclk")) return false;
            if (FindGlobalClock(scope) is not { } global)
            {
                ReportIllegal("VFE_GLOBAL_CLOCK", call.FirstToken(), sm, $"{function} is used, but neither {scope.HierPath} nor an instance above it declares a global clocking");
                return false;
            }
            string clock = Plain(propertyClock ?? currentProcClock);
            if (clock == "$global_clock" || clock == Plain(global.Event) && SameNames(global.Event, scope, global.Scope)) return false;
            if (past) function = function[..^"_gclk".Length];
            else ReportIllegal("VFE_GLOBAL_CLOCK", call.FirstToken(), sm, $"{function} in an assertion with a clock other than the global one is not supported");
            return past;

            static string Plain(SyntaxNode? node) => node switch
            {
                EventControlWithExpressionSyntax { Expr: var inner } => Plain(inner),
                EventControlSyntax { EventName: var name } => Plain(name),
                ParenthesizedEventExpressionSyntax { Expr: var inner } => Plain(inner),
                _ => CovergroupWriter.Text(node),
            };
        }

        private static bool SameNames(SyntaxNode node, ScopeContext a, ScopeContext b)
        {
            bool same = true;
            SyntaxPrinter.VisitTokens(node, token => same &= token.Kind != TokenKind.Identifier || ReferenceEquals(a.LookupDecl(token.ValueText), b.LookupDecl(token.ValueText)));
            return same;
        }

        // One warning for each kind of construct, however often a design uses it.
        private readonly HashSet<string> ignoredKinds = [];

        private void WarnIgnored(string what, SyntaxNode node, SourceManager sm)
        {
            if (ignoredKinds.Add(what)) db.SeverityMessages.Add($"Warning: {Place(node, sm)}: VFE_IGNORED {what}");
        }

        private static string Place(SyntaxNode node, SourceManager sm)
        {
            var at = node.FirstToken()!.Location;
            return $"{sm.GetFileName(at)}:{sm.GetLineNumber(at)}";
        }
    }
}
