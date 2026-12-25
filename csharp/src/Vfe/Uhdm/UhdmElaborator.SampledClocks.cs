using System.Globalization;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

/// <summary>
/// Sampled value functions with a clock of their own (IEEE 1800-2023 16.9.3), such as <c>$past(v, 2, en, @(posedge b))</c>.
/// Each call gets a generate block with a process that keeps the samples at that clock. The call then reads what the
/// block held before the current time step, which is the last sample strictly before it.
/// </summary>
public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        private readonly record struct BehaviorPlace(ScopeContext Scope, UhdmNode Node, int Depth);

        // The scope whose processes are being lowered, where a new process can stand.
        private BehaviorPlace? behaviorPlace;
        private readonly Dictionary<(UhdmNode Scope, SourceLocation Call), string> clockedSamples = [];

        /// <summary>The value of a call with its own clock, or null when it has none and follows the clock around it.</summary>
        private UhdmNode? LowerClockedSample(string function, InvocationExpressionSyntax call, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            bool global = FollowsGlobalClock(ref function, call, scope, sm);
            if (function is not ("$past" or "$rose" or "$fell" or "$stable" or "$changed")) return null;
            var arguments = call.Arguments?.Parameters.Nodes.ToArray() ?? [];
            int clock = global ? 1 : Array.FindIndex(arguments, a => ClockOf(a) is not null);
            if (clock < 0) return null;
            var at = call.FirstToken()!.Location;
            string Refuse(string why)
            {
                AddError($"VFE_SAMPLED_CLOCK {sm.GetFileName(at)}:{sm.GetLineNumber(at)} {function} with a clock of its own {why}");
                return "1'b0";
            }

            string text;
            if (global ? arguments is not [OrderedArgumentSyntax] : clock == 0 || clock != arguments.Length - 1 || clock > (function == "$past" ? 3 : 1)) text = Refuse("has misplaced arguments");
            else if (behaviorPlace is not { } place) text = Refuse("stands outside a module, interface or program");
            else if (LocalName(arguments, scope, place.Scope) is { } local) text = Refuse($"uses {local}, which exists only in the block around it");
            else
            {
                string value = CovergroupWriter.Text(arguments[0]);
                long ticks = 1;
                if (function == "$past" && clock > 1 && arguments[1] is OrderedArgumentSyntax { Expr: var count })
                    ticks = UnwrapPropExpr(count) is { } constant && EvalConst(constant, scope) is long n && n is >= 1 and <= 1 << 20 ? n : 0;
                if (ticks == 0) text = Refuse("needs a constant number of ticks from 1 to 1048576");
                else
                {
                    string gate = clock > 2 && arguments[2] is OrderedArgumentSyntax ? $"if ( $sampled ( {CovergroupWriter.Text(arguments[2])} ) ) " : "";
                    string last = $"{Keep(place, value, ticks, gate)} . vfe_kept [ {(ticks - 1).ToString(CultureInfo.InvariantCulture)} ]";
                    text = function switch
                    {
                        "$rose" => $"( ( $sampled ( {value} ) & 1'b1 ) === 1 && ( $sampled ( {last} ) & 1'b1 ) !== 1 )",
                        "$fell" => $"( ( $sampled ( {value} ) & 1'b1 ) === 0 && ( $sampled ( {last} ) & 1'b1 ) !== 0 )",
                        "$stable" => $"( $sampled ( {value} ) === $sampled ( {last} ) )",
                        "$changed" => $"( $sampled ( {value} ) !== $sampled ( {last} ) )",
                        _ => $"$sampled ( {last} )",
                    };
                }
            }
            if (ParseGenerated($"assign vfe_value = {text} ;", at, sm).Single() is not ContinuousAssignSyntax { Assignments.FirstNode: BinaryExpressionSyntax { Right: var rewritten } })
                throw new InvalidOperationException("the text of a sampled value is not an expression");
            return LowerExpr(rewritten, scope, parent, sm);

            string Keep(BehaviorPlace place, string value, long ticks, string gate)
            {
                // An expression may be lowered more than once.
                if (clockedSamples.TryGetValue((place.Node, at), out var known)) return known;
                string name = clockedSamples[(place.Node, at)] = "vfe_sample_" + clockedSamples.Count.ToString(CultureInfo.InvariantCulture);
                string shift = ticks == 1 ? "" : $"for ( int i = {ticks - 1} ; i > 0 ; i -- ) vfe_kept [ i ] <= vfe_kept [ i - 1 ] ; ";
                // Before the first tick the samples are the values from the declarations.
                string first = !StartsDeclared(arguments[0], place.Scope) ? "" :
                    $"type ( {value} ) vfe_first = {value} ; initial for ( int i = 0 ; i < {ticks} ; i ++ ) vfe_kept [ i ] = vfe_first ; ";
                string block = $"if ( 1 ) begin : {name} type ( {value} ) vfe_kept [ {ticks} ] ; {first}" +
                    $"always {(global ? "@ ( $global_clock )" : ClockOf(arguments[clock]))} {gate}begin {shift}vfe_kept [ 0 ] <= $sampled ( {value} ) ; end end";
                foreach (var member in ParseGenerated(block, at, sm)) ElaborateScopeBehavior([member], place.Scope, place.Node, sm, place.Depth);
                return name;
            }
        }

        private static string? ClockOf(ArgumentSyntax argument) => argument is not OrderedArgumentSyntax { Expr: var given } ? null : given switch
        {
            ClockingPropertyExprSyntax { Expr: null } clocked => CovergroupWriter.Text(clocked.Event),
            _ when UnwrapPropExpr(given) is { } name && IsGlobalClock(name) => "@ ( $global_clock )",
            _ => null,
        };

        // Whether a value reads variables that get a value in their declarations, and nothing that starts out as X.
        private static bool StartsDeclared(ArgumentSyntax value, ScopeContext scope)
        {
            bool known = true, declared = false;
            SyntaxPrinter.VisitTokens(value, token =>
            {
                if (token.Kind is TokenKind.SystemIdentifier or TokenKind.Dot or TokenKind.DoubleColon) known = false;
                if (token.Kind != TokenKind.Identifier || scope.LookupDecl(token.ValueText) is { ObjectType: UhdmObjectType.Parameter }) return;
                if (scope.LookupDecl(token.ValueText) is not { } variable) known = false;
                else if (variable.GetFieldRef("Expr") is not null) declared = true;
                else known &= variable.ObjectType is UhdmObjectType.BitVar or UhdmObjectType.ByteVar or UhdmObjectType.ShortIntVar or UhdmObjectType.IntVar or UhdmObjectType.LongIntVar;
            });
            return known && declared;
        }

        // The first name that means something else, or nothing, in the scope that gets the new process.
        private static string? LocalName(IEnumerable<ArgumentSyntax> arguments, ScopeContext scope, ScopeContext outer)
        {
            string? local = null;
            foreach (var argument in arguments) local ??= LocalToken(argument, scope, outer);
            return local;
        }

        private static string? LocalToken(SyntaxNode node, ScopeContext scope, ScopeContext outer)
        {
            string? local = null;
            SyntaxPrinter.VisitTokens(node, token =>
            {
                if (local is null && token.Kind == TokenKind.Identifier && scope.LookupDecl(token.ValueText) is { } known && !ReferenceEquals(known, outer.LookupDecl(token.ValueText)))
                    local = token.ValueText;
            });
            return local;
        }
    }
}
