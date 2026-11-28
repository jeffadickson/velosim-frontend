namespace Slang.Text;

/// <summary>Identifies a source buffer (loaded file, in-memory text, or macro expansion).</summary>
public readonly record struct BufferID(uint Id) : IComparable<BufferID>
{
    public static readonly BufferID Invalid = new(0);
    public static readonly BufferID Placeholder = new(uint.MaxValue);

    public bool Valid => Id != 0;

    public int CompareTo(BufferID other) => Id.CompareTo(other.Id);
}

/// <summary>Represents a character offset inside a source or macro expansion buffer.</summary>
public readonly record struct SourceLocation(BufferID Buffer, int Offset) : IComparable<SourceLocation>
{
    public static readonly SourceLocation NoLocation = new(BufferID.Invalid, 0);

    public bool Valid => Buffer.Valid;

    public SourceLocation Add(int delta) => new(Buffer, Offset + delta);
    public SourceLocation Sub(int delta) => new(Buffer, Math.Max(0, Offset - delta));

    public int CompareTo(SourceLocation other)
    {
        int cmp = Buffer.CompareTo(other.Buffer);
        return cmp != 0 ? cmp : Offset.CompareTo(other.Offset);
    }

    public override string ToString() => $"buf({Buffer.Id}):{Offset}";
}

/// <summary>A half-open [Start, End) range in source text.</summary>
public readonly record struct SourceRange(SourceLocation Start, SourceLocation End)
{
    public static readonly SourceRange NoLocation = new(SourceLocation.NoLocation, SourceLocation.NoLocation);
}
