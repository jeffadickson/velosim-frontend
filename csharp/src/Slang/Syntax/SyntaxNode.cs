using System.Collections;
using System.Runtime.CompilerServices;
using Slang.Parsing;
using Slang.Text;

namespace Slang.Syntax;

/// <summary>C# 15 union representing either a child SyntaxNode or a Token.</summary>
public union SyntaxChild(SyntaxNode, Token);

/// <summary>C# 15 generic union representing an element of a SeparatedSyntaxList&lt;T&gt;.</summary>
public union SyntaxElement<T>(T, Token) where T : SyntaxNode;

/// <summary>Base of the C# 15 closed Concrete Syntax Tree hierarchy.</summary>
public closed class SyntaxNode
{
    public SyntaxKind Kind { get; }

    protected SyntaxNode(SyntaxKind kind) => Kind = kind;

    public abstract void WriteCstJson(CstJsonVisitor visitor);
    public abstract void Print(SyntaxPrinter printer);
    public abstract Token? FirstToken();
    public abstract Token? LastToken();

    public SourceRange SourceRange =>
        (FirstToken(), LastToken()) is (Token first, Token last)
            ? new SourceRange(first.Location, last.Range.End)
            : SourceRange.NoLocation;

    public string ToSourceString() => SyntaxPrinter.PrintNode(this);
}

public sealed class InvalidSyntaxNode(IReadOnlyList<SyntaxChild> children) : SyntaxNode(SyntaxKind.Unknown)
{
    public IReadOnlyList<SyntaxChild> Children { get; } = children;

    public override void WriteCstJson(CstJsonVisitor visitor) => visitor.WriteInvalidNode(Children);

    public override void Print(SyntaxPrinter printer)
    {
        for (int i = 0; i < Children.Count; i++)
        {
            switch (Children[i])
            {
                case SyntaxNode n: n.Print(printer); break;
                case Token t: printer.PrintToken(t); break;
            }
        }
    }

    public override Token? FirstToken()
    {
        for (int i = 0; i < Children.Count; i++)
        {
            Token? t = Children[i] switch
            {
                SyntaxNode n => n.FirstToken(),
                Token tok => tok.IsEmpty ? null : tok,
            };
            if (t is not null) return t;
        }
        return null;
    }

    public override Token? LastToken()
    {
        for (int i = Children.Count - 1; i >= 0; i--)
        {
            Token? t = Children[i] switch
            {
                SyntaxNode n => n.LastToken(),
                Token tok => tok.IsEmpty ? null : tok,
            };
            if (t is not null) return t;
        }
        return null;
    }
}

/// <summary>Zero-wrapper value-type list of tokens backed by a concrete Token[] array.</summary>
public readonly struct TokenList
{
    public static readonly TokenList Empty = new([]);
    private readonly Token[]? _tokens;

    public Token[] Tokens => _tokens ?? [];

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TokenList(Token[] tokens) => _tokens = tokens.Length == 0 ? null : tokens;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TokenList(IReadOnlyList<Token> tokens) =>
        _tokens = tokens.Count == 0 ? null : tokens as Token[] ?? [.. tokens];

    public int Count => _tokens?.Length ?? 0;
    public bool IsEmpty => _tokens is null || _tokens.Length == 0;
}

/// <summary>Zero-wrapper value-type CST list backed by a concrete T[] array.</summary>
public readonly struct SyntaxList<T> where T : SyntaxNode
{
    public static readonly SyntaxList<T> Empty = new([]);
    private readonly T[]? _items;

    public T[] Items => _items ?? [];

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SyntaxList(T[] items) => _items = items.Length == 0 ? null : items;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SyntaxList(IReadOnlyList<T> items) =>
        _items = items.Count == 0 ? null : items as T[] ?? [.. items];

    public int Count => _items?.Length ?? 0;
    public bool IsEmpty => _items is null || _items.Length == 0;
}

/// <summary>Zero-wrapper value-type separated CST list backed by a concrete SyntaxElement&lt;T&gt;[] array.</summary>
public readonly struct SeparatedSyntaxList<T> where T : SyntaxNode
{
    public static readonly SeparatedSyntaxList<T> Empty = new([]);
    private readonly SyntaxElement<T>[]? _elements;

    public SyntaxElement<T>[] Elements => _elements ?? [];

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SeparatedSyntaxList(SyntaxElement<T>[] elements) => _elements = elements.Length == 0 ? null : elements;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SeparatedSyntaxList(IReadOnlyList<SyntaxElement<T>> elements) =>
        _elements = elements.Count == 0 ? null : elements as SyntaxElement<T>[] ?? [.. elements];

    public int Count => _elements?.Length ?? 0;
    public bool IsEmpty => _elements is null || _elements.Length == 0;

    public T? FirstNode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var elems = _elements;
            if (elems is null) return null;
            for (int i = 0; i < elems.Length; i++)
            {
                if (elems[i] is T node)
                    return node;
            }
            return null;
        }
    }

    public NodeCollection Nodes
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_elements);
    }

    public readonly struct NodeCollection(SyntaxElement<T>[]? elements) : IEnumerable<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NodeEnumerator GetEnumerator() => new(elements);

        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public struct NodeEnumerator(SyntaxElement<T>[]? elements) : IEnumerator<T>
    {
        private int _index = -1;
        private T? _current;

        public readonly T Current => _current!;
        readonly object IEnumerator.Current => _current!;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            var elems = elements;
            if (elems is null) return false;
            int idx = _index + 1;
            while ((uint)idx < (uint)elems.Length)
            {
                if (elems[idx] is T node)
                {
                    _index = idx;
                    _current = node;
                    return true;
                }
                idx++;
            }
            _index = elems.Length;
            _current = null;
            return false;
        }

        public void Reset()
        {
            _index = -1;
            _current = null;
        }

        public readonly void Dispose() { }
    }

    public void Print(SyntaxPrinter printer)
    {
        var elems = _elements;
        if (elems is null) return;
        for (int i = 0; i < elems.Length; i++)
        {
            switch (elems[i])
            {
                case T node: node.Print(printer); break;
                case Token tok: printer.PrintToken(tok); break;
            }
        }
    }

    public Token? FirstToken()
    {
        var elems = _elements;
        if (elems is null) return null;
        for (int i = 0; i < elems.Length; i++)
        {
            Token? t = elems[i] switch
            {
                T node => node.FirstToken(),
                Token tok => tok.IsEmpty ? null : tok,
            };
            if (t is not null) return t;
        }
        return null;
    }

    public Token? LastToken()
    {
        var elems = _elements;
        if (elems is null) return null;
        for (int i = elems.Length - 1; i >= 0; i--)
        {
            Token? t = elems[i] switch
            {
                T node => node.LastToken(),
                Token tok => tok.IsEmpty ? null : tok,
            };
            if (t is not null) return t;
        }
        return null;
    }
}

/// <summary>C# 15 extension indexers for CST list types.</summary>
public static class SyntaxListExtensions
{
    extension<T>(SyntaxList<T> list) where T : SyntaxNode
    {
        public T this[Index index] => list.Items[index];
    }

    extension<T>(SeparatedSyntaxList<T> list) where T : SyntaxNode
    {
        public SyntaxElement<T> this[Index index] => list.Elements[index];
    }

    extension(TokenList list)
    {
        public Token this[Index index] => list.Tokens[index];
    }
}
