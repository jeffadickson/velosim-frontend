using System.Globalization;
using System.Text;
using Slang.Diagnostics;
using Slang.Parsing;
using Slang.Syntax;
using Slang.Text;
using Slang.Uhdm;

if (args.Length == 0)
{
    PrintUsage();
    return 1;
}

List<string> files = [];
List<string> includeDirs = [];
List<string> predefines = [];
List<string> undefines = [];
Dictionary<string, long> paramOverrides = new(StringComparer.Ordinal);
string? cstJsonOut = null;
string? uhdmOut = null;
string topModule = string.Empty;
bool uhdmDump = false;
bool singleUnit = false;
var cstJsonMode = CstJsonMode.Full;
bool preprocessOnly = false;
bool roundtrip = false;
var langVer = LanguageVersion.V1800_2017;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "-h" or "--help":
            PrintUsage();
            return 0;
        case "--parse-only":
            break;
        case "-E" or "--preprocess":
            preprocessOnly = true;
            break;
        case "--roundtrip":
            roundtrip = true;
            break;
        case "--single-unit":
            singleUnit = true;
            break;
        case "--uhdm-dump":
            uhdmDump = true;
            break;
        case "--uhdm":
            if (++i >= args.Length) { Console.Error.WriteLine("error: --uhdm requires an argument"); return 1; }
            uhdmOut = args[i];
            break;
        case "--top":
            if (++i >= args.Length) { Console.Error.WriteLine("error: --top requires an argument"); return 1; }
            topModule = args[i];
            break;
        case "-G" or "--param":
            if (++i >= args.Length || !TryParseParamOverride(args[i], paramOverrides))
            {
                Console.Error.WriteLine($"error: expected NAME=VAL after {args[i - 1]}");
                return 1;
            }
            break;
        case "--cst-json":
            if (++i >= args.Length) { Console.Error.WriteLine("error: --cst-json requires an argument"); return 1; }
            cstJsonOut = args[i];
            break;
        case "--cst-json-mode":
            if (++i >= args.Length) { Console.Error.WriteLine("error: --cst-json-mode requires an argument"); return 1; }
            if (CstJsonMode.Parse(args[i]) is not CstJsonMode parsedMode)
            {
                Console.Error.WriteLine($"error: unknown --cst-json-mode '{args[i]}'");
                return 1;
            }
            cstJsonMode = parsedMode;
            break;
        case "-I":
            if (++i < args.Length) includeDirs.Add(args[i]);
            break;
        case "-D":
            if (++i < args.Length) predefines.Add(args[i]);
            break;
        case "-U":
            if (++i < args.Length) undefines.Add(args[i]);
            break;
        case "--std":
            if (++i < args.Length)
            {
                if (LexerFacts.ParseLanguageVersion(args[i]) is not LanguageVersion v)
                {
                    Console.Error.WriteLine($"error: unsupported --std '{args[i]}'");
                    return 1;
                }
                langVer = v;
            }
            break;
        case var s when s.StartsWith("-I", StringComparison.Ordinal):
            includeDirs.Add(s[2..]);
            break;
        case var s when s.StartsWith("-D", StringComparison.Ordinal):
            predefines.Add(s[2..]);
            break;
        case var s when s.StartsWith("-U", StringComparison.Ordinal):
            undefines.Add(s[2..]);
            break;
        case var s when s.StartsWith("-G", StringComparison.Ordinal):
            if (!TryParseParamOverride(s[2..], paramOverrides))
            {
                Console.Error.WriteLine($"error: invalid -G override '{s[2..]}'");
                return 1;
            }
            break;
        case var s when s.StartsWith("--param=", StringComparison.Ordinal):
            if (!TryParseParamOverride(s["--param=".Length..], paramOverrides))
            {
                Console.Error.WriteLine($"error: invalid --param override '{s["--param=".Length..]}'");
                return 1;
            }
            break;
        case var s when s.StartsWith("--uhdm=", StringComparison.Ordinal):
            uhdmOut = s["--uhdm=".Length..];
            break;
        case var s when s.StartsWith("--top=", StringComparison.Ordinal):
            topModule = s["--top=".Length..];
            break;
        case var s when s.StartsWith("--cst-json=", StringComparison.Ordinal):
            cstJsonOut = s["--cst-json=".Length..];
            break;
        case var s when s.StartsWith("--cst-json-mode=", StringComparison.Ordinal):
            var mv = s["--cst-json-mode=".Length..];
            if (CstJsonMode.Parse(mv) is not CstJsonMode pm)
            {
                Console.Error.WriteLine($"error: unknown --cst-json-mode '{mv}'");
                return 1;
            }
            cstJsonMode = pm;
            break;
        default:
            files.Add(args[i]);
            break;
    }
}

var baseOpts = ParseOptions.WithLanguageVersion(langVer);
var options = new ParseOptions
{
    LanguageVersion = langVer,
    Preprocessor = new PreprocessorOptions
    {
        LanguageVersion = langVer,
        LexerOptions = baseOpts.Preprocessor.LexerOptions,
        Predefines = predefines,
        Undefines = undefines,
    },
    Parser = baseOpts.Parser,
};

if (preprocessOnly)
{
    if (singleUnit && files.Count > 1)
    {
        var sm = new SourceManager();
        foreach (var inc in includeDirs) sm.AddUserDirectory(inc);
        List<SourceBuffer> buffers = [with(capacity: files.Count)];
        foreach (var f in files)
        {
            try
            {
                buffers.Add(f == "-"
                    ? sm.AssignTextWithName("<stdin>", Console.In.ReadToEnd())
                    : sm.ReadSource(f));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"error: {f}: {ex.Message}");
                return 1;
            }
        }
        var diags = new DiagnosticCollection();
        var pp = new Preprocessor(sm, diags, options.Preprocessor);
        for (int i = buffers.Count - 1; i >= 0; i--) pp.PushSource(buffers[i]);
        var sb = new StringBuilder();
        while (true)
        {
            var tok = pp.Next();
            foreach (var tr in tok.TriviaList)
            {
                if (tr.Kind is not (TriviaKind.Directive or TriviaKind.DisabledText))
                    sb.Append(tr.ToText());
            }
            if (tok.Kind == TokenKind.EndOfFile) break;
            sb.Append(tok.RawText);
        }
        Console.Write(sb.ToString());
        if (diags.Count > 0)
            Console.Error.Write(new DiagnosticEngine(sm).ReportAll(diags));
        return 0;
    }

    foreach (var f in files)
    {
        var sm = new SourceManager();
        foreach (var inc in includeDirs) sm.AddUserDirectory(inc);
        SourceBuffer buf;
        try
        {
            buf = f == "-"
                ? sm.AssignTextWithName("<stdin>", Console.In.ReadToEnd())
                : sm.ReadSource(f);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {f}: {ex.Message}");
            return 1;
        }
        var diags = new DiagnosticCollection();
        var pp = new Preprocessor(sm, diags, options.Preprocessor);
        pp.PushSource(buf);
        var sb = new StringBuilder();
        while (true)
        {
            var tok = pp.Next();
            foreach (var tr in tok.TriviaList)
            {
                if (tr.Kind is not (TriviaKind.Directive or TriviaKind.DisabledText))
                    sb.Append(tr.ToText());
            }
            if (tok.Kind == TokenKind.EndOfFile) break;
            sb.Append(tok.RawText);
        }
        Console.Write(sb.ToString());
        if (diags.Count > 0)
            Console.Error.Write(new DiagnosticEngine(sm).ReportAll(diags));
    }
    return 0;
}

List<SyntaxTree> trees = [with(capacity: files.Count)];
bool hadErrors = false;

if (singleUnit && files.Count > 1)
{
    var sm = new SourceManager();
    foreach (var inc in includeDirs) sm.AddUserDirectory(inc);
    List<SourceBuffer> buffers = [with(capacity: files.Count)];
    foreach (var f in files)
    {
        try
        {
            buffers.Add(f == "-"
                ? sm.AssignTextWithName("<stdin>", Console.In.ReadToEnd())
                : sm.ReadSource(f));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {f}: {ex.Message}");
            return 1;
        }
    }
    var tree = SyntaxTree.FromBuffers(buffers, sm, options);
    if (tree.Diagnostics.Count > 0)
        Console.Error.Write(tree.FormatDiagnostics());
    if (tree.Diagnostics.HasErrors)
        hadErrors = true;
    if (roundtrip)
        Console.Write(tree.ToSourceString());
    trees.Add(tree);
}
else
{
    foreach (var f in files)
    {
        var sm = new SourceManager();
        foreach (var inc in includeDirs) sm.AddUserDirectory(inc);
        SyntaxTree tree;
        try
        {
            tree = f == "-"
                ? SyntaxTree.FromBuffer(sm.AssignTextWithName("<stdin>", Console.In.ReadToEnd()), sm, options)
                : SyntaxTree.FromFile(f, sm, options);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {f}: {ex.Message}");
            return 1;
        }

        if (tree.Diagnostics.Count > 0)
            Console.Error.Write(tree.FormatDiagnostics());
        if (tree.Diagnostics.HasErrors)
            hadErrors = true;
        if (roundtrip)
            Console.Write(tree.ToSourceString());
        trees.Add(tree);
    }
}

if (cstJsonOut is not null)
{
    try
    {
        using Stream rawStream = cstJsonOut == "-"
            ? Console.OpenStandardOutput()
            : File.Create(cstJsonOut);
        using (var writer = new FastJsonWriter(rawStream, pretty: true, bufferSize: 65536))
        {
            if (trees.Count == 1)
            {
                new CstSerializer(writer, cstJsonMode).SerializeTree(trees[0].Root, trees[0].SourceManager);
            }
            else
            {
                writer.WriteStartArray();
                foreach (var t in trees)
                    new CstSerializer(writer, cstJsonMode).SerializeTree(t.Root, t.SourceManager);
                writer.WriteEndArray();
            }
        }
        rawStream.WriteByte((byte)'\n');
        rawStream.Flush();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"error writing {cstJsonOut}: {ex.Message}");
        return 1;
    }
}

if (uhdmOut is not null || uhdmDump)
{
    var elab = UhdmElaborator.Elaborate(trees, new ElaborationOptions
    {
        TopModule = topModule,
        ParamOverrides = paramOverrides.Count > 0 ? paramOverrides : null,
    });
    foreach (var err in elab.Errors)
    {
        Console.Error.WriteLine($"elaboration error: {err}");
        hadErrors = true;
    }
    if (elab.Ok)
    {
        if (uhdmDump) Console.Write(elab.Database.DumpSummary());
        if (uhdmOut is not null) elab.Database.Save(uhdmOut);
    }
}

return hadErrors ? 1 : 0;

static bool TryParseParamOverride(string spec, Dictionary<string, long> map)
{
    int eq = spec.IndexOf('=');
    if (eq <= 0 || eq + 1 >= spec.Length) return false;
    string name = spec[..eq];
    ReadOnlySpan<char> valSpan = spec.AsSpan(eq + 1);
    bool neg = false;
    if (!valSpan.IsEmpty && valSpan[0] == '-')
    {
        neg = true;
        valSpan = valSpan[1..];
    }
    long val;
    if (valSpan.Length > 2 && valSpan[0] == '0' && (valSpan[1] is 'x' or 'X'))
    {
        if (!long.TryParse(valSpan[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val))
            return false;
    }
    else if (!long.TryParse(valSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
    {
        return false;
    }
    map[name] = neg ? -val : val;
    return true;
}

static void PrintUsage()
{
    Console.Error.WriteLine(
        """
        Usage: slang-cs [options] <file.sv>...
        Options:
          --cst-json <path>        Write CST JSON to <path> ('-' for stdout)
          --cst-json-mode <mode>   full | no-whitespace | simple-trivia | no-trivia | simple-tokens
          --uhdm <path>            Elaborate and write Cap'n Proto .uhdm binary to <path>
          --top <module>           Top module name for UHDM elaboration
          -G, --param <NAME>=<VAL> Override top-module integer parameter
          --single-unit            Compile all input files as a single compilation unit
          --uhdm-dump              Elaborate and print UHDM hierarchy summary
          -E, --preprocess         Print preprocessed output and exit
          -I <dir>                 Add include search directory
          -D <name>[=<val>]        Predefine macro
          -U <name>                Undefine macro
          --std <ver>              1364-2005 | 1800-2017 | 1800-2023
          --parse-only             Parse only (default)
          --roundtrip              Print reconstructed source from CST
          -h, --help               Show this help
        """);
}
