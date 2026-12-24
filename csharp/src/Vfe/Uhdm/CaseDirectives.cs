using System.Globalization;
using System.Text.RegularExpressions;

namespace Vfe.Uhdm;

/// <summary>A request to check the case statements in a range of source lines, as a synthesis pragma there would.</summary>
public sealed record CaseDirective(string FilePattern, int FirstLine, int LastLine, bool Full)
{
    /// <summary>Matches a source path and line. The pattern may contain the wildcards * and ?.</summary>
    public bool Covers(string file, int line) =>
        line >= FirstLine && line <= LastLine &&
        Regex.IsMatch(file.Replace('\\', '/'),
            "^" + Regex.Escape(FilePattern.Replace('\\', '/')).Replace("\\*", ".*").Replace("\\?", ".") + "$",
            RegexOptions.CultureInvariant);
}

/// <summary>Reads the case directives of a Verilator configuration file (.vlt).</summary>
public static partial class VerilatorConfig
{
    // These steer Verilator's optimizer or its generated interface, never simulation results.
    private static readonly HashSet<string> s_toolOnly = new(StringComparer.Ordinal)
        { "inline", "no_inline", "public", "clocker", "no_clocker", "split_var" };

    [GeneratedRegex("""//[^\n]*|/\*.*?\*/""", RegexOptions.Singleline)]
    private static partial Regex Comments();

    [GeneratedRegex("""^(full_case|parallel_case)\s+-file\s+"([^"]+)"(?:\s+-lines\s+([0-9]{1,9})(?:\s*-\s*([0-9]{1,9}))?)?$""")]
    private static partial Regex CaseLine();

    /// <summary>Appends the directives in <paramref name="text"/>. Returns what is unsupported, or null.</summary>
    public static string? Parse(string text, List<CaseDirective> directives)
    {
        var lines = Comments().Replace(text, " ").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || lines[0] != "`verilator_config") return "expected `verilator_config";
        foreach (string line in lines.Skip(1))
        {
            if (s_toolOnly.Contains(line.Split([' ', '\t'], 2)[0])) continue;
            var match = CaseLine().Match(line);
            if (!match.Success) return $"unsupported directive '{line}'";
            int first = match.Groups[3].Success ? int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture) : 1;
            int last = match.Groups[4].Success ? int.Parse(match.Groups[4].ValueSpan, CultureInfo.InvariantCulture)
                : match.Groups[3].Success ? first : int.MaxValue;
            directives.Add(new CaseDirective(match.Groups[2].Value, first, last, match.Groups[1].Value == "full_case"));
        }
        return null;
    }
}
