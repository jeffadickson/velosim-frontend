using System.Runtime.CompilerServices;
using System.Text;
using Vfe.Numeric;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Parsing;

public enum LiteralBase : byte
{
    Binary = 0,
    Octal = 1,
    Decimal = 2,
    Hex = 3,
}

public readonly record struct NumericTokenFlags(
    LiteralBase? Base = null,
    bool IsSigned = false,
    TimeUnit? Unit = null,
    bool OutOfRange = false);

public sealed record NoTokenValue
{
    public static readonly NoTokenValue Instance = new();
}

public sealed record TextTokenValue(string Text);

public sealed record IntTokenValue(SVInt Value)
{
    private static readonly IntTokenValue[] s_small = InitSmall();

    private static IntTokenValue[] InitSmall()
    {
        var arr = new IntTokenValue[256];
        for (int i = 0; i < arr.Length; i++)
            arr[i] = new IntTokenValue(SVInt.FromUInt64(32, (ulong)i, isSigned: true));
        return arr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static IntTokenValue FromDecimalSpan(ReadOnlySpan<char> span)
    {
        if (span.Length == 1)
        {
            uint d = (uint)(span[0] - '0');
            if (d <= 9) return s_small[d];
        }
        else if (span.Length == 2)
        {
            uint d0 = (uint)(span[0] - '0');
            uint d1 = (uint)(span[1] - '0');
            if (d0 <= 9 && d1 <= 9) return s_small[d0 * 10 + d1];
        }
        else if (span.Length == 3)
        {
            uint d0 = (uint)(span[0] - '0');
            uint d1 = (uint)(span[1] - '0');
            uint d2 = (uint)(span[2] - '0');
            if (d0 <= 9 && d1 <= 9 && d2 <= 9)
            {
                uint v = d0 * 100 + d1 * 10 + d2;
                if (v < 256) return s_small[v];
            }
        }
        return new IntTokenValue(NumberParser.ParseSimpleDecimal(span));
    }
}

public sealed record RealTokenValue(double Value);

public sealed record BitTokenValue(Logic Bit)
{
    public static readonly BitTokenValue Zero = new(Logic.Zero);
    public static readonly BitTokenValue One = new(Logic.One);
    public static readonly BitTokenValue X = new(Logic.X);
    public static readonly BitTokenValue Z = new(Logic.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BitTokenValue Get(Logic bit) => bit switch
    {
        Logic.Zero => Zero,
        Logic.One => One,
        Logic.X => X,
        _ => Z,
    };
}

public sealed record BaseTokenValue(LiteralBase Base, bool IsSigned)
{
    private static readonly BaseTokenValue[] s_cache =
    [
        new(LiteralBase.Binary, false),
        new(LiteralBase.Octal, false),
        new(LiteralBase.Decimal, false),
        new(LiteralBase.Hex, false),
        new(LiteralBase.Binary, true),
        new(LiteralBase.Octal, true),
        new(LiteralBase.Decimal, true),
        new(LiteralBase.Hex, true),
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BaseTokenValue Get(LiteralBase b, bool isSigned) => s_cache[(int)b + (isSigned ? 4 : 0)];
}

public sealed record TimeTokenValue(double Value, TimeUnit Unit);
public sealed record SystemNameTokenValue(KnownSystemName Name);
public sealed record DirectiveTokenValue(SyntaxKind DirectiveKind);

/// <summary>C# 15 union for literal and semantic values attached to a Token.</summary>
public union TokenValue(
    NoTokenValue,
    TextTokenValue,
    IntTokenValue,
    RealTokenValue,
    BitTokenValue,
    BaseTokenValue,
    TimeTokenValue,
    SystemNameTokenValue,
    DirectiveTokenValue);

public sealed record RawTextTrivia(string Text);
public sealed record SkippedTokensTrivia(IReadOnlyList<Token> Tokens);
public sealed record SyntaxTrivia(SyntaxNode Node);

/// <summary>C# 15 union representing the payload of a leading Trivia element.</summary>
public union TriviaPayload(RawTextTrivia, SkippedTokensTrivia, SyntaxTrivia);

public sealed class Trivia
{
    private static readonly Trivia[] s_spaces = InitSpaces();
    private static readonly Trivia s_tab = new(TriviaKind.Whitespace, new RawTextTrivia("\t"), null, fastTextId: 17);
    private static readonly Trivia s_lf = new(TriviaKind.EndOfLine, new RawTextTrivia("\n"), null, fastTextId: 18);
    private static readonly Trivia s_cr = new(TriviaKind.EndOfLine, new RawTextTrivia("\r"), null, fastTextId: 19);
    private static readonly Trivia s_crlf = new(TriviaKind.EndOfLine, new RawTextTrivia("\r\n"), null, fastTextId: 20);

    internal static readonly Trivia[] EmptyArray = [];
    private static readonly Trivia[][] s_singleSpaceArrays = InitSingleSpaceArrays();
    private static readonly Trivia[] s_singleLfArray = [s_lf];
    private static readonly Trivia[] s_singleCrLfArray = [s_crlf];
    private static readonly Trivia[][] s_lfSpaceArrays = InitLfSpaceArrays();

    private static Trivia[] InitSpaces()
    {
        var arr = new Trivia[17];
        for (int i = 1; i <= 16; i++)
            arr[i] = new Trivia(TriviaKind.Whitespace, new RawTextTrivia(new string(' ', i)), null, fastTextId: (byte)i);
        return arr;
    }

    private static Trivia[][] InitSingleSpaceArrays()
    {
        var arr = new Trivia[17][];
        for (int i = 1; i <= 16; i++)
            arr[i] = [s_spaces[i]];
        return arr;
    }

    private static Trivia[][] InitLfSpaceArrays()
    {
        var arr = new Trivia[17][];
        for (int i = 1; i <= 16; i++)
            arr[i] = [s_lf, s_spaces[i]];
        return arr;
    }

    public TriviaKind Kind { get; }
    public TriviaPayload Payload { get; }
    public SourceLocation? ExplicitLocation { get; }

    /// <summary>1..16 = N spaces, 17 = \t, 18 = \n, 19 = \r, 20 = \r\n, 0 = other.</summary>
    internal byte FastTextId { get; }

    private Trivia(TriviaKind kind, TriviaPayload payload, SourceLocation? explicitLocation = null, byte fastTextId = 0)
    {
        Kind = kind;
        Payload = payload;
        ExplicitLocation = explicitLocation;
        FastTextId = fastTextId;
    }

    public static Trivia FromText(TriviaKind kind, string text) => new(kind, new RawTextTrivia(text));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Trivia FromWhitespace(string source, int start, int length)
    {
        if (length == 1)
        {
            char c = source[start];
            if (c == ' ') return s_spaces[1];
            if (c == '\t') return s_tab;
        }
        else if (length <= 16)
        {
            bool allSpaces = true;
            for (int i = 0; i < length; i++)
            {
                if (source[start + i] != ' ') { allSpaces = false; break; }
            }
            if (allSpaces) return s_spaces[length];
        }
        return new Trivia(TriviaKind.Whitespace, new RawTextTrivia(source.Substring(start, length)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Trivia FromNewline(bool isCr, bool hasLf) => (isCr, hasLf) switch
    {
        (false, true) => s_lf,
        (true, true) => s_crlf,
        _ => s_cr,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Trivia[] MakeArray(List<Trivia> buf)
    {
        int count = buf.Count;
        if (count == 0) return EmptyArray;
        if (count == 1)
        {
            var t0 = buf[0];
            byte id = t0.FastTextId;
            if (id >= 1 && id <= 16) return s_singleSpaceArrays[id];
            if (id == 18) return s_singleLfArray;
            if (id == 20) return s_singleCrLfArray;
            return [t0];
        }
        if (count == 2)
        {
            var t0 = buf[0];
            var t1 = buf[1];
            if (t0.FastTextId == 18 && t1.FastTextId >= 1 && t1.FastTextId <= 16)
                return s_lfSpaceArrays[t1.FastTextId];
            return [t0, t1];
        }
        var arr = new Trivia[count];
        buf.CopyTo(arr);
        return arr;
    }

    public static Trivia FromSkippedTokens(IReadOnlyList<Token> tokens) => new(TriviaKind.SkippedTokens, new SkippedTokensTrivia(tokens));
    public static Trivia FromDirective(SyntaxNode node) => new(TriviaKind.Directive, new SyntaxTrivia(node));
    public static Trivia FromSkippedSyntax(SyntaxNode node) => new(TriviaKind.SkippedSyntax, new SyntaxTrivia(node));

    public Trivia WithLocation(SourceLocation loc) =>
        Payload is RawTextTrivia ? new Trivia(Kind, Payload, loc, FastTextId) : this;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SourceLocation? GetExplicitLocation() => Payload switch
    {
        RawTextTrivia => ExplicitLocation,
        SkippedTokensTrivia st => st.Tokens.Count > 0 ? st.Tokens[0].Location : null,
        SyntaxTrivia sn => sn.Node.FirstToken()?.Location,
    };

    public string RawText => Payload is RawTextTrivia rt ? rt.Text : "";
    public SyntaxNode? Syntax => Payload is SyntaxTrivia sn ? sn.Node : null;
    public IReadOnlyList<Token> SkippedTokens => Payload is SkippedTokensTrivia st ? st.Tokens : [];

    public string ToText() => Payload switch
    {
        RawTextTrivia rt => rt.Text,
        SkippedTokensTrivia st => string.Concat(st.Tokens.Select(static t => t.ToFullString())),
        SyntaxTrivia sn => SyntaxPrinter.PrintNode(sn.Node),
    };
}

/// <summary>A lossless lexical token in the SystemVerilog Concrete Syntax Tree.</summary>
public sealed class Token
{
    public static readonly Token Empty = new(TokenKind.Unknown, "", SourceLocation.NoLocation, Trivia.EmptyArray, false, NoTokenValue.Instance, default);

    public TokenKind Kind { get; }
    public string RawText { get; }
    public SourceLocation Location { get; }
    public Trivia[] TriviaList { get; }
    public bool IsMissing { get; }
    public TokenValue Value { get; }
    public NumericTokenFlags NumericFlags { get; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Token(
        TokenKind kind,
        string rawText,
        SourceLocation location,
        Trivia[] trivia,
        bool isMissing = false,
        TokenValue? value = null,
        NumericTokenFlags numericFlags = default)
    {
        Kind = kind;
        RawText = rawText;
        Location = location;
        TriviaList = trivia;
        IsMissing = isMissing;
        Value = value ?? NoTokenValue.Instance;
        NumericFlags = numericFlags;
    }

    public Token(
        TokenKind kind,
        string rawText,
        SourceLocation location,
        IReadOnlyList<Trivia> trivia,
        bool isMissing = false,
        TokenValue? value = null,
        NumericTokenFlags numericFlags = default)
        : this(kind, rawText, location, trivia as Trivia[] ?? [.. trivia], isMissing, value, numericFlags)
    {
    }

    public static Token Missing(TokenKind kind, SourceLocation location) =>
        new(kind, "", location, Trivia.EmptyArray, isMissing: true);

    public Token WithValue(TokenValue value) =>
        new(Kind, RawText, Location, TriviaList, IsMissing, value, NumericFlags);

    public Token WithNumericFlags(NumericTokenFlags flags) =>
        new(Kind, RawText, Location, TriviaList, IsMissing, Value, flags);

    public Token WithTrivia(Trivia[] trivia) =>
        new(Kind, RawText, Location, trivia, IsMissing, Value, NumericFlags);

    public Token WithTrivia(IReadOnlyList<Trivia> trivia) =>
        new(Kind, RawText, Location, trivia as Trivia[] ?? [.. trivia], IsMissing, Value, NumericFlags);

    public Token WithLocation(SourceLocation location) =>
        new(Kind, RawText, location, TriviaList, IsMissing, Value, NumericFlags);

    internal Token WithLocationAndTrivia(SourceLocation location, Trivia[] trivia) =>
        new(Kind, RawText, location, trivia, IsMissing, Value, NumericFlags);

    public bool IsEmpty => Kind == TokenKind.Unknown && RawText.Length == 0 && TriviaList.Length == 0;
    public bool IsValid => !IsEmpty;

    public string ValueText => Value is TextTokenValue tv ? tv.Text : RawText;
    public SVInt? IntValue => Value is IntTokenValue iv ? iv.Value : null;
    public double? RealValue => Value switch
    {
        RealTokenValue rv => rv.Value,
        TimeTokenValue tv => tv.Value,
        _ => null,
    };
    public Logic? BitValue => Value is BitTokenValue bv ? bv.Bit : null;
    public SyntaxKind DirectiveKind => Value is DirectiveTokenValue dv ? dv.DirectiveKind : SyntaxKind.Unknown;

    public SourceRange Range => new(Location, Location.Add(RawText.Length));

    public bool IsOnSameLine
    {
        get
        {
            var tr = TriviaList;
            for (int i = 0; i < tr.Length; i++)
            {
                if (tr[i].Kind == TriviaKind.EndOfLine)
                    return false;
            }
            return true;
        }
    }

    public string ToFullString()
    {
        var sb = new StringBuilder(RawText.Length + TriviaList.Length * 4);
        var tr = TriviaList;
        for (int i = 0; i < tr.Length; i++)
            sb.Append(tr[i].ToText());
        if (!IsMissing)
            sb.Append(RawText);
        return sb.ToString();
    }
}
