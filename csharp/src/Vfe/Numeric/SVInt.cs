using System.Numerics;
using System.Text;

namespace Vfe.Numeric;

/// <summary>Single 4-state SystemVerilog logic bit.</summary>
public enum Logic : byte
{
    Zero = 0,
    One = 1,
    X = 2,
    Z = 3,
}

public static class LogicExtensions
{
    extension(Logic bit)
    {
        public char AsChar() => bit switch
        {
            Logic.Zero => '0',
            Logic.One => '1',
            Logic.X => 'x',
            Logic.Z => 'z',
            _ => 'x',
        };

        public bool IsUnknown => bit is Logic.X or Logic.Z;
    }
}

/// <summary>Arbitrary-width 4-state SystemVerilog integer with zero-array inline storage for &lt;= 64-bit values.</summary>
public sealed class SVInt : IEquatable<SVInt>
{
    public const uint MaxBits = (1u << 24) - 1;

    private ulong _inlineVal;
    private ulong _inlineUnk;
    private readonly ulong[]? _val;
    private ulong[]? _unk;

    public uint BitWidth { get; }
    public bool IsSigned { get; }
    private bool IsSingleWord => _val is null;

    private SVInt(uint bitWidth, bool isSigned, ulong inlineVal, ulong inlineUnk)
    {
        BitWidth = Math.Max(1u, bitWidth);
        IsSigned = isSigned;
        ulong mask = BitWidth >= 64 ? ulong.MaxValue : (1UL << (int)BitWidth) - 1;
        _inlineVal = inlineVal & mask;
        _inlineUnk = inlineUnk & mask;
    }

    private SVInt(uint bitWidth, bool isSigned, ulong[] val, ulong[]? unk)
    {
        BitWidth = Math.Max(1u, bitWidth);
        IsSigned = isSigned;
        _val = val;
        _unk = unk;
        ClearUnusedBits();
    }

    public static SVInt FromUInt64(uint bitWidth, ulong value, bool isSigned)
    {
        uint bw = Math.Max(1u, bitWidth);
        if (bw <= 64)
            return new SVInt(bw, isSigned, value, 0UL);
        int words = (int)((bw + 63) / 64);
        var val = new ulong[words];
        val[0] = value;
        return new SVInt(bw, isSigned, val, null);
    }

    public static SVInt FromInt64(uint bitWidth, long value, bool isSigned)
    {
        uint bw = Math.Max(1u, bitWidth);
        if (bw <= 64)
            return new SVInt(bw, isSigned, unchecked((ulong)value), 0UL);
        int words = (int)((bw + 63) / 64);
        var val = new ulong[words];
        if (value < 0)
            Array.Fill(val, ulong.MaxValue);
        val[0] = unchecked((ulong)value);
        return new SVInt(bw, isSigned, val, null);
    }

    public static SVInt FromLogic(uint bitWidth, Logic bit, bool isSigned)
    {
        uint bw = Math.Max(1u, bitWidth);
        if (bw <= 64)
        {
            return bit switch
            {
                Logic.Zero => new SVInt(bw, isSigned, 0UL, 0UL),
                Logic.One => new SVInt(bw, isSigned, ulong.MaxValue, 0UL),
                Logic.X => new SVInt(bw, isSigned, 0UL, ulong.MaxValue),
                _ => new SVInt(bw, isSigned, ulong.MaxValue, ulong.MaxValue),
            };
        }
        int words = (int)((bw + 63) / 64);
        var val = new ulong[words];
        ulong[]? unk = null;
        switch (bit)
        {
            case Logic.One:
                Array.Fill(val, ulong.MaxValue);
                break;
            case Logic.X:
                unk = new ulong[words];
                Array.Fill(unk, ulong.MaxValue);
                break;
            case Logic.Z:
                Array.Fill(val, ulong.MaxValue);
                unk = new ulong[words];
                Array.Fill(unk, ulong.MaxValue);
                break;
        }
        return new SVInt(bw, isSigned, val, unk);
    }

    public static SVInt FromWords(uint bitWidth, ReadOnlySpan<ulong> val, ReadOnlySpan<ulong> unk, bool isSigned)
    {
        uint bw = Math.Max(1u, bitWidth);
        if (bw <= 64)
        {
            ulong v0 = val.Length > 0 ? val[0] : 0UL;
            ulong u0 = unk.Length > 0 ? unk[0] : 0UL;
            return new SVInt(bw, isSigned, v0, u0);
        }
        int words = (int)((bw + 63) / 64);
        var v = new ulong[words];
        val[..Math.Min(val.Length, words)].CopyTo(v);
        ulong[]? u = null;
        if (!unk.IsEmpty)
        {
            var tmp = new ulong[words];
            unk[..Math.Min(unk.Length, words)].CopyTo(tmp);
            if (Array.Exists(tmp, static w => w != 0))
                u = tmp;
        }
        return new SVInt(bw, isSigned, v, u);
    }

    public bool HasUnknown => IsSingleWord
        ? _inlineUnk != 0
        : _unk is not null && Array.Exists(_unk, static w => w != 0);

    public ulong? AsUInt64()
    {
        if (IsSingleWord)
            return _inlineUnk == 0 ? _inlineVal : null;
        if (HasUnknown)
            return null;
        for (int i = 1; i < _val!.Length; i++)
        {
            if (_val[i] != 0)
                return null;
        }
        return _val[0];
    }

    public long? AsInt64()
    {
        if (HasUnknown)
            return null;
        if (!IsSigned)
        {
            ulong? u = AsUInt64();
            return u is <= long.MaxValue ? (long)u.Value : null;
        }
        if (BitWidth <= 64)
        {
            ulong raw = IsSingleWord ? _inlineVal : _val![0];
            if (BitWidth == 64)
                return unchecked((long)raw);
            int shift = (int)(64 - BitWidth);
            return unchecked((long)(raw << shift)) >> shift;
        }
        ulong signWord = (_val![0] >> 63) != 0 ? ulong.MaxValue : 0;
        uint rem = BitWidth % 64;
        ulong topExpected = (signWord != 0 && rem != 0) ? ((1UL << (int)rem) - 1UL) : signWord;
        for (int i = 1; i < _val.Length - 1; i++)
        {
            if (_val[i] != signWord)
                return null;
        }
        if (_val[^1] != topExpected)
            return null;
        return unchecked((long)_val[0]);
    }

    public Logic GetBit(uint idx)
    {
        if (idx >= BitWidth)
            return Logic.Zero;
        ulong v, u;
        if (IsSingleWord)
        {
            int bit = (int)idx;
            v = (_inlineVal >> bit) & 1;
            u = (_inlineUnk >> bit) & 1;
        }
        else
        {
            int word = (int)(idx / 64);
            int bit = (int)(idx % 64);
            v = (_val![word] >> bit) & 1;
            u = _unk is not null ? (_unk[word] >> bit) & 1 : 0;
        }
        return (u, v) switch
        {
            (0, 0) => Logic.Zero,
            (0, 1) => Logic.One,
            (1, 0) => Logic.X,
            _ => Logic.Z,
        };
    }

    public void SetBit(uint idx, Logic logic)
    {
        if (idx >= BitWidth)
            return;
        if (IsSingleWord)
        {
            ulong mask = 1UL << (int)idx;
            switch (logic)
            {
                case Logic.Zero: _inlineVal &= ~mask; _inlineUnk &= ~mask; break;
                case Logic.One: _inlineVal |= mask; _inlineUnk &= ~mask; break;
                case Logic.X: _inlineVal &= ~mask; _inlineUnk |= mask; break;
                case Logic.Z: _inlineVal |= mask; _inlineUnk |= mask; break;
            }
            return;
        }
        int word = (int)(idx / 64);
        int bit = (int)(idx % 64);
        ulong wmask = 1UL << bit;
        switch (logic)
        {
            case Logic.Zero:
                _val![word] &= ~wmask;
                if (_unk is not null) _unk[word] &= ~wmask;
                break;
            case Logic.One:
                _val![word] |= wmask;
                if (_unk is not null) _unk[word] &= ~wmask;
                break;
            case Logic.X:
                _val![word] &= ~wmask;
                _unk ??= new ulong[_val.Length];
                _unk[word] |= wmask;
                break;
            case Logic.Z:
                _val![word] |= wmask;
                _unk ??= new ulong[_val.Length];
                _unk[word] |= wmask;
                break;
        }
    }

    private void ClearUnusedBits()
    {
        uint rem = BitWidth % 64;
        if (rem != 0)
        {
            ulong mask = (1UL << (int)rem) - 1;
            _val![^1] &= mask;
            if (_unk is not null)
            {
                _unk[^1] &= mask;
                if (!Array.Exists(_unk, static w => w != 0))
                    _unk = null;
            }
        }
    }

    public bool Equals(SVInt? other)
    {
        if (other is null || BitWidth != other.BitWidth || IsSigned != other.IsSigned)
            return false;
        if (IsSingleWord && other.IsSingleWord)
            return _inlineVal == other._inlineVal && _inlineUnk == other._inlineUnk;
        if (IsSingleWord != other.IsSingleWord)
            return false;
        if (!_val!.AsSpan().SequenceEqual(other._val!))
            return false;
        if (_unk is null && other._unk is null)
            return true;
        if (_unk is null || other._unk is null)
            return false;
        return _unk.AsSpan().SequenceEqual(other._unk);
    }

    public override bool Equals(object? obj) => obj is SVInt other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(BitWidth, IsSigned, IsSingleWord ? _inlineVal : _val![0]);

    public override string ToString()
    {
        if (!IsSigned && AsUInt64() is ulong u)
            return $"{BitWidth}'d{u}";
        if (IsSigned && AsInt64() is long s)
            return $"{BitWidth}'sd{s}";
        var sb = new StringBuilder((int)BitWidth + 12);
        sb.Append(BitWidth).Append('\'').Append(IsSigned ? "sb" : "b");
        for (int i = (int)BitWidth - 1; i >= 0; i--)
            sb.Append(GetBit((uint)i).AsChar());
        return sb.ToString();
    }
}
