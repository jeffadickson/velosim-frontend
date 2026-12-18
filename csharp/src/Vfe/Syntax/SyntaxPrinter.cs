using System.Runtime.CompilerServices;
using System.Text;
using Vfe.Parsing;
using Vfe.Text;

namespace Vfe.Syntax;

/// <summary>Expansion-aware lossless Concrete Syntax Tree printer with pre-sized buffer and fast-path token checks.</summary>
public sealed class SyntaxPrinter
{
    private readonly SourceManager? _sourceManager;
    private readonly StringBuilder _sb;
    private readonly Action<Token>? _tokenObserver;
    private bool _checkExpansions;

    public bool IncludeTrivia { get; set; } = true;
    public bool IncludeMissing { get; set; } = false;
    public bool IncludeSkipped { get; set; } = true;
    public bool IncludeDirectives { get; set; } = true;
    public bool IncludeComments { get; set; } = true;
    public bool ExpandMacros { get; set; } = false;
    public bool ExpandIncludes { get; set; } = false;
    public bool SquashNewlines { get; set; } = false;

    public SyntaxPrinter(SourceManager? sourceManager = null, int initialCapacity = 0)
    {
        _sourceManager = sourceManager;
        int cap = initialCapacity > 0
            ? initialCapacity
            : sourceManager is { TotalSourceLength: > 0 } sm ? sm.TotalSourceLength : 256;
        _sb = new StringBuilder(cap);
    }

    internal SyntaxPrinter(Action<Token> tokenObserver)
    {
        _tokenObserver = tokenObserver;
        _sb = new StringBuilder(0);
    }

    public SyntaxPrinter Print(SyntaxNode node)
    {
        _checkExpansions = _sourceManager is not null
            && ((!ExpandMacros && _sourceManager.HasMacros) || (!ExpandIncludes && _sourceManager.HasIncludes));
        node.Print(this);
        return this;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ShouldPrintToken(Token token)
    {
        if (!_checkExpansions) return true;
        var loc = token.Location;
        if (!ExpandMacros && _sourceManager!.IsMacroLoc(loc)) return false;
        if (!ExpandIncludes && _sourceManager!.IsIncludedFileLoc(loc)) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PrintToken(Token token)
    {
        if (token.IsEmpty) return;
        if (_tokenObserver is not null)
        {
            _tokenObserver(token);
            return;
        }
        bool printTok = ShouldPrintToken(token);
        if (IncludeTrivia)
        {
            var tr = token.TriviaList;
            for (int i = 0; i < tr.Length; i++)
            {
                var t = tr[i];
                if (printTok || t.Kind is TriviaKind.Directive or TriviaKind.SkippedTokens or TriviaKind.SkippedSyntax or TriviaKind.DisabledText)
                    PrintTrivia(t);
            }
        }
        if (printTok && (!token.IsMissing || IncludeMissing))
            _sb.Append(token.RawText);
    }

    public void PrintTrivia(Trivia trivia)
    {
        switch (trivia.Kind)
        {
            case TriviaKind.LineComment or TriviaKind.BlockComment when !IncludeComments:
                return;
            case TriviaKind.Directive when !IncludeDirectives:
                return;
            case TriviaKind.SkippedTokens or TriviaKind.SkippedSyntax or TriviaKind.DisabledText when !IncludeSkipped:
                return;
            case TriviaKind.EndOfLine when SquashNewlines:
                _sb.Append(' ');
                return;
        }

        // Exhaustive switch over C# 15 union TriviaPayload!
        switch (trivia.Payload)
        {
            case RawTextTrivia rt:
                _sb.Append(rt.Text);
                break;
            case SkippedTokensTrivia st:
                var toks = st.Tokens;
                for (int i = 0; i < toks.Count; i++)
                    PrintToken(toks[i]);
                break;
            case SyntaxTrivia sn:
                sn.Node.Print(this);
                break;
        }
    }

    public override string ToString() => _sb.ToString();

    public static string PrintNode(SyntaxNode node, SourceManager? sm = null) =>
        new SyntaxPrinter(sm).Print(node).ToString();

    internal static void VisitTokens(SyntaxNode node, Action<Token> visitor) =>
        node.Print(new SyntaxPrinter(visitor));
}
