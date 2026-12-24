using System.Globalization;
using System.Text.RegularExpressions;

namespace Vfe.Uhdm;

/// <summary>A request to check the case statements in a range of source lines, as a synthesis pragma there would.</summary>
public sealed record CaseDirective(string FilePattern, int FirstLine, int LastLine, bool Full)
{
    /// <summary>Matches a source path and line. The pattern may contain the wildcards * and ?.</summary>
    public bool Covers(string file, int line) =>
        line >= FirstLine && line <= LastLine && VerilatorConfig.MatchesFile(FilePattern, file);
}

/// <summary>Turns the delays and event controls in a range of source lines off or on.</summary>
public sealed record TimingDirective(string FilePattern, int FirstLine, int LastLine, bool Off);

/// <summary>Reads the case and timing directives of a Verilator configuration file (.vlt).</summary>
public static partial class VerilatorConfig
{
    // These steer Verilator's optimizer or its generated interface, never simulation results.
    private static readonly HashSet<string> s_toolOnly = new(StringComparer.Ordinal)
        { "inline", "no_inline", "public", "clocker", "no_clocker", "split_var" };

    [GeneratedRegex("""//[^\n]*|/\*.*?\*/""", RegexOptions.Singleline)]
    private static partial Regex Comments();

    [GeneratedRegex("""^(full_case|parallel_case)\s+-file\s+"([^"]+)"(?:\s+-lines\s+([0-9]{1,9})(?:\s*-\s*([0-9]{1,9}))?)?$""")]
    private static partial Regex CaseLine();

    [GeneratedRegex("""^timing_(off|on)(?:\s+--?file\s+"([^"]+)")?(?:\s+--?lines\s+([0-9]{1,9})(?:\s*-\s*([0-9]{1,9}))?)?$""")]
    private static partial Regex TimingLine();

    /// <summary>Matches a source path against a pattern that may contain the wildcards * and ?.</summary>
    internal static bool MatchesFile(string pattern, string file) =>
        Regex.IsMatch(file.Replace('\\', '/'),
            "^" + Regex.Escape(pattern.Replace('\\', '/')).Replace("\\*", ".*").Replace("\\?", ".") + "$",
            RegexOptions.CultureInvariant);

    /// <summary>Appends the directives in <paramref name="text"/> to the matching list. Returns what is unsupported, or null.</summary>
    public static string? Parse(string text, List<CaseDirective> directives, List<TimingDirective> timing)
    {
        var lines = Comments().Replace(text, " ").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || lines[0] != "`verilator_config") return "expected `verilator_config";
        foreach (string line in lines.Skip(1))
        {
            if (s_toolOnly.Contains(line.Split([' ', '\t'], 2)[0])) continue;
            var match = CaseLine().Match(line);
            bool isTiming = !match.Success;
            if (isTiming) match = TimingLine().Match(line);
            if (!match.Success) return $"unsupported directive '{line}'";
            int first = match.Groups[3].Success ? int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture) : 1;
            int last = match.Groups[4].Success ? int.Parse(match.Groups[4].ValueSpan, CultureInfo.InvariantCulture)
                : match.Groups[3].Success ? first : int.MaxValue;
            if (isTiming)
                timing.Add(new TimingDirective(match.Groups[2].Success ? match.Groups[2].Value : "*", first, last, match.Groups[1].Value == "off"));
            else
                directives.Add(new CaseDirective(match.Groups[2].Value, first, last, match.Groups[1].Value == "full_case"));
        }
        return null;
    }
}
