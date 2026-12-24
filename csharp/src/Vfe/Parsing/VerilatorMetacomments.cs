using System.Globalization;
using System.Text;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Parsing;

/// <summary>
/// Collects the source annotations that only matter to a host built around the model:
/// Verilator's <c>/*verilator public...*/</c> and <c>forceable</c> comments, and the text of
/// <c>`systemc_*</c> blocks. None of it changes the meaning of the SystemVerilog, so it is written
/// beside the UHDM graph rather than into it, and only when asked for.
/// </summary>
/// <remarks>
/// A signal comment belongs to the identifier it follows, so marks are recorded from the token
/// stream after macro expansion: the comment is often hidden in a macro body.
/// </remarks>
public sealed class VerilatorMetacomments
{
    /// <summary>One annotation. <paramref name="Kind"/> is flat_rw, flat_rd, forceable or module.</summary>
    public readonly record struct Mark(string Kind, string File, int Line, int Column, string Name);

    /// <summary>Text of one `systemc_* block. <paramref name="Section"/> is the directive's suffix.</summary>
    public readonly record struct Block(string Section, string Text);

    private readonly List<Mark> _marks = [];
    private readonly List<Block> _blocks = [];

    public IReadOnlyList<Mark> Marks => _marks;
    public IReadOnlyList<Block> Blocks => _blocks;

    internal void Add(string kind, Token name, SourceManager sm) =>
        _marks.Add(new Mark(kind, sm.GetFileName(name.Location), sm.GetLineNumber(name.Location),
            sm.GetColumnNumber(name.Location), name.ValueText));

    internal void Add(string section, string text) => _blocks.Add(new Block(section, text));

    /// <summary>Returns the body of a <c>verilator</c> comment, or null for any other text.</summary>
    internal static string? CommentBody(string comment)
    {
        ReadOnlySpan<char> s = comment;
        if (s.Length < 2 || s[0] != '/') return null;
        if (s[1] == '*' && s.EndsWith("*/", StringComparison.Ordinal)) s = s[..^2];
        s = s[2..].TrimStart();
        const string tool = "verilator";
        if (!s.StartsWith(tool, StringComparison.Ordinal)) return null;
        s = s[tool.Length..];
        return s.Length > 0 && char.IsWhiteSpace(s[0]) ? s.Trim().ToString() : null;
    }

    /// <summary>One record per line, fields separated by tabs, with \\ \t \n \r escaped in every field.</summary>
    public string Serialize()
    {
        var sb = new StringBuilder("vfe-metacomments\t1\n");
        foreach (var b in _blocks)
        {
            sb.Append("block\t").Append(b.Section).Append('\t');
            Escape(sb, b.Text).Append('\n');
        }
        foreach (var m in _marks)
        {
            sb.Append("mark\t").Append(m.Kind).Append('\t');
            Escape(sb, m.File).Append(CultureInfo.InvariantCulture, $"\t{m.Line}\t{m.Column}\t");
            Escape(sb, m.Name).Append('\n');
        }
        return sb.ToString();
    }

    private static StringBuilder Escape(StringBuilder sb, string text)
    {
        foreach (char c in text)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                default: sb.Append(c); break;
            }
        }
        return sb;
    }

    /// <summary>Follows one compilation unit's token stream.</summary>
    internal sealed class Scanner(VerilatorMetacomments sink, SourceManager sm)
    {
        private readonly Stack<Token> _modules = [];
        private Token? _name;
        private bool _moduleNameNext;
        private int _brackets;
        private string? _region;
        private int _skip;

        /// <summary>The next <paramref name="count"/> comments were already kept as part of a macro definition.</summary>
        public void SkipComments(int count) => _skip = count;

        public void Token(Token tok)
        {
            foreach (var t in tok.TriviaList)
            {
                if (t.Kind is TriviaKind.BlockComment or TriviaKind.LineComment) Comment(t.ToText());
            }
            _skip = 0;
            switch (tok.Kind)
            {
                case TokenKind.OpenBracket: _brackets++; break;
                case TokenKind.CloseBracket: _brackets = Math.Max(0, _brackets - 1); break;
                case TokenKind.ModuleKeyword or TokenKind.MacromoduleKeyword or TokenKind.InterfaceKeyword
                    or TokenKind.ProgramKeyword or TokenKind.PackageKeyword:
                    _moduleNameNext = true;
                    break;
                case TokenKind.EndModuleKeyword or TokenKind.EndInterfaceKeyword
                    or TokenKind.EndProgramKeyword or TokenKind.EndPackageKeyword:
                    _modules.TryPop(out _);
                    break;
                case TokenKind.Semicolon:
                    _name = null;
                    _brackets = 0;
                    _moduleNameNext = false;
                    break;
                case TokenKind.Identifier:
                    if (_brackets > 0) break;
                    if (_moduleNameNext)
                    {
                        _moduleNameNext = false;
                        _modules.Push(tok);
                    }
                    _name = tok;
                    if (_region is not null) sink.Add(_region, tok, sm);
                    break;
            }
        }

        public void Comment(string text)
        {
            if (_skip > 0) { _skip--; return; }
            if (CommentBody(text) is not { } body) return;
            int end = body.AsSpan().IndexOfAny(" \t\r\n@(");
            switch (end < 0 ? body : body[..end])
            {
                case "public" or "public_flat" or "public_flat_rw": Signal("flat_rw"); break;
                case "public_flat_rd": Signal("flat_rd"); break;
                case "forceable": Signal("forceable"); break;
                case "public_module":
                    if (_modules.TryPeek(out var module)) sink.Add("module", module, sm);
                    break;
                case "public_on" or "public_flat_on" or "public_flat_rw_on": _region = "flat_rw"; break;
                case "public_flat_rd_on": _region = "flat_rd"; break;
                case "public_off": _region = null; break;
            }
        }

        private void Signal(string kind)
        {
            if (_name is not null) sink.Add(kind, _name, sm);
        }
    }
}
