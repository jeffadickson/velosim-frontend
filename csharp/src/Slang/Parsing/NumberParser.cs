using System.Numerics;
using System.Text;
using Slang.Diagnostics;
using Slang.Numeric;
using Slang.Text;

namespace Slang.Parsing;

/// <summary>SystemVerilog sized/unsized 4-state integer vector literal parser.</summary>
public sealed class NumberParser(DiagnosticCollection diagnostics)
{
    private readonly record struct Digit(byte Val, bool IsX, bool IsZ);

    private LiteralBase _base = LiteralBase.Decimal;
    private bool _isSigned;
    private uint _sizeBits;
    private bool _hasUnknown;
    private bool _hasDecimalDigits;
    private bool _valid = true;
    private readonly List<Digit> _digits = [];
    private readonly StringBuilder _text = new();
    private SVInt? _decimalValue;

    public static SVInt ParseSimpleDecimal(ReadOnlySpan<char> digitsStr)
    {
        // Fast zero-allocation path for values fitting in ulong (<= 19 decimal digits)
        ulong acc = 0;
        int count = 0;
        bool overflow = false;
        for (int i = 0; i < digitsStr.Length; i++)
        {
            char c = digitsStr[i];
            if (c == '_' || c < '0' || c > '9') continue;
            uint d = (uint)(c - '0');
            if (count < 19)
            {
                acc = acc * 10UL + d;
                count++;
            }
            else
            {
                overflow = true;
                break;
            }
        }
        if (!overflow)
        {
            if (count == 0)
                return SVInt.FromUInt64(32, 0, isSigned: true);
            uint used = acc == 0 ? 1u : (uint)(64 - BitOperations.LeadingZeroCount(acc));
            return SVInt.FromUInt64(Math.Max(32u, used), acc, isSigned: true);
        }

        List<ulong> words = [with(capacity: 4), 0UL];
        for (int i = 0; i < digitsStr.Length; i++)
        {
            char c = digitsStr[i];
            if (c == '_' || !CharInfo.IsDecimalDigit(c)) continue;
            UInt128 carry = (uint)(c - '0');
            for (int w = 0; w < words.Count; w++)
            {
                UInt128 prod = (UInt128)words[w] * 10 + carry;
                words[w] = (ulong)prod;
                carry = prod >> 64;
            }
            if (carry != 0)
                words.Add((ulong)carry);
        }

        int highest = words.Count - 1;
        while (highest > 0 && words[highest] == 0) highest--;
        ulong top = words[highest];
        uint usedBits = top == 0 ? 1u : (uint)highest * 64u + (uint)(64 - BitOperations.LeadingZeroCount(top));
        uint bw = Math.Min(SVInt.MaxBits, Math.Max(32u, usedBits));
        return SVInt.FromWords(bw, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(words), [], isSigned: true);
    }

    public void StartVector(Token baseToken, Token? sizeToken)
    {
        _hasUnknown = false;
        _hasDecimalDigits = false;
        _valid = true;
        _digits.Clear();
        _text.Clear();
        _decimalValue = null;

        _base = baseToken.NumericFlags.Base ?? LiteralBase.Decimal;
        _isSigned = baseToken.NumericFlags.IsSigned;

        if (baseToken.RawText.Length == 2 && char.ToLowerInvariant(baseToken.RawText[1]) == 's')
            diagnostics.Add(DiagCode.ExpectedIntegerBaseAfterSigned, baseToken.Location.Add(1));

        _sizeBits = 0;
        if (sizeToken is { IsEmpty: false } st && st.IntValue is SVInt iv)
        {
            ulong? u = iv.AsUInt64();
            if (u == 0)
                diagnostics.Add(DiagCode.LiteralSizeIsZero, st.Location);
            else if (u is ulong v && v <= SVInt.MaxBits)
                _sizeBits = (uint)v;
            else
            {
                _sizeBits = SVInt.MaxBits;
                diagnostics.Add(DiagCode.LiteralSizeTooLarge, st.Location).AddArg((ulong)SVInt.MaxBits);
            }
        }
    }

    public int? Append(Token token, bool isFirst)
    {
        string chars = token.RawText;
        _text.Append(chars);
        if (!_valid) return null;
        _valid = false;

        var loc = token.Location;
        if (isFirst && chars.StartsWith('_'))
            diagnostics.Add(DiagCode.DigitsLeadingUnderscore, loc);

        switch (_base)
        {
            case LiteralBase.Binary:
                for (int i = 0; i < chars.Length; i++)
                {
                    char c = chars[i];
                    if (CharInfo.IsLogicDigit(c)) AddLogic(c);
                    else if (CharInfo.IsBinaryDigit(c)) _digits.Add(new((byte)CharInfo.GetDigitValue(c), false, false));
                    else if (c != '_') { diagnostics.Add(DiagCode.BadBinaryDigit, loc.Add(i)); return null; }
                }
                break;

            case LiteralBase.Octal:
                for (int i = 0; i < chars.Length; i++)
                {
                    char c = chars[i];
                    if (CharInfo.IsLogicDigit(c)) AddLogic(c);
                    else if (CharInfo.IsOctalDigit(c)) _digits.Add(new((byte)CharInfo.GetDigitValue(c), false, false));
                    else if (c != '_') { diagnostics.Add(DiagCode.BadOctalDigit, loc.Add(i)); return null; }
                }
                break;

            case LiteralBase.Decimal:
                if (isFirst)
                {
                    if (chars.Length == 1 && CharInfo.IsLogicDigit(chars[0]))
                    {
                        AddLogic(chars[0]);
                        _valid = true;
                        return null;
                    }
                    if (token.Kind == TokenKind.IntegerLiteral)
                    {
                        _decimalValue = token.IntValue;
                        _hasDecimalDigits = true;
                        _valid = true;
                        return null;
                    }
                }
                for (int i = 0; i < chars.Length; i++)
                {
                    char c = chars[i];
                    if (CharInfo.IsLogicDigit(c) || CharInfo.IsDecimalDigit(c))
                    {
                        if (_hasUnknown || (_hasDecimalDigits && CharInfo.IsLogicDigit(c)))
                        {
                            diagnostics.Add(DiagCode.DecimalDigitMultipleUnknown, loc.Add(i));
                            return null;
                        }
                        if (CharInfo.IsLogicDigit(c)) AddLogic(c);
                        else _hasDecimalDigits = true;
                    }
                    else if (c != '_') { diagnostics.Add(DiagCode.BadDecimalDigit, loc.Add(i)); return null; }
                }
                break;

            case LiteralBase.Hex:
                for (int i = 0; i < chars.Length; i++)
                {
                    char c = chars[i];
                    if (CharInfo.IsLogicDigit(c)) AddLogic(c);
                    else if (CharInfo.IsHexDigit(c)) _digits.Add(new((byte)CharInfo.GetHexDigitValue(c), false, false));
                    else if (c is '+' or '-')
                    {
                        _text.Length -= chars.Length - i;
                        _valid = true;
                        return i;
                    }
                    else if (c != '_') { diagnostics.Add(DiagCode.BadHexDigit, loc.Add(i)); return null; }
                }
                break;
        }

        _valid = true;
        return null;
    }

    private void AddLogic(char c)
    {
        _hasUnknown = true;
        bool isZ = c is 'z' or 'Z' or '?';
        _digits.Add(new(0, !isZ, isZ));
    }

    public Token FinishValue(Token firstToken, bool singleToken)
    {
        string raw = singleToken ? firstToken.RawText : _text.ToString();
        var svInt = BuildSVInt();
        return new Token(
            TokenKind.IntegerLiteral,
            raw,
            firstToken.Location,
            firstToken.TriviaList,
            value: new IntTokenValue(svInt),
            numericFlags: new NumericTokenFlags(_base, _isSigned));
    }

    private SVInt BuildSVInt()
    {
        uint bw = _sizeBits > 0 ? _sizeBits : 32u;
        if (!_valid)
            return SVInt.FromUInt64(bw, 0, _isSigned);

        if (_base == LiteralBase.Decimal)
        {
            if (_hasUnknown)
            {
                Logic fill = _digits.Count > 0 && _digits[0].IsZ ? Logic.Z : Logic.X;
                return SVInt.FromLogic(bw, fill, _isSigned);
            }
            if (_decimalValue is SVInt dv)
            {
                if (_sizeBits == 0)
                    return SVInt.FromUInt64(Math.Max(32u, dv.BitWidth), dv.AsUInt64() ?? 0, _isSigned);
                var decOut = SVInt.FromUInt64(bw, 0, _isSigned);
                uint lim = Math.Min(bw, dv.BitWidth);
                for (uint b = 0; b < lim; b++)
                    decOut.SetBit(b, dv.GetBit(b));
                return decOut;
            }
            return ParseSimpleDecimal(_text.ToString());
        }

        uint bpd = _base switch
        {
            LiteralBase.Binary => 1,
            LiteralBase.Octal => 3,
            LiteralBase.Hex => 4,
            _ => 1,
        };

        var res = SVInt.FromUInt64(bw, 0, _isSigned);
        uint bitIdx = 0;
        for (int i = _digits.Count - 1; i >= 0; i--)
        {
            var d = _digits[i];
            if (d.IsX || d.IsZ)
            {
                Logic l = d.IsZ ? Logic.Z : Logic.X;
                for (uint b = 0; b < bpd; b++, bitIdx++)
                    if (bitIdx < bw) res.SetBit(bitIdx, l);
            }
            else
            {
                for (uint b = 0; b < bpd; b++, bitIdx++)
                    if (bitIdx < bw) res.SetBit(bitIdx, ((d.Val >> (int)b) & 1) != 0 ? Logic.One : Logic.Zero);
            }
        }

        if (bitIdx < bw && _digits.Count > 0 && (_digits[0].IsX || _digits[0].IsZ))
        {
            Logic ext = _digits[0].IsZ ? Logic.Z : Logic.X;
            for (uint b = bitIdx; b < bw; b++)
                res.SetBit(b, ext);
        }

        return res;
    }
}
