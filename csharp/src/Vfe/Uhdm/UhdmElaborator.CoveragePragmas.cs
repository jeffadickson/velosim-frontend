using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        private static readonly string[] CoveragePragmaNames =
        [
            "coverage_block_off", "coverage_off", "coverage_on",
            "fsm_arc_include_cond", "fsm_reset_arc", "fsm_state",
        ];

        /// <summary>
        /// Publishes coverage control comments on the first top module, as attributes named "vfe.pragma.*"
        /// that carry the position of the comment. The meaning of each depends only on that position: a region
        /// of the file, the enclosing block, or the declaration just before it.
        /// </summary>
        private void PublishCoveragePragmas(UhdmNode design)
        {
            var tops = design.GetFieldList("TopModules");
            if (tops.Count == 0) return;
            var top = tops[0];
            foreach (var tree in trees)
            {
                var sm = tree.SourceManager;
                if (!sm.AnySourceContains("coverage_") && !sm.AnySourceContains("fsm_")) continue;
                SyntaxPrinter.VisitTokens(tree.Root, token => PublishCoveragePragmas(token, top, sm));
            }
        }

        private void PublishCoveragePragmas(Token token, UhdmNode top, SourceManager sm)
        {
            var trivia = token.TriviaList;
            if (trivia.Length == 0 || !token.Location.Valid) return;
            var end = sm.GetFullyExpandedLoc(token.Location);
            for (int i = trivia.Length - 1; i >= 0; i--)
            {
                // Text is lossless, so each piece starts where the next one ends.
                string text = trivia[i].ToText();
                end = end.Sub(text.Length);
                if (trivia[i] is { Kind: TriviaKind.Directive, Payload: SyntaxTrivia directive })
                {
                    // A comment before a directive belongs to the directive's own token. The rest of the directive is
                    // left out: a comment in a macro body has its effect where the macro is used.
                    if (directive.Node.FirstToken() is { } start) PublishCoveragePragmas(start, top, sm);
                    continue;
                }
                if (trivia[i].Kind is not (TriviaKind.LineComment or TriviaKind.BlockComment)) continue;
                var body = text.AsSpan(2).TrimStart();
                if (!body.StartsWith("verilator", StringComparison.Ordinal)) continue;
                body = body["verilator".Length..].TrimStart();
                foreach (var name in CoveragePragmaNames)
                {
                    if (!body.StartsWith(name, StringComparison.Ordinal) ||
                        body.Length > name.Length && (char.IsLetterOrDigit(body[name.Length]) || body[name.Length] == '_')) continue;
                    var pragma = db.Create(UhdmObjectType.Attribute);
                    pragma.Parent = top;
                    pragma.SetString("VpiName", "vfe.pragma." + name);
                    pragma.File = sm.GetFileName(end);
                    pragma.LineNo = (uint)sm.GetLineNumber(end);
                    pragma.ColumnNo = (ushort)sm.GetColumnNumber(end);
                    top.AddListRef("Attributes", pragma);
                    break;
                }
            }
        }
    }
}
