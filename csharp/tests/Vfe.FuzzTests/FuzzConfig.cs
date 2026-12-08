using System.Globalization;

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

    public static string FindingsDir =>
        Environment.GetEnvironmentVariable("VFE_FUZZ_OUT")
        ?? @"C:\Users\jeffd\.gemini\antigravity\brain\8f2f5f5c-58d7-4b07-b3e1-eaeb2d76d011\scratch\vfe_csharp_fuzz";

    public static string VfeCppPath =>
        Environment.GetEnvironmentVariable("VFE_CPP_BIN")
        ?? @"J:\dev\veloformal\velosim-frontend\cpp\build\vfe-cpp.exe";

    public static string VfeRsPath =>
        Environment.GetEnvironmentVariable("VFE_RS_BIN")
        ?? @"J:\dev\veloformal\velosim-frontend\rust\target\release\vfe-rs.exe";
}
