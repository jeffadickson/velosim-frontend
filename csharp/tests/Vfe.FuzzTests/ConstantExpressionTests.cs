using System.Globalization;
using System.Numerics;
using CsCheck;
using Hedgehog.Linq;
using Vfe.Syntax;
using Vfe.Uhdm;
using CGen = CsCheck.Gen;
using HGen = Hedgehog.Linq.Gen;
using HProp = Hedgehog.Linq.Property;
using HRange = Hedgehog.Linq.Range;

namespace Vfe.FuzzTests;

/// <summary>
/// Checks the values of random constant expressions against <see cref="ConstantModel"/>: as parameters,
/// in constant functions and as conditions of if-generates, which three different evaluators handle.
/// </summary>
public sealed class ConstantExpressionTests
{
    private static readonly int[] s_widths = [8, 1, 7, 16, 32, 33, 64, 65, 100, 128, 130];

    private static CsCheck.Gen<RawTree> CsTree { get; } = CGen.Recursive<RawTree>((depth, self) =>
        CGen.Select(CGen.Int[0, 39], CGen.UInt, CGen.ULong, depth >= 4 ? CGen.Const(Array.Empty<RawTree>()) : self.Array[0, 3],
            static (op, a, b, kids) => new RawTree(kids.Length == 0 ? op % 5 : op, a, b, kids)));

    private static CsCheck.Gen<RawConstant[]> CsConstants { get; } =
        CGen.Select(CGen.Int[0, s_widths.Length - 1], CGen.Bool, CsTree,
            static (w, s, tree) => new RawConstant(s_widths[w], s, tree)).Array[1, 4];

    private static Hedgehog.Gen<RawTree> HhTree(int depth) =>
        from count in HGen.Int32(HRange.Constant(0, depth == 0 ? 0 : 3))
        from op in HGen.Int32(HRange.Constant(0, count == 0 ? 4 : 39))
        from a in HGen.UInt32(HRange.Constant(0u, uint.MaxValue))
        from b in HGen.UInt64(HRange.Constant(0UL, ulong.MaxValue))
        from kids in depth == 0 ? HGen.Constant(new List<RawTree>()) : HhTree(depth - 1).List(HRange.Constant(count, count))
        select new RawTree(op, a, b, [.. kids]);

    private static Hedgehog.Gen<List<RawConstant>> HhConstants { get; } =
        (from w in HGen.Item(s_widths)
         from s in HGen.Bool
         from tree in HhTree(3)
         select new RawConstant(w, s, tree)).List(HRange.Constant(1, 3));

    [Fact]
    public void CsCheck_Constants_Match_BigInteger() => RunCsCheck(FuzzConfig.IterCount);

    internal static void RunCsCheck(int iter) =>
        Check.Sample(CsConstants, static c => { if (Difference(c) is { } text) Assert.Fail(text); }, iter: iter);

    [Fact]
    public void Hedgehog_Constants_Match_BigInteger() => RunHedgehog(FuzzConfig.IterCount);

    internal static void RunHedgehog(int tests, ulong? seed = null) =>
        (from c in HhConstants.ForAll()
         select Same(c)).Check(HedgehogFuzzTests.MakeCfg(tests, seed));

    private static bool Same(List<RawConstant> constants) =>
        Difference(constants) is not { } text ? true : throw new InvalidOperationException(text);

    /// <summary>The first wrong value and the source that shows it, or null.</summary>
    private static string? Difference(IReadOnlyList<RawConstant> constants)
    {
        var model = new ConstantModel(constants);
        string source = model.Parameters();
        if (Elaborate(source, out var graph) is { } refused) return refused;
        foreach (var c in model.Constants)
            if (Wrong(graph!, c.Name, c.Width, c.Value) is { } text) return $"{text}\n{source}";

        source = model.Function();
        if (Elaborate(source, out graph) is { } refusedCall) return refusedCall;
        for (int i = 0; i < model.Constants.Count; i++)
            if (Wrong(graph!, $"r{i}", model.Constants[i].Width, model.Constants[i].Value) is { } text) return $"{text}\n{source}";

        source = model.Generate();
        if (Elaborate(source, out graph) is { } refusedIf) return refusedIf;
        var scopes = graph!.GetFactory(UhdmObjectType.GenScope).Select(static g => g.FullName.Split('.')[^1]).ToHashSet();
        foreach (var c in model.Constants)
            if (scopes.Contains($"differs_{c.Name}") || !scopes.Contains($"same_{c.Name}"))
                return $"{c.Name} took the wrong branch, or none: {string.Join(' ', scopes)}\n{source}";
        return null;
    }

    private static string? Elaborate(string source, out UhdmDatabase? graph)
    {
        graph = null;
        var tree = SyntaxTree.FromText(source);
        if (tree.Diagnostics.HasErrors) return $"didn't parse\n{source}";
        var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "fuzz_top" });
        if (!result.Ok) return $"refused: {string.Join("; ", result.Errors)}\n{source}";
        graph = result.Database;
        return null;
    }

    private static string? Wrong(UhdmDatabase graph, string name, int width, BigInteger expected)
    {
        var parameter = graph.GetFactory(UhdmObjectType.Parameter).FirstOrDefault(p => p.Name == name);
        if (parameter is null) return $"{name} is missing";
        string text = parameter.GetFieldString("VpiValue");
        int colon = text.IndexOf(':');
        var (kind, digits) = (text[..Math.Max(0, colon)], text[(colon + 1)..]);
        BigInteger value;
        switch (kind)
        {
            case "INT" or "UINT" or "DEC": value = BigInteger.Parse(digits, CultureInfo.InvariantCulture); break;
            case "HEX": value = BigInteger.Parse("0" + digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture); break;
            case "BIN": value = BigInteger.Parse("0" + digits, NumberStyles.BinaryNumber, CultureInfo.InvariantCulture); break;
            default: return $"{name} has the unexpected value {text}";
        }
        value &= (BigInteger.One << width) - 1;
        return value == expected ? null : $"{name} is {value:x}, expected {expected:x}";
    }
}
