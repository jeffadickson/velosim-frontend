using System.Globalization;
using CsCheck;

namespace Vfe.FuzzTests;

internal static class FuzzConfig
{
    public static int IterCount =>
        int.TryParse(Environment.GetEnvironmentVariable("VFE_FUZZ_ITER"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n > 0
            ? n
            : 150;

    public static double CampaignMinutes =>
        double.TryParse(Environment.GetEnvironmentVariable("VFE_FUZZ_MINUTES"), NumberStyles.Float, CultureInfo.InvariantCulture, out double m) && m > 0
            ? m
            : 0.0;

    public static bool EnableDifferentialOracle =>
        Environment.GetEnvironmentVariable("VFE_FUZZ_DIFF") == "1";

    /// <summary>The seed of a CsCheck test's first case. CsCheck_Seed replays a failure in its place.</summary>
    public static string Seed(uint first) =>
        Environment.GetEnvironmentVariable("CsCheck_Seed") is { Length: > 0 } replay ? replay : new PCG(1, first).ToString();

    /// <summary>VFE_FUZZ_SEED replays a failure of a Hedgehog test, or a whole campaign.</summary>
    public static ulong? HedgehogSeed =>
        ulong.TryParse(Environment.GetEnvironmentVariable("VFE_FUZZ_SEED"), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong seed)
            ? seed
            : null;

    public static string FindingsDir =>
        Environment.GetEnvironmentVariable("VFE_FUZZ_OUT") ?? Path.Combine(Path.GetTempPath(), "vfe-fuzz");

    /// <summary>Another front end to compare with when VFE_FUZZ_DIFF is 1.</summary>
    public static string VfeCppPath => Environment.GetEnvironmentVariable("VFE_CPP_BIN") ?? "";

    public static string VfeRsPath => Environment.GetEnvironmentVariable("VFE_RS_BIN") ?? "";
}
