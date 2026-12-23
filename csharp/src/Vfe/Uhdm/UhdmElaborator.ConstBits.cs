using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using RailwayForge;
using Vfe.Diagnostics;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    /// <summary>
    /// 16-byte, zero-GC-reference arbitrary-width bit vector.
    /// Values up to 64 bits live completely inline in <see cref="Lo"/> (fits in 2 CPU registers,
    /// zero GC write barriers, zero stack zero-init overhead). Values &gt; 64 bits store an
    /// immutable/copy-on-write <c>ulong[]</c> in the thread-local pool indexed by <see cref="_wideIdx"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private partial struct ConstBits
    {
        public ulong Lo;
        private uint _widthSign;
        private int _wideIdx; // 0 = inline (<= 64 bits), > 0 = 1-based index into t_widePool

        private const uint SignMask = 0x8000_0000u;
        private const uint WidthMask = 0x7FFF_FFFFu;

        public readonly uint Width
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _widthSign & WidthMask;
        }

        public bool IsSigned
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly get => (_widthSign & SignMask) != 0;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => _widthSign = value ? (_widthSign | SignMask) : (_widthSign & WidthMask);
        }

        public readonly uint Nw
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NumWords(Width);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint PackWS(uint w, bool s) => (w & WidthMask) | (s ? SignMask : 0u);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint NumWords(uint w) => w == 0 ? 0u : (w + 63u) >> 6;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong TopMask(uint w)
        {
            uint rem = w & 63u;
            return rem == 0 ? ulong.MaxValue : (1UL << (int)rem) - 1UL;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int AllocWide(ulong[] words)
        {
            var pool = t_widePool ??= [with(capacity: 64)];
            pool.Add(words);
            return pool.Count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly ulong[] GetWide() => t_widePool![_wideIdx - 1];

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ConstBits FromWords(ulong[] words, uint w, bool s)
        {
            uint rem = w & 63u;
            if (rem != 0 && words.Length > 0) words[^1] &= (1UL << (int)rem) - 1UL;
            if (words.Length <= 1)
                return new ConstBits { Lo = words.Length == 1 ? words[0] : 0UL, _widthSign = PackWS(w, s), _wideIdx = 0 };
            return new ConstBits { Lo = words[0], _widthSign = PackWS(w, s), _wideIdx = AllocWide(words) };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly ulong GetWord(uint i)
        {
            if (i == 0) return Lo;
            if (_wideIdx == 0) return 0UL;
            var w = GetWide();
            return i < (uint)w.Length ? w[i] : 0UL;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void MaskTop()
        {
            uint w = Width;
            if (w == 0) { Lo = 0UL; _wideIdx = 0; return; }
            if (_wideIdx == 0)
            {
                Lo &= TopMask(w);
                return;
            }
            MaskTopWide(w);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void MaskTopWide(uint w)
        {
            uint need = NumWords(w);
            var src = GetWide();
            var dst = new ulong[need];
            int cp = Math.Min(src.Length, (int)need);
            Array.Copy(src, dst, cp);
            uint rem = w & 63u;
            if (rem != 0 && need > 0) dst[need - 1] &= (1UL << (int)rem) - 1UL;
            if (need <= 1) { Lo = need == 1 ? dst[0] : 0UL; _wideIdx = 0; }
            else { Lo = dst[0]; _wideIdx = AllocWide(dst); }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConstBits Zero(uint w, bool s = false)
        {
            if (w <= 64) return new ConstBits { Lo = 0UL, _widthSign = PackWS(w, s), _wideIdx = 0 };
            return ZeroSlow(w, s);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ConstBits ZeroSlow(uint w, bool s)
        {
            var arr = new ulong[NumWords(w)];
            return new ConstBits { Lo = 0UL, _widthSign = PackWS(w, s), _wideIdx = AllocWide(arr) };
        }

        public static ConstBits Ones(uint w, bool s = false)
        {
            if (w <= 64)
                return new ConstBits { Lo = w == 0 ? 0UL : TopMask(w), _widthSign = PackWS(w, s), _wideIdx = 0 };
            var arr = new ulong[NumWords(w)];
            Array.Fill(arr, ulong.MaxValue);
            return FromWords(arr, w, s);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConstBits FromU64(ulong v, uint w = 32, bool s = false)
        {
            if (w <= 64)
                return new ConstBits { Lo = w == 0 ? 0UL : (v & TopMask(w)), _widthSign = PackWS(w, s), _wideIdx = 0 };
            return FromU64Slow(v, w, s);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ConstBits FromU64Slow(ulong v, uint w, bool s)
        {
            var arr = new ulong[NumWords(w)];
            arr[0] = v;
            return new ConstBits { Lo = v, _widthSign = PackWS(w, s), _wideIdx = AllocWide(arr) };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConstBits FromI64(long v, uint w = 32, bool s = true)
        {
            if (w <= 64)
                return new ConstBits { Lo = w == 0 ? 0UL : (unchecked((ulong)v) & TopMask(w)), _widthSign = PackWS(w, s), _wideIdx = 0 };
            return FromI64Slow(v, w, s);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ConstBits FromI64Slow(long v, uint w, bool s)
        {
            var arr = new ulong[NumWords(w)];
            if (v < 0) Array.Fill(arr, ulong.MaxValue);
            arr[0] = unchecked((ulong)v);
            return FromWords(arr, w, s);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool GetBit(uint idx)
        {
            if (idx >= Width) return false;
            if (_wideIdx == 0) return ((Lo >> (int)idx) & 1UL) != 0;
            uint wi = idx >> 6;
            return ((GetWord(wi) >> (int)(idx & 63u)) & 1UL) != 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetBit(uint idx, bool val)
        {
            if (idx >= Width) return;
            if (_wideIdx == 0)
            {
                if (val) Lo |= 1UL << (int)idx;
                else Lo &= ~(1UL << (int)idx);
                return;
            }
            SetBitWide(idx, val);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void SetBitWide(uint idx, bool val)
        {
            var src = GetWide();
            var dst = (ulong[])src.Clone();
            uint wi = idx >> 6;
            if (wi < (uint)dst.Length)
            {
                if (val) dst[wi] |= 1UL << (int)(idx & 63u);
                else dst[wi] &= ~(1UL << (int)(idx & 63u));
            }
            Lo = dst[0];
            _wideIdx = AllocWide(dst);
        }

        public readonly bool SignBit => IsSigned && Width > 0 && GetBit(Width - 1);

        public readonly bool IsNonZero
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if (_wideIdx == 0) return Lo != 0;
                return IsNonZeroWide();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private readonly bool IsNonZeroWide()
        {
            var w = GetWide();
            for (int i = 0; i < w.Length; i++) if (w[i] != 0) return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void OrLowBits(ulong v)
        {
            if (Width == 0) return;
            if (_wideIdx == 0)
            {
                Lo = (Lo | v) & TopMask(Width);
                return;
            }
            OrLowBitsWide(v);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void OrLowBitsWide(ulong v)
        {
            var dst = (ulong[])GetWide().Clone();
            dst[0] |= v;
            uint rem = Width & 63u;
            if (rem != 0 && dst.Length > 0) dst[^1] &= (1UL << (int)rem) - 1UL;
            Lo = dst[0];
            _wideIdx = AllocWide(dst);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ulong ToU64() => Lo;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ulong ExtendU64(bool signExtend)
        {
            ulong lo = Lo;
            uint w = Width;
            if (signExtend && w > 0 && w < 64 && ((lo >> (int)(w - 1)) & 1UL) != 0)
                lo |= ulong.MaxValue << (int)w;
            return lo;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ulong ToExtendedU64() => ExtendU64(IsSigned);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly long ToI64() => unchecked((long)ToExtendedU64());

        public readonly double ToDouble()
        {
            uint w = Width;
            if (w == 0) return 0.0;
            if (w <= 64) return IsSigned ? (double)ToI64() : (double)ToU64();
            bool neg = SignBit;
            uint nw = NumWords(w);
            double d = 0.0;
            if (!neg)
            {
                for (int i = (int)nw - 1; i >= 0; i--)
                {
                    ulong word = GetWord((uint)i);
                    if (i == (int)nw - 1) word &= TopMask(w);
                    d = Math.ScaleB(d, 64) + word;
                }
                return d;
            }
            ulong carry = 1UL;
            ulong[]? tmp = nw <= 8 ? null : new ulong[nw];
            Span<ulong> mag = tmp is null ? stackalloc ulong[(int)nw] : tmp;
            for (uint i = 0; i < nw; i++)
            {
                ulong raw = GetWord(i);
                if (i == nw - 1) raw &= TopMask(w);
                ulong inv = ~raw;
                if (i == nw - 1) inv &= TopMask(w);
                ulong sum = unchecked(inv + carry);
                carry = (carry != 0 && sum == 0) ? 1UL : 0UL;
                mag[(int)i] = sum;
            }
            for (int i = (int)nw - 1; i >= 0; i--)
                d = Math.ScaleB(d, 64) + mag[i];
            return -d;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ConstBits Resize(uint newW, bool newSigned = false) =>
            ResizeWithExt(newW, IsSigned, newSigned);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ConstBits ResizeWithExt(uint newW, bool signExtend, bool newSigned)
        {
            uint targetWS = PackWS(newW, newSigned);
            if (targetWS == _widthSign) return this;
            if (newW <= 64 && _wideIdx == 0)
            {
                ulong v = Width == 0 ? 0UL : ExtendU64(signExtend);
                return new ConstBits { Lo = newW == 0 ? 0UL : (v & TopMask(newW)), _widthSign = targetWS, _wideIdx = 0 };
            }
            return ResizeSlow(newW, signExtend, newSigned);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private readonly ConstBits ResizeSlow(uint newW, bool signExtend, bool newSigned)
        {
            uint need = NumWords(newW);
            if (need == 0) return new ConstBits { Lo = 0UL, _widthSign = PackWS(0, newSigned), _wideIdx = 0 };
            bool neg = signExtend && Width > 0 && GetBit(Width - 1);
            if (need == 1)
            {
                ulong v = Lo;
                if (neg && Width > 0 && Width < 64) v |= ulong.MaxValue << (int)Width;
                return new ConstBits { Lo = v & TopMask(newW), _widthSign = PackWS(newW, newSigned), _wideIdx = 0 };
            }
            var dst = new ulong[need];
            if (neg) Array.Fill(dst, ulong.MaxValue);
            uint oldNw = Nw;
            uint cp = Math.Min(oldNw, need);
            for (uint i = 0; i < cp; i++) dst[i] = GetWord(i);
            if (neg && Width > 0 && Width < newW)
            {
                uint topI = (Width - 1) >> 6;
                uint rem = Width & 63u;
                if (rem != 0 && topI < need) dst[topI] |= ulong.MaxValue << (int)rem;
            }
            return FromWords(dst, newW, newSigned);
        }

        public readonly ConstBits Slice(uint hi, uint lo)
        {
            if (hi < lo) return Zero(0, false);
            uint sw = hi - lo + 1;
            if (sw <= 64 && _wideIdx == 0)
            {
                ulong v = lo < 64 ? (Lo >> (int)lo) : 0UL;
                return FromU64(v, sw, false);
            }
            if (sw <= 64)
            {
                ulong v = 0;
                for (uint i = 0; i < sw; i++) if (GetBit(lo + i)) v |= 1UL << (int)i;
                return FromU64(v, sw, false);
            }
            var dst = new ulong[NumWords(sw)];
            for (uint i = 0; i < sw; i++)
                if (GetBit(lo + i)) dst[i >> 6] |= 1UL << (int)(i & 63u);
            return FromWords(dst, sw, false);
        }

        public void SetSlice(uint hi, uint lo, in ConstBits val)
        {
            if (hi < lo) return;
            uint sw = hi - lo + 1;
            if (_wideIdx == 0)
            {
                uint w = Width;
                for (uint i = 0; i < sw; i++)
                {
                    uint idx = lo + i;
                    if (idx >= w) break;
                    if (val.GetBit(i)) Lo |= 1UL << (int)idx;
                    else Lo &= ~(1UL << (int)idx);
                }
                Lo &= TopMask(w);
                return;
            }
            SetSliceWide(hi, lo, sw, in val);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void SetSliceWide(uint hi, uint lo, uint sw, in ConstBits val)
        {
            uint w = Width;
            var dst = (ulong[])GetWide().Clone();
            for (uint i = 0; i < sw; i++)
            {
                uint idx = lo + i;
                if (idx >= w) break;
                uint wi = idx >> 6;
                if (val.GetBit(i)) dst[wi] |= 1UL << (int)(idx & 63u);
                else dst[wi] &= ~(1UL << (int)(idx & 63u));
            }
            uint rem = w & 63u;
            if (rem != 0 && dst.Length > 0) dst[^1] &= (1UL << (int)rem) - 1UL;
            Lo = dst[0];
            _wideIdx = AllocWide(dst);
        }

        public static ConstBits Concat(ReadOnlySpan<ConstBits> parts)
        {
            uint total = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                total += parts[i].Width;
                if (total > 65536) return Zero(0, false);
            }
            if (total == 0) return Zero(0, false);
            if (total <= 64)
            {
                ulong acc = 0;
                int pos = 0;
                for (int i = parts.Length - 1; i >= 0; i--)
                {
                    ref readonly var p = ref parts[i];
                    if (p.Width > 0)
                    {
                        acc |= (p.Lo & TopMask(p.Width)) << pos;
                        pos += (int)p.Width;
                    }
                }
                return FromU64(acc, total, false);
            }
            var dst = new ulong[NumWords(total)];
            uint bitPos = 0;
            for (int i = parts.Length - 1; i >= 0; i--)
            {
                ref readonly var p = ref parts[i];
                uint pw = p.Width;
                if (p._wideIdx == 0 && pw > 0)
                {
                    ulong pv = p.Lo & TopMask(pw);
                    uint wi = bitPos >> 6;
                    int sh = (int)(bitPos & 63u);
                    dst[wi] |= pv << sh;
                    if (sh != 0 && wi + 1 < (uint)dst.Length) dst[wi + 1] |= pv >> (64 - sh);
                }
                else
                {
                    for (uint b = 0; b < pw; b++)
                        if (p.GetBit(b)) dst[(bitPos + b) >> 6] |= 1UL << (int)((bitPos + b) & 63u);
                }
                bitPos += pw;
            }
            return FromWords(dst, total, false);
        }

        public static ConstBits Replicate(uint count, in ConstBits item)
        {
            if (count == 0 || item.Width == 0) return Zero(0, false);
            ulong total64 = (ulong)count * item.Width;
            if (total64 > 65536) return Zero(0, false);
            uint total = (uint)total64;
            if (!item.IsNonZero) return Zero(total, false);
            if (total <= 64)
            {
                ulong acc = 0;
                ulong iv = item.Lo & TopMask(item.Width);
                for (uint c = 0; c < count; c++) acc |= iv << (int)(c * item.Width);
                return FromU64(acc, total, false);
            }
            var dst = new ulong[NumWords(total)];
            for (uint c = 0; c < count; c++)
            {
                uint baseBit = c * item.Width;
                for (uint b = 0; b < item.Width; b++)
                    if (item.GetBit(b)) dst[(baseBit + b) >> 6] |= 1UL << (int)((baseBit + b) & 63u);
            }
            return FromWords(dst, total, false);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ConstBits BitNot()
        {
            if (_wideIdx == 0)
                return new ConstBits { Lo = Width == 0 ? 0UL : ((~Lo) & TopMask(Width)), _widthSign = _widthSign, _wideIdx = 0 };
            return BitNotSlow();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private readonly ConstBits BitNotSlow()
        {
            var src = GetWide();
            var dst = new ulong[src.Length];
            for (int i = 0; i < src.Length; i++) dst[i] = ~src[i];
            return FromWords(dst, Width, IsSigned);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConstBits BitAnd(in ConstBits a, in ConstBits b)
        {
            uint w = Math.Max(a.Width, b.Width);
            bool s = a.IsSigned && b.IsSigned;
            if (w <= 64 && a._wideIdx == 0 && b._wideIdx == 0)
                return new ConstBits { Lo = w == 0 ? 0UL : ((a.ExtendU64(s) & b.ExtendU64(s)) & TopMask(w)), _widthSign = PackWS(w, s), _wideIdx = 0 };
            return BitAndSlow(a, b, w, s);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ConstBits BitAndSlow(in ConstBits a, in ConstBits b, uint w, bool s)
        {
            var aa = a.ResizeWithExt(w, s, s); var bb = b.ResizeWithExt(w, s, s);
            uint nw = NumWords(w);
            var dst = new ulong[nw];
            for (uint i = 0; i < nw; i++) dst[i] = aa.GetWord(i) & bb.GetWord(i);
            return FromWords(dst, w, s);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConstBits BitOr(in ConstBits a, in ConstBits b)
        {
            uint w = Math.Max(a.Width, b.Width);
            bool s = a.IsSigned && b.IsSigned;
            if (w <= 64 && a._wideIdx == 0 && b._wideIdx == 0)
                return new ConstBits { Lo = w == 0 ? 0UL : ((a.ExtendU64(s) | b.ExtendU64(s)) & TopMask(w)), _widthSign = PackWS(w, s), _wideIdx = 0 };
            return BitOrSlow(a, b, w, s);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ConstBits BitOrSlow(in ConstBits a, in ConstBits b, uint w, bool s)
        {
            var aa = a.ResizeWithExt(w, s, s); var bb = b.ResizeWithExt(w, s, s);
            uint nw = NumWords(w);
            var dst = new ulong[nw];
            for (uint i = 0; i < nw; i++) dst[i] = aa.GetWord(i) | bb.GetWord(i);
            return FromWords(dst, w, s);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConstBits BitXor(in ConstBits a, in ConstBits b)
        {
            uint w = Math.Max(a.Width, b.Width);
            bool s = a.IsSigned && b.IsSigned;
            if (w <= 64 && a._wideIdx == 0 && b._wideIdx == 0)
                return new ConstBits { Lo = w == 0 ? 0UL : ((a.ExtendU64(s) ^ b.ExtendU64(s)) & TopMask(w)), _widthSign = PackWS(w, s), _wideIdx = 0 };
            return BitXorSlow(a, b, w, s);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ConstBits BitXorSlow(in ConstBits a, in ConstBits b, uint w, bool s)
        {
            var aa = a.ResizeWithExt(w, s, s); var bb = b.ResizeWithExt(w, s, s);
            uint nw = NumWords(w);
            var dst = new ulong[nw];
            for (uint i = 0; i < nw; i++) dst[i] = aa.GetWord(i) ^ bb.GetWord(i);
            return FromWords(dst, w, s);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ConstBits Shl(ulong sh)
        {
            if (sh == 0) return this;
            if (_wideIdx == 0)
            {
                uint w = Width;
                return new ConstBits { Lo = sh < w ? ((Lo << (int)sh) & TopMask(w)) : 0UL, _widthSign = _widthSign, _wideIdx = 0 };
            }
            return ShlSlow(sh);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private readonly ConstBits ShlSlow(ulong sh)
        {
            uint w = Width;
            if (sh >= w) return Zero(w, IsSigned);
            uint nw = NumWords(w);
            var dst = new ulong[nw];
            uint wordSh = (uint)(sh >> 6);
            int bitSh = (int)(sh & 63UL);
            for (uint i = wordSh; i < nw; i++)
            {
                ulong v = GetWord(i - wordSh) << bitSh;
                if (bitSh != 0 && i > wordSh) v |= GetWord(i - wordSh - 1) >> (64 - bitSh);
                dst[i] = v;
            }
            return FromWords(dst, w, IsSigned);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ConstBits Shr(ulong sh, bool arith = false)
        {
            if (sh == 0) return this;
            bool fill = arith && SignBit;
            if (_wideIdx == 0 && !fill)
            {
                uint w = Width;
                return new ConstBits { Lo = sh < w ? (Lo >> (int)sh) : 0UL, _widthSign = _widthSign, _wideIdx = 0 };
            }
            return ShrSlow(sh, fill);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private readonly ConstBits ShrSlow(ulong sh, bool fill)
        {
            uint w = Width;
            if (sh >= w) return fill ? Ones(w, IsSigned) : Zero(w, IsSigned);
            uint nw = NumWords(w);
            var dst = new ulong[nw];
            if (fill) Array.Fill(dst, ulong.MaxValue);
            uint wordSh = (uint)(sh >> 6);
            int bitSh = (int)(sh & 63UL);
            for (uint i = 0; i + wordSh < nw; i++)
            {
                ulong v = GetWord(i + wordSh) >> bitSh;
                if (bitSh != 0)
                {
                    ulong hi = (i + wordSh + 1 < nw) ? GetWord(i + wordSh + 1) : (fill ? ulong.MaxValue : 0UL);
                    v |= hi << (64 - bitSh);
                }
                dst[i] = v;
            }
            if (fill)
            {
                uint topKeep = w - (uint)sh;
                for (uint b = topKeep; b < w; b++) dst[b >> 6] |= 1UL << (int)(b & 63u);
            }
            return FromWords(dst, w, IsSigned);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConstBits Add(in ConstBits a, in ConstBits b)
        {
            uint w = Math.Max(a.Width, b.Width);
            bool s = a.IsSigned && b.IsSigned;
            if (w <= 64 && a._wideIdx == 0 && b._wideIdx == 0)
                return new ConstBits { Lo = w == 0 ? 0UL : ((a.ExtendU64(s) + b.ExtendU64(s)) & TopMask(w)), _widthSign = PackWS(w, s), _wideIdx = 0 };
            return AddSlow(a, b, w, s);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ConstBits AddSlow(in ConstBits a, in ConstBits b, uint w, bool s)
        {
            var aa = a.ResizeWithExt(w, s, s); var bb = b.ResizeWithExt(w, s, s);
            uint nw = NumWords(w);
            var dst = new ulong[nw];
            ulong carry = 0;
            for (uint i = 0; i < nw; i++)
            {
                ulong av = aa.GetWord(i), bv = bb.GetWord(i);
                ulong s1 = av + bv;
                ulong c1 = s1 < av ? 1UL : 0UL;
                ulong s2 = s1 + carry;
                ulong c2 = s2 < s1 ? 1UL : 0UL;
                dst[i] = s2;
                carry = c1 + c2;
            }
            return FromWords(dst, w, s);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConstBits Sub(in ConstBits a, in ConstBits b)
        {
            uint w = Math.Max(a.Width, b.Width);
            bool s = a.IsSigned && b.IsSigned;
            if (w <= 64 && a._wideIdx == 0 && b._wideIdx == 0)
                return new ConstBits { Lo = w == 0 ? 0UL : ((a.ExtendU64(s) - b.ExtendU64(s)) & TopMask(w)), _widthSign = PackWS(w, s), _wideIdx = 0 };
            return SubSlow(a, b, w, s);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ConstBits SubSlow(in ConstBits a, in ConstBits b, uint w, bool s)
        {
            var aa = a.ResizeWithExt(w, s, s); var bb = b.ResizeWithExt(w, s, s);
            uint nw = NumWords(w);
            var dst = new ulong[nw];
            ulong borrow = 0;
            for (uint i = 0; i < nw; i++)
            {
                ulong av = aa.GetWord(i), bv = bb.GetWord(i);
                ulong d1 = av - bv;
                ulong b1 = av < bv ? 1UL : 0UL;
                ulong d2 = d1 - borrow;
                ulong b2 = d1 < borrow ? 1UL : 0UL;
                dst[i] = d2;
                borrow = b1 + b2;
            }
            return FromWords(dst, w, s);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ConstBits Neg() => _wideIdx == 0
            ? new ConstBits { Lo = Width == 0 ? 0UL : ((0UL - Lo) & TopMask(Width)), _widthSign = _widthSign, _wideIdx = 0 }
            : NegSlow();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private readonly ConstBits NegSlow() => Sub(Zero(Width, IsSigned), this);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConstBits Mul(in ConstBits a, in ConstBits b)
        {
            uint w = Math.Max(a.Width, b.Width);
            bool s = a.IsSigned && b.IsSigned;
            if (w <= 64 && a._wideIdx == 0 && b._wideIdx == 0)
                return new ConstBits { Lo = w == 0 ? 0UL : ((a.ExtendU64(s) * b.ExtendU64(s)) & TopMask(w)), _widthSign = PackWS(w, s), _wideIdx = 0 };
            return MulSlow(a, b, w, s);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ConstBits MulSlow(in ConstBits a, in ConstBits b, uint w, bool s)
        {
            var aa = a.ResizeWithExt(w, s, s); var bb = b.ResizeWithExt(w, s, s);
            uint nw = NumWords(w);
            if (nw <= 1) return FromU64(aa.Lo * bb.Lo, w, s);
            int nw32 = (int)nw * 2;
            Span<uint> al = nw32 <= 32 ? stackalloc uint[nw32] : new uint[nw32];
            Span<uint> bl = nw32 <= 32 ? stackalloc uint[nw32] : new uint[nw32];
            Span<uint> rl = nw32 <= 32 ? stackalloc uint[nw32] : new uint[nw32];
            rl.Clear();
            for (uint i = 0; i < nw; i++)
            {
                ulong aw = aa.GetWord(i), bw = bb.GetWord(i);
                al[(int)(2 * i)] = (uint)aw; al[(int)(2 * i + 1)] = (uint)(aw >> 32);
                bl[(int)(2 * i)] = (uint)bw; bl[(int)(2 * i + 1)] = (uint)(bw >> 32);
            }
            for (int i = 0; i < nw32; i++)
            {
                ulong carry = 0;
                ulong ai = al[i];
                for (int j = 0; i + j < nw32; j++)
                {
                    ulong prod = ai * bl[j] + rl[i + j] + carry;
                    rl[i + j] = (uint)prod;
                    carry = prod >> 32;
                }
            }
            var dst = new ulong[nw];
            for (uint i = 0; i < nw; i++)
                dst[i] = (ulong)rl[(int)(2 * i)] | ((ulong)rl[(int)(2 * i + 1)] << 32);
            return FromWords(dst, w, s);
        }

        public static ConstBits Pow(in ConstBits a, in ConstBits b)
        {
            uint w = a.Width;
            bool s = a.IsSigned;
            if (w == 0) return Zero(0, s);
            if (!b.IsNonZero) return FromU64(1UL, w, s);
            if (b.IsSigned && b.SignBit)
            {
                bool isOne = a.Lo == 1UL;
                if (isOne && a._wideIdx != 0)
                {
                    uint anw = a.Nw;
                    for (uint i = 1; i < anw; i++) if (a.GetWord(i) != 0) { isOne = false; break; }
                }
                if (isOne) return FromU64(1UL, w, s);
                if (s)
                {
                    bool allOnes = true;
                    uint anw = NumWords(w);
                    for (uint i = 0; i < anw; i++)
                    {
                        ulong expected = (i + 1 == anw) ? TopMask((w & 63u) == 0 ? 64u : (w & 63u)) : ulong.MaxValue;
                        if (a.GetWord(i) != expected) { allOnes = false; break; }
                    }
                    if (allOnes) return (b.Lo & 1UL) == 0 ? FromU64(1UL, w, s) : Ones(w, s);
                }
                return Zero(w, s);
            }
            uint used = 0;
            for (uint i = b.Width; i > 0; i--)
            {
                if (b.GetBit(i - 1)) { used = i; break; }
            }
            var acc = FromU64(1UL, w, s);
            var cur = a;
            cur.IsSigned = s;
            cur.MaskTop();
            for (uint i = 0; i < used; i++)
            {
                if (b.GetBit(i)) acc = Mul(in acc, in cur);
                if (i + 1 < used)
                {
                    cur = Mul(in cur, in cur);
                    if (!cur.IsNonZero) return Zero(w, s);
                }
            }
            acc.IsSigned = s;
            acc.MaskTop();
            return acc;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Cmp(in ConstBits a, in ConstBits b)
        {
            uint w = Math.Max(a.Width, b.Width);
            bool s = a.IsSigned && b.IsSigned;
            if (w <= 64 && a._wideIdx == 0 && b._wideIdx == 0)
            {
                ulong mask = TopMask(w);
                ulong ua = a.ExtendU64(s) & mask;
                ulong ub = b.ExtendU64(s) & mask;
                if (s && w > 0)
                {
                    ulong sbit = 1UL << (int)(w - 1);
                    bool sa = (ua & sbit) != 0, sb = (ub & sbit) != 0;
                    if (sa != sb) return sa ? -1 : 1;
                }
                return ua < ub ? -1 : ua > ub ? 1 : 0;
            }
            return CmpSlow(a, b, w, s);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int CmpSlow(in ConstBits a, in ConstBits b, uint w, bool s)
        {
            var aa = a.ResizeWithExt(w, s, s); var bb = b.ResizeWithExt(w, s, s);
            if (s && w > 0)
            {
                bool sa = aa.GetBit(w - 1), sb = bb.GetBit(w - 1);
                if (sa != sb) return sa ? -1 : 1;
            }
            uint nw = NumWords(w);
            for (int i = (int)nw - 1; i >= 0; i--)
            {
                ulong aw = aa.GetWord((uint)i), bw = bb.GetWord((uint)i);
                if (aw != bw) return aw < bw ? -1 : 1;
            }
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly uint PopCount()
        {
            if (_wideIdx == 0) return (uint)BitOperations.PopCount(Lo);
            uint cnt = 0;
            var w = GetWide();
            for (int i = 0; i < w.Length; i++) cnt += (uint)BitOperations.PopCount(w[i]);
            return cnt;
        }

        public readonly string ToHexString()
        {
            uint w = Width;
            if (w == 0 || !IsNonZero) return "0";
            const string Hex = "0123456789abcdef";
            int nNib = (int)((w + 3) >> 2);
            Span<char> buf = nNib <= 256 ? stackalloc char[nNib] : new char[nNib];
            int outLen = 0;
            uint nw = NumWords(w);
            for (int ni = nNib - 1; ni >= 0; ni--)
            {
                uint bit = (uint)(ni << 2);
                uint wi = bit >> 6;
                int nib = wi < nw ? (int)((GetWord(wi) >> (int)(bit & 63u)) & 0xFUL) : 0;
                if (nib != 0 || outLen > 0 || ni == 0)
                    buf[outLen++] = Hex[nib];
            }
            return new string(buf.Slice(0, outLen));
        }
    }
}
