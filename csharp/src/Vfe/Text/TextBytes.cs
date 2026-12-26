using System.Text;

namespace Vfe.Text;

/// <summary>
/// The bytes of a text. SystemVerilog strings are bytes, so <c>"\xe9"</c> is one byte that isn't UTF-8 on its own.
/// Such a byte is kept in a .NET string as a lone low surrogate, U+DC00 plus the byte, and becomes the byte again here.
/// </summary>
internal static class TextBytes
{
    /// <summary>The character that stands for one byte.</summary>
    public static char Of(int value) => value < 0x80 ? (char)value : (char)(0xDC00 + value);

    public static int Count(ReadOnlySpan<char> text)
    {
        int single = NextByte(text), count = 0;
        while (single >= 0)
        {
            count += Encoding.UTF8.GetByteCount(text[..single]) + 1;
            text = text[(single + 1)..];
            single = NextByte(text);
        }
        return count + Encoding.UTF8.GetByteCount(text);
    }

    public static byte[] Get(ReadOnlySpan<char> text)
    {
        var bytes = new byte[Count(text)];
        Write(text, bytes);
        return bytes;
    }

    public static void Write(ReadOnlySpan<char> text, Span<byte> target)
    {
        for (int single = NextByte(text); single >= 0; single = NextByte(text))
        {
            int before = Encoding.UTF8.GetBytes(text[..single], target);
            target[before] = (byte)text[single];
            target = target[(before + 1)..];
            text = text[(single + 1)..];
        }
        Encoding.UTF8.GetBytes(text, target);
    }

    public static string Read(ReadOnlySpan<byte> bytes)
    {
        if (System.Text.Unicode.Utf8.IsValid(bytes)) return Encoding.UTF8.GetString(bytes);
        var text = new StringBuilder(bytes.Length);
        Span<char> pair = stackalloc char[2];
        while (bytes.Length > 0)
        {
            if (Rune.DecodeFromUtf8(bytes, out var rune, out int used) == System.Buffers.OperationStatus.Done)
            {
                text.Append(pair[..rune.EncodeToUtf16(pair)]);
                bytes = bytes[used..];
                continue;
            }
            text.Append(Of(bytes[0]));
            bytes = bytes[1..];
        }
        return text.ToString();
    }

    // The next character that stands for a byte: a low surrogate of that range without a high one before it.
    private static int NextByte(ReadOnlySpan<char> text)
    {
        for (int at = 0; at < text.Length; at++)
        {
            int next = text[at..].IndexOfAnyInRange('\uDC80', '\uDCFF');
            if (next < 0) return -1;
            at += next;
            if (at == 0 || !char.IsHighSurrogate(text[at - 1])) return at;
        }
        return -1;
    }
}
