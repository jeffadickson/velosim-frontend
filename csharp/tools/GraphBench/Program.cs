// Pass the path to VeloSim/tests/native. Parse fresh trees outside the
// measured interval and compare packed graphs between revisions.
using RailwayForge;
using System.Diagnostics;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Uhdm;

if (args.Length != 1) throw new ArgumentException("Expected path to VeloSim/tests/native");
Console.WriteLine("design,sample,allocated_bytes,elapsed_ms");
Measure("math", "module t; int i; initial begin\n" +
    string.Concat(Enumerable.Repeat("i = (i+3) ^ (i-1);\n", 2000)) + "end endmodule\n", "t");
foreach (var name in new[] { "recordrows", "gatedclocks", "bigregs", "manyprocesses" })
    Measure(name, File.ReadAllText(Path.Combine(args[0], $"csharp_{name}.sv")), name == "manyprocesses" ? "top" : "t");

static void Measure(string name, string source, string top)
{
    for (int i = -3; i < 5; i++)
    {
        var tree = SyntaxTree.FromText(source, "x.sv");
        var options = new ElaborationOptions { TopModule = top };
        // Count allocations from worker threads too.
        long startBytes = GC.GetTotalAllocatedBytes(true);
        long start = Stopwatch.GetTimestamp();
        var result = UhdmElaborator.ElaborateResult([tree], options);
        var elapsed = Stopwatch.GetElapsedTime(start);
        long bytes = GC.GetTotalAllocatedBytes(true) - startBytes;
        if (!result.TryGetValue(out var graph, out var error)) throw new Exception(error.Message);
        if (i >= 0) Console.WriteLine(FormattableString.Invariant($"{name},{i},{bytes},{elapsed.TotalMilliseconds:F3}"));
        if (i == 4) File.WriteAllBytes(name + ".uhdm", graph.ToPackedBytes());
    }
}
