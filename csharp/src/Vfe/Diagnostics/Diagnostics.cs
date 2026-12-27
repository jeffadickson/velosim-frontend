using System.Text;
using Vfe.Text;

namespace Vfe.Diagnostics;

/// <summary>C# 15 union for strongly-typed diagnostic arguments.</summary>
public union DiagArg(string, long, ulong, char);

public static class DiagArgExtensions
{
    extension(DiagArg arg)
    {
        public string Format() => arg switch
        {
            string s => s,
            long i => i.ToString(),
            ulong u => u.ToString(),
            char c => c.ToString(),
        };
    }
}

public sealed class Diagnostic(DiagCode code, SourceLocation location)
{
    public DiagCode Code { get; } = code;
    public SourceLocation Location { get; } = location;
    public List<DiagArg> Args { get; } = [];
    public List<SourceRange> Ranges { get; } = [];
    public List<Diagnostic> Notes { get; } = [];

    public bool IsError => Code.DefaultSeverity is DiagnosticSeverity.Error or DiagnosticSeverity.Fatal;

    public Diagnostic AddArg(DiagArg arg)
    {
        Args.Add(arg);
        return this;
    }

    public string FormatMessage()
    {
        string fmt = Code.FormatString;
        var sb = new StringBuilder(fmt.Length + 16);
        int nextArg = 0;
        for (int i = 0; i < fmt.Length;)
        {
            if (fmt[i] == '{')
            {
                if (i + 1 < fmt.Length && fmt[i + 1] == '{')
                {
                    sb.Append('{');
                    i += 2;
                    continue;
                }
                int close = fmt.IndexOf('}', i + 1);
                if (close >= 0)
                {
                    ReadOnlySpan<char> inner = fmt.AsSpan(i + 1, close - i - 1);
                    int? idx = inner.IsEmpty
                        ? nextArg++
                        : int.TryParse(inner.Split(':').MoveNext() ? inner : inner, out int n) ? n : null;
                    if (idx is int k && k >= 0 && k < Args.Count)
                        sb.Append(Args[k].Format());
                    else
                        sb.Append(fmt, i, close - i + 1);
                    i = close + 1;
                    continue;
                }
            }
            else if (fmt[i] == '}' && i + 1 < fmt.Length && fmt[i + 1] == '}')
            {
                sb.Append('}');
                i += 2;
                continue;
            }
            sb.Append(fmt[i++]);
        }
        return sb.ToString();
    }
}

public sealed class DiagnosticCollection
{
    private readonly List<Diagnostic> _items = [];

    public int Count => _items.Count;
    public bool IsEmpty => _items.Count == 0;
    public bool HasErrors => _items.Exists(static d => d.IsError);
    public IReadOnlyList<Diagnostic> Items => _items;

    public Diagnostic Add(DiagCode code, SourceLocation location)
    {
        var d = new Diagnostic(code, location);
        _items.Add(d);
        return d;
    }

    public void Add(Diagnostic diagnostic) => _items.Add(diagnostic);
    public void Clear() => _items.Clear();
}

/// <summary>C# 15 extension indexer for DiagnosticCollection.</summary>
public static class DiagnosticCollectionExtensions
{
    extension(DiagnosticCollection diagnostics)
    {
        public Diagnostic this[Index index] => diagnostics.Items[index];
    }
}

/// <summary>A diagnostic as it is printed. <see cref="Text"/> ends with the end of its last line.</summary>
public sealed record DiagnosticReport(Diagnostic Diagnostic, DiagnosticSeverity Severity, string Text, string? File, int Line, int Column);

public sealed class DiagnosticEngine(SourceManager sourceManager)
{
    private const int MaxExcerptChars = 1 << 24;
    private readonly Dictionary<DiagCode, DiagnosticSeverity> _severities = [];

    public void SetSeverity(DiagCode code, DiagnosticSeverity severity) => _severities[code] = severity;

    public DiagnosticSeverity GetSeverity(DiagCode code) =>
        _severities.TryGetValue(code, out var sev) ? sev : code.DefaultSeverity;

    public string ReportAll(DiagnosticCollection diagnostics)
    {
        var sb = new StringBuilder();
        foreach (var report in Report(diagnostics))
            sb.Append(report.Text);
        return sb.ToString();
    }

    /// <summary>Gives the text of each diagnostic, with its notes, on its own. Ignored ones are left out.</summary>
    public IEnumerable<DiagnosticReport> Report(DiagnosticCollection diagnostics)
    {
        var sb = new StringBuilder();
        long before = 0;
        foreach (var d in diagnostics.Items)
        {
            sb.Clear();
            FormatOne(d, sb, before);
            if (sb.Length == 0) continue;
            before += sb.Length;
            bool valid = d.Location.Valid;
            yield return new DiagnosticReport(d, GetSeverity(d.Code), sb.ToString(), valid ? sourceManager.GetFileName(d.Location) : null,
                valid ? sourceManager.GetLineNumber(d.Location) : 0, valid ? sourceManager.GetColumnNumber(d.Location) : 0);
        }
    }

    private void FormatOne(Diagnostic diag, StringBuilder sb, long before)
    {
        var sev = GetSeverity(diag.Code);
        if (sev == DiagnosticSeverity.Ignored)
            return;

        if (diag.Location.Valid)
        {
            string file = sourceManager.GetFileName(diag.Location);
            int line = sourceManager.GetLineNumber(diag.Location);
            int col = sourceManager.GetColumnNumber(diag.Location);
            sb.Append($"{file}:{line}:{col}: ");
        }
        sb.AppendLine($"{sev.AsString()}: {diag.FormatMessage()}");

        // Repeating the source line for every error in a file with very long lines can take
        // gigabytes. Past the limit, keep the messages and leave the excerpts out.
        if (before + sb.Length < MaxExcerptChars && diag.Location.Valid && sourceManager.GetLineText(diag.Location) is string lineText)
        {
            int col = sourceManager.GetColumnNumber(diag.Location);
            sb.Append("  ").AppendLine(lineText);
            if (col > 0)
                sb.Append("  ").Append(' ', col - 1).AppendLine("^");
        }

        foreach (var note in diag.Notes)
            FormatOne(note, sb, before);
    }
}
