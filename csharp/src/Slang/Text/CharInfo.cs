using System.Runtime.CompilerServices;

namespace Slang.Text;

/// <summary>Character classification utilities for SystemVerilog lexing backed by a 128-byte static lookup table.</summary>
public static class CharInfo
{
    private const byte F_ID = 1;
    private const byte F_HWS = 2;
    private const byte F_HEX = 4;

    // 128-byte ASCII table compiled directly into .rodata (zero static ctor overhead)
    private static ReadOnlySpan<byte> AsciiFlags =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, F_HWS, 0, F_HWS, F_HWS, 0, 0, 0, // 0x00..0x0F (\t=9, \v=11, \f=12)
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,             // 0x10..0x1F
        F_HWS, 0, 0, 0, F_ID, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,      // 0x20..0x2F (' '=0x20, '$'=0x24)
        F_ID | F_HEX, F_ID | F_HEX, F_ID | F_HEX, F_ID | F_HEX,     // '0'..'3'
        F_ID | F_HEX, F_ID | F_HEX, F_ID | F_HEX, F_ID | F_HEX,     // '4'..'7'
        F_ID | F_HEX, F_ID | F_HEX, 0, 0, 0, 0, 0, 0,               // '8'..'9'
        0, F_ID | F_HEX, F_ID | F_HEX, F_ID | F_HEX,                // '@', 'A'..'C'
        F_ID | F_HEX, F_ID | F_HEX, F_ID | F_HEX, F_ID,             // 'D'..'G'
        F_ID, F_ID, F_ID, F_ID, F_ID, F_ID, F_ID, F_ID,             // 'H'..'O'
        F_ID, F_ID, F_ID, F_ID, F_ID, F_ID, F_ID, F_ID,             // 'P'..'W'
        F_ID, F_ID, F_ID, 0, 0, 0, 0, F_ID,                         // 'X'..'Z', '_'=0x5F
        0, F_ID | F_HEX, F_ID | F_HEX, F_ID | F_HEX,                // '`', 'a'..'c'
        F_ID | F_HEX, F_ID | F_HEX, F_ID | F_HEX, F_ID,             // 'd'..'g'
        F_ID, F_ID, F_ID, F_ID, F_ID, F_ID, F_ID, F_ID,             // 'h'..'o'
        F_ID, F_ID, F_ID, F_ID, F_ID, F_ID, F_ID, F_ID,             // 'p'..'w'
        F_ID, F_ID, F_ID, 0, 0, 0, 0, 0,                            // 'x'..'z'
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAscii(char c) => c < 0x80;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsPrintable(char c) => (uint)(c - 0x20) <= (0x7E - 0x20);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAlpha(char c) => (uint)((c | 0x20) - 'a') <= ('z' - 'a');

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsDecimalDigit(char c) => (uint)(c - '0') <= 9;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsOctalDigit(char c) => (uint)(c - '0') <= 7;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsHexDigit(char c) => c < 128 && (AsciiFlags[c] & F_HEX) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsBinaryDigit(char c) => c is '0' or '1';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsLogicDigit(char c) => c is 'x' or 'X' or 'z' or 'Z' or '?';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAlphanumeric(char c) => IsAlpha(c) || IsDecimalDigit(c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsHorizontalWhitespace(char c) => c < 128 && (AsciiFlags[c] & F_HWS) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNewline(char c) => c is '\n' or '\r';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsWhitespace(char c) => IsHorizontalWhitespace(c) || IsNewline(c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsIdentifierStart(char c) => IsAlpha(c) || c == '_';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsIdentifierChar(char c) => c < 128 && (AsciiFlags[c] & F_ID) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsValidEscapedIdChar(char c) => (uint)(c - 0x21) <= (0x7E - 0x21);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetDigitValue(char c) => c - '0';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetHexDigitValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => 0,
    };
}
