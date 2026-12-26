using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Vfe.Diagnostics;
using Vfe.Numeric;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Parsing;

public sealed class LexerOptions
{
    public int MaxErrors { get; init; } = 16;
    public LanguageVersion LanguageVersion { get; init; } = LanguageVersion.V1800_2017;
    /// <summary>
    /// Take the """ strings of IEEE 1800-2023 in earlier versions as well. No earlier text has that meaning:
    /// two strings never follow each other there.
    /// </summary>
    public bool AllowTripleQuotes { get; init; }
    public bool EnableLegacyProtect { get; init; } = false;
    public bool AllowMacroTrailingSpace { get; init; } = false;
    /// <summary>Read <c>shortreal</c> as <c>real</c>, as Verilator does. IEEE 1800-2023 6.12 gives it 32 bits, which is the default.</summary>
    public bool ShortrealAsReal { get; init; } = false;
}

/// <summary>SystemVerilog lexer using ReadOnlySpan&lt;char&gt;, zero-alloc span interning, cached trivia, and C# 15 labeled loops.</summary>
public sealed class Lexer
{
    private static readonly string[] s_smallDigits = InitSmallDigits();
    private static string[] InitSmallDigits()
    {
        var arr = new string[128];
        for (int i = 0; i < arr.Length; i++)
            arr[i] = i.ToString(CultureInfo.InvariantCulture);
        return arr;
    }

    private readonly BufferID _bufferId;
    private readonly string _source;
    private readonly DiagnosticCollection _diagnostics;
    private int _pos;
    private int _markPos;
    private readonly List<Trivia> _triviaBuf = [with(capacity: 8)];
    private readonly Dictionary<string, string> _identIntern;
    private int _errorCount;
    private bool _filePathMode;

    public LexerOptions Options { get; }
    public BufferID BufferId => _bufferId;
    public int Position => _pos;

    public Lexer(BufferID bufferId, string source, DiagnosticCollection diagnostics, LexerOptions? options = null, int startPos = 0)
    {
        _bufferId = bufferId;
        // Short sources are mostly macro arguments and pasted tokens, each with a lexer of its own.
        _identIntern = new(source.Length < 256 ? 0 : 256, StringComparer.Ordinal);
        _source = source;
        _diagnostics = diagnostics;
        Options = options ?? new LexerOptions();
        _pos = startPos;
        _markPos = startPos;

        if (startPos == 0 && source.Length >= 1 && source[0] == '\uFEFF')
            _pos = 1;
    }

    public void SetFilePathMode(bool enable) => _filePathMode = enable;

    public Token Lex() => Lex(LexerFacts.GetDefaultKeywordVersion(Options.LanguageVersion));

    public Token Lex(KeywordVersion keywordVersion)
    {
        _triviaBuf.Clear();
        LexTrivia(stopAfterNewline: false);

        _markPos = _pos;
        var token = LexToken(keywordVersion);

        if (token.Kind != TokenKind.EndOfFile && _errorCount > Options.MaxErrors)
        {
            AddDiag(DiagCode.TooManyLexerErrors, _pos);
            string rest = _source[_pos..];
            List<Trivia> tr = [with(capacity: token.TriviaList.Length + 1), .. token.TriviaList];
            if (rest.Length > 0)
                tr.Add(Trivia.FromText(TriviaKind.DisabledText, rest));
            _pos = _source.Length;
            return new Token(TokenKind.Unknown, token.RawText, token.Location, [.. tr]);
        }

        return token;
    }

    public Token LexIncludeFileName()
    {
        _triviaBuf.Clear();
        LexTrivia(stopAfterNewline: true);
        _markPos = _pos;

        char c = Peek(0);
        if (c is '"' or '<')
        {
            char close = c == '"' ? '"' : '>';
            Advance(1);
            var val = new StringBuilder();
            while (_pos < _source.Length)
            {
                char ch = Peek(0);
                if (ch == close)
                {
                    Advance(1);
                    return CreateWithValue(TokenKind.IncludeFileName, new TextTokenValue(val.ToString()));
                }
                if (CharInfo.IsNewline(ch))
                {
                    AddDiag(DiagCode.ExpectedClosingQuote, _pos);
                    return CreateWithValue(TokenKind.IncludeFileName, new TextTokenValue(val.ToString()));
                }
                val.Append(ch);
                Advance(1);
            }
            AddDiag(DiagCode.ExpectedClosingQuote, _pos);
            return CreateWithValue(TokenKind.IncludeFileName, new TextTokenValue(val.ToString()));
        }

        return LexToken(LexerFacts.GetDefaultKeywordVersion(Options.LanguageVersion));
    }

    public bool IsNextTokenOnSameLine(bool allowDirectives = false, bool afterContinuation = false)
    {
        string src = _source;
        int p = _pos, len = src.Length;
        if (afterContinuation)
        {
            while (p < len && CharInfo.IsHorizontalWhitespace(src[p])) p++;
            if (p < len && src[p] == '\r') p++;
            if (p < len && src[p] == '\n') p++;
        }
        while (p < len)
        {
            char ch = src[p];
            if (ch is '\r' or '\n') return false;
            if (CharInfo.IsHorizontalWhitespace(ch)) { p++; continue; }
            if (ch == '/' && p + 1 < len && src[p + 1] == '/')
            {
                p += 2;
                while (p < len && !CharInfo.IsNewline(src[p])) p++;
                if (allowDirectives && p > 0 && src[p - 1] == '\\')
                {
                    if (p < len && src[p] == '\r') p++;
                    if (p < len && src[p] == '\n') p++;
                }
                continue;
            }
            if (ch == '/' && p + 1 < len && src[p + 1] == '*')
            {
                p += 2;
                while (p + 1 < len && !(src[p] == '*' && src[p + 1] == '/')) p++;
                p = p + 1 < len ? p + 2 : len;
                continue;
            }
            if (ch == '`')
            {
                if (allowDirectives) return true;
                int start = p + 1;
                int end = start;
                if (end < len && src[end] == '\\') return true;
                while (end < len && CharInfo.IsIdentifierChar(src[end])) end++;
                var name = src.AsSpan(start, end - start);
                return LexerFacts.GetDirectiveKind(name, Options.EnableLegacyProtect) == SyntaxKind.MacroUsage;
            }
            return true;
        }
        return false;
    }

    /// <summary>Returns the comments left on the current line without consuming them.</summary>
    internal List<string> PeekCommentsOnLine()
    {
        List<string> found = [];
        string src = _source;
        int p = _pos;
        while (p < src.Length)
        {
            if (CharInfo.IsHorizontalWhitespace(src[p])) { p++; continue; }
            if (src[p] != '/' || p + 1 >= src.Length || src[p + 1] is not ('/' or '*')) break;
            int start = p;
            if (src[p + 1] == '*')
            {
                int end = src.IndexOf("*/", p + 2, StringComparison.Ordinal);
                p = end < 0 ? src.Length : end + 2;
            }
            else
            {
                while (p < src.Length && !CharInfo.IsNewline(src[p])) p++;
            }
            found.Add(src[start..p]);
        }
        return found;
    }

    /// <summary>Consumes and returns everything before the next line that starts with <c>`name</c>, or the rest of the file.</summary>
    internal string LexRawUntilDirective(string name)
    {
        int start = _pos;
        while (_pos < _source.Length)
        {
            int p = _pos;
            while (p < _source.Length && CharInfo.IsHorizontalWhitespace(_source[p])) p++;
            if (p < _source.Length && _source[p] == '`'
                && string.CompareOrdinal(_source, p + 1, name, 0, name.Length) == 0
                && (p + 1 + name.Length >= _source.Length || !CharInfo.IsIdentifierChar(_source[p + 1 + name.Length])))
                break;
            int eol = _source.IndexOf('\n', p);
            _pos = eol < 0 ? _source.Length : eol + 1;
        }
        return _source[start.._pos];
    }

    /// <summary>Skips an inactive conditional branch using C# 15 labeled break/continue.</summary>
    public (string DisabledText, Token NextDirective) LexDisabledBranch()
    {
        string src = _source;
        int len = src.Length;
        int start = _pos;
        int nesting = 0;

        scan: while (_pos < len)
        {
            char c = src[_pos];
            if (c == '/' && _pos + 1 < len && src[_pos + 1] == '/')
            {
                _pos += 2;
                while (_pos < len && !CharInfo.IsNewline(src[_pos])) _pos++;
                continue scan;
            }
            if (c == '/' && _pos + 1 < len && src[_pos + 1] == '*')
            {
                _pos += 2;
                while (_pos + 1 < len && !(src[_pos] == '*' && src[_pos + 1] == '/')) _pos++;
                _pos = _pos + 1 < len ? _pos + 2 : len;
                continue scan;
            }
            if (c == '"')
            {
                _pos++;
                while (_pos < len)
                {
                    char sc = src[_pos];
                    if (sc == '\\' && _pos + 1 < len) _pos += 2;
                    else if (sc == '"' || CharInfo.IsNewline(sc)) { if (sc == '"') _pos++; break; }
                    else _pos++;
                }
                continue scan;
            }
            if (c == '`')
            {
                int dirPos = _pos;
                int end = dirPos + 1;
                while (end < len && CharInfo.IsIdentifierChar(src[end])) end++;
                var kind = LexerFacts.GetDirectiveKind(src.AsSpan(dirPos + 1, end - dirPos - 1), Options.EnableLegacyProtect);
                switch (kind)
                {
                    case SyntaxKind.DefineDirective:
                        // Directives inside a `define body do not terminate a skipped `ifdef block (IEEE 1800 §22.5.1)
                        _pos = end;
                        while (_pos < len)
                        {
                            char dc = src[_pos];
                            if (dc == '/' && _pos + 1 < len && src[_pos + 1] == '/')
                            {
                                _pos += 2;
                                while (_pos < len && !CharInfo.IsNewline(src[_pos])) _pos++;
                                if (_pos > 0 && src[_pos - 1] == '\\')
                                {
                                    if (_pos < len && src[_pos] == '\r') _pos++;
                                    if (_pos < len && src[_pos] == '\n') _pos++;
                                    continue;
                                }
                                break;
                            }
                            if (dc == '/' && _pos + 1 < len && src[_pos + 1] == '*')
                            {
                                _pos += 2;
                                while (_pos + 1 < len && !(src[_pos] == '*' && src[_pos + 1] == '/')) _pos++;
                                _pos = _pos + 1 < len ? _pos + 2 : len;
                                continue;
                            }
                            if (dc == '\\')
                            {
                                if (_pos + 1 < len && src[_pos + 1] == '\n') { _pos += 2; continue; }
                                if (_pos + 2 < len && src[_pos + 1] == '\r' && src[_pos + 2] == '\n') { _pos += 3; continue; }
                                if (_pos + 1 < len && src[_pos + 1] == '\r') { _pos += 2; continue; }
                            }
                            if (CharInfo.IsNewline(dc)) { _pos++; break; }
                            _pos++;
                        }
                        continue scan;
                    case SyntaxKind.IfDefDirective or SyntaxKind.IfNDefDirective:
                        nesting++;
                        _pos = end;
                        continue scan;
                    case SyntaxKind.EndIfDirective when nesting > 0:
                        nesting--;
                        _pos = end;
                        continue scan;
                    case SyntaxKind.EndIfDirective or SyntaxKind.ElseDirective or SyntaxKind.ElsIfDirective when nesting == 0:
                        string disabled = src[start..dirPos];
                        _pos = end;
                        _markPos = dirPos;
                        _triviaBuf.Clear();
                        return (disabled, CreateWithValue(TokenKind.Directive, new DirectiveTokenValue(kind)));
                    default:
                        _pos = Math.Max(end, dirPos + 1);
                        continue scan;
                }
            }
            _pos++;
        }

        string tail = src[start.._pos];
        var eof = new Token(TokenKind.EndOfFile, "", new SourceLocation(_bufferId, _pos), Trivia.EmptyArray);
        return (tail, eof);
    }

    public static bool ConcatenateTokens(
        LexerOptions options,
        KeywordVersion keywordVersion,
        Token left,
        Token right,
        List<Token> results)
    {
        if (left.RawText.Length == 0 || right.RawText.Length == 0) return false;
        string combined = left.RawText + right.RawText;
        var diags = new DiagnosticCollection();
        var lexer = new Lexer(BufferID.Placeholder, combined, diags, options);
        var first = lexer.Lex(keywordVersion);
        if (first.Kind == TokenKind.Unknown || first.RawText.Length == 0 || diags.HasErrors)
            return false;

        var loc = left.Location;
        results.Add(first.WithTrivia(left.TriviaList).WithLocation(loc));
        loc = loc.Add(first.RawText.Length);

        while (true)
        {
            var tok = lexer.Lex(keywordVersion);
            if (tok.Kind == TokenKind.EndOfFile) break;
            results.Add(tok.WithLocation(loc));
            loc = loc.Add(tok.RawText.Length);
        }
        return true;
    }

    public static Token Stringify(
        LexerOptions options,
        Token startToken,
        IReadOnlyList<Token> bodyTokens,
        Token? endToken)
    {
        var sb = new StringBuilder();
        bool triple = startToken.Kind == TokenKind.MacroTripleQuote;
        sb.Append(triple ? "\"\"\"" : "\"");

        void AppendTrivia(Token t)
        {
            var tr = t.TriviaList;
            for (int i = 0; i < tr.Length; i++)
            {
                if (tr[i].Kind == TriviaKind.Whitespace || (triple && tr[i].Kind == TriviaKind.EndOfLine))
                    sb.Append(tr[i].RawText);
                else if (tr[i].Kind == TriviaKind.EndOfLine)
                    sb.Append(' '); // A line that a macro continues with a backslash. The string has to stay on one line.
            }
        }

        for (int i = 0; i < bodyTokens.Count; i++)
        {
            var cur = bodyTokens[i];
            AppendTrivia(cur);
            if (cur.Kind == TokenKind.MacroEscapedQuote)
                sb.Append("\\\"");
            else if (cur.Kind == TokenKind.StringLiteral)
            {
                string raw = cur.RawText;
                if (raw.StartsWith("\"\"\"") && raw.Length >= 6)
                    sb.Append("\\\"\\\"\\\"").Append(raw, 3, raw.Length - 6).Append("\\\"\\\"\\\"");
                else if (raw.Length >= 2)
                    sb.Append("\\\"").Append(raw, 1, raw.Length - 2).Append("\\\"");
            }
            else if (cur.Kind != TokenKind.EmptyMacroArgument)
                sb.Append(cur.RawText);
        }
        if (endToken is not null)
            AppendTrivia(endToken);
        sb.Append(triple ? "\"\"\"" : "\"");

        var unused = new DiagnosticCollection();
        var lexer = new Lexer(BufferID.Placeholder, sb.ToString(), unused, options);
        var tok = lexer.Lex();
        return tok.WithTrivia(startToken.TriviaList).WithLocation(startToken.Location);
    }

    public static void SplitTokens(
        LexerOptions options,
        KeywordVersion keywordVersion,
        Token sourceToken,
        int offset,
        DiagnosticCollection diagnostics,
        List<Token> results)
    {
        string raw = sourceToken.RawText[offset..];
        if (raw.Length == 0) return;
        var lexer = new Lexer(BufferID.Placeholder, raw, diagnostics, options);
        var loc = sourceToken.Location.Add(offset);
        while (true)
        {
            var tok = lexer.Lex(keywordVersion);
            if (tok.Kind == TokenKind.EndOfFile) break;
            results.Add(tok.WithLocation(loc));
            loc = loc.Add(tok.RawText.Length);
        }
    }

    public static (List<Token> Tokens, DiagnosticCollection Diagnostics) LexText(string text, LexerOptions? options = null)
    {
        var sm = new SourceManager();
        var buf = sm.AssignText(text);
        var diags = new DiagnosticCollection();
        var lexer = new Lexer(buf.Id, buf.Data, diags, options);
        List<Token> tokens = [with(capacity: 64)];
        while (true)
        {
            var tok = lexer.Lex();
            tokens.Add(tok);
            if (tok.Kind == TokenKind.EndOfFile) break;
        }
        return (tokens, diags);
    }

    // --- Internal scanning ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private char Peek(int offset) => _pos + offset < _source.Length ? _source[_pos + offset] : '\0';

    private bool AtEnd => _pos >= _source.Length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Advance(int n) => _pos = Math.Min(_source.Length, _pos + n);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Consume(char expected)
    {
        if (_pos < _source.Length && _source[_pos] == expected) { _pos++; return true; }
        return false;
    }

    private ReadOnlySpan<char> LexemeSpan => _source.AsSpan(_markPos, _pos - _markPos);
    private string Lexeme => _source.Substring(_markPos, _pos - _markPos);

    private void AddDiag(DiagCode code, int offset) =>
        _diagnostics.Add(code, new SourceLocation(_bufferId, offset));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string InternSpan(ReadOnlySpan<char> span)
    {
        if (span.Length <= 48)
        {
            var lookup = _identIntern.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(span, out string? existing))
                return existing;
            string s = span.ToString();
            if (_identIntern.Count < 8192)
                _identIntern[s] = s;
            return s;
        }
        return span.ToString();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Token Create(TokenKind kind)
    {
        Trivia[] tr = Trivia.MakeArray(_triviaBuf);
        _triviaBuf.Clear();
        string raw = LexerFacts.GetFixedText(kind) ?? InternSpan(LexemeSpan);
        return new Token(kind, raw, new SourceLocation(_bufferId, _markPos), tr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Token CreateFixed(TokenKind kind, string fixedText)
    {
        Trivia[] tr = Trivia.MakeArray(_triviaBuf);
        _triviaBuf.Clear();
        return new Token(kind, fixedText, new SourceLocation(_bufferId, _markPos), tr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Token CreateWithValue(TokenKind kind, TokenValue value, NumericTokenFlags flags = default)
    {
        Trivia[] tr = Trivia.MakeArray(_triviaBuf);
        _triviaBuf.Clear();
        string raw = LexerFacts.GetFixedText(kind) ?? InternSpan(LexemeSpan);
        return new Token(kind, raw, new SourceLocation(_bufferId, _markPos), tr, isMissing: false, value, flags);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Token CreateWithRawAndValue(TokenKind kind, string raw, TokenValue value, NumericTokenFlags flags = default)
    {
        Trivia[] tr = Trivia.MakeArray(_triviaBuf);
        _triviaBuf.Clear();
        return new Token(kind, raw, new SourceLocation(_bufferId, _markPos), tr, isMissing: false, value, flags);
    }

    private void LexTrivia(bool stopAfterNewline)
    {
        string src = _source;
        int pos = _pos;
        int len = src.Length;

        while (pos < len)
        {
            char c = src[pos];
            if (c is ' ' or '\t' or '\v' or '\f')
            {
                int start = pos++;
                while (pos < len)
                {
                    char w = src[pos];
                    if (w is ' ' or '\t' or '\v' or '\f') pos++;
                    else break;
                }
                _triviaBuf.Add(Trivia.FromWhitespace(src, start, pos - start));
            }
            else if (c == '\n')
            {
                pos++;
                _triviaBuf.Add(Trivia.FromNewline(isCr: false, hasLf: true));
                if (stopAfterNewline) { _pos = pos; return; }
            }
            else if (c == '\r')
            {
                pos++;
                bool hasLf = pos < len && src[pos] == '\n';
                if (hasLf) pos++;
                _triviaBuf.Add(Trivia.FromNewline(isCr: true, hasLf: hasLf));
                if (stopAfterNewline) { _pos = pos; return; }
            }
            else if (c == '/' && !_filePathMode && pos + 1 < len)
            {
                char next = src[pos + 1];
                if (next == '/')
                {
                    int start = pos;
                    pos += 2;
                    while (pos < len && src[pos] is not ('\n' or '\r')) pos++;
                    _triviaBuf.Add(Trivia.FromText(TriviaKind.LineComment, src.Substring(start, pos - start)));
                }
                else if (next == '*')
                {
                    int start = pos;
                    pos += 2;
                    bool terminated = false;
                    while (pos + 1 < len)
                    {
                        if (src[pos] == '*' && src[pos + 1] == '/') { pos += 2; terminated = true; break; }
                        pos++;
                    }
                    if (!terminated)
                    {
                        pos = len;
                        AddDiag(DiagCode.UnterminatedBlockComment, start);
                    }
                    _triviaBuf.Add(Trivia.FromText(TriviaKind.BlockComment, src.Substring(start, pos - start)));
                }
                else
                {
                    _pos = pos;
                    return;
                }
            }
            else
            {
                _pos = pos;
                return;
            }
        }
        _pos = pos;
    }

    private Token LexToken(KeywordVersion keywordVersion)
    {
        string src = _source;
        int len = src.Length;
        if (_pos >= len) return CreateFixed(TokenKind.EndOfFile, "");

        char c = src[_pos++];
        switch (c)
        {
            case >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_':
            {
                int pos = _pos;
                while (pos < len && CharInfo.IsIdentifierChar(src[pos])) pos++;
                _pos = pos;
                var span = src.AsSpan(_markPos, pos - _markPos);
                var kw = LexerFacts.LookupKeyword(span, keywordVersion);
                if (kw is TokenKind.ShortRealKeyword && Options.ShortrealAsReal)
                    return CreateFixed(TokenKind.RealKeyword, "shortreal");
                if (kw is TokenKind k)
                    return CreateFixed(k, LexerFacts.GetFixedText(k) ?? span.ToString());
                return CreateFixed(TokenKind.Identifier, InternSpan(span));
            }
            case >= '0' and <= '9':
                _pos--;
                return LexNumericLiteral();
            case ';': return CreateFixed(TokenKind.Semicolon, ";");
            case '(': return CreateFixed(TokenKind.OpenParenthesis, "(");
            case ')': return CreateFixed(TokenKind.CloseParenthesis, ")");
            case ',': return CreateFixed(TokenKind.Comma, ",");
            case '[': return CreateFixed(TokenKind.OpenBracket, "[");
            case ']': return CreateFixed(TokenKind.CloseBracket, "]");
            case '{': return CreateFixed(TokenKind.OpenBrace, "{");
            case '}': return CreateFixed(TokenKind.CloseBrace, "}");
            case '.': return CreateFixed(TokenKind.Dot, ".");
            case '?': return CreateFixed(TokenKind.Question, "?");
            case '\0':
                _errorCount++;
                AddDiag(DiagCode.EmbeddedNull, _markPos);
                return CreateFixed(TokenKind.Unknown, "\0");
            case '!':
                if (Consume('='))
                {
                    if (Consume('=')) return Create(TokenKind.ExclamationDoubleEquals);
                    if (Consume('?')) return Create(TokenKind.ExclamationEqualsQuestion);
                    return Create(TokenKind.ExclamationEquals);
                }
                return Create(TokenKind.Exclamation);
            case '"': return LexStringLiteral();
            case '#':
                if (Consume('#')) return Create(TokenKind.DoubleHash);
                if (Peek(0) == '-' && Peek(1) == '#') { Advance(2); return Create(TokenKind.HashMinusHash); }
                if (Peek(0) == '=' && Peek(1) == '#') { Advance(2); return Create(TokenKind.HashEqualsHash); }
                return Create(TokenKind.Hash);
            case '$': return LexDollarSign();
            case '%': return Consume('=') ? Create(TokenKind.PercentEqual) : Create(TokenKind.Percent);
            case '&':
                if (Consume('&')) return Consume('&') ? Create(TokenKind.TripleAnd) : Create(TokenKind.DoubleAnd);
                if (Consume('=')) return Create(TokenKind.AndEqual);
                return Create(TokenKind.And);
            case '\'': return Consume('{') ? Create(TokenKind.ApostropheOpenBrace) : LexApostrophe();
            case '*':
                if (Consume('*')) return Create(TokenKind.DoubleStar);
                if (Consume('=')) return Create(TokenKind.StarEqual);
                if (Consume('>')) return Create(TokenKind.StarArrow);
                return Create(TokenKind.Star);
            case '+':
                if (Consume('+')) return Create(TokenKind.DoublePlus);
                if (Peek(0) == '=' && Peek(1) != '>') { Advance(1); return Create(TokenKind.PlusEqual); }
                if (Consume(':')) return Create(TokenKind.PlusColon);
                if (Peek(0) == '/' && Peek(1) == '-') { Advance(2); return Create(TokenKind.PlusDivMinus); }
                if (Peek(0) == '%' && Peek(1) == '-') { Advance(2); return Create(TokenKind.PlusModMinus); }
                return Create(TokenKind.Plus);
            case '-':
                if (Consume('-')) return Create(TokenKind.DoubleMinus);
                if (Peek(0) == '=' && Peek(1) != '>') { Advance(1); return Create(TokenKind.MinusEqual); }
                if (Consume(':')) return Create(TokenKind.MinusColon);
                if (Consume('>')) return Consume('>') ? Create(TokenKind.MinusDoubleArrow) : Create(TokenKind.MinusArrow);
                return Create(TokenKind.Minus);
            case '/': return Consume('=') ? Create(TokenKind.SlashEqual) : Create(TokenKind.Slash);
            case ':':
                if (Consume('=')) return Create(TokenKind.ColonEquals);
                if (Peek(0) == '/')
                {
                    char after = Peek(1);
                    if (after is '/' or '*') return Create(TokenKind.Colon);
                    Advance(1);
                    return Create(TokenKind.ColonSlash);
                }
                if (Consume(':')) return Create(TokenKind.DoubleColon);
                return Create(TokenKind.Colon);
            case '<':
                if (Consume('=')) return Create(TokenKind.LessThanEquals);
                if (Peek(0) == '-' && Peek(1) == '>') { Advance(2); return Create(TokenKind.LessThanMinusArrow); }
                if (Consume('<'))
                {
                    if (Peek(0) == '<')
                    {
                        if (Peek(1) == '=') { Advance(2); return Create(TokenKind.TripleLeftShiftEqual); }
                        Advance(1);
                        return Create(TokenKind.TripleLeftShift);
                    }
                    if (Consume('=')) return Create(TokenKind.LeftShiftEqual);
                    return Create(TokenKind.LeftShift);
                }
                return Create(TokenKind.LessThan);
            case '=':
                if (Consume('='))
                {
                    if (Consume('=')) return Create(TokenKind.TripleEquals);
                    if (Consume('?')) return Create(TokenKind.DoubleEqualsQuestion);
                    return Create(TokenKind.DoubleEquals);
                }
                if (Consume('>')) return Create(TokenKind.EqualsArrow);
                return Create(TokenKind.Equals);
            case '>':
                if (Consume('=')) return Create(TokenKind.GreaterThanEquals);
                if (Consume('>'))
                {
                    if (Peek(0) == '>')
                    {
                        if (Peek(1) == '=') { Advance(2); return Create(TokenKind.TripleRightShiftEqual); }
                        Advance(1);
                        return Create(TokenKind.TripleRightShift);
                    }
                    if (Consume('=')) return Create(TokenKind.RightShiftEqual);
                    return Create(TokenKind.RightShift);
                }
                return Create(TokenKind.GreaterThan);
            case '@': return Consume('@') ? Create(TokenKind.DoubleAt) : Create(TokenKind.At);
            case '\\': return LexEscapeSequence(isMacroName: false);
            case '^':
                if (Consume('~')) return Create(TokenKind.XorTilde);
                if (Consume('=')) return Create(TokenKind.XorEqual);
                return Create(TokenKind.Xor);
            case '`':
                if (Consume('"'))
                {
                    if (Peek(0) == '"' && Peek(1) == '"') { Advance(2); return Create(TokenKind.MacroTripleQuote); }
                    return Create(TokenKind.MacroQuote);
                }
                if (Consume('`')) return Create(TokenKind.MacroPaste);
                if (Peek(0) == '\\' && Peek(1) == '`' && Peek(2) == '"') { Advance(3); return Create(TokenKind.MacroEscapedQuote); }
                return LexDirective();
            case '|':
                if (Consume('|')) return Create(TokenKind.DoubleOr);
                if (Peek(0) == '-' && Peek(1) == '>') { Advance(2); return Create(TokenKind.OrMinusArrow); }
                if (Peek(0) == '=')
                {
                    if (Peek(1) == '>') { Advance(2); return Create(TokenKind.OrEqualsArrow); }
                    Advance(1);
                    return Create(TokenKind.OrEqual);
                }
                return Create(TokenKind.Or);
            case '~':
                if (Consume('&')) return Create(TokenKind.TildeAnd);
                if (Consume('|')) return Create(TokenKind.TildeOr);
                if (Consume('^')) return Create(TokenKind.TildeXor);
                return Create(TokenKind.Tilde);
            default:
                _errorCount++;
                if (CharInfo.IsAscii(c))
                    AddDiag(DiagCode.NonPrintableChar, _markPos);
                else
                {
                    AddDiag(DiagCode.UTF8Char, _markPos);
                    while (!AtEnd && !CharInfo.IsAscii(Peek(0))) Advance(1);
                }
                return Create(TokenKind.Unknown);
        }
    }

    private void ScanIdentifier()
    {
        string src = _source;
        int pos = _pos, len = src.Length;
        while (pos < len && CharInfo.IsIdentifierChar(src[pos])) pos++;
        _pos = pos;
    }

    private Token LexDollarSign()
    {
        ScanIdentifier();
        if (_pos - _markPos == 1) return Create(TokenKind.Dollar);
        var span = LexemeSpan;
        var sysKw = LexerFacts.GetSystemKeywordKind(span);
        if (sysKw != TokenKind.Unknown) return Create(sysKw);
        if (Options.ShortrealAsReal && span is "$shortrealtobits" or "$bitstoshortreal")
            return CreateWithValue(TokenKind.SystemIdentifier, new TextTokenValue(span is "$bitstoshortreal" ? "$bitstoreal" : "$realtobits"));
        return CreateWithValue(TokenKind.SystemIdentifier, new SystemNameTokenValue(KnownSystemName.Parse(span)));
    }

    private Token LexDirective()
    {
        if (Consume('\\')) return LexEscapeSequence(isMacroName: true);
        ScanIdentifier();
        if (_pos - _markPos == 1) return Create(TokenKind.Unknown);
        var dir = LexerFacts.GetDirectiveKind(LexemeSpan[1..], Options.EnableLegacyProtect);
        return CreateWithValue(TokenKind.Directive, new DirectiveTokenValue(dir));
    }

    private Token LexEscapeSequence(bool isMacroName)
    {
        char c = Peek(0);
        if (AtEnd || CharInfo.IsWhitespace(c))
        {
            if (Options.AllowMacroTrailingSpace)
            {
                int off = 0;
                while (c is ' ' or '\t') c = Peek(++off);
            }
            if (CharInfo.IsNewline(c)) return Create(TokenKind.LineContinuation);
            return Create(TokenKind.Unknown);
        }
        while (!AtEnd && CharInfo.IsValidEscapedIdChar(Peek(0))) Advance(1);
        if (isMacroName) return CreateWithValue(TokenKind.Directive, new DirectiveTokenValue(SyntaxKind.MacroUsage));
        return CreateWithValue(TokenKind.Identifier, new TextTokenValue(Lexeme[1..]));
    }

    private Token LexStringLiteral()
    {
        bool triple = false;
        if (Peek(0) == '"' && Peek(1) == '"')
        {
            if (Options.LanguageVersion < LanguageVersion.V1800_2023 && !Options.AllowTripleQuotes)
            {
                string ver = Options.LanguageVersion == LanguageVersion.V1364_2005 ? "1364-2005" : "1800-2017";
                _diagnostics.Add(DiagCode.WrongLanguageVersion, new SourceLocation(_bufferId, _markPos)).AddArg(ver);
            }
            triple = true;
            Advance(2);
        }

        var val = new StringBuilder();
        while (!AtEnd)
        {
            int offset = _pos;
            char c = Peek(0);
            if (c == '\\')
            {
                Advance(1);
                if (AtEnd) { AddDiag(DiagCode.ExpectedClosingQuote, offset); break; }
                char esc = Peek(0);
                Advance(1);
                switch (esc)
                {
                    case 'n': val.Append('\n'); break;
                    case 't': val.Append('\t'); break;
                    case '\\': val.Append('\\'); break;
                    case '"': val.Append('"'); break;
                    case 'v': val.Append('\v'); break;
                    case 'f': val.Append('\f'); break;
                    case 'a': val.Append('\a'); break;
                    // A backslash joins two lines. Between triple quotes a line may end anyway, so there it only escapes
                    // the line break, which stays (as Verilator reads it too).
                    case '\n': if (triple) val.Append('\n'); break;
                    case '\r': Consume('\n'); if (triple) val.Append('\n'); break;
                    case >= '0' and <= '7':
                        int code = CharInfo.GetDigitValue(esc);
                        if (!AtEnd && CharInfo.IsOctalDigit(Peek(0)))
                        {
                            code = code * 8 + CharInfo.GetDigitValue(Peek(0));
                            Advance(1);
                            if (!AtEnd && CharInfo.IsOctalDigit(Peek(0)))
                            {
                                code = code * 8 + CharInfo.GetDigitValue(Peek(0));
                                Advance(1);
                            }
                        }
                        if (code > 255) AddDiag(DiagCode.OctalEscapeCodeTooBig, offset);
                        else val.Append(TextBytes.Of(code));
                        break;
                    case 'x':
                        if (AtEnd || !CharInfo.IsHexDigit(Peek(0)))
                        {
                            AddDiag(DiagCode.InvalidHexEscapeCode, offset);
                            val.Append('x');
                        }
                        else
                        {
                            int h = CharInfo.GetHexDigitValue(Peek(0));
                            Advance(1);
                            if (!AtEnd && CharInfo.IsHexDigit(Peek(0)))
                            {
                                h = h * 16 + CharInfo.GetHexDigitValue(Peek(0));
                                Advance(1);
                            }
                            val.Append(TextBytes.Of(h));
                        }
                        break;
                    default:
                        var dc = esc == '%' ? DiagCode.NonstandardEscapeCode : DiagCode.UnknownEscapeCode;
                        _diagnostics.Add(dc, new SourceLocation(_bufferId, offset)).AddArg(esc);
                        val.Append(esc);
                        break;
                }
            }
            else if (c == '"')
            {
                if (triple)
                {
                    if (Peek(1) == '"' && Peek(2) == '"') { Advance(3); break; }
                    Advance(1);
                    val.Append('"');
                }
                else { Advance(1); break; }
            }
            else if (CharInfo.IsNewline(c) && !triple)
            {
                AddDiag(DiagCode.ExpectedClosingQuote, offset);
                break;
            }
            else if (c == '\0')
            {
                _errorCount++;
                AddDiag(DiagCode.EmbeddedNull, offset);
                Advance(1);
            }
            else
            {
                Advance(1);
                val.Append(c);
            }
        }

        if (AtEnd && !LexemeSpan.EndsWith("\""))
            AddDiag(DiagCode.ExpectedClosingQuote, _pos);

        return CreateWithRawAndValue(TokenKind.StringLiteral, Lexeme, new TextTokenValue(val.ToString()));
    }

    private Token LexApostrophe()
    {
        switch (Peek(0))
        {
            case '0': _pos++; return CreateWithRawAndValue(TokenKind.UnbasedUnsizedLiteral, "'0", BitTokenValue.Zero);
            case '1': _pos++; return CreateWithRawAndValue(TokenKind.UnbasedUnsizedLiteral, "'1", BitTokenValue.One);
            case 'x' or 'X': _pos++; return CreateWithValue(TokenKind.UnbasedUnsizedLiteral, BitTokenValue.X);
            case 'z' or 'Z': _pos++; return CreateWithValue(TokenKind.UnbasedUnsizedLiteral, BitTokenValue.Z);
            case 's' or 'S':
                _pos++;
                var sBase = LiteralBaseFromChar(Peek(0));
                if (sBase is not null) _pos++;
                var bVal = sBase ?? LiteralBase.Decimal;
                return CreateWithValue(TokenKind.IntegerBase, BaseTokenValue.Get(bVal, true), new NumericTokenFlags(bVal, true));
            default:
                if (LiteralBaseFromChar(Peek(0)) is LiteralBase b)
                {
                    _pos++;
                    return CreateWithValue(TokenKind.IntegerBase, BaseTokenValue.Get(b, false), new NumericTokenFlags(b, false));
                }
                return CreateFixed(TokenKind.Apostrophe, "'");
        }
    }

    private Token LexNumericLiteral()
    {
        string src = _source;
        int len = src.Length;
        int pos = _pos;

        if (src[pos] == '1' && pos + 5 <= len && src.AsSpan(pos, 5).SequenceEqual("1step")
            && (pos + 5 >= len || !CharInfo.IsIdentifierChar(src[pos + 5])))
        {
            _pos = pos + 5;
            return CreateFixed(TokenKind.OneStep, "1step");
        }

        int numStart = pos;
        while (pos < len)
        {
            char ch = src[pos];
            if ((uint)(ch - '0') <= 9 || ch == '_') pos++;
            else break;
        }
        _pos = pos;

        // Ultra-fast path for plain decimal integers (no '.', 'e'/'E', or time unit suffix)
        char next = pos < len ? src[pos] : '\0';
        if (next is not ('.' or 'e' or 'E' or 's' or 'm' or 'u' or 'n' or 'p' or 'f'))
        {
            var span = src.AsSpan(numStart, pos - numStart);
            var intVal = IntTokenValue.FromDecimalSpan(span);
            string raw = span.Length <= 3 && !span.Contains('_') && intVal.Value.AsUInt64() is ulong sm && sm < (ulong)s_smallDigits.Length && span[0] != '0'
                ? s_smallDigits[sm]
                : (span.Length == 1 && span[0] == '0' ? "0" : InternSpan(span));
            return CreateWithRawAndValue(TokenKind.IntegerLiteral, raw, intVal);
        }

        bool isFloat = false;
        StringBuilder? floatBuf = null;

        if (next == '.')
        {
            isFloat = true;
            floatBuf = new StringBuilder(32);
            AppendDigits(floatBuf, src.AsSpan(numStart, _pos - numStart));
            _pos++;
            floatBuf.Append('.');
            bool anyFrac = false;
            while (_pos < len)
            {
                char ch = src[_pos];
                if (ch == '_') _pos++;
                else if ((uint)(ch - '0') <= 9) { anyFrac = true; floatBuf.Append(ch); _pos++; }
                else break;
            }
            if (!anyFrac) floatBuf.Append('0');
        }

        TimeUnit? timeUnit = null;
        char c = Peek(0);
        if (c is 'e' or 'E')
        {
            int idx = 1;
            var expBuf = new StringBuilder("e");
            char ec = Peek(idx);
            if (ec is '+' or '-') { expBuf.Append(ec); ec = Peek(++idx); }
            bool anyExp = false;
            while (_pos + idx < len)
            {
                if (ec == '_') ec = Peek(++idx);
                else if ((uint)(ec - '0') <= 9) { anyExp = true; expBuf.Append(ec); ec = Peek(++idx); }
                else break;
            }
            if (anyExp || isFloat)
            {
                if (!isFloat)
                {
                    floatBuf = new StringBuilder(32);
                    AppendDigits(floatBuf, src.AsSpan(numStart, _pos - numStart));
                    isFloat = true;
                }
                Advance(idx);
                floatBuf!.Append(expBuf);
                if (!anyExp) floatBuf.Append('1');
            }
        }
        else
        {
            int digitsEnd = _pos;
            timeUnit = LexTimeUnit();
            if (timeUnit is not null && !isFloat)
            {
                floatBuf = new StringBuilder(32);
                AppendDigits(floatBuf, src.AsSpan(numStart, digitsEnd - numStart));
                isFloat = true;
            }
        }

        if (isFloat)
        {
            double val = double.TryParse(floatBuf!.ToString(), CultureInfo.InvariantCulture, out double parsed) ? parsed : 0.0;
            bool outOfRange = double.IsInfinity(val);
            if (timeUnit is TimeUnit tu)
            {
                return CreateWithValue(TokenKind.TimeLiteral, new TimeTokenValue(val, tu),
                    new NumericTokenFlags(Unit: tu, OutOfRange: outOfRange));
            }
            return CreateWithValue(TokenKind.RealLiteral, new RealTokenValue(val),
                new NumericTokenFlags(OutOfRange: outOfRange));
        }

        var span2 = LexemeSpan;
        return CreateWithRawAndValue(TokenKind.IntegerLiteral, InternSpan(span2), IntTokenValue.FromDecimalSpan(span2));
    }

    private static void AppendDigits(StringBuilder sb, ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
            if (span[i] != '_') sb.Append(span[i]);
    }

    private TimeUnit? LexTimeUnit() => Peek(0) switch
    {
        's' => ConsumeReturn(1, TimeUnit.Seconds),
        'm' when Peek(1) == 's' => ConsumeReturn(2, TimeUnit.Milliseconds),
        'u' when Peek(1) == 's' => ConsumeReturn(2, TimeUnit.Microseconds),
        'n' when Peek(1) == 's' => ConsumeReturn(2, TimeUnit.Nanoseconds),
        'p' when Peek(1) == 's' => ConsumeReturn(2, TimeUnit.Picoseconds),
        'f' when Peek(1) == 's' => ConsumeReturn(2, TimeUnit.Femtoseconds),
        _ => null,
    };

    private TimeUnit ConsumeReturn(int n, TimeUnit u) { Advance(n); return u; }

    private static LiteralBase? LiteralBaseFromChar(char c) => c switch
    {
        'b' or 'B' => LiteralBase.Binary,
        'o' or 'O' => LiteralBase.Octal,
        'd' or 'D' => LiteralBase.Decimal,
        'h' or 'H' => LiteralBase.Hex,
        _ => null,
    };
}
