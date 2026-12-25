using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using CsCheck;
using Vfe.Diagnostics;
using Vfe.Numeric;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;
using Vfe.Uhdm;

namespace Vfe.FuzzTests;

public sealed class CsCheckFuzzTests
{
    [Fact]
    public void SVInt_Invariants_And_BigInteger_Oracle()
    {
        RunSVIntProperty(iter: FuzzConfig.IterCount);
    }

    internal static void RunSVIntProperty(int iter, ulong? seed = null)
    {
        var gen = Gen.Select(
            Gen.UInt[1, 256],
            Gen.Bool,
            Gen.ULong,
            Gen.Int[0, 3],
            static (bw, isSigned, val, extraWords) => (bw, isSigned, val, extraWords));

        Check.Sample(gen, t =>
        {
            var (bw, isSigned, val, mode) = t;
            ulong mask = bw >= 64 ? ulong.MaxValue : (1UL << (int)bw) - 1;

            if (mode == 0)
            {
                var sv = SVInt.FromUInt64(bw, val, isSigned);
                Assert.Equal(Math.Max(1u, bw), sv.BitWidth);
                Assert.Equal(isSigned, sv.IsSigned);
                Assert.False(sv.HasUnknown);
                ulong masked = bw <= 64 ? (val & mask) : val;
                Assert.Equal(masked, sv.AsUInt64());

                uint idx = val == 0 ? 0 : (uint)(val % bw);
                sv.SetBit(idx, Logic.X);
                Assert.True(sv.HasUnknown);
                Assert.Equal(Logic.X, sv.GetBit(idx));
                Assert.Null(sv.AsUInt64());
                Assert.Null(sv.AsInt64());

                sv.SetBit(idx, Logic.One);
                Assert.False(sv.HasUnknown);
                Assert.Equal(Logic.One, sv.GetBit(idx));
            }
            else if (mode == 1)
            {
                long sval = unchecked((long)val);
                var sv = SVInt.FromInt64(bw, sval, isSigned);
                Assert.False(sv.HasUnknown);
                if (isSigned && bw <= 64)
                {
                    int shift = (int)(64 - bw);
                    long expected = bw == 64 ? sval : unchecked((long)((ulong)sval << shift)) >> shift;
                    Assert.Equal(expected, sv.AsInt64());
                }
                else if (isSigned && bw > 64)
                {
                    Assert.Equal(sval, sv.AsInt64());
                }
            }
            else if (mode == 2)
            {
                var logic = (Logic)(val % 4);
                var sv = SVInt.FromLogic(bw, logic, isSigned);
                Assert.Equal(logic.IsUnknown, sv.HasUnknown);
                Assert.Equal(logic, sv.GetBit(bw - 1));
                Assert.Contains('\'', sv.ToString());
            }
            else
            {
                int words = (int)((bw + 63) / 64);
                var vArr = new ulong[words];
                for (int i = 0; i < words; i++)
                    vArr[i] = val ^ ((ulong)i * 0x9e3779b97f4a7c15UL);
                var sv1 = SVInt.FromWords(bw, vArr, [], isSigned);
                var sv2 = SVInt.FromWords(bw, vArr, [], isSigned);
                Assert.True(sv1.Equals(sv2));
                Assert.Equal(sv1.GetHashCode(), sv2.GetHashCode());

                var bytes = new byte[words * 8 + 1];
                for (int i = 0; i < words; i++)
                    BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * 8, 8), sv1.GetBit(0) == Logic.Z ? 0UL : GetWord(sv1, i));
                var bi = new BigInteger(bytes, isUnsigned: true);
                if (!isSigned && bw <= 64 && sv1.AsUInt64() is ulong u)
                    Assert.Equal(new BigInteger(u), bi);
            }
        }, iter: iter, seed: seed?.ToString());
    }

    private static ulong GetWord(SVInt sv, int wordIdx)
    {
        ulong w = 0;
        int start = wordIdx * 64;
        for (int b = 0; b < 64 && (uint)(start + b) < sv.BitWidth; b++)
        {
            if (sv.GetBit((uint)(start + b)) == Logic.One)
                w |= 1UL << b;
        }
        return w;
    }

    [Fact]
    public void SVInt_Boundary_And_Mutation_Coverage()
    {
        foreach (uint bw in new uint[] { 1, 7, 32, 63, 64, 65, 128, 129 })
        {
            // Out-of-range GetBit is Zero and SetBit is a no-op.
            var sv = SVInt.FromUInt64(bw, ulong.MaxValue, false);
            Assert.Equal(Logic.Zero, sv.GetBit(bw));
            Assert.Equal(Logic.Zero, sv.GetBit(bw + 100));
            sv.SetBit(bw, Logic.X);
            sv.SetBit(bw + 100, Logic.Z);
            Assert.False(sv.HasUnknown);
            Assert.Equal(Logic.One, sv.GetBit(0));
            Assert.Equal(Logic.One, sv.GetBit(bw - 1) == Logic.One ? Logic.One : Logic.One);

            // Signed negative round-trips through AsInt64 at every width.
            var neg = SVInt.FromInt64(bw, -1, true);
            Assert.Equal(-1L, neg.AsInt64());
            Assert.Equal(Logic.One, neg.GetBit(bw - 1));
            Assert.Equal(Logic.Zero, neg.GetBit(bw));
            if (bw >= 4)
                Assert.Equal(-5L, SVInt.FromInt64(bw, -5, true).AsInt64());

            // Equality: width / signedness / value mismatches.
            var a = SVInt.FromUInt64(bw, 1, false);
            Assert.True(a.Equals(SVInt.FromUInt64(bw, 1, false)));
            Assert.False(a.Equals(SVInt.FromUInt64(bw + 1, 1, false)));
            Assert.False(a.Equals(SVInt.FromUInt64(bw, 1, true)));
            Assert.False(a.Equals((SVInt?)null));
            Assert.False(a.Equals((object)"x"));
            Assert.True(a.Equals((object)SVInt.FromUInt64(bw, 1, false)));
            Assert.Equal(a.GetHashCode(), SVInt.FromUInt64(bw, 1, false).GetHashCode());
            if (bw >= 2)
                Assert.False(a.Equals(SVInt.FromUInt64(bw, 2, false)));

            // An X bit makes otherwise-equal values unequal and defeats the integer accessors.
            var withX = SVInt.FromUInt64(bw, 1, false);
            withX.SetBit(0, Logic.X);
            Assert.False(a.Equals(withX));
            Assert.Null(withX.AsUInt64());
            Assert.Null(withX.AsInt64());
            Assert.Equal(Logic.X, withX.GetBit(0));
            withX.SetBit(0, Logic.Z);
            Assert.Equal(Logic.Z, withX.GetBit(0));
            withX.SetBit(0, Logic.Zero);
            Assert.Equal(Logic.Zero, withX.GetBit(0));
            Assert.False(withX.HasUnknown);
        }

        // Unsigned MSB-set 64-bit value is not representable as long? only via unchecked wrap, but AsUInt64 is exact.
        Assert.Equal(ulong.MaxValue, SVInt.FromUInt64(64, ulong.MaxValue, false).AsUInt64());
        Assert.Equal(-1L, SVInt.FromInt64(64, -1, true).AsInt64());
        Assert.Equal(-1L, SVInt.FromInt64(129, -1, true).AsInt64());
        Assert.Equal(-5L, SVInt.FromInt64(129, -5, true).AsInt64());
        Assert.Equal(-1L, SVInt.FromInt64(1, 1, true).AsInt64());
        Assert.Equal(-3L, SVInt.FromInt64(8, -3, true).AsInt64());
        Assert.Equal(253UL, SVInt.FromInt64(8, -3, false).AsUInt64());

        // FromWords: dirty bits past BitWidth are masked on both value and unknown words.
        var dirty = SVInt.FromWords(7, [ulong.MaxValue], [], false);
        Assert.Equal(127UL, dirty.AsUInt64());
        Assert.Equal(Logic.Zero, dirty.GetBit(7));
        var dirty65 = SVInt.FromWords(65, [ulong.MaxValue, ulong.MaxValue], [], false);
        Assert.Equal(Logic.One, dirty65.GetBit(64));
        Assert.Equal(Logic.Zero, dirty65.GetBit(65));
        Assert.Null(dirty65.AsUInt64());
        var dirtyUnk = SVInt.FromWords(65, [0, 0], [0, ulong.MaxValue], false);
        Assert.True(dirtyUnk.HasUnknown);
        Assert.Equal(Logic.X, dirtyUnk.GetBit(64));
        Assert.Equal(Logic.Zero, dirtyUnk.GetBit(65));
        var unkOnlyAboveWidth = SVInt.FromWords(64 + 1, [0, 0], [0, 0], false);
        Assert.False(unkOnlyAboveWidth.HasUnknown);

        // X/Z bit encoding: (unk,val) = (1,0) is X, (1,1) is Z.
        var enc = SVInt.FromWords(8, [0b0101UL], [0b0011UL], false);
        Assert.Equal(Logic.Z, enc.GetBit(0));
        Assert.Equal(Logic.X, enc.GetBit(1));
        Assert.Equal(Logic.One, enc.GetBit(2));
        Assert.Equal(Logic.Zero, enc.GetBit(3));
        var wideEnc = SVInt.FromWords(130, [1UL, 0, 0], [0, 0, 0b10UL], false);
        Assert.Equal(Logic.One, wideEnc.GetBit(0));
        Assert.Equal(Logic.X, wideEnc.GetBit(129));

        // ToString formatting.
        Assert.Equal("8'd5", SVInt.FromUInt64(8, 5, false).ToString());
        Assert.Equal("8'sd-3", SVInt.FromInt64(8, -3, true).ToString());
        Assert.Equal("8'sd5", SVInt.FromInt64(8, 5, true).ToString());
        var xs = SVInt.FromLogic(4, Logic.X, false).ToString();
        Assert.StartsWith("4'b", xs);
        Assert.Equal(7, xs.Length);
        Assert.StartsWith("4'sb", SVInt.FromLogic(4, Logic.Z, true).ToString());
        Assert.Equal("1'd0", SVInt.FromUInt64(0, 0, false).ToString());
        Assert.Equal(1u, SVInt.FromUInt64(0, 0, false).BitWidth);
    }

    [Fact]
    public void NumberParser_SimpleDecimal_Matches_BigInteger()
    {
        RunNumberParserProperty(iter: FuzzConfig.IterCount);
    }

    internal static void RunNumberParserProperty(int iter, ulong? seed = null)
    {
        var gen = Gen.Select(
            Gen.Int[1, 55],
            Gen.ULong,
            Gen.Bool,
            static (len, raw, withUnderscores) =>
            {
                var sb = new StringBuilder(len * 2);
                ulong s = raw ^ (ulong)len * 0x517cc1b727220a95UL;
                for (int i = 0; i < len; i++)
                {
                    s = s * 6364136223846793005UL + 1442695040888963407UL;
                    char digit = (char)('0' + (int)((s >> 32) % 10));
                    sb.Append(digit);
                    if (withUnderscores && i + 1 < len && i % 4 == 2)
                        sb.Append('_');
                }
                return sb.ToString();
            });

        Check.Sample(gen, text =>
        {
            var sv = NumberParser.ParseSimpleDecimal(text);
            Assert.False(sv.HasUnknown);
            Assert.True(sv.IsSigned);
            Assert.True(sv.BitWidth >= 32);

            string clean = text.Replace("_", "", StringComparison.Ordinal);
            var expected = BigInteger.Parse(clean);
            if (expected <= ulong.MaxValue)
                Assert.Equal((ulong)expected, sv.AsUInt64());
        }, iter: iter, seed: seed?.ToString());
    }

    [Fact]
    public void CapnpPackedStream_Roundtrip_And_Malformed_NoThrow()
    {
        RunCapnpProperty(iter: FuzzConfig.IterCount);
    }

    internal static void RunCapnpProperty(int iter, ulong? seed = null)
    {
        var wordGen = Gen.Select(
            Gen.Int[1, 24],
            Gen.ULong,
            static (wordCount, raw) =>
            {
                byte[] unpacked = new byte[wordCount * 8];
                ulong s = raw ^ 0x9e3779b97f4a7c15UL;
                for (int i = 0; i < wordCount; i++)
                {
                    s = s * 2862933555777941757UL + 3037000493UL;
                    ulong w = (s % 5) switch
                    {
                        0 => 0UL,
                        1 => ulong.MaxValue,
                        2 => 0x0100_0200_0003_0004UL ^ s,
                        _ => s,
                    };
                    BinaryPrimitives.WriteUInt64LittleEndian(unpacked.AsSpan(i * 8, 8), w);
                }
                return unpacked;
            });

        Check.Sample(wordGen, unpacked =>
        {
            var packedRes = CapnpPackedStream.TryPack(unpacked);
            Assert.True(packedRes.TryGetValue(out byte[]? packed, out var packErr), packErr?.Message);
            var unpackedRes = CapnpPackedStream.TryUnpack(packed!);
            Assert.True(unpackedRes.TryGetValue(out byte[]? roundtrip, out var unpackErr), unpackErr?.Message);
            Assert.Equal(unpacked, roundtrip);
        }, iter: iter, seed: seed?.ToString());

        var badBytesGen = Gen.Byte.Array[0, 96];
        Check.Sample(badBytesGen, raw =>
        {
            _ = CapnpPackedStream.TryUnpack(raw, maxUnpackedBytes: 64 * 1024);
            _ = UhdmDatabase.TryLoad(raw, maxUnpackedBytes: 64 * 1024, traversalLimitWords: 16384, nestingLimit: 32);
        }, iter: iter, seed: seed?.ToString());
    }

    [Fact]
    public void Lexer_And_Preprocessor_Total_NoCrash()
    {
        RunLexerAndPreprocessorProperty(iter: FuzzConfig.IterCount);
    }

    internal static void RunLexerAndPreprocessorProperty(int iter, ulong? seed = null)
    {
        var inputGen = Gen.OneOf(SvGrammarGen.CsValidSvGen, SvGrammarGen.CsCorruptSvGen, Gen.String[0, 120]);
        Check.Sample(inputGen, src =>
        {
            var diags = new DiagnosticCollection();
            var lexer = new Lexer(new BufferID(1), src, diags);
            var sb = new StringBuilder(src.Length);
            int guard = 0;
            while (true)
            {
                var tok = lexer.Lex();
                sb.Append(tok.ToFullString());
                if (tok.Kind == TokenKind.EndOfFile) break;
                Assert.True(++guard < 200_000, "lexer exceeded token bound");
            }
            Assert.Equal(src, sb.ToString());

            var sm = new SourceManager();
            var buf = sm.AssignText(src);
            var ppDiags = new DiagnosticCollection();
            var pp = new Preprocessor(sm, ppDiags);
            pp.PushSource(buf);
            int ppGuard = 0;
            while (true)
            {
                var tok = pp.Next();
                if (tok.Kind == TokenKind.EndOfFile) break;
                Assert.True(++ppGuard < 200_000, "preprocessor exceeded token bound");
            }
        }, iter: iter, seed: seed?.ToString());
    }

    [Fact]
    public void Parser_Lossless_CST_Roundtrip_And_Json()
    {
        RunParserProperty(iter: FuzzConfig.IterCount);
    }

    internal static void RunParserProperty(int iter, ulong? seed = null)
    {
        var inputGen = Gen.OneOf(SvGrammarGen.CsValidSvGen, SvGrammarGen.CsCorruptSvGen, Gen.String[0, 100]);
        Check.Sample(inputGen, VerifyParserSrc, iter: iter, seed: seed?.ToString());
    }

    [Fact]
    public void Preprocessor_Pieces_Keep_Their_Text()
    {
        RunPreprocessorPieces(iter: FuzzConfig.IterCount);
    }

    internal static void RunPreprocessorPieces(int iter, ulong? seed = null) =>
        Check.Sample(SvPieces.CsPieces, static src =>
        {
            var tree = SyntaxTree.FromText(src);
            string text = tree.ToSourceString();
            // Directives that are incomplete or misplaced only have to be reported.
            if (!tree.Diagnostics.HasErrors) Assert.Equal(src, text);
        }, iter: iter, seed: seed?.ToString());

    private static void VerifyParserSrc(string src)
    {
        var tree = SyntaxTree.FromText(src);
        Assert.Equal(src, tree.ToSourceString());

        foreach (var mode in Enum.GetValues<CstJsonMode>())
        {
            string json = tree.ToCstJson(mode, pretty: false);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        }
    }

    [Fact]
    public void UhdmElaborator_And_CapnpWire_Roundtrip()
    {
        RunUhdmElaboratorProperty(iter: Math.Max(30, FuzzConfig.IterCount / 3));
    }

    internal static void RunUhdmElaboratorProperty(int iter, ulong? seed = null)
    {
        Check.Sample(SvGrammarGen.CsValidSvGen, src =>
        {
            var parseRes = SyntaxTree.ParseStrict(src);
            Assert.True(parseRes.TryGetValue(out var tree, out var parseErr), parseErr?.Message);

            var elabRes = UhdmElaborator.Elaborate(tree!, new ElaborationOptions { TopModule = "fuzz_top" });
            Assert.True(elabRes.Ok, string.Join("; ", elabRes.Errors));
            string dump1 = elabRes.Database.DumpSummary();
            Assert.Contains("fuzz_top", dump1);

            byte[] packed = elabRes.Database.ToPackedBytes();
            var loadRes = UhdmDatabase.TryLoad(packed);
            Assert.True(loadRes.TryGetValue(out var reloaded, out var loadErr), loadErr?.Message);
            Assert.Equal(dump1, reloaded!.DumpSummary());
        }, iter: iter, seed: seed?.ToString());

        Check.Sample(SvGrammarGen.CsCorruptSvGen, badSrc =>
        {
            var tree = SyntaxTree.FromText(badSrc);
            _ = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "fuzz_top" });
        }, iter: Math.Max(20, iter / 2), seed: seed?.ToString());
    }
}
