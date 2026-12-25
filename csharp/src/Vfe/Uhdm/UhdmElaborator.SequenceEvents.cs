using System.Globalization;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

/// <summary>
/// Sequences outside of assertions (IEEE 1800-2023 9.4.2.4 and 16.13.6): <c>@s</c> waits for the end point of a match,
/// and <c>s.triggered</c> holds from there until the time step ends. An event says the same, so the module that uses a
/// sequence gets a generate block with an event that every match triggers.
/// </summary>
public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        private readonly Dictionary<(UhdmNode Scope, string Text), string> sequenceEvents = [];
        private readonly HashSet<UhdmNode> sequenceEventUses = new(ReferenceEqualityComparer.Instance);

        /// <summary>The event for a sequence that procedural code names, or null when <paramref name="name"/> is something else.</summary>
        private UhdmNode? LowerSequenceEvent(ExpressionSyntax? name, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            while (name is ParenthesizedExpressionSyntax inner) name = inner.Expression;
            var called = name is InvocationExpressionSyntax { Left: var callee } ? callee : name;
            string? package = null;
            string id;
            if (called is IdentifierNameSyntax plain) id = plain.Identifier.ValueText;
            else if (called is ScopedNameSyntax { Left: IdentifierNameSyntax owner, Right: IdentifierNameSyntax member } scoped && scoped.Separator.Kind != TokenKind.Dot)
                (package, id) = (owner.Identifier.ValueText, member.Identifier.ValueText);
            else return null;
            // Inside of an assertion a sequence is part of the property.
            if (propertyClock is not null || flowingClock is not null || letDepth > 0) return null;
            if (scope.LookupDecl(id) is { } known && package is null && known.ObjectType != UhdmObjectType.SequenceDecl) return null;
            if (LookupSeqDecl(package, id, scope) is null) return null;

            var at = name!.FirstToken()!.Location;
            string Refuse(string why)
            {
                AddError($"VFE_SEQUENCE_EVENT {sm.GetFileName(at)}:{sm.GetLineNumber(at)} waiting for sequence {id} {why}");
                return "1'b0";
            }

            string text = CovergroupWriter.Text(name);
            string value;
            if (behaviorPlace is not { } place) value = Refuse("is supported only in a module, interface or program");
            else if (LocalToken(name, scope, place.Scope) is { } local) value = Refuse($"with {local}, which exists only in the block around it, is not supported");
            else
            {
                if (!sequenceEvents.TryGetValue((place.Node, text), out var block))
                {
                    block = sequenceEvents[(place.Node, text)] = "vfe_sequence_" + sequenceEvents.Count.ToString(CultureInfo.InvariantCulture);
                    string code = $"if ( 1 ) begin : {block} event vfe_matched ; cover sequence ( {text} ) -> vfe_matched ; end";
                    // The clock of the code that waits isn't that of the sequence.
                    var around = currentProcClock;
                    currentProcClock = null;
                    foreach (var item in ParseGenerated(code, at, sm)) ElaborateScopeBehavior([item], place.Scope, place.Node, sm, place.Depth);
                    currentProcClock = around;
                }
                value = block + " . vfe_matched";
            }
            if (ParseGenerated($"assign vfe_value = {value} ;", at, sm).Single() is not ContinuousAssignSyntax { Assignments.FirstNode: BinaryExpressionSyntax { Right: var event_ } })
                throw new InvalidOperationException("the name of a sequence's event is not an expression");
            var result = LowerExpr(event_, scope, parent, sm);
            sequenceEventUses.Add(result);
            return result;
        }
    }
}
