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

public sealed record ElaborationOptions
{
    public string TopModule { get; init; } = string.Empty;
    public int MaxDepth { get; init; } = 64;
    public int MaxGenerateIterations { get; init; } = 4096;
    /// <summary>Auto-elaborate portless IEEE 1800 / OpenTitan / JasperGold bind-wrapper modules (*_bind_fpv) alongside --top.</summary>
    public bool AutoElaborateBindWrappers { get; init; } = true;
    /// <summary>Flatten multi-dimensional unpacked arrays into 1D memories and linearize multi-index accesses.</summary>
    public bool FlattenMultidimArrays { get; init; } = true;
    /// <summary>Top-module integer parameter overrides (equivalent to CLI -G / --param NAME=VAL).</summary>
    public IReadOnlyDictionary<string, long>? ParamOverrides { get; init; }
}

public sealed record ElaborationResult(UhdmDatabase Database, IReadOnlyList<string> Errors)
{
    public bool Ok => Errors.Count == 0;

    /// <summary>Projects this elaboration result into a zero-boxing RailwayForge <see cref="Result{T, TError}"/>.</summary>
    public Result<UhdmDatabase, VfeError> ToResult() =>
        Ok ? Database : new VfeError.Elaboration(Errors);
}

/// <summary>
/// Elaborates one or more parsed SystemVerilog CST SyntaxTrees into a wire-compatible
/// UHDM database matching pinned chipsalliance/UHDM and VeloSim conventions.
/// </summary>
public sealed class UhdmElaborator
{
    [ThreadStatic]
    private static List<ulong[]>? t_widePool;

    public static ElaborationResult Elaborate(SyntaxTree tree, ElaborationOptions? options = null) =>
        Elaborate([tree], options);

    public static ElaborationResult Elaborate(IReadOnlyList<SyntaxTree> trees, ElaborationOptions? options = null)
    {
        var prevPool = t_widePool;
        t_widePool = [with(capacity: 64)];
        try
        {
            return new Impl(trees, options ?? new ElaborationOptions()).Run();
        }
        finally
        {
            t_widePool = prevPool;
        }
    }

    /// <summary>Elaborates a single syntax tree directly into a RailwayForge <see cref="Result{T, TError}"/>.</summary>
    public static Result<UhdmDatabase, VfeError> ElaborateResult(SyntaxTree tree, ElaborationOptions? options = null) =>
        Elaborate([tree], options).ToResult();

    /// <summary>Elaborates one or more syntax trees directly into a RailwayForge <see cref="Result{T, TError}"/>.</summary>
    public static Result<UhdmDatabase, VfeError> ElaborateResult(IReadOnlyList<SyntaxTree> trees, ElaborationOptions? options = null) =>
        Elaborate(trees, options).ToResult();

    private struct TypeInfo
    {
        public UhdmNode? Typespec;
        public long Width;
        public bool IsSigned;
        public bool IsTwoState;
        public bool HasExplicitRange;
        public long Left;
        public long Right;
        public UhdmObjectType VarKind;
        public UhdmNode? ElemStructTs;
        public (long Left, long Right)[]? PackedDims;

        public static TypeInfo Default => new() { Width = 1, VarKind = UhdmObjectType.LogicVar };
    }

    private readonly record struct EnumConstInfo(string Name, long Value, long Width, bool IsSigned, UhdmNode Node);
    private readonly record struct ArrayDim(long Left, long Right, long Low, long Length, long Stride);
    private readonly record struct ArrayDimInfo(ArrayDim[] Dims, long TotalDepth);

    [InlineArray(8)]
    private struct InlineSelects8
    {
        private ElementSelectSyntax? _element0;
    }

    /// <summary>
    /// 16-byte, zero-GC-reference arbitrary-width bit vector.
    /// Values up to 64 bits live completely inline in <see cref="Lo"/> (fits in 2 CPU registers,
    /// zero GC write barriers, zero stack zero-init overhead). Values &gt; 64 bits store an
    /// immutable/copy-on-write <c>ulong[]</c> in the thread-local pool indexed by <see cref="_wideIdx"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ConstBits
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

    private sealed class LocalConstArray
    {
        public readonly uint ElemWidth;
        public readonly bool IsSigned;
        public readonly UhdmNode? ElemStructTs;
        public readonly ArrayDim[] Dims;
        public readonly ConstBits[] Elems;
        public readonly long Dim0Left;
        public readonly long Dim0Right;
        public readonly long Dim0Lo;
        public readonly long Dim0Hi;

        public LocalConstArray(uint elemWidth, bool isSigned, ArrayDim[] dims, ConstBits[] elems, UhdmNode? elemStructTs = null)
        {
            ElemWidth = elemWidth;
            IsSigned = isSigned;
            ElemStructTs = elemStructTs;
            Dims = dims;
            Elems = elems;
            if (dims.Length == 1)
            {
                Dim0Left = dims[0].Left;
                Dim0Right = dims[0].Right;
                Dim0Lo = Math.Min(dims[0].Left, dims[0].Right);
                Dim0Hi = Math.Max(dims[0].Left, dims[0].Right);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int? LinearIndex1D(long idx)
        {
            if (idx < Dim0Lo || idx > Dim0Hi) return null;
            long off = Dim0Left <= Dim0Right ? (idx - Dim0Left) : (Dim0Left - idx);
            return off >= 0 && off < Elems.Length ? (int)off : null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int? LinearIndex(ReadOnlySpan<long> idxs)
        {
            if (idxs.Length != Dims.Length) return null;
            if (Dims.Length == 1) return LinearIndex1D(idxs[0]);
            long flat = 0;
            for (int i = 0; i < Dims.Length; i++)
            {
                long dLo = Math.Min(Dims[i].Left, Dims[i].Right);
                long dHi = Math.Max(Dims[i].Left, Dims[i].Right);
                if (idxs[i] < dLo || idxs[i] > dHi) return null;
                long off = Dims[i].Left <= Dims[i].Right ? (idxs[i] - Dims[i].Left) : (Dims[i].Left - idxs[i]);
                flat += off * Dims[i].Stride;
            }
            return flat >= 0 && flat < Elems.Length ? (int)flat : null;
        }
    }

    private sealed class ScopeContext
    {
        public UhdmNode? ScopeNode;
        public ScopeContext? Parent;
        public string HierPath = string.Empty;
        // Default null comparer uses devirtualized ordinal string.GetHashCode/Equals in .NET (zero RhpInterfaceDispatch).
        public Dictionary<string, long> Params = [];
        public Dictionary<string, ConstBits> WideParams = [];
        public Dictionary<string, string> StringParams = [];
        public Dictionary<string, LocalConstArray> ConstArrays = [];
        public Dictionary<string, (long Left, long Right)[]> ParamPackedDims = [];
        public Dictionary<string, UhdmNode> Decls = [];
        public Dictionary<string, TypeInfo> DeclTypes = [];
        public Dictionary<string, TypeInfo> Typedefs = [];
        public Dictionary<string, EnumConstInfo> Enums = [];
        public Dictionary<string, UhdmNode> Functions = [];
        public Dictionary<string, FunctionDeclarationSyntax> FuncDecls = [];
        public Dictionary<string, PropertyDeclarationSyntax> PropDecls = [];
        public Dictionary<string, SequenceDeclarationSyntax> SeqDecls = [];
        public Dictionary<string, LetDeclarationSyntax> LetDecls = [];
        public Dictionary<string, ArrayDimInfo> ArrayDims = [];
        public HashSet<string> Checkers = [];
        public Dictionary<string, (string IfaceName, List<long> Indices)> IfaceArrays = [];
        public Dictionary<string, HashSet<string>> IfacePortMpMembers = [];
        public Dictionary<string, Dictionary<string, (long Val, ConstBits? Bits)>> IfaceInstParams = [];
        public SyntaxNode? DefaultClockingEvent;
        public ExpressionSyntax? DefaultDisableExpr;

        public SyntaxNode? LookupDefaultClockingEvent() =>
            DefaultClockingEvent ?? Parent?.LookupDefaultClockingEvent();

        public ExpressionSyntax? LookupDefaultDisableExpr() =>
            DefaultDisableExpr ?? Parent?.LookupDefaultDisableExpr();

        public long? LookupParam(string name)
        {
            if (Params.TryGetValue(name, out long v)) return v;
            if (Enums.TryGetValue(name, out var ec)) return ec.Value;
            return Parent?.LookupParam(name);
        }

        public bool TryLookupWideParam(string name, out ConstBits val)
        {
            if (WideParams.TryGetValue(name, out val)) return true;
            if (Enums.TryGetValue(name, out var ec)) { val = ConstBits.FromI64(ec.Value, (uint)Math.Max(1L, ec.Width), ec.IsSigned); return true; }
            if (Params.TryGetValue(name, out long v)) { val = ConstBits.FromI64(v, 32, true); return true; }
            if (Parent is not null) return Parent.TryLookupWideParam(name, out val);
            val = default;
            return false;
        }

        public ConstBits? LookupWideParam(string name) => TryLookupWideParam(name, out var v) ? v : null;

        public string? LookupStringParam(string name) =>
            StringParams.TryGetValue(name, out var s) ? s : Parent?.LookupStringParam(name);

        public LocalConstArray? LookupConstArray(string name) =>
            ConstArrays.TryGetValue(name, out var a) ? a : Parent?.LookupConstArray(name);

        public (long Left, long Right)[]? LookupParamPackedDims(string name) =>
            ParamPackedDims.TryGetValue(name, out var d) ? d : Parent?.LookupParamPackedDims(name);

        public UhdmNode? LookupDecl(string name) =>
            Decls.TryGetValue(name, out var d) ? d : Parent?.LookupDecl(name);

        public TypeInfo? LookupDeclType(string name) =>
            DeclTypes.TryGetValue(name, out var t) ? t : Parent?.LookupDeclType(name);

        public TypeInfo? LookupTypedef(string name) =>
            Typedefs.TryGetValue(name, out var t) ? t : Parent?.LookupTypedef(name);

        public EnumConstInfo? LookupEnum(string name) =>
            Enums.TryGetValue(name, out var e) ? e : Parent?.LookupEnum(name);

        public UhdmNode? LookupFunction(string name) =>
            Functions.TryGetValue(name, out var f) ? f : Parent?.LookupFunction(name);

        public FunctionDeclarationSyntax? LookupFuncDecl(string name) =>
            FuncDecls.TryGetValue(name, out var f) ? f : Parent?.LookupFuncDecl(name);

        public PropertyDeclarationSyntax? LookupPropDecl(string name) =>
            PropDecls.TryGetValue(name, out var p) ? p : Parent?.LookupPropDecl(name);

        public SequenceDeclarationSyntax? LookupSeqDecl(string name) =>
            SeqDecls.TryGetValue(name, out var s) ? s : Parent?.LookupSeqDecl(name);

        public LetDeclarationSyntax? LookupLetDecl(string name) =>
            LetDecls.TryGetValue(name, out var l) ? l : Parent?.LookupLetDecl(name);

        public ArrayDimInfo? LookupArrayDims(string name) =>
            ArrayDims.TryGetValue(name, out var a) ? a : Parent?.LookupArrayDims(name);

        public bool HasChecker(string name) =>
            Checkers.Contains(name) || (Parent?.HasChecker(name) ?? false);

        public (string IfaceName, List<long> Indices)? LookupIfaceArray(string name) =>
            IfaceArrays.TryGetValue(name, out var a) ? a : Parent?.LookupIfaceArray(name);

        public HashSet<string>? LookupIfacePortMpMembers(string name) =>
            IfacePortMpMembers.TryGetValue(name, out var m) ? m : Parent?.LookupIfacePortMpMembers(name);

        public Dictionary<string, (long Val, ConstBits? Bits)>? LookupIfaceInstParams(string name) =>
            IfaceInstParams.TryGetValue(name, out var p) ? p : Parent?.LookupIfaceInstParams(name);
    }

    private sealed class IfacePortInfo(
        string ifaceName,
        List<long>? indices,
        List<(long? Idx, string MemberName, UhdmNode Port)> expanded)
    {
        public string IfaceName { get; } = ifaceName;
        public List<long>? Indices { get; } = indices;
        public List<(long? Idx, string MemberName, UhdmNode Port)> Expanded { get; } = expanded;
    }

    private readonly record struct LogicalPort(UhdmNode? ScalarPort, string? InterfaceName);
    private readonly record struct ModuleDef(ModuleDeclarationSyntax Syntax, SourceManager Sm);
    private readonly record struct PendingNetInit(UhdmNode ScopeNode, UhdmNode NetNode, string Name, ExpressionSyntax RhsExpr, SourceManager Sm);
    private readonly record struct BindEntry(string TargetModule, string RawTarget, HierarchyInstantiationSyntax Instantiation, SourceManager Sm);

    private sealed class Impl(IReadOnlyList<SyntaxTree> trees, ElaborationOptions options)
    {
        private readonly UhdmDatabase db = new();
        private UhdmNode? designNode;
        private readonly List<string> moduleOrder = [];
        private readonly Dictionary<string, ModuleDef> modules = [];
        private readonly Dictionary<string, ModuleDef> packages = [];
        private readonly Dictionary<string, ModuleDef> interfaces = [];
        private readonly HashSet<string> knownNonModules = [];
        private readonly HashSet<string> elaboratedPackages = [];
        private readonly Dictionary<string, Dictionary<string, long>> pkgParams = [];
        private readonly Dictionary<string, Dictionary<string, ConstBits>> pkgWideParams = [];
        private readonly Dictionary<string, Dictionary<string, string>> pkgStringParams = [];
        private readonly Dictionary<string, Dictionary<string, (long Left, long Right)[]>> pkgParamPackedDims = [];
        private readonly Dictionary<string, Dictionary<string, LocalConstArray>> pkgConstArrays = [];
        private readonly Dictionary<string, Dictionary<string, TypeInfo>> pkgTypedefs = [];
        private readonly Dictionary<string, Dictionary<string, EnumConstInfo>> pkgEnums = [];
        private readonly Dictionary<string, Dictionary<string, FunctionDeclarationSyntax>> pkgFuncDecls = [];
        private readonly Dictionary<string, Dictionary<string, UhdmNode>> pkgFunctions = [];
        private readonly Dictionary<string, Dictionary<string, PropertyDeclarationSyntax>> pkgPropDecls = [];
        private readonly Dictionary<string, Dictionary<string, SequenceDeclarationSyntax>> pkgSeqDecls = [];
        private readonly Dictionary<string, Dictionary<string, LetDeclarationSyntax>> pkgLetDecls = [];
        private readonly Dictionary<string, HashSet<string>> pkgCheckers = [];
        private readonly List<Dictionary<string, SyntaxNode>> letArgFrames = [];
        private int letDepth;
        private int evalConstDepth;
        private readonly Dictionary<UhdmNode, Dictionary<string, IfacePortInfo>> ifacePorts = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, Dictionary<string, (long Val, ConstBits? Bits)>> ifaceInstParamsByHier = [];
        private readonly Dictionary<UhdmNode, List<LogicalPort>> logicalPorts = new(ReferenceEqualityComparer.Instance);
        private readonly List<PendingNetInit> pendingNetInits = [];
        private readonly List<BindEntry> bindEntries = [];
        private readonly Dictionary<UhdmNode, (ExpressionSyntax Expr, SourceManager Sm)> portDefaults = [];
        private readonly Dictionary<UhdmNode, UhdmNode> elemStructTsByTs = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, (long Left, long Right)[]> packedDimsByTs = new(ReferenceEqualityComparer.Instance);
        private readonly ScopeContext rootScope = new();
        private ulong genCounter;
        private UhdmNode? signedConstTs;
        private UhdmNode? unsignedConstTs;

        private void AddError(string message) => db.AddElaborationError(message);

        private UhdmNode GetSignedConstTs()
        {
            if (signedConstTs is not null) return signedConstTs;
            var ts = db.Create(UhdmObjectType.LogicTypespec);
            ts.SetBool("VpiSigned", true);
            signedConstTs = ts;
            return ts;
        }

        private UhdmNode GetUnsignedConstTs()
        {
            if (unsignedConstTs is not null) return unsignedConstTs;
            var ts = db.Create(UhdmObjectType.LogicTypespec);
            ts.SetBool("VpiSigned", false);
            unsignedConstTs = ts;
            return ts;
        }

        public ElaborationResult Run()
        {
            foreach (var tree in trees)
            {
                if (tree.Root is not CompilationUnitSyntax cu) continue;
                var sm = tree.SourceManager;
                foreach (var member in cu.Members.Items)
                {
                    if (member is ModuleDeclarationSyntax mod)
                    {
                        string name = mod.Header.Name.ValueText;
                        if (name.Length == 0) continue;
                        if (mod.Kind == SyntaxKind.ModuleDeclaration)
                        {
                            if (!modules.ContainsKey(name)) moduleOrder.Add(name);
                            modules[name] = new ModuleDef(mod, sm);
                        }
                        else if (mod.Kind == SyntaxKind.PackageDeclaration)
                        {
                            packages[name] = new ModuleDef(mod, sm);
                        }
                        else if (mod.Kind == SyntaxKind.InterfaceDeclaration)
                        {
                            interfaces[name] = new ModuleDef(mod, sm);
                        }
                        else
                        {
                            knownNonModules.Add(name);
                        }
                    }
                    else if (member is UdpDeclarationSyntax udp)
                    {
                        string name = udp.Name.ValueText;
                        if (name.Length > 0) knownNonModules.Add(name);
                    }
                    else if (member is CheckerDeclarationSyntax chk)
                    {
                        string name = chk.Name.ValueText;
                        if (name.Length > 0) knownNonModules.Add(name);
                    }
                    else if (member is LetDeclarationSyntax ld)
                    {
                        string name = ld.Identifier.ValueText;
                        if (name.Length > 0) rootScope.LetDecls[name] = ld;
                    }
                    else if (member is BindDirectiveSyntax bd)
                    {
                        CollectBindDirective(bd, sm);
                    }
                }
            }

            var design = db.Create(UhdmObjectType.Design);
            designNode = design;
            design.SetString("VpiName", "design");
            design.SetBool("VpiElaborated", true);

            var unionCap = db.Create(UhdmObjectType.VoidTypespec);
            unionCap.SetString("VpiName", "velosim frontend capability: union tags v1");
            unionCap.Parent = design;
            design.AddListRef("Typespecs", unionCap);

            rootScope.ScopeNode = design;
            List<(FunctionDeclarationSyntax Fd, SourceManager Sm)> cuFuncs = [];
            foreach (var tree in trees)
            {
                if (tree.Root is not CompilationUnitSyntax cu) continue;
                var sm = tree.SourceManager;
                foreach (var m in cu.Members.Items)
                {
                    if (m is FunctionDeclarationSyntax fd)
                    {
                        string fname = ExtractNameText(fd.Prototype.Name);
                        if (fname.Length > 0)
                        {
                            bool isTask = fd.Kind == SyntaxKind.TaskDeclaration;
                            var tf = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
                            tf.Parent = design;
                            SetLoc(tf, fd, sm);
                            tf.SetString("VpiName", fname);
                            tf.SetString("VpiFullName", fname);
                            design.AddListRef("Task_funcs", tf);
                            rootScope.Functions[fname] = tf;
                            rootScope.FuncDecls[fname] = fd;
                            cuFuncs.Add((fd, sm));
                        }
                    }
                    else if (m is TypedefDeclarationSyntax td)
                    {
                        string tname = td.Name.ValueText;
                        var ti = ResolveDataType(td.Type, rootScope, design, sm);
                        if (ti.Typespec is not null)
                        {
                            ti.Typespec.SetString("VpiName", tname);
                            design.AddListRef("Typespecs", ti.Typespec);
                        }
                        rootScope.Typedefs[tname] = ti;
                    }
                    else if (m is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd })
                    {
                        var explicitTypeInfo = ResolveExplicitParamType(pd.Type, rootScope);
                        (uint Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            if (explicitTypeInfo is { PackedDims.Length: >= 2 } eti2)
                                rootScope.ParamPackedDims[pname] = eti2.PackedDims;
                            if (EvalConstArrayParam(pd, decl, rootScope) is { } carr)
                            {
                                rootScope.ConstArrays[pname] = carr;
                                continue;
                            }
                            if (decl.Initializer?.Expr is { } ie)
                            {
                                if (EvalConstString(ie, rootScope) is string sv)
                                {
                                    rootScope.StringParams[pname] = sv;
                                    continue;
                                }
                                if (EvalConstStructParam(pd.Type, ie, rootScope) is { } stVal)
                                {
                                    rootScope.Params[pname] = stVal.Full.ToI64();
                                    rootScope.WideParams[pname] = stVal.Full;
                                    foreach (var (fname, fb) in stVal.Fields)
                                    {
                                        string fk = $"{pname}.{fname}";
                                        rootScope.Params[fk] = fb.ToI64();
                                        rootScope.WideParams[fk] = fb;
                                    }
                                    continue;
                                }
                                if (EvalConstBits(ie, rootScope, null, 0) is ConstBits bv)
                                {
                                    var cb = CoerceParamBits(ie, bv, explicitWs);
                                    rootScope.Params[pname] = cb.ToI64();
                                    rootScope.WideParams[pname] = cb;
                                    continue;
                                }
                            }
                            long val = decl.Initializer?.Expr is { } ie2 ? EvalConst(ie2, rootScope) ?? 0 : 0;
                            rootScope.Params[pname] = val;
                            if (explicitWs is (uint ew, bool es))
                                rootScope.WideParams[pname] = ConstBits.FromI64(val, ew, es);
                        }
                    }
                }
            }
            foreach (var (cuFd, cuSm) in cuFuncs)
                ElaborateFunctionBody(cuFd, rootScope, cuSm);

            List<string> tops = [];
            List<string> bindWrappers = [];
            foreach (var name in moduleOrder)
            {
                var def = modules[name];
                CollectBindsInMembers(def.Syntax.Members.Items, def.Sm);
                if (options.AutoElaborateBindWrappers && IsPortlessBindWrapper(name, def.Syntax))
                {
                    bindWrappers.Add(name);
                }
            }

            if (options.TopModule.Length > 0)
            {
                if (!modules.ContainsKey(options.TopModule))
                {
                    AddError($"top module '{options.TopModule}' not found");
                    return new ElaborationResult(db, db.Errors);
                }
                tops.Add(options.TopModule);
            }
            else
            {
                var instantiated = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (_, def) in modules)
                    CollectInstantiated(def.Syntax.Members.Items, instantiated);
                foreach (var be in bindEntries)
                    instantiated.Add(be.Instantiation.Type.ValueText);
                List<string> uninst = [];
                foreach (var name in moduleOrder)
                    if (!instantiated.Contains(name) && !bindWrappers.Contains(name)) uninst.Add(name);
                foreach (var name in uninst)
                    if (!HasRequiredParam(modules[name].Syntax)) tops.Add(name);
                if (tops.Count == 0) tops.AddRange(uninst);
                if (tops.Count == 0 && moduleOrder.Count > 0)
                    tops.Add(moduleOrder[^1]);
            }

            IReadOnlyDictionary<string, long> topOverrides =
                options.ParamOverrides ?? (IReadOnlyDictionary<string, long>)new Dictionary<string, long>();
            foreach (var topName in tops)
            {
                var inst = ElaborateModule(modules[topName], topName, topName, isTop: true, design,
                    topOverrides, [], 0);
                if (inst is not null)
                {
                    design.AddListRef("TopModules", inst);
                    design.AddListRef("AllModules", inst);
                }
            }

            foreach (var bwName in bindWrappers)
            {
                if (tops.Contains(bwName)) continue;
                var bwInst = ElaborateModule(modules[bwName], bwName, bwName, isTop: false, design,
                    new Dictionary<string, long>(), [], 0);
                if (bwInst is not null)
                {
                    design.AddListRef("AllModules", bwInst);
                }
            }

            return new ElaborationResult(db, db.Errors);
        }

        private static bool IsPortlessModule(ModuleDeclarationSyntax mod)
        {
            var ports = mod.Header.Ports;
            if (ports is null) return true;
            if (ports is AnsiPortListSyntax apl) return !apl.Ports.Nodes.Any();
            if (ports is NonAnsiPortListSyntax napl) return !napl.Ports.Nodes.Any();
            return false;
        }

        private static bool HasBindDirective(IReadOnlyList<MemberSyntax> members)
        {
            foreach (var m in members)
            {
                if (m is BindDirectiveSyntax) return true;
                if (m is GenerateRegionSyntax gr && HasBindDirective(gr.Members.Items)) return true;
                if (m is GenerateBlockSyntax gb && HasBindDirective(gb.Members.Items)) return true;
            }
            return false;
        }

        private static bool HasHierarchyInst(IReadOnlyList<MemberSyntax> members)
        {
            foreach (var m in members)
            {
                if (m is HierarchyInstantiationSyntax) return true;
                if (m is GenerateRegionSyntax gr && HasHierarchyInst(gr.Members.Items)) return true;
                if (m is GenerateBlockSyntax gb && HasHierarchyInst(gb.Members.Items)) return true;
            }
            return false;
        }

        private static bool IsPortlessBindWrapper(string name, ModuleDeclarationSyntax mod)
        {
            if (!IsPortlessModule(mod)) return false;
            if (name.EndsWith("_bind_fpv", StringComparison.Ordinal) || name.EndsWith("_bind", StringComparison.Ordinal))
                return true;
            return HasBindDirective(mod.Members.Items) && !HasHierarchyInst(mod.Members.Items);
        }

        private static bool HasRequiredParam(ModuleDeclarationSyntax mod)
        {
            if (mod.Header.Parameters is null) return false;
            foreach (var pnode in mod.Header.Parameters.Declarations.Nodes)
            {
                if (pnode is ParameterDeclarationSyntax pd)
                {
                    if (pd.Keyword.Kind == TokenKind.LocalParamKeyword) continue;
                    foreach (var d in pd.Declarators.Nodes)
                        if (d.Initializer is null) return true;
                }
                else if (pnode is TypeParameterDeclarationSyntax tpd)
                {
                    if (tpd.Keyword.Kind == TokenKind.LocalParamKeyword) continue;
                    foreach (var d in tpd.Declarators.Nodes)
                        if (d.Assignment is null) return true;
                }
            }
            return false;
        }

        private void CollectBindDirective(BindDirectiveSyntax bd, SourceManager sm)
        {
            if (bd.Instantiation is not HierarchyInstantiationSyntax hi) return;
            string raw = ExtractNameText(bd.Target);
            string tgt = raw;
            int dot = raw.LastIndexOf('.');
            if (dot >= 0) tgt = raw[(dot + 1)..];
            if (tgt.Length == 0) return;
            bindEntries.Add(new BindEntry(tgt, raw, hi, sm));
        }

        private void CollectBindsInMembers(IReadOnlyList<MemberSyntax> members, SourceManager sm)
        {
            foreach (var m in members)
            {
                if (m is BindDirectiveSyntax bd) CollectBindDirective(bd, sm);
                else if (m is GenerateRegionSyntax gr) CollectBindsInMembers(gr.Members.Items, sm);
                else if (m is GenerateBlockSyntax gb) CollectBindsInMembers(gb.Members.Items, sm);
            }
        }

        private static void CollectInstantiated(IReadOnlyList<MemberSyntax> members, HashSet<string> outSet)
        {
            foreach (var m in members)
            {
                switch (m)
                {
                    case HierarchyInstantiationSyntax hi:
                        outSet.Add(hi.Type.ValueText);
                        break;
                    case GenerateRegionSyntax gr:
                        CollectInstantiated(gr.Members.Items, outSet);
                        break;
                    case GenerateBlockSyntax gb:
                        CollectInstantiated(gb.Members.Items, outSet);
                        break;
                    case LoopGenerateSyntax lg:
                        CollectInstantiated([lg.Block], outSet);
                        break;
                    case IfGenerateSyntax ig:
                        CollectInstantiated([ig.Block], outSet);
                        if (ig.ElseClause?.Clause is MemberSyntax em) CollectInstantiated([em], outSet);
                        break;
                    case CaseGenerateSyntax cg:
                        foreach (var item in cg.Items.Items)
                        {
                            if (item is StandardCaseItemSyntax sci && sci.Clause is MemberSyntax cm) CollectInstantiated([cm], outSet);
                            else if (item is DefaultCaseItemSyntax dci && dci.Clause is MemberSyntax dm) CollectInstantiated([dm], outSet);
                        }
                        break;
                }
            }
        }

        private static void SetLoc(UhdmNode node, SyntaxNode? syn, SourceManager sm)
        {
            if (syn is null) return;
            if (syn.FirstToken() is { } first && first.Location.Valid)
            {
                node.File = sm.GetFileName(first.Location);
                node.LineNo = (uint)sm.GetLineNumber(first.Location);
                node.ColumnNo = (ushort)sm.GetColumnNumber(first.Location);
            }
            if (syn.LastToken() is { } last && last.Location.Valid)
            {
                node.EndLineNo = (uint)sm.GetLineNumber(last.Location);
                node.EndColumnNo = (ushort)(sm.GetColumnNumber(last.Location) + last.RawText.Length);
            }
        }

        private static void SetLoc(UhdmNode node, Token tok, SourceManager sm)
        {
            if (!tok.Location.Valid) return;
            node.File = sm.GetFileName(tok.Location);
            node.LineNo = (uint)sm.GetLineNumber(tok.Location);
            node.ColumnNo = (ushort)sm.GetColumnNumber(tok.Location);
            node.EndLineNo = node.LineNo;
            node.EndColumnNo = (ushort)(node.ColumnNo + tok.RawText.Length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long EvalClog2(long v) =>
            v <= 1 ? 0L : 64 - BitOperations.LeadingZeroCount((ulong)(v - 1));

        private static long? EvalPower(long baseVal, long exp)
        {
            if (exp == 0) return 1L;
            if (exp < 0)
            {
                if (baseVal == 1) return 1L;
                if (baseVal == -1) return (exp % 2 == 0) ? 1L : -1L;
                return 0L;
            }
            if (exp > 63 && baseVal is not (0 or 1 or -1)) return null;
            ulong result = 1;
            ulong b = unchecked((ulong)baseVal);
            ulong e = (ulong)exp;
            while (e > 0)
            {
                if ((e & 1UL) != 0) result *= b;
                e >>= 1;
                if (e > 0) b *= b;
            }
            return unchecked((long)result);
        }

        private void AttachAttributes(UhdmNode node, SyntaxList<AttributeInstanceSyntax> attrs, ScopeContext scope,
            SourceManager sm, out bool sawFullCase, out bool sawParallelCase)
        {
            sawFullCase = false;
            sawParallelCase = false;
            if (attrs.Items.Length == 0) return;
            foreach (var inst in attrs.Items)
            {
                foreach (var spec in inst.Specs.Nodes)
                {
                    string aname = spec.Name.ValueText;
                    if (aname.Length == 0) continue;
                    if (aname == "full_case") sawFullCase = true;
                    if (aname == "parallel_case") sawParallelCase = true;
                    var attr = db.Create(UhdmObjectType.Attribute);
                    attr.Parent = node;
                    SetLoc(attr, spec, sm);
                    attr.SetString("VpiName", aname);
                    if (spec.Value?.Expr is { } ve)
                    {
                        if (EvalConst(ve, scope) is long cv)
                            attr.SetString("VpiValue", "INT:" + cv.ToString(CultureInfo.InvariantCulture));
                        else
                            attr.SetString("VpiValue", new SyntaxPrinter().Print(ve).ToString());
                    }
                    node.AddListRef("Attributes", attr);
                }
            }
        }

        private static ExpressionSyntax? UnwrapPropExpr(PropertyExprSyntax? p) =>
            p is SimplePropertyExprSyntax { Expr: SimpleSequenceExprSyntax seq } ? seq.Expr : null;

        private long? EvalConst(ExpressionSyntax? expr, ScopeContext scope)
        {
            if (expr is null || evalConstDepth > 32) return null;
            evalConstDepth++;
            try
            {
                return EvalConstInner(expr, scope);
            }
            finally
            {
                evalConstDepth--;
            }
        }

        private long? EvalConstInner(ExpressionSyntax expr, ScopeContext scope)
        {
            switch (expr)
            {
                case ParenthesizedExpressionSyntax pe:
                    return EvalConst(pe.Expression, scope);
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.IntegerLiteralExpression:
                    if (lit.Literal.IntValue?.AsUInt64() is ulong u) return unchecked((long)u);
                    return ParseIntText(lit.Literal.RawText);
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.UnbasedUnsizedLiteralExpression:
                    return lit.Literal.RawText switch { "'0" => 0L, "'1" => 1L, _ => null };
                case IntegerVectorExpressionSyntax vec:
                    return ParseVectorLiteral(vec);
                case IdentifierNameSyntax id:
                {
                    string nm = id.Identifier.ValueText;
                    if (TryLookupLetArgPop(nm, out var subst, out var tail))
                    {
                        letDepth++;
                        long? outV = subst is ExpressionSyntax se ? EvalConst(se, scope) : null;
                        letDepth--;
                        RestoreLetArgFrames(tail);
                        return outV;
                    }
                    if (scope.LookupDecl(nm) is { } decl && decl.ObjectType != UhdmObjectType.Parameter)
                        return null;
                    return scope.LookupParam(nm);
                }
                case ElementSelectExpressionSyntax:
                case IdentifierSelectNameSyntax:
                    return EvalConstBits(expr, scope, null, 0) is ConstBits sb ? sb.ToI64() : null;
                case MemberAccessExpressionSyntax:
                    return EvalConstBits(expr, scope, null, 0) is ConstBits mb ? mb.ToI64() : null;
                case ScopedNameSyntax { Left: SystemNameSyntax uLeft, Right: IdentifierNameSyntax uSym }
                    when uLeft.SystemIdentifier.ValueText == "$unit":
                    return rootScope.LookupParam(uSym.Identifier.ValueText);
                case ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym }:
                {
                    string pn = pkg.Identifier.ValueText, sn = sym.Identifier.ValueText;
                    EnsurePackageElaborated(pn);
                    if (pkgParams.TryGetValue(pn, out var pm) && pm.TryGetValue(sn, out long pv)) return pv;
                    return null;
                }
                case ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierSelectNameSyntax }:
                    return EvalConstBits(expr, scope, null, 0) is ConstBits ssb ? ssb.ToI64() : null;
                case ScopedNameSyntax:
                    return null;
                case CastExpressionSyntax castE:
                    return EvalConst(castE.Right.Expression, scope);
                case SignedCastExpressionSyntax scastE:
                    return EvalConst(scastE.Inner.Expression, scope);
                case PrefixUnaryExpressionSyntax un:
                    if (EvalConst(un.Operand, scope) is not long uv) return null;
                    return un.Kind switch
                    {
                        SyntaxKind.UnaryPlusExpression => uv,
                        SyntaxKind.UnaryMinusExpression => unchecked(-uv),
                        SyntaxKind.UnaryLogicalNotExpression => uv == 0 ? 1L : 0L,
                        SyntaxKind.UnaryBitwiseNotExpression => ~uv,
                        _ => null,
                    };
                case BinaryExpressionSyntax b:
                    if (b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression or SyntaxKind.CaseEqualityExpression or SyntaxKind.CaseInequalityExpression)
                    {
                        if (EvalConstString(b.Left, scope) is string ls && EvalConstString(b.Right, scope) is string rs)
                        {
                            bool eq = string.Equals(ls, rs, StringComparison.Ordinal);
                            bool isEq = b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.CaseEqualityExpression;
                            return (isEq ? eq : !eq) ? 1L : 0L;
                        }
                    }
                    if (EvalConst(b.Left, scope) is not long l) return null;
                    if (b.Kind == SyntaxKind.LogicalAndExpression && l == 0) return 0L;
                    if (b.Kind == SyntaxKind.LogicalOrExpression && l != 0) return 1L;
                    if (EvalConst(b.Right, scope) is not long r) return null;
                    return b.Kind switch
                    {
                        SyntaxKind.AddExpression => unchecked(l + r),
                        SyntaxKind.SubtractExpression => unchecked(l - r),
                        SyntaxKind.MultiplyExpression => unchecked(l * r),
                        SyntaxKind.DivideExpression => r != 0 ? (l == long.MinValue && r == -1 ? long.MinValue : l / r) : null,
                        SyntaxKind.ModExpression => r != 0 ? (l == long.MinValue && r == -1 ? 0L : l % r) : null,
                        SyntaxKind.PowerExpression => EvalPower(l, r),
                        SyntaxKind.BinaryAndExpression => l & r,
                        SyntaxKind.BinaryOrExpression => l | r,
                        SyntaxKind.BinaryXorExpression => l ^ r,
                        SyntaxKind.BinaryXnorExpression => ~(l ^ r),
                        SyntaxKind.LogicalAndExpression => (l != 0 && r != 0) ? 1L : 0L,
                        SyntaxKind.LogicalOrExpression => (l != 0 || r != 0) ? 1L : 0L,
                        SyntaxKind.LogicalImplicationExpression => (l == 0 || r != 0) ? 1L : 0L,
                        SyntaxKind.LogicalEquivalenceExpression => ((l != 0) == (r != 0)) ? 1L : 0L,
                        SyntaxKind.EqualityExpression or SyntaxKind.CaseEqualityExpression => l == r ? 1L : 0L,
                        SyntaxKind.InequalityExpression or SyntaxKind.CaseInequalityExpression => l != r ? 1L : 0L,
                        SyntaxKind.LessThanExpression => l < r ? 1L : 0L,
                        SyntaxKind.LessThanEqualExpression => l <= r ? 1L : 0L,
                        SyntaxKind.GreaterThanExpression => l > r ? 1L : 0L,
                        SyntaxKind.GreaterThanEqualExpression => l >= r ? 1L : 0L,
                        SyntaxKind.LogicalShiftLeftExpression or SyntaxKind.ArithmeticShiftLeftExpression when r is >= 0 and < 64 =>
                            unchecked((long)((ulong)l << (int)r)),
                        SyntaxKind.LogicalShiftRightExpression when r is >= 0 and < 64 =>
                            unchecked((long)((ulong)l >> (int)r)),
                        SyntaxKind.ArithmeticShiftRightExpression when r is >= 0 and < 64 => l >> (int)r,
                        _ => null,
                    };
                case ConditionalExpressionSyntax cond:
                    var c0 = cond.Predicate.Conditions.FirstNode;
                    if (c0 is null || EvalConst(c0.Expr, scope) is not long cv) return null;
                    return cv != 0 ? EvalConst(cond.Left, scope) : EvalConst(cond.Right, scope);
                case InvocationExpressionSyntax inv:
                {
                    if (inv.Left is ScopedNameSyntax { Left: IdentifierNameSyntax pkgId, Right: IdentifierNameSyntax fnId })
                    {
                        var tmp = new ScopeContext { Parent = rootScope };
                        ImportPackageInto(pkgId.Identifier.ValueText, "*", tmp);
                        if (tmp.LookupFuncDecl(fnId.Identifier.ValueText) is { } pkgFd)
                        {
                            var args = new List<long>();
                            if (inv.Arguments is not null)
                            {
                                foreach (var a in inv.Arguments.Parameters.Nodes)
                                {
                                    if (a is OrderedArgumentSyntax oaArg)
                                    {
                                        if (EvalConst(UnwrapPropExpr(oaArg.Expr), scope) is not long av) return null;
                                        args.Add(av);
                                    }
                                }
                            }
                            return EvalConstFunc(pkgFd, args, tmp, 0);
                        }
                    }
                    string fn = inv.Left switch
                    {
                        SystemNameSyntax sn2 => sn2.SystemIdentifier.ValueText,
                        IdentifierNameSyntax id2 => id2.Identifier.ValueText,
                        _ => string.Empty,
                    };
                    var arg0 = inv.Arguments?.Parameters.FirstNode;
                    var inner0 = arg0 is OrderedArgumentSyntax oa ? UnwrapPropExpr(oa.Expr) : null;
                    if (fn == "$clog2" && inner0 is not null)
                        return EvalConst(inner0, scope) is long cv2 ? EvalClog2(cv2) : null;
                    if (fn == "$bits" && inner0 is not null)
                        return EvalBitsOfExpr(inner0, scope);
                    if (fn is "$left" or "$right" or "$high" or "$low" or "$size" or "$increment" or "$dimensions" or "$unpacked_dimensions"
                        && inner0 is IdentifierNameSyntax idQ)
                    {
                        string nm = idQ.Identifier.ValueText;
                        long dimIdx = 1;
                        var arg1 = inv.Arguments?.Parameters.Nodes.Skip(1).FirstOrDefault();
                        if (arg1 is OrderedArgumentSyntax oaDim && EvalConst(UnwrapPropExpr(oaDim.Expr), scope) is long dVal && dVal >= 1)
                            dimIdx = dVal;
                        if (scope.LookupConstArray(nm) is { } carr && carr.Dims.Length > 0)
                        {
                            if (fn == "$unpacked_dimensions") return carr.Dims.Length;
                            if (fn == "$dimensions") return carr.Dims.Length + (carr.ElemWidth > 1 ? 1 : 0);
                            if (dimIdx >= 1 && dimIdx <= carr.Dims.Length)
                            {
                                var d = carr.Dims[dimIdx - 1];
                                return fn switch
                                {
                                    "$left" => d.Left,
                                    "$right" => d.Right,
                                    "$high" => Math.Max(d.Left, d.Right),
                                    "$low" => d.Low,
                                    "$size" => d.Length,
                                    "$increment" => d.Left >= d.Right ? 1L : -1L,
                                    _ => null,
                                };
                            }
                        }
                        if (scope.LookupArrayDims(nm) is ArrayDimInfo adi && adi.Dims.Length > 0)
                        {
                            if (fn == "$unpacked_dimensions") return adi.Dims.Length;
                            if (fn == "$dimensions")
                            {
                                bool hasPacked = scope.LookupDeclType(nm) is TypeInfo dti2 && dti2.Width > 1;
                                return adi.Dims.Length + (hasPacked ? 1 : 0);
                            }
                            if (dimIdx >= 1 && dimIdx <= adi.Dims.Length)
                            {
                                var d = adi.Dims[dimIdx - 1];
                                return fn switch
                                {
                                    "$left" => d.Left,
                                    "$right" => d.Right,
                                    "$high" => Math.Max(d.Left, d.Right),
                                    "$low" => d.Low,
                                    "$size" => d.Length,
                                    "$increment" => d.Left >= d.Right ? 1L : -1L,
                                    _ => null,
                                };
                            }
                        }
                        if ((scope.LookupDeclType(nm) ?? scope.LookupTypedef(nm)) is TypeInfo ti)
                        {
                            if (fn == "$unpacked_dimensions") return 0L;
                            if (fn == "$dimensions") return ti.PackedDims is { Length: > 0 } ? ti.PackedDims.Length : (ti.Width > 1 ? 1L : 0L);
                            long ql = ti.HasExplicitRange ? ti.Left : Math.Max(0, ti.Width - 1);
                            long qr = ti.HasExplicitRange ? ti.Right : 0;
                            if (ti.PackedDims is { Length: > 0 } pds && dimIdx >= 1 && dimIdx <= pds.Length)
                            {
                                ql = pds[dimIdx - 1].Left;
                                qr = pds[dimIdx - 1].Right;
                            }
                            return fn switch
                            {
                                "$left" => ql,
                                "$right" => qr,
                                "$high" => Math.Max(ql, qr),
                                "$low" => Math.Min(ql, qr),
                                "$size" => Math.Abs(ql - qr) + 1,
                                "$increment" => ql >= qr ? 1L : -1L,
                                _ => null,
                            };
                        }
                    }
                    if (fn is "$signed" or "$unsigned" && inner0 is not null)
                        return EvalConst(inner0, scope);
                    if (fn == "$countones" && inner0 is not null && EvalConst(inner0, scope) is long coVal)
                        return System.Numerics.BitOperations.PopCount(unchecked((ulong)coVal));
                    if (fn == "$onehot" && inner0 is not null && EvalConst(inner0, scope) is long ohVal)
                        return System.Numerics.BitOperations.PopCount(unchecked((ulong)ohVal)) == 1 ? 1L : 0L;
                    if (fn == "$onehot0" && inner0 is not null && EvalConst(inner0, scope) is long oh0Val)
                        return System.Numerics.BitOperations.PopCount(unchecked((ulong)oh0Val)) <= 1 ? 1L : 0L;
                    if (fn.Length > 0 && fn[0] != '$' && scope.LookupFuncDecl(fn) is { } fdecl)
                    {
                        var args = new List<long>();
                        if (inv.Arguments is not null)
                        {
                            foreach (var a in inv.Arguments.Parameters.Nodes)
                            {
                                if (a is OrderedArgumentSyntax oaArg)
                                {
                                    if (EvalConst(UnwrapPropExpr(oaArg.Expr), scope) is not long av) return null;
                                    args.Add(av);
                                }
                            }
                        }
                        return EvalConstFunc(fdecl, args, scope, 0);
                    }
                    return null;
                }
                default:
                    return null;
            }
        }

        private long? EvalBitsOfExpr(ExpressionSyntax? expr, ScopeContext scope)
        {
            if (expr is null) return null;
            if (expr is IdentifierNameSyntax id)
            {
                string nm = id.Identifier.ValueText;
                if (scope.LookupConstArray(nm) is { } carr)
                    return (long)carr.ElemWidth * carr.Elems.Length;
                if (scope.LookupArrayDims(nm) is ArrayDimInfo ad)
                {
                    long ew = scope.LookupDeclType(nm) is TypeInfo dti0 ? dti0.Width : 1;
                    return ew * ad.TotalDepth;
                }
                if (scope.LookupDeclType(nm) is TypeInfo dti) return dti.Width;
                if (scope.LookupTypedef(nm) is TypeInfo tdi) return tdi.Width;
                if (scope.LookupWideParam(nm) is ConstBits wb) return wb.Width;
                if (scope.LookupParam(nm) is not null) return 32L;
                return null;
            }
            if (expr is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym })
            {
                string pn = pkg.Identifier.ValueText, sn = sym.Identifier.ValueText;
                EnsurePackageElaborated(pn);
                if (pkgTypedefs.TryGetValue(pn, out var tm) && tm.TryGetValue(sn, out var td2)) return td2.Width;
                if (pkgConstArrays.TryGetValue(pn, out var cm) && cm.TryGetValue(sn, out var ca2))
                    return (long)ca2.ElemWidth * ca2.Elems.Length;
                if (pkgWideParams.TryGetValue(pn, out var wm) && wm.TryGetValue(sn, out var wb2)) return wb2.Width;
                if (pkgParams.TryGetValue(pn, out var pm) && pm.ContainsKey(sn)) return 32L;
                return TryEvalConstBits(expr, scope, null, 0, out var scb) ? scb.Width : null;
            }
            if (expr is DataTypeSyntax dt)
            {
                var tmpScope = new ScopeContext { Parent = scope };
                var ti = ResolveDataType(dt, tmpScope, null, new SourceManager());
                return ti.Width;
            }
            if (expr is ParenthesizedExpressionSyntax pe)
                return EvalBitsOfExpr(pe.Expression, scope);
            if (expr is CastExpressionSyntax ce)
            {
                if (EvalConst(ce.Left, scope) is long cw && cw > 0) return cw;
                return EvalBitsOfExpr(ce.Left, scope);
            }
            if (expr is MemberAccessExpressionSyntax ma)
            {
                var parts = new List<string>();
                if (CollectDottedPartsEval(expr, scope, parts) && parts.Count >= 2)
                {
                    string dotted = string.Join('.', parts);
                    if (scope.LookupDeclType(dotted) is TypeInfo dti) return dti.Width;
                    if (scope.TryLookupWideParam(dotted, out var wb)) return wb.Width;
                }
                if (ResolveExprStructTypespec(ma.Left, scope) is { } ts &&
                    FindStructMemberRange(ts, ma.Name.ValueText) is (uint hi, uint lo, _))
                {
                    return (long)(hi - lo + 1);
                }
                return null;
            }
            return TryEvalConstBits(expr, scope, null, 0, out var cb) ? cb.Width : null;
        }

        private string? EvalConstString(ExpressionSyntax? expr, ScopeContext scope) => expr switch
        {
            null => null,
            ParenthesizedExpressionSyntax pe => EvalConstString(pe.Expression, scope),
            LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.StringLiteralExpression => lit.Literal.ValueText,
            IdentifierNameSyntax id => scope.LookupStringParam(id.Identifier.ValueText),
            ConditionalExpressionSyntax cond =>
                cond.Predicate.Conditions.FirstNode is { } c0 && EvalConst(c0.Expr, scope) is long cv
                    ? (cv != 0 ? EvalConstString(cond.Left, scope) : EvalConstString(cond.Right, scope))
                    : null,
            _ => null,
        };

        private static ConstBits? ParseVectorLiteralBits(IntegerVectorExpressionSyntax vec)
        {
            uint width = 32;
            if (!vec.Size.IsEmpty && ParseIntText(vec.Size.RawText) is long sv && sv > 0)
                width = (uint)sv;
            bool isSigned = false;
            int radix = 10;
            foreach (char ch in vec.Base.RawText)
            {
                char lc = char.ToLowerInvariant(ch);
                if (lc == 's') isSigned = true;
                else if (lc == 'b') radix = 2;
                else if (lc == 'o') radix = 8;
                else if (lc == 'd') radix = 10;
                else if (lc == 'h') radix = 16;
            }
            var acc = ConstBits.Zero(width, isSigned);
            var rad = ConstBits.FromU64((ulong)radix, width, false);
            foreach (char ch in vec.Value.RawText)
            {
                if (ch == '_') continue;
                char lc = char.ToLowerInvariant(ch);
                int d = lc is >= '0' and <= '9' ? lc - '0' : lc is >= 'a' and <= 'f' ? lc - 'a' + 10 : -1;
                if (d < 0 || d >= radix) return null;
                if (radix == 2)
                {
                    acc = acc.Shl(1);
                    if (d != 0) acc.SetBit(0, true);
                }
                else if (radix == 8)
                {
                    acc = acc.Shl(3);
                    if (acc.Nw > 0) acc = ConstBits.BitOr(acc, ConstBits.FromU64((ulong)d, width, isSigned));
                }
                else if (radix == 16)
                {
                    acc = acc.Shl(4);
                    if (acc.Nw > 0) acc = ConstBits.BitOr(acc, ConstBits.FromU64((ulong)d, width, isSigned));
                }
                else
                {
                    var dBits = ConstBits.FromU64((ulong)d, width, false);
                    var prod = ConstBits.Mul(acc, rad);
                    acc = ConstBits.Add(prod, dBits);
                }
            }
            acc.IsSigned = isSigned;
            acc.MaskTop();
            return acc;
        }

        private sealed class ConstEvalFrame
        {
            public readonly Dictionary<string, ConstBits> Vars = [];
            public readonly Dictionary<string, LocalConstArray> Arrays = [];
        }

        private (uint Width, bool IsSigned) ResolveTypeWidthConst(DataTypeSyntax? dt, ScopeContext scope) => dt switch
        {
            null => (1u, false),
            IntegerTypeSyntax { Kind: SyntaxKind.IntegerType or SyntaxKind.IntType } it =>
                (32u, it.Signing.Kind != TokenKind.UnsignedKeyword),
            IntegerTypeSyntax { Kind: SyntaxKind.ByteType } it =>
                (8u, it.Signing.Kind != TokenKind.UnsignedKeyword),
            IntegerTypeSyntax { Kind: SyntaxKind.ShortIntType } it =>
                (16u, it.Signing.Kind != TokenKind.UnsignedKeyword),
            IntegerTypeSyntax { Kind: SyntaxKind.LongIntType } it =>
                (64u, it.Signing.Kind != TokenKind.UnsignedKeyword),
            IntegerTypeSyntax { Kind: SyntaxKind.TimeType } it =>
                (64u, it.Signing.Kind == TokenKind.SignedKeyword),
            IntegerTypeSyntax ivt => ComputePackedDimsWidth(ivt.Dimensions, ivt.Signing.Kind == TokenKind.SignedKeyword, scope),
            ImplicitTypeSyntax imp => imp.Dimensions.Items.Length == 0
                ? (1u, imp.Signing.Kind == TokenKind.SignedKeyword)
                : ComputePackedDimsWidth(imp.Dimensions, imp.Signing.Kind == TokenKind.SignedKeyword, scope),
            NamedTypeSyntax nt => ResolveNamedTypeWidthConst(nt, scope),
            _ => (32u, false),
        };

        private (uint Width, bool IsSigned) ResolveNamedTypeWidthConst(NamedTypeSyntax nt, ScopeContext scope)
        {
            if (scope.LookupTypedef(ExtractNameText(nt.Name)) is TypeInfo td)
                return ((uint)Math.Max(1L, td.Width), td.IsSigned);
            if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym })
            {
                string pn = pkg.Identifier.ValueText, sn = sym.Identifier.ValueText;
                EnsurePackageElaborated(pn);
                if (pkgTypedefs.TryGetValue(pn, out var tm) && tm.TryGetValue(sn, out var ptd))
                    return ((uint)Math.Max(1L, ptd.Width), ptd.IsSigned);
            }
            return (32u, false);
        }

        private (uint Width, bool IsSigned) ComputePackedDimsWidth(SyntaxList<VariableDimensionSyntax> dims, bool isSigned, ScopeContext scope)
        {
            long w = 1;
            foreach (var dim in dims.Items)
            {
                if (EvalDimRange(dim, scope) is (long l, long r))
                    w *= Math.Abs(l - r) + 1;
            }
            return ((uint)Math.Max(1L, w), isSigned);
        }

        private enum ConstFlow { Normal, Return, Break, Continue, Abort }

        private static ConstBits StringToConstBits(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            uint width = (uint)Math.Max(bytes.Length * 8, 1);
            var acc = ConstBits.Zero(width, false);
            foreach (byte b in bytes)
            {
                acc = acc.Shl(8);
                acc.OrLowBits(b);
            }
            return acc;
        }

        private bool CollectDottedPartsEval(ExpressionSyntax? expr, ScopeContext scope, List<string> parts)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            switch (expr)
            {
                case SystemNameSyntax rootSn when rootSn.SystemIdentifier.ValueText == "$root":
                    parts.Add("$root");
                    return true;
                case KeywordNameSyntax { Kind: SyntaxKind.RootScope }:
                    parts.Add("$root");
                    return true;
                case IdentifierNameSyntax id:
                    parts.Add(id.Identifier.ValueText);
                    return true;
                case IdentifierSelectNameSyntax isn:
                {
                    string name = isn.Identifier.ValueText;
                    if (scope.LookupIfaceArray(name) is null) return false;
                    foreach (var sel in isn.Selectors.Items)
                    {
                        if (sel.Selector is BitSelectSyntax bs && EvalConst(bs.Expr, scope) is long idx)
                        {
                            name += $"[{idx}]";
                            continue;
                        }
                        return false;
                    }
                    parts.Add(name);
                    return true;
                }
                case ElementSelectExpressionSyntax es:
                {
                    if (!CollectDottedPartsEval(es.Left, scope, parts) || parts.Count == 0) return false;
                    if (scope.LookupIfaceArray(parts[^1]) is null) return false;
                    if (es.Select.Selector is BitSelectSyntax bs && EvalConst(bs.Expr, scope) is long idx)
                    {
                        parts[^1] += $"[{idx}]";
                        return true;
                    }
                    return false;
                }
                case MemberAccessExpressionSyntax ma:
                    if (!CollectDottedPartsEval(ma.Left, scope, parts)) return false;
                    parts.Add(ma.Name.ValueText);
                    return true;
                case ScopedNameSyntax sc when sc.Separator.Kind == TokenKind.Dot:
                    if (!CollectDottedPartsEval(sc.Left, scope, parts)) return false;
                    return CollectDottedPartsEval(sc.Right, scope, parts);
                default:
                    return false;
            }
        }

        private static bool CollectDottedParts(ExpressionSyntax? expr, List<string> parts)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            switch (expr)
            {
                case SystemNameSyntax rootSn when rootSn.SystemIdentifier.ValueText == "$root":
                    parts.Add("$root");
                    return true;
                case KeywordNameSyntax { Kind: SyntaxKind.RootScope }:
                    parts.Add("$root");
                    return true;
                case IdentifierNameSyntax id:
                    parts.Add(id.Identifier.ValueText);
                    return true;
                case MemberAccessExpressionSyntax ma:
                    if (!CollectDottedParts(ma.Left, parts)) return false;
                    parts.Add(ma.Name.ValueText);
                    return true;
                case ScopedNameSyntax sc when sc.Separator.Kind == TokenKind.Dot:
                    if (!CollectDottedParts(sc.Left, parts)) return false;
                    return CollectDottedParts(sc.Right, parts);
                default:
                    return false;
            }
        }

        private bool FillConstArrayPattern(ExpressionSyntax expr, uint elemW, bool elemS, UhdmNode? elemStructTs, ArrayDim[] dims,
            int dimIdx, int baseOff, ConstBits[] elems, ScopeContext scope)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            if (dimIdx >= dims.Length)
            {
                if (elemStructTs is not null && EvalConstStructByTs(elemStructTs, expr, scope, 0) is { } stVal)
                {
                    if (baseOff >= 0 && baseOff < elems.Length)
                        elems[baseOff] = stVal.Full.Resize(elemW, elemS);
                    return true;
                }
                if (EvalConstBits(expr, scope, null, 0) is ConstBits bv)
                {
                    if (baseOff >= 0 && baseOff < elems.Length)
                        elems[baseOff] = bv.Resize(elemW, elemS);
                    return true;
                }
                return false;
            }
            int dimLen = (int)Math.Max(1L, dims[dimIdx].Length);
            int stride = (int)dims[dimIdx].Stride;
            if (expr is AssignmentPatternExpressionSyntax ap)
            {
                if (ap.Pattern is SimpleAssignmentPatternSyntax sap)
                {
                    bool ok = true;
                    int i = 0;
                    foreach (var item in sap.Items.Nodes)
                    {
                        if (i >= dimLen) break;
                        if (!FillConstArrayPattern(item, elemW, elemS, elemStructTs, dims, dimIdx + 1, baseOff + i * stride, elems, scope))
                            ok = false;
                        i++;
                    }
                    return ok;
                }
                if (ap.Pattern is ReplicatedAssignmentPatternSyntax rap)
                {
                    long cntL = EvalConst(rap.CountExpr, scope) ?? 0;
                    int cnt = (int)Math.Max(0L, cntL);
                    var items = rap.Items.Nodes.ToList();
                    if (items.Count == 0) return false;
                    int idx = 0;
                    bool ok = true;
                    for (int c = 0; c < cnt && idx < dimLen; c++)
                    {
                        foreach (var item in items)
                        {
                            if (idx >= dimLen) break;
                            if (!FillConstArrayPattern(item, elemW, elemS, elemStructTs, dims, dimIdx + 1, baseOff + idx * stride, elems, scope))
                                ok = false;
                            idx++;
                        }
                    }
                    return ok;
                }
            }
            return false;
        }

        private (UhdmNode StructTs, uint ElemW, bool ElemS, List<(long L, long R)> Dims)? ResolvePackedStructArrayInfo(
            DataTypeSyntax? dt, ScopeContext scope)
        {
            if (dt is not NamedTypeSyntax nt) return null;
            UhdmNode? baseTs = null;
            SyntaxList<ElementSelectSyntax> sels = default;
            bool hasSels = false;
            if (nt.Name is IdentifierSelectNameSyntax isn)
            {
                if (scope.LookupTypedef(isn.Identifier.ValueText) is TypeInfo td)
                {
                    baseTs = td.Typespec;
                    sels = isn.Selectors;
                    hasSels = true;
                }
            }
            else if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierSelectNameSyntax isn2 })
            {
                string pn = pkg.Identifier.ValueText, sn = isn2.Identifier.ValueText;
                EnsurePackageElaborated(pn);
                if (pkgTypedefs.TryGetValue(pn, out var tm) && tm.TryGetValue(sn, out var td2))
                {
                    baseTs = td2.Typespec;
                    sels = isn2.Selectors;
                    hasSels = true;
                }
            }
            if (!hasSels || sels.Items.Length == 0 || UnwrapToStructTypespec(baseTs) is not { } sts) return null;
            uint ew = (uint)Math.Clamp(TypespecWidth(sts), 1L, 65536L);
            bool es = sts.GetFieldBool("VpiSigned");
            var dims = new List<(long L, long R)>(sels.Items.Length);
            foreach (var sel in sels.Items)
            {
                if (sel.Selector is RangeSelectSyntax rs)
                {
                    if (EvalConst(rs.Left, scope) is not long l || EvalConst(rs.Right, scope) is not long r) return null;
                    dims.Add((l, r));
                }
                else if (sel.Selector is BitSelectSyntax bs)
                {
                    if (EvalConst(bs.Expr, scope) is not long sz) return null;
                    dims.Add((0, Math.Max(0L, sz - 1)));
                }
                else return null;
            }
            return dims.Count > 0 ? (sts, ew, es, dims) : null;
        }

        private LocalConstArray? EvalConstArrayParam(ParameterDeclarationSyntax pd, DeclaratorSyntax decl, ScopeContext scope)
        {
            if (decl.Initializer?.Expr is not { } initExpr) return null;
            uint ew;
            bool es;
            UhdmNode? elemStructTs;
            List<(long L, long R)> rngs;
            if (decl.Dimensions.Items.Length > 0)
            {
                (ew, es) = ResolveTypeWidthConst(pd.Type, scope);
                elemStructTs = ResolveStructTypespecNode(pd.Type, scope);
                rngs = new List<(long L, long R)>(decl.Dimensions.Items.Length);
                foreach (var dim in decl.Dimensions.Items)
                {
                    if (EvalDimRange(dim, scope) is (long l, long r)) rngs.Add((l, r));
                    else return null;
                }
            }
            else if (ResolvePackedStructArrayInfo(pd.Type, scope) is { } psa)
            {
                elemStructTs = psa.StructTs;
                ew = psa.ElemW;
                es = psa.ElemS;
                rngs = psa.Dims;
            }
            else
            {
                return null;
            }
            var dims = new ArrayDim[rngs.Count];
            long stride = 1;
            for (int i = rngs.Count - 1; i >= 0; i--)
            {
                long l = rngs[i].L, r = rngs[i].R;
                long len = Math.Abs(l - r) + 1;
                dims[i] = new ArrayDim(l, r, Math.Min(l, r), len, stride);
                stride *= len;
                if (stride > 131072) return null;
            }
            var elems = new ConstBits[stride];
            Array.Fill(elems, ConstBits.Zero(ew, es));
            var arr = new LocalConstArray(ew, es, dims, elems, elemStructTs);
            return FillConstArrayPattern(initExpr, ew, es, elemStructTs, dims, 0, 0, arr.Elems, scope) ? arr : null;
        }

        private (uint Width, bool IsSigned, (long Left, long Right)[] PackedDims)? ResolveExplicitParamType(DataTypeSyntax? dt, ScopeContext scope)
        {
            switch (dt)
            {
                case null:
                case ImplicitTypeSyntax imp0 when imp0.Dimensions.Items.Length == 0 && imp0.Signing.IsEmpty:
                    return null;
                case IntegerTypeSyntax it:
                {
                    var (w, sg) = ResolveTypeWidthConst(dt, scope);
                    var pdims = new List<(long Left, long Right)>(it.Dimensions.Items.Length);
                    foreach (var d in it.Dimensions.Items)
                        if (EvalDimRange(d, scope) is (long l, long r)) pdims.Add((l, r));
                    return (w, sg, [.. pdims]);
                }
                case ImplicitTypeSyntax imp:
                {
                    var (w, sg) = ResolveTypeWidthConst(dt, scope);
                    var pdims = new List<(long Left, long Right)>(imp.Dimensions.Items.Length);
                    foreach (var d in imp.Dimensions.Items)
                        if (EvalDimRange(d, scope) is (long l, long r)) pdims.Add((l, r));
                    return (w, sg, [.. pdims]);
                }
                case NamedTypeSyntax nt:
                {
                    TypeInfo? td = null;
                    if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym })
                    {
                        string pn = pkg.Identifier.ValueText, sn = sym.Identifier.ValueText;
                        EnsurePackageElaborated(pn);
                        if (pkgTypedefs.TryGetValue(pn, out var m) && m.TryGetValue(sn, out var ptd)) td = ptd;
                    }
                    else
                    {
                        td = scope.LookupTypedef(ExtractNameText(nt.Name));
                    }
                    if (td is not TypeInfo t) return null;
                    uint w = (uint)Math.Clamp(t.Width, 1L, 65536L);
                    return (w, t.IsSigned, t.PackedDims ?? []);
                }
                default:
                    return null;
            }
        }

        private static ConstBits CoerceParamBits(ExpressionSyntax? expr, ConstBits bv, (uint Width, bool IsSigned)? explicitTy)
        {
            if (explicitTy is not (uint tw, bool ts)) return bv;
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            if (expr is LiteralExpressionSyntax { Kind: SyntaxKind.UnbasedUnsizedLiteralExpression } lit && lit.Literal.RawText == "'1")
                return ConstBits.Ones(tw, ts);
            return bv.Resize(tw, ts);
        }

        private static UhdmNode? UnwrapRefTypespec(UhdmNode? ts)
        {
            for (int i = 0; i < 8 && ts is not null; i++)
            {
                if (ts.ObjectType == UhdmObjectType.RefTypespec)
                    ts = ts.GetFieldRef("Actual_typespec");
                else
                    break;
            }
            return ts;
        }

        private static long TypespecWidth(UhdmNode? ts)
        {
            ts = UnwrapRefTypespec(ts);
            if (ts is null) return 1;
            switch (ts.ObjectType)
            {
                case UhdmObjectType.ByteTypespec: return 8;
                case UhdmObjectType.ShortIntTypespec: return 16;
                case UhdmObjectType.IntTypespec:
                case UhdmObjectType.IntegerTypespec: return 32;
                case UhdmObjectType.LongIntTypespec:
                case UhdmObjectType.TimeTypespec: return 64;
                case UhdmObjectType.EnumTypespec:
                    return TypespecWidth(ts.GetFieldRef("Base_typespec"));
                case UhdmObjectType.StructTypespec:
                {
                    long total = 0;
                    foreach (var m in ts.GetFieldList("Members"))
                        total += TypespecWidth(m.GetFieldRef("Typespec"));
                    return Math.Max(1, total);
                }
                case UhdmObjectType.UnionTypespec:
                {
                    long maxW = 0;
                    foreach (var m in ts.GetFieldList("Members"))
                        maxW = Math.Max(maxW, TypespecWidth(m.GetFieldRef("Typespec")));
                    return Math.Max(1, maxW);
                }
                case UhdmObjectType.ArrayTypespec:
                {
                    long elemW = TypespecWidth(ts.GetFieldRef("Elem_typespec"));
                    long cnt = 1;
                    foreach (var r in ts.GetFieldList("Ranges"))
                    {
                        long sz = r.GetFieldInt("VpiSize");
                        if (sz > 0) cnt *= sz;
                    }
                    return Math.Max(1, elemW * cnt);
                }
                default:
                {
                    var ranges = ts.GetFieldList("Ranges");
                    if (ranges.Count == 0) return 1;
                    long total = 1;
                    foreach (var r in ranges)
                    {
                        long sz = r.GetFieldInt("VpiSize");
                        if (sz > 0) total *= sz;
                    }
                    return Math.Max(1, total);
                }
            }
        }

        private UhdmNode? UnwrapToStructTypespec(UhdmNode? ts)
        {
            for (int i = 0; i < 8 && ts is not null; i++)
            {
                ts = UnwrapRefTypespec(ts);
                if (ts is null) return null;
                if (ts.ObjectType is UhdmObjectType.StructTypespec or UhdmObjectType.UnionTypespec) return ts;
                if (ts.ObjectType == UhdmObjectType.ArrayTypespec)
                {
                    if (ts.GetFieldRef("Elem_typespec") is { } et) { ts = et; continue; }
                    return elemStructTsByTs.TryGetValue(ts, out var ests) ? ests : null;
                }
                if (ts.GetFieldRef("Base_typespec") is { } bt)
                {
                    ts = bt;
                    continue;
                }
                return elemStructTsByTs.TryGetValue(ts, out var bsts) ? bsts : null;
            }
            return null;
        }

        private UhdmNode? ResolveStructTypespecNode(DataTypeSyntax? dt, ScopeContext scope)
        {
            UhdmNode? ts = null;
            if (dt is NamedTypeSyntax nt)
            {
                if (nt.Name is IdentifierNameSyntax id)
                    ts = scope.LookupTypedef(id.Identifier.ValueText)?.Typespec;
                else if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax p, Right: IdentifierNameSyntax s })
                {
                    string pn = p.Identifier.ValueText, sn = s.Identifier.ValueText;
                    EnsurePackageElaborated(pn);
                    if (pkgTypedefs.TryGetValue(pn, out var m) && m.TryGetValue(sn, out var td)) ts = td.Typespec;
                }
            }
            else if (dt is StructUnionTypeSyntax { Kind: SyntaxKind.StructType } su)
            {
                ts = ResolveDataType(su, scope, null, new SourceManager()).Typespec;
            }
            return UnwrapToStructTypespec(ts);
        }

        private (ConstBits Full, List<(string Field, ConstBits Value)> Fields)? EvalConstStructByTs(
            UhdmNode tsNode, ExpressionSyntax initExpr, ScopeContext scope, int depth)
        {
            if (depth > 8) return null;
            ExpressionSyntax curExpr = initExpr;
            while (curExpr is ParenthesizedExpressionSyntax pe) curExpr = pe.Expression;
            bool isUnion = tsNode.ObjectType == UhdmObjectType.UnionTypespec;
            var members = tsNode.GetFieldList("Members");
            if (members.Count == 0) return null;

            var memInfo = new List<(string Name, uint Width, bool Signed, UhdmNode? Typespec)>(members.Count);
            uint totalW = 0;
            foreach (var m in members)
            {
                string mname = m.GetFieldString("VpiName");
                var mts = UnwrapRefTypespec(m.GetFieldRef("Typespec"));
                uint mw = mts is not null ? (uint)Math.Clamp(TypespecWidth(mts), 1L, 65536L) : 1u;
                bool msg = mts is not null && mts.GetFieldBool("VpiSigned");
                if (isUnion) totalW = Math.Max(totalW, mw);
                else totalW += mw;
                memInfo.Add((mname, mw, msg, mts));
            }
            if (totalW == 0 || totalW > 65536) return null;

            var fields = new List<(string Field, ConstBits Value)>();
            if (curExpr is AssignmentPatternExpressionSyntax ap)
            {
                var namedMap = new Dictionary<string, ExpressionSyntax>(StringComparer.Ordinal);
                var posList = new List<ExpressionSyntax>();
                ExpressionSyntax? defExpr = null;
                if (ap.Pattern is StructuredAssignmentPatternSyntax sap)
                {
                    foreach (var item in sap.Items.Nodes)
                    {
                        if (item.Key is IdentifierNameSyntax kid)
                            namedMap[kid.Identifier.ValueText] = item.Expr;
                        else
                            defExpr = item.Expr;
                    }
                }
                else if (ap.Pattern is SimpleAssignmentPatternSyntax smp)
                {
                    foreach (var item in smp.Items.Nodes) posList.Add(item);
                }
                else return null;

                var full = ConstBits.Zero(totalW, false);
                if (isUnion)
                {
                    (string Name, uint Width, bool Signed, UhdmNode? Typespec)? chosenMi = null;
                    ExpressionSyntax? chosenExpr = null;
                    foreach (var mi in memInfo)
                    {
                        if (mi.Name.Length > 0 && namedMap.TryGetValue(mi.Name, out var ne))
                        {
                            chosenMi = mi;
                            chosenExpr = ne;
                            break;
                        }
                    }
                    if (chosenMi is null && memInfo.Count > 0)
                    {
                        var e = posList.Count > 0 ? posList[0] : defExpr;
                        if (e is not null) { chosenMi = memInfo[0]; chosenExpr = e; }
                    }
                    if (chosenMi is { } cm && chosenExpr is not null)
                    {
                        var subTs = UnwrapToStructTypespec(cm.Typespec);
                        ConstBits mbits;
                        if (subTs is not null && EvalConstStructByTs(subTs, chosenExpr, scope, depth + 1) is { } subRes)
                        {
                            mbits = subRes.Full.Resize(cm.Width, cm.Signed);
                        }
                        else
                        {
                            var bv = EvalConstBits(chosenExpr, scope, null, 0) ?? ConstBits.Zero(cm.Width, cm.Signed);
                            mbits = CoerceParamBits(chosenExpr, bv, (cm.Width, cm.Signed));
                        }
                        for (uint b = 0; b < cm.Width; b++)
                            if (mbits.GetBit(b)) full.SetBit(b, true);
                    }
                    foreach (var (mname, mw, msg, mts) in memInfo)
                    {
                        var mbits = ConstBits.Zero(mw, msg);
                        for (uint b = 0; b < mw; b++)
                            if (full.GetBit(b)) mbits.SetBit(b, true);
                        if (mname.Length > 0)
                        {
                            if (UnwrapToStructTypespec(mts) is { } subTs)
                                CollectStructSubfields(subTs, in mbits, mname, fields, depth + 1);
                            fields.Add((mname, mbits));
                        }
                    }
                    return (full, fields);
                }
                uint hi = totalW;
                for (int idx = 0; idx < memInfo.Count; idx++)
                {
                    var (mname, mw, msg, mts) = memInfo[idx];
                    uint lo = hi - mw;
                    ExpressionSyntax? exprOpt = null;
                    if (mname.Length > 0 && namedMap.TryGetValue(mname, out var ne)) exprOpt = ne;
                    else if (idx < posList.Count) exprOpt = posList[idx];
                    else exprOpt = defExpr;

                    var subTs = UnwrapToStructTypespec(mts);
                    ConstBits mbits;
                    if (subTs is not null && exprOpt is not null && EvalConstStructByTs(subTs, exprOpt, scope, depth + 1) is { } subRes)
                    {
                        foreach (var (sf, sfb) in subRes.Fields)
                            if (mname.Length > 0) fields.Add(($"{mname}.{sf}", sfb));
                        mbits = subRes.Full.Resize(mw, msg);
                    }
                    else if (exprOpt is not null)
                    {
                        var bv = EvalConstBits(exprOpt, scope, null, 0) ?? ConstBits.Zero(mw, msg);
                        mbits = CoerceParamBits(exprOpt, bv, (mw, msg));
                    }
                    else
                    {
                        mbits = ConstBits.Zero(mw, msg);
                    }
                    for (uint b = 0; b < mw; b++)
                        if (mbits.GetBit(b)) full.SetBit(lo + b, true);
                    if (mname.Length > 0) fields.Add((mname, mbits));
                    hi = lo;
                }
                return (full, fields);
            }

            if (EvalConstBits(curExpr, scope, null, 0) is not ConstBits raw) return null;
            var fullScalar = CoerceParamBits(curExpr, raw, (totalW, false));
            uint hiS = totalW;
            foreach (var (mname, mw, msg, mts) in memInfo)
            {
                uint lo = isUnion ? 0u : (hiS - mw);
                var mbits = ConstBits.Zero(mw, msg);
                for (uint b = 0; b < mw; b++)
                    if (fullScalar.GetBit(lo + b)) mbits.SetBit(b, true);
                if (mname.Length > 0)
                {
                    if (UnwrapToStructTypespec(mts) is { } subTs)
                        CollectStructSubfields(subTs, in mbits, mname, fields, depth + 1);
                    fields.Add((mname, mbits));
                }
                if (!isUnion) hiS = lo;
            }
            return (fullScalar, fields);
        }

        private void CollectStructSubfields(UhdmNode tsNode, in ConstBits val, string prefix,
            List<(string Field, ConstBits Value)> outFields, int depth)
        {
            if (depth > 8) return;
            bool isUnion = tsNode.ObjectType == UhdmObjectType.UnionTypespec;
            var members = tsNode.GetFieldList("Members");
            var infos = new List<(string Name, uint Width, bool Signed, UhdmNode? Ts)>(members.Count);
            uint totalW = 0;
            foreach (var m in members)
            {
                string mname = m.GetFieldString("VpiName");
                var mts = UnwrapRefTypespec(m.GetFieldRef("Typespec"));
                uint mw = mts is not null ? (uint)Math.Clamp(TypespecWidth(mts), 1L, 65536L) : 1u;
                bool msg = mts is not null && mts.GetFieldBool("VpiSigned");
                if (isUnion) totalW = Math.Max(totalW, mw);
                else totalW += mw;
                infos.Add((mname, mw, msg, mts));
            }
            uint hi = totalW;
            foreach (var (mname, mw, msg, mts) in infos)
            {
                if (!isUnion && hi < mw) break;
                uint lo = isUnion ? 0u : (hi - mw);
                var mb = ConstBits.Zero(mw, msg);
                for (uint b = 0; b < mw; b++)
                    if (val.GetBit(lo + b)) mb.SetBit(b, true);
                if (mname.Length > 0)
                {
                    string fullName = $"{prefix}.{mname}";
                    if (UnwrapToStructTypespec(mts) is { } subTs)
                        CollectStructSubfields(subTs, in mb, fullName, outFields, depth + 1);
                    outFields.Add((fullName, mb));
                }
                if (!isUnion) hi = lo;
            }
        }

        private (ConstBits Full, List<(string Field, ConstBits Value)> Fields)? EvalConstStructParam(
            DataTypeSyntax? dt, ExpressionSyntax initExpr, ScopeContext scope)
        {
            var tsNode = ResolveStructTypespecNode(dt, scope);
            return tsNode is not null ? EvalConstStructByTs(tsNode, initExpr, scope, 0) : null;
        }

        private void PushAssertionArgs(AssertionItemPortListSyntax? portList, ArgumentListSyntax? args)
        {
            var frame = new Dictionary<string, SyntaxNode>(StringComparer.Ordinal);
            if (portList is not null)
            {
                var formals = portList.Ports.Nodes.ToList();
                var positional = new List<SyntaxNode>();
                var named = new Dictionary<string, SyntaxNode>(StringComparer.Ordinal);
                if (args is not null)
                {
                    foreach (var arg in args.Parameters.Nodes)
                    {
                        if (arg is OrderedArgumentSyntax oa)
                        {
                            SyntaxNode? inner = (SyntaxNode?)UnwrapPropExpr(oa.Expr) ?? oa.Expr;
                            if (inner is not null) positional.Add(inner);
                        }
                        else if (arg is NamedArgumentSyntax na && na.Expr is not null)
                        {
                            SyntaxNode? inner = (SyntaxNode?)UnwrapPropExpr(na.Expr) ?? na.Expr;
                            if (inner is not null) named[na.Name.ValueText] = inner;
                        }
                    }
                }
                for (int idx = 0; idx < formals.Count; idx++)
                {
                    var fp = formals[idx];
                    string fname = fp.Name.ValueText;
                    SyntaxNode? val = null;
                    if (named.Remove(fname, out var nv)) val = nv;
                    else if (idx < positional.Count) val = positional[idx];
                    else if (fp.DefaultValue?.Expr is { } dv) val = (SyntaxNode?)UnwrapPropExpr(dv) ?? dv;
                    if (val is not null) frame[fname] = val;
                }
            }
            letArgFrames.Add(frame);
        }

        private void PopAssertionArgs()
        {
            if (letArgFrames.Count > 0) letArgFrames.RemoveAt(letArgFrames.Count - 1);
        }

        private bool TryLookupLetArgPop(string name, out SyntaxNode subst, out List<Dictionary<string, SyntaxNode>> tail)
        {
            if (letDepth < 16 && letArgFrames.Count > 0)
            {
                for (int idx = letArgFrames.Count - 1; idx >= 0; idx--)
                {
                    if (letArgFrames[idx].TryGetValue(name, out var val))
                    {
                        int count = letArgFrames.Count - idx;
                        tail = letArgFrames.GetRange(idx, count);
                        letArgFrames.RemoveRange(idx, count);
                        subst = val;
                        return true;
                    }
                }
            }
            subst = null!;
            tail = null!;
            return false;
        }

        private void RestoreLetArgFrames(List<Dictionary<string, SyntaxNode>> tail)
        {
            letArgFrames.AddRange(tail);
        }

        private void LookupModulePropSeq(string modName, string name,
            out PropertyDeclarationSyntax? prop, out SequenceDeclarationSyntax? seq)
        {
            prop = null;
            seq = null;
            if (!modules.TryGetValue(modName, out var mdef)) return;
            foreach (var m in mdef.Syntax.Members.Items)
            {
                if (m is PropertyDeclarationSyntax pdx && pdx.Name.ValueText == name) { prop = pdx; return; }
                if (m is SequenceDeclarationSyntax sdx && sdx.Name.ValueText == name) { seq = sdx; return; }
            }
        }

        private PropertyDeclarationSyntax? LookupPropDecl(string? pkgName, string name, ScopeContext scope)
        {
            if (pkgName is not null)
            {
                EnsurePackageElaborated(pkgName);
                return pkgPropDecls.TryGetValue(pkgName, out var m) && m.TryGetValue(name, out var pd) ? pd : null;
            }
            return scope.LookupPropDecl(name);
        }

        private SequenceDeclarationSyntax? LookupSeqDecl(string? pkgName, string name, ScopeContext scope)
        {
            if (pkgName is not null)
            {
                EnsurePackageElaborated(pkgName);
                return pkgSeqDecls.TryGetValue(pkgName, out var m) && m.TryGetValue(name, out var sd) ? sd : null;
            }
            return scope.LookupSeqDecl(name);
        }

        private LetDeclarationSyntax? LookupLetDecl(string? pkgName, string name, ScopeContext scope)
        {
            if (pkgName is not null)
            {
                EnsurePackageElaborated(pkgName);
                return pkgLetDecls.TryGetValue(pkgName, out var m) && m.TryGetValue(name, out var ld) ? ld : null;
            }
            return scope.LookupLetDecl(name);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryEvalSelectChainBits(string bname, ExpressionSyntax? baseExpr, ReadOnlySpan<ElementSelectSyntax> sels,
            ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits val)
        {
            val = default;
            int selIdx = 0;
            (long Left, long Right)[]? packedDimsForBase = null;
            if (bname.Length > 0)
            {
                if (frame is not null && frame.Arrays.TryGetValue(bname, out var arr))
                {
                    int nd = arr.Dims.Length;
                    if (sels.Length < nd) return false;
                    Span<long> idxs = nd <= 8 ? stackalloc long[nd] : new long[nd];
                    for (int i = 0; i < nd; i++)
                    {
                        if (sels[i].Selector is not BitSelectSyntax bs) return false;
                        if (!TryEvalConstBits(bs.Expr, scope, frame, depth + 1, out var idxB)) return false;
                        idxs[i] = idxB.ToI64();
                    }
                    int? lin = arr.LinearIndex(idxs);
                    if (lin is null) { val = ConstBits.Zero(arr.ElemWidth, arr.IsSigned); return true; }
                    val = arr.Elems[lin.Value];
                    selIdx = nd;
                }
                else if (scope.LookupConstArray(bname) is { } carr)
                {
                    int nd = carr.Dims.Length;
                    if (sels.Length < nd) return false;
                    Span<long> idxs = nd <= 8 ? stackalloc long[nd] : new long[nd];
                    for (int i = 0; i < nd; i++)
                    {
                        if (sels[i].Selector is not BitSelectSyntax bs) return false;
                        if (!TryEvalConstBits(bs.Expr, scope, frame, depth + 1, out var idxB)) return false;
                        idxs[i] = idxB.ToI64();
                    }
                    int? lin = carr.LinearIndex(idxs);
                    if (lin is null) return false;
                    val = carr.Elems[lin.Value];
                    selIdx = nd;
                }
                else if (frame is not null && !Unsafe.IsNullRef(ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, bname)))
                {
                    val = frame.Vars[bname];
                }
                else if (scope.TryLookupWideParam(bname, out val))
                {
                    if (scope.LookupParamPackedDims(bname) is { Length: >= 2 } pd)
                        packedDimsForBase = pd;
                }
                else return false;
            }
            else
            {
                if (baseExpr is ScopedNameSyntax { Left: IdentifierNameSyntax p, Right: IdentifierNameSyntax s })
                {
                    string pn = p.Identifier.ValueText, snm = s.Identifier.ValueText;
                    EnsurePackageElaborated(pn);
                    if (pkgParamPackedDims.TryGetValue(pn, out var pm) && pm.TryGetValue(snm, out var pd) && pd.Length >= 2)
                        packedDimsForBase = pd;
                }
                if (packedDimsForBase is null && ResolveExprPackedDims(baseExpr, scope) is { Length: >= 2 } rpd)
                    packedDimsForBase = rpd;
                if (!TryEvalConstBits(baseExpr, scope, frame, depth + 1, out val)) return false;
            }

            // Slice multi-dimensional packed parameters (e.g. `localparam logic [1:0][7:0] P; P[k]`)
            if (packedDimsForBase is { Length: >= 2 } pdims)
            {
                int dimI = 0;
                while (dimI + 1 < pdims.Length && selIdx < sels.Length)
                {
                    if (sels[selIdx].Selector is not BitSelectSyntax bs) break;
                    if (!TryEvalConstBits(bs.Expr, scope, frame, depth + 1, out var idxB)) return false;
                    long idx = idxB.ToI64();
                    long elemW = 1;
                    for (int d = dimI + 1; d < pdims.Length; d++)
                        elemW *= Math.Abs(pdims[d].Left - pdims[d].Right) + 1;
                    var (dl, dr) = pdims[dimI];
                    long off = dl >= dr ? (idx - dr) : (dr - idx);
                    long lo = off * elemW;
                    long hi = lo + elemW - 1;
                    if (lo < 0) return false;
                    val = val.Slice((uint)hi, (uint)lo);
                    selIdx++;
                    dimI++;
                }
            }

            for (; selIdx < sels.Length; selIdx++)
            {
                var sel = sels[selIdx].Selector;
                if (sel is BitSelectSyntax bs)
                {
                    if (!TryEvalConstBits(bs.Expr, scope, frame, depth + 1, out var idxB)) return false;
                    long idx = idxB.ToI64();
                    bool bit = idx >= 0 && (uint)idx < val.Width && val.GetBit((uint)idx);
                    val = ConstBits.FromU64(bit ? 1UL : 0UL, 1, false);
                }
                else if (sel is RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } srs)
                {
                    if (!TryEvalConstBits(srs.Left, scope, frame, depth + 1, out var lv) ||
                        !TryEvalConstBits(srs.Right, scope, frame, depth + 1, out var rv)) return false;
                    long hi = Math.Max(lv.ToI64(), rv.ToI64()), lo = Math.Min(lv.ToI64(), rv.ToI64());
                    if (lo < 0) return false;
                    val = val.Slice((uint)hi, (uint)lo);
                }
                else if (sel is RangeSelectSyntax { Kind: SyntaxKind.AscendingRangeSelect or SyntaxKind.DescendingRangeSelect } irs)
                {
                    if (!TryEvalConstBits(irs.Left, scope, frame, depth + 1, out var bv) ||
                        !TryEvalConstBits(irs.Right, scope, frame, depth + 1, out var wv) || wv.ToI64() <= 0) return false;
                    long b0 = bv.ToI64(), sw = wv.ToI64();
                    long lo = irs.Kind == SyntaxKind.AscendingRangeSelect ? b0 : (b0 - sw + 1);
                    long hi = lo + sw - 1;
                    if (lo < 0) return false;
                    val = val.Slice((uint)hi, (uint)lo);
                }
                else return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ConstBits? EvalConstBits(ExpressionSyntax? expr, ScopeContext scope, ConstEvalFrame? frame, int depth = 0) =>
            TryEvalConstBits(expr, scope, frame, depth, out var r) ? r : null;

        private bool TryEvalConstBits(ExpressionSyntax? expr, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result)
        {
            while (expr is not null && expr.Kind == SyntaxKind.ParenthesizedExpression)
                expr = Unsafe.As<ParenthesizedExpressionSyntax>(expr).Expression;
            if (expr is null || depth > 64) { result = default; return false; }
            switch (expr.Kind)
            {
                case SyntaxKind.IdentifierName:
                {
                    string nm = Unsafe.As<IdentifierNameSyntax>(expr).Identifier.ValueText;
                    if (letArgFrames.Count > 0 && TryLookupLetArgPop(nm, out var subst, out var tail))
                    {
                        letDepth++;
                        result = default;
                        bool ok = subst is ExpressionSyntax se && TryEvalConstBits(se, scope, frame, depth + 1, out result);
                        if (!ok) result = default;
                        letDepth--;
                        RestoreLetArgFrames(tail);
                        return ok;
                    }
                    if (frame is not null && frame.Vars.TryGetValue(nm, out result)) return true;
                    if (frame is null && scope.LookupDecl(nm) is { } decl && decl.ObjectType != UhdmObjectType.Parameter)
                    {
                        result = default;
                        return false;
                    }
                    if (scope.WideParams.TryGetValue(nm, out result)) return true;
                    if (scope.LookupStringParam(nm) is string sv) { result = StringToConstBits(sv); return true; }
                    return scope.TryLookupWideParam(nm, out result);
                }
                case SyntaxKind.IntegerLiteralExpression:
                {
                    var lit = Unsafe.As<LiteralExpressionSyntax>(expr);
                    string raw = lit.Literal.RawText;
                    if (raw.Length == 1)
                    {
                        uint d = (uint)(raw[0] - '0');
                        if (d <= 9u) { result = ConstBits.FromI64(d, 32, true); return true; }
                    }
                    return TryEvalIntLiteralSlow(lit, out result);
                }
                case SyntaxKind.IdentifierSelectName:
                {
                    var isn = Unsafe.As<IdentifierSelectNameSyntax>(expr);
                    var items = isn.Selectors.Items;
                    if (items.Length == 1 && frame is not null && items[0].Selector is { Kind: SyntaxKind.BitSelect } sel0)
                    {
                        string bname = isn.Identifier.ValueText;
                        if (frame.Arrays.TryGetValue(bname, out var arr) && arr.Dims.Length == 1)
                        {
                            var bs = Unsafe.As<BitSelectSyntax>(sel0);
                            if (!TryEvalConstBits(bs.Expr, scope, frame, depth + 1, out var idxB)) { result = default; return false; }
                            int? li = arr.LinearIndex1D(idxB.ToI64());
                            result = li is int i ? arr.Elems[i] : ConstBits.Zero(arr.ElemWidth, arr.IsSigned);
                            return true;
                        }
                    }
                    return TryEvalSelectChainBits(isn.Identifier.ValueText, null, items.AsSpan(), scope, frame, depth, out result);
                }
                case SyntaxKind.ElementSelectExpression:
                {
                    var ese = Unsafe.As<ElementSelectExpressionSyntax>(expr);
                    if (frame is not null && ese.Left.Kind == SyntaxKind.IdentifierName && ese.Select.Selector is { Kind: SyntaxKind.BitSelect } sel0)
                    {
                        string bname = Unsafe.As<IdentifierNameSyntax>(ese.Left).Identifier.ValueText;
                        if (frame.Arrays.TryGetValue(bname, out var arr) && arr.Dims.Length == 1)
                        {
                            var bs = Unsafe.As<BitSelectSyntax>(sel0);
                            if (!TryEvalConstBits(bs.Expr, scope, frame, depth + 1, out var idxB)) { result = default; return false; }
                            int? li = arr.LinearIndex1D(idxB.ToI64());
                            result = li is int i ? arr.Elems[i] : ConstBits.Zero(arr.ElemWidth, arr.IsSigned);
                            return true;
                        }
                    }
                    return TryEvalElementSelectBits(expr, scope, frame, depth, out result);
                }
                case SyntaxKind.AddExpression:
                case SyntaxKind.SubtractExpression:
                case SyntaxKind.MultiplyExpression:
                case SyntaxKind.DivideExpression:
                case SyntaxKind.ModExpression:
                case SyntaxKind.PowerExpression:
                case SyntaxKind.BinaryAndExpression:
                case SyntaxKind.BinaryOrExpression:
                case SyntaxKind.BinaryXorExpression:
                case SyntaxKind.BinaryXnorExpression:
                case SyntaxKind.LessThanExpression:
                case SyntaxKind.LessThanEqualExpression:
                case SyntaxKind.GreaterThanExpression:
                case SyntaxKind.GreaterThanEqualExpression:
                case SyntaxKind.LogicalShiftLeftExpression:
                case SyntaxKind.ArithmeticShiftLeftExpression:
                case SyntaxKind.LogicalShiftRightExpression:
                case SyntaxKind.ArithmeticShiftRightExpression:
                    return TryEvalBinaryBits(Unsafe.As<BinaryExpressionSyntax>(expr), scope, frame, depth, out result);
                default:
                    return TryEvalConstBitsSlow(expr, scope, frame, depth, out result);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryEvalIntLiteralSlow(LiteralExpressionSyntax lit, out ConstBits result)
        {
            if (lit.Literal.IntValue?.AsUInt64() is ulong iu) { result = ConstBits.FromI64(unchecked((long)iu), 32, true); return true; }
            if (ParseIntText(lit.Literal.RawText) is long iv) { result = ConstBits.FromI64(iv, 32, true); return true; }
            result = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryEvalElementSelectBits(ExpressionSyntax expr, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result)
        {
            InlineSelects8 stk = default;
            int count = 0;
            List<ElementSelectSyntax>? overflow = null;
            ExpressionSyntax? cur = expr;
            while (cur is not null && cur.Kind == SyntaxKind.ElementSelectExpression)
            {
                var ese = Unsafe.As<ElementSelectExpressionSyntax>(cur);
                if (overflow is not null) overflow.Add(ese.Select);
                else if (count < 8) stk[count++] = ese.Select;
                else
                {
                    overflow = [with(capacity: 16)];
                    for (int i = 0; i < count; i++) overflow.Add(stk[i]!);
                    overflow.Add(ese.Select);
                }
                cur = ese.Left;
            }
            string bname = cur is not null && cur.Kind == SyntaxKind.IdentifierName
                ? Unsafe.As<IdentifierNameSyntax>(cur).Identifier.ValueText : string.Empty;
            if (overflow is not null)
            {
                overflow.Reverse();
                return TryEvalSelectChainBits(bname, cur, CollectionsMarshal.AsSpan(overflow), scope, frame, depth, out result);
            }
            Span<ElementSelectSyntax> span = MemoryMarshal.CreateSpan(ref stk[0]!, count);
            span.Reverse();
            return TryEvalSelectChainBits(bname, cur, span, scope, frame, depth, out result);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryEvalBinaryBits(BinaryExpressionSyntax b, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result)
        {
            if (!TryEvalConstBits(b.Left, scope, frame, depth + 1, out var l) ||
                !TryEvalConstBits(b.Right, scope, frame, depth + 1, out var r))
            {
                result = default;
                return false;
            }
            switch (b.Kind)
            {
                case SyntaxKind.AddExpression: result = ConstBits.Add(in l, in r); return true;
                case SyntaxKind.SubtractExpression: result = ConstBits.Sub(in l, in r); return true;
                case SyntaxKind.MultiplyExpression: result = ConstBits.Mul(in l, in r); return true;
                case SyntaxKind.BinaryAndExpression: result = ConstBits.BitAnd(in l, in r); return true;
                case SyntaxKind.BinaryOrExpression: result = ConstBits.BitOr(in l, in r); return true;
                case SyntaxKind.BinaryXorExpression: result = ConstBits.BitXor(in l, in r); return true;
                case SyntaxKind.BinaryXnorExpression: result = ConstBits.BitXor(in l, in r).BitNot(); return true;
                case SyntaxKind.LessThanExpression: result = ConstBits.FromU64(ConstBits.Cmp(in l, in r) < 0 ? 1UL : 0UL, 1, false); return true;
                case SyntaxKind.LessThanEqualExpression: result = ConstBits.FromU64(ConstBits.Cmp(in l, in r) <= 0 ? 1UL : 0UL, 1, false); return true;
                case SyntaxKind.GreaterThanExpression: result = ConstBits.FromU64(ConstBits.Cmp(in l, in r) > 0 ? 1UL : 0UL, 1, false); return true;
                case SyntaxKind.GreaterThanEqualExpression: result = ConstBits.FromU64(ConstBits.Cmp(in l, in r) >= 0 ? 1UL : 0UL, 1, false); return true;
                case SyntaxKind.LogicalShiftLeftExpression or SyntaxKind.ArithmeticShiftLeftExpression:
                    result = l.Shl(r.ToU64()); return true;
                case SyntaxKind.LogicalShiftRightExpression:
                    result = l.Shr(r.ToU64(), false); return true;
                case SyntaxKind.ArithmeticShiftRightExpression:
                    result = l.Shr(r.ToU64(), true); return true;
                case SyntaxKind.DivideExpression:
                {
                    uint w = Math.Max(l.Width, r.Width);
                    bool s = l.IsSigned && r.IsSigned;
                    if (s)
                    {
                        long lv = l.ToI64(), rv = r.ToI64();
                        if (rv == 0) { result = default; return false; }
                        result = ConstBits.FromI64(lv == long.MinValue && rv == -1 ? long.MinValue : lv / rv, w, true);
                        return true;
                    }
                    ulong urv = r.ToU64();
                    if (urv == 0) { result = default; return false; }
                    result = ConstBits.FromU64(l.ToU64() / urv, w, false);
                    return true;
                }
                case SyntaxKind.ModExpression:
                {
                    uint w = Math.Max(l.Width, r.Width);
                    bool s = l.IsSigned && r.IsSigned;
                    if (s)
                    {
                        long lv = l.ToI64(), rv = r.ToI64();
                        if (rv == 0) { result = default; return false; }
                        result = ConstBits.FromI64(lv == long.MinValue && rv == -1 ? 0L : lv % rv, w, true);
                        return true;
                    }
                    ulong urv = r.ToU64();
                    if (urv == 0) { result = default; return false; }
                    result = ConstBits.FromU64(l.ToU64() % urv, w, false);
                    return true;
                }
                case SyntaxKind.PowerExpression:
                    if (EvalPower(l.ToI64(), r.ToI64()) is long pv) { result = ConstBits.FromI64(pv, l.Width, l.IsSigned); return true; }
                    result = default; return false;
                default:
                    result = default; return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryEvalConstBitsSlow(ExpressionSyntax expr, ScopeContext scope, ConstEvalFrame? frame, int depth, out ConstBits result)
        {
            result = default;
            switch (expr.Kind)
            {
                case SyntaxKind.IntegerVectorExpression:
                    if (ParseVectorLiteralBits(Unsafe.As<IntegerVectorExpressionSyntax>(expr)) is ConstBits vb) { result = vb; return true; }
                    return false;
                case SyntaxKind.UnbasedUnsizedLiteralExpression:
                {
                    var lit = Unsafe.As<LiteralExpressionSyntax>(expr);
                    if (lit.Literal.RawText == "'0") { result = ConstBits.Zero(1, false); return true; }
                    if (lit.Literal.RawText == "'1") { result = ConstBits.Ones(1, false); return true; }
                    return false;
                }
                case SyntaxKind.StringLiteralExpression:
                {
                    var lit = Unsafe.As<LiteralExpressionSyntax>(expr);
                    result = StringToConstBits(lit.Literal.ValueText);
                    return true;
                }
                case SyntaxKind.MemberAccessExpression:
                {
                    var parts = new List<string>(4);
                    if (CollectDottedPartsEval(expr, scope, parts) && parts.Count >= 2)
                    {
                        string dotted = string.Join('.', parts);
                        if (scope.TryLookupWideParam(dotted, out result)) return true;
                    }
                    var ma = Unsafe.As<MemberAccessExpressionSyntax>(expr);
                    if (!TryEvalConstBits(ma.Left, scope, frame, depth + 1, out var baseBits)) return false;
                    if (ResolveExprStructTypespec(ma.Left, scope) is not { } sts) return false;
                    if (FindStructMemberRange(sts, ma.Name.ValueText) is not (uint hi, uint lo, var mts)) return false;
                    if (hi < lo) return false;
                    uint mw = hi - lo + 1;
                    bool msg = mts is not null && mts.GetFieldBool("VpiSigned");
                    var mb = ConstBits.Zero(mw, msg);
                    for (uint b = 0; b < mw; b++)
                        if (baseBits.GetBit(lo + b)) mb.SetBit(b, true);
                    result = mb;
                    return true;
                }
                case SyntaxKind.ScopedName:
                {
                    var sn = Unsafe.As<ScopedNameSyntax>(expr);
                    if (sn.Left is SystemNameSyntax uLeft && uLeft.SystemIdentifier.ValueText == "$unit" &&
                        sn.Right is IdentifierNameSyntax uSym)
                    {
                        string unm = uSym.Identifier.ValueText;
                        if (rootScope.LookupWideParam(unm) is ConstBits uwb) { result = uwb; return true; }
                        if (rootScope.LookupParam(unm) is long upv) { result = ConstBits.FromI64(upv, 32, true); return true; }
                        return false;
                    }
                    if (sn.Left is IdentifierNameSyntax pkg && sn.Right is IdentifierSelectNameSyntax isn)
                    {
                        string pn = pkg.Identifier.ValueText;
                        string sname = isn.Identifier.ValueText;
                        EnsurePackageElaborated(pn);
                        var tmp = new ScopeContext { Parent = scope };
                        if (pkgWideParams.TryGetValue(pn, out var wm) && wm.TryGetValue(sname, out var wb))
                            tmp.WideParams[sname] = wb;
                        if (pkgParams.TryGetValue(pn, out var pm) && pm.TryGetValue(sname, out long pv))
                            tmp.Params[sname] = pv;
                        if (pkgParamPackedDims.TryGetValue(pn, out var pdm) && pdm.TryGetValue(sname, out var pd))
                            tmp.ParamPackedDims[sname] = pd;
                        if (pkgConstArrays.TryGetValue(pn, out var cam) && cam.TryGetValue(sname, out var ca))
                            tmp.ConstArrays[sname] = ca;
                        return TryEvalSelectChainBits(sname, null, isn.Selectors.Items.AsSpan(), tmp, frame, depth, out result);
                    }
                    if (sn.Left is IdentifierNameSyntax pkg2 && sn.Right is IdentifierNameSyntax sym2)
                    {
                        string pn = pkg2.Identifier.ValueText;
                        string sname = sym2.Identifier.ValueText;
                        EnsurePackageElaborated(pn);
                        if (pkgWideParams.TryGetValue(pn, out var wm) && wm.TryGetValue(sname, out result)) return true;
                        if (pkgEnums.TryGetValue(pn, out var em) && em.TryGetValue(sname, out var ec))
                        {
                            result = ConstBits.FromI64(ec.Value, (uint)Math.Max(1L, ec.Width), ec.IsSigned);
                            return true;
                        }
                        if (pkgStringParams.TryGetValue(pn, out var sm2) && sm2.TryGetValue(sname, out var sv2))
                        {
                            result = StringToConstBits(sv2);
                            return true;
                        }
                        if (pkgParams.TryGetValue(pn, out var pm) && pm.TryGetValue(sname, out long pv))
                        {
                            result = ConstBits.FromI64(pv, 32, true);
                            return true;
                        }
                    }
                    return false;
                }
                case SyntaxKind.ConcatenationExpression:
                {
                    var ce = Unsafe.As<ConcatenationExpressionSyntax>(expr);
                    List<ConstBits> parts = [with(capacity: 4)];
                    foreach (var e in ce.Expressions.Nodes)
                    {
                        if (!TryEvalConstBits(e, scope, frame, depth + 1, out var pv)) return false;
                        if (pv.Width > 0) parts.Add(pv);
                    }
                    result = ConstBits.Concat(CollectionsMarshal.AsSpan(parts));
                    return true;
                }
                case SyntaxKind.MultipleConcatenationExpression:
                {
                    var mce = Unsafe.As<MultipleConcatenationExpressionSyntax>(expr);
                    if (!TryEvalConstBits(mce.Expression, scope, frame, depth + 1, out var cntB)) return false;
                    long c = cntB.ToI64();
                    if (c < 0 || c > 65536) return false;
                    if (c == 0) { result = ConstBits.Zero(0, false); return true; }
                    if (!TryEvalConstBits(mce.Concatenation, scope, frame, depth + 1, out var body)) return false;
                    result = ConstBits.Replicate((uint)c, in body);
                    return true;
                }
                case SyntaxKind.UnaryPlusExpression:
                case SyntaxKind.UnaryMinusExpression:
                case SyntaxKind.UnaryLogicalNotExpression:
                case SyntaxKind.UnaryBitwiseNotExpression:
                case SyntaxKind.UnaryBitwiseAndExpression:
                case SyntaxKind.UnaryBitwiseNandExpression:
                case SyntaxKind.UnaryBitwiseOrExpression:
                case SyntaxKind.UnaryBitwiseNorExpression:
                case SyntaxKind.UnaryBitwiseXorExpression:
                case SyntaxKind.UnaryBitwiseXnorExpression:
                {
                    var un = Unsafe.As<PrefixUnaryExpressionSyntax>(expr);
                    if (!TryEvalConstBits(un.Operand, scope, frame, depth + 1, out var v)) return false;
                    switch (expr.Kind)
                    {
                        case SyntaxKind.UnaryPlusExpression: result = v; return true;
                        case SyntaxKind.UnaryMinusExpression: result = v.Neg(); return true;
                        case SyntaxKind.UnaryLogicalNotExpression: result = ConstBits.FromU64(v.IsNonZero ? 0UL : 1UL, 1, false); return true;
                        case SyntaxKind.UnaryBitwiseNotExpression: result = v.BitNot(); return true;
                        case SyntaxKind.UnaryBitwiseAndExpression: result = ConstBits.FromU64(v.PopCount() == v.Width ? 1UL : 0UL, 1, false); return true;
                        case SyntaxKind.UnaryBitwiseNandExpression: result = ConstBits.FromU64(v.PopCount() != v.Width ? 1UL : 0UL, 1, false); return true;
                        case SyntaxKind.UnaryBitwiseOrExpression: result = ConstBits.FromU64(v.PopCount() != 0 ? 1UL : 0UL, 1, false); return true;
                        case SyntaxKind.UnaryBitwiseNorExpression: result = ConstBits.FromU64(v.PopCount() == 0 ? 1UL : 0UL, 1, false); return true;
                        case SyntaxKind.UnaryBitwiseXorExpression: result = ConstBits.FromU64((v.PopCount() & 1u) != 0 ? 1UL : 0UL, 1, false); return true;
                        case SyntaxKind.UnaryBitwiseXnorExpression: result = ConstBits.FromU64((v.PopCount() & 1u) == 0 ? 1UL : 0UL, 1, false); return true;
                        default: return false;
                    }
                }
                case SyntaxKind.EqualityExpression:
                case SyntaxKind.InequalityExpression:
                case SyntaxKind.CaseEqualityExpression:
                case SyntaxKind.CaseInequalityExpression:
                case SyntaxKind.WildcardEqualityExpression:
                case SyntaxKind.WildcardInequalityExpression:
                {
                    var b = Unsafe.As<BinaryExpressionSyntax>(expr);
                    bool isEq = b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.CaseEqualityExpression or SyntaxKind.WildcardEqualityExpression;
                    if (b.Left.Kind != SyntaxKind.IntegerLiteralExpression && b.Right.Kind != SyntaxKind.IntegerLiteralExpression &&
                        EvalConstString(b.Left, scope) is string ls && EvalConstString(b.Right, scope) is string rs)
                    {
                        bool eq = string.Equals(ls, rs, StringComparison.Ordinal);
                        result = ConstBits.FromU64((isEq ? eq : !eq) ? 1UL : 0UL, 1, false);
                        return true;
                    }
                    if (!TryEvalConstBits(b.Left, scope, frame, depth + 1, out var bl) ||
                        !TryEvalConstBits(b.Right, scope, frame, depth + 1, out var br)) return false;
                    bool beq = ConstBits.Cmp(in bl, in br) == 0;
                    result = ConstBits.FromU64((isEq ? beq : !beq) ? 1UL : 0UL, 1, false);
                    return true;
                }
                case SyntaxKind.LogicalAndExpression:
                case SyntaxKind.LogicalOrExpression:
                case SyntaxKind.LogicalImplicationExpression:
                case SyntaxKind.LogicalEquivalenceExpression:
                {
                    var b = Unsafe.As<BinaryExpressionSyntax>(expr);
                    if (!TryEvalConstBits(b.Left, scope, frame, depth + 1, out var bl)) return false;
                    if (b.Kind == SyntaxKind.LogicalAndExpression && !bl.IsNonZero) { result = ConstBits.FromU64(0UL, 1, false); return true; }
                    if (b.Kind == SyntaxKind.LogicalOrExpression && bl.IsNonZero) { result = ConstBits.FromU64(1UL, 1, false); return true; }
                    if (!TryEvalConstBits(b.Right, scope, frame, depth + 1, out var br)) return false;
                    bool resBool = b.Kind switch
                    {
                        SyntaxKind.LogicalImplicationExpression => !bl.IsNonZero || br.IsNonZero,
                        SyntaxKind.LogicalEquivalenceExpression => bl.IsNonZero == br.IsNonZero,
                        _ => br.IsNonZero,
                    };
                    result = ConstBits.FromU64(resBool ? 1UL : 0UL, 1, false);
                    return true;
                }
                case SyntaxKind.ConditionalExpression:
                {
                    var cond = Unsafe.As<ConditionalExpressionSyntax>(expr);
                    var c0 = cond.Predicate.Conditions.FirstNode;
                    if (c0 is null || !TryEvalConstBits(c0.Expr, scope, frame, depth + 1, out var cv)) return false;
                    return cv.IsNonZero
                        ? TryEvalConstBits(cond.Left, scope, frame, depth + 1, out result)
                        : TryEvalConstBits(cond.Right, scope, frame, depth + 1, out result);
                }
                case SyntaxKind.CastExpression:
                {
                    var castE = Unsafe.As<CastExpressionSyntax>(expr);
                    if (!TryEvalConstBits(castE.Right.Expression, scope, frame, depth + 1, out var inner)) return false;
                    if (TryEvalConstBits(castE.Left, scope, frame, depth + 1, out var wv) && wv.ToI64() > 0)
                    {
                        result = inner.Resize((uint)wv.ToI64(), inner.IsSigned);
                        return true;
                    }
                    if (castE.Left is DataTypeSyntax dts)
                    {
                        var (w, s) = ResolveTypeWidthConst(dts, scope);
                        result = inner.Resize(w, s);
                        return true;
                    }
                    if (TryResolveTypeExpr(castE.Left, scope, null, new SourceManager()) is TypeInfo ti)
                    {
                        result = inner.Resize((uint)Math.Clamp(ti.Width, 1L, 65536L), ti.IsSigned);
                        return true;
                    }
                    result = inner;
                    return true;
                }
                case SyntaxKind.SignedCastExpression:
                {
                    var scastE = Unsafe.As<SignedCastExpressionSyntax>(expr);
                    if (!TryEvalConstBits(scastE.Inner.Expression, scope, frame, depth + 1, out var inner)) return false;
                    inner.IsSigned = scastE.Signing.Kind == TokenKind.SignedKeyword;
                    result = inner;
                    return true;
                }
                case SyntaxKind.InvocationExpression:
                {
                    var inv = Unsafe.As<InvocationExpressionSyntax>(expr);
                    if (inv.Left is SystemNameSyntax sysSn)
                    {
                        string sfn = sysSn.SystemIdentifier.ValueText;
                        var arg0 = inv.Arguments?.Parameters.FirstNode;
                        var inner0 = arg0 is OrderedArgumentSyntax oa ? UnwrapPropExpr(oa.Expr) : null;
                        if (inner0 is not null)
                        {
                            if (sfn is "$signed" or "$unsigned" && TryEvalConstBits(inner0, scope, frame, depth + 1, out var sv))
                            {
                                sv.IsSigned = sfn == "$signed";
                                result = sv;
                                return true;
                            }
                            if (sfn == "$clog2" && TryEvalConstBits(inner0, scope, frame, depth + 1, out var cv))
                            {
                                result = ConstBits.FromI64(EvalClog2(cv.ToI64()), 32, true);
                                return true;
                            }
                            if (sfn == "$countones" && TryEvalConstBits(inner0, scope, frame, depth + 1, out var cov))
                            {
                                result = ConstBits.FromI64(cov.PopCount(), 32, true);
                                return true;
                            }
                            if (sfn == "$onehot" && TryEvalConstBits(inner0, scope, frame, depth + 1, out var ohv))
                            {
                                result = ConstBits.FromU64(ohv.PopCount() == 1 ? 1UL : 0UL, 1, false);
                                return true;
                            }
                            if (sfn == "$onehot0" && TryEvalConstBits(inner0, scope, frame, depth + 1, out var oh0v))
                            {
                                result = ConstBits.FromU64(oh0v.PopCount() <= 1 ? 1UL : 0UL, 1, false);
                                return true;
                            }
                            if (sfn == "$bits")
                            {
                                if (EvalBitsOfExpr(inner0, scope) is long bw)
                                {
                                    result = ConstBits.FromI64(bw, 32, true);
                                    return true;
                                }
                                if (TryEvalConstBits(inner0, scope, frame, depth + 1, out var bvBits))
                                {
                                    result = ConstBits.FromI64(bvBits.Width, 32, true);
                                    return true;
                                }
                                return false;
                            }
                        }
                    }
                    if (TryFoldConstCall(inv, scope, frame, depth + 1) is ConstBits folded) { result = folded; return true; }
                    if (depth == 0 && frame is null && evalConstDepth == 0 && EvalConst(expr, scope) is long iv2) { result = ConstBits.FromI64(iv2, 32, true); return true; }
                    return false;
                }
                default:
                    return false;
            }
        }

        private ConstBits? TryFoldConstCall(InvocationExpressionSyntax inv, ScopeContext scope, ConstEvalFrame? frame, int depth)
        {
            if (depth > 16 || inv.Left is SystemNameSyntax) return null;
            FunctionDeclarationSyntax? fdecl = null;
            ScopeContext fnOuter = scope;
            if (inv.Left is IdentifierNameSyntax id)
            {
                fdecl = scope.LookupFuncDecl(id.Identifier.ValueText);
            }
            else if (inv.Left is ScopedNameSyntax { Left: IdentifierNameSyntax pkgId, Right: IdentifierNameSyntax fnId })
            {
                var tmp = new ScopeContext();
                ImportPackageInto(pkgId.Identifier.ValueText, "*", tmp);
                fdecl = tmp.LookupFuncDecl(fnId.Identifier.ValueText);
                fnOuter = tmp;
            }
            if (fdecl is null || fdecl.Kind != SyntaxKind.FunctionDeclaration) return null;
            List<ConstBits> args = [with(capacity: 4)];
            if (inv.Arguments is not null)
            {
                foreach (var a in inv.Arguments.Parameters.Nodes)
                {
                    ExpressionSyntax? ae = a switch
                    {
                        OrderedArgumentSyntax oa => UnwrapPropExpr(oa.Expr),
                        NamedArgumentSyntax na => UnwrapPropExpr(na.Expr),
                        _ => null,
                    };
                    if (ae is null || EvalConstBits(ae, scope, frame, depth + 1) is not ConstBits av) return null;
                    args.Add(av);
                }
            }
            return EvalConstFuncBits(fdecl, args, fnOuter, depth + 1);
        }

        private ConstBits? EvalConstFuncBits(FunctionDeclarationSyntax fd, List<ConstBits> args, ScopeContext outerScope, int depth)
        {
            if (depth > 16 || evalConstDepth > 16) return null;
            string fname = ExtractNameText(fd.Prototype.Name);
            // Lazily allocate a child scope only if the function declares local parameters
            ScopeContext fscope = outerScope;
            bool hasChildScope = false;
            void BindStructType(string nm, DataTypeSyntax? dt)
            {
                if (dt is null) return;
                if (ResolveStructTypespecNode(dt, fscope) is { } ts)
                {
                    if (!hasChildScope)
                    {
                        fscope = new ScopeContext { Parent = outerScope };
                        hasChildScope = true;
                    }
                    fscope.DeclTypes[nm] = new TypeInfo { Typespec = ts };
                }
            }
            var frame = new ConstEvalFrame();
            var (retW, retS) = ResolveTypeWidthConst(fd.Prototype.ReturnType, fscope);
            BindStructType(fname, fd.Prototype.ReturnType);
            frame.Vars[fname] = ConstBits.Zero(retW, retS);

            int argIdx = 0;
            if (fd.Prototype.PortList is not null)
            {
                uint lastW = 32;
                bool lastS = false;
                DataTypeSyntax? lastDt = null;
                foreach (var fpBase in fd.Prototype.PortList.Ports.Nodes)
                {
                    if (fpBase is FunctionPortSyntax { Declarator: { } decl } fp)
                    {
                        if (fp.Direction.Kind is TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword)
                            return null;
                        var (pw, ps) = ResolveTypeWidthConst(fp.DataType, fscope);
                        bool isPlainImplicit = fp.DataType is null ||
                            (fp.DataType is ImplicitTypeSyntax imp && imp.Dimensions.Items.Length == 0 && imp.Signing.Kind == TokenKind.Unknown);
                        uint effW;
                        bool effS;
                        DataTypeSyntax? effDt;
                        if (isPlainImplicit && argIdx > 0)
                        {
                            effW = lastW; effS = lastS; effDt = lastDt;
                        }
                        else
                        {
                            effW = lastW = pw; effS = lastS = ps; effDt = lastDt = fp.DataType;
                        }
                        string pname = decl.Name.ValueText;
                        BindStructType(pname, effDt);
                        var val = ConstBits.Zero(effW, effS);
                        if (argIdx < args.Count) val = args[argIdx].Resize(effW, effS);
                        else if (decl.Initializer?.Expr is { } ie && EvalConstBits(ie, fscope, frame, depth + 1) is ConstBits dv)
                            val = dv.Resize(effW, effS);
                        frame.Vars[pname] = val;
                        argIdx++;
                    }
                }
            }

            const int MaxSteps = 500_000;
            int steps = 0;
            ConstBits? retVal = null;
            bool aborted = false;

            [MethodImpl(MethodImplOptions.NoInlining)]
            static ConstBits ApplyCompound(SyntaxKind k, in ConstBits lv, in ConstBits rv) => k switch
            {
                SyntaxKind.AddAssignmentExpression => ConstBits.Add(lv, rv),
                SyntaxKind.SubtractAssignmentExpression => ConstBits.Sub(lv, rv),
                SyntaxKind.MultiplyAssignmentExpression => ConstBits.Mul(lv, rv),
                SyntaxKind.DivideAssignmentExpression => rv.ToI64() is long dv && dv != 0
                    ? ConstBits.FromI64(lv.ToI64() == long.MinValue && dv == -1 ? long.MinValue : lv.ToI64() / dv, lv.Width, lv.IsSigned)
                    : ConstBits.Zero(lv.Width, lv.IsSigned),
                SyntaxKind.ModAssignmentExpression => rv.ToI64() is long mv && mv != 0
                    ? ConstBits.FromI64(lv.ToI64() == long.MinValue && mv == -1 ? 0L : lv.ToI64() % mv, lv.Width, lv.IsSigned)
                    : ConstBits.Zero(lv.Width, lv.IsSigned),
                SyntaxKind.AndAssignmentExpression => ConstBits.BitAnd(lv, rv),
                SyntaxKind.OrAssignmentExpression => ConstBits.BitOr(lv, rv),
                SyntaxKind.XorAssignmentExpression => ConstBits.BitXor(lv, rv),
                SyntaxKind.LogicalLeftShiftAssignmentExpression or SyntaxKind.ArithmeticLeftShiftAssignmentExpression => lv.Shl(rv.ToU64()),
                SyntaxKind.LogicalRightShiftAssignmentExpression => lv.Shr(rv.ToU64(), false),
                SyntaxKind.ArithmeticRightShiftAssignmentExpression => lv.Shr(rv.ToU64(), true),
                _ => rv,
            };

            bool ExecSelectAssign(string bname, ReadOnlySpan<ElementSelectSyntax> sels, SyntaxKind opKind, in ConstBits rv)
            {
                LocalConstArray? targetArr = null;
                int targetArrIdx = -1;
                ConstBits targetVal;
                int selIdx = 0;
                if (frame.Arrays.TryGetValue(bname, out var arr))
                {
                    int nd = arr.Dims.Length;
                    if (sels.Length < nd) return false;
                    Span<long> idxs = nd <= 8 ? stackalloc long[nd] : new long[nd];
                    for (int i = 0; i < nd; i++)
                    {
                        if (sels[i].Selector is not BitSelectSyntax bs) return false;
                        if (EvalConstBits(bs.Expr, fscope, frame, depth + 1) is not ConstBits iv) return false;
                        idxs[i] = iv.ToI64();
                    }
                    int? lin = arr.LinearIndex(idxs);
                    if (lin is null) return true;
                    targetArr = arr;
                    targetArrIdx = lin.Value;
                    targetVal = arr.Elems[targetArrIdx];
                    selIdx = nd;
                }
                else
                {
                    ref var curV = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, bname);
                    if (Unsafe.IsNullRef(ref curV)) return false;
                    targetVal = curV;
                }

                if (selIdx == sels.Length)
                {
                    var nv = opKind == SyntaxKind.AssignmentExpression ? rv : ApplyCompound(opKind, targetVal, rv);
                    targetVal = nv.Resize(targetVal.Width, targetVal.IsSigned);
                }
                else if (selIdx + 1 == sels.Length)
                {
                    var sel = sels[selIdx].Selector;
                    if (sel is BitSelectSyntax bs)
                    {
                        if (EvalConstBits(bs.Expr, fscope, frame, depth + 1) is not ConstBits iv) return false;
                        long idx = iv.ToI64();
                        if (idx >= 0 && (uint)idx < targetVal.Width)
                        {
                            var curB = ConstBits.FromU64(targetVal.GetBit((uint)idx) ? 1UL : 0UL, 1, false);
                            var nv = opKind == SyntaxKind.AssignmentExpression ? rv : ApplyCompound(opKind, curB, rv);
                            targetVal.SetBit((uint)idx, nv.GetBit(0));
                        }
                    }
                    else if (sel is RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } srs)
                    {
                        if (EvalConstBits(srs.Left, fscope, frame, depth + 1) is not ConstBits lv ||
                            EvalConstBits(srs.Right, fscope, frame, depth + 1) is not ConstBits rrv) return false;
                        long hi = Math.Max(lv.ToI64(), rrv.ToI64()), lo = Math.Min(lv.ToI64(), rrv.ToI64());
                        if (lo >= 0) targetVal.SetSlice((uint)hi, (uint)lo, rv);
                    }
                    else if (sel is RangeSelectSyntax { Kind: SyntaxKind.AscendingRangeSelect or SyntaxKind.DescendingRangeSelect } irs)
                    {
                        if (EvalConstBits(irs.Left, fscope, frame, depth + 1) is not ConstBits bv ||
                            EvalConstBits(irs.Right, fscope, frame, depth + 1) is not ConstBits wv || wv.ToI64() <= 0) return false;
                        long b0 = bv.ToI64(), sw = wv.ToI64();
                        long lo = irs.Kind == SyntaxKind.AscendingRangeSelect ? b0 : (b0 - sw + 1);
                        long hi = lo + sw - 1;
                        if (lo >= 0) targetVal.SetSlice((uint)hi, (uint)lo, rv);
                    }
                    else return false;
                }
                else return false;

                if (targetArr is not null) targetArr.Elems[targetArrIdx] = targetVal;
                else
                {
                    ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, bname);
                    if (!Unsafe.IsNullRef(ref slot)) slot = targetVal;
                    else frame.Vars[bname] = targetVal;
                }
                return true;
            }

            bool ResolveConstStructLhs(ExpressionSyntax? expr, out string bname, out uint lo, out uint mw, out bool ms, out UhdmNode? tsOut)
            {
                bname = string.Empty;
                lo = 0;
                mw = 1;
                ms = false;
                tsOut = null;
                while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
                if (expr is IdentifierNameSyntax id)
                {
                    string nm = id.Identifier.ValueText;
                    ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, nm);
                    if (Unsafe.IsNullRef(ref slot)) return false;
                    bname = nm;
                    mw = slot.Width;
                    ms = slot.IsSigned;
                    tsOut = fscope.LookupDeclType(nm)?.Typespec;
                    return true;
                }
                if (expr is MemberAccessExpressionSyntax ma)
                {
                    if (!ResolveConstStructLhs(ma.Left, out bname, out uint blo, out _, out _, out var bts))
                        return false;
                    var tsId = UnwrapToStructTypespec(bts);
                    if (tsId is null && bts is not null)
                        elemStructTsByTs.TryGetValue(bts, out tsId);
                    if (tsId is null) return false;
                    if (FindStructMemberRange(tsId, ma.Name.ValueText) is not (uint mhi, uint mlo, var mts))
                        return false;
                    lo = blo + mlo;
                    mw = mhi >= mlo ? (mhi - mlo + 1) : 1u;
                    ms = mts is not null && mts.GetFieldBool("VpiSigned");
                    tsOut = mts;
                    return true;
                }
                if (expr is ElementSelectExpressionSyntax ese)
                {
                    if (!ResolveConstStructLhs(ese.Left, out bname, out uint blo, out uint bw, out _, out var bts))
                        return false;
                    var sel = ese.Select.Selector;
                    if (sel is BitSelectSyntax bs)
                    {
                        if (!TryEvalConstBits(bs.Expr, fscope, frame, depth + 1, out var iv)) return false;
                        long idx = iv.ToI64();
                        if (bts is not null && packedDimsByTs.TryGetValue(bts, out var pdims) && pdims.Length > 0)
                        {
                            var (dl, dr) = pdims[0];
                            uint elemW = 1;
                            elemStructTsByTs.TryGetValue(bts, out var nextTs);
                            if (pdims.Length > 1)
                            {
                                long w = 1;
                                for (int di = 1; di < pdims.Length; di++) w *= Math.Abs(pdims[di].Left - pdims[di].Right) + 1;
                                elemW = (uint)Math.Max(1L, w);
                            }
                            else if (nextTs is not null)
                            {
                                elemW = (uint)Math.Max(1L, TypespecWidth(nextTs));
                            }
                            long off = dl >= dr ? (idx - dr) : (dr - idx);
                            long cnt = Math.Max(1L, Math.Abs(dl - dr) + 1);
                            if (off < 0 || off >= cnt) return false;
                            lo = blo + (uint)off * elemW;
                            mw = elemW;
                            ms = false;
                            tsOut = nextTs;
                            return true;
                        }
                        if (idx < 0 || (uint)idx >= bw) return false;
                        lo = blo + (uint)idx;
                        mw = 1;
                        return true;
                    }
                    if (sel is RangeSelectSyntax rs)
                    {
                        if (!TryEvalConstBits(rs.Left, fscope, frame, depth + 1, out var lv) ||
                            !TryEvalConstBits(rs.Right, fscope, frame, depth + 1, out var rrv)) return false;
                        long l = lv.ToI64(), r = rrv.ToI64();
                        long rhi, rlo;
                        if (rs.Kind == SyntaxKind.SimpleRangeSelect) { rhi = Math.Max(l, r); rlo = Math.Min(l, r); }
                        else if (rs.Kind == SyntaxKind.AscendingRangeSelect) { rlo = l; rhi = l + r - 1; }
                        else { rhi = l; rlo = l - r + 1; }
                        if (rlo < 0 || rhi < rlo || (uint)rhi >= bw) return false;
                        lo = blo + (uint)rlo;
                        mw = (uint)(rhi - rlo + 1);
                        return true;
                    }
                }
                return false;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            bool ExecConstStructAssign(ExpressionSyntax lhs, SyntaxKind opKind, in ConstBits rv)
            {
                if (!ResolveConstStructLhs(lhs, out string bname, out uint lo, out uint mw, out bool ms, out _))
                    return false;
                ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, bname);
                if (Unsafe.IsNullRef(ref slot)) return false;
                uint hi = lo + (mw > 0 ? mw - 1 : 0);
                var curSlice = slot.Slice(hi, lo).Resize(mw, ms);
                var nv = opKind == SyntaxKind.AssignmentExpression ? rv : ApplyCompound(opKind, in curSlice, in rv);
                var resized = nv.Resize(mw, ms);
                slot.SetSlice(hi, lo, in resized);
                return true;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            bool ExecElementSelectAssign(ExpressionSyntax lhs, SyntaxKind opKind, in ConstBits rv)
            {
                InlineSelects8 stk = default;
                int count = 0;
                List<ElementSelectSyntax>? overflow = null;
                ExpressionSyntax? cur = lhs;
                while (cur is not null && cur.Kind == SyntaxKind.ElementSelectExpression)
                {
                    var ese = Unsafe.As<ElementSelectExpressionSyntax>(cur);
                    if (overflow is not null) overflow.Add(ese.Select);
                    else if (count < 8) stk[count++] = ese.Select;
                    else
                    {
                        overflow = [with(capacity: 16)];
                        for (int i = 0; i < count; i++) overflow.Add(stk[i]!);
                        overflow.Add(ese.Select);
                    }
                    cur = ese.Left;
                }
                if (cur is null || cur.Kind != SyntaxKind.IdentifierName)
                    return ExecConstStructAssign(lhs, opKind, in rv);
                string bname = Unsafe.As<IdentifierNameSyntax>(cur).Identifier.ValueText;
                if (overflow is not null)
                {
                    overflow.Reverse();
                    return ExecSelectAssign(bname, CollectionsMarshal.AsSpan(overflow), opKind, in rv);
                }
                Span<ElementSelectSyntax> span = MemoryMarshal.CreateSpan(ref stk[0]!, count);
                span.Reverse();
                return ExecSelectAssign(bname, span, opKind, in rv);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            bool ExecAssignExprCold(ExpressionSyntax e)
            {
                if (e is PostfixUnaryExpressionSyntax post &&
                    post.Kind is SyntaxKind.PostincrementExpression or SyntaxKind.PostdecrementExpression &&
                    post.Operand is IdentifierNameSyntax id1)
                {
                    ref var cur = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, id1.Identifier.ValueText);
                    if (!Unsafe.IsNullRef(ref cur))
                    {
                        var one = ConstBits.FromU64(1, cur.Width, cur.IsSigned);
                        cur = post.Kind == SyntaxKind.PostincrementExpression ? ConstBits.Add(cur, one) : ConstBits.Sub(cur, one);
                    }
                    return true;
                }
                if (e is PrefixUnaryExpressionSyntax pre &&
                    pre.Kind is SyntaxKind.UnaryPreincrementExpression or SyntaxKind.UnaryPredecrementExpression &&
                    pre.Operand is IdentifierNameSyntax id2)
                {
                    ref var cur = ref CollectionsMarshal.GetValueRefOrNullRef(frame.Vars, id2.Identifier.ValueText);
                    if (!Unsafe.IsNullRef(ref cur))
                    {
                        var one = ConstBits.FromU64(1, cur.Width, cur.IsSigned);
                        cur = pre.Kind == SyntaxKind.UnaryPreincrementExpression ? ConstBits.Add(cur, one) : ConstBits.Sub(cur, one);
                    }
                    return true;
                }
                if (e is InvocationExpressionSyntax { Left: SystemNameSyntax sn })
                {
                    string sys = sn.SystemIdentifier.ValueText;
                    if (sys is "$error" or "$fatal" or "$finish" or "$stop") { aborted = true; return false; }
                }
                return true;
            }

            bool ExecAssignExpr(ExpressionSyntax? e)
            {
                if (e is null) return true;
                SyntaxKind ek = e.Kind;
                if (ek == SyntaxKind.AssignmentExpression || CompoundAssignOp(ek) != 0)
                {
                    var bin = Unsafe.As<BinaryExpressionSyntax>(e);
                    if (!TryEvalConstBits(bin.Right, fscope, frame, depth + 1, out var rv)) return false;
                    SyntaxKind lk = bin.Left.Kind;
                    if (lk == SyntaxKind.IdentifierName)
                    {
                        var id3 = Unsafe.As<IdentifierNameSyntax>(bin.Left);
                        ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(frame.Vars, id3.Identifier.ValueText, out bool exists);
                        if (exists)
                        {
                            if (ek == SyntaxKind.AssignmentExpression)
                                slot = rv.Resize(slot.Width, slot.IsSigned);
                            else
                                slot = ApplyCompound(ek, in slot, in rv).Resize(slot.Width, slot.IsSigned);
                        }
                        else slot = rv;
                        return true;
                    }
                    if (lk == SyntaxKind.ElementSelectExpression)
                    {
                        var ese = Unsafe.As<ElementSelectExpressionSyntax>(bin.Left);
                        if (ek == SyntaxKind.AssignmentExpression && ese.Left.Kind == SyntaxKind.IdentifierName && ese.Select.Selector is { Kind: SyntaxKind.BitSelect } sel0)
                        {
                            string bname = Unsafe.As<IdentifierNameSyntax>(ese.Left).Identifier.ValueText;
                            if (frame.Arrays.TryGetValue(bname, out var arr) && arr.Dims.Length == 1)
                            {
                                var bs = Unsafe.As<BitSelectSyntax>(sel0);
                                if (!TryEvalConstBits(bs.Expr, fscope, frame, depth + 1, out var iv)) return false;
                                if (arr.LinearIndex1D(iv.ToI64()) is int li)
                                    arr.Elems[li] = rv.Resize(arr.ElemWidth, arr.IsSigned);
                                return true;
                            }
                        }
                        return ExecElementSelectAssign(bin.Left, ek, in rv);
                    }
                    if (lk == SyntaxKind.MemberAccessExpression)
                    {
                        return ExecConstStructAssign(bin.Left, ek, in rv);
                    }
                    if (lk == SyntaxKind.IdentifierSelectName)
                    {
                        var isn = Unsafe.As<IdentifierSelectNameSyntax>(bin.Left);
                        var items = isn.Selectors.Items;
                        if (ek == SyntaxKind.AssignmentExpression && items.Length == 1 && items[0].Selector is { Kind: SyntaxKind.BitSelect } sel0)
                        {
                            string bname = isn.Identifier.ValueText;
                            if (frame.Arrays.TryGetValue(bname, out var arr) && arr.Dims.Length == 1)
                            {
                                var bs = Unsafe.As<BitSelectSyntax>(sel0);
                                if (!TryEvalConstBits(bs.Expr, fscope, frame, depth + 1, out var iv)) return false;
                                if (arr.LinearIndex1D(iv.ToI64()) is int li)
                                    arr.Elems[li] = rv.Resize(arr.ElemWidth, arr.IsSigned);
                                return true;
                            }
                        }
                        return ExecSelectAssign(isn.Identifier.ValueText, items.AsSpan(), ek, in rv);
                    }
                    return false;
                }
                return ExecAssignExprCold(e);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            int EvalCondBool(ExpressionSyntax? expr)
            {
                if (!TryEvalConstBits(expr, fscope, frame, depth + 1, out var cv)) return -1;
                return cv.IsNonZero ? 1 : 0;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            void ExecForVarDecl(ForVariableDeclarationSyntax fvd)
            {
                var (vw, vs) = ResolveTypeWidthConst(fvd.Type, fscope);
                var v = ConstBits.Zero(vw, vs);
                if (fvd.Declarator.Initializer?.Expr is { } ie && TryEvalConstBits(ie, fscope, frame, depth + 1, out var iv))
                    v = iv.Resize(vw, vs);
                frame.Vars[fvd.Declarator.Name.ValueText] = v;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            ConstFlow ExecCold(SyntaxNode item)
            {
                switch (item.Kind)
                {
                    case SyntaxKind.PortDeclaration:
                    {
                        var pd = Unsafe.As<PortDeclarationSyntax>(item);
                        if (pd.Header is VariablePortHeaderSyntax { Direction.Kind: TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword }
                            or NetPortHeaderSyntax { Direction.Kind: TokenKind.OutputKeyword or TokenKind.InOutKeyword or TokenKind.RefKeyword })
                        {
                            aborted = true;
                            return ConstFlow.Abort;
                        }
                        DataTypeSyntax? dt = pd.Header is VariablePortHeaderSyntax vph ? vph.DataType
                            : pd.Header is NetPortHeaderSyntax nph ? nph.DataType : null;
                        var (pw, ps) = ResolveTypeWidthConst(dt, fscope);
                        foreach (var d in pd.Declarators.Nodes)
                        {
                            string pname = d.Name.ValueText;
                            BindStructType(pname, dt);
                            var val = argIdx < args.Count ? args[argIdx].Resize(pw, ps) : ConstBits.Zero(pw, ps);
                            frame.Vars[pname] = val;
                            argIdx++;
                        }
                        return ConstFlow.Normal;
                    }
                    case SyntaxKind.DataDeclaration:
                    {
                        var dd = Unsafe.As<DataDeclarationSyntax>(item);
                        var (vw, vs) = ResolveTypeWidthConst(dd.Type, fscope);
                        foreach (var d in dd.Declarators.Nodes)
                        {
                            string vname = d.Name.ValueText;
                            if (d.Dimensions.Items.Length > 0)
                            {
                                List<(long L, long R)> rngs = [with(capacity: d.Dimensions.Items.Length)];
                                foreach (var dim in d.Dimensions.Items)
                                {
                                    if (EvalDimRange(dim, fscope) is (long l, long r)) rngs.Add((l, r));
                                    else { aborted = true; return ConstFlow.Abort; }
                                }
                                var dims = new ArrayDim[rngs.Count];
                                long stride = 1;
                                for (int i = rngs.Count - 1; i >= 0; i--)
                                {
                                    long l = rngs[i].L, r = rngs[i].R;
                                    long len = Math.Abs(l - r) + 1;
                                    dims[i] = new ArrayDim(l, r, Math.Min(l, r), len, stride);
                                    stride *= len;
                                    if (stride > 65536) { aborted = true; return ConstFlow.Abort; }
                                }
                                var elems = new ConstBits[stride];
                                Array.Fill(elems, ConstBits.Zero(vw, vs));
                                frame.Arrays[vname] = new LocalConstArray(vw, vs, dims, elems);
                            }
                            else
                            {
                                BindStructType(vname, dd.Type);
                                var initV = ConstBits.Zero(vw, vs);
                                if (d.Initializer?.Expr is { } ie && EvalConstBits(ie, fscope, frame, depth + 1) is ConstBits iv)
                                    initV = iv.Resize(vw, vs);
                                frame.Vars[vname] = initV;
                            }
                        }
                        return ConstFlow.Normal;
                    }
                    case SyntaxKind.ParameterDeclarationStatement:
                    {
                        var pds = Unsafe.As<ParameterDeclarationStatementSyntax>(item);
                        if (pds.Parameter is ParameterDeclarationSyntax pd)
                        {
                            if (!hasChildScope)
                            {
                                fscope = new ScopeContext { Parent = outerScope };
                                hasChildScope = true;
                            }
                            foreach (var d in pd.Declarators.Nodes)
                            {
                                if (d.Initializer?.Expr is { } ie)
                                {
                                    string pn = d.Name.ValueText;
                                    if (EvalConstString(ie, fscope) is string sv) fscope.StringParams[pn] = sv;
                                    else if (EvalConstBits(ie, fscope, frame, depth + 1) is ConstBits iv)
                                    {
                                        fscope.Params[pn] = iv.ToI64();
                                        fscope.WideParams[pn] = iv;
                                    }
                                }
                            }
                        }
                        return ConstFlow.Normal;
                    }
                    case SyntaxKind.ReturnStatement:
                    {
                        var rs = Unsafe.As<ReturnStatementSyntax>(item);
                        if (rs.ReturnValue is not null)
                        {
                            if (EvalConstBits(rs.ReturnValue, fscope, frame, depth + 1) is not ConstBits rv) { aborted = true; return ConstFlow.Abort; }
                            retVal = rv.Resize(retW, retS);
                        }
                        else retVal = frame.Vars[fname];
                        return ConstFlow.Return;
                    }
                    case SyntaxKind.CaseStatement:
                    {
                        var cs = Unsafe.As<CaseStatementSyntax>(item);
                        if (EvalConstBits(cs.Expr, fscope, frame, depth + 1) is not ConstBits sel) { aborted = true; return ConstFlow.Abort; }
                        SyntaxNode? defStmt = null;
                        foreach (var ci in cs.Items.Items)
                        {
                            if (ci is DefaultCaseItemSyntax dci) defStmt = dci.Clause;
                            else if (ci is StandardCaseItemSyntax sci)
                            {
                                bool hit = false;
                                foreach (var e in sci.Expressions.Nodes)
                                {
                                    if (e is ValueRangeExpressionSyntax vre)
                                    {
                                        if (EvalConstBits(vre.Left, fscope, frame, depth + 1) is ConstBits lv &&
                                            EvalConstBits(vre.Right, fscope, frame, depth + 1) is ConstBits rv &&
                                            ConstBits.Cmp(sel, lv) >= 0 && ConstBits.Cmp(sel, rv) <= 0) { hit = true; break; }
                                    }
                                    else if (EvalConstBits(e, fscope, frame, depth + 1) is ConstBits ev && ConstBits.Cmp(sel, ev) == 0)
                                    { hit = true; break; }
                                }
                                if (hit) return Exec(sci.Clause);
                            }
                        }
                        return defStmt is not null ? Exec(defStmt) : ConstFlow.Normal;
                    }
                    case SyntaxKind.LoopStatement:
                    {
                        var lp = Unsafe.As<LoopStatementSyntax>(item);
                        if (lp.RepeatOrWhile.Kind == TokenKind.WhileKeyword)
                        {
                            while (steps < MaxSteps)
                            {
                                int c = EvalCondBool(lp.Expr);
                                if (c < 0) { aborted = true; return ConstFlow.Abort; }
                                if (c == 0) break;
                                var bf = Exec(lp.Statement);
                                if (bf == ConstFlow.Abort) return ConstFlow.Abort;
                                if (bf == ConstFlow.Return) return ConstFlow.Return;
                                if (bf == ConstFlow.Break) break;
                            }
                        }
                        else if (EvalConstBits(lp.Expr, fscope, frame, depth + 1) is ConstBits cntB)
                        {
                            long cnt = cntB.ToI64();
                            for (long k = 0; k < cnt && steps < MaxSteps; k++)
                            {
                                var bf = Exec(lp.Statement);
                                if (bf == ConstFlow.Abort) return ConstFlow.Abort;
                                if (bf == ConstFlow.Return) return ConstFlow.Return;
                                if (bf == ConstFlow.Break) break;
                            }
                        }
                        return aborted ? ConstFlow.Abort : ConstFlow.Normal;
                    }
                    case SyntaxKind.DoWhileStatement:
                    {
                        var dw = Unsafe.As<DoWhileStatementSyntax>(item);
                        while (steps < MaxSteps)
                        {
                            var bf = Exec(dw.Statement);
                            if (bf == ConstFlow.Abort) return ConstFlow.Abort;
                            if (bf == ConstFlow.Return) return ConstFlow.Return;
                            if (bf == ConstFlow.Break) break;
                            if (EvalCondBool(dw.Expr) <= 0) break;
                        }
                        return aborted ? ConstFlow.Abort : ConstFlow.Normal;
                    }
                    default:
                        return ConstFlow.Normal;
                }
            }

            ConstFlow Exec(SyntaxNode? item)
            {
                if (item is null) return ConstFlow.Normal;
                if (++steps > MaxSteps) { aborted = true; return ConstFlow.Abort; }
                switch (item.Kind)
                {
                    case SyntaxKind.SequentialBlockStatement:
                    case SyntaxKind.ParallelBlockStatement:
                    {
                        var blk = Unsafe.As<BlockStatementSyntax>(item);
                        foreach (var sub in blk.Items.Items)
                        {
                            var fl = Exec(sub);
                            if (fl != ConstFlow.Normal) return fl;
                        }
                        return ConstFlow.Normal;
                    }
                    case SyntaxKind.ExpressionStatement:
                    {
                        var es = Unsafe.As<ExpressionStatementSyntax>(item);
                        if (!ExecAssignExpr(es.Expr)) { aborted = true; return ConstFlow.Abort; }
                        return ConstFlow.Normal;
                    }
                    case SyntaxKind.ConditionalStatement:
                    {
                        var cs = Unsafe.As<ConditionalStatementSyntax>(item);
                        var c0 = cs.Predicate.Conditions.FirstNode;
                        if (c0 is null) { aborted = true; return ConstFlow.Abort; }
                        int c = EvalCondBool(c0.Expr);
                        if (c < 0) { aborted = true; return ConstFlow.Abort; }
                        if (c != 0) return Exec(cs.Statement);
                        return cs.ElseClause?.Clause is { } ec ? Exec(ec) : ConstFlow.Normal;
                    }
                    case SyntaxKind.ForLoopStatement:
                    {
                        var fl = Unsafe.As<ForLoopStatementSyntax>(item);
                        foreach (var initN in fl.Initializers.Nodes)
                        {
                            if (initN is ForVariableDeclarationSyntax fvd) ExecForVarDecl(fvd);
                            else if (initN is ExpressionSyntax ie && !ExecAssignExpr(ie)) { aborted = true; return ConstFlow.Abort; }
                        }
                        while (steps < MaxSteps)
                        {
                            if (fl.StopExpr is not null)
                            {
                                int c = EvalCondBool(fl.StopExpr);
                                if (c < 0) { aborted = true; return ConstFlow.Abort; }
                                if (c == 0) break;
                            }
                            var bf = Exec(fl.Statement);
                            if (bf == ConstFlow.Abort) return ConstFlow.Abort;
                            if (bf == ConstFlow.Return) return ConstFlow.Return;
                            if (bf == ConstFlow.Break) break;
                            foreach (var st in fl.Steps.Nodes)
                                if (!ExecAssignExpr(st)) { aborted = true; return ConstFlow.Abort; }
                        }
                        return aborted ? ConstFlow.Abort : ConstFlow.Normal;
                    }
                    case SyntaxKind.EmptyStatement:
                        return ConstFlow.Normal;
                    case SyntaxKind.JumpStatement:
                    {
                        var js = Unsafe.As<JumpStatementSyntax>(item);
                        return js.BreakOrContinue.Kind == TokenKind.BreakKeyword ? ConstFlow.Break : ConstFlow.Continue;
                    }
                    default:
                        return ExecCold(item);
                }
            }

            foreach (var item in fd.Items.Items)
            {
                var fl = Exec(item);
                if (fl is ConstFlow.Abort or ConstFlow.Return) break;
            }
            if (aborted) return null;
            return retVal ?? frame.Vars[fname].Resize(retW, retS);
        }

        private long? EvalConstFunc(FunctionDeclarationSyntax fd, List<long> args, ScopeContext outerScope, int depth)
        {
            var bargs = new List<ConstBits>(args.Count);
            foreach (long a in args) bargs.Add(ConstBits.FromI64(a, 32, true));
            return EvalConstFuncBits(fd, bargs, outerScope, depth) is ConstBits r ? r.ToI64() : null;
        }

        private UhdmNode MakeBitsConst(in ConstBits bv)
        {
            UhdmNode? signedTs = bv.IsSigned ? GetSignedConstTs() : null;
            var c = db.Create(UhdmObjectType.Constant);
            c.SetInt("VpiSize", bv.Width);
            if (signedTs is not null) c.SetRef("Typespec", signedTs);
            if (bv.Width <= 32 && bv.IsSigned)
            {
                long v = bv.ToI64();
                c.SetInt("VpiConstType", UhdmVpi.VpiIntConst);
                c.SetString("VpiValue", "INT:" + v.ToString(CultureInfo.InvariantCulture));
                c.SetString("VpiDecompile", v.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                string hx = bv.ToHexString();
                c.SetInt("VpiConstType", UhdmVpi.VpiHexConst);
                c.SetString("VpiValue", "HEX:" + hx);
                c.SetString("VpiDecompile", $"{bv.Width}'h{hx}");
            }
            return c;
        }

        private static long PowInt(long b, long e)
        {
            long res = 1;
            for (long i = 0; i < e; i++) res *= b;
            return res;
        }

        private static long? ParseIntText(string s)
        {
            long acc = 0;
            bool any = false;
            foreach (char c in s)
            {
                if (c == '_') continue;
                if (c is >= '0' and <= '9') { acc = acc * 10 + (c - '0'); any = true; }
                else return null;
            }
            return any ? acc : null;
        }

        private static long? ParseVectorLiteral(IntegerVectorExpressionSyntax vec)
        {
            int radix = 10;
            foreach (char c in vec.Base.RawText)
            {
                char lc = char.ToLowerInvariant(c);
                if (lc == 'b') radix = 2;
                else if (lc == 'o') radix = 8;
                else if (lc == 'd') radix = 10;
                else if (lc == 'h') radix = 16;
            }
            ulong acc = 0;
            foreach (char c in vec.Value.RawText)
            {
                if (c == '_') continue;
                char lc = char.ToLowerInvariant(c);
                int d = lc is >= '0' and <= '9' ? lc - '0' : lc is >= 'a' and <= 'f' ? lc - 'a' + 10 : -1;
                if (d < 0 || d >= radix) return null;
                acc = acc * (ulong)radix + (ulong)d;
            }
            return unchecked((long)acc);
        }

        private UhdmNode MakeUIntConst(long value, long sizeBits = 32, bool isSigned = false)
        {
            var c = db.Create(UhdmObjectType.Constant);
            c.SetInt("VpiSize", sizeBits);
            c.SetInt("VpiConstType", isSigned ? UhdmVpi.VpiIntConst : 9 /* vpiUIntConst */);
            c.SetString("VpiValue", (isSigned ? "INT:" : "UINT:") + value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            c.SetString("VpiDecompile", value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return c;
        }

        private UhdmNode MakeRange(long left, long right, UhdmNode parent)
        {
            var r = db.Create(UhdmObjectType.Range);
            r.Parent = parent;
            r.SetInt("VpiSize", Math.Abs(left - right) + 1);
            var l = MakeUIntConst(left, 32, left < 0);
            var ri = MakeUIntConst(right, 32, right < 0);
            l.Parent = r;
            ri.Parent = r;
            r.SetRef("Left_expr", l);
            r.SetRef("Right_expr", ri);
            return r;
        }

        private UhdmNode WrapRefTypespec(UhdmNode? actualTs, UhdmNode parent)
        {
            var rt = db.Create(UhdmObjectType.RefTypespec);
            rt.Parent = parent;
            if (actualTs is not null)
            {
                if (actualTs.Name.Length > 0) rt.SetString("VpiName", actualTs.Name);
                rt.SetRef("Actual_typespec", actualTs);
            }
            return rt;
        }

        private (long Left, long Right)? EvalDimRange(VariableDimensionSyntax dim, ScopeContext scope)
        {
            if (dim.Specifier is not RangeDimensionSpecifierSyntax rds) return null;
            if (rds.Selector is RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } rs)
            {
                if (EvalConst(rs.Left, scope) is long l && EvalConst(rs.Right, scope) is long r)
                    return (l, r);
            }
            else if (rds.Selector is BitSelectSyntax bs)
            {
                if (EvalConst(bs.Expr, scope) is long sz && sz >= 0) return (0, Math.Max(0, sz - 1));
            }
            return null;
        }

        private TypeInfo ResolveDataType(DataTypeSyntax? dt, ScopeContext scope, UhdmNode? owner, SourceManager sm)
        {
            var info = TypeInfo.Default;
            if (dt is null)
            {
                var ts = db.Create(UhdmObjectType.LogicTypespec);
                ts.Parent = owner;
                info.Typespec = ts;
                return info;
            }

            switch (dt)
            {
                case ImplicitTypeSyntax imp:
                {
                    info.IsSigned = imp.Signing.Kind == TokenKind.SignedKeyword;
                    var ts = db.Create(UhdmObjectType.LogicTypespec);
                    ts.Parent = owner;
                    ts.SetBool("VpiSigned", info.IsSigned);
                    ApplyPackedDims(imp.Dimensions.Items, scope, ts, ref info);
                    info.Typespec = ts;
                    info.VarKind = UhdmObjectType.LogicVar;
                    return info;
                }
                case IntegerTypeSyntax it when it.Kind is SyntaxKind.LogicType or SyntaxKind.RegType or SyntaxKind.BitType:
                {
                    bool isBit = it.Kind == SyntaxKind.BitType;
                    info.IsSigned = it.Signing.Kind == TokenKind.SignedKeyword;
                    info.IsTwoState = isBit;
                    var ts = db.Create(isBit ? UhdmObjectType.BitTypespec : UhdmObjectType.LogicTypespec);
                    ts.Parent = owner;
                    SetLoc(ts, dt, sm);
                    ts.SetBool("VpiSigned", info.IsSigned);
                    ApplyPackedDims(it.Dimensions.Items, scope, ts, ref info);
                    info.Typespec = ts;
                    info.VarKind = isBit ? UhdmObjectType.BitVar : UhdmObjectType.LogicVar;
                    return info;
                }
                case IntegerTypeSyntax it:
                {
                    bool isUnsigned = it.Signing.Kind == TokenKind.UnsignedKeyword;
                    UhdmObjectType tsKind;
                    switch (it.Kind)
                    {
                        case SyntaxKind.ByteType:     info.Width = 8;  info.IsTwoState = true;  info.IsSigned = !isUnsigned; tsKind = UhdmObjectType.ByteTypespec; info.VarKind = UhdmObjectType.ByteVar; break;
                        case SyntaxKind.ShortIntType: info.Width = 16; info.IsTwoState = true;  info.IsSigned = !isUnsigned; tsKind = UhdmObjectType.ShortIntTypespec; info.VarKind = UhdmObjectType.ShortIntVar; break;
                        case SyntaxKind.IntType:      info.Width = 32; info.IsTwoState = true;  info.IsSigned = !isUnsigned; tsKind = UhdmObjectType.IntTypespec; info.VarKind = UhdmObjectType.IntVar; break;
                        case SyntaxKind.LongIntType:  info.Width = 64; info.IsTwoState = true;  info.IsSigned = !isUnsigned; tsKind = UhdmObjectType.LongIntTypespec; info.VarKind = UhdmObjectType.LongIntVar; break;
                        case SyntaxKind.IntegerType:  info.Width = 32; info.IsTwoState = false; info.IsSigned = !isUnsigned; tsKind = UhdmObjectType.IntegerTypespec; info.VarKind = UhdmObjectType.IntegerVar; break;
                        default:                      info.Width = 64; info.IsTwoState = false; info.IsSigned = false; tsKind = UhdmObjectType.TimeTypespec; info.VarKind = UhdmObjectType.TimeVar; break;
                    }
                    var ts = db.Create(tsKind);
                    ts.Parent = owner;
                    SetLoc(ts, dt, sm);
                    if (tsKind != UhdmObjectType.TimeTypespec) ts.SetBool("VpiSigned", info.IsSigned);
                    info.Typespec = ts;
                    return info;
                }
                case StructUnionTypeSyntax su:
                {
                    bool isUnion = su.Kind == SyntaxKind.UnionType;
                    var ts = db.Create(isUnion ? UhdmObjectType.UnionTypespec : UhdmObjectType.StructTypespec);
                    ts.Parent = owner;
                    SetLoc(ts, dt, sm);
                    ts.SetBool("VpiPacked", !su.Packed.IsEmpty);
                    if (isUnion && su.TaggedOrSoft.Kind == TokenKind.TaggedKeyword) ts.SetBool("VpiTagged", true);
                    long totalWidth = 0;
                    bool anyFour = false;
                    foreach (var mem in su.Members.Items)
                    {
                        var mti = ResolveDataType(mem.Type, scope, ts, sm);
                        if (!mti.IsTwoState) anyFour = true;
                        foreach (var decl in mem.Declarators.Nodes)
                        {
                            var tm = db.Create(UhdmObjectType.TypespecMember);
                            tm.Parent = ts;
                            SetLoc(tm, decl, sm);
                            tm.SetString("VpiName", decl.Name.ValueText);
                            tm.SetRef("Typespec", WrapRefTypespec(mti.Typespec, tm));
                            ts.AddListRef("Members", tm);
                            totalWidth = isUnion ? Math.Max(totalWidth, mti.Width) : totalWidth + mti.Width;
                        }
                    }
                    info.Typespec = ts;
                    info.Width = Math.Max(1, totalWidth);
                    info.IsSigned = su.Signing.Kind == TokenKind.SignedKeyword;
                    info.IsTwoState = !anyFour;
                    info.VarKind = isUnion ? UhdmObjectType.UnionVar : UhdmObjectType.StructVar;
                    return info;
                }
                case EnumTypeSyntax en:
                {
                    var ts = db.Create(UhdmObjectType.EnumTypespec);
                    ts.Parent = owner;
                    SetLoc(ts, dt, sm);
                    TypeInfo baseTi;
                    if (en.BaseType is not null)
                    {
                        baseTi = ResolveDataType(en.BaseType, scope, ts, sm);
                    }
                    else
                    {
                        baseTi = new TypeInfo { Width = 32, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.IntVar };
                        var bts = db.Create(UhdmObjectType.IntTypespec);
                        bts.Parent = ts;
                        bts.SetBool("VpiSigned", true);
                        baseTi.Typespec = bts;
                    }
                    ts.SetRef("Base_typespec", WrapRefTypespec(baseTi.Typespec, ts));
                    long nextVal = 0;
                    void AddEnumConst(string ename, DeclaratorSyntax decl)
                    {
                        var ec = db.Create(UhdmObjectType.EnumConst);
                        ec.Parent = ts;
                        SetLoc(ec, decl, sm);
                        ec.SetString("VpiName", ename);
                        ec.SetInt("VpiSize", baseTi.Width);
                        ec.SetString("VpiValue", "UINT:" + nextVal);
                        ec.SetString("VpiDecompile", nextVal.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        ts.AddListRef("Enum_consts", ec);
                        scope.Enums[ename] = new EnumConstInfo(ename, nextVal, baseTi.Width, baseTi.IsSigned, ec);
                        scope.WideParams[ename] = ConstBits.FromI64(nextVal, (uint)Math.Max(1L, baseTi.Width), baseTi.IsSigned);
                        nextVal++;
                    }
                    foreach (var decl in en.Members.Nodes)
                    {
                        if (decl.Initializer?.Expr is { } ie && EvalConst(ie, scope) is long ev) nextVal = ev;
                        string baseName = decl.Name.ValueText;
                        if (decl.Dimensions.Items.Length > 0 && EvalDimRange(decl.Dimensions.Items[0], scope) is (long sIdx, long eIdx))
                        {
                            long step = sIdx <= eIdx ? 1 : -1;
                            int count = 0;
                            for (long idx = sIdx; count < 1024; idx += step, count++)
                            {
                                AddEnumConst(baseName + idx.ToString(System.Globalization.CultureInfo.InvariantCulture), decl);
                                if (idx == eIdx) break;
                            }
                            continue;
                        }
                        AddEnumConst(baseName, decl);
                    }
                    info.Typespec = ts;
                    info.Width = baseTi.Width;
                    info.IsSigned = baseTi.IsSigned;
                    info.IsTwoState = baseTi.IsTwoState;
                    info.VarKind = UhdmObjectType.EnumVar;
                    return info;
                }
                case NamedTypeSyntax nt:
                {
                    IdentifierSelectNameSyntax? selName = null;
                    TypeInfo? btdSel = null;
                    if (nt.Name is IdentifierSelectNameSyntax isn)
                    {
                        selName = isn;
                        btdSel = scope.LookupTypedef(isn.Identifier.ValueText);
                    }
                    else if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax pkgId, Right: IdentifierSelectNameSyntax scIsn })
                    {
                        selName = scIsn;
                        var pkgTmp = new ScopeContext();
                        ImportPackageInto(pkgId.Identifier.ValueText, "*", pkgTmp);
                        btdSel = pkgTmp.LookupTypedef(scIsn.Identifier.ValueText);
                    }
                    if (selName is not null && btdSel is TypeInfo btd)
                    {
                        long baseW = Math.Max(1, btd.Width);
                        var allDims = new List<(long Left, long Right)>();
                        foreach (var sel in selName.Selectors.Items)
                        {
                            if (sel.Selector is RangeSelectSyntax rs)
                            {
                                long l = EvalConst(rs.Left, scope) ?? 0;
                                long r = EvalConst(rs.Right, scope) ?? 0;
                                allDims.Add((l, r));
                            }
                            else if (sel.Selector is BitSelectSyntax bs)
                            {
                                long sz = EvalConst(bs.Expr, scope) ?? 1;
                                allDims.Add((0, Math.Max(0, sz - 1)));
                            }
                        }
                        if (btd.PackedDims is { Length: > 0 })
                            allDims.AddRange(btd.PackedDims);
                        else if (baseW > 1)
                            allDims.Add((baseW - 1, 0));
                        long tw = 1;
                        foreach (var (l, r) in allDims) tw *= Math.Abs(l - r) + 1;
                        var pts = db.Create(UhdmObjectType.LogicTypespec);
                        pts.Parent = owner;
                        pts.AddListRef("Ranges", MakeRange(tw - 1, 0, pts));
                        info.Typespec = pts;
                        info.Width = tw;
                        info.IsSigned = btd.IsSigned;
                        info.IsTwoState = btd.IsTwoState;
                        info.ElemStructTs = UnwrapToStructTypespec(btd.Typespec) ?? btd.ElemStructTs;
                        info.PackedDims = [.. allDims];
                        if (info.ElemStructTs is not null) elemStructTsByTs[pts] = info.ElemStructTs;
                        if (info.PackedDims.Length >= 2) packedDimsByTs[pts] = info.PackedDims;
                        return info;
                    }
                    string tname = ExtractNameText(nt.Name);
                    if (scope.LookupTypedef(tname) is TypeInfo td) return td;
                    if (nt.Name is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym })
                    {
                        var tmp = new ScopeContext();
                        ImportPackageInto(pkg.Identifier.ValueText, "*", tmp);
                        if (tmp.LookupTypedef(sym.Identifier.ValueText) is TypeInfo td2) return td2;
                    }
                    var ts = db.Create(UhdmObjectType.LogicTypespec);
                    ts.Parent = owner;
                    ts.SetString("VpiName", tname);
                    info.Typespec = ts;
                    return info;
                }
                case VirtualInterfaceTypeSyntax vit:
                {
                    var ts = db.Create(UhdmObjectType.InterfaceTypespec);
                    ts.Parent = owner;
                    SetLoc(ts, dt, sm);
                    ts.SetString("VpiName", vit.Name.ValueText);
                    info.Typespec = ts;
                    info.Width = 1;
                    info.VarKind = UhdmObjectType.LogicVar;
                    return info;
                }
                default:
                {
                    var ts = db.Create(UhdmObjectType.LogicTypespec);
                    ts.Parent = owner;
                    info.Typespec = ts;
                    return info;
                }
            }
        }

        private void ApplyPackedDims(IReadOnlyList<VariableDimensionSyntax> dimensions, ScopeContext scope, UhdmNode ts, ref TypeInfo info)
        {
            if (dimensions.Count == 0) return;
            var dims = new List<(long Left, long Right)>(dimensions.Count);
            foreach (var dim in dimensions)
            {
                if (EvalDimRange(dim, scope) is (long l, long r))
                    dims.Add((l, r));
            }
            if (dims.Count == 0) return;
            if (dims.Count == 1)
            {
                info.HasExplicitRange = true;
                info.Left = dims[0].Left;
                info.Right = dims[0].Right;
                info.Width = Math.Abs(dims[0].Left - dims[0].Right) + 1;
                ts.SetBool("VpiVector", true);
                ts.AddListRef("Ranges", MakeRange(dims[0].Left, dims[0].Right, ts));
            }
            else
            {
                long totalWidth = 1;
                foreach (var (l, r) in dims) totalWidth *= Math.Abs(l - r) + 1;
                info.HasExplicitRange = true;
                info.Left = totalWidth - 1;
                info.Right = 0;
                info.Width = totalWidth;
                info.PackedDims = [.. dims];
                packedDimsByTs[ts] = info.PackedDims;
                ts.SetBool("VpiVector", true);
                ts.AddListRef("Ranges", MakeRange(totalWidth - 1, 0, ts));
            }
        }

        private TypeInfo? TryResolveTypeExpr(ExpressionSyntax? expr, ScopeContext scope, UhdmNode? owner, SourceManager sm)
        {
            if (expr is null) return null;
            if (expr is IdentifierNameSyntax id)
                return scope.LookupTypedef(id.Identifier.ValueText);
            if (expr is ScopedNameSyntax { Left: IdentifierNameSyntax pkg, Right: IdentifierNameSyntax sym })
            {
                var tmp = new ScopeContext();
                ImportPackageInto(pkg.Identifier.ValueText, "*", tmp);
                return tmp.LookupTypedef(sym.Identifier.ValueText);
            }
            if (expr is DataTypeSyntax dt)
                return ResolveDataType(dt, scope, owner, sm);
            return null;
        }

        private static string ExtractNameText(NameSyntax? name) => name switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            ScopedNameSyntax sc => ExtractNameText(sc.Left) + "::" + ExtractNameText(sc.Right),
            _ => string.Empty,
        };

        private void EnsurePackageElaborated(string pkgName)
        {
            if (elaboratedPackages.Contains(pkgName) || !packages.TryGetValue(pkgName, out var def)) return;
            elaboratedPackages.Add(pkgName);

            var pnode = db.Create(UhdmObjectType.Package);
            pnode.Parent = designNode;
            SetLoc(pnode, def.Syntax, def.Sm);
            pnode.SetString("VpiName", pkgName);
            pnode.SetString("VpiFullName", pkgName);
            designNode?.AddListRef("AllPackages", pnode);

            var pscope = new ScopeContext { ScopeNode = pnode, Parent = rootScope, HierPath = pkgName };
            var pfuncs = new Dictionary<string, FunctionDeclarationSyntax>(StringComparer.Ordinal);
            var pfuncNodes = new Dictionary<string, UhdmNode>(StringComparer.Ordinal);
            var pprops = new Dictionary<string, PropertyDeclarationSyntax>(StringComparer.Ordinal);
            var pseqs = new Dictionary<string, SequenceDeclarationSyntax>(StringComparer.Ordinal);
            var plets = new Dictionary<string, LetDeclarationSyntax>(StringComparer.Ordinal);
            var pcheckers = new HashSet<string>(StringComparer.Ordinal);
            var funcDeclList = new List<FunctionDeclarationSyntax>();

            foreach (var imp in def.Syntax.Header.Imports.Items)
                foreach (var item in imp.Items.Nodes)
                    ImportPackageInto(item.Package.ValueText, item.Item.ValueText, pscope);

            foreach (var m in def.Syntax.Members.Items)
            {
                switch (m)
                {
                    case PackageImportDeclarationSyntax imp:
                        foreach (var item in imp.Items.Nodes)
                            ImportPackageInto(item.Package.ValueText, item.Item.ValueText, pscope);
                        break;
                    case ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd }:
                    {
                        bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        var explicitTypeInfo = ResolveExplicitParamType(pd.Type, pscope);
                        (uint Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            if (explicitTypeInfo is { PackedDims.Length: >= 2 } eti2)
                                pscope.ParamPackedDims[pname] = eti2.PackedDims;
                            if (EvalConstArrayParam(pd, decl, pscope) is { } carr)
                            {
                                pscope.ConstArrays[pname] = carr;
                                continue;
                            }
                            if (decl.Initializer?.Expr is { } ie)
                            {
                                if (EvalConstString(ie, pscope) is string sv)
                                {
                                    pscope.StringParams[pname] = sv;
                                    continue;
                                }
                                if (EvalConstStructParam(pd.Type, ie, pscope) is { } stVal)
                                {
                                    EmitParameter(pscope, pnode, pd.Type, decl, pname, stVal.Full.ToI64(), isLocal, false, def.Sm, stVal.Full);
                                    foreach (var (fname, fb) in stVal.Fields)
                                    {
                                        string fk = $"{pname}.{fname}";
                                        pscope.Params[fk] = fb.ToI64();
                                        pscope.WideParams[fk] = fb;
                                    }
                                    continue;
                                }
                                if (EvalConstBits(ie, pscope, null, 0) is ConstBits bv)
                                {
                                    var cb = CoerceParamBits(ie, bv, explicitWs);
                                    EmitParameter(pscope, pnode, pd.Type, decl, pname, cb.ToI64(), isLocal, false, def.Sm, cb);
                                    continue;
                                }
                            }
                            long val = decl.Initializer?.Expr is { } ie2 ? EvalConst(ie2, pscope) ?? 0 : 0;
                            ConstBits? cbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(val, ew, es) : null;
                            EmitParameter(pscope, pnode, pd.Type, decl, pname, val, isLocal, false, def.Sm, cbOpt);
                        }
                        break;
                    }
                    case TypedefDeclarationSyntax td:
                    {
                        string tname = td.Name.ValueText;
                        var ti = ResolveDataType(td.Type, pscope, pnode, def.Sm);
                        if (ti.Typespec is not null)
                        {
                            ti.Typespec.SetString("VpiName", tname);
                            pnode.AddListRef("Typespecs", ti.Typespec);
                        }
                        pscope.Typedefs[tname] = ti;
                        break;
                    }
                    case FunctionDeclarationSyntax fd:
                    {
                        string fname = ExtractNameText(fd.Prototype.Name);
                        if (fname.Length > 0)
                        {
                            pfuncs[fname] = fd;
                            pscope.FuncDecls[fname] = fd;
                            bool isTask = fd.Kind == SyntaxKind.TaskDeclaration;
                            var tf = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
                            tf.Parent = pnode;
                            SetLoc(tf, fd, def.Sm);
                            tf.SetString("VpiName", fname);
                            tf.SetString("VpiFullName", pkgName + "::" + fname);
                            pnode.AddListRef("Task_funcs", tf);
                            pscope.Functions[fname] = tf;
                            pfuncNodes[fname] = tf;
                            funcDeclList.Add(fd);
                        }
                        break;
                    }
                    case PropertyDeclarationSyntax propDecl:
                    {
                        string propName = propDecl.Name.ValueText;
                        if (propName.Length > 0) pprops[propName] = propDecl;
                        break;
                    }
                    case SequenceDeclarationSyntax seqDecl:
                    {
                        string seqName = seqDecl.Name.ValueText;
                        if (seqName.Length > 0) pseqs[seqName] = seqDecl;
                        break;
                    }
                    case LetDeclarationSyntax letDecl:
                    {
                        string letName = letDecl.Identifier.ValueText;
                        if (letName.Length > 0) plets[letName] = letDecl;
                        break;
                    }
                    case CheckerDeclarationSyntax chkDecl:
                    {
                        string chkName = chkDecl.Name.ValueText;
                        if (chkName.Length > 0) pcheckers.Add(chkName);
                        break;
                    }
                }
            }

            foreach (var fd in funcDeclList)
                ElaborateFunctionBody(fd, pscope, def.Sm);

            foreach (var (ename, einfo) in pscope.Enums)
            {
                pscope.Params[ename] = einfo.Value;
                pscope.WideParams[ename] = ConstBits.FromI64(einfo.Value, (uint)Math.Max(1L, einfo.Width), einfo.IsSigned);
            }

            pkgParams[pkgName] = pscope.Params;
            pkgWideParams[pkgName] = pscope.WideParams;
            pkgStringParams[pkgName] = pscope.StringParams;
            pkgParamPackedDims[pkgName] = pscope.ParamPackedDims;
            pkgConstArrays[pkgName] = pscope.ConstArrays;
            pkgTypedefs[pkgName] = pscope.Typedefs;
            pkgEnums[pkgName] = pscope.Enums;
            pkgFuncDecls[pkgName] = pfuncs;
            pkgFunctions[pkgName] = pfuncNodes;
            pkgPropDecls[pkgName] = pprops;
            pkgSeqDecls[pkgName] = pseqs;
            pkgLetDecls[pkgName] = plets;
            pkgCheckers[pkgName] = pcheckers;
        }

        private void ImportPackageInto(string pkgName, string itemName, ScopeContext target)
        {
            if (!packages.ContainsKey(pkgName)) return;
            EnsurePackageElaborated(pkgName);
            bool all = string.IsNullOrEmpty(itemName) || itemName == "*";

            if (pkgParams.TryGetValue(pkgName, out var pm))
                foreach (var (k, v) in pm)
                    if (all || k == itemName) target.Params[k] = v;
            if (pkgWideParams.TryGetValue(pkgName, out var wm))
                foreach (var (k, v) in wm)
                    if (all || k == itemName) target.WideParams[k] = v;
            if (pkgStringParams.TryGetValue(pkgName, out var sm))
                foreach (var (k, v) in sm)
                    if (all || k == itemName) target.StringParams[k] = v;
            if (pkgParamPackedDims.TryGetValue(pkgName, out var pdm))
                foreach (var (k, v) in pdm)
                    if (all || k == itemName) target.ParamPackedDims[k] = v;
            if (pkgConstArrays.TryGetValue(pkgName, out var cam))
                foreach (var (k, v) in cam)
                    if (all || k == itemName) target.ConstArrays[k] = v;
            if (pkgTypedefs.TryGetValue(pkgName, out var tm))
                foreach (var (k, v) in tm)
                    if (all || k == itemName) target.Typedefs[k] = v;
            if (pkgEnums.TryGetValue(pkgName, out var em))
                foreach (var (k, v) in em)
                    if (all || k == itemName) target.Enums[k] = v;
            if (pkgFuncDecls.TryGetValue(pkgName, out var fdm))
                foreach (var (k, v) in fdm)
                    if (all || k == itemName) target.FuncDecls[k] = v;
            if (pkgFunctions.TryGetValue(pkgName, out var fm))
                foreach (var (k, v) in fm)
                    if (all || k == itemName) target.Functions[k] = v;
            if (pkgPropDecls.TryGetValue(pkgName, out var prm))
                foreach (var (k, v) in prm)
                    if (all || k == itemName) target.PropDecls[k] = v;
            if (pkgSeqDecls.TryGetValue(pkgName, out var sqm))
                foreach (var (k, v) in sqm)
                    if (all || k == itemName) target.SeqDecls[k] = v;
            if (pkgLetDecls.TryGetValue(pkgName, out var lm))
                foreach (var (k, v) in lm)
                    if (all || k == itemName) target.LetDecls[k] = v;
            if (pkgCheckers.TryGetValue(pkgName, out var cm))
                foreach (var c in cm)
                    if (all || c == itemName) target.Checkers.Add(c);
        }

        private void EmitTypeParameter(ScopeContext scope, UhdmNode owner, TypeAssignmentSyntax decl,
            string pname, TypeInfo ti, bool isLocal, SourceManager sm)
        {
            scope.Typedefs[pname] = ti;
            var tp = db.Create(UhdmObjectType.TypeParameter);
            tp.Parent = owner;
            SetLoc(tp, decl, sm);
            tp.SetString("VpiName", pname);
            tp.SetString("VpiFullName", scope.HierPath + "." + pname);
            tp.SetBool("VpiLocalParam", isLocal);
            if (ti.Typespec is not null) tp.SetRef("Typespec", WrapRefTypespec(ti.Typespec, tp));
            owner.AddListRef("Parameters", tp);
        }

        private static bool InterfaceHasModport(ModuleDef idef, string mpName)
        {
            foreach (var mem in idef.Syntax.Members.Items)
            {
                if (mem is ModportDeclarationSyntax mpd)
                {
                    foreach (var item in mpd.Items.Nodes)
                        if (item.Name.ValueText == mpName) return true;
                }
            }
            return false;
        }

        private static Dictionary<string, TokenKind> ExtractModportDirs(ModuleDef idef, string? modportName)
        {
            var dirs = new Dictionary<string, TokenKind>(StringComparer.Ordinal);
            if (modportName is null) return dirs;
            foreach (var mem in idef.Syntax.Members.Items)
            {
                if (mem is ModportDeclarationSyntax mpd)
                {
                    foreach (var item in mpd.Items.Nodes)
                    {
                        if (item.Name.ValueText != modportName) continue;
                        foreach (var p in item.Ports.Ports.Nodes)
                        {
                            if (p is ModportSimplePortListSyntax spl)
                            {
                                var dir = spl.Direction.Kind;
                                foreach (var mp in spl.Ports.Nodes)
                                {
                                    if (mp is ModportNamedPortSyntax np) dirs[np.Name.ValueText] = dir;
                                    else if (mp is ModportExplicitPortSyntax ep) dirs[ep.Name.ValueText] = dir;
                                }
                            }
                        }
                    }
                }
            }
            return dirs;
        }

        private string? ExtractIfaceFromDataType(DataTypeSyntax? dt) =>
            dt is NamedTypeSyntax { Name: IdentifierNameSyntax id } && interfaces.ContainsKey(id.Identifier.ValueText)
                ? id.Identifier.ValueText : null;

        private List<long>? EvalUnpackedDimIndices(SyntaxList<VariableDimensionSyntax> dims, ScopeContext scope)
        {
            if (dims.Count == 0) return null;
            var first = dims.Items[0];
            SyntaxNode? inner = first.Specifier is RangeDimensionSpecifierSyntax rds ? rds.Selector : first.Specifier;
            var indices = new List<long>();
            if (inner is RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } rs)
            {
                if (EvalConst(rs.Left, scope) is not long lv || EvalConst(rs.Right, scope) is not long rv) return null;
                long count = Math.Abs(lv - rv) + 1;
                if (count <= 0 || count > 4096) return null;
                long step = lv <= rv ? 1 : -1;
                for (long k = 0, cur = lv; k < count; k++, cur += step) indices.Add(cur);
            }
            else if (inner is BitSelectSyntax bs)
            {
                if (EvalConst(bs.Expr, scope) is not long sz || sz <= 0 || sz > 4096) return null;
                for (long k = 0; k < sz; k++) indices.Add(k);
            }
            else return null;
            return indices;
        }

        private ScopeContext EvalIfaceScopeParams(ModuleDef ifaceDef,
            IReadOnlyDictionary<string, (long Val, ConstBits? Bits)>? portParamOv = null)
        {
            var ifaceScope = new ScopeContext { Parent = rootScope };
            void ProcessPd(ParameterDeclarationSyntax pd)
            {
                bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                foreach (var decl in pd.Declarators.Nodes)
                {
                    string k = decl.Name.ValueText;
                    if (!isLocal && portParamOv is not null && portParamOv.TryGetValue(k, out var ov))
                    {
                        ifaceScope.Params[k] = ov.Val;
                        ifaceScope.WideParams[k] = ov.Bits ?? ConstBits.FromI64(ov.Val, 32, true);
                        continue;
                    }
                    if (decl.Initializer?.Expr is { } ie)
                    {
                        if (EvalConstBits(ie, ifaceScope, null, 0) is ConstBits wb)
                        {
                            ifaceScope.Params[k] = wb.ToI64();
                            ifaceScope.WideParams[k] = wb;
                        }
                        else if (EvalConst(ie, ifaceScope) is long v)
                        {
                            ifaceScope.Params[k] = v;
                            ifaceScope.WideParams[k] = ConstBits.FromI64(v, 32, true);
                        }
                    }
                }
            }
            if (ifaceDef.Syntax.Header.Parameters is not null)
            {
                foreach (var pnode in ifaceDef.Syntax.Header.Parameters.Declarations.Nodes)
                    if (pnode is ParameterDeclarationSyntax pd) ProcessPd(pd);
            }
            foreach (var mem in ifaceDef.Syntax.Members.Items)
                if (mem is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd }) ProcessPd(pd);
            return ifaceScope;
        }

        private IfacePortInfo ElaborateInterfaceAnsiPort(
            string ifaceName,
            ModuleDef ifaceDef,
            string? modportName,
            string pname,
            SyntaxList<VariableDimensionSyntax> portDims,
            SyntaxNode locSyn,
            ScopeContext scope,
            UhdmNode modNode,
            ref long portIdx,
            SourceManager sm,
            IReadOnlyDictionary<string, (long Val, ConstBits? Bits)>? portParamOv = null)
        {
            var ifaceScope = EvalIfaceScopeParams(ifaceDef, portParamOv);
            ifaceScope.ScopeNode = modNode;
            foreach (var (k, v) in ifaceScope.Params) scope.Params[$"{pname}.{k}"] = v;
            foreach (var (k, wb) in ifaceScope.WideParams) scope.WideParams[$"{pname}.{k}"] = wb;

            var mpDirs = ExtractModportDirs(ifaceDef, modportName);
            bool filterByMp = modportName is not null && mpDirs.Count > 0;
            if (filterByMp)
                scope.IfacePortMpMembers[pname] = new HashSet<string>(mpDirs.Keys, StringComparer.Ordinal);
            var indices = EvalUnpackedDimIndices(portDims, scope);
            if (indices is not null) scope.IfaceArrays[pname] = (ifaceName, indices);

            var expanded = new List<(long? Idx, string MemberName, UhdmNode Port)>();
            var prefixes = new List<(long? Idx, string Prefix)>();
            if (indices is not null)
                foreach (long idx in indices) prefixes.Add((idx, $"{pname}[{idx}]"));
            else
                prefixes.Add((null, pname));

            foreach (var (optIdx, pfx) in prefixes)
            {
                foreach (var mem in ifaceDef.Syntax.Members.Items)
                {
                    if (mem is DataDeclarationSyntax dd)
                    {
                        var ti = ResolveDataType(dd.Type, ifaceScope, modNode, ifaceDef.Sm);
                        foreach (var decl in dd.Declarators.Nodes)
                        {
                            string mname = decl.Name.ValueText;
                            if (filterByMp && !mpDirs.ContainsKey(mname)) continue;
                            var dirTok = mpDirs.TryGetValue(mname, out var d) ? d : TokenKind.InOutKeyword;
                            string flatName = $"{pfx}.{mname}";
                            var sig = EmitSignalDecl(scope, modNode, flatName, ti, isNet: false, decl, isPort: true, sm);
                            var port = CreatePort(modNode, flatName, TokenToVpiDir(dirTok), sig, ti, portIdx++, locSyn, sm);
                            expanded.Add((optIdx, mname, port));
                        }
                    }
                    else if (mem is NetDeclarationSyntax nd)
                    {
                        var ti = ResolveDataType(nd.Type, ifaceScope, modNode, ifaceDef.Sm);
                        foreach (var decl in nd.Declarators.Nodes)
                        {
                            string mname = decl.Name.ValueText;
                            if (filterByMp && !mpDirs.ContainsKey(mname)) continue;
                            var dirTok = mpDirs.TryGetValue(mname, out var d) ? d : TokenKind.InOutKeyword;
                            string flatName = $"{pfx}.{mname}";
                            var sig = EmitSignalDecl(scope, modNode, flatName, ti, isNet: true, decl, isPort: true, sm);
                            var port = CreatePort(modNode, flatName, TokenToVpiDir(dirTok), sig, ti, portIdx++, locSyn, sm);
                            expanded.Add((optIdx, mname, port));
                        }
                    }
                }
            }
            return new IfacePortInfo(ifaceName, indices, expanded);
        }

        private void WireInterfacePortConn(
            IfacePortInfo ifinfo,
            PropertyExprSyntax? actualPropExpr,
            string fallbackName,
            ScopeContext scope,
            SourceManager sm)
        {
            var baseParts = new List<string>();
            ExpressionSyntax? innerExpr = actualPropExpr is not null ? UnwrapPropExpr(actualPropExpr) : null;
            if (innerExpr is not null)
            {
                if (!CollectDottedPartsEval(innerExpr, scope, baseParts) || baseParts.Count == 0)
                {
                    baseParts.Clear();
                    string s = new SyntaxPrinter().Print(innerExpr).ToString().Trim();
                    if (s.Length > 0)
                        foreach (var part in s.Split('.')) baseParts.Add(part.Trim());
                }
            }
            else if (fallbackName.Length > 0)
            {
                baseParts.Add(fallbackName);
            }
            if (baseParts.Count == 0) return;

            // Strip trailing modport qualifier (e.g. `u_tl.dev` -> `u_tl`) when it matches a modport on the interface
            if (baseParts.Count >= 2 && interfaces.TryGetValue(ifinfo.IfaceName, out var idef))
            {
                if (InterfaceHasModport(idef, baseParts[^1]))
                    baseParts.RemoveAt(baseParts.Count - 1);
            }
            List<long>? actualArrayIdxs = null;
            if (ifinfo.Indices is not null && baseParts.Count == 1 && scope.LookupIfaceArray(baseParts[0]) is { } arr)
                actualArrayIdxs = arr.Indices;
            HashSet<string>? allowedMpMembers = null;
            if (baseParts.Count == 1)
            {
                int br = baseParts[0].IndexOf('[');
                string baseRoot = br >= 0 ? baseParts[0][..br] : baseParts[0];
                allowedMpMembers = scope.LookupIfacePortMpMembers(baseRoot);
            }

            foreach (var (optFidx, mname, pid) in ifinfo.Expanded)
            {
                if (allowedMpMembers is not null && !allowedMpMembers.Contains(mname))
                    continue;
                var fullParts = new List<string>(baseParts.Count + 1);
                fullParts.AddRange(baseParts);
                if (optFidx is long fidx && ifinfo.Indices is { } fidxs && actualArrayIdxs is not null)
                {
                    int pos = fidxs.IndexOf(fidx);
                    if (pos >= 0 && pos < actualArrayIdxs.Count)
                        fullParts[^1] += $"[{actualArrayIdxs[pos]}]";
                }
                fullParts.Add(mname);
                var hp = db.Create(UhdmObjectType.HierPath);
                hp.Parent = pid;
                if (innerExpr is not null) SetLoc(hp, innerExpr, sm);
                hp.SetString("VpiFullName", string.Join('.', fullParts));
                for (int i = 0; i < fullParts.Count; i++)
                {
                    var decl = i == 0 ? scope.LookupDecl(fullParts[i]) : null;
                    hp.AddListRef("Path_elems", MakeRefObj(fullParts[i], decl, hp));
                }
                pid.SetRef("High_conn", hp);
            }
        }

        private UhdmNode? ElaborateModule(ModuleDef def, string instName, string hierPath, bool isTop,
            UhdmNode parentNode, IReadOnlyDictionary<string, long> namedOverrides, List<long> orderedOverrides, int depth,
            IReadOnlyDictionary<string, TypeInfo>? namedTypeOverrides = null, List<TypeInfo?>? orderedTypeOverrides = null,
            IReadOnlyDictionary<string, string>? namedStrOverrides = null, List<string?>? orderedStrOverrides = null,
            IReadOnlyDictionary<string, ConstBits>? namedBitsOverrides = null, List<ConstBits?>? orderedBitsOverrides = null,
            IReadOnlyDictionary<string, Dictionary<string, (long Val, ConstBits? Bits)>>? ifaceParamOverrides = null,
            ScopeContext? callerScope = null)
        {
            if (depth > options.MaxDepth)
            {
                AddError("module instantiation depth exceeded at " + hierPath);
                return null;
            }

            var mod = def.Syntax;
            var sm = def.Sm;
            string defName = mod.Header.Name.ValueText;

            var inst = db.Create(UhdmObjectType.ModuleInst);
            inst.Parent = parentNode;
            SetLoc(inst, mod, sm);
            inst.SetString("VpiDefName", "work@" + defName);
            inst.SetString("VpiName", instName);
            inst.SetString("VpiFullName", hierPath);
            inst.SetBool("VpiTopModule", isTop);

            var scope = new ScopeContext { ScopeNode = inst, Parent = rootScope, HierPath = hierPath };

            foreach (var imp in mod.Header.Imports.Items)
                foreach (var item in imp.Items.Nodes)
                    ImportPackageInto(item.Package.ValueText, item.Item.ValueText, scope);

            int paramPos = 0;
            if (mod.Header.Parameters is not null)
            {
                foreach (var pbase in mod.Header.Parameters.Declarations.Nodes)
                {
                    if (pbase is ParameterDeclarationSyntax pd)
                    {
                        bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        var explicitTypeInfo = ResolveExplicitParamType(pd.Type, scope);
                        (uint Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            if (explicitTypeInfo is { PackedDims.Length: >= 2 } eti2)
                                scope.ParamPackedDims[pname] = eti2.PackedDims;
                            int curPos = paramPos;
                            if (!isLocal) paramPos++;

                            bool overridden = false;
                            if (!isLocal)
                            {
                                if (namedStrOverrides is not null && namedStrOverrides.TryGetValue(pname, out var sov)) { scope.StringParams[pname] = sov; continue; }
                                if (orderedStrOverrides is not null && curPos < orderedStrOverrides.Count && orderedStrOverrides[curPos] is string osov) { scope.StringParams[pname] = osov; continue; }
                                if (namedBitsOverrides is not null && namedBitsOverrides.TryGetValue(pname, out var bov))
                                {
                                    var cb = CoerceParamBits(null, bov, explicitWs);
                                    EmitParameter(scope, inst, pd.Type, decl, pname, cb.ToI64(), isLocal, true, sm, cb);
                                    continue;
                                }
                                if (orderedBitsOverrides is not null && curPos < orderedBitsOverrides.Count && orderedBitsOverrides[curPos] is ConstBits obov)
                                {
                                    var cb = CoerceParamBits(null, obov, explicitWs);
                                    EmitParameter(scope, inst, pd.Type, decl, pname, cb.ToI64(), isLocal, true, sm, cb);
                                    continue;
                                }
                                if (namedOverrides.TryGetValue(pname, out long ov))
                                {
                                    ConstBits? cbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(ov, ew, es) : null;
                                    EmitParameter(scope, inst, pd.Type, decl, pname, ov, isLocal, true, sm, cbOpt);
                                    continue;
                                }
                                if (curPos < orderedOverrides.Count)
                                {
                                    long ov2 = orderedOverrides[curPos];
                                    ConstBits? cbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(ov2, ew, es) : null;
                                    EmitParameter(scope, inst, pd.Type, decl, pname, ov2, isLocal, true, sm, cbOpt);
                                    continue;
                                }
                            }
                            if (EvalConstArrayParam(pd, decl, scope) is { } carr)
                            {
                                scope.ConstArrays[pname] = carr;
                                continue;
                            }
                            if (decl.Initializer?.Expr is { } ie)
                            {
                                if (EvalConstString(ie, scope) is string sv) { scope.StringParams[pname] = sv; continue; }
                                if (EvalConstStructParam(pd.Type, ie, scope) is { } stVal)
                                {
                                    EmitParameter(scope, inst, pd.Type, decl, pname, stVal.Full.ToI64(), isLocal, overridden, sm, stVal.Full);
                                    foreach (var (fname, fb) in stVal.Fields)
                                    {
                                        string fk = $"{pname}.{fname}";
                                        scope.Params[fk] = fb.ToI64();
                                        scope.WideParams[fk] = fb;
                                    }
                                    continue;
                                }
                                if (EvalConstBits(ie, scope, null, 0) is ConstBits bv)
                                {
                                    var cb = CoerceParamBits(ie, bv, explicitWs);
                                    EmitParameter(scope, inst, pd.Type, decl, pname, cb.ToI64(), isLocal, overridden, sm, cb);
                                    continue;
                                }
                            }
                            long val = decl.Initializer?.Expr is { } ie2 ? EvalConst(ie2, scope) ?? 0 : 0;
                            ConstBits? fbOpt = explicitWs is (uint ew2, bool es2) ? ConstBits.FromI64(val, ew2, es2) : null;
                            EmitParameter(scope, inst, pd.Type, decl, pname, val, isLocal, overridden, sm, fbOpt);
                        }
                    }
                    else if (pbase is TypeParameterDeclarationSyntax tpd)
                    {
                        bool isLocal = tpd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        foreach (var decl in tpd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            var ti = TypeInfo.Default;
                            bool overridden = false;
                            if (!isLocal)
                            {
                                if (namedTypeOverrides is not null && namedTypeOverrides.TryGetValue(pname, out var ov)) { ti = ov; overridden = true; }
                                else if (orderedTypeOverrides is not null && paramPos < orderedTypeOverrides.Count && orderedTypeOverrides[paramPos] is TypeInfo ovi) { ti = ovi; overridden = true; }
                                paramPos++;
                            }
                            if (!overridden && decl.Assignment?.Type is { } dt)
                                ti = ResolveDataType(dt, scope, inst, sm);
                            EmitTypeParameter(scope, inst, decl, pname, ti, isLocal, sm);
                        }
                    }
                }
            }

            static void FlattenGenRegions(IReadOnlyList<MemberSyntax> mems, List<MemberSyntax> dst)
            {
                foreach (var mem in mems)
                {
                    if (mem is GenerateRegionSyntax gr) FlattenGenRegions(gr.Members.Items, dst);
                    else dst.Add(mem);
                }
            }
            var flatMembers = new List<MemberSyntax>();
            FlattenGenRegions(mod.Members.Items, flatMembers);

            foreach (var m in flatMembers)
            {
                if (m is PackageImportDeclarationSyntax imp)
                {
                    foreach (var item in imp.Items.Nodes) ImportPackageInto(item.Package.ValueText, item.Item.ValueText, scope);
                }
                else if (m is TypedefDeclarationSyntax td)
                {
                    string tname = td.Name.ValueText;
                    var ti = ResolveDataType(td.Type, scope, inst, sm);
                    if (ti.Typespec is not null)
                    {
                        ti.Typespec.SetString("VpiName", tname);
                        inst.AddListRef("Typespecs", ti.Typespec);
                    }
                    scope.Typedefs[tname] = ti;
                }
                else if (m is FunctionDeclarationSyntax fd)
                {
                    string fname = ExtractNameText(fd.Prototype.Name);
                    if (fname.Length > 0) scope.FuncDecls[fname] = fd;
                }
                else if (m is LetDeclarationSyntax ld)
                {
                    string lname = ld.Identifier.ValueText;
                    if (lname.Length > 0) scope.LetDecls[lname] = ld;
                }
            }

            var portMap = new Dictionary<string, UhdmNode>(StringComparer.Ordinal);
            var modLogicalPorts = new List<LogicalPort>();
            var nonAnsiPortNames = new List<string>();
            var nonAnsiPortSet = new HashSet<string>(StringComparer.Ordinal);
            long nonAnsiIfacePortIdx = 0;
            if (mod.Header.Ports is AnsiPortListSyntax apl)
            {
                long curDir = UhdmVpi.VpiInput;
                bool curIsNet = false;
                var curTi = TypeInfo.Default;
                long portIdx = 0;
                foreach (var pm in apl.Ports.Nodes)
                {
                    if (pm is not ImplicitAnsiPortSyntax iap) continue;
                    if (iap.Header is InterfacePortHeaderSyntax iph)
                    {
                        string ifaceName = iph.NameOrKeyword.ValueText;
                        string? modportName = iph.Modport?.Member.ValueText;
                        string ipname = iap.Declarator.Name.ValueText;
                        if (interfaces.TryGetValue(ifaceName, out var ifaceDef))
                        {
                            Dictionary<string, (long Val, ConstBits? Bits)>? pov = null;
                            ifaceParamOverrides?.TryGetValue(ipname, out pov);
                            var info = ElaborateInterfaceAnsiPort(ifaceName, ifaceDef, modportName, ipname,
                                iap.Declarator.Dimensions, iap, scope, inst, ref portIdx, sm, pov);
                            if (!ifacePorts.TryGetValue(inst, out var ifMap))
                                ifacePorts[inst] = ifMap = new Dictionary<string, IfacePortInfo>(StringComparer.Ordinal);
                            ifMap[ipname] = info;
                            modLogicalPorts.Add(new LogicalPort(null, ipname));
                            continue;
                        }
                    }
                    else if (iap.Header is VariablePortHeaderSyntax vphIf && vphIf.Direction.IsEmpty && vphIf.VarKeyword.IsEmpty)
                    {
                        if (ExtractIfaceFromDataType(vphIf.DataType) is { } ifaceName && interfaces.TryGetValue(ifaceName, out var ifaceDef))
                        {
                            string ipname = iap.Declarator.Name.ValueText;
                            Dictionary<string, (long Val, ConstBits? Bits)>? pov = null;
                            ifaceParamOverrides?.TryGetValue(ipname, out pov);
                            var info = ElaborateInterfaceAnsiPort(ifaceName, ifaceDef, null, ipname,
                                iap.Declarator.Dimensions, iap, scope, inst, ref portIdx, sm, pov);
                            if (!ifacePorts.TryGetValue(inst, out var ifMap))
                                ifacePorts[inst] = ifMap = new Dictionary<string, IfacePortInfo>(StringComparer.Ordinal);
                            ifMap[ipname] = info;
                            modLogicalPorts.Add(new LogicalPort(null, ipname));
                            continue;
                        }
                    }
                    DataTypeSyntax? dt = null;
                    if (iap.Header is VariablePortHeaderSyntax vph)
                    {
                        bool isEmptyImplicit = vph.DataType is ImplicitTypeSyntax imp
                            && imp.Signing.IsEmpty && imp.Dimensions.Count == 0;
                        if (!(vph.Direction.IsEmpty && vph.VarKeyword.IsEmpty && isEmptyImplicit))
                        {
                            if (!vph.Direction.IsEmpty) curDir = TokenToVpiDir(vph.Direction.Kind);
                            curIsNet = false;
                            dt = vph.DataType;
                        }
                    }
                    else if (iap.Header is NetPortHeaderSyntax nph)
                    {
                        if (!nph.Direction.IsEmpty) curDir = TokenToVpiDir(nph.Direction.Kind);
                        curIsNet = true;
                        dt = nph.DataType;
                    }
                    if (dt is not null) curTi = ResolveDataType(dt, scope, inst, sm);
                    string pname = iap.Declarator.Name.ValueText;
                    var sig = EmitSignalDecl(scope, inst, pname, curTi, curIsNet, iap.Declarator, isPort: true, sm);
                    AttachAttributes(sig, iap.Attributes, scope, sm, out _, out _);
                    var port = CreatePort(inst, pname, curDir, sig, curTi, portIdx++, iap, sm);
                    AttachAttributes(port, iap.Attributes, scope, sm, out _, out _);
                    if (iap.Declarator.Initializer?.Expr is { } defExpr)
                        portDefaults[port] = (defExpr, sm);
                    portMap[pname] = port;
                    modLogicalPorts.Add(new LogicalPort(port, null));
                }
                if (modLogicalPorts.Count > 0)
                    logicalPorts[inst] = modLogicalPorts;
            }
            else if (mod.Header.Ports is NonAnsiPortListSyntax napl)
            {
                foreach (var np in napl.Ports.Nodes)
                {
                    string pname = np switch
                    {
                        ImplicitNonAnsiPortSyntax { Expr: PortReferenceSyntax pr } => pr.Name.ValueText,
                        ExplicitNonAnsiPortSyntax enap => enap.Name.ValueText,
                        _ => string.Empty,
                    };
                    if (pname.Length == 0) continue;
                    nonAnsiPortNames.Add(pname);
                    nonAnsiPortSet.Add(pname);
                    var port = db.Create(UhdmObjectType.Port);
                    port.Parent = inst;
                    SetLoc(port, np, sm);
                    port.SetString("VpiName", pname);
                    portMap[pname] = port;
                }
            }

            var nonAnsiIfacePorts = new HashSet<string>(StringComparer.Ordinal);

            bool hasTaskFuncs = false;
            foreach (var m in flatMembers)
            {
                switch (m)
                {
                    case ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd }:
                    {
                        bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        var explicitTypeInfo = ResolveExplicitParamType(pd.Type, scope);
                        (uint Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            if (explicitTypeInfo is { PackedDims.Length: >= 2 } eti2)
                                scope.ParamPackedDims[pname] = eti2.PackedDims;
                            int curPos = paramPos;
                            if (!isLocal) paramPos++;

                            if (!isLocal)
                            {
                                if (namedStrOverrides is not null && namedStrOverrides.TryGetValue(pname, out var sov)) { scope.StringParams[pname] = sov; continue; }
                                if (orderedStrOverrides is not null && curPos < orderedStrOverrides.Count && orderedStrOverrides[curPos] is string osov) { scope.StringParams[pname] = osov; continue; }
                                if (namedBitsOverrides is not null && namedBitsOverrides.TryGetValue(pname, out var bov))
                                {
                                    var cb = CoerceParamBits(null, bov, explicitWs);
                                    EmitParameter(scope, inst, pd.Type, decl, pname, cb.ToI64(), isLocal, true, sm, cb);
                                    continue;
                                }
                                if (orderedBitsOverrides is not null && curPos < orderedBitsOverrides.Count && orderedBitsOverrides[curPos] is ConstBits obov)
                                {
                                    var cb = CoerceParamBits(null, obov, explicitWs);
                                    EmitParameter(scope, inst, pd.Type, decl, pname, cb.ToI64(), isLocal, true, sm, cb);
                                    continue;
                                }
                                if (namedOverrides.TryGetValue(pname, out long ov))
                                {
                                    ConstBits? cbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(ov, ew, es) : null;
                                    EmitParameter(scope, inst, pd.Type, decl, pname, ov, isLocal, true, sm, cbOpt);
                                    continue;
                                }
                                if (curPos < orderedOverrides.Count)
                                {
                                    long ov2 = orderedOverrides[curPos];
                                    ConstBits? cbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(ov2, ew, es) : null;
                                    EmitParameter(scope, inst, pd.Type, decl, pname, ov2, isLocal, true, sm, cbOpt);
                                    continue;
                                }
                            }
                            if (EvalConstArrayParam(pd, decl, scope) is { } carr)
                            {
                                scope.ConstArrays[pname] = carr;
                                continue;
                            }
                            if (decl.Initializer?.Expr is { } ie)
                            {
                                if (EvalConstString(ie, scope) is string sv) { scope.StringParams[pname] = sv; continue; }
                                if (EvalConstStructParam(pd.Type, ie, scope) is { } stVal)
                                {
                                    EmitParameter(scope, inst, pd.Type, decl, pname, stVal.Full.ToI64(), isLocal, false, sm, stVal.Full);
                                    foreach (var (fname, fb) in stVal.Fields)
                                    {
                                        string fk = $"{pname}.{fname}";
                                        scope.Params[fk] = fb.ToI64();
                                        scope.WideParams[fk] = fb;
                                    }
                                    continue;
                                }
                                if (EvalConstBits(ie, scope, null, 0) is ConstBits bv)
                                {
                                    var cb = CoerceParamBits(ie, bv, explicitWs);
                                    EmitParameter(scope, inst, pd.Type, decl, pname, cb.ToI64(), isLocal, false, sm, cb);
                                    continue;
                                }
                            }
                            long val = decl.Initializer?.Expr is { } ie2 ? EvalConst(ie2, scope) ?? 0 : 0;
                            ConstBits? fbOpt = explicitWs is (uint ew2, bool es2) ? ConstBits.FromI64(val, ew2, es2) : null;
                            EmitParameter(scope, inst, pd.Type, decl, pname, val, isLocal, false, sm, fbOpt);
                        }
                        break;
                    }
                    case ParameterDeclarationStatementSyntax { Parameter: TypeParameterDeclarationSyntax tpd }:
                    {
                        bool isLocal = tpd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        foreach (var decl in tpd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            var ti = TypeInfo.Default;
                            bool overridden = false;
                            if (!isLocal)
                            {
                                if (namedTypeOverrides is not null && namedTypeOverrides.TryGetValue(pname, out var ov)) { ti = ov; overridden = true; }
                                else if (orderedTypeOverrides is not null && paramPos < orderedTypeOverrides.Count && orderedTypeOverrides[paramPos] is TypeInfo ovi) { ti = ovi; overridden = true; }
                                paramPos++;
                            }
                            if (!overridden && decl.Assignment?.Type is { } dt)
                                ti = ResolveDataType(dt, scope, inst, sm);
                            EmitTypeParameter(scope, inst, decl, pname, ti, isLocal, sm);
                        }
                        break;
                    }
                    case PortDeclarationSyntax pd:
                    {
                        if (pd.Header is InterfacePortHeaderSyntax iph)
                        {
                            string ifaceName = iph.NameOrKeyword.ValueText;
                            string? modportName = iph.Modport?.Member.ValueText;
                            if (interfaces.TryGetValue(ifaceName, out var ifaceDef))
                            {
                                foreach (var decl in pd.Declarators.Nodes)
                                {
                                    string pname = decl.Name.ValueText;
                                    Dictionary<string, (long Val, ConstBits? Bits)>? pov = null;
                                    ifaceParamOverrides?.TryGetValue(pname, out pov);
                                    var info = ElaborateInterfaceAnsiPort(ifaceName, ifaceDef, modportName, pname,
                                        decl.Dimensions, pd, scope, inst, ref nonAnsiIfacePortIdx, sm, pov);
                                    if (!ifacePorts.TryGetValue(inst, out var ifMap))
                                        ifacePorts[inst] = ifMap = new Dictionary<string, IfacePortInfo>(StringComparer.Ordinal);
                                    ifMap[pname] = info;
                                    nonAnsiIfacePorts.Add(pname);
                                }
                                break;
                            }
                        }
                        long dir = UhdmVpi.VpiInput;
                        bool isNet = true;
                        DataTypeSyntax? dt = null;
                        if (pd.Header is VariablePortHeaderSyntax vph)
                        {
                            dir = TokenToVpiDir(vph.Direction.Kind);
                            isNet = vph.VarKeyword.IsEmpty && vph.DataType is ImplicitTypeSyntax;
                            dt = vph.DataType;
                        }
                        else if (pd.Header is NetPortHeaderSyntax nph)
                        {
                            dir = TokenToVpiDir(nph.Direction.Kind);
                            isNet = true;
                            dt = nph.DataType;
                        }
                        var ti = ResolveDataType(dt, scope, inst, sm);
                        foreach (var decl in pd.Declarators.Nodes)
                        {
                            string pname = decl.Name.ValueText;
                            var sig = EmitSignalDecl(scope, inst, pname, ti, isNet, decl, isPort: true, sm);
                            AttachAttributes(sig, pd.Attributes, scope, sm, out _, out _);
                            if (portMap.TryGetValue(pname, out var port))
                            {
                                port.SetInt("VpiDirection", dir);
                                port.SetInt("VpiSize", ti.Width);
                                port.SetRef("Low_conn", MakeRefObj(pname, sig, port));
                                AttachAttributes(port, pd.Attributes, scope, sm, out _, out _);
                            }
                        }
                        break;
                    }
                    case NetDeclarationSyntax nd:
                    {
                        var ti = ResolveDataType(nd.Type, scope, inst, sm);
                        foreach (var decl in nd.Declarators.Nodes)
                        {
                            string name = decl.Name.ValueText;
                            var net = EmitSignalDecl(scope, inst, name, ti, isNet: true, decl, isPort: false, sm);
                            AttachAttributes(net, nd.Attributes, scope, sm, out _, out _);
                            if (decl.Initializer?.Expr is { } ie)
                                pendingNetInits.Add(new PendingNetInit(inst, net, name, ie, sm));
                        }
                        break;
                    }
                    case DataDeclarationSyntax dd:
                    {
                        if (nonAnsiPortSet.Count > 0 && ExtractIfaceFromDataType(dd.Type) is { } ifaceName &&
                            interfaces.TryGetValue(ifaceName, out var ifaceDef))
                        {
                            bool anyPort = false;
                            foreach (var decl in dd.Declarators.Nodes)
                                if (nonAnsiPortSet.Contains(decl.Name.ValueText)) { anyPort = true; break; }
                            if (anyPort)
                            {
                                foreach (var decl in dd.Declarators.Nodes)
                                {
                                    string pname = decl.Name.ValueText;
                                    if (!nonAnsiPortSet.Contains(pname)) continue;
                                    Dictionary<string, (long Val, ConstBits? Bits)>? pov = null;
                                    ifaceParamOverrides?.TryGetValue(pname, out pov);
                                    var info = ElaborateInterfaceAnsiPort(ifaceName, ifaceDef, null, pname,
                                        decl.Dimensions, dd, scope, inst, ref nonAnsiIfacePortIdx, sm, pov);
                                    if (!ifacePorts.TryGetValue(inst, out var ifMap))
                                        ifacePorts[inst] = ifMap = new Dictionary<string, IfacePortInfo>(StringComparer.Ordinal);
                                    ifMap[pname] = info;
                                    nonAnsiIfacePorts.Add(pname);
                                }
                                break;
                            }
                        }
                        var ti = ResolveDataType(dd.Type, scope, inst, sm);
                        foreach (var decl in dd.Declarators.Nodes)
                        {
                            var v = EmitSignalDecl(scope, inst, decl.Name.ValueText, ti, isNet: false, decl, isPort: false, sm);
                            AttachAttributes(v, dd.Attributes, scope, sm, out _, out _);
                        }
                        break;
                    }
                    case FunctionDeclarationSyntax fd:
                    {
                        string fname = ExtractNameText(fd.Prototype.Name);
                        bool isTask = fd.Kind == SyntaxKind.TaskDeclaration;
                        var tf = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
                        tf.Parent = inst;
                        SetLoc(tf, fd, sm);
                        tf.SetString("VpiName", fname);
                        tf.SetString("VpiFullName", hierPath + "." + fname);
                        inst.AddListRef("Task_funcs", tf);
                        scope.Functions[fname] = tf;
                        hasTaskFuncs = true;
                        break;
                    }
                }
            }

            if (nonAnsiPortNames.Count > 0)
            {
                var naLports = new List<LogicalPort>(nonAnsiPortNames.Count);
                long sidx = 0;
                foreach (var pname in nonAnsiPortNames)
                {
                    if (nonAnsiIfacePorts.Contains(pname))
                        naLports.Add(new LogicalPort(null, pname));
                    else if (portMap.TryGetValue(pname, out var port))
                    {
                        port.SetInt("VpiPortIndex", sidx++);
                        inst.AddListRef("Ports", port);
                        naLports.Add(new LogicalPort(port, null));
                    }
                }
                if (naLports.Count > 0) logicalPorts[inst] = naLports;
            }

            if (hasTaskFuncs)
            {
                var attr = db.Create(UhdmObjectType.Attribute);
                attr.Parent = inst;
                attr.SetString("VpiName", "velosim frontend argument slots v4");
                inst.AddListRef("Attributes", attr);
            }

            ElaborateScopeBehavior(mod.Members.Items, scope, inst, sm, depth);

            for (int i = 0; i < pendingNetInits.Count; i++)
            {
                var pni = pendingNetInits[i];
                if (!ReferenceEquals(pni.ScopeNode, inst)) continue;
                var ca = db.Create(UhdmObjectType.ContAssign);
                ca.Parent = inst;
                ca.SetBool("VpiNetDeclAssign", true);
                SetLoc(ca, pni.RhsExpr, pni.Sm);
                ca.SetRef("Lhs", MakeRefObj(pni.Name, pni.NetNode, ca));
                ca.SetRef("Rhs", LowerExpr(pni.RhsExpr, scope, ca, pni.Sm));
                inst.AddListRef("Cont_assigns", ca);
            }
            pendingNetInits.RemoveAll(p => ReferenceEquals(p.ScopeNode, inst));

            foreach (var be in bindEntries)
            {
                if (be.TargetModule == defName || be.RawTarget == hierPath)
                {
                    PredeclareImplicitPortNetsHi(be.Instantiation, scope, inst, be.Sm);
                    ElaborateInstantiation(be.Instantiation, scope, inst, be.Sm, depth + 1);
                }
            }
            AttachAttributes(inst, mod.Attributes, scope, sm, out _, out _);

            if (mod.Kind == SyntaxKind.InterfaceDeclaration)
            {
                var iparams = new Dictionary<string, (long Val, ConstBits? Bits)>(StringComparer.Ordinal);
                foreach (var (k, v) in scope.Params)
                {
                    scope.WideParams.TryGetValue(k, out var wb);
                    iparams[k] = (v, scope.WideParams.ContainsKey(k) ? wb : null);
                }
                if (callerScope is not null) callerScope.IfaceInstParams[instName] = iparams;
                ifaceInstParamsByHier[hierPath] = iparams;
            }

            return inst;
        }

        private bool IsKnownInScope(string name, ScopeContext scope) =>
            scope.LookupDecl(name) is not null ||
            scope.LookupParam(name) is not null ||
            scope.TryLookupWideParam(name, out _) ||
            scope.LookupConstArray(name) is not null ||
            scope.LookupEnum(name) is not null ||
            scope.LookupFuncDecl(name) is not null ||
            scope.LookupTypedef(name) is not null ||
            scope.LookupStringParam(name) is not null ||
            scope.LookupIfaceArray(name) is not null ||
            interfaces.ContainsKey(name);

        private void EnsureImplicitNetExpr(ExpressionSyntax? expr, ScopeContext scope,
            UhdmNode scopeNode, SourceManager sm)
        {
            if (expr is IdentifierNameSyntax id)
            {
                string nm = id.Identifier.ValueText;
                bool isChildMod = false;
                foreach (var child in scopeNode.Many(UhdmVpi.VpiModule))
                {
                    if (child.Name == nm) { isChildMod = true; break; }
                }
                if (!string.IsNullOrEmpty(nm) && !isChildMod && !IsKnownInScope(nm, scope))
                {
                    var ti = ResolveDataType(null, scope, scopeNode, sm);
                    var net = EmitSignalDecl(scope, scopeNode, nm, ti, isNet: true, decl: null, isPort: false, sm);
                    SetLoc(net, expr, sm);
                }
            }
        }

        private static void CollectHierInstNames(IReadOnlyList<MemberSyntax> members, HashSet<string> outNames)
        {
            foreach (var m in members)
            {
                if (m is GenerateRegionSyntax gr)
                {
                    CollectHierInstNames(gr.Members.Items, outNames);
                }
                else if (m is HierarchyInstantiationSyntax hi)
                {
                    foreach (var instSyn in hi.Instances.Nodes)
                    {
                        if (instSyn.Decl is { } decl)
                            outNames.Add(decl.Name.ValueText);
                    }
                }
            }
        }

        private void PredeclareImplicitPortNetsHi(HierarchyInstantiationSyntax hi, ScopeContext scope,
            UhdmNode scopeNode, SourceManager sm, HashSet<string>? instNames = null)
        {
            foreach (var instSyn in hi.Instances.Nodes)
            {
                foreach (var conn in instSyn.Connections.Nodes)
                {
                    ExpressionSyntax? portExpr = conn switch
                    {
                        NamedPortConnectionSyntax npc => UnwrapPropExpr(npc.Expr),
                        OrderedPortConnectionSyntax opc => UnwrapPropExpr(opc.Expr),
                        _ => null,
                    };
                    if (instNames is not null && portExpr is IdentifierNameSyntax id && instNames.Contains(id.Identifier.ValueText))
                        continue;
                    EnsureImplicitNetExpr(portExpr, scope, scopeNode, sm);
                }
            }
        }

        private void PredeclareImplicitPortNetsInner(IReadOnlyList<MemberSyntax> members, ScopeContext scope,
            UhdmNode scopeNode, SourceManager sm, HashSet<string> instNames)
        {
            foreach (var m in members)
            {
                if (m is GenerateRegionSyntax gr)
                {
                    PredeclareImplicitPortNetsInner(gr.Members.Items, scope, scopeNode, sm, instNames);
                }
                else if (m is HierarchyInstantiationSyntax hi)
                {
                    PredeclareImplicitPortNetsHi(hi, scope, scopeNode, sm, instNames);
                }
            }
        }

        private void PredeclareImplicitPortNets(IReadOnlyList<MemberSyntax> members, ScopeContext scope,
            UhdmNode scopeNode, SourceManager sm)
        {
            var instNames = new HashSet<string>(StringComparer.Ordinal);
            CollectHierInstNames(members, instNames);
            PredeclareImplicitPortNetsInner(members, scope, scopeNode, sm, instNames);
        }

        private void ElaborateScopeBehavior(IReadOnlyList<MemberSyntax> members, ScopeContext scope,
            UhdmNode scopeNode, SourceManager sm, int depth)
        {
            PredeclareImplicitPortNets(members, scope, scopeNode, sm);
            foreach (var m in members)
            {
                if (m is LetDeclarationSyntax ld)
                {
                    string name = ld.Identifier.ValueText;
                    if (!string.IsNullOrEmpty(name)) scope.LetDecls[name] = ld;
                }
            }
            foreach (var m in members)
            {
                if (m is SequenceDeclarationSyntax sd)
                {
                    string name = sd.Name.ValueText;
                    if (!string.IsNullOrEmpty(name))
                    {
                        scope.SeqDecls[name] = sd;
                        if (sd.PortList is not null) continue;
                        var sdecl = db.Create(UhdmObjectType.SequenceDecl);
                        sdecl.Parent = scopeNode;
                        SetLoc(sdecl, sd, sm);
                        sdecl.SetString("VpiName", name);
                        sdecl.SetString("VpiFullName", name);
                        AttachAttributes(sdecl, sd.Attributes, scope, sm, out _, out _);
                        if (sd.SeqExpr is not null)
                            sdecl.SetRef("Sequence_expr_multiclock_group", LowerPropertyExpr(sd.SeqExpr, scope, sdecl, sm));
                        scopeNode.AddListRef("Sequence_decls", sdecl);
                        scope.Decls[name] = sdecl;
                    }
                }
            }
            foreach (var m in members)
            {
                if (m is PropertyDeclarationSyntax pd)
                {
                    string name = pd.Name.ValueText;
                    if (!string.IsNullOrEmpty(name))
                    {
                        scope.PropDecls[name] = pd;
                        if (pd.PortList is not null) continue;
                        var pdecl = db.Create(UhdmObjectType.PropertyDecl);
                        pdecl.Parent = scopeNode;
                        SetLoc(pdecl, pd, sm);
                        pdecl.SetString("VpiName", name);
                        pdecl.SetString("VpiFullName", name);
                        AttachAttributes(pdecl, pd.Attributes, scope, sm, out _, out _);
                        if (pd.PropertySpec is not null)
                            pdecl.SetRef("Property_spec", LowerPropertySpec(pd.PropertySpec, scope, pdecl, sm));
                        scopeNode.AddListRef("Property_decls", pdecl);
                        scope.Decls[name] = pdecl;
                    }
                }
            }
            foreach (var m in members)
            {
                switch (m)
                {
                    case CheckerDeclarationSyntax chkDecl:
                        if (!string.IsNullOrEmpty(chkDecl.Name.ValueText))
                            scope.Checkers.Add(chkDecl.Name.ValueText);
                        break;
                    case SpecifyBlockSyntax sb:
                        foreach (var sbItem in sb.Items.Items)
                        {
                            if (sbItem is not SystemTimingCheckSyntax stc) continue;
                            string tcName = stc.Name.ValueText;
                            if (tcName is not ("$setuphold" or "$recrem")) continue;
                            var tcArgs = stc.Args.Nodes.ToList();
                            for (int ai = 7; ai <= 8 && ai < tcArgs.Count; ai++)
                            {
                                if (tcArgs[ai] is ExpressionTimingCheckArgSyntax { Expr: IdentifierNameSyntax dnm } dArg)
                                    EnsureImplicitNetExpr(dnm, scope, scopeNode, sm);
                            }
                        }
                        break;
                    case ContinuousAssignSyntax caSyn:
                        foreach (var expr in caSyn.Assignments.Nodes)
                        {
                            if (expr is BinaryExpressionSyntax { Kind: SyntaxKind.AssignmentExpression } bin)
                            {
                                EnsureImplicitNetExpr(bin.Left, scope, scopeNode, sm);
                                var ca = db.Create(UhdmObjectType.ContAssign);
                                ca.Parent = scopeNode;
                                SetLoc(ca, caSyn, sm);
                                ca.SetRef("Lhs", LowerExpr(bin.Left, scope, ca, sm));
                                ca.SetRef("Rhs", LowerExpr(bin.Right, scope, ca, sm));
                                scopeNode.AddListRef("Cont_assigns", ca);
                            }
                        }
                        break;
                    case ConcurrentAssertionMemberSyntax cam:
                        if (cam.Statement is not null)
                        {
                            var anode = LowerConcurrentAssertion(cam.Statement, cam.Attributes, cam, scope, scopeNode, sm);
                            scopeNode.AddListRef("Assertions", anode);
                        }
                        break;
                    case ClockingDeclarationSyntax cd:
                        if (cd.GlobalOrDefault.Kind == TokenKind.DefaultKeyword ||
                            (cd.GlobalOrDefault.Kind == TokenKind.GlobalKeyword && scope.DefaultClockingEvent is null))
                        {
                            scope.DefaultClockingEvent = cd.Event;
                        }
                        break;
                    case DefaultDisableDeclarationSyntax dd:
                        scope.DefaultDisableExpr = dd.Expr;
                        break;
                    case ProceduralBlockSyntax pb:
                    {
                        UhdmNode proc;
                        if (pb.Kind == SyntaxKind.InitialBlock) proc = db.Create(UhdmObjectType.Initial);
                        else if (pb.Kind == SyntaxKind.FinalBlock) proc = db.Create(UhdmObjectType.FinalStmt);
                        else
                        {
                            proc = db.Create(UhdmObjectType.Always);
                            long atype = pb.Kind switch
                            {
                                SyntaxKind.AlwaysCombBlock => UhdmVpi.VpiAlwaysComb,
                                SyntaxKind.AlwaysFFBlock => UhdmVpi.VpiAlwaysFF,
                                SyntaxKind.AlwaysLatchBlock => UhdmVpi.VpiAlwaysLatch,
                                _ => UhdmVpi.VpiAlways,
                            };
                            proc.SetInt("VpiAlwaysType", atype);
                        }
                        proc.Parent = scopeNode;
                        SetLoc(proc, pb, sm);
                        AttachAttributes(proc, pb.Attributes, scope, sm, out _, out _);
                        if (LowerStmt(pb.Statement, scope, proc, sm) is { } stmt) proc.SetRef("Stmt", stmt);
                        scopeNode.AddListRef("Process", proc);
                        break;
                    }
                    case FunctionDeclarationSyntax fd:
                        ElaborateFunctionBody(fd, scope, sm);
                        break;
                    case HierarchyInstantiationSyntax hi:
                        ElaborateInstantiation(hi, scope, scopeNode, sm, depth);
                        break;
                    case GenerateRegionSyntax gr:
                        ElaborateScopeBehavior(gr.Members.Items, scope, scopeNode, sm, depth);
                        break;
                    case GenerateBlockSyntax gb:
                        ElaborateGenerateBlock(gb, scope, scopeNode, string.Empty, null, sm, depth);
                        break;
                    case LoopGenerateSyntax lg:
                        ElaborateLoopGenerate(lg, scope, scopeNode, sm, depth);
                        break;
                    case IfGenerateSyntax ig:
                        ElaborateIfGenerate(ig, scope, scopeNode, sm, depth);
                        break;
                    case CaseGenerateSyntax cg:
                        ElaborateCaseGenerate(cg, scope, scopeNode, sm, depth);
                        break;
                }
            }
        }

        private void ElaborateFunctionBody(FunctionDeclarationSyntax fd, ScopeContext parentScope, SourceManager sm)
        {
            string fname = ExtractNameText(fd.Prototype.Name);
            var tf = parentScope.LookupFunction(fname);
            if (tf is null) return;

            var fnScope = new ScopeContext { ScopeNode = tf, Parent = parentScope, HierPath = parentScope.HierPath + "." + fname };
            if (fd.Kind == SyntaxKind.FunctionDeclaration)
            {
                var rti = ResolveDataType(fd.Prototype.ReturnType, fnScope, tf, sm);
                tf.SetInt("VpiSize", rti.Width);
                tf.SetBool("VpiSigned", rti.IsSigned);
                var retVar = CreateVarNode(rti, fname, tf);
                tf.SetRef("Return", retVar);
                fnScope.Decls[fname] = retVar;
                fnScope.DeclTypes[fname] = rti;
            }
            if (fd.Prototype.PortList is not null)
            {
                foreach (var pb in fd.Prototype.PortList.Ports.Nodes)
                {
                    if (pb is not FunctionPortSyntax fp) continue;
                    long dir = fp.Direction.IsEmpty ? UhdmVpi.VpiInput : TokenToVpiDir(fp.Direction.Kind);
                    var pti = ResolveDataType(fp.DataType, fnScope, tf, sm);
                    string pname = fp.Declarator.Name.ValueText;
                    var io = db.Create(UhdmObjectType.IoDecl);
                    io.Parent = tf;
                    SetLoc(io, fp, sm);
                    io.SetString("VpiName", pname);
                    io.SetInt("VpiDirection", dir);
                    io.SetInt("VpiSize", pti.Width);
                    io.SetBool("VpiSigned", pti.IsSigned);
                    io.SetRef("Typespec", WrapRefTypespec(pti.Typespec, io));
                    tf.AddListRef("Io_decls", io);
                    fnScope.Decls[pname] = io;
                    fnScope.DeclTypes[pname] = pti;
                }
            }
            var bodyBlk = db.Create(UhdmObjectType.Begin);
            bodyBlk.Parent = tf;
            SetLoc(bodyBlk, fd, sm);
            foreach (var item in fd.Items.Items)
            {
                if (item is DataDeclarationSyntax dd)
                {
                    var ti = ResolveDataType(dd.Type, fnScope, tf, sm);
                    foreach (var decl in dd.Declarators.Nodes)
                        EmitSignalDecl(fnScope, tf, decl.Name.ValueText, ti, isNet: false, decl, isPort: false, sm);
                }
                else if (item is PortDeclarationSyntax pd)
                {
                    long dir = UhdmVpi.VpiInput;
                    DataTypeSyntax? dt = null;
                    if (pd.Header is VariablePortHeaderSyntax vph)
                    {
                        dir = TokenToVpiDir(vph.Direction.Kind);
                        dt = vph.DataType;
                    }
                    else if (pd.Header is NetPortHeaderSyntax nph)
                    {
                        dir = TokenToVpiDir(nph.Direction.Kind);
                        dt = nph.DataType;
                    }
                    var pti = ResolveDataType(dt, fnScope, tf, sm);
                    foreach (var decl in pd.Declarators.Nodes)
                    {
                        string pname = decl.Name.ValueText;
                        var io = db.Create(UhdmObjectType.IoDecl);
                        io.Parent = tf;
                        SetLoc(io, decl, sm);
                        io.SetString("VpiName", pname);
                        io.SetInt("VpiDirection", dir);
                        io.SetInt("VpiSize", pti.Width);
                        io.SetBool("VpiSigned", pti.IsSigned);
                        io.SetRef("Typespec", WrapRefTypespec(pti.Typespec, io));
                        tf.AddListRef("Io_decls", io);
                        fnScope.Decls[pname] = io;
                        fnScope.DeclTypes[pname] = pti;
                    }
                }
                else if (item is StatementSyntax st && LowerStmt(st, fnScope, bodyBlk, sm) is { } lowered)
                {
                    bodyBlk.AddListRef("Stmts", lowered);
                }
            }
            tf.SetRef("Stmt", bodyBlk);
        }

        private void ElaborateGenerateMember(MemberSyntax mem, ScopeContext scope, UhdmNode gs, SourceManager sm, int depth)
        {
            void ElaborateGenParam(ParameterDeclarationSyntax pd)
            {
                bool isLocal = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
                var explicitTypeInfo = ResolveExplicitParamType(pd.Type, scope);
                (uint Width, bool IsSigned)? explicitWs = explicitTypeInfo is { } eti ? (eti.Width, eti.IsSigned) : null;
                foreach (var d in pd.Declarators.Nodes)
                {
                    string pname = d.Name.ValueText;
                    if (explicitTypeInfo is { PackedDims.Length: >= 2 } eti2)
                        scope.ParamPackedDims[pname] = eti2.PackedDims;
                    if (EvalConstArrayParam(pd, d, scope) is { } carr)
                    {
                        scope.ConstArrays[pname] = carr;
                        continue;
                    }
                    if (d.Initializer?.Expr is { } ie)
                    {
                        if (EvalConstString(ie, scope) is string sv) { scope.StringParams[pname] = sv; continue; }
                        if (EvalConstStructParam(pd.Type, ie, scope) is { } stVal)
                        {
                            EmitParameter(scope, gs, pd.Type, d, pname, stVal.Full.ToI64(), isLocal, false, sm, stVal.Full);
                            foreach (var (fname, fb) in stVal.Fields)
                            {
                                string fk = $"{pname}.{fname}";
                                scope.Params[fk] = fb.ToI64();
                                scope.WideParams[fk] = fb;
                            }
                            continue;
                        }
                        if (EvalConstBits(ie, scope, null, 0) is ConstBits bv)
                        {
                            var cb = CoerceParamBits(ie, bv, explicitWs);
                            EmitParameter(scope, gs, pd.Type, d, pname, cb.ToI64(), isLocal, false, sm, cb);
                            continue;
                        }
                    }
                    long val = d.Initializer?.Expr is { } ie2 ? EvalConst(ie2, scope) ?? 0 : 0;
                    ConstBits? fbOpt = explicitWs is (uint ew, bool es) ? ConstBits.FromI64(val, ew, es) : null;
                    EmitParameter(scope, gs, pd.Type, d, pname, val, isLocal, false, sm, fbOpt);
                }
            }

            if (mem is GenerateBlockSyntax gb)
            {
                foreach (var m in gb.Members.Items)
                {
                    if (m is TypedefDeclarationSyntax td)
                    {
                        string tname = td.Name.ValueText;
                        var ti = ResolveDataType(td.Type, scope, gs, sm);
                        if (ti.Typespec is not null)
                        {
                            ti.Typespec.SetString("VpiName", tname);
                            gs.AddListRef("Typespecs", ti.Typespec);
                        }
                        scope.Typedefs[tname] = ti;
                    }
                    else if (m is LetDeclarationSyntax ld)
                    {
                        string lname = ld.Identifier.ValueText;
                        if (lname.Length > 0) scope.LetDecls[lname] = ld;
                    }
                    else if (m is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd })
                    {
                        ElaborateGenParam(pd);
                    }
                    else if (m is ParameterDeclarationStatementSyntax { Parameter: TypeParameterDeclarationSyntax tpd })
                    {
                        bool isLocal = tpd.Keyword.Kind == TokenKind.LocalParamKeyword;
                        foreach (var decl in tpd.Declarators.Nodes)
                        {
                            var ti = decl.Assignment?.Type is { } dt ? ResolveDataType(dt, scope, gs, sm) : TypeInfo.Default;
                            EmitTypeParameter(scope, gs, decl, decl.Name.ValueText, ti, isLocal, sm);
                        }
                    }
                    else if (m is NetDeclarationSyntax nd)
                    {
                        var ti = ResolveDataType(nd.Type, scope, gs, sm);
                        foreach (var d in nd.Declarators.Nodes)
                        {
                            string n = d.Name.ValueText;
                            var net = EmitSignalDecl(scope, gs, n, ti, isNet: true, d, isPort: false, sm);
                            if (d.Initializer?.Expr is { } ie)
                            {
                                var ca = db.Create(UhdmObjectType.ContAssign);
                                ca.Parent = gs;
                                ca.SetBool("VpiNetDeclAssign", true);
                                ca.SetRef("Lhs", MakeRefObj(n, net, ca));
                                ca.SetRef("Rhs", LowerExpr(ie, scope, ca, sm));
                                gs.AddListRef("Cont_assigns", ca);
                            }
                        }
                    }
                    else if (m is DataDeclarationSyntax dd)
                    {
                        var ti = ResolveDataType(dd.Type, scope, gs, sm);
                        foreach (var d in dd.Declarators.Nodes)
                            EmitSignalDecl(scope, gs, d.Name.ValueText, ti, isNet: false, d, isPort: false, sm);
                    }
                }
                ElaborateScopeBehavior(gb.Members.Items, scope, gs, sm, depth);
            }
            else if (mem is TypedefDeclarationSyntax td)
            {
                string tname = td.Name.ValueText;
                var ti = ResolveDataType(td.Type, scope, gs, sm);
                if (ti.Typespec is not null)
                {
                    ti.Typespec.SetString("VpiName", tname);
                    gs.AddListRef("Typespecs", ti.Typespec);
                }
                scope.Typedefs[tname] = ti;
            }
            else if (mem is LetDeclarationSyntax ld)
            {
                string lname = ld.Identifier.ValueText;
                if (lname.Length > 0) scope.LetDecls[lname] = ld;
            }
            else if (mem is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd })
            {
                ElaborateGenParam(pd);
            }
            else if (mem is NetDeclarationSyntax nd)
            {
                var ti = ResolveDataType(nd.Type, scope, gs, sm);
                foreach (var d in nd.Declarators.Nodes) EmitSignalDecl(scope, gs, d.Name.ValueText, ti, true, d, false, sm);
            }
            else if (mem is DataDeclarationSyntax dd)
            {
                var ti = ResolveDataType(dd.Type, scope, gs, sm);
                foreach (var d in dd.Declarators.Nodes) EmitSignalDecl(scope, gs, d.Name.ValueText, ti, false, d, false, sm);
            }
            else
            {
                ElaborateScopeBehavior([mem], scope, gs, sm, depth);
            }
        }

        private static string GetGenBlockName(MemberSyntax? mem, string fallback)
        {
            if (mem is GenerateBlockSyntax gb)
            {
                if (gb.BeginName is not null && !gb.BeginName.Name.IsEmpty) return gb.BeginName.Name.ValueText;
                if (gb.Label is not null && !gb.Label.Name.IsEmpty) return gb.Label.Name.ValueText;
            }
            return fallback;
        }

        private void ElaborateGenerateBlock(GenerateBlockSyntax gb, ScopeContext parent, UhdmNode parentNode,
            string explicitName, long? index, SourceManager sm, int depth)
        {
            string bname = explicitName.Length > 0 ? explicitName : GetGenBlockName(gb, "genblk" + (++genCounter));
            var gsa = db.Create(UhdmObjectType.GenScopeArray);
            gsa.Parent = parentNode;
            SetLoc(gsa, gb, sm);
            gsa.SetString("VpiName", bname);
            gsa.SetString("VpiFullName", parent.HierPath + "." + bname);
            parentNode.AddListRef("Gen_scope_arrays", gsa);

            var gs = db.Create(UhdmObjectType.GenScope);
            gs.Parent = gsa;
            SetLoc(gs, gb, sm);
            gs.SetString("VpiName", bname);
            gs.SetString("VpiFullName", parent.HierPath + "." + bname);
            if (index is long idx) gs.SetRef("VpiIndex", MakeUIntConst(idx));
            gsa.AddListRef("Gen_scopes", gs);

            var child = new ScopeContext { ScopeNode = gs, Parent = parent, HierPath = parent.HierPath + "." + bname };
            ElaborateGenerateMember(gb, child, gs, sm, depth + 1);
        }

        private void ElaborateLoopGenerate(LoopGenerateSyntax lg, ScopeContext parent, UhdmNode parentNode, SourceManager sm, int depth)
        {
            string varName = lg.Identifier.ValueText;
            if (EvalConst(lg.InitialExpr, parent) is not long initV) return;

            string arrName = GetGenBlockName(lg.Block, "genblk" + (++genCounter));
            var gsa = db.Create(UhdmObjectType.GenScopeArray);
            gsa.Parent = parentNode;
            SetLoc(gsa, lg, sm);
            gsa.SetString("VpiName", arrName);
            gsa.SetString("VpiFullName", parent.HierPath + "." + arrName);
            parentNode.AddListRef("Gen_scope_arrays", gsa);

            long cur = initV;
            for (int iter = 0; iter < options.MaxGenerateIterations; iter++)
            {
                var iterScope = new ScopeContext { Parent = parent };
                iterScope.Params[varName] = cur;
                if (EvalConst(lg.StopExpr, iterScope) is not long cond || cond == 0) break;

                string scName = $"{arrName}[{cur}]";
                var gs = db.Create(UhdmObjectType.GenScope);
                gs.Parent = gsa;
                SetLoc(gs, (SyntaxNode?)lg.Block ?? lg, sm);
                gs.SetString("VpiName", scName);
                gs.SetString("VpiFullName", parent.HierPath + "." + scName);
                gs.SetBool("VpiArrayMember", true);
                gs.SetRef("VpiIndex", MakeUIntConst(cur));
                gsa.AddListRef("Gen_scopes", gs);

                iterScope.ScopeNode = gs;
                iterScope.HierPath = parent.HierPath + "." + scName;

                var p = db.Create(UhdmObjectType.Parameter);
                p.Parent = gs;
                SetLoc(p, lg.Identifier, sm);
                p.SetString("VpiName", varName);
                p.SetBool("VpiLocalParam", true);
                var pa = db.Create(UhdmObjectType.ParamAssign);
                pa.Parent = gs;
                SetLoc(pa, lg.Identifier, sm);
                pa.SetRef("Lhs", p);
                pa.SetRef("Rhs", MakeUIntConst(cur));
                gs.AddListRef("Param_assigns", pa);
                iterScope.Decls[varName] = p;

                if (lg.Block is not null)
                    ElaborateGenerateMember(lg.Block, iterScope, gs, sm, depth + 1);

                long? next = lg.IterationExpr switch
                {
                    BinaryExpressionSyntax { Kind: SyntaxKind.AssignmentExpression } b => EvalConst(b.Right, iterScope),
                    BinaryExpressionSyntax { Kind: SyntaxKind.AddAssignmentExpression } b => EvalConst(b.Right, iterScope) is long r ? cur + r : null,
                    BinaryExpressionSyntax { Kind: SyntaxKind.SubtractAssignmentExpression } b => EvalConst(b.Right, iterScope) is long r ? cur - r : null,
                    { Kind: SyntaxKind.PostincrementExpression or SyntaxKind.UnaryPreincrementExpression } => cur + 1,
                    { Kind: SyntaxKind.PostdecrementExpression or SyntaxKind.UnaryPredecrementExpression } => cur - 1,
                    _ => null,
                };
                if (next is not long nv) break;
                cur = nv;
            }
        }

        private void ElaborateIfGenerate(IfGenerateSyntax ig, ScopeContext parent, UhdmNode parentNode, SourceManager sm, int depth)
        {
            if (EvalConst(ig.Condition, parent) is not long cond) return;
            MemberSyntax? branch = cond != 0 ? ig.Block : ig.ElseClause?.Clause as MemberSyntax;
            if (branch is null) return;
            if (branch is IfGenerateSyntax nested) { ElaborateIfGenerate(nested, parent, parentNode, sm, depth); return; }

            string bname = GetGenBlockName(branch, "genblk" + (++genCounter));
            var gsa = db.Create(UhdmObjectType.GenScopeArray);
            gsa.Parent = parentNode;
            SetLoc(gsa, ig, sm);
            gsa.SetString("VpiName", bname);
            gsa.SetString("VpiFullName", parent.HierPath + "." + bname);
            parentNode.AddListRef("Gen_scope_arrays", gsa);

            var gs = db.Create(UhdmObjectType.GenScope);
            gs.Parent = gsa;
            SetLoc(gs, branch, sm);
            gs.SetString("VpiName", bname);
            gs.SetString("VpiFullName", parent.HierPath + "." + bname);
            gsa.AddListRef("Gen_scopes", gs);

            var child = new ScopeContext { ScopeNode = gs, Parent = parent, HierPath = parent.HierPath + "." + bname };
            ElaborateGenerateMember(branch, child, gs, sm, depth + 1);
        }

        private void ElaborateCaseGenerate(CaseGenerateSyntax cg, ScopeContext parent, UhdmNode parentNode, SourceManager sm, int depth)
        {
            if (EvalConst(cg.Condition, parent) is not long sel) return;
            MemberSyntax? matched = null, defBranch = null;
            foreach (var item in cg.Items.Items)
            {
                if (item is DefaultCaseItemSyntax dci) defBranch = dci.Clause as MemberSyntax;
                else if (item is StandardCaseItemSyntax sci)
                {
                    foreach (var e in sci.Expressions.Nodes)
                        if (EvalConst(e, parent) is long v && v == sel) { matched = sci.Clause as MemberSyntax; break; }
                    if (matched is not null) break;
                }
            }
            var branch = matched ?? defBranch;
            if (branch is null) return;

            string bname = GetGenBlockName(branch, "genblk" + (++genCounter));
            var gsa = db.Create(UhdmObjectType.GenScopeArray);
            gsa.Parent = parentNode;
            SetLoc(gsa, cg, sm);
            gsa.SetString("VpiName", bname);
            gsa.SetString("VpiFullName", parent.HierPath + "." + bname);
            parentNode.AddListRef("Gen_scope_arrays", gsa);

            var gs = db.Create(UhdmObjectType.GenScope);
            gs.Parent = gsa;
            SetLoc(gs, branch, sm);
            gs.SetString("VpiName", bname);
            gs.SetString("VpiFullName", parent.HierPath + "." + bname);
            gsa.AddListRef("Gen_scopes", gs);

            var child = new ScopeContext { ScopeNode = gs, Parent = parent, HierPath = parent.HierPath + "." + bname };
            ElaborateGenerateMember(branch, child, gs, sm, depth + 1);
        }

        private static (HierarchyInstantiationSyntax? Hi, HierarchicalInstanceSyntax? Inst) FindHiInstInMembers(
            IReadOnlyList<MemberSyntax> members, string targetName)
        {
            foreach (var mem in members)
            {
                if (mem is HierarchyInstantiationSyntax hi)
                {
                    foreach (var inst in hi.Instances.Nodes)
                        if (inst.Decl?.Name.ValueText == targetName) return (hi, inst);
                }
                else if (mem is GenerateRegionSyntax gr)
                {
                    var r = FindHiInstInMembers(gr.Members.Items, targetName);
                    if (r.Hi is not null) return r;
                }
                else if (mem is GenerateBlockSyntax gb)
                {
                    var r = FindHiInstInMembers(gb.Members.Items, targetName);
                    if (r.Hi is not null) return r;
                }
            }
            return (null, null);
        }

        private List<(string PortName, string IfaceName)> CollectTargetIfacePorts(ModuleDef targetDef)
        {
            var res = new List<(string, string)>();
            if (targetDef.Syntax.Header.Ports is AnsiPortListSyntax apl)
            {
                foreach (var pm in apl.Ports.Nodes)
                {
                    if (pm is not ImplicitAnsiPortSyntax iap) continue;
                    if (iap.Header is InterfacePortHeaderSyntax iph)
                    {
                        string iname = iph.NameOrKeyword.ValueText;
                        if (interfaces.ContainsKey(iname)) res.Add((iap.Declarator.Name.ValueText, iname));
                    }
                    else if (iap.Header is VariablePortHeaderSyntax vph && vph.Direction.IsEmpty && vph.VarKeyword.IsEmpty)
                    {
                        if (ExtractIfaceFromDataType(vph.DataType) is { } iname)
                            res.Add((iap.Declarator.Name.ValueText, iname));
                    }
                }
            }
            else if (targetDef.Syntax.Header.Ports is NonAnsiPortListSyntax napl)
            {
                var portIfaces = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var mem in targetDef.Syntax.Members.Items)
                {
                    if (mem is PortDeclarationSyntax { Header: InterfacePortHeaderSyntax iph } pd)
                    {
                        string iname = iph.NameOrKeyword.ValueText;
                        if (interfaces.ContainsKey(iname))
                            foreach (var d in pd.Declarators.Nodes) portIfaces[d.Name.ValueText] = iname;
                    }
                    else if (mem is DataDeclarationSyntax dd && ExtractIfaceFromDataType(dd.Type) is { } iname)
                    {
                        foreach (var d in dd.Declarators.Nodes) portIfaces[d.Name.ValueText] = iname;
                    }
                }
                foreach (var np in napl.Ports.Nodes)
                {
                    string pname = np switch
                    {
                        ImplicitNonAnsiPortSyntax { Expr: PortReferenceSyntax pr } => pr.Name.ValueText,
                        ExplicitNonAnsiPortSyntax enap => enap.Name.ValueText,
                        _ => string.Empty,
                    };
                    if (portIfaces.TryGetValue(pname, out var iname)) res.Add((pname, iname));
                }
            }
            return res;
        }

        private Dictionary<string, (long Val, ConstBits? Bits)> ResolveHiParamMap(
            HierarchyInstantiationSyntax hi, ModuleDef targetDef, ScopeContext evalScope)
        {
            var posVals = new List<(long Val, ConstBits? Bits)>();
            var namedVals = new Dictionary<string, (long Val, ConstBits? Bits)>(StringComparer.Ordinal);
            if (hi.Parameters is not null)
            {
                foreach (var pa in hi.Parameters.Parameters.Nodes)
                {
                    if (pa is OrderedParamAssignmentSyntax oa)
                    {
                        if (EvalConstBits(oa.Expr, evalScope, null, 0) is ConstBits bv) posVals.Add((bv.ToI64(), bv));
                        else if (EvalConst(oa.Expr, evalScope) is long v) posVals.Add((v, null));
                        else posVals.Add((0, null));
                    }
                    else if (pa is NamedParamAssignmentSyntax { Expr: { } e } na)
                    {
                        string pn = na.Name.ValueText;
                        if (EvalConstBits(e, evalScope, null, 0) is ConstBits bv) namedVals[pn] = (bv.ToI64(), bv);
                        else if (EvalConst(e, evalScope) is long v) namedVals[pn] = (v, null);
                    }
                }
            }
            int pidx = 0;
            void FillPd(ParameterDeclarationSyntax pd)
            {
                if (pd.Keyword.Kind == TokenKind.LocalParamKeyword) return;
                foreach (var d in pd.Declarators.Nodes)
                {
                    string pn = d.Name.ValueText;
                    if (!namedVals.ContainsKey(pn) && pidx < posVals.Count) namedVals[pn] = posVals[pidx];
                    pidx++;
                }
            }
            if (targetDef.Syntax.Header.Parameters is not null)
                foreach (var pnode in targetDef.Syntax.Header.Parameters.Declarations.Nodes)
                    if (pnode is ParameterDeclarationSyntax pd) FillPd(pd);
            foreach (var mem in targetDef.Syntax.Members.Items)
                if (mem is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd }) FillPd(pd);
            return namedVals;
        }

        private Dictionary<string, (long Val, ConstBits? Bits)>? ResolveActualIfaceParams(
            ExpressionSyntax actualExpr, string ifaceName, UhdmNode parentNode, string hierPath, ScopeContext scope)
        {
            var parts = new List<string>();
            if (!CollectDottedPartsEval(actualExpr, scope, parts) || parts.Count == 0) return null;
            if (parts.Count >= 2 && interfaces.TryGetValue(ifaceName, out var idef) && InterfaceHasModport(idef, parts[^1]))
                parts.RemoveAt(parts.Count - 1);
            if (parts.Count == 1 && scope.LookupIfaceInstParams(parts[0]) is { } lp) return lp;
            string fullHier = hierPath + "." + string.Join('.', parts);
            if (ifaceInstParamsByHier.TryGetValue(fullHier, out var hp)) return hp;

            string? parentDefName = parentNode.GetFieldString("VpiDefName");
            if (parentDefName is null) return null;
            if (parentDefName.StartsWith("work@", StringComparison.Ordinal)) parentDefName = parentDefName[5..];
            if (!modules.TryGetValue(parentDefName, out var curDef)) return null;
            var curScope = scope;
            for (int i = 0; i < parts.Count; i++)
            {
                string part = parts[i];
                int br = part.IndexOf('[');
                if (br >= 0) part = part[..br];
                var (hi, _) = FindHiInstInMembers(curDef.Syntax.Members.Items, part);
                if (hi is null) return null;
                string subType = hi.Type.ValueText;
                if (i + 1 == parts.Count)
                {
                    if (!interfaces.TryGetValue(subType, out var subIfaceDef)) return null;
                    var ov = ResolveHiParamMap(hi, subIfaceDef, curScope);
                    var iscope = EvalIfaceScopeParams(subIfaceDef, ov);
                    var outP = new Dictionary<string, (long Val, ConstBits? Bits)>(StringComparer.Ordinal);
                    foreach (var (k, v) in iscope.Params)
                    {
                        iscope.WideParams.TryGetValue(k, out var wb);
                        outP[k] = (v, iscope.WideParams.ContainsKey(k) ? wb : null);
                    }
                    return outP;
                }
                if (!modules.TryGetValue(subType, out var nextDef)) return null;
                var nov = ResolveHiParamMap(hi, nextDef, curScope);
                var nextScope = new ScopeContext { Parent = rootScope };
                foreach (var (k, pr) in nov)
                {
                    nextScope.Params[k] = pr.Val;
                    nextScope.WideParams[k] = pr.Bits ?? ConstBits.FromI64(pr.Val, 32, true);
                }
                curDef = nextDef;
                curScope = nextScope;
            }
            return null;
        }

        private void ElaborateInstantiation(HierarchyInstantiationSyntax hi, ScopeContext parent, UhdmNode parentNode, SourceManager sm, int depth)
        {
            string modType = hi.Type.ValueText;
            ModuleDef def;
            bool isIface = false;
            if (modules.TryGetValue(modType, out var mdef))
            {
                def = mdef;
            }
            else if (interfaces.TryGetValue(modType, out var idef))
            {
                def = idef;
                isIface = true;
            }
            else
            {
                if (!knownNonModules.Contains(modType) && !parent.HasChecker(modType))
                    AddError($"unknown module '{modType}'");
                return;
            }

            var namedOverrides = new Dictionary<string, long>(StringComparer.Ordinal);
            var orderedOverrides = new List<long>();
            var namedTypeOverrides = new Dictionary<string, TypeInfo>(StringComparer.Ordinal);
            var orderedTypeOverrides = new List<TypeInfo?>();
            var namedStrOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
            var orderedStrOverrides = new List<string?>();
            var namedBitsOverrides = new Dictionary<string, ConstBits>(StringComparer.Ordinal);
            var orderedBitsOverrides = new List<ConstBits?>();
            if (hi.Parameters is not null)
            {
                foreach (var pa in hi.Parameters.Parameters.Nodes)
                {
                    if (pa is NamedParamAssignmentSyntax npa)
                    {
                        string pname = npa.Name.ValueText;
                        if (EvalConstString(npa.Expr, parent) is string sv)
                            namedStrOverrides[pname] = sv;
                        else if (EvalConstBits(npa.Expr, parent, null, 0) is ConstBits bv)
                        {
                            namedBitsOverrides[pname] = bv;
                            namedOverrides[pname] = bv.ToI64();
                        }
                        else if (EvalConst(npa.Expr, parent) is long nv)
                            namedOverrides[pname] = nv;
                        else if (TryResolveTypeExpr(npa.Expr, parent, parentNode, sm) is TypeInfo ti)
                            namedTypeOverrides[pname] = ti;
                    }
                    else if (pa is OrderedParamAssignmentSyntax opa)
                    {
                        if (EvalConstString(opa.Expr, parent) is string sv)
                        {
                            orderedOverrides.Add(0);
                            orderedTypeOverrides.Add(null);
                            orderedStrOverrides.Add(sv);
                            orderedBitsOverrides.Add(null);
                        }
                        else if (EvalConstBits(opa.Expr, parent, null, 0) is ConstBits bv)
                        {
                            orderedOverrides.Add(bv.ToI64());
                            orderedTypeOverrides.Add(null);
                            orderedStrOverrides.Add(null);
                            orderedBitsOverrides.Add(bv);
                        }
                        else if (EvalConst(opa.Expr, parent) is long ov)
                        {
                            orderedOverrides.Add(ov);
                            orderedTypeOverrides.Add(null);
                            orderedStrOverrides.Add(null);
                            orderedBitsOverrides.Add(null);
                        }
                        else if (TryResolveTypeExpr(opa.Expr, parent, parentNode, sm) is TypeInfo ti)
                        {
                            orderedOverrides.Add(0);
                            orderedTypeOverrides.Add(ti);
                            orderedStrOverrides.Add(null);
                            orderedBitsOverrides.Add(null);
                        }
                    }
                }
            }

            var targetIfacePorts = !isIface ? CollectTargetIfacePorts(def) : [];

            foreach (var instSyn in hi.Instances.Nodes)
            {
                string instName = instSyn.Decl?.Name.ValueText ?? modType;
                if (isIface && instSyn.Decl is not null && EvalUnpackedDimIndices(instSyn.Decl.Dimensions, parent) is { } arrIndices)
                {
                    parent.IfaceArrays[instName] = (modType, arrIndices);
                    foreach (long idx in arrIndices)
                    {
                        string elemName = $"{instName}[{idx}]";
                        string ePath = parent.HierPath + "." + elemName;
                        var subMod = ElaborateModule(def, elemName, ePath, isTop: false, parentNode,
                            namedOverrides, orderedOverrides, depth + 1, namedTypeOverrides, orderedTypeOverrides,
                            namedStrOverrides, orderedStrOverrides, namedBitsOverrides, orderedBitsOverrides,
                            null, parent);
                        if (subMod is not null) parentNode.AddListRef("Modules", subMod);
                    }
                    continue;
                }

                Dictionary<string, Dictionary<string, (long Val, ConstBits? Bits)>>? ifacePortParamOv = null;
                if (targetIfacePorts.Count > 0)
                {
                    var byPort = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var (pn, itype) in targetIfacePorts) byPort[pn] = itype;
                    int ordIfIdx = 0;
                    foreach (var conn in instSyn.Connections.Nodes)
                    {
                        if (conn is NamedPortConnectionSyntax npc && byPort.TryGetValue(npc.Name.ValueText, out var itype))
                        {
                            if (UnwrapPropExpr(npc.Expr) is { } inner &&
                                ResolveActualIfaceParams(inner, itype, parentNode, parent.HierPath, parent) is { } p)
                            {
                                ifacePortParamOv ??= new Dictionary<string, Dictionary<string, (long, ConstBits?)>>(StringComparer.Ordinal);
                                ifacePortParamOv[npc.Name.ValueText] = p;
                            }
                        }
                        else if (conn is OrderedPortConnectionSyntax opc)
                        {
                            if (ordIfIdx < targetIfacePorts.Count)
                            {
                                var (pn, it2) = targetIfacePorts[ordIfIdx];
                                if (UnwrapPropExpr(opc.Expr) is { } inner &&
                                    ResolveActualIfaceParams(inner, it2, parentNode, parent.HierPath, parent) is { } p)
                                {
                                    ifacePortParamOv ??= new Dictionary<string, Dictionary<string, (long, ConstBits?)>>(StringComparer.Ordinal);
                                    ifacePortParamOv[pn] = p;
                                }
                            }
                            ordIfIdx++;
                        }
                    }
                }

                string childPath = parent.HierPath + "." + instName;
                var child = ElaborateModule(def, instName, childPath, isTop: false, parentNode,
                    namedOverrides, orderedOverrides, depth + 1, namedTypeOverrides, orderedTypeOverrides,
                    namedStrOverrides, orderedStrOverrides, namedBitsOverrides, orderedBitsOverrides,
                    ifacePortParamOv, parent);
                if (child is null) continue;
                parentNode.AddListRef("Modules", child);

                var childPorts = child.Many(UhdmVpi.VpiPort);
                var childPortMap = new Dictionary<string, UhdmNode>(StringComparer.Ordinal);
                foreach (var p in childPorts) childPortMap[p.Name] = p;
                ifacePorts.TryGetValue(child, out var subIfacePorts);
                logicalPorts.TryGetValue(child, out var subLogicalPorts);

                int ordIdx = 0;
                foreach (var conn in instSyn.Connections.Nodes)
                {
                    if (conn is NamedPortConnectionSyntax npc)
                    {
                        string pname = npc.Name.ValueText;
                        if (subIfacePorts is not null && subIfacePorts.TryGetValue(pname, out var ifEntry))
                        {
                            WireInterfacePortConn(ifEntry, npc.Expr, pname, parent, sm);
                        }
                        else if (childPortMap.TryGetValue(pname, out var port))
                        {
                            port.SetBool("VpiConnByName", true);
                            if (UnwrapPropExpr(npc.Expr) is { } e) port.SetRef("High_conn", LowerExpr(e, parent, port, sm));
                            else if (npc.OpenParen.IsEmpty && parent.LookupDecl(pname) is { } d)
                                port.SetRef("High_conn", MakeRefObj(pname, d, port));
                        }
                    }
                    else if (conn is OrderedPortConnectionSyntax opc)
                    {
                        if (subLogicalPorts is not null)
                        {
                            if (ordIdx < subLogicalPorts.Count)
                            {
                                var lp = subLogicalPorts[ordIdx];
                                if (lp.ScalarPort is { } sp)
                                {
                                    if (UnwrapPropExpr(opc.Expr) is { } e)
                                        sp.SetRef("High_conn", LowerExpr(e, parent, sp, sm));
                                }
                                else if (lp.InterfaceName is { } ifName && subIfacePorts is not null && subIfacePorts.TryGetValue(ifName, out var ifEntry))
                                {
                                    WireInterfacePortConn(ifEntry, opc.Expr, ifName, parent, sm);
                                }
                            }
                        }
                        else if (ordIdx < childPorts.Count && UnwrapPropExpr(opc.Expr) is { } e)
                        {
                            var p2 = childPorts[ordIdx];
                            p2.SetRef("High_conn", LowerExpr(e, parent, p2, sm));
                        }
                        ordIdx++;
                    }
                    else if (conn is WildcardPortConnectionSyntax)
                    {
                        if (subIfacePorts is not null)
                        {
                            foreach (var (pname, ifEntry) in subIfacePorts)
                            {
                                if (ifEntry.Expanded.All(mp => mp.Port.One(UhdmVpi.VpiHighConn) is null))
                                    WireInterfacePortConn(ifEntry, null, pname, parent, sm);
                            }
                        }
                        foreach (var p2 in childPorts)
                        {
                            if (p2.One(UhdmVpi.VpiHighConn) is null && parent.LookupDecl(p2.Name) is { } d)
                            {
                                p2.SetBool("VpiConnByName", true);
                                p2.SetRef("High_conn", MakeRefObj(p2.Name, d, p2));
                            }
                        }
                    }
                }

                foreach (var p2 in childPorts)
                {
                    if (p2.One(UhdmVpi.VpiHighConn) is null && portDefaults.TryGetValue(p2, out var defInfo))
                    {
                        p2.SetRef("High_conn", LowerExpr(defInfo.Expr, parent, p2, defInfo.Sm));
                    }
                }
            }
        }

        private static long TokenToVpiDir(TokenKind k) => k switch
        {
            TokenKind.InputKeyword => UhdmVpi.VpiInput,
            TokenKind.OutputKeyword => UhdmVpi.VpiOutput,
            TokenKind.InOutKeyword => UhdmVpi.VpiInout,
            TokenKind.RefKeyword => UhdmVpi.VpiRef,
            _ => UhdmVpi.VpiNoDirection,
        };

        private void EmitParameter(ScopeContext scope, UhdmNode owner, DataTypeSyntax? dt, DeclaratorSyntax decl,
            string pname, long val, bool isLocal, bool overridden, SourceManager sm, ConstBits? wideVal = null)
        {
            scope.Params[pname] = val;
            var ti = dt is not null ? ResolveDataType(dt, scope, owner, sm) : TypeInfo.Default;
            long psize;
            bool isSigned;
            UhdmNode rhs;
            if (wideVal is ConstBits wb)
            {
                scope.WideParams[pname] = wb;
                psize = wb.Width;
                isSigned = wb.IsSigned;
                if (wb.Width != 32 || !wb.IsSigned)
                {
                    rhs = MakeBitsConst(wb);
                }
                else
                {
                    rhs = MakeUIntConst(val, 32, true);
                    rhs.SetRef("Typespec", GetSignedConstTs());
                }
            }
            else
            {
                scope.WideParams[pname] = ConstBits.FromI64(val, 32, true);
                psize = 32;
                isSigned = true;
                rhs = MakeUIntConst(val, 32, true);
                rhs.SetRef("Typespec", GetSignedConstTs());
            }
            ti.Width = psize;
            ti.IsSigned = isSigned;

            var p = db.Create(UhdmObjectType.Parameter);
            p.Parent = owner;
            SetLoc(p, decl, sm);
            p.SetString("VpiName", pname);
            p.SetString("VpiFullName", scope.HierPath + "." + pname);
            p.SetBool("VpiLocalParam", isLocal);
            p.SetBool("VpiSigned", isSigned);
            p.SetInt("VpiSize", psize);
            if (rhs.GetFieldString("VpiValue") is { Length: > 0 } rhsVal)
                p.SetString("VpiValue", rhsVal);
            if (ti.Typespec is not null) p.SetRef("Typespec", WrapRefTypespec(ti.Typespec, p));

            rhs.Parent = p;
            p.SetRef("Expr", rhs);

            var pa = db.Create(UhdmObjectType.ParamAssign);
            pa.Parent = owner;
            SetLoc(pa, decl, sm);
            pa.SetBool("VpiOverriden", overridden);
            pa.SetRef("Lhs", p);
            pa.SetRef("Rhs", rhs);
            owner.AddListRef("Param_assigns", pa);
            owner.AddListRef("Parameters", p);
            scope.DeclTypes[pname] = ti;
            scope.Decls[pname] = p;
            if (wideVal is ConstBits swb && swb.Width > 0 && UnwrapToStructTypespec(ti.Typespec) is { } sts)
            {
                var subfields = new List<(string Field, ConstBits Value)>();
                CollectStructSubfields(sts, in swb, pname, subfields, 0);
                foreach (var (fk, sfb) in subfields)
                {
                    if (!scope.WideParams.ContainsKey(fk))
                    {
                        scope.Params[fk] = sfb.ToI64();
                        scope.WideParams[fk] = sfb;
                    }
                }
            }
        }

        private UhdmNode CreateVarNode(TypeInfo ti, string name, UhdmNode owner)
        {
            var v = db.Create(ti.VarKind);
            v.Parent = owner;
            v.SetString("VpiName", name);
            v.SetInt("VpiSize", ti.Width);
            v.SetBool("VpiSigned", ti.IsSigned);
            if (ti.Typespec is not null) v.SetRef("Typespec", WrapRefTypespec(ti.Typespec, v));
            if (ti.HasExplicitRange && ti.VarKind is UhdmObjectType.LogicVar or UhdmObjectType.BitVar)
            {
                v.SetBool("VpiVector", true);
            }
            return v;
        }

        private UhdmNode EmitSignalDecl(ScopeContext scope, UhdmNode owner, string name, TypeInfo ti,
            bool isNet, DeclaratorSyntax? decl, bool isPort, SourceManager sm)
        {
            if (decl is not null && decl.Dimensions.Items.Length > 0)
            {
                var arr = db.Create(UhdmObjectType.ArrayVar);
                arr.Parent = owner;
                SetLoc(arr, decl, sm);
                arr.SetString("VpiName", name);
                arr.SetString("VpiFullName", scope.HierPath + "." + name);
                arr.SetInt("VpiArrayType", UhdmVpi.VpiStaticArray);

                var evalRanges = new List<(long L, long R)>(decl.Dimensions.Items.Length);
                foreach (var dim in decl.Dimensions.Items)
                    evalRanges.Add(EvalDimRange(dim, scope) ?? (0L, 0L));

                if (evalRanges.Count > 0)
                {
                    var dims = new ArrayDim[evalRanges.Count];
                    long stride = 1;
                    for (int i = evalRanges.Count - 1; i >= 0; i--)
                    {
                        long l = evalRanges[i].L, r = evalRanges[i].R;
                        long len = Math.Abs(l - r) + 1;
                        dims[i] = new ArrayDim(l, r, Math.Min(l, r), len, stride);
                        stride *= len;
                    }
                    if (options.FlattenMultidimArrays && evalRanges.Count > 1)
                    {
                        arr.AddListRef("Ranges", MakeRange(0, Math.Max(0, stride - 1), arr));
                    }
                    else
                    {
                        foreach (var (l, r) in evalRanges)
                            arr.AddListRef("Ranges", MakeRange(l, r, arr));
                    }
                    scope.ArrayDims[name] = new ArrayDimInfo(dims, stride);
                }
                var elem = CreateVarNode(ti, name, arr);
                SetLoc(elem, decl, sm);
                arr.AddListRef("Variables", elem);
                owner.AddListRef("Variables", arr);
                scope.Decls[name] = arr;
                scope.DeclTypes[name] = ti;
                return arr;
            }

            UhdmNode sig;
            if (isNet)
            {
                sig = db.Create(UhdmObjectType.LogicNet);
                sig.Parent = owner;
                if (decl is not null) SetLoc(sig, decl, sm);
                sig.SetString("VpiName", name);
                sig.SetString("VpiFullName", scope.HierPath + "." + name);
                sig.SetInt("VpiNetType", UhdmVpi.VpiWire);
                sig.SetInt("VpiSize", ti.Width);
                sig.SetBool("VpiSigned", ti.IsSigned);
                if (ti.Typespec is not null) sig.SetRef("Typespec", WrapRefTypespec(ti.Typespec, sig));
                if (ti.HasExplicitRange)
                {
                    sig.SetBool("VpiVector", true);
                }
                owner.AddListRef("Nets", sig);
            }
            else
            {
                sig = CreateVarNode(ti, name, owner);
                if (decl is not null) SetLoc(sig, decl, sm);
                sig.SetString("VpiFullName", scope.HierPath + "." + name);
                if (!isPort && decl?.Initializer?.Expr is { } ie)
                    sig.SetRef("Expr", LowerExpr(ie, scope, sig, sm));
                owner.AddListRef("Variables", sig);
            }
            scope.Decls[name] = sig;
            scope.DeclTypes[name] = ti;
            return sig;
        }

        private UhdmNode CreatePort(UhdmNode inst, string name, long dir, UhdmNode sig, TypeInfo ti, long index, SyntaxNode syn, SourceManager sm)
        {
            var port = db.Create(UhdmObjectType.Port);
            port.Parent = inst;
            SetLoc(port, syn, sm);
            port.SetString("VpiName", name);
            port.SetInt("VpiDirection", dir);
            port.SetInt("VpiSize", ti.Width);
            port.SetInt("VpiPortIndex", index);
            if (ti.Typespec is not null) port.SetRef("Typespec", WrapRefTypespec(ti.Typespec, port));
            port.SetRef("Low_conn", MakeRefObj(name, sig, port));
            inst.AddListRef("Ports", port);
            return port;
        }

        private UhdmNode MakeRefObj(string name, UhdmNode? actual, UhdmNode parent)
        {
            var r = db.Create(UhdmObjectType.RefObj);
            r.Parent = parent;
            r.SetString("VpiName", name);
            if (actual is not null)
            {
                r.SetRef("Actual_group", actual);
                if (actual.ObjectType == UhdmObjectType.Parameter)
                {
                    long sz = actual.GetFieldInt("VpiSize");
                    if (sz > 0) r.SetInt("VpiSize", sz);
                }
            }
            return r;
        }

        private UhdmNode? LowerStmt(StatementSyntax? stmt, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (stmt is null) return null;
            switch (stmt)
            {
                case EmptyStatementSyntax:
                {
                    var n = db.Create(UhdmObjectType.NullStmt);
                    n.Parent = parent;
                    SetLoc(n, stmt, sm);
                    return n;
                }
                case BlockStatementSyntax blk:
                {
                    bool hasName = blk.BlockName is not null && !blk.BlockName.Name.IsEmpty;
                    bool isFork = blk.Kind == SyntaxKind.ParallelBlockStatement;
                    var kind = isFork
                        ? (hasName ? UhdmObjectType.NamedFork : UhdmObjectType.ForkStmt)
                        : (hasName ? UhdmObjectType.NamedBegin : UhdmObjectType.Begin);
                    var b = db.Create(kind);
                    b.Parent = parent;
                    SetLoc(b, blk, sm);
                    if (hasName) b.SetString("VpiName", blk.BlockName!.Name.ValueText);
                    var blkScope = new ScopeContext
                    {
                        ScopeNode = b,
                        Parent = scope,
                        HierPath = hasName ? scope.HierPath + "." + blk.BlockName!.Name.ValueText : scope.HierPath,
                    };
                    foreach (var item in blk.Items.Items)
                    {
                        if (item is DataDeclarationSyntax dd)
                        {
                            var ti = ResolveDataType(dd.Type, blkScope, b, sm);
                            foreach (var d in dd.Declarators.Nodes)
                                EmitSignalDecl(blkScope, b, d.Name.ValueText, ti, false, d, false, sm);
                        }
                        else if (item is StatementSyntax sub && LowerStmt(sub, blkScope, b, sm) is { } lowered)
                        {
                            b.AddListRef("Stmts", lowered);
                        }
                    }
                    return b;
                }
                case TimingControlStatementSyntax tcs:
                {
                    if (tcs.TimingControl is DelaySyntax dc)
                    {
                        var node = db.Create(UhdmObjectType.DelayControl);
                        node.Parent = parent;
                        SetLoc(node, tcs, sm);
                        node.SetString("VpiDelay", "#" + new SyntaxPrinter().Print(dc.DelayValue).ToString());
                        node.SetRef("Delay", LowerExpr(dc.DelayValue, scope, node, sm));
                        if (LowerStmt(tcs.Statement, scope, node, sm) is { } body) node.SetRef("Stmt", body);
                        return node;
                    }
                    var ec = db.Create(UhdmObjectType.EventControl);
                    ec.Parent = parent;
                    SetLoc(ec, tcs, sm);
                    if (tcs.TimingControl is EventControlWithExpressionSyntax ecwe && LowerEventExpr(ecwe.Expr, scope, ec, sm) is { } cond)
                        ec.SetRef("VpiCondition", cond);
                    else if (tcs.TimingControl is EventControlSyntax ecn)
                        ec.SetRef("VpiCondition", LowerExpr(ecn.EventName, scope, ec, sm));
                    if (LowerStmt(tcs.Statement, scope, ec, sm) is { } body2) ec.SetRef("Stmt", body2);
                    return ec;
                }
                case ConditionalStatementSyntax cs:
                {
                    var c0 = cs.Predicate.Conditions.FirstNode;
                    if (c0 is not null && EvalConst(c0.Expr, scope) is long cv)
                    {
                        if (cv != 0) return LowerStmt(cs.Statement, scope, parent, sm);
                        if (cs.ElseClause?.Clause is StatementSyntax esConst)
                            return LowerStmt(esConst, scope, parent, sm);
                        var n = db.Create(UhdmObjectType.NullStmt);
                        n.Parent = parent;
                        SetLoc(n, cs, sm);
                        return n;
                    }
                    bool hasElse = cs.ElseClause is not null;
                    var node = db.Create(hasElse ? UhdmObjectType.IfElse : UhdmObjectType.IfStmt);
                    node.Parent = parent;
                    SetLoc(node, cs, sm);
                    if (cs.UniqueOrPriority.Kind is TokenKind.UniqueKeyword or TokenKind.Unique0Keyword)
                        node.SetInt("VpiQualifier", UhdmVpi.VpiUniqueQualifier);
                    else if (cs.UniqueOrPriority.Kind == TokenKind.PriorityKeyword)
                        node.SetInt("VpiQualifier", UhdmVpi.VpiPriorityQualifier);
                    AttachAttributes(node, cs.Attributes, scope, sm, out _, out _);
                    if (c0 is not null)
                        node.SetRef("VpiCondition", LowerExpr(c0.Expr, scope, node, sm));
                    if (LowerStmt(cs.Statement, scope, node, sm) is { } thenS) node.SetRef("VpiStmt", thenS);
                    if (hasElse && cs.ElseClause!.Clause is StatementSyntax es && LowerStmt(es, scope, node, sm) is { } elseS)
                        node.SetRef("VpiElseStmt", elseS);
                    return node;
                }
                case CaseStatementSyntax cs:
                {
                    var node = db.Create(UhdmObjectType.CaseStmt);
                    node.Parent = parent;
                    SetLoc(node, cs, sm);
                    long ctype = cs.MatchesOrInside.Kind == TokenKind.InsideKeyword
                        ? UhdmVpi.VpiCaseInside
                        : cs.CaseKeyword.Kind switch
                        {
                            TokenKind.CaseZKeyword => UhdmVpi.VpiCaseZ,
                            TokenKind.CaseXKeyword => UhdmVpi.VpiCaseX,
                            _ => UhdmVpi.VpiCaseExact,
                        };
                    node.SetInt("VpiCaseType", ctype);
                    AttachAttributes(node, cs.Attributes, scope, sm, out bool sawFullCase, out bool sawParallelCase);
                    long qual = cs.UniqueOrPriority.Kind switch
                    {
                        TokenKind.UniqueKeyword or TokenKind.Unique0Keyword => UhdmVpi.VpiUniqueQualifier,
                        TokenKind.PriorityKeyword => UhdmVpi.VpiPriorityQualifier,
                        _ when sawFullCase && sawParallelCase => UhdmVpi.VpiUniqueQualifier,
                        _ when sawFullCase => UhdmVpi.VpiPriorityQualifier,
                        _ => UhdmVpi.VpiNoQualifier,
                    };
                    if (qual != UhdmVpi.VpiNoQualifier)
                        node.SetInt("VpiQualifier", qual);
                    node.SetRef("VpiCondition", LowerExpr(cs.Expr, scope, node, sm));
                    foreach (var item in cs.Items.Items)
                    {
                        var ci = db.Create(UhdmObjectType.CaseItem);
                        ci.Parent = node;
                        SetLoc(ci, item, sm);
                        if (item is StandardCaseItemSyntax sci)
                        {
                            foreach (var e in sci.Expressions.Nodes)
                            {
                                if (e is ValueRangeExpressionSyntax vre &&
                                    EvalConst(vre.Left, scope) is long lv && EvalConst(vre.Right, scope) is long rv &&
                                    Math.Abs(rv - lv) <= 256)
                                {
                                    long step = lv <= rv ? 1 : -1;
                                    for (long v = lv; ; v += step)
                                    {
                                        var c = MakeUIntConst(v, 32, v < 0);
                                        c.Parent = ci;
                                        ci.AddListRef("VpiExprs", c);
                                        if (v == rv) break;
                                    }
                                }
                                else if (e is ValueRangeExpressionSyntax vre2)
                                {
                                    ci.AddListRef("VpiExprs", LowerExpr(vre2.Left, scope, ci, sm));
                                }
                                else
                                {
                                    ci.AddListRef("VpiExprs", LowerExpr(e, scope, ci, sm));
                                }
                            }
                            if (sci.Clause is StatementSyntax st && LowerStmt(st, scope, ci, sm) is { } lowered) ci.SetRef("Stmt", lowered);
                        }
                        else if (item is DefaultCaseItemSyntax dci && dci.Clause is StatementSyntax st2 && LowerStmt(st2, scope, ci, sm) is { } lowered2)
                        {
                            ci.SetRef("Stmt", lowered2);
                        }
                        node.AddListRef("Case_items", ci);
                    }
                    return node;
                }
                case ForLoopStatementSyntax fl:
                {
                    var node = db.Create(UhdmObjectType.ForStmt);
                    node.Parent = parent;
                    SetLoc(node, fl, sm);
                    var loopScope = new ScopeContext { ScopeNode = node, Parent = scope, HierPath = scope.HierPath };
                    foreach (var initN in fl.Initializers.Nodes)
                    {
                        if (initN is ForVariableDeclarationSyntax fvd)
                        {
                            var ti = ResolveDataType(fvd.Type, loopScope, node, sm);
                            string vname = fvd.Declarator.Name.ValueText;
                            var v = EmitSignalDecl(loopScope, node, vname, ti, false, fvd.Declarator, true, sm);
                            if (fvd.Declarator.Initializer?.Expr is { } ie)
                            {
                                var asgn = db.Create(UhdmObjectType.Assignment);
                                asgn.Parent = node;
                                asgn.SetBool("VpiBlocking", true);
                                asgn.SetRef("Lhs", MakeRefObj(vname, v, asgn));
                                asgn.SetRef("Rhs", LowerExpr(ie, loopScope, asgn, sm));
                                node.AddListRef("VpiForInitStmts", asgn);
                                node.SetRef("VpiForInitStmt", asgn);
                            }
                        }
                        else if (initN is ExpressionSyntax ie && LowerExprAsStmt(ie, loopScope, node, sm) is { } asgn)
                        {
                            node.AddListRef("VpiForInitStmts", asgn);
                            node.SetRef("VpiForInitStmt", asgn);
                        }
                    }
                    if (fl.StopExpr is not null) node.SetRef("VpiCondition", LowerExpr(fl.StopExpr, loopScope, node, sm));
                    foreach (var stepN in fl.Steps.Nodes)
                    {
                        if (LowerExprAsStmt(stepN, loopScope, node, sm) is { } asgn)
                        {
                            node.AddListRef("VpiForIncStmts", asgn);
                            node.SetRef("VpiForIncStmt", asgn);
                        }
                    }
                    if (LowerStmt(fl.Statement, loopScope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case ForeachLoopStatementSyntax fe:
                {
                    var firstVar = fe.LoopList?.LoopVariables.FirstNode;
                    if (fe.LoopList is null || firstVar is null)
                        return LowerStmt(fe.Statement, scope, parent, sm);
                    string arrName = fe.LoopList.ArrayName is IdentifierNameSyntax aid ? aid.Identifier.ValueText : string.Empty;
                    long leftB = 0, rightB = 0;
                    if (scope.LookupArrayDims(arrName) is ArrayDimInfo ad && ad.Dims.Length > 0)
                    {
                        leftB = ad.Dims[0].Left; rightB = ad.Dims[0].Right;
                    }
                    else if (scope.LookupDeclType(arrName) is TypeInfo dti)
                    {
                        leftB = dti.HasExplicitRange ? dti.Left : dti.Width - 1;
                        rightB = dti.HasExplicitRange ? dti.Right : 0;
                    }
                    string vname = ExtractNameText(firstVar);
                    if (vname.Length == 0) vname = "_fe_i";
                    var node = db.Create(UhdmObjectType.ForStmt);
                    node.Parent = parent;
                    SetLoc(node, fe, sm);
                    var loopScope = new ScopeContext { ScopeNode = node, Parent = scope, HierPath = scope.HierPath };
                    UhdmNode modOwner = node;
                    for (var sc = scope; sc is not null; sc = sc.Parent)
                    {
                        if (sc.ScopeNode is not null && sc.ScopeNode.ObjectType == UhdmObjectType.ModuleInst)
                        {
                            modOwner = sc.ScopeNode;
                            break;
                        }
                    }
                    var intTs = db.Create(UhdmObjectType.IntTypespec);
                    intTs.Parent = modOwner;
                    intTs.SetBool("VpiSigned", true);
                    var intTi = new TypeInfo { Typespec = intTs, Width = 32, IsSigned = true, IsTwoState = true, VarKind = UhdmObjectType.IntVar };
                    var v = EmitSignalDecl(loopScope, modOwner, vname, intTi, false, null, true, sm);

                    var initA = db.Create(UhdmObjectType.Assignment);
                    initA.Parent = node;
                    initA.SetBool("VpiBlocking", true);
                    initA.SetRef("Lhs", MakeRefObj(vname, v, initA));
                    var initC = MakeUIntConst(leftB, 32, leftB < 0);
                    initC.Parent = initA;
                    initA.SetRef("Rhs", initC);
                    node.AddListRef("VpiForInitStmts", initA);
                    node.SetRef("VpiForInitStmt", initA);

                    bool asc = leftB <= rightB;
                    var cond = db.Create(UhdmObjectType.Operation);
                    cond.Parent = node;
                    cond.SetInt("VpiOpType", asc ? UhdmVpi.VpiLeOp : UhdmVpi.VpiGeOp);
                    cond.AddListRef("Operands", MakeRefObj(vname, v, cond));
                    var boundC = MakeUIntConst(rightB, 32, rightB < 0);
                    boundC.Parent = cond;
                    cond.AddListRef("Operands", boundC);
                    node.SetRef("VpiCondition", cond);

                    var incA = db.Create(UhdmObjectType.Assignment);
                    incA.Parent = node;
                    incA.SetBool("VpiBlocking", true);
                    incA.SetRef("Lhs", MakeRefObj(vname, v, incA));
                    var stepOp = db.Create(UhdmObjectType.Operation);
                    stepOp.Parent = incA;
                    stepOp.SetInt("VpiOpType", asc ? UhdmVpi.VpiAddOp : UhdmVpi.VpiSubOp);
                    stepOp.AddListRef("Operands", MakeRefObj(vname, v, stepOp));
                    var oneC = MakeUIntConst(1, 32, false);
                    oneC.Parent = stepOp;
                    stepOp.AddListRef("Operands", oneC);
                    incA.SetRef("Rhs", stepOp);
                    node.AddListRef("VpiForIncStmts", incA);
                    node.SetRef("VpiForIncStmt", incA);

                    if (LowerStmt(fe.Statement, loopScope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case LoopStatementSyntax lp:
                {
                    var node = db.Create(lp.RepeatOrWhile.Kind == TokenKind.WhileKeyword ? UhdmObjectType.WhileStmt : UhdmObjectType.Repeat);
                    node.Parent = parent;
                    SetLoc(node, lp, sm);
                    node.SetRef("VpiCondition", LowerExpr(lp.Expr, scope, node, sm));
                    if (LowerStmt(lp.Statement, scope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case DoWhileStatementSyntax dw:
                {
                    var node = db.Create(UhdmObjectType.DoWhile);
                    node.Parent = parent;
                    SetLoc(node, dw, sm);
                    node.SetRef("VpiCondition", LowerExpr(dw.Expr, scope, node, sm));
                    if (LowerStmt(dw.Statement, scope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case ForeverStatementSyntax fs:
                {
                    var node = db.Create(UhdmObjectType.ForeverStmt);
                    node.Parent = parent;
                    SetLoc(node, fs, sm);
                    if (LowerStmt(fs.Statement, scope, node, sm) is { } body) node.SetRef("VpiStmt", body);
                    return node;
                }
                case JumpStatementSyntax js:
                {
                    var node = db.Create(js.BreakOrContinue.Kind == TokenKind.BreakKeyword ? UhdmObjectType.BreakStmt : UhdmObjectType.ContinueStmt);
                    node.Parent = parent;
                    SetLoc(node, js, sm);
                    return node;
                }
                case ImmediateAssertionStatementSyntax ia:
                {
                    var ot = ia.Kind switch
                    {
                        SyntaxKind.ImmediateAssertStatement => UhdmObjectType.ImmediateAssert,
                        SyntaxKind.ImmediateAssumeStatement => UhdmObjectType.ImmediateAssume,
                        _ => UhdmObjectType.ImmediateCover,
                    };
                    var node = db.Create(ot);
                    node.Parent = parent;
                    SetLoc(node, ia, sm);
                    if (ia.Label is not null && !ia.Label.Name.IsEmpty)
                        node.SetString("VpiName", ia.Label.Name.ValueText);
                    AttachAttributes(node, ia.Attributes, scope, sm, out _, out _);
                    if (ia.Expr?.Expression is { } ie)
                        node.SetRef("Expr", LowerExpr(ie, scope, node, sm));
                    if (ia.Action is not null)
                    {
                        if (ia.Action.Statement is not null and not EmptyStatementSyntax &&
                            LowerStmt(ia.Action.Statement, scope, node, sm) is { } st)
                            node.SetRef("Stmt", st);
                        if (ot != UhdmObjectType.ImmediateCover && ia.Action.ElseClause?.Clause is StatementSyntax es &&
                            LowerStmt(es, scope, node, sm) is { } est)
                            node.SetRef("Else_stmt", est);
                    }
                    return node;
                }
                case ConcurrentAssertionStatementSyntax cas:
                    return LowerConcurrentAssertion(cas, null, cas, scope, parent, sm);
                case ReturnStatementSyntax rs:
                {
                    var node = db.Create(UhdmObjectType.ReturnStmt);
                    node.Parent = parent;
                    SetLoc(node, rs, sm);
                    if (rs.ReturnValue is not null) node.SetRef("VpiCondition", LowerExpr(rs.ReturnValue, scope, node, sm));
                    return node;
                }
                case ExpressionStatementSyntax es:
                    return LowerExprAsStmt(es.Expr, scope, parent, sm);
                default:
                {
                    var n = db.Create(UhdmObjectType.NullStmt);
                    n.Parent = parent;
                    SetLoc(n, stmt, sm);
                    return n;
                }
            }
        }

        private bool UhdmHasClocking(UhdmNode? n)
        {
            if (n is null) return false;
            switch (n.ObjectType)
            {
                case UhdmObjectType.PropertySpec:
                    if (n.One(UhdmVpi.VpiClockingEvent) is not null) return true;
                    return UhdmHasClocking(n.One(UhdmVpi.VpiPropertyExpr));
                case UhdmObjectType.ClockedProperty:
                    if (n.One(UhdmVpi.VpiClockingEvent) is not null) return true;
                    return UhdmHasClocking(n.One(UhdmVpi.VpiPropertyExpr));
                case UhdmObjectType.PropertyInst:
                    return UhdmHasClocking(n.One(UhdmVpi.VpiPropertyDecl)?.One(UhdmVpi.VpiPropertySpec));
                case UhdmObjectType.Operation:
                    foreach (var op in n.Many(UhdmVpi.VpiOperand))
                        if (UhdmHasClocking(op)) return true;
                    return false;
                default:
                    return false;
            }
        }

        private bool UhdmHasDisable(UhdmNode? n)
        {
            if (n is null) return false;
            switch (n.ObjectType)
            {
                case UhdmObjectType.PropertySpec:
                    if (n.One(UhdmVpi.VpiDisableCondition) is not null) return true;
                    return UhdmHasDisable(n.One(UhdmVpi.VpiPropertyExpr));
                case UhdmObjectType.ClockedProperty:
                    return UhdmHasDisable(n.One(UhdmVpi.VpiPropertyExpr));
                case UhdmObjectType.PropertyInst:
                    return UhdmHasDisable(n.One(UhdmVpi.VpiPropertyDecl)?.One(UhdmVpi.VpiPropertySpec));
                case UhdmObjectType.Operation:
                    foreach (var op in n.Many(UhdmVpi.VpiOperand))
                        if (UhdmHasDisable(op)) return true;
                    return false;
                default:
                    return false;
            }
        }

        private UhdmNode LowerConcurrentAssertion(
            ConcurrentAssertionStatementSyntax cas,
            SyntaxList<AttributeInstanceSyntax>? outerAttrs,
            SyntaxNode locSyn,
            ScopeContext scope,
            UhdmNode parent,
            SourceManager sm)
        {
            var ot = cas.Keyword.Kind switch
            {
                TokenKind.AssertKeyword => UhdmObjectType.AssertStmt,
                TokenKind.AssumeKeyword => UhdmObjectType.Assume,
                TokenKind.RestrictKeyword => UhdmObjectType.Restrict,
                _ => UhdmObjectType.Cover,
            };
            var node = db.Create(ot);
            node.Parent = parent;
            SetLoc(node, locSyn, sm);
            if (cas.Label is not null && !cas.Label.Name.IsEmpty)
                node.SetString("VpiName", cas.Label.Name.ValueText);
            if (outerAttrs is { } oa)
                AttachAttributes(node, oa, scope, sm, out _, out _);
            AttachAttributes(node, cas.Attributes, scope, sm, out _, out _);
            if (cas.PropertySpec is not null)
            {
                var pspec = LowerPropertySpec(cas.PropertySpec, scope, node, sm);
                if (!UhdmHasDisable(pspec) && scope.LookupDefaultDisableExpr() is { } de)
                    pspec.SetRef("VpiDisableCondition", LowerExpr(de, scope, pspec, sm));
                if (!UhdmHasClocking(pspec) && scope.LookupDefaultClockingEvent() is { } ev)
                    pspec.SetRef("VpiClockingEvent", LowerClockingEvent(ev, scope, pspec, sm));
                node.SetRef("VpiProperty", pspec);
                if (pspec.One(UhdmVpi.VpiClockingEvent) is { } ce)
                    node.SetRef("Clocking_event", ce);
            }
            if (cas.Action?.Statement is not null and not EmptyStatementSyntax &&
                LowerStmt(cas.Action.Statement, scope, node, sm) is { } st)
                node.SetRef("Stmt", st);
            return node;
        }

        private UhdmNode LowerClockingEvent(SyntaxNode clk, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var ec = db.Create(UhdmObjectType.EventControl);
            ec.Parent = parent;
            SetLoc(ec, clk, sm);
            if (clk is EventControlWithExpressionSyntax ecwe && ecwe.Expr is not null)
            {
                if (LowerEventExpr(ecwe.Expr, scope, ec, sm) is { } cond)
                    ec.SetRef("VpiCondition", cond);
            }
            else if (clk is EventControlSyntax ecn && ecn.EventName is not null)
            {
                ec.SetRef("VpiCondition", LowerExpr(ecn.EventName, scope, ec, sm));
            }
            else if (clk is EventExpressionSyntax ev && LowerEventExpr(ev, scope, ec, sm) is { } cond2)
            {
                ec.SetRef("VpiCondition", cond2);
            }
            return ec;
        }

        private UhdmNode LowerPropertySpec(PropertySpecSyntax ps, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var node = db.Create(UhdmObjectType.PropertySpec);
            node.Parent = parent;
            SetLoc(node, ps, sm);
            if (ps.Clocking is not null)
                node.SetRef("VpiClockingEvent", LowerClockingEvent(ps.Clocking, scope, node, sm));
            if (ps.Disable?.Expr is not null)
                node.SetRef("VpiDisableCondition", LowerExpr(ps.Disable.Expr, scope, node, sm));
            if (ps.Expr is not null)
                node.SetRef("VpiPropertyExpr", LowerPropertyExpr(ps.Expr, scope, node, sm));
            return node;
        }

        /// <summary>Lowers an inlined property declaration body to a property_expr (a nested property_spec is not valid inside a property_expr_group).</summary>
        private UhdmNode LowerInlinedPropertySpec(PropertySpecSyntax ps, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (ps.Disable?.Expr is not null)
                return LowerPropertySpec(ps, scope, parent, sm);
            if (ps.Clocking is not null)
            {
                var cp = db.Create(UhdmObjectType.ClockedProperty);
                cp.Parent = parent;
                SetLoc(cp, ps, sm);
                cp.SetRef("VpiClockingEvent", LowerClockingEvent(ps.Clocking, scope, cp, sm));
                if (ps.Expr is not null)
                    cp.SetRef("VpiPropertyExpr", LowerPropertyExpr(ps.Expr, scope, cp, sm));
                return cp;
            }
            return ps.Expr is not null ? LowerPropertyExpr(ps.Expr, scope, parent, sm) : MakeSvaIntConst(1, 1, parent);
        }

        private UhdmNode MakeSvaIntConst(long val, int size, UhdmNode parent)
        {
            var c = db.Create(UhdmObjectType.Constant);
            c.Parent = parent;
            c.SetInt("VpiConstType", UhdmVpi.VpiIntConst);
            c.SetInt("VpiSize", size);
            c.SetString("VpiValue", $"INT:{val}");
            c.SetString("VpiDecompile", val.ToString());
            return c;
        }

        private UhdmNode MakeSvaInfConst(UhdmNode parent)
        {
            var c = db.Create(UhdmObjectType.Constant);
            c.Parent = parent;
            c.SetInt("VpiConstType", UhdmVpi.VpiStringConst);
            c.SetString("VpiValue", "STRING:$");
            c.SetString("VpiDecompile", "$");
            return c;
        }

        private UhdmNode LowerSvaBound(SyntaxNode expr, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (expr is LiteralExpressionSyntax lit &&
                (lit.Kind == SyntaxKind.WildcardLiteralExpression || lit.Literal.Kind == TokenKind.Dollar))
            {
                var c = MakeSvaInfConst(parent);
                SetLoc(c, expr, sm);
                return c;
            }
            if (expr is ExpressionSyntax e)
                return LowerExpr(e, scope, parent, sm);
            return MakeSvaIntConst(0, 32, parent);
        }

        private UhdmNode LowerSvaRange(SyntaxNode? sel, Token opTok, SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var rng = db.Create(UhdmObjectType.Range);
            rng.Parent = parent;
            SetLoc(rng, locSyn, sm);
            if (sel is null && opTok.Kind == TokenKind.Star)
            {
                rng.SetRef("Left_expr", MakeSvaIntConst(0, 32, rng));
                rng.SetRef("Right_expr", MakeSvaInfConst(rng));
                return rng;
            }
            if (sel is null && opTok.Kind == TokenKind.Plus)
            {
                rng.SetRef("Left_expr", MakeSvaIntConst(1, 32, rng));
                rng.SetRef("Right_expr", MakeSvaInfConst(rng));
                return rng;
            }
            if (sel is RangeSelectSyntax rs)
            {
                if (rs.Left is not null) rng.SetRef("Left_expr", LowerSvaBound(rs.Left, scope, rng, sm));
                if (rs.Right is not null) rng.SetRef("Right_expr", LowerSvaBound(rs.Right, scope, rng, sm));
            }
            else if (sel is BitSelectSyntax bs && bs.Expr is not null)
            {
                rng.SetRef("Left_expr", LowerSvaBound(bs.Expr, scope, rng, sm));
                rng.SetRef("Right_expr", LowerSvaBound(bs.Expr, scope, rng, sm));
            }
            else if (sel is not null)
            {
                rng.SetRef("Left_expr", LowerSvaBound(sel, scope, rng, sm));
                rng.SetRef("Right_expr", LowerSvaBound(sel, scope, rng, sm));
            }
            else
            {
                rng.SetRef("Left_expr", MakeSvaIntConst(0, 32, rng));
                rng.SetRef("Right_expr", MakeSvaIntConst(0, 32, rng));
            }
            return rng;
        }

        private UhdmNode ApplySequenceRepetition(UhdmNode inner, SequenceRepetitionSyntax rep, SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            int opType = rep.Op.Kind switch
            {
                TokenKind.MinusArrow => UhdmVpi.VpiGotoRepeatOp,
                TokenKind.Equals => UhdmVpi.VpiNonConsecRepeatOp,
                _ => UhdmVpi.VpiConsecRepeatOp,
            };
            var op = db.Create(UhdmObjectType.Operation);
            op.Parent = parent;
            SetLoc(op, locSyn, sm);
            op.SetInt("VpiOpType", opType);
            inner.Parent = op;
            var rng = LowerSvaRange(rep.Selector, rep.Op, locSyn, scope, op, sm);
            op.AddListRef("Operands", inner);
            op.AddListRef("Operands", rng);
            return op;
        }

        private UhdmNode LowerPropertyExpr(SyntaxNode expr, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            switch (expr)
            {
                case SimplePropertyExprSyntax sp when sp.Expr is not null:
                    return LowerPropertyExpr(sp.Expr, scope, parent, sm);
                case SimpleSequenceExprSyntax ss when ss.Expr is not null:
                {
                    var inner = LowerPropertyExpr(ss.Expr, scope, parent, sm);
                    return ss.Repetition is not null
                        ? ApplySequenceRepetition(inner, ss.Repetition, expr, scope, parent, sm)
                        : inner;
                }
                case ParenthesizedPropertyExprSyntax pp when pp.Expr is not null:
                    return LowerPropertyExpr(pp.Expr, scope, parent, sm);
                case ParenthesizedSequenceExprSyntax ps when ps.Expr is not null:
                {
                    var inner = LowerPropertyExpr(ps.Expr, scope, parent, sm);
                    return ps.Repetition is not null
                        ? ApplySequenceRepetition(inner, ps.Repetition, expr, scope, parent, sm)
                        : inner;
                }
                case ClockingPropertyExprSyntax cp:
                {
                    var node = db.Create(UhdmObjectType.ClockedProperty);
                    node.Parent = parent;
                    SetLoc(node, expr, sm);
                    if (cp.Event is not null)
                        node.SetRef("VpiClockingEvent", LowerClockingEvent(cp.Event, scope, node, sm));
                    if (cp.Expr is not null)
                        node.SetRef("VpiPropertyExpr", LowerPropertyExpr(cp.Expr, scope, node, sm));
                    return node;
                }
                case ClockingSequenceExprSyntax cs:
                {
                    var node = db.Create(UhdmObjectType.ClockedProperty);
                    node.Parent = parent;
                    SetLoc(node, expr, sm);
                    if (cs.Event is not null)
                        node.SetRef("VpiClockingEvent", LowerClockingEvent(cs.Event, scope, node, sm));
                    if (cs.Expr is not null)
                        node.SetRef("VpiPropertyExpr", LowerPropertyExpr(cs.Expr, scope, node, sm));
                    return node;
                }
                case BinaryPropertyExprSyntax bp:
                {
                    int opType = bp.Op.Kind switch
                    {
                        TokenKind.OrMinusArrow => UhdmVpi.VpiOverlapImplyOp,
                        TokenKind.OrEqualsArrow => UhdmVpi.VpiNonOverlapImplyOp,
                        TokenKind.HashMinusHash => UhdmVpi.VpiOverlapFollowedByOp,
                        TokenKind.HashEqualsHash => UhdmVpi.VpiNonOverlapFollowedByOp,
                        TokenKind.AndKeyword => UhdmVpi.VpiLogAndOp,
                        TokenKind.OrKeyword => UhdmVpi.VpiLogOrOp,
                        TokenKind.IffKeyword => UhdmVpi.VpiIffOp,
                        TokenKind.ImpliesKeyword => UhdmVpi.VpiImplyOp,
                        TokenKind.UntilKeyword => UhdmVpi.VpiUntilOp,
                        TokenKind.SUntilKeyword => UhdmVpi.VpiSUntilOp,
                        TokenKind.UntilWithKeyword => UhdmVpi.VpiUntilWithOp,
                        TokenKind.SUntilWithKeyword => UhdmVpi.VpiSUntilWithOp,
                        _ => UhdmVpi.VpiLogAndOp,
                    };
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", opType);
                    if (bp.Left is not null) op.AddListRef("Operands", LowerPropertyExpr(bp.Left, scope, op, sm));
                    if (bp.Right is not null) op.AddListRef("Operands", LowerPropertyExpr(bp.Right, scope, op, sm));
                    return op;
                }
                case BinarySequenceExprSyntax bs:
                {
                    int opType = bs.Op.Kind == TokenKind.OrKeyword ? UhdmVpi.VpiLogOrOp : UhdmVpi.VpiLogAndOp;
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", opType);
                    if (bs.Left is not null) op.AddListRef("Operands", LowerPropertyExpr(bs.Left, scope, op, sm));
                    if (bs.Right is not null) op.AddListRef("Operands", LowerPropertyExpr(bs.Right, scope, op, sm));
                    return op;
                }
                case UnaryPropertyExprSyntax up:
                {
                    int opType = up.Op.Kind switch
                    {
                        TokenKind.NotKeyword => UhdmVpi.VpiNotOp,
                        TokenKind.NextTimeKeyword => UhdmVpi.VpiNexttimeOp,
                        TokenKind.SNextTimeKeyword => UhdmVpi.VpiSNexttimeOp,
                        TokenKind.AlwaysKeyword => UhdmVpi.VpiAlwaysOp,
                        TokenKind.SAlwaysKeyword => UhdmVpi.VpiSAlwaysOp,
                        TokenKind.EventuallyKeyword => UhdmVpi.VpiEventuallyOp,
                        TokenKind.SEventuallyKeyword => UhdmVpi.VpiSEventuallyOp,
                        _ => UhdmVpi.VpiNotOp,
                    };
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", opType);
                    if (up.Expr is not null) op.AddListRef("Operands", LowerPropertyExpr(up.Expr, scope, op, sm));
                    return op;
                }
                case UnarySelectPropertyExprSyntax usp:
                {
                    int opType = usp.Op.Kind switch
                    {
                        TokenKind.NextTimeKeyword => UhdmVpi.VpiNexttimeOp,
                        TokenKind.SNextTimeKeyword => UhdmVpi.VpiSNexttimeOp,
                        TokenKind.AlwaysKeyword => UhdmVpi.VpiAlwaysOp,
                        TokenKind.SAlwaysKeyword => UhdmVpi.VpiSAlwaysOp,
                        TokenKind.EventuallyKeyword => UhdmVpi.VpiEventuallyOp,
                        TokenKind.SEventuallyKeyword => UhdmVpi.VpiSEventuallyOp,
                        _ => UhdmVpi.VpiAlwaysOp,
                    };
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", opType);
                    if (usp.Expr is not null) op.AddListRef("Operands", LowerPropertyExpr(usp.Expr, scope, op, sm));
                    if (usp.Selector is not null)
                        op.AddListRef("Operands", LowerSvaRange(usp.Selector, Token.Empty, expr, scope, op, sm));
                    return op;
                }
                case StrongWeakPropertyExprSyntax sw:
                {
                    int opType = sw.Keyword.Kind == TokenKind.StrongKeyword
                        ? UhdmVpi.VpiStrongOp
                        : UhdmVpi.VpiWeakOp;
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", opType);
                    if (sw.Expr is not null) op.AddListRef("Operands", LowerPropertyExpr(sw.Expr, scope, op, sm));
                    return op;
                }
                case ConditionalPropertyExprSyntax cp:
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", cp.ElseClause is not null ? UhdmVpi.VpiIfElseOp : UhdmVpi.VpiIfOp);
                    if (cp.Condition is not null) op.AddListRef("Operands", LowerExpr(cp.Condition, scope, op, sm));
                    if (cp.Expr is not null) op.AddListRef("Operands", LowerPropertyExpr(cp.Expr, scope, op, sm));
                    if (cp.ElseClause?.Expr is not null) op.AddListRef("Operands", LowerPropertyExpr(cp.ElseClause.Expr, scope, op, sm));
                    return op;
                }
                case DelayedSequenceExprSyntax ds:
                {
                    UhdmNode? cur = ds.First is not null ? LowerPropertyExpr(ds.First, scope, parent, sm) : null;
                    for (int ei = 0; ei < ds.Elements.Count; ei++)
                    {
                        var elem = ds.Elements[ei];
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, expr, sm);
                        op.SetInt("VpiOpType", UhdmVpi.VpiCycleDelayOp);
                        UhdmNode rng;
                        if (elem.DelayVal is not null)
                        {
                            rng = db.Create(UhdmObjectType.Range);
                            rng.Parent = op;
                            SetLoc(rng, elem.DelayVal, sm);
                            rng.SetRef("Left_expr", LowerSvaBound(elem.DelayVal, scope, rng, sm));
                            rng.SetRef("Right_expr", LowerSvaBound(elem.DelayVal, scope, rng, sm));
                        }
                        else
                        {
                            rng = LowerSvaRange(elem.Range, elem.Op, expr, scope, op, sm);
                        }
                        if (cur is not null)
                        {
                            cur.Parent = op;
                            op.AddListRef("Operands", cur);
                        }
                        op.AddListRef("Operands", rng);
                        if (elem.Expr is not null)
                            op.AddListRef("Operands", LowerPropertyExpr(elem.Expr, scope, op, sm));
                        cur = op;
                    }
                    return cur ?? MakeSvaIntConst(1, 1, parent);
                }
                case InvocationExpressionSyntax inv:
                {
                    string? pkgOpt = null;
                    string callee = string.Empty;
                    if (inv.Left is IdentifierNameSyntax cid)
                        callee = cid.Identifier.ValueText;
                    else if (inv.Left is ScopedNameSyntax { Left: IdentifierNameSyntax p, Right: IdentifierNameSyntax s } scn && scn.Separator.Kind != TokenKind.Dot)
                    {
                        pkgOpt = p.Identifier.ValueText;
                        callee = s.Identifier.ValueText;
                    }
                    PropertyDeclarationSyntax? xmodProp = null;
                    SequenceDeclarationSyntax? xmodSeq = null;
                    if (callee.Length == 0 && letDepth < 16)
                    {
                        var xparts = new List<string>();
                        if (CollectDottedParts(inv.Left, xparts) && xparts.Count >= 2)
                        {
                            callee = xparts[^1];
                            LookupModulePropSeq(xparts[^2], callee, out xmodProp, out xmodSeq);
                        }
                    }
                    if (xmodProp is not null)
                    {
                        PushAssertionArgs(xmodProp.PortList, inv.Arguments);
                        letDepth++;
                        var outN = LowerInlinedPropertySpec(xmodProp.PropertySpec, scope, parent, sm);
                        letDepth--;
                        PopAssertionArgs();
                        return outN;
                    }
                    if (xmodSeq is not null)
                    {
                        PushAssertionArgs(xmodSeq.PortList, inv.Arguments);
                        letDepth++;
                        var outN = LowerPropertyExpr(xmodSeq.SeqExpr, scope, parent, sm);
                        letDepth--;
                        PopAssertionArgs();
                        return outN;
                    }
                    if (callee.Length > 0 && letDepth < 16)
                    {
                        if (LookupPropDecl(pkgOpt, callee, scope) is { } pd)
                        {
                            PushAssertionArgs(pd.PortList, inv.Arguments);
                            letDepth++;
                            var outN = LowerInlinedPropertySpec(pd.PropertySpec, scope, parent, sm);
                            letDepth--;
                            PopAssertionArgs();
                            return outN;
                        }
                        if (LookupSeqDecl(pkgOpt, callee, scope) is { } sd)
                        {
                            PushAssertionArgs(sd.PortList, inv.Arguments);
                            letDepth++;
                            var outN = LowerPropertyExpr(sd.SeqExpr, scope, parent, sm);
                            letDepth--;
                            PopAssertionArgs();
                            return outN;
                        }
                    }
                    return LowerExpr(inv, scope, parent, sm);
                }
                case IdentifierNameSyntax id:
                {
                    string nm = id.Identifier.ValueText;
                    if (TryLookupLetArgPop(nm, out var subst, out var tail))
                    {
                        letDepth++;
                        var outN = LowerPropertyExpr(subst, scope, parent, sm);
                        letDepth--;
                        RestoreLetArgFrames(tail);
                        return outN;
                    }
                    if (scope.LookupDecl(nm) is { } decl)
                    {
                        if (decl.ObjectType == UhdmObjectType.PropertyDecl)
                        {
                            var pinst = db.Create(UhdmObjectType.PropertyInst);
                            pinst.Parent = parent;
                            SetLoc(pinst, expr, sm);
                            pinst.SetString("VpiName", nm);
                            pinst.SetRef("Property_decl", decl);
                            return pinst;
                        }
                        if (decl.ObjectType == UhdmObjectType.SequenceDecl)
                        {
                            var sinst = db.Create(UhdmObjectType.SequenceInst);
                            sinst.Parent = parent;
                            SetLoc(sinst, expr, sm);
                            sinst.SetString("VpiName", nm);
                            sinst.SetRef("Sequence_decl", decl);
                            return sinst;
                        }
                    }
                    if (letDepth < 16)
                    {
                        if (LookupPropDecl(null, nm, scope) is { } pd)
                        {
                            letDepth++;
                            var outN = LowerInlinedPropertySpec(pd.PropertySpec, scope, parent, sm);
                            letDepth--;
                            return outN;
                        }
                        if (LookupSeqDecl(null, nm, scope) is { } sd)
                        {
                            letDepth++;
                            var outN = LowerPropertyExpr(sd.SeqExpr, scope, parent, sm);
                            letDepth--;
                            return outN;
                        }
                    }
                    return LowerExpr(id, scope, parent, sm);
                }
                case ScopedNameSyntax { Left: IdentifierNameSyntax pkgS, Right: IdentifierNameSyntax symS } scProp when letDepth < 16:
                {
                    string pn = pkgS.Identifier.ValueText, sn = symS.Identifier.ValueText;
                    if (LookupPropDecl(pn, sn, scope) is { } pd)
                    {
                        letDepth++;
                        var outN = LowerInlinedPropertySpec(pd.PropertySpec, scope, parent, sm);
                        letDepth--;
                        return outN;
                    }
                    if (LookupSeqDecl(pn, sn, scope) is { } sd)
                    {
                        letDepth++;
                        var outN = LowerPropertyExpr(sd.SeqExpr, scope, parent, sm);
                        letDepth--;
                        return outN;
                    }
                    return LowerExpr(scProp, scope, parent, sm);
                }
                case MemberAccessExpressionSyntax xmae when letDepth < 16:
                {
                    var mparts = new List<string>();
                    if (CollectDottedParts(xmae, mparts) && mparts.Count >= 2)
                    {
                        LookupModulePropSeq(mparts[^2], mparts[^1], out var mp, out var ms);
                        if (mp is not null)
                        {
                            PushAssertionArgs(mp.PortList, null);
                            letDepth++;
                            var outN = LowerInlinedPropertySpec(mp.PropertySpec, scope, parent, sm);
                            letDepth--;
                            PopAssertionArgs();
                            return outN;
                        }
                        if (ms is not null)
                        {
                            PushAssertionArgs(ms.PortList, null);
                            letDepth++;
                            var outN = LowerPropertyExpr(ms.SeqExpr, scope, parent, sm);
                            letDepth--;
                            PopAssertionArgs();
                            return outN;
                        }
                    }
                    return LowerExpr(xmae, scope, parent, sm);
                }
                case ExpressionSyntax e:
                    return LowerExpr(e, scope, parent, sm);
                default:
                    return MakeSvaIntConst(1, 1, parent);
            }
        }

        private UhdmNode LowerExprAsStmt(ExpressionSyntax expr, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (expr is BinaryExpressionSyntax bin && bin.Kind is SyntaxKind.AssignmentExpression or SyntaxKind.NonblockingAssignmentExpression
                or SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression
                or SyntaxKind.MultiplyAssignmentExpression or SyntaxKind.DivideAssignmentExpression
                or SyntaxKind.ModAssignmentExpression or SyntaxKind.AndAssignmentExpression
                or SyntaxKind.OrAssignmentExpression or SyntaxKind.XorAssignmentExpression
                or SyntaxKind.LogicalLeftShiftAssignmentExpression or SyntaxKind.LogicalRightShiftAssignmentExpression
                or SyntaxKind.ArithmeticLeftShiftAssignmentExpression or SyntaxKind.ArithmeticRightShiftAssignmentExpression)
            {
                var asgn = db.Create(UhdmObjectType.Assignment);
                asgn.Parent = parent;
                SetLoc(asgn, expr, sm);
                asgn.SetBool("VpiBlocking", bin.Kind != SyntaxKind.NonblockingAssignmentExpression);
                var lhs = LowerExpr(bin.Left, scope, asgn, sm);
                var rhs = LowerExpr(bin.Right, scope, asgn, sm);
                long compOp = CompoundAssignOp(bin.Kind);
                if (compOp != 0)
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = asgn;
                    SetLoc(op, expr, sm);
                    op.SetInt("VpiOpType", compOp);
                    op.AddListRef("Operands", LowerExpr(bin.Left, scope, op, sm));
                    op.AddListRef("Operands", rhs);
                    rhs = op;
                }
                asgn.SetRef("Lhs", lhs);
                asgn.SetRef("Rhs", rhs);
                return asgn;
            }
            if (expr.Kind is SyntaxKind.PostincrementExpression or SyntaxKind.PostdecrementExpression
                or SyntaxKind.UnaryPreincrementExpression or SyntaxKind.UnaryPredecrementExpression)
            {
                var operand = expr is PostfixUnaryExpressionSyntax post ? post.Operand : ((PrefixUnaryExpressionSyntax)expr).Operand;
                bool isInc = expr.Kind is SyntaxKind.PostincrementExpression or SyntaxKind.UnaryPreincrementExpression;
                var asgn = db.Create(UhdmObjectType.Assignment);
                asgn.Parent = parent;
                SetLoc(asgn, expr, sm);
                asgn.SetBool("VpiBlocking", true);
                asgn.SetRef("Lhs", LowerExpr(operand, scope, asgn, sm));
                var op = db.Create(UhdmObjectType.Operation);
                op.Parent = asgn;
                op.SetInt("VpiOpType", isInc ? UhdmVpi.VpiAddOp : UhdmVpi.VpiSubOp);
                op.AddListRef("Operands", LowerExpr(operand, scope, op, sm));
                op.AddListRef("Operands", MakeUIntConst(1));
                asgn.SetRef("Rhs", op);
                return asgn;
            }
            if (expr is InvocationExpressionSyntax inv)
            {
                string fn = inv.Left switch
                {
                    SystemNameSyntax sn => sn.SystemIdentifier.ValueText,
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    ScopedNameSyntax sc => ExtractNameText(sc),
                    _ => string.Empty,
                };
                if (fn.Length > 0)
                {
                    bool isSys = fn.StartsWith('$');
                    var call = db.Create(isSys ? UhdmObjectType.SysTaskCall : UhdmObjectType.TaskCall);
                    call.Parent = parent;
                    SetLoc(call, inv, sm);
                    call.SetString("VpiName", fn);
                    if (!isSys && scope.LookupDecl(fn) is { } td)
                        call.SetRef("Task", td);
                    if (inv.Arguments is not null)
                    {
                        foreach (var a in inv.Arguments.Parameters.Nodes)
                        {
                            ExpressionSyntax? e = a switch
                            {
                                OrderedArgumentSyntax oa => UnwrapPropExpr(oa.Expr),
                                NamedArgumentSyntax na => UnwrapPropExpr(na.Expr),
                                _ => null,
                            };
                            if (e is not null)
                                call.AddListRef("Tf_call_args", LowerExpr(e, scope, call, sm));
                        }
                    }
                    return call;
                }
            }
            var nullStmt = db.Create(UhdmObjectType.NullStmt);
            nullStmt.Parent = parent;
            SetLoc(nullStmt, expr, sm);
            return nullStmt;
        }

        private static long CompoundAssignOp(SyntaxKind k) => k switch
        {
            SyntaxKind.AddAssignmentExpression => UhdmVpi.VpiAddOp,
            SyntaxKind.SubtractAssignmentExpression => UhdmVpi.VpiSubOp,
            SyntaxKind.MultiplyAssignmentExpression => UhdmVpi.VpiMultOp,
            SyntaxKind.DivideAssignmentExpression => UhdmVpi.VpiDivOp,
            SyntaxKind.ModAssignmentExpression => UhdmVpi.VpiModOp,
            SyntaxKind.AndAssignmentExpression => UhdmVpi.VpiBitAndOp,
            SyntaxKind.OrAssignmentExpression => UhdmVpi.VpiBitOrOp,
            SyntaxKind.XorAssignmentExpression => UhdmVpi.VpiBitXorOp,
            SyntaxKind.LogicalLeftShiftAssignmentExpression => UhdmVpi.VpiLShiftOp,
            SyntaxKind.LogicalRightShiftAssignmentExpression => UhdmVpi.VpiRShiftOp,
            SyntaxKind.ArithmeticLeftShiftAssignmentExpression => UhdmVpi.VpiArithLShiftOp,
            SyntaxKind.ArithmeticRightShiftAssignmentExpression => UhdmVpi.VpiArithRShiftOp,
            _ => 0,
        };

        private UhdmNode EnsureGlobalClock(ScopeContext scope, SyntaxNode locSyn, SourceManager sm)
        {
            var modScope = scope;
            while (modScope.Parent is not null &&
                   (modScope.ScopeNode is null || modScope.ScopeNode.ObjectType != UhdmObjectType.ModuleInst))
            {
                modScope = modScope.Parent;
            }
            const string gclkName = "__vf_gbl_clk";
            if (modScope.Decls.TryGetValue(gclkName, out var existing))
                return existing;

            var owner = modScope.ScopeNode!;
            var ti = ResolveDataType(null, modScope, owner, sm);
            var gclk = EmitSignalDecl(modScope, owner, gclkName, ti, isNet: false, null, isPort: false, sm);
            SetLoc(gclk, locSyn, sm);
            var attr = db.Create(UhdmObjectType.Attribute);
            attr.Parent = gclk;
            SetLoc(attr, locSyn, sm);
            attr.SetString("VpiName", "gclk");
            gclk.AddListRef("Attributes", attr);
            if (owner.GetBool(UhdmVpi.VpiTopModule))
            {
                long nextIdx = owner.Many(UhdmVpi.VpiPort).Count;
                var port = CreatePort(owner, gclkName, UhdmVpi.VpiInput, gclk, ti, nextIdx, locSyn, sm);
                var pattr = db.Create(UhdmObjectType.Attribute);
                pattr.Parent = port;
                SetLoc(pattr, locSyn, sm);
                pattr.SetString("VpiName", "gclk");
                port.AddListRef("Attributes", pattr);
            }
            return gclk;
        }

        private UhdmNode? LowerEventExpr(EventExpressionSyntax? ev, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (ev is null) return null;
            switch (ev)
            {
                case ParenthesizedEventExpressionSyntax pev:
                    return LowerEventExpr(pev.Expr, scope, parent, sm);
                case SignalEventExpressionSyntax se:
                    if (se.Expr is SystemNameSyntax sn && sn.SystemIdentifier.ValueText == "$global_clock")
                    {
                        var gclk = EnsureGlobalClock(scope, sn, sm);
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, se, sm);
                        op.SetInt("VpiOpType", se.Edge.Kind == TokenKind.NegEdgeKeyword ? UhdmVpi.VpiNegedgeOp : UhdmVpi.VpiPosedgeOp);
                        var r = MakeRefObj("__vf_gbl_clk", gclk, op);
                        SetLoc(r, sn, sm);
                        op.AddListRef("Operands", r);
                        return op;
                    }
                    if (se.Edge.Kind is TokenKind.PosEdgeKeyword or TokenKind.NegEdgeKeyword)
                    {
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, se, sm);
                        op.SetInt("VpiOpType", se.Edge.Kind == TokenKind.PosEdgeKeyword ? UhdmVpi.VpiPosedgeOp : UhdmVpi.VpiNegedgeOp);
                        op.AddListRef("Operands", LowerExpr(se.Expr, scope, op, sm));
                        return op;
                    }
                    if (se.Edge.Kind == TokenKind.EdgeKeyword)
                    {
                        var orOp = db.Create(UhdmObjectType.Operation);
                        orOp.Parent = parent;
                        SetLoc(orOp, se, sm);
                        orOp.SetInt("VpiOpType", UhdmVpi.VpiEventOrOp);
                        foreach (int ot in new[] { UhdmVpi.VpiPosedgeOp, UhdmVpi.VpiNegedgeOp })
                        {
                            var subOp = db.Create(UhdmObjectType.Operation);
                            subOp.Parent = orOp;
                            SetLoc(subOp, se, sm);
                            subOp.SetInt("VpiOpType", ot);
                            subOp.AddListRef("Operands", LowerExpr(se.Expr, scope, subOp, sm));
                            orOp.AddListRef("Operands", subOp);
                        }
                        return orOp;
                    }
                    return LowerExpr(se.Expr, scope, parent, sm);
                case BinaryEventExpressionSyntax be:
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, be, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiEventOrOp);
                    if (LowerEventExpr(be.Left, scope, op, sm) is { } l) op.AddListRef("Operands", l);
                    if (LowerEventExpr(be.Right, scope, op, sm) is { } r) op.AddListRef("Operands", r);
                    return op;
                }
                default:
                    return null;
            }
        }

        private UhdmNode MakeWideOrIntConst(in ConstBits wb, SyntaxNode locSyn, UhdmNode parent, SourceManager sm)
        {
            UhdmNode c;
            if (wb.Width != 32 || !wb.IsSigned)
            {
                c = MakeBitsConst(in wb);
            }
            else
            {
                c = MakeUIntConst(wb.ToI64(), 32, true);
                c.SetRef("Typespec", GetSignedConstTs());
            }
            c.Parent = parent;
            SetLoc(c, locSyn, sm);
            return c;
        }

        private UhdmNode LowerExpr(ExpressionSyntax? expr, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (expr is null) return MakeUIntConst(0);
            switch (expr)
            {
                case ParenthesizedExpressionSyntax pe:
                    return LowerExpr(pe.Expression, scope, parent, sm);
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.IntegerLiteralExpression:
                {
                    long v = lit.Literal.IntValue?.AsUInt64() is ulong u ? unchecked((long)u) : ParseIntText(lit.Literal.RawText) ?? 0;
                    var c = MakeUIntConst(v, 32, true);
                    c.SetRef("Typespec", GetSignedConstTs());
                    c.Parent = parent;
                    SetLoc(c, lit, sm);
                    return c;
                }
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.UnbasedUnsizedLiteralExpression:
                {
                    var c = db.Create(UhdmObjectType.Constant);
                    c.Parent = parent;
                    SetLoc(c, lit, sm);
                    c.SetInt("VpiSize", -1);
                    c.SetInt("VpiConstType", UhdmVpi.VpiBinaryConst);
                    char bit = lit.Literal.RawText.Length >= 2 ? char.ToLowerInvariant(lit.Literal.RawText[1]) : '0';
                    c.SetString("VpiValue", "BIN:" + bit);
                    c.SetString("VpiDecompile", lit.Literal.RawText);
                    return c;
                }
                case LiteralExpressionSyntax lit when lit.Kind == SyntaxKind.StringLiteralExpression:
                {
                    var c = db.Create(UhdmObjectType.Constant);
                    c.Parent = parent;
                    SetLoc(c, lit, sm);
                    c.SetInt("VpiConstType", UhdmVpi.VpiStringConst);
                    c.SetString("VpiValue", "STRING:" + lit.Literal.ValueText);
                    c.SetString("VpiDecompile", lit.Literal.RawText);
                    return c;
                }
                case IntegerVectorExpressionSyntax vec:
                    return LowerVectorLiteral(vec, parent, sm);
                case IdentifierNameSyntax id:
                {
                    string name = id.Identifier.ValueText;
                    if (TryLookupLetArgPop(name, out var subst, out var tail))
                    {
                        letDepth++;
                        var outN = subst is ExpressionSyntax se ? LowerExpr(se, scope, parent, sm) : LowerPropertyExpr(subst, scope, parent, sm);
                        letDepth--;
                        RestoreLetArgFrames(tail);
                        return outN;
                    }
                    if (scope.LookupDecl(name) is { } actual)
                    {
                        var rDecl = MakeRefObj(name, actual, parent);
                        SetLoc(rDecl, id, sm);
                        return rDecl;
                    }
                    if (letDepth < 16 && LookupLetDecl(null, name, scope) is { } ld)
                    {
                        letDepth++;
                        var outN = LowerExpr(ld.Expr, scope, parent, sm);
                        letDepth--;
                        return outN;
                    }
                    if (scope.LookupEnum(name) is EnumConstInfo ec)
                    {
                        var eb = ConstBits.FromI64(ec.Value, (uint)Math.Max(1L, ec.Width), ec.IsSigned);
                        return MakeWideOrIntConst(in eb, id, parent, sm);
                    }
                    if (scope.TryLookupWideParam(name, out var wb))
                        return MakeWideOrIntConst(in wb, id, parent, sm);
                    if (scope.LookupParam(name) is long pv)
                        return MakeWideOrIntConst(ConstBits.FromI64(pv, 32, true), id, parent, sm);
                    if (scope.LookupStringParam(name) is string sv)
                    {
                        var cs = db.Create(UhdmObjectType.Constant);
                        cs.Parent = parent;
                        SetLoc(cs, id, sm);
                        cs.SetInt("VpiConstType", UhdmVpi.VpiStringConst);
                        cs.SetString("VpiValue", "STRING:" + sv);
                        cs.SetString("VpiDecompile", sv);
                        cs.SetInt("VpiSize", sv.Length * 8);
                        return cs;
                    }
                    var r = MakeRefObj(name, null, parent);
                    SetLoc(r, id, sm);
                    return r;
                }
                case IdentifierSelectNameSyntax isn:
                {
                    string baseName = isn.Identifier.ValueText;
                    if (TryLookupLetArgPop(baseName, out var subst, out var tail))
                    {
                        letDepth++;
                        var baseNode = subst is ExpressionSyntax se ? LowerExpr(se, scope, parent, sm) : LowerPropertyExpr(subst, scope, parent, sm);
                        letDepth--;
                        RestoreLetArgFrames(tail);
                        string bname = string.Empty;
                        UhdmNode bactual = baseNode;
                        if (baseNode.ObjectType == UhdmObjectType.RefObj)
                        {
                            bname = baseNode.Name;
                            bactual = baseNode.GetFieldRef("Actual_group") ?? baseNode;
                        }
                        return LowerSelectorsOnDecl(bname, bactual, isn.Selectors.Items, isn, scope, parent, sm);
                    }
                    var declNode = scope.LookupDecl(baseName);
                    return LowerSelectorsOnDecl(baseName, declNode, isn.Selectors.Items, isn, scope, parent, sm);
                }
                case ScopedNameSyntax sc:
                {
                    if (sc.Separator.Kind == TokenKind.Dot)
                    {
                        var parts = new List<string>();
                        if (CollectDottedParts(sc, parts) && parts.Count >= 2)
                        {
                            string dotted = string.Join('.', parts);
                            if (scope.TryLookupWideParam(dotted, out var wbDot))
                                return MakeWideOrIntConst(in wbDot, sc, parent, sm);
                            return BuildHierPath(parts, sc, scope, parent, sm);
                        }
                    }
                    if (EvalConstBits(sc, scope, null, 0) is ConstBits wbSc)
                        return MakeWideOrIntConst(in wbSc, sc, parent, sm);
                    if (sc.Left is IdentifierNameSyntax p && sc.Right is IdentifierSelectNameSyntax isn)
                    {
                        string pn = p.Identifier.ValueText, snm = isn.Identifier.ValueText;
                        EnsurePackageElaborated(pn);
                        if (pkgWideParams.TryGetValue(pn, out var wm) && wm.TryGetValue(snm, out var wb) &&
                            pkgParamPackedDims.TryGetValue(pn, out var pdm) && pdm.TryGetValue(snm, out var pdims) &&
                            BuildPackedParamMux(wb, pdims, isn.Selectors.Items, sc, scope, parent, sm) is { } mux)
                            return mux;
                        if (pkgConstArrays.TryGetValue(pn, out var cam) && cam.TryGetValue(snm, out var carr) &&
                            TryLowerConstArraySelect(carr, isn.Selectors.Items, sc, scope, parent, sm) is { } lutNode)
                            return lutNode;
                    }
                    if (EvalConst(sc, scope) is long cv)
                    {
                        var c = MakeUIntConst(cv, 32, true);
                        c.SetRef("Typespec", GetSignedConstTs());
                        c.Parent = parent;
                        SetLoc(c, sc, sm);
                        return c;
                    }
                    var r = MakeRefObj(ExtractNameText(sc), null, parent);
                    SetLoc(r, sc, sm);
                    return r;
                }
                case ElementSelectExpressionSyntax ese:
                {
                    var sels = new List<ElementSelectSyntax>();
                    ExpressionSyntax? cur = ese;
                    while (cur is ElementSelectExpressionSyntax e)
                    {
                        sels.Add(e.Select);
                        cur = e.Left;
                    }
                    sels.Reverse();
                    string baseName = string.Empty;
                    UhdmNode? baseActual = null;
                    if (cur is IdentifierNameSyntax id)
                    {
                        string nm = id.Identifier.ValueText;
                        if (TryLookupLetArgPop(nm, out var subst, out var tail))
                        {
                            letDepth++;
                            var baseNode = subst is ExpressionSyntax se ? LowerExpr(se, scope, parent, sm) : LowerPropertyExpr(subst, scope, parent, sm);
                            letDepth--;
                            RestoreLetArgFrames(tail);
                            if (baseNode.ObjectType == UhdmObjectType.RefObj)
                            {
                                baseName = baseNode.Name;
                                baseActual = baseNode.GetFieldRef("Actual_group") ?? baseNode;
                            }
                            else
                            {
                                baseActual = baseNode;
                            }
                        }
                        else
                        {
                            baseName = nm;
                            baseActual = scope.LookupDecl(nm);
                        }
                    }
                    else if (cur is ScopedNameSyntax)
                    {
                        if (TryEvalSelectChainBits(string.Empty, cur, CollectionsMarshal.AsSpan(sels), scope, null, 0, out var folded))
                        {
                            var c = MakeBitsConst(in folded);
                            c.Parent = parent;
                            SetLoc(c, ese, sm);
                            return c;
                        }
                        if (TryLowerScopedPackedParamMux(cur, sels, ese, scope, parent, sm) is { } mux)
                            return mux;
                        baseActual = LowerExpr(cur, scope, parent, sm);
                    }
                    else
                    {
                        baseActual = LowerExpr(cur, scope, parent, sm);
                    }
                    var basePdims = baseName.Length == 0 ? ResolveExprPackedDims(cur, scope) : null;
                    return LowerSelectorsOnDecl(baseName, baseActual, sels, ese, scope, parent, sm, basePdims);
                }
                case MemberAccessExpressionSyntax mae:
                {
                    var parts = new List<string>();
                    if (CollectDottedPartsEval(mae, scope, parts) && parts.Count >= 2)
                    {
                        string dotted = string.Join('.', parts);
                        if (scope.TryLookupWideParam(dotted, out var wbDot))
                            return MakeWideOrIntConst(in wbDot, mae, parent, sm);
                        if (scope.LookupDecl(dotted) is { } declId)
                        {
                            var r = MakeRefObj(dotted, declId, parent);
                            SetLoc(r, mae, sm);
                            return r;
                        }
                        return BuildHierPath(parts, mae, scope, parent, sm);
                    }
                    string fieldName = mae.Name.ValueText;
                    if (ResolveExprStructTypespec(mae.Left, scope) is { } tsNode &&
                        FindStructMemberRange(tsNode, fieldName) is (uint hi, uint lo, _))
                    {
                        var ps = db.Create(UhdmObjectType.PartSelect);
                        ps.Parent = parent;
                        SetLoc(ps, mae, sm);
                        var baseNode = LowerExpr(mae.Left, scope, ps, sm);
                        var lr = MakeUIntConst(hi, 32, true);
                        var rr = MakeUIntConst(lo, 32, true);
                        lr.Parent = ps;
                        rr.Parent = ps;
                        ps.SetRef("Actual_group", baseNode);
                        ps.SetRef("Left_range", lr);
                        ps.SetRef("Right_range", rr);
                        ps.SetInt("VpiSize", (long)(hi - lo + 1));
                        return ps;
                    }
                    var ro = MakeRefObj(fieldName, null, parent);
                    SetLoc(ro, mae, sm);
                    return ro;
                }
                case ConcatenationExpressionSyntax ce:
                    return LowerConcatList(ce.Expressions, ce, scope, parent, sm);
                case MultipleConcatenationExpressionSyntax mce:
                {
                    var repConst = EvalConst(mce.Expression, scope);
                    if (repConst is <= 0 || IsEmptyConcat(mce.Concatenation, scope))
                    {
                        var z = MakeUIntConst(0, 0, false);
                        z.Parent = parent;
                        SetLoc(z, mce, sm);
                        return z;
                    }
                    if (repConst == 1)
                        return LowerConcatList(mce.Concatenation.Expressions, mce.Concatenation, scope, parent, sm);
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, mce, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiMultiConcatOp);
                    var cnt = repConst is long rc ? MakeUIntConst(rc) : LowerExpr(mce.Expression, scope, op, sm);
                    cnt.Parent = op;
                    op.AddListRef("Operands", cnt);
                    op.AddListRef("Operands", LowerConcatList(mce.Concatenation.Expressions, mce.Concatenation, scope, op, sm));
                    return op;
                }
                case ConditionalExpressionSyntax ce:
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, ce, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiConditionOp);
                    if (ce.Predicate.Conditions.FirstNode is { } c0)
                        op.AddListRef("Operands", LowerExpr(c0.Expr, scope, op, sm));
                    op.AddListRef("Operands", LowerExpr(ce.Left, scope, op, sm));
                    op.AddListRef("Operands", LowerExpr(ce.Right, scope, op, sm));
                    return op;
                }
                case SystemNameSyntax sn:
                {
                    var call = db.Create(UhdmObjectType.SysFuncCall);
                    call.Parent = parent;
                    SetLoc(call, sn, sm);
                    call.SetString("VpiName", sn.SystemIdentifier.ValueText);
                    return call;
                }
                case InvocationExpressionSyntax inv:
                {
                    if (letDepth < 16)
                    {
                        string? letPkg = null;
                        string letName = string.Empty;
                        if (inv.Left is IdentifierNameSyntax lid) letName = lid.Identifier.ValueText;
                        else if (inv.Left is ScopedNameSyntax { Left: IdentifierNameSyntax lp, Right: IdentifierNameSyntax ls })
                        {
                            letPkg = lp.Identifier.ValueText;
                            letName = ls.Identifier.ValueText;
                        }
                        if (letName.Length > 0 && LookupLetDecl(letPkg, letName, scope) is { } ld)
                        {
                            PushAssertionArgs(ld.PortList, inv.Arguments);
                            letDepth++;
                            var outN = LowerExpr(ld.Expr, scope, parent, sm);
                            letDepth--;
                            PopAssertionArgs();
                            return outN;
                        }
                    }
                    if (TryFoldConstCall(inv, scope, null, 0) is ConstBits bv)
                    {
                        var c = MakeBitsConst(bv);
                        c.Parent = parent;
                        SetLoc(c, inv, sm);
                        return c;
                    }
                    if (EvalConstBits(inv, scope, null, 0) is ConstBits wb)
                    {
                        var c = MakeBitsConst(wb);
                        c.Parent = parent;
                        SetLoc(c, inv, sm);
                        return c;
                    }
                    if (EvalConst(inv, scope) is long cv)
                    {
                        var c = MakeUIntConst(cv, 32, cv < 0);
                        c.Parent = parent;
                        SetLoc(c, inv, sm);
                        return c;
                    }
                    string fn = inv.Left switch
                    {
                        SystemNameSyntax sn => sn.SystemIdentifier.ValueText,
                        IdentifierNameSyntax id => id.Identifier.ValueText,
                        ScopedNameSyntax scFn => ExtractNameText(scFn),
                        _ => string.Empty,
                    };
                    bool isSys = fn.StartsWith('$');
                    var call = db.Create(isSys ? UhdmObjectType.SysFuncCall : UhdmObjectType.FuncCall);
                    call.Parent = parent;
                    SetLoc(call, inv, sm);
                    call.SetString("VpiName", fn);
                    if (!isSys)
                    {
                        if (inv.Left is ScopedNameSyntax { Left: IdentifierNameSyntax fp, Right: IdentifierNameSyntax fs })
                        {
                            string pn = fp.Identifier.ValueText, snm = fs.Identifier.ValueText;
                            EnsurePackageElaborated(pn);
                            if (pkgFunctions.TryGetValue(pn, out var fm) && fm.TryGetValue(snm, out var ptf))
                                call.SetRef("Function", ptf);
                        }
                        else if (scope.LookupFunction(fn) is { } targetFn)
                        {
                            call.SetRef("Function", targetFn);
                        }
                    }
                    if (inv.Arguments is not null)
                    {
                        foreach (var a in inv.Arguments.Parameters.Nodes)
                        {
                            ExpressionSyntax? inner = a switch
                            {
                                OrderedArgumentSyntax oa => UnwrapPropExpr(oa.Expr),
                                NamedArgumentSyntax na => UnwrapPropExpr(na.Expr),
                                _ => null,
                            };
                            if (inner is not null) call.AddListRef("Tf_call_args", LowerExpr(inner, scope, call, sm));
                        }
                    }
                    return call;
                }
                case CastExpressionSyntax ce:
                {
                    if (EvalConstBits(ce, scope, null, 0) is ConstBits wb)
                    {
                        var c = MakeBitsConst(in wb);
                        c.Parent = parent;
                        SetLoc(c, ce, sm);
                        return c;
                    }
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, ce, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiCastOp);
                    op.AddListRef("Operands", LowerExpr(ce.Right.Expression, scope, op, sm));
                    if (EvalConst(ce.Left, scope) is long w && w > 0)
                    {
                        op.SetInt("VpiSize", w);
                    }
                    else if (TryResolveTypeExpr(ce.Left, scope, op, sm) is TypeInfo ti)
                    {
                        if (ti.Width > 0) op.SetInt("VpiSize", ti.Width);
                        if (ti.Typespec is not null) op.SetRef("Typespec", ti.Typespec);
                    }
                    return op;
                }
                case SignedCastExpressionSyntax sce:
                {
                    if (EvalConstBits(sce, scope, null, 0) is ConstBits wb)
                    {
                        var c = MakeBitsConst(in wb);
                        c.Parent = parent;
                        SetLoc(c, sce, sm);
                        return c;
                    }
                    bool isSigned = sce.Signing.Kind == TokenKind.SignedKeyword;
                    var ts = isSigned ? GetSignedConstTs() : GetUnsignedConstTs();
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, sce, sm);
                    op.SetInt("VpiOpType", UhdmVpi.VpiCastOp);
                    op.SetInt("VpiSize", -1);
                    op.SetRef("Typespec", ts);
                    op.AddListRef("Operands", LowerExpr(sce.Inner.Expression, scope, op, sm));
                    return op;
                }
                case InsideExpressionSyntax ie:
                {
                    UhdmNode? acc = null;
                    if (ie.Ranges is not null)
                    {
                        foreach (var item in ie.Ranges.ValueRanges.Nodes)
                        {
                            UhdmNode term;
                            if (item is ValueRangeExpressionSyntax vre)
                            {
                                var ge = db.Create(UhdmObjectType.Operation);
                                ge.SetInt("VpiOpType", UhdmVpi.VpiGeOp);
                                ge.AddListRef("Operands", LowerExpr(ie.Expr, scope, ge, sm));
                                ge.AddListRef("Operands", LowerExpr(vre.Left, scope, ge, sm));
                                var le = db.Create(UhdmObjectType.Operation);
                                le.SetInt("VpiOpType", UhdmVpi.VpiLeOp);
                                le.AddListRef("Operands", LowerExpr(ie.Expr, scope, le, sm));
                                le.AddListRef("Operands", LowerExpr(vre.Right, scope, le, sm));
                                term = db.Create(UhdmObjectType.Operation);
                                term.SetInt("VpiOpType", UhdmVpi.VpiLogAndOp);
                                ge.Parent = term;
                                le.Parent = term;
                                term.AddListRef("Operands", ge);
                                term.AddListRef("Operands", le);
                            }
                            else
                            {
                                term = db.Create(UhdmObjectType.Operation);
                                term.SetInt("VpiOpType", UhdmVpi.VpiWildEqOp);
                                term.AddListRef("Operands", LowerExpr(ie.Expr, scope, term, sm));
                                term.AddListRef("Operands", LowerExpr(item, scope, term, sm));
                            }
                            if (acc is null)
                            {
                                acc = term;
                            }
                            else
                            {
                                var orOp = db.Create(UhdmObjectType.Operation);
                                orOp.SetInt("VpiOpType", UhdmVpi.VpiLogOrOp);
                                acc.Parent = orOp;
                                term.Parent = orOp;
                                orOp.AddListRef("Operands", acc);
                                orOp.AddListRef("Operands", term);
                                acc = orOp;
                            }
                        }
                    }
                    acc ??= MakeUIntConst(0, 1, false);
                    acc.Parent = parent;
                    SetLoc(acc, ie, sm);
                    return acc;
                }
                case AssignmentPatternExpressionSyntax ape:
                {
                    if (ape.Pattern is SimpleAssignmentPatternSyntax sp)
                        return LowerConcatList(sp.Items, ape, scope, parent, sm);
                    if (ape.Pattern is ReplicatedAssignmentPatternSyntax rp)
                    {
                        var cntV = EvalConst(rp.CountExpr, scope);
                        if (cntV is <= 0)
                        {
                            var z = MakeUIntConst(0, 0, false);
                            z.Parent = parent;
                            SetLoc(z, ape, sm);
                            return z;
                        }
                        if (cntV == 1) return LowerConcatList(rp.Items, ape, scope, parent, sm);
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, ape, sm);
                        op.SetInt("VpiOpType", UhdmVpi.VpiMultiConcatOp);
                        var cnt = cntV is long rc ? MakeUIntConst(rc) : LowerExpr(rp.CountExpr, scope, op, sm);
                        cnt.Parent = op;
                        op.AddListRef("Operands", cnt);
                        op.AddListRef("Operands", LowerConcatList(rp.Items, ape, scope, op, sm));
                        return op;
                    }
                    if (ape.Pattern is StructuredAssignmentPatternSyntax stp)
                    {
                        ExpressionSyntax? defExpr = null;
                        var named = new List<(string Key, ExpressionSyntax Expr)>();
                        foreach (var item in stp.Items.Nodes)
                        {
                            if (item.Key is IdentifierNameSyntax kid)
                                named.Add((kid.Identifier.ValueText, item.Expr));
                            else
                                defExpr = item.Expr;
                        }
                        if (named.Count == 0 && defExpr is not null)
                            return LowerExpr(defExpr, scope, parent, sm);
                        var ordered = new List<ExpressionSyntax>();
                        if (ape.Type is not null)
                        {
                            var ti = ResolveDataType(ape.Type, scope, parent, sm);
                            if (ti.Typespec?.ObjectType == UhdmObjectType.StructTypespec)
                            {
                                foreach (var mem in ti.Typespec.GetFieldList("Members"))
                                {
                                    ExpressionSyntax? chosen = defExpr;
                                    foreach (var (k, e) in named)
                                    {
                                        if (k == mem.Name) { chosen = e; break; }
                                    }
                                    if (chosen is not null) ordered.Add(chosen);
                                }
                            }
                        }
                        if (ordered.Count == 0)
                            foreach (var (_, e) in named) ordered.Add(e);
                        if (ordered.Count == 1) return LowerExpr(ordered[0], scope, parent, sm);
                        var op = db.Create(UhdmObjectType.Operation);
                        op.Parent = parent;
                        SetLoc(op, ape, sm);
                        op.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
                        foreach (var e in ordered) op.AddListRef("Operands", LowerExpr(e, scope, op, sm));
                        return op;
                    }
                    return MakeUIntConst(0);
                }
                case StreamingConcatenationExpressionSyntax stc:
                {
                    bool isReverse = stc.OperatorToken.RawText == "<<";
                    var items = new List<ExpressionSyntax>();
                    foreach (var se in stc.Expressions.Nodes)
                        if (se.Expression is not null) items.Add(se.Expression);
                    if (items.Count == 0) return MakeUIntConst(0, 0, false);
                    if (isReverse && items.Count == 1)
                    {
                        long sliceW = 1;
                        if (stc.SliceSize is not null)
                        {
                            if (EvalConst(stc.SliceSize, scope) is long sv && sv > 0) sliceW = sv;
                            else if (EvalBitsOfExpr(stc.SliceSize, scope) is long bw && bw > 0) sliceW = bw;
                        }
                        if (EvalBitsOfExpr(items[0], scope) is long totalW &&
                            totalW > sliceW && totalW % sliceW == 0 && totalW / sliceW <= 64)
                        {
                            long nSlices = totalW / sliceW;
                            var op = db.Create(UhdmObjectType.Operation);
                            op.Parent = parent;
                            SetLoc(op, stc, sm);
                            op.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
                            string bname = items[0] is IdentifierNameSyntax id0 ? id0.Identifier.ValueText : string.Empty;
                            var bactual = bname.Length > 0 ? scope.LookupDecl(bname) : null;
                            for (long s = 0; s < nSlices; s++)
                            {
                                long lo = s * sliceW;
                                long hi = lo + sliceW - 1;
                                var ps = db.Create(UhdmObjectType.PartSelect);
                                ps.Parent = op;
                                SetLoc(ps, stc, sm);
                                ps.SetString("VpiName", bname);
                                ps.SetRef("Actual_group", bactual ?? LowerExpr(items[0], scope, ps, sm));
                                ps.SetBool("VpiConstantSelect", true);
                                var lc = MakeUIntConst(hi); lc.Parent = ps;
                                var rc = MakeUIntConst(lo); rc.Parent = ps;
                                ps.SetRef("Left_range", lc);
                                ps.SetRef("Right_range", rc);
                                op.AddListRef("Operands", ps);
                            }
                            return op;
                        }
                    }
                    if (items.Count == 1) return LowerExpr(items[0], scope, parent, sm);
                    var catOp = db.Create(UhdmObjectType.Operation);
                    catOp.Parent = parent;
                    SetLoc(catOp, stc, sm);
                    catOp.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
                    foreach (var e in items) catOp.AddListRef("Operands", LowerExpr(e, scope, catOp, sm));
                    return catOp;
                }
                case PrefixUnaryExpressionSyntax u when UnaryVpiOp(u.Kind) is long uop and not 0:
                {
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, u, sm);
                    op.SetInt("VpiOpType", uop);
                    op.AddListRef("Operands", LowerExpr(u.Operand, scope, op, sm));
                    return op;
                }
                case BinaryExpressionSyntax b when BinaryVpiOp(b.Kind) is long bop and not 0:
                {
                    if (b.Kind == SyntaxKind.PowerExpression)
                    {
                        if (EvalConst(b, scope) is long pcv)
                        {
                            var c = MakeUIntConst(pcv, 32, pcv < 0);
                            c.Parent = parent;
                            SetLoc(c, b, sm);
                            return c;
                        }
                        if (EvalConst(b.Left, scope) == 2)
                        {
                            var sh = db.Create(UhdmObjectType.Operation);
                            sh.Parent = parent;
                            SetLoc(sh, b, sm);
                            sh.SetInt("VpiOpType", UhdmVpi.VpiLShiftOp);
                            var one = MakeUIntConst(1, 32, false);
                            one.Parent = sh;
                            sh.AddListRef("Operands", one);
                            sh.AddListRef("Operands", LowerExpr(b.Right, scope, sh, sm));
                            return sh;
                        }
                    }
                    if (b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.InequalityExpression
                        or SyntaxKind.CaseEqualityExpression or SyntaxKind.CaseInequalityExpression)
                    {
                        if (EvalConstString(b.Left, scope) is string ls && EvalConstString(b.Right, scope) is string rs)
                        {
                            bool isEq = b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.CaseEqualityExpression;
                            var c = MakeUIntConst((ls == rs) == isEq ? 1 : 0, 1, false);
                            c.Parent = parent;
                            SetLoc(c, b, sm);
                            return c;
                        }
                    }
                    var op = db.Create(UhdmObjectType.Operation);
                    op.Parent = parent;
                    SetLoc(op, b, sm);
                    op.SetInt("VpiOpType", bop);
                    op.AddListRef("Operands", LowerExpr(b.Left, scope, op, sm));
                    op.AddListRef("Operands", LowerExpr(b.Right, scope, op, sm));
                    return op;
                }
                default:
                    return MakeUIntConst(0);
            }
        }

        private bool IsZeroWidthExpr(ExpressionSyntax? expr, ScopeContext scope)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            if (expr is null) return true;
            if (expr is MultipleConcatenationExpressionSyntax mce)
            {
                if (EvalConst(mce.Expression, scope) is <= 0) return true;
                return IsEmptyConcat(mce.Concatenation, scope);
            }
            if (expr is ConcatenationExpressionSyntax ce) return IsEmptyConcat(ce, scope);
            return false;
        }

        private bool IsEmptyConcat(ConcatenationExpressionSyntax? ce, ScopeContext scope)
        {
            if (ce is null) return true;
            foreach (var e in ce.Expressions.Nodes)
                if (!IsZeroWidthExpr(e, scope)) return false;
            return true;
        }

        private void CollectConcatOperands(SeparatedSyntaxList<ExpressionSyntax> exprs, ScopeContext scope,
            List<ExpressionSyntax> active)
        {
            foreach (var e in exprs.Nodes)
            {
                if (IsZeroWidthExpr(e, scope)) continue;
                if (e is ConcatenationExpressionSyntax innerCe)
                    CollectConcatOperands(innerCe.Expressions, scope, active);
                else
                    active.Add(e);
            }
        }

        private UhdmNode LowerConcatList(SeparatedSyntaxList<ExpressionSyntax> exprs, SyntaxNode locSyn,
            ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var active = new List<ExpressionSyntax>();
            CollectConcatOperands(exprs, scope, active);
            if (active.Count == 0)
            {
                var z = MakeUIntConst(0, 0, false);
                z.Parent = parent;
                SetLoc(z, locSyn, sm);
                return z;
            }
            if (active.Count == 1)
                return LowerExpr(active[0], scope, parent, sm);
            var op = db.Create(UhdmObjectType.Operation);
            op.Parent = parent;
            SetLoc(op, locSyn, sm);
            op.SetInt("VpiOpType", UhdmVpi.VpiConcatOp);
            foreach (var e in active) op.AddListRef("Operands", LowerExpr(e, scope, op, sm));
            return op;
        }

        private UhdmNode LowerFlattenedArrayIndex(ArrayDimInfo adi, IReadOnlyList<ElementSelectSyntax> sels,
            ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            bool allConst = true;
            long flatConst = 0;
            for (int i = 0; i < adi.Dims.Length; i++)
            {
                var bs = (BitSelectSyntax)sels[i].Selector!;
                if (EvalConst(bs.Expr, scope) is not long iv) { allConst = false; break; }
                flatConst += (iv - adi.Dims[i].Low) * adi.Dims[i].Stride;
            }
            if (allConst)
            {
                var c = MakeUIntConst(flatConst);
                c.Parent = parent;
                return c;
            }

            UhdmNode? acc = null;
            for (int i = 0; i < adi.Dims.Length; i++)
            {
                var bs = (BitSelectSyntax)sels[i].Selector!;
                var d = adi.Dims[i];
                UhdmNode term;
                if (EvalConst(bs.Expr, scope) is long iv)
                {
                    long cval = (iv - d.Low) * d.Stride;
                    if (cval == 0) continue;
                    term = MakeUIntConst(cval);
                }
                else
                {
                    term = LowerExpr(bs.Expr, scope, parent, sm);
                    if (d.Low != 0)
                    {
                        var sub = db.Create(UhdmObjectType.Operation);
                        sub.Parent = parent;
                        sub.SetInt("VpiOpType", UhdmVpi.VpiSubOp);
                        term.Parent = sub;
                        var loC = MakeUIntConst(d.Low);
                        loC.Parent = sub;
                        sub.AddListRef("Operands", term);
                        sub.AddListRef("Operands", loC);
                        term = sub;
                    }
                    if (d.Stride != 1)
                    {
                        var mul = db.Create(UhdmObjectType.Operation);
                        mul.Parent = parent;
                        mul.SetInt("VpiOpType", UhdmVpi.VpiMultOp);
                        term.Parent = mul;
                        var stC = MakeUIntConst(d.Stride);
                        stC.Parent = mul;
                        mul.AddListRef("Operands", term);
                        mul.AddListRef("Operands", stC);
                        term = mul;
                    }
                }
                if (acc is null)
                {
                    acc = term;
                }
                else
                {
                    var add = db.Create(UhdmObjectType.Operation);
                    add.Parent = parent;
                    add.SetInt("VpiOpType", UhdmVpi.VpiAddOp);
                    acc.Parent = add;
                    term.Parent = add;
                    add.AddListRef("Operands", acc);
                    add.AddListRef("Operands", term);
                    acc = add;
                }
            }
            if (acc is null)
            {
                acc = MakeUIntConst(0);
                acc.Parent = parent;
            }
            return acc;
        }

        private static (uint Hi, uint Lo, UhdmNode? MemberTs)? FindStructMemberRange(UhdmNode tsNode, string field)
        {
            bool isUnion = tsNode.ObjectType == UhdmObjectType.UnionTypespec;
            var members = tsNode.GetFieldList("Members");
            var widths = new List<(string Name, uint Width, UhdmNode? Ts)>(members.Count);
            uint total = 0;
            foreach (var mn in members)
            {
                string mname = mn.GetFieldString("VpiName");
                var mts = mn.GetFieldRef("Typespec");
                uint mw = mts is not null ? (uint)Math.Clamp(TypespecWidth(mts), 1L, 65536L) : 1u;
                total += mw;
                widths.Add((mname, mw, mts));
            }
            if (isUnion)
            {
                foreach (var (mname, mw, mts) in widths)
                {
                    if (mname == field) return (mw > 0 ? mw - 1 : 0u, 0u, mts);
                }
                return null;
            }
            uint hi = total;
            foreach (var (mname, mw, mts) in widths)
            {
                uint lo = hi - mw;
                if (mname == field) return (hi - 1, lo, mts);
                hi = lo;
            }
            return null;
        }

        private (long Left, long Right)[]? ResolveExprPackedDims(ExpressionSyntax? expr, ScopeContext scope)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            if (expr is MemberAccessExpressionSyntax mae &&
                ResolveExprStructTypespec(mae.Left, scope) is { } parentTs &&
                FindStructMemberRange(parentTs, mae.Name.ValueText) is (_, _, { } rawMts))
            {
                var mts = UnwrapRefTypespec(rawMts);
                if (mts is not null && packedDimsByTs.TryGetValue(mts, out var pdims)) return pdims;
            }
            return null;
        }

        private UhdmNode? ResolveExprStructTypespec(ExpressionSyntax? expr, ScopeContext scope)
        {
            while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
            if (expr is IdentifierNameSyntax id)
            {
                string nm = id.Identifier.ValueText;
                if (scope.LookupDeclType(nm) is { } dt)
                {
                    if (UnwrapToStructTypespec(dt.Typespec) is { } sts) return sts;
                    if (UnwrapToStructTypespec(dt.ElemStructTs) is { } ests) return ests;
                }
                var ts = scope.LookupDecl(nm)?.GetFieldRef("Typespec");
                return UnwrapToStructTypespec(ts) ?? scope.LookupConstArray(nm)?.ElemStructTs;
            }
            if (expr is IdentifierSelectNameSyntax isn)
            {
                string nm = isn.Identifier.ValueText;
                if (scope.LookupDeclType(nm) is { } dt)
                {
                    if (UnwrapToStructTypespec(dt.Typespec) is { } sts) return sts;
                    if (UnwrapToStructTypespec(dt.ElemStructTs) is { } ests) return ests;
                }
                var ts = scope.LookupDecl(nm)?.GetFieldRef("Typespec");
                return UnwrapToStructTypespec(ts) ?? scope.LookupConstArray(nm)?.ElemStructTs;
            }
            if (expr is ScopedNameSyntax { Left: IdentifierNameSyntax pkg } sc)
            {
                string? sname = sc.Right switch
                {
                    IdentifierNameSyntax s => s.Identifier.ValueText,
                    IdentifierSelectNameSyntax is2 => is2.Identifier.ValueText,
                    _ => null,
                };
                if (sname is not null)
                {
                    string pn = pkg.Identifier.ValueText;
                    EnsurePackageElaborated(pn);
                    if (pkgConstArrays.TryGetValue(pn, out var cm) && cm.TryGetValue(sname, out var ca))
                        return ca.ElemStructTs;
                }
                return null;
            }
            if (expr is ElementSelectExpressionSyntax ese)
                return ResolveExprStructTypespec(ese.Left, scope);
            if (expr is MemberAccessExpressionSyntax mae)
            {
                if (ResolveExprStructTypespec(mae.Left, scope) is { } parentTs &&
                    FindStructMemberRange(parentTs, mae.Name.ValueText) is (_, _, { } mts))
                    return UnwrapToStructTypespec(mts);
            }
            return null;
        }

        private UhdmNode? BuildPackedParamMux(
            ConstBits wb, (long Left, long Right)[] pdims,
            IReadOnlyList<ElementSelectSyntax> selectors, SyntaxNode locSyn,
            ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (pdims.Length < 2 || selectors.Count == 0) return null;
            if (selectors[0].Selector is not BitSelectSyntax bs0) return null;
            long dl = pdims[0].Left, dr = pdims[0].Right;
            long count = Math.Abs(dl - dr) + 1;
            if (count <= 0 || count > 256) return null;
            long elemW = 1;
            for (int d = 1; d < pdims.Length; d++)
                elemW *= Math.Abs(pdims[d].Left - pdims[d].Right) + 1;
            long loIdx = Math.Min(dl, dr);
            long hiIdx = Math.Max(dl, dr);
            var idxNode = LowerExpr(bs0.Expr, scope, parent, sm);
            UhdmNode? curExpr = null;
            for (long i = hiIdx; i >= loIdx; i--)
            {
                long off = dl >= dr ? (i - dr) : (dr - i);
                long lo = off * elemW;
                long hi = lo + elemW - 1;
                var elemBits = wb.Slice((uint)Math.Max(0L, hi), (uint)Math.Max(0L, lo));
                var elemC = MakeBitsConst(in elemBits);
                if (curExpr is not null)
                {
                    var condOp = db.Create(UhdmObjectType.Operation);
                    condOp.SetInt("VpiOpType", UhdmVpi.VpiConditionOp);
                    var eqOp = db.Create(UhdmObjectType.Operation);
                    eqOp.Parent = condOp;
                    eqOp.SetInt("VpiOpType", UhdmVpi.VpiEqOp);
                    var idxC = MakeUIntConst(i, 32, true);
                    idxC.Parent = eqOp;
                    var idxDup = i == loIdx ? idxNode : LowerExpr(bs0.Expr, scope, eqOp, sm);
                    idxDup.Parent = eqOp;
                    eqOp.AddListRef("Operands", idxDup);
                    eqOp.AddListRef("Operands", idxC);
                    elemC.Parent = condOp;
                    curExpr.Parent = condOp;
                    condOp.AddListRef("Operands", eqOp);
                    condOp.AddListRef("Operands", elemC);
                    condOp.AddListRef("Operands", curExpr);
                    curExpr = condOp;
                }
                else
                {
                    curExpr = elemC;
                }
            }
            if (curExpr is null) return null;
            curExpr.Parent = parent;
            SetLoc(curExpr, locSyn, sm);
            if (selectors.Count == 1) return curExpr;
            var rem = new ElementSelectSyntax[selectors.Count - 1];
            for (int k = 1; k < selectors.Count; k++) rem[k - 1] = selectors[k];
            return LowerSelectorsOnDecl(string.Empty, curExpr, rem, locSyn, scope, parent, sm);
        }

        private UhdmNode? TryLowerScopedPackedParamMux(
            ExpressionSyntax baseExpr, IReadOnlyList<ElementSelectSyntax> selectors,
            SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (baseExpr is not ScopedNameSyntax { Left: IdentifierNameSyntax p, Right: IdentifierNameSyntax s })
                return null;
            string pn = p.Identifier.ValueText, snm = s.Identifier.ValueText;
            EnsurePackageElaborated(pn);
            if (pkgWideParams.TryGetValue(pn, out var wm) && wm.TryGetValue(snm, out var wb) &&
                pkgParamPackedDims.TryGetValue(pn, out var pdm) && pdm.TryGetValue(snm, out var pdims))
            {
                return BuildPackedParamMux(wb, pdims, selectors, locSyn, scope, parent, sm);
            }
            if (pkgConstArrays.TryGetValue(pn, out var cam) && cam.TryGetValue(snm, out var carr))
            {
                return TryLowerConstArraySelect(carr, selectors, locSyn, scope, parent, sm);
            }
            return null;
        }

        private UhdmNode? TryLowerConstArraySelect(
            LocalConstArray carr, IReadOnlyList<ElementSelectSyntax> selectors,
            SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            int nd = carr.Dims.Length;
            if (nd == 0 || selectors.Count < nd) return null;
            for (int d = 0; d < nd; d++)
            {
                if (selectors[d].Selector is not BitSelectSyntax) return null;
            }
            Span<long> constIndices = nd <= 16 ? stackalloc long[nd] : new long[nd];
            bool allConst = true;
            for (int d = 0; d < nd; d++)
            {
                var bs = Unsafe.As<BitSelectSyntax>(selectors[d].Selector!);
                if (EvalConst(bs.Expr, scope) is long iv)
                    constIndices[d] = iv;
                else
                {
                    allConst = false;
                    break;
                }
            }
            if (allConst)
            {
                var val = carr.LinearIndex(constIndices) is int fi
                    ? carr.Elems[fi]
                    : ConstBits.Zero(carr.ElemWidth, carr.IsSigned);
                int consumed = nd;
                while (consumed < selectors.Count)
                {
                    if (selectors[consumed].Selector is BitSelectSyntax bse && EvalConst(bse.Expr, scope) is long bi)
                    {
                        bool bit = bi >= 0 && bi < val.Width && val.GetBit((uint)bi);
                        val = ConstBits.FromU64(bit ? 1UL : 0UL, 1, false);
                        consumed++;
                    }
                    else if (selectors[consumed].Selector is RangeSelectSyntax rse &&
                        EvalConst(rse.Left, scope) is long lv && EvalConst(rse.Right, scope) is long rv)
                    {
                        var (hi, lo) = rse.Kind switch
                        {
                            SyntaxKind.SimpleRangeSelect => (Math.Max(lv, rv), Math.Min(lv, rv)),
                            SyntaxKind.AscendingRangeSelect => (lv + rv - 1, lv),
                            _ => (lv, lv - rv + 1),
                        };
                        val = val.Slice((uint)Math.Max(0L, hi), (uint)Math.Max(0L, lo));
                        consumed++;
                    }
                    else break;
                }
                var c = MakeBitsConst(in val);
                c.Parent = parent;
                SetLoc(c, locSyn, sm);
                if (consumed == selectors.Count) return c;
                var rem = new ElementSelectSyntax[selectors.Count - consumed];
                for (int k = consumed; k < selectors.Count; k++) rem[k - consumed] = selectors[k];
                return LowerSelectorsOnDecl(string.Empty, c, rem, locSyn, scope, parent, sm);
            }
            if (carr.Elems.Length == 0 || carr.Elems.Length > 1024) return null;
            var idxExprs = new UhdmNode[nd];
            for (int d = 0; d < nd; d++)
            {
                var bs = Unsafe.As<BitSelectSyntax>(selectors[d].Selector!);
                idxExprs[d] = LowerExpr(bs.Expr, scope, parent, sm);
            }
            var strides = new int[nd];
            int strideAcc = 1;
            for (int d = nd - 1; d >= 0; d--)
            {
                strides[d] = strideAcc;
                strideAcc *= (int)(Math.Abs(carr.Dims[d].Left - carr.Dims[d].Right) + 1);
            }
            var curNode = MakeBitsConst(in carr.Elems[^1]);
            curNode.Parent = parent;
            for (int flat = carr.Elems.Length - 2; flat >= 0; flat--)
            {
                int remFlat = flat;
                UhdmNode? condNode = null;
                for (int d = 0; d < nd; d++)
                {
                    int st = Math.Max(1, strides[d]);
                    int off = remFlat / st;
                    remFlat %= st;
                    long dLeft = carr.Dims[d].Left, dRight = carr.Dims[d].Right;
                    long rawIdx = dLeft <= dRight ? dLeft + off : dLeft - off;
                    var eqOp = db.Create(UhdmObjectType.Operation);
                    eqOp.SetInt("VpiOpType", UhdmVpi.VpiEqOp);
                    var idxC = MakeUIntConst(rawIdx, 32, true);
                    idxC.Parent = eqOp;
                    eqOp.AddListRef("Operands", idxExprs[d]);
                    eqOp.AddListRef("Operands", idxC);
                    if (condNode is null)
                        condNode = eqOp;
                    else
                    {
                        var andOp = db.Create(UhdmObjectType.Operation);
                        andOp.SetInt("VpiOpType", UhdmVpi.VpiLogAndOp);
                        condNode.Parent = andOp;
                        eqOp.Parent = andOp;
                        andOp.AddListRef("Operands", condNode);
                        andOp.AddListRef("Operands", eqOp);
                        condNode = andOp;
                    }
                }
                var elemC = MakeBitsConst(in carr.Elems[flat]);
                var mux = db.Create(UhdmObjectType.Operation);
                mux.Parent = parent;
                mux.SetInt("VpiOpType", UhdmVpi.VpiConditionOp);
                condNode!.Parent = mux;
                elemC.Parent = mux;
                curNode.Parent = mux;
                mux.AddListRef("Operands", condNode);
                mux.AddListRef("Operands", elemC);
                mux.AddListRef("Operands", curNode);
                curNode = mux;
            }
            SetLoc(curNode, locSyn, sm);
            if (selectors.Count == nd) return curNode;
            var remTail = new ElementSelectSyntax[selectors.Count - nd];
            for (int k = nd; k < selectors.Count; k++) remTail[k - nd] = selectors[k];
            return LowerSelectorsOnDecl(string.Empty, curNode, remTail, locSyn, scope, parent, sm);
        }

        private UhdmNode LowerSelectorsOnDecl(string baseName, UhdmNode? baseActual,
            IReadOnlyList<ElementSelectSyntax> sels, SyntaxNode locSyn, ScopeContext scope,
            UhdmNode parent, SourceManager sm, (long Left, long Right)[]? basePdims = null)
        {
            if (baseName.Length > 0 && sels.Count > 0)
            {
                if (scope.LookupParamPackedDims(baseName) is { Length: >= 2 } ppDims)
                {
                    var selArr = sels as ElementSelectSyntax[] ?? [.. sels];
                    if (TryEvalSelectChainBits(baseName, null, selArr, scope, null, 0, out var foldedVal))
                    {
                        var c = MakeBitsConst(in foldedVal);
                        c.Parent = parent;
                        SetLoc(c, locSyn, sm);
                        return c;
                    }
                    if (scope.TryLookupWideParam(baseName, out var wb) &&
                        BuildPackedParamMux(wb, ppDims, sels, locSyn, scope, parent, sm) is { } mux)
                        return mux;
                }
                if (scope.LookupConstArray(baseName) is { } carr &&
                    TryLowerConstArraySelect(carr, sels, locSyn, scope, parent, sm) is { } lutNode)
                    return lutNode;
            }
            int idx = 0;
            UhdmNode? res = baseActual;
            int unpackedNd = 0;
            if (baseName.Length > 0)
            {
                var adiOpt = scope.LookupArrayDims(baseName);
                if (adiOpt is ArrayDimInfo adiVal) unpackedNd = adiVal.Dims.Length;
                if (options.FlattenMultidimArrays && adiOpt is ArrayDimInfo adi && unpackedNd >= 2 && sels.Count >= unpackedNd)
                {
                    bool allBit = true;
                    for (int i = 0; i < unpackedNd; i++)
                    {
                        if (sels[i].Selector is not BitSelectSyntax) { allBit = false; break; }
                    }
                    if (allBit)
                    {
                        var node = db.Create(UhdmObjectType.BitSelect);
                        node.Parent = parent;
                        SetLoc(node, locSyn, sm);
                        node.SetString("VpiName", baseName);
                        if (baseActual is not null) node.SetRef("Actual_group", baseActual);
                        node.SetRef("VpiIndex", LowerFlattenedArrayIndex(adi, sels, scope, node, sm));
                        res = node;
                        idx = unpackedNd;
                    }
                }
                else if (idx == 0 && unpackedNd >= 1 && sels.Count >= unpackedNd)
                {
                    bool allBit = true;
                    for (int i = 0; i < unpackedNd; i++)
                    {
                        if (sels[i].Selector is not BitSelectSyntax) { allBit = false; break; }
                    }
                    if (allBit)
                    {
                        for (int i = 0; i < unpackedNd; i++)
                            res = LowerSelectorOn(i == 0 ? baseName : string.Empty, res, sels[i], locSyn, scope, parent, sm);
                        idx = unpackedNd;
                    }
                }
            }
            var multiPdims = baseName.Length > 0
                ? (scope.LookupDeclType(baseName) is TypeInfo dt && dt.PackedDims is { Length: >= 2 } ? dt.PackedDims : null)
                : (basePdims is { Length: >= 2 } ? basePdims : null);
            if (idx == unpackedNd && multiPdims is { Length: >= 2 } pdims)
            {
                    int pdimIdx = 0;
                    while (pdimIdx + 1 < pdims.Length && idx < sels.Count)
                    {
                        long elemW = 1;
                        for (int d = pdimIdx + 1; d < pdims.Length; d++)
                            elemW *= Math.Abs(pdims[d].Left - pdims[d].Right) + 1;
                        long l0 = pdims[pdimIdx].Left, r0 = pdims[pdimIdx].Right;
                        if (sels[idx].Selector is RangeSelectSyntax rs0)
                        {
                            long Norm(long iv) => l0 >= r0 ? (iv - r0) : (r0 - iv);
                            (long LoIdx, long HiIdx)? bounds = null;
                            if (EvalConst(rs0.Left, scope) is long lv && EvalConst(rs0.Right, scope) is long rv)
                            {
                                if (rs0.Kind == SyntaxKind.SimpleRangeSelect)
                                {
                                    long a = Norm(lv), b = Norm(rv);
                                    bounds = (Math.Min(a, b), Math.Max(a, b));
                                }
                                else if (rs0.Kind == SyntaxKind.AscendingRangeSelect && rv > 0)
                                {
                                    long a = Norm(lv), b = Norm(lv + rv - 1);
                                    bounds = (Math.Min(a, b), Math.Max(a, b));
                                }
                                else if (rs0.Kind == SyntaxKind.DescendingRangeSelect && rv > 0)
                                {
                                    long a = Norm(lv), b = Norm(lv - rv + 1);
                                    bounds = (Math.Min(a, b), Math.Max(a, b));
                                }
                            }
                            if (bounds is var (loIdx, hiIdx))
                            {
                                long lo = loIdx * elemW;
                                long hi = (hiIdx + 1) * elemW - 1;
                                var ps = db.Create(UhdmObjectType.PartSelect);
                                ps.Parent = parent;
                                SetLoc(ps, locSyn, sm);
                                if (idx == 0) ps.SetString("VpiName", baseName);
                                if (res is not null) ps.SetRef("Actual_group", res);
                                ps.SetBool("VpiConstantSelect", true);
                                var lc = MakeUIntConst(hi); lc.Parent = ps;
                                var rc = MakeUIntConst(lo); rc.Parent = ps;
                                ps.SetRef("Left_range", lc);
                                ps.SetRef("Right_range", rc);
                                res = ps;
                                idx++;
                            }
                            break;
                        }
                        if (sels[idx].Selector is not BitSelectSyntax bs0)
                            break;
                        if (EvalConst(bs0.Expr, scope) is long iv)
                        {
                            long idxFromLsb = l0 >= r0 ? (iv - r0) : (r0 - iv);
                            long lo = idxFromLsb * elemW;
                            long hi = lo + elemW - 1;
                            var ps = db.Create(UhdmObjectType.PartSelect);
                            ps.Parent = parent;
                            SetLoc(ps, locSyn, sm);
                            if (idx == 0) ps.SetString("VpiName", baseName);
                            if (res is not null) ps.SetRef("Actual_group", res);
                            ps.SetBool("VpiConstantSelect", true);
                            var lc = MakeUIntConst(hi); lc.Parent = ps;
                            var rc = MakeUIntConst(lo); rc.Parent = ps;
                            ps.SetRef("Left_range", lc);
                            ps.SetRef("Right_range", rc);
                            res = ps;
                        }
                        else
                        {
                            var ips = db.Create(UhdmObjectType.IndexedPartSelect);
                            ips.Parent = parent;
                            SetLoc(ips, locSyn, sm);
                            if (idx == 0) ips.SetString("VpiName", baseName);
                            if (res is not null) ips.SetRef("Actual_group", res);
                            ips.SetInt("VpiIndexedPartSelectType", UhdmVpi.VpiPosIndexed);
                            var idxExpr = LowerExpr(bs0.Expr, scope, ips, sm);
                            if (l0 < r0)
                            {
                                var sub = db.Create(UhdmObjectType.Operation);
                                sub.Parent = ips;
                                sub.SetInt("VpiOpType", UhdmVpi.VpiSubOp);
                                idxExpr.Parent = sub;
                                var r0c = MakeUIntConst(r0); r0c.Parent = sub;
                                sub.AddListRef("Operands", r0c);
                                sub.AddListRef("Operands", idxExpr);
                                idxExpr = sub;
                            }
                            else if (r0 != 0)
                            {
                                var sub = db.Create(UhdmObjectType.Operation);
                                sub.Parent = ips;
                                sub.SetInt("VpiOpType", UhdmVpi.VpiSubOp);
                                idxExpr.Parent = sub;
                                var r0c = MakeUIntConst(r0); r0c.Parent = sub;
                                sub.AddListRef("Operands", idxExpr);
                                sub.AddListRef("Operands", r0c);
                                idxExpr = sub;
                            }
                            if (elemW != 1)
                            {
                                var mul = db.Create(UhdmObjectType.Operation);
                                mul.Parent = ips;
                                mul.SetInt("VpiOpType", UhdmVpi.VpiMultOp);
                                idxExpr.Parent = mul;
                                mul.AddListRef("Operands", idxExpr);
                                var ew = MakeUIntConst(elemW); ew.Parent = mul;
                                mul.AddListRef("Operands", ew);
                                idxExpr = mul;
                            }
                            ips.SetRef("Base_expr", idxExpr);
                            var wc = MakeUIntConst(elemW); wc.Parent = ips;
                            ips.SetRef("Width_expr", wc);
                            res = ips;
                        }
                        idx++;
                        pdimIdx++;
                    }
                }
            for (; idx < sels.Count; idx++)
                res = LowerSelectorOn(idx == 0 ? baseName : string.Empty, res, sels[idx], locSyn, scope, parent, sm);
            return res ?? MakeRefObj(baseName, null, parent);
        }

        private UhdmNode LowerSelectorOn(string baseName, UhdmNode? baseActual, ElementSelectSyntax? select,
            SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            if (select?.Selector is null) return MakeRefObj(baseName, baseActual, parent);
            if (select.Selector is BitSelectSyntax bs)
            {
                var node = db.Create(UhdmObjectType.BitSelect);
                node.Parent = parent;
                SetLoc(node, locSyn, sm);
                node.SetString("VpiName", baseName);
                if (baseActual is not null) node.SetRef("Actual_group", baseActual);
                node.SetRef("VpiIndex", EvalConst(bs.Expr, scope) is long iv ? MakeUIntConst(iv) : LowerExpr(bs.Expr, scope, node, sm));
                return node;
            }
            if (select.Selector is RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } rs)
            {
                var node = db.Create(UhdmObjectType.PartSelect);
                node.Parent = parent;
                SetLoc(node, locSyn, sm);
                node.SetString("VpiName", baseName);
                if (baseActual is not null) node.SetRef("Actual_group", baseActual);
                node.SetBool("VpiConstantSelect", true);
                node.SetRef("Left_range", EvalConst(rs.Left, scope) is long lv ? MakeUIntConst(lv) : LowerExpr(rs.Left, scope, node, sm));
                node.SetRef("Right_range", EvalConst(rs.Right, scope) is long rv ? MakeUIntConst(rv) : LowerExpr(rs.Right, scope, node, sm));
                return node;
            }
            if (select.Selector is RangeSelectSyntax { Kind: SyntaxKind.AscendingRangeSelect or SyntaxKind.DescendingRangeSelect } irs)
            {
                var node = db.Create(UhdmObjectType.IndexedPartSelect);
                node.Parent = parent;
                SetLoc(node, locSyn, sm);
                node.SetString("VpiName", baseName);
                if (baseActual is not null) node.SetRef("Actual_group", baseActual);
                node.SetInt("VpiIndexedPartSelectType", irs.Kind == SyntaxKind.AscendingRangeSelect ? UhdmVpi.VpiPosIndexed : UhdmVpi.VpiNegIndexed);
                if (EvalConst(irs.Left, scope) is long bvBase)
                {
                    node.SetBool("VpiConstantSelect", true);
                    node.SetRef("Base_expr", MakeUIntConst(bvBase));
                }
                else
                {
                    node.SetRef("Base_expr", LowerExpr(irs.Left, scope, node, sm));
                }
                node.SetRef("Width_expr", EvalConst(irs.Right, scope) is long wv ? MakeUIntConst(wv) : LowerExpr(irs.Right, scope, node, sm));
                return node;
            }
            return MakeRefObj(baseName, baseActual, parent);
        }

        private UhdmNode BuildHierPath(List<string> parts, SyntaxNode locSyn, ScopeContext scope, UhdmNode parent, SourceManager sm)
        {
            var hp = db.Create(UhdmObjectType.HierPath);
            hp.Parent = parent;
            SetLoc(hp, locSyn, sm);
            hp.SetString("VpiName", string.Join('.', parts));
            if (parts.Count > 0)
            {
                var rootDecl = scope.LookupDecl(parts[0]);
                hp.AddListRef("Path_elems", MakeRefObj(parts[0], rootDecl, hp));
                var curTs = scope.LookupDeclType(parts[0])?.Typespec;
                for (int i = 1; i < parts.Count; i++)
                {
                    UhdmNode? memberActual = null;
                    if (curTs is not null && curTs.VpiType is UhdmVpi.VpiStructTypespec or UhdmVpi.VpiUnionTypespec)
                    {
                        foreach (var tm in curTs.Many(UhdmVpi.VpiTypespecMember))
                        {
                            if (tm.Name == parts[i])
                            {
                                memberActual = tm;
                                curTs = tm.One(UhdmVpi.VpiTypespec)?.One(UhdmVpi.VpiActual);
                                break;
                            }
                        }
                    }
                    hp.AddListRef("Path_elems", MakeRefObj(parts[i], memberActual, hp));
                }
            }
            return hp;
        }

        private UhdmNode LowerVectorLiteral(IntegerVectorExpressionSyntax vec, UhdmNode parent, SourceManager sm)
        {
            var c = db.Create(UhdmObjectType.Constant);
            c.Parent = parent;
            SetLoc(c, vec, sm);
            long width = !vec.Size.IsEmpty && ParseIntText(vec.Size.RawText) is long sv ? sv : 32;
            c.SetInt("VpiSize", width);

            char fmt = 'd';
            foreach (char ch in vec.Base.RawText)
            {
                char lc = char.ToLowerInvariant(ch);
                if (lc is 'b' or 'o' or 'd' or 'h') fmt = lc;
            }
            string clean = vec.Value.RawText.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
            if (fmt == 'b') { c.SetInt("VpiConstType", UhdmVpi.VpiBinaryConst); c.SetString("VpiValue", "BIN:" + clean); }
            else if (fmt == 'h') { c.SetInt("VpiConstType", UhdmVpi.VpiHexConst); c.SetString("VpiValue", "HEX:" + clean); }
            else if (fmt == 'o') { c.SetInt("VpiConstType", UhdmVpi.VpiOctConst); c.SetString("VpiValue", "OCT:" + clean); }
            else { c.SetInt("VpiConstType", UhdmVpi.VpiDecConst); c.SetString("VpiValue", "DEC:" + clean); }
            c.SetString("VpiDecompile", vec.Size.RawText + vec.Base.RawText + vec.Value.RawText);
            return c;
        }

        private static long UnaryVpiOp(SyntaxKind k) => k switch
        {
            SyntaxKind.UnaryPlusExpression => UhdmVpi.VpiPlusOp,
            SyntaxKind.UnaryMinusExpression => UhdmVpi.VpiMinusOp,
            SyntaxKind.UnaryLogicalNotExpression => UhdmVpi.VpiNotOp,
            SyntaxKind.UnaryBitwiseNotExpression => UhdmVpi.VpiBitNegOp,
            SyntaxKind.UnaryBitwiseAndExpression => UhdmVpi.VpiUnaryAndOp,
            SyntaxKind.UnaryBitwiseNandExpression => UhdmVpi.VpiUnaryNandOp,
            SyntaxKind.UnaryBitwiseOrExpression => UhdmVpi.VpiUnaryOrOp,
            SyntaxKind.UnaryBitwiseNorExpression => UhdmVpi.VpiUnaryNorOp,
            SyntaxKind.UnaryBitwiseXorExpression => UhdmVpi.VpiUnaryXorOp,
            SyntaxKind.UnaryBitwiseXnorExpression => UhdmVpi.VpiUnaryXNorOp,
            _ => 0,
        };

        private static long BinaryVpiOp(SyntaxKind k) => k switch
        {
            SyntaxKind.AddExpression => UhdmVpi.VpiAddOp,
            SyntaxKind.SubtractExpression => UhdmVpi.VpiSubOp,
            SyntaxKind.MultiplyExpression => UhdmVpi.VpiMultOp,
            SyntaxKind.DivideExpression => UhdmVpi.VpiDivOp,
            SyntaxKind.ModExpression => UhdmVpi.VpiModOp,
            SyntaxKind.PowerExpression => UhdmVpi.VpiPowerOp,
            SyntaxKind.BinaryAndExpression => UhdmVpi.VpiBitAndOp,
            SyntaxKind.BinaryOrExpression => UhdmVpi.VpiBitOrOp,
            SyntaxKind.BinaryXorExpression => UhdmVpi.VpiBitXorOp,
            SyntaxKind.BinaryXnorExpression => UhdmVpi.VpiBitXNorOp,
            SyntaxKind.LogicalAndExpression => UhdmVpi.VpiLogAndOp,
            SyntaxKind.LogicalOrExpression => UhdmVpi.VpiLogOrOp,
            SyntaxKind.LogicalImplicationExpression => UhdmVpi.VpiImplyOp,
            SyntaxKind.LogicalEquivalenceExpression => UhdmVpi.VpiIffOp,
            SyntaxKind.EqualityExpression => UhdmVpi.VpiEqOp,
            SyntaxKind.InequalityExpression => UhdmVpi.VpiNeqOp,
            SyntaxKind.CaseEqualityExpression => UhdmVpi.VpiCaseEqOp,
            SyntaxKind.CaseInequalityExpression => UhdmVpi.VpiCaseNeqOp,
            SyntaxKind.WildcardEqualityExpression => UhdmVpi.VpiWildEqOp,
            SyntaxKind.WildcardInequalityExpression => UhdmVpi.VpiWildNeqOp,
            SyntaxKind.LessThanExpression => UhdmVpi.VpiLtOp,
            SyntaxKind.LessThanEqualExpression => UhdmVpi.VpiLeOp,
            SyntaxKind.GreaterThanExpression => UhdmVpi.VpiGtOp,
            SyntaxKind.GreaterThanEqualExpression => UhdmVpi.VpiGeOp,
            SyntaxKind.LogicalShiftLeftExpression => UhdmVpi.VpiLShiftOp,
            SyntaxKind.LogicalShiftRightExpression => UhdmVpi.VpiRShiftOp,
            SyntaxKind.ArithmeticShiftLeftExpression => UhdmVpi.VpiArithLShiftOp,
            SyntaxKind.ArithmeticShiftRightExpression => UhdmVpi.VpiArithRShiftOp,
            _ => 0,
        };
    }
}
