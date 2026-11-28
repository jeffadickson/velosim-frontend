using System.Runtime.CompilerServices;
using System.Text;
using Slang.Parsing;
using Slang.Text;

namespace Slang.Syntax;

public enum CstJsonMode : byte
{
    Full,
    NoWhitespace,
    SimpleTrivia,
    NoTrivia,
    SimpleTokens,
}

public static class CstJsonModeExtensions
{
    extension(CstJsonMode mode)
    {
        public static CstJsonMode? Parse(string s) => s switch
        {
            "full" => CstJsonMode.Full,
            "no-whitespace" => CstJsonMode.NoWhitespace,
            "simple-trivia" => CstJsonMode.SimpleTrivia,
            "no-trivia" => CstJsonMode.NoTrivia,
            "simple-tokens" => CstJsonMode.SimpleTokens,
            _ => null,
        };
    }
}

/// <summary>Ultra-fast direct UTF-8 JSON writer eliminating Utf8JsonWriter property re-escaping and indentation Fill overhead.</summary>
public sealed class FastJsonWriter : IDisposable
{
    private static ReadOnlySpan<byte> Spaces =>
        "                                                                                                                                "u8;

    private readonly Stream? _stream;
    private readonly bool _pretty;
    private byte[] _buf;
    private int _pos;
    private int _indent;
    private bool[] _needsComma = new bool[64];
    private int _depth;
    private bool _afterProperty;

    public FastJsonWriter(Stream stream, bool pretty, int bufferSize = 65536)
    {
        _stream = stream;
        _pretty = pretty;
        _buf = new byte[Math.Max(4096, bufferSize)];
    }

    public FastJsonWriter(bool pretty, int initialCapacity = 4096)
    {
        _stream = null;
        _pretty = pretty;
        _buf = new byte[Math.Max(4096, initialCapacity)];
    }

    public ReadOnlySpan<byte> WrittenSpan => _buf.AsSpan(0, _pos);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Ensure(int extra)
    {
        if (_pos + extra <= _buf.Length) return;
        FlushOrGrow(extra);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FlushOrGrow(int extra)
    {
        if (_stream is not null)
        {
            if (_pos > 0)
            {
                _stream.Write(_buf, 0, _pos);
                _pos = 0;
            }
            if (extra > _buf.Length)
                _buf = new byte[Math.Max(_buf.Length * 2, extra)];
        }
        else
        {
            int next = _buf.Length;
            while (next < _pos + extra) next = Math.Max(next * 2, _pos + extra);
            Array.Resize(ref _buf, next);
        }
    }

    public void Flush()
    {
        if (_stream is not null && _pos > 0)
        {
            _stream.Write(_buf, 0, _pos);
            _pos = 0;
        }
    }

    public void Dispose() => Flush();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteByte(byte b)
    {
        Ensure(1);
        _buf[_pos++] = b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteRaw(ReadOnlySpan<byte> bytes)
    {
        Ensure(bytes.Length);
        bytes.CopyTo(_buf.AsSpan(_pos));
        _pos += bytes.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteIndent()
    {
        int n = _indent;
        Ensure(n + 1);
        _buf[_pos++] = (byte)'\n';
        while (n > 0)
        {
            int chunk = Math.Min(n, Spaces.Length);
            Spaces[..chunk].CopyTo(_buf.AsSpan(_pos));
            _pos += chunk;
            n -= chunk;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BeforeValue()
    {
        if (_afterProperty)
        {
            _afterProperty = false;
            return;
        }
        if (_depth > 0)
        {
            ref bool comma = ref _needsComma[_depth - 1];
            if (comma) WriteByte((byte)',');
            comma = true;
            if (_pretty) WriteIndent();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteStartObject()
    {
        BeforeValue();
        WriteByte((byte)'{');
        if (_depth == _needsComma.Length)
            Array.Resize(ref _needsComma, _needsComma.Length * 2);
        _needsComma[_depth++] = false;
        _indent += 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteEndObject()
    {
        bool hadItems = _needsComma[--_depth];
        _indent -= 2;
        if (hadItems && _pretty) WriteIndent();
        WriteByte((byte)'}');
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteStartArray()
    {
        BeforeValue();
        WriteByte((byte)'[');
        if (_depth == _needsComma.Length)
            Array.Resize(ref _needsComma, _needsComma.Length * 2);
        _needsComma[_depth++] = false;
        _indent += 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteEndArray()
    {
        bool hadItems = _needsComma[--_depth];
        _indent -= 2;
        if (hadItems && _pretty) WriteIndent();
        WriteByte((byte)']');
    }

    /// <summary>Writes a known-safe ASCII property name (no quotes/backslashes/control chars).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteRawPropertyName(ReadOnlySpan<byte> name)
    {
        if (_depth > 0)
        {
            ref bool comma = ref _needsComma[_depth - 1];
            if (comma) WriteByte((byte)',');
            comma = true;
            if (_pretty) WriteIndent();
        }
        int len = name.Length;
        Ensure(len + 4);
        _buf[_pos++] = (byte)'"';
        name.CopyTo(_buf.AsSpan(_pos));
        _pos += len;
        _buf[_pos++] = (byte)'"';
        _buf[_pos++] = (byte)':';
        if (_pretty) _buf[_pos++] = (byte)' ';
        _afterProperty = true;
    }

    /// <summary>Writes a pre-quoted UTF-8 JSON string literal (already includes surrounding quotes and escapes).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WritePreQuotedStringValue(ReadOnlySpan<byte> quotedUtf8)
    {
        BeforeValue();
        WriteRaw(quotedUtf8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteRawPropertyAndPreQuotedValue(ReadOnlySpan<byte> propName, ReadOnlySpan<byte> quotedValue)
    {
        WriteRawPropertyName(propName);
        _afterProperty = false;
        WriteRaw(quotedValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBoolTrue(ReadOnlySpan<byte> propName)
    {
        WriteRawPropertyName(propName);
        _afterProperty = false;
        WriteRaw("true"u8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteEscapedStringValue(string s)
    {
        BeforeValue();
        WriteQuotedString(s);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteRawPropertyAndEscapedString(ReadOnlySpan<byte> propName, string value)
    {
        WriteRawPropertyName(propName);
        _afterProperty = false;
        WriteQuotedString(value);
    }

    public void WriteQuotedString(string s)
    {
        int len = s.Length;
        // Fast path: pure safe ASCII (no control chars, quotes, backslashes, or non-ASCII)
        Ensure(len + 2);
        int startPos = _pos;
        _buf[_pos++] = (byte)'"';
        for (int i = 0; i < len; i++)
        {
            char c = s[i];
            if (c < 0x20 || c >= 0x80 || c == '"' || c == '\\')
            {
                // Fall back from index i
                WriteEscapedRemainder(s, i);
                return;
            }
            _buf[_pos++] = (byte)c;
        }
        _buf[_pos++] = (byte)'"';
        _ = startPos;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteEscapedRemainder(string s, int startIdx)
    {
        ReadOnlySpan<byte> hex = "0123456789abcdef"u8;
        for (int i = startIdx; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 0x20)
            {
                switch (c)
                {
                    case '\n': WriteRaw("\\n"u8); break;
                    case '\r': WriteRaw("\\r"u8); break;
                    case '\t': WriteRaw("\\t"u8); break;
                    case '\b': WriteRaw("\\b"u8); break;
                    case '\f': WriteRaw("\\f"u8); break;
                    default:
                        Ensure(6);
                        _buf[_pos++] = (byte)'\\';
                        _buf[_pos++] = (byte)'u';
                        _buf[_pos++] = (byte)'0';
                        _buf[_pos++] = (byte)'0';
                        _buf[_pos++] = hex[(c >> 4) & 0xF];
                        _buf[_pos++] = hex[c & 0xF];
                        break;
                }
            }
            else if (c == '"') WriteRaw("\\\""u8);
            else if (c == '\\') WriteRaw("\\\\"u8);
            else if (c < 0x80) WriteByte((byte)c);
            else
            {
                // UTF-8 encode scalar / surrogate pair
                int start = i;
                int chars = 1;
                if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    i++;
                    chars = 2;
                }
                Ensure(4);
                _pos += Encoding.UTF8.GetBytes(s.AsSpan(start, chars), _buf.AsSpan(_pos));
            }
        }
        WriteByte((byte)'"');
    }

    public static byte[] EncodeQuotedUtf8(string s)
    {
        var w = new FastJsonWriter(pretty: false, initialCapacity: s.Length + 8);
        w.WriteQuotedString(s);
        return w.WrittenSpan.ToArray();
    }
}

/// <summary>Concrete Syntax Tree JSON serializer matching upstream slang --cst-json.</summary>
public sealed class CstSerializer(FastJsonWriter writer, CstJsonMode mode)
{
    public void SerializeTree(SyntaxNode root, SourceManager? sourceManager)
    {
        writer.WriteStartObject();
        writer.WriteRawPropertyAndPreQuotedValue("kind"u8, "\"SyntaxTree\""u8);
        writer.WriteRawPropertyName("root"u8);
        SerializeNode(root, sourceManager);
        writer.WriteEndObject();
    }

    public void SerializeNode(SyntaxNode node, SourceManager? sourceManager)
    {
        var visitor = new CstJsonVisitor(writer, mode, sourceManager);
        node.WriteCstJson(visitor);
    }

    public static void SerializeTreeToStream(Stream output, SyntaxNode root, SourceManager? sm, CstJsonMode mode, bool pretty)
    {
        using var w = new FastJsonWriter(output, pretty, bufferSize: 65536);
        new CstSerializer(w, mode).SerializeTree(root, sm);
    }

    public static string SerializeTreeToString(SyntaxNode root, SourceManager? sm, CstJsonMode mode, bool pretty)
    {
        int est = sm is { TotalSourceLength: > 0 } s
            ? Math.Min(64 * 1024 * 1024, Math.Max(4096, s.TotalSourceLength * (mode == CstJsonMode.Full ? 28 : 8)))
            : 4096;
        var w = new FastJsonWriter(pretty, est);
        new CstSerializer(w, mode).SerializeTree(root, sm);
        return Encoding.UTF8.GetString(w.WrittenSpan);
    }
}

public sealed class CstJsonVisitor
{
    private static readonly byte[]?[] s_syntaxKindQuoted = new byte[]?[600];
    private static readonly byte[]?[] s_tokenKindQuoted = new byte[]?[700];
    private static readonly byte[]?[] s_triviaKindQuoted = new byte[]?[16];
    private static readonly byte[]?[] s_fixedTokenTextQuoted = new byte[]?[700];
    private static readonly byte[] s_noFixedText = [];
    private static readonly byte[][] s_fastTriviaTextQuoted = InitFastTriviaTextQuoted();

    private static byte[] QuoteSimpleAscii(string s)
    {
        // Fast path for enum names & fixed token text (pure printable ASCII except rare backslash/quote)
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 0x20 || c >= 0x80 || c == '"' || c == '\\')
                return FastJsonWriter.EncodeQuotedUtf8(s);
        }
        var buf = new byte[s.Length + 2];
        buf[0] = (byte)'"';
        for (int i = 0; i < s.Length; i++)
            buf[i + 1] = (byte)s[i];
        buf[s.Length + 1] = (byte)'"';
        return buf;
    }

    private static byte[][] InitFastTriviaTextQuoted()
    {
        var arr = new byte[21][];
        for (int i = 1; i <= 16; i++)
        {
            var b = new byte[i + 2];
            b[0] = (byte)'"';
            b.AsSpan(1, i).Fill((byte)' ');
            b[i + 1] = (byte)'"';
            arr[i] = b;
        }
        arr[17] = "\"\\t\""u8.ToArray();
        arr[18] = "\"\\n\""u8.ToArray();
        arr[19] = "\"\\r\""u8.ToArray();
        arr[20] = "\"\\r\\n\""u8.ToArray();
        return arr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[] GetSyntaxKindQuoted(SyntaxKind kind)
    {
        int idx = (int)kind;
        return s_syntaxKindQuoted[idx] ?? InitSyntaxKindEntry(idx, kind);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] InitSyntaxKindEntry(int idx, SyntaxKind kind)
    {
        var enc = QuoteSimpleAscii(kind.AsString());
        s_syntaxKindQuoted[idx] = enc;
        return enc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[] GetTokenKindQuoted(TokenKind kind)
    {
        int idx = (int)kind;
        return s_tokenKindQuoted[idx] ?? InitTokenKindEntry(idx, kind);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] InitTokenKindEntry(int idx, TokenKind kind)
    {
        var enc = QuoteSimpleAscii(kind.AsString());
        s_tokenKindQuoted[idx] = enc;
        return enc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[] GetTriviaKindQuoted(TriviaKind kind)
    {
        int idx = (int)kind;
        return s_triviaKindQuoted[idx] ?? InitTriviaKindEntry(idx, kind);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] InitTriviaKindEntry(int idx, TriviaKind kind)
    {
        var enc = QuoteSimpleAscii(kind.AsString());
        s_triviaKindQuoted[idx] = enc;
        return enc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[]? GetFixedTokenTextQuoted(TokenKind kind)
    {
        int idx = (int)kind;
        var cached = s_fixedTokenTextQuoted[idx];
        if (cached is not null)
            return cached.Length > 0 ? cached : null;
        return InitFixedTokenTextEntry(idx, kind);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[]? InitFixedTokenTextEntry(int idx, TokenKind kind)
    {
        string? text = LexerFacts.GetFixedText(kind);
        if (text is null)
        {
            s_fixedTokenTextQuoted[idx] = s_noFixedText;
            return null;
        }
        var enc = QuoteSimpleAscii(text);
        s_fixedTokenTextQuoted[idx] = enc;
        return enc;
    }

    private readonly FastJsonWriter _writer;
    private readonly CstJsonMode _mode;
    private readonly SourceManager? _sourceManager;
    private readonly bool _hasExpansions;

    public CstJsonVisitor(FastJsonWriter writer, CstJsonMode mode, SourceManager? sourceManager)
    {
        _writer = writer;
        _mode = mode;
        _sourceManager = sourceManager;
        _hasExpansions = sourceManager is not null && sourceManager.HasExpansions;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void StartNode(SyntaxKind kind)
    {
        _writer.WriteStartObject();
        _writer.WriteRawPropertyAndPreQuotedValue("kind"u8, GetSyntaxKindQuoted(kind));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EndNode() => _writer.WriteEndObject();

    public void WriteInvalidNode(IReadOnlyList<SyntaxChild> children)
    {
        StartNode(SyntaxKind.Unknown);
        _writer.WriteRawPropertyName("children"u8);
        _writer.WriteStartArray();
        for (int i = 0; i < children.Count; i++)
        {
            switch (children[i])
            {
                case SyntaxNode n:
                    n.WriteCstJson(this);
                    break;
                case Token t when t.IsValid:
                    WriteTokenValue(t);
                    break;
            }
        }
        _writer.WriteEndArray();
        EndNode();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteToken(ReadOnlySpan<byte> name, Token token)
    {
        if (token.RawText.Length == 0)
        {
            if (_mode is CstJsonMode.SimpleTokens or CstJsonMode.NoTrivia)
                return;
            if (token.TriviaList.Length == 0)
                return;
        }
        _writer.WriteRawPropertyName(name);
        WriteTokenValue(token);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteNode(ReadOnlySpan<byte> name, SyntaxNode node)
    {
        _writer.WriteRawPropertyName(name);
        node.WriteCstJson(this);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteOptionalNode(ReadOnlySpan<byte> name, SyntaxNode? node)
    {
        if (node is null) return;
        _writer.WriteRawPropertyName(name);
        node.WriteCstJson(this);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteTokenList(ReadOnlySpan<byte> name, TokenList list)
    {
        if (list.IsEmpty) return;
        _writer.WriteRawPropertyName(name);
        _writer.WriteStartArray();
        var tokens = list.Tokens;
        for (int i = 0; i < tokens.Length; i++)
            WriteTokenValue(tokens[i]);
        _writer.WriteEndArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteSyntaxList<T>(ReadOnlySpan<byte> name, SyntaxList<T> list) where T : SyntaxNode
    {
        if (list.IsEmpty) return;
        _writer.WriteRawPropertyName(name);
        _writer.WriteStartArray();
        var items = list.Items;
        for (int i = 0; i < items.Length; i++)
            items[i].WriteCstJson(this);
        _writer.WriteEndArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteSeparatedSyntaxList<T>(ReadOnlySpan<byte> name, SeparatedSyntaxList<T> list) where T : SyntaxNode
    {
        if (list.IsEmpty) return;
        _writer.WriteRawPropertyName(name);
        _writer.WriteStartArray();
        var elements = list.Elements;
        for (int i = 0; i < elements.Length; i++)
        {
            switch (elements[i])
            {
                case T node: node.WriteCstJson(this); break;
                case Token tok: WriteTokenValue(tok); break;
            }
        }
        _writer.WriteEndArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsExpandedLoc(SourceLocation loc) =>
        _hasExpansions && _sourceManager!.IsPreprocessedLoc(loc);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ShouldWriteTrivia(Trivia t) =>
        _mode != CstJsonMode.NoWhitespace || t.Kind is not (TriviaKind.Whitespace or TriviaKind.EndOfLine);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteTrivia(Trivia trivia, bool expanded)
    {
        _writer.WriteStartObject();
        _writer.WriteRawPropertyAndPreQuotedValue("kind"u8, GetTriviaKindQuoted(trivia.Kind));

        if (expanded)
            _writer.WriteBoolTrue("fromExpansion"u8);

        byte fastId = trivia.FastTextId;
        if (fastId != 0)
        {
            _writer.WriteRawPropertyAndPreQuotedValue("text"u8, s_fastTriviaTextQuoted[fastId]);
        }
        else
        {
            switch (trivia.Payload)
            {
                case RawTextTrivia rt:
                    _writer.WriteRawPropertyAndEscapedString("text"u8, rt.Text);
                    break;
                case SyntaxTrivia sn:
                    _writer.WriteRawPropertyName("syntax"u8);
                    sn.Node.WriteCstJson(this);
                    break;
                case SkippedTokensTrivia st:
                    _writer.WriteRawPropertyName("tokens"u8);
                    _writer.WriteStartArray();
                    var toks = st.Tokens;
                    for (int i = 0; i < toks.Count; i++)
                        WriteTokenValue(toks[i]);
                    _writer.WriteEndArray();
                    break;
            }
        }
        _writer.WriteEndObject();
    }

    private void WriteTriviaList(Trivia[] trivia, bool parentExpanded)
    {
        if (!_hasExpansions)
        {
            for (int i = 0; i < trivia.Length; i++)
            {
                var t = trivia[i];
                if (ShouldWriteTrivia(t))
                    WriteTrivia(t, false);
            }
            return;
        }

        int groupStart = 0;
        for (int i = 0; i < trivia.Length; i++)
        {
            if (trivia[i].GetExplicitLocation() is SourceLocation loc)
            {
                bool expanded = IsExpandedLoc(loc);
                for (int j = groupStart; j <= i; j++)
                {
                    if (ShouldWriteTrivia(trivia[j]))
                        WriteTrivia(trivia[j], expanded);
                }
                groupStart = i + 1;
            }
        }
        for (int j = groupStart; j < trivia.Length; j++)
        {
            if (ShouldWriteTrivia(trivia[j]))
                WriteTrivia(trivia[j], parentExpanded);
        }
    }

    private void WriteTokenValue(Token token)
    {
        if (_mode == CstJsonMode.SimpleTokens)
        {
            if (!token.IsMissing && GetFixedTokenTextQuoted(token.Kind) is byte[] ft)
                _writer.WritePreQuotedStringValue(ft);
            else
                _writer.WriteEscapedStringValue(token.RawText);
            return;
        }

        _writer.WriteStartObject();
        _writer.WriteRawPropertyAndPreQuotedValue("kind"u8, GetTokenKindQuoted(token.Kind));
        if (!token.IsMissing && GetFixedTokenTextQuoted(token.Kind) is byte[] fixedEnc)
            _writer.WriteRawPropertyAndPreQuotedValue("text"u8, fixedEnc);
        else
            _writer.WriteRawPropertyAndEscapedString("text"u8, token.RawText);

        bool expanded = IsExpandedLoc(token.Location);
        if (expanded)
            _writer.WriteBoolTrue("fromExpansion"u8);

        var tr = token.TriviaList;
        if (tr.Length > 0)
        {
            switch (_mode)
            {
                case CstJsonMode.Full:
                    _writer.WriteRawPropertyName("trivia"u8);
                    _writer.WriteStartArray();
                    WriteTriviaList(tr, expanded);
                    _writer.WriteEndArray();
                    break;
                case CstJsonMode.NoWhitespace:
                    bool any = false;
                    for (int i = 0; i < tr.Length; i++)
                    {
                        if (ShouldWriteTrivia(tr[i])) { any = true; break; }
                    }
                    if (any)
                    {
                        _writer.WriteRawPropertyName("trivia"u8);
                        _writer.WriteStartArray();
                        WriteTriviaList(tr, expanded);
                        _writer.WriteEndArray();
                    }
                    break;
                case CstJsonMode.SimpleTrivia:
                    var sb = new StringBuilder();
                    for (int i = 0; i < tr.Length; i++)
                        sb.Append(tr[i].ToText());
                    _writer.WriteRawPropertyAndEscapedString("trivia"u8, sb.ToString());
                    break;
            }
        }

        _writer.WriteEndObject();
    }
}
