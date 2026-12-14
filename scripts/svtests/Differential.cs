#:property TargetFramework=net10.0
#:property PublishAot=false
// Differential driver for single-top, ANSI logic-port probes. Every
// producer gets fresh output. Reference disagreement blocks all matches.
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args.Length != 7 || !Directory.Exists(args[0]) || !Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(args[1])))
    || Path.Exists(args[1]) || args.Skip(2).Any(x => !File.Exists(x)))
    throw new ArgumentException("probes-dir fresh-run-dir extractor slang cpp cs rs");
string root = Directory.CreateDirectory(args[1]).FullName;
string[] tools = args.Skip(2).Select(Path.GetFullPath).ToArray();
string[] probes = Directory.GetFiles(Path.GetFullPath(args[0]), "*.sv").Order().ToArray();
if (probes.Length == 0) throw new ArgumentException("empty corpus");
using var report = new StreamWriter(Path.Combine(root, "diff.jsonl")) { AutoFlush = true };
int failures = 0;
foreach (var file in probes)
{
    var id = Path.GetFileNameWithoutExtension(file);
    var facts = new Dictionary<string, string>();
    var errors = new Dictionary<string, string>();
    string[] names = ["surelog", "slang", "cpp", "cs", "rs"];
    for (int i = 0; i < names.Length; ++i)
    {
        var name = names[i];
        string dir = Directory.CreateDirectory(Path.Combine(root, id, name)).FullName;
        try
        {
            if (name == "slang")
            {
                await Run(dir, "compile", tools[1], "--top", "top", "--ast-json", "ast.json", file);
                facts[name] = Slang(File.ReadAllText(Path.Combine(dir, "ast.json")));
                continue;
            }
            var model = "dut.uhdm";
            if (name == "surelog")
            {
                await Run(dir, "compile", "surelog", "-parse", "-sverilog", "-elabuhdm", "-top", "top", file);
                model = "slpp_all/surelog.uhdm";
            }
            else
                await Run(dir, "compile", tools[i], "--no-skip-identical", "--top", "top", "--uhdm", model, file);
            var text = await Run(dir, "inspect", tools[0], model);
            if (!text.StartsWith("top\n", StringComparison.Ordinal) || !text.Contains('\t'))
                throw new InvalidDataException("empty or unexpected top");
            facts[name] = text;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException
            or InvalidOperationException or KeyNotFoundException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            errors[name] = e.Message;
        }
    }
    bool agree = facts.TryGetValue("surelog", out var reference) &&
        facts.TryGetValue("slang", out var independent) && reference == independent;
    var verdicts = names.Skip(2).ToDictionary(n => n, n => errors.ContainsKey(n) ? "error" :
        !agree ? "reference-unresolved" : facts[n] == reference ? "match" : "mismatch");
    if (verdicts.Values.Any(v => v != "match")) failures++;
    report.WriteLine(JsonSerializer.Serialize(new {id, agree, facts, errors, verdicts}));
    Console.WriteLine($"{id} {JsonSerializer.Serialize(verdicts)}");
}
return failures == 0 ? 0 : 1;

// Slang emits its own typed AST, not UHDM. Preserve declaration order
// and orientation; signedness and size alone cannot detect reversed axes.
static string Slang(string ast)
{
    using var json = JsonDocument.Parse(ast, new JsonDocumentOptions { MaxDepth = 512 });
    var top = json.RootElement.GetProperty("design").GetProperty("members").EnumerateArray()
        .Single(m => m.GetProperty("kind").GetString() == "Instance");
    var lines = new List<string> {top.GetProperty("name").GetString()!};
    foreach (var p in top.GetProperty("body").GetProperty("members").EnumerateArray())
    {
        if (p.GetProperty("kind").GetString() != "Port") continue;
        var direction = p.GetProperty("direction").GetString() switch {
            "In" => 1, "Out" => 2, "InOut" => 3, _ => throw new InvalidDataException("direction") };
        var type = p.GetProperty("type").GetString()!;
        var match = Regex.Match(type, @"^logic( signed)?((?:\[-?\d+:-?\d+\])*)$");
        if (!match.Success) throw new InvalidDataException(type);
        var shape = match.Groups[2].Value;
        long width = 1;
        foreach (Match axis in Regex.Matches(shape, @"\[(-?\d+):(-?\d+)\]"))
            width = checked(width * (Math.Abs(long.Parse(axis.Groups[1].Value) - long.Parse(axis.Groups[2].Value)) + 1));
        lines.Add(string.Join("\t", p.GetProperty("name").GetString(), direction,
            match.Groups[1].Success ? 1 : 0, width, shape));
    }
    if (lines.Count == 1) throw new InvalidDataException("no ports");
    return string.Join("\n", lines) + "\n";
}

// Drain both streams concurrently and retain diagnostics even on timeout.
static async Task<string> Run(string dir, string stage, string exe, params string[] argv)
{
    var info = new ProcessStartInfo(exe) { WorkingDirectory = dir, UseShellExecute = false,
        RedirectStandardError = true, RedirectStandardOutput = true };
    foreach (var arg in argv) info.ArgumentList.Add(arg);
    using var p = Process.Start(info) ?? throw new IOException(exe);
    var stdout = p.StandardOutput.ReadToEndAsync();
    var stderr = p.StandardError.ReadToEndAsync();
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(300));
    bool expired = false;
    try { await p.WaitForExitAsync(limit.Token); }
    catch (OperationCanceledException) { expired = true; p.Kill(true); await p.WaitForExitAsync(); }
    File.WriteAllText(Path.Combine(dir, stage + ".log"), await stdout + await stderr);
    if (expired) throw new TimeoutException(stage);
    if (p.ExitCode != 0) throw new InvalidDataException($"{stage} exit {p.ExitCode}");
    return await stdout;
}
