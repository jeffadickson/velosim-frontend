using Vfe.Parsing;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        private void ScanTimingPragmasFromToken(Token token, SourceManager sm, ref bool timingOff)
        {
            ReadTimingPragmas(token, ref timingOff);
            if (options.TimingDirectives is not { Count: > 0 } rules || token.IsEmpty) return;
            string file = sm.GetFileName(token.Location);
            int line = sm.GetLineNumber(token.Location);
            // A later directive wins over an earlier one and over source comments.
            for (int i = rules.Count - 1; i >= 0; i--)
            {
                var rule = rules[i];
                if (line < rule.FirstLine || line > rule.LastLine || !VerilatorConfig.MatchesFile(rule.FilePattern, file)) continue;
                timingOff = rule.Off;
                return;
            }
            // Lines after the last one listed for this file run normally again.
            if (rules.Any(r => line > r.LastLine && VerilatorConfig.MatchesFile(r.FilePattern, file))) timingOff = false;
        }
    }
}
