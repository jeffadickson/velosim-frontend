using System.Diagnostics;
using System.Globalization;
using System.Text;
using CsCheck;
using Vfe.Syntax;
using Vfe.Uhdm;

namespace Vfe.FuzzTests;

public sealed class ContinuousFuzzCampaignTests
{
    /// <summary>
    /// Runs every property in turns, with new cases each time, until VFE_FUZZ_MINUTES have passed. A property that fails is
    /// reported once, with its seed and its shortest case, and then left out. VFE_FUZZ_OUT gets one file for each failure,
    /// fuzz_summary.md, and running.txt, which names the property that was running if the process dies.
    /// </summary>
    [Trait("Category", "LongFuzz")]
    [Fact]
    public void RunTimeBoundedCsCheckAndHedgehogCampaign()
    {
        double minutes = FuzzConfig.CampaignMinutes;
        if (minutes <= 0.0)
            return;

        string outDir = FuzzConfig.FindingsDir;
        string findingsDir = Path.Combine(outDir, "findings");
        Directory.CreateDirectory(findingsDir);

        ulong seed = FuzzConfig.HedgehogSeed ?? (ulong)Random.Shared.NextInt64();
        var properties = Properties();
        var cases = properties.ToDictionary(static p => p.Name, static _ => 0L);
        List<string> failures = [];
        var sw = Stopwatch.StartNew();
        var deadline = TimeSpan.FromMinutes(minutes);
        while (sw.Elapsed < deadline && properties.Count > 0)
        {
            foreach (var property in properties.ToArray())
            {
                if (sw.Elapsed >= deadline) break;
                seed++;
                File.WriteAllText(Path.Combine(outDir, "running.txt"), $"{property.Name}, Hedgehog seed {seed}\n");
                try
                {
                    property.Run(property.Cases, seed);
                    cases[property.Name] += property.Cases;
                }
                catch (Exception ex)
                {
                    // A CsCheck message names its own seed.
                    string replay = property.Name.StartsWith("Hedgehog", StringComparison.Ordinal)
                        ? $"Replay: VFE_FUZZ_SEED={seed} VFE_FUZZ_ITER=1000 dotnet test --filter {property.Name}\n"
                        : $"Replay: CsCheck_Seed=(the seed below) dotnet test --filter {property.Name}\n";
                    string text = $"FUZZ_FAILURE {property.Name}\n{replay}{ex}\n";
                    File.WriteAllText(Path.Combine(findingsDir, $"{property.Name}_{seed}.txt"), text);
                    failures.Add(text);
                    properties.Remove(property);
                }
            }
        }
        File.Delete(Path.Combine(outDir, "running.txt"));

        var md = new StringBuilder();
        md.AppendLine("# CsCheck and Hedgehog campaign");
        md.AppendLine();
        md.AppendLine(CultureInfo.InvariantCulture, $"{sw.Elapsed.TotalMinutes:F1} minutes, {cases.Values.Sum()} cases, {failures.Count} failures");
        md.AppendLine();
        foreach (var (name, count) in cases)
            md.AppendLine(CultureInfo.InvariantCulture, $"- {name}: {count} cases");
        foreach (string f in failures)
            md.AppendLine().AppendLine(f);
        File.WriteAllText(Path.Combine(outDir, "fuzz_summary.md"), md.ToString());

        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    /// <summary>The properties, by the names of their tests. The counts make each take about a second.</summary>
    private static List<(string Name, int Cases, Action<int, ulong> Run)> Properties()
    {
        List<(string Name, int Cases, Action<int, ulong> Run)> properties =
        [
            (nameof(CsCheckFuzzTests.SVInt_Invariants_And_BigInteger_Oracle), 5000, static (n, _) => CsCheckFuzzTests.RunSVIntProperty(n)),
            (nameof(CsCheckFuzzTests.NumberParser_SimpleDecimal_Matches_BigInteger), 5000, static (n, _) => CsCheckFuzzTests.RunNumberParserProperty(n)),
            (nameof(CsCheckFuzzTests.CapnpPackedStream_Roundtrip_And_Malformed_NoThrow), 2000, static (n, _) => CsCheckFuzzTests.RunCapnpProperty(n)),
            (nameof(CsCheckFuzzTests.Lexer_And_Preprocessor_Total_NoCrash), 1000, static (n, _) => CsCheckFuzzTests.RunLexerAndPreprocessorProperty(n)),
            (nameof(CsCheckFuzzTests.Parser_Lossless_CST_Roundtrip_And_Json), 400, static (n, _) => CsCheckFuzzTests.RunParserProperty(n)),
            (nameof(CsCheckFuzzTests.Preprocessor_Pieces_Keep_Their_Text), 2000, static (n, _) => CsCheckFuzzTests.RunPreprocessorPieces(n)),
            (nameof(CsCheckFuzzTests.UhdmElaborator_And_CapnpWire_Roundtrip), 200, static (n, _) => CsCheckFuzzTests.RunUhdmElaboratorProperty(n)),
            (nameof(ConstantExpressionTests.CsCheck_Constants_Match_BigInteger), 500, static (n, _) => ConstantExpressionTests.RunCsCheck(n)),
            (nameof(ConstantExpressionTests.Hedgehog_Constants_Match_BigInteger), 300, static (n, seed) => ConstantExpressionTests.RunHedgehog(n, seed)),
            (nameof(HedgehogFuzzTests.Hedgehog_SVInt_BitOps_And_Conversions), 1000, static (n, seed) => HedgehogFuzzTests.RunSVInt(n, seed)),
            (nameof(HedgehogFuzzTests.Hedgehog_CapnpPackedStream_Roundtrip_And_NoThrow), 1000, static (n, seed) => HedgehogFuzzTests.RunCapnp(n, seed)),
            (nameof(HedgehogFuzzTests.Hedgehog_Parser_Lossless_Roundtrip_And_Json), 300, static (n, seed) => HedgehogFuzzTests.RunParser(n, seed)),
            (nameof(HedgehogFuzzTests.Hedgehog_UhdmElaborator_Wire_Roundtrip_And_NoCrash), 200, static (n, seed) => HedgehogFuzzTests.RunUhdm(n, seed)),
        ];
        bool hasCpp = File.Exists(FuzzConfig.VfeCppPath), hasRs = File.Exists(FuzzConfig.VfeRsPath);
        if (FuzzConfig.EnableDifferentialOracle && (hasCpp || hasRs))
            properties.Add(("Front_Ends_Agree", 10, (n, _) => Check.Sample(SvGrammarGen.CsValidSvGen, sv => CompareFrontEnds(sv, hasCpp, hasRs), iter: n)));
        return properties;
    }

    private static void CompareFrontEnds(string sv, bool hasCpp, bool hasRs)
    {
        string file = Path.Combine(FuzzConfig.FindingsDir, $"diff_probe_{Environment.ProcessId}_{Environment.CurrentManagedThreadId}.sv");
        try
        {
            File.WriteAllText(file, sv);
            var elab = UhdmElaborator.Elaborate(SyntaxTree.FromText(sv, file), new ElaborationOptions { TopModule = "fuzz_top" });
            Assert.True(elab.Ok, string.Join("; ", elab.Errors));
            string expected = elab.Database.DumpSummary().Replace("\r", "", StringComparison.Ordinal);
            string args = $"--uhdm-dump --top fuzz_top \"{file}\"";
            if (hasCpp)
            {
                var (rc, dump, err) = RunTool(FuzzConfig.VfeCppPath, args);
                Assert.True(rc == 0 && dump.Replace("\r", "", StringComparison.Ordinal) == expected, $"vfe-cpp differs (exit code {rc}) {err}");
            }
            if (hasRs)
            {
                var (rc, _, err) = RunTool(FuzzConfig.VfeRsPath, args);
                Assert.True(rc == 0, $"vfe-rs failed (exit code {rc}) {err}");
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunTool(string exe, string args)
    {
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        proc.Start();
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        if (!proc.WaitForExit(15_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, stdout, "TIMEOUT");
        }
        return (proc.ExitCode, stdout, stderr);
    }
}
