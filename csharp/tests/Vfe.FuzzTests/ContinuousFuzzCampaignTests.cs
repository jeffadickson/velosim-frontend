using System.Diagnostics;
using System.Globalization;
using System.Text;
using CsCheck;
using Vfe.Syntax;
using Vfe.Uhdm;

namespace Vfe.FuzzTests;

public sealed class ContinuousFuzzCampaignTests
{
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

        var sw = Stopwatch.StartNew();
        var deadline = TimeSpan.FromMinutes(minutes);

        long batchCount = 0;
        long csIterations = 0;
        long hhIterations = 0;
        long diffChecked = 0;
        long diffMatched = 0;
        List<string> failures = [];

        bool hasCpp = File.Exists(FuzzConfig.VfeCppPath);
        bool hasRs = File.Exists(FuzzConfig.VfeRsPath);
        bool runDiff = FuzzConfig.EnableDifferentialOracle && (hasCpp || hasRs);
        int pid = Environment.ProcessId;

        while (sw.Elapsed < deadline)
        {
            ulong seed = (ulong)(10_000 + batchCount * 97 + 1);
            const int csBatch = 250;
            const int hhBatch = 150;

            try
            {
                CsCheckFuzzTests.RunSVIntProperty(csBatch);
                CsCheckFuzzTests.RunNumberParserProperty(csBatch);
                CsCheckFuzzTests.RunCapnpProperty(csBatch);
                CsCheckFuzzTests.RunLexerAndPreprocessorProperty(100);
                CsCheckFuzzTests.RunParserProperty(100);
                CsCheckFuzzTests.RunUhdmElaboratorProperty(60);
                csIterations += csBatch * 3 + 100 * 2 + 60;
            }
            catch (Exception ex)
            {
                string path = Path.Combine(findingsDir, $"cscheck_fail_batch_{batchCount}_seed_{seed}.txt");
                File.WriteAllText(path, ex.ToString());
                failures.Add($"CsCheck batch {batchCount} (seed {seed}): {ex.Message}");
            }

            if (sw.Elapsed >= deadline) break;

            try
            {
                HedgehogFuzzTests.RunSVInt(hhBatch, seed + 10);
                HedgehogFuzzTests.RunCapnp(hhBatch, seed + 11);
                HedgehogFuzzTests.RunParser(80, seed + 12);
                HedgehogFuzzTests.RunUhdm(60, seed + 13);
                hhIterations += hhBatch * 2 + 80 + 60;
            }
            catch (Exception ex)
            {
                string path = Path.Combine(findingsDir, $"hedgehog_fail_batch_{batchCount}_seed_{seed}.txt");
                File.WriteAllText(path, ex.ToString());
                failures.Add($"Hedgehog batch {batchCount} (seed {seed}): {ex.Message}");
            }

            if (runDiff && sw.Elapsed < deadline)
            {
                Check.Sample(SvGrammarGen.CsValidSvGen, sv =>
                {
                    int tid = Environment.CurrentManagedThreadId;
                    string tmpSv = Path.Combine(outDir, $"diff_probe_{pid}_{tid}.sv");
                    try
                    {
                        File.WriteAllText(tmpSv, sv);
                        var tree = SyntaxTree.FromText(sv, tmpSv);
                        var elab = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = "fuzz_top" });
                        Assert.True(elab.Ok, string.Join("; ", elab.Errors));
                        string csDump = elab.Database.DumpSummary().Replace("\r", "", StringComparison.Ordinal);

                        if (hasCpp)
                        {
                            var (rc, cppDump, cppErr) = RunTool(FuzzConfig.VfeCppPath, $"--uhdm-dump --top fuzz_top \"{tmpSv}\"");
                            if (rc != 0 || cppDump.Replace("\r", "", StringComparison.Ordinal) != csDump)
                            {
                                string failSv = Path.Combine(findingsDir, $"diff_cpp_batch_{batchCount}_seed_{seed}.sv");
                                File.WriteAllText(failSv, sv);
                                throw new Exception($"vfe-cpp diff mismatch (rc={rc}) err={cppErr}");
                            }
                        }
                        if (hasRs)
                        {
                            var (rcRs, _, rsErr) = RunTool(FuzzConfig.VfeRsPath, $"--uhdm-dump --top fuzz_top \"{tmpSv}\"");
                            if (rcRs != 0)
                            {
                                string failSv = Path.Combine(findingsDir, $"diff_rs_batch_{batchCount}_seed_{seed}.sv");
                                File.WriteAllText(failSv, sv);
                                throw new Exception($"vfe-rs failed (rc={rcRs}) err={rsErr}");
                            }
                        }
                        Interlocked.Increment(ref diffChecked);
                        Interlocked.Increment(ref diffMatched);
                    }
                    finally
                    {
                        try { if (File.Exists(tmpSv)) File.Delete(tmpSv); } catch { }
                    }
                }, iter: 10);
            }

            batchCount++;
        }

        var md = new StringBuilder();
        md.AppendLine("# Vfe.FuzzTests Continuous CsCheck + Hedgehog Campaign Summary");
        md.AppendLine();
        md.AppendLine($"- **Elapsed Time**: `{sw.Elapsed.TotalSeconds:F2} s` (target `{minutes:F2} min`)");
        md.AppendLine($"- **Batches Completed**: `{batchCount}`");
        md.AppendLine($"- **CsCheck Property Evaluations**: `{csIterations}`");
        md.AppendLine($"- **Hedgehog Property Evaluations**: `{hhIterations}`");
        md.AppendLine($"- **Differential UHDM Cross-Checks (`vfe-cs` vs `vfe-cpp` / `vfe-rs`)**: `{diffMatched} / {diffChecked}`");
        md.AppendLine($"- **Failures Captured**: `{failures.Count}`");
        if (failures.Count > 0)
        {
            md.AppendLine();
            md.AppendLine("## Failures");
            foreach (string f in failures)
                md.AppendLine($"- {f}");
        }
        File.WriteAllText(Path.Combine(outDir, "fuzz_summary.md"), md.ToString());

        Assert.Empty(failures);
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
