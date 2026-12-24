using System.Text.RegularExpressions;
using Vfe.Parsing;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Lines of matching files whose delays and event controls a control file turns off
        // or on. A later directive wins over an earlier one and over source comments.
        private sealed record TimingRule(string File, int First, int Last, bool Off);

        private readonly List<TimingRule> timingRules = [];

        private static readonly Regex timingDirective = new("""^timing_(?<state>off|on)(\s+--?file\s+"(?<file>[^"]+)")?(\s+--?lines\s+(?<first>\d+)(\s*-\s*(?<last>\d+))?)?\s*$""");

        private void LoadTimingControlFiles()
        {
            foreach (string path in options.TimingControlFiles ?? [])
            {
                string text = Regex.Replace(File.ReadAllText(path), @"//[^\n]*|/\*.*?\*/", "", RegexOptions.Singleline);
                foreach (string line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!line.StartsWith("timing_", StringComparison.Ordinal)) continue;
                    var match = timingDirective.Match(line);
                    int first = 1, last = int.MaxValue;
                    if (!match.Success || match.Groups["first"].Success && (!int.TryParse(match.Groups["first"].Value, out first) ||
                        !int.TryParse(match.Groups[match.Groups["last"].Success ? "last" : "first"].Value, out last) || last < first))
                    {
                        AddError($"VFE_TIMING_CONTROL {path} cannot read '{line}'");
                        continue;
                    }
                    timingRules.Add(new(match.Groups["file"].Success ? match.Groups["file"].Value : "*", first, last, match.Groups["state"].Value == "off"));
                }
            }
        }

        private void ScanTimingPragmasFromToken(Token token, SourceManager sm, ref bool timingOff)
        {
            ReadTimingPragmas(token, ref timingOff);
            if (timingRules.Count == 0 || token.IsEmpty) return;
            string file = sm.GetFileName(token.Location).Replace('\\', '/');
            int line = sm.GetLineNumber(token.Location);
            for (int i = timingRules.Count - 1; i >= 0; i--)
            {
                var rule = timingRules[i];
                if (line < rule.First || line > rule.Last || !MatchLibGlob(rule.File, file)) continue;
                timingOff = rule.Off;
                return;
            }
            // Lines after the last one listed for this file run normally again.
            if (timingRules.Any(r => line > r.Last && MatchLibGlob(r.File, file))) timingOff = false;
        }
    }
}
