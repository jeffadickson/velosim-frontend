using System.Runtime.CompilerServices;
using Vfe.Diagnostics;
using Vfe.Text;

namespace Vfe.Parsing;

/// <summary>Base recursive-descent parser infrastructure using a zero-shift power-of-2 token ring buffer.</summary>
public sealed class ParserBase(Preprocessor preprocessor, int maxDepth = 1024, int maxTreeHeight = 8192)
{
    private Token[] _buffer = new Token[32];
    private bool[] _inCellDefine = new bool[32];
    private int _head;
    private int _count;
    private int _mask = 31;
    private readonly List<Token> _skippedTrivia = [];
    private int _depth;
    private int _treeHeight;
    private bool _abandoned;
    private SourceLocation _abandonedAt;

    public Preprocessor Preprocessor => preprocessor;
    public DiagnosticCollection Diagnostics => preprocessor.Diagnostics;
    public long ConsumedCount { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EnterRecursion()
    {
        if (++_depth > maxDepth)
        {
            // The caller backs out without LeaveRecursion, so give the level back here.
            _depth--;
            Abandon();
            return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void LeaveRecursion() => _depth = Math.Max(0, _depth - 1);

    // A left-associative chain such as `a | b | c` parses in a loop, so the recursion limit above
    // never sees it, yet each operator makes the tree one level taller for everything that walks it.
    // BeginTree/GrowTree/EndTree track that height; every parse loop that wraps its own result uses them.

    /// <summary>Starts measuring one subtree. Pass the result to <see cref="EndTree"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int BeginTree()
    {
        int outer = _treeHeight;
        _treeHeight = 0;
        return outer;
    }

    /// <summary>Accounts for one more wrapping node. On false the caller must drop the subtree built so far.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool GrowTree()
    {
        if (++_treeHeight <= maxTreeHeight) return true;
        _treeHeight = 0;
        Abandon();
        return false;
    }

    // Input past a depth limit cannot be parsed in step with what enclosed it, and every enclosing
    // level would add its own error. Report the limit once and end the token stream there.
    private void Abandon()
    {
        if (_abandoned) return;
        _abandonedAt = Peek().Location;
        AddDiag(DiagCode.ParseTreeTooDeep, _abandonedAt);
        _abandoned = true;
        _head = _count = 0;
        _skippedTrivia.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EndTree(int outer) => _treeHeight = Math.Max(outer, _treeHeight + 1);

    public void AddDiag(DiagCode code, SourceLocation loc)
    {
        if (!_abandoned) preprocessor.Diagnostics.Add(code, loc);
    }

    public void AddDiagArg(DiagCode code, SourceLocation loc, DiagArg arg)
    {
        if (!_abandoned) preprocessor.Diagnostics.Add(code, loc).AddArg(arg);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureBuffered(int offset)
    {
        if (_count > offset)
            return;
        FillBuffer(offset);
    }

    private void FillBuffer(int offset)
    {
        int needed = offset + 1;
        if (needed > _buffer.Length)
            Grow(needed);

        while (_count < needed)
        {
            int slot = (_head + _count) & _mask;
            _buffer[slot] = _abandoned
                ? new Token(TokenKind.EndOfFile, string.Empty, _abandonedAt, Array.Empty<Trivia>())
                : preprocessor.Next();
            _inCellDefine[slot] = preprocessor.InCellDefine;
            _count++;
        }
    }

    private void Grow(int minCapacity)
    {
        int newCap = _buffer.Length * 2;
        while (newCap < minCapacity) newCap *= 2;
        var next = new Token[newCap];
        var nextCell = new bool[newCap];
        for (int i = 0; i < _count; i++)
        {
            int idx = (_head + i) & _mask;
            next[i] = _buffer[idx];
            nextCell[i] = _inCellDefine[idx];
        }
        _buffer = next;
        _inCellDefine = nextCell;
        _head = 0;
        _mask = newCap - 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Token Peek()
    {
        if (_count == 0) FillBuffer(0);
        return _buffer[_head];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool PeekInCellDefine()
    {
        if (_count == 0) FillBuffer(0);
        return _inCellDefine[_head];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Token PeekAt(int offset)
    {
        if (_count <= offset) FillBuffer(offset);
        return _buffer[(_head + offset) & _mask];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TokenKind PeekKind() => Peek().Kind;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TokenKind PeekKindAt(int offset) => PeekAt(offset).Kind;

    public bool IsAtEnd
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Peek().Kind == TokenKind.EndOfFile;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Token Consume()
    {
        if (_count == 0) FillBuffer(0);
        var tok = _buffer[_head];
        _head = (_head + 1) & _mask;
        _count--;
        ConsumedCount++;
        if (_skippedTrivia.Count == 0)
            return tok;
        return AttachSkippedTrivia(tok);
    }

    private Token AttachSkippedTrivia(Token tok)
    {
        var orig = tok.TriviaList;
        var tr = new Trivia[orig.Length + 1];
        tr[0] = Trivia.FromSkippedTokens([.. _skippedTrivia]);
        Array.Copy(orig, 0, tr, 1, orig.Length);
        _skippedTrivia.Clear();
        return tok.WithTrivia(tr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Token? ConsumeIf(TokenKind kind) => PeekKind() == kind ? Consume() : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Token ConsumeIfOrEmpty(TokenKind kind) => PeekKind() == kind ? Consume() : Token.Empty;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Token Expect(TokenKind kind)
    {
        if (PeekKind() == kind) return Consume();
        return ExpectSlow(kind);
    }

    private Token ExpectSlow(TokenKind kind)
    {
        var loc = Peek().Location;
        string expected = LexerFacts.GetTokenKindText(kind);
        if (expected.Length > 0)
            AddDiagArg(DiagCode.ExpectedToken, loc, expected);
        else if (kind == TokenKind.Identifier)
            AddDiag(DiagCode.ExpectedIdentifier, loc);
        else
            AddDiagArg(DiagCode.ExpectedToken, loc, kind.AsString());
        return Token.Missing(kind, loc);
    }

    public void SkipToken()
    {
        if (PeekKind() == TokenKind.EndOfFile) return;
        if (_count == 0) FillBuffer(0);
        _skippedTrivia.Add(_buffer[_head]);
        _head = (_head + 1) & _mask;
        _count--;
        ConsumedCount++;
    }

    public void SplitAndPushTrailing(Token tok, int offset)
    {
        bool wasInCell = _count > 0 && _inCellDefine[_head];
        List<Token> trailing = [];
        Lexer.SplitTokens(preprocessor.Options.LexerOptions, preprocessor.CurrentKeywordVersion, tok, offset, preprocessor.Diagnostics, trailing);
        if (trailing.Count == 0) return;

        int total = _count + trailing.Count;
        if (total > _buffer.Length) Grow(total);
        // Push trailing tokens at the front in reverse order
        for (int i = trailing.Count - 1; i >= 0; i--)
        {
            _head = (_head - 1) & _mask;
            _buffer[_head] = trailing[i];
            _inCellDefine[_head] = wasInCell;
            _count++;
        }
    }

    public Token ConsumeEof()
    {
        while (PeekKind() != TokenKind.EndOfFile) SkipToken();
        return Consume();
    }
}
