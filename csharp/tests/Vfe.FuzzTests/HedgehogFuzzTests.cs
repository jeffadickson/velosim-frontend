using System.Buffers.Binary;
using System.Text.Json;
using Hedgehog;
using Hedgehog.Linq;
using Vfe.Numeric;
using Vfe.Syntax;
using Vfe.Uhdm;
using HGen = Hedgehog.Linq.Gen;
using HProp = Hedgehog.Linq.Property;
using HRange = Hedgehog.Linq.Range;

namespace Vfe.FuzzTests;

public sealed class HedgehogFuzzTests
{
    [Fact]
    public void Hedgehog_SVInt_BitOps_And_Conversions()
    {
        RunSVInt(FuzzConfig.IterCount);
    }

    internal static IPropertyConfig MakeCfg(int tests, ulong? seed)
    {
        var cfg = PropertyConfig.Default.WithTests(tests);
        return (seed ?? FuzzConfig.HedgehogSeed) is ulong s ? PropertyConfig.withSeed(SeedModule.from(s), cfg) : cfg;
    }

    internal static void RunSVInt(int tests, ulong? seed = null)
    {
        var prop =
            from bw in HGen.UInt32(HRange.Constant(1u, 192u)).ForAll()
            from isSigned in HGen.Bool.ForAll()
            from v in HGen.UInt64(HRange.Constant(0UL, ulong.MaxValue)).ForAll()
            select CheckSVInt(bw, isSigned, v);

        prop.Check(MakeCfg(tests, seed));
    }

    private static bool CheckSVInt(uint bw, bool isSigned, ulong v)
    {
        var sv = SVInt.FromUInt64(bw, v, isSigned);
        if (sv.BitWidth != bw || sv.IsSigned != isSigned || sv.HasUnknown) return false;
        uint bitIdx = (uint)(v % bw);
        sv.SetBit(bitIdx, Logic.Z);
        if (!sv.HasUnknown || sv.GetBit(bitIdx) != Logic.Z || sv.AsUInt64() is not null) return false;
        sv.SetBit(bitIdx, Logic.Zero);
        return !sv.HasUnknown && sv.GetBit(bitIdx) == Logic.Zero;
    }

    [Fact]
    public void Hedgehog_CapnpPackedStream_Roundtrip_And_NoThrow()
    {
        RunCapnp(FuzzConfig.IterCount);
    }

    internal static void RunCapnp(int tests, ulong? seed = null)
    {
        var prop =
            from wc in HGen.Int32(HRange.Constant(1, 20)).ForAll()
            from s in HGen.UInt64(HRange.Constant(0UL, ulong.MaxValue)).ForAll()
            from rawBytes in HGen.Byte(HRange.Constant((byte)0, (byte)255)).Array(HRange.Constant(0, 64)).ForAll()
            select CheckCapnp(wc, s, rawBytes);

        prop.Check(MakeCfg(tests, seed));
    }

    private static bool CheckCapnp(int wc, ulong seed, byte[] rawBytes)
    {
        byte[] buf = new byte[wc * 8];
        ulong st = seed;
        for (int i = 0; i < wc; i++)
        {
            st = st * 6364136223846793005UL + 1UL;
            ulong word = (st % 4) switch
            {
                0 => 0UL,
                1 => ulong.MaxValue,
                _ => st,
            };
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(i * 8, 8), word);
        }

        if (!CapnpPackedStream.TryPack(buf).TryGetValue(out byte[]? packed, out _)) return false;
        if (!CapnpPackedStream.TryUnpack(packed!).TryGetValue(out byte[]? back, out _)) return false;
        if (!buf.AsSpan().SequenceEqual(back)) return false;

        _ = CapnpPackedStream.TryUnpack(rawBytes, 64 * 1024);
        _ = UhdmDatabase.TryLoad(rawBytes, 64 * 1024, 16384, 32);
        return true;
    }

    [Fact]
    public void Hedgehog_Parser_Lossless_Roundtrip_And_Json()
    {
        RunParser(Math.Max(40, FuzzConfig.IterCount / 2));
    }

    internal static void RunParser(int tests, ulong? seed = null)
    {
        var prop =
            from src in SvGrammarGen.HhValidSvGen.ForAll()
            select CheckParser(src);

        prop.Check(MakeCfg(tests, seed));
    }

    private static bool CheckParser(string src)
    {
        var tree = SyntaxTree.FromText(src);
        if (tree.ToSourceString() != src) return false;
        string json = tree.ToCstJson(CstJsonMode.Full, pretty: false);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object;
    }

    [Fact]
    public void Hedgehog_UhdmElaborator_Wire_Roundtrip_And_NoCrash()
    {
        RunUhdm(Math.Max(30, FuzzConfig.IterCount / 3));
    }

    internal static void RunUhdm(int tests, ulong? seed = null)
    {
        var prop =
            from src in SvGrammarGen.HhValidSvGen.ForAll()
            select CheckUhdm(src);

        prop.Check(MakeCfg(tests, seed));
    }

    private static bool CheckUhdm(string src)
    {
        var tree = SyntaxTree.FromText(src);
        if (tree.Diagnostics.HasErrors) return false;
        var res = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "fuzz_top" });
        if (!res.Ok) return false;
        string dump1 = res.Database.DumpSummary();
        byte[] wire = res.Database.ToPackedBytes();
        if (!UhdmDatabase.TryLoad(wire).TryGetValue(out var reloaded, out _)) return false;
        return reloaded!.DumpSummary() == dump1;
    }
}
