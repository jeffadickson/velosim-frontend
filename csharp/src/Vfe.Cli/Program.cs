using System.Globalization;
using System.Text;
using RailwayForge;
using Vfe;
using Vfe.Diagnostics;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;
using Vfe.Uhdm;

if (args.Length == 0)
{
    PrintUsage();
    return 1;
}

if (args.Any(static a => a is "-h" or "--help"))
{
    PrintUsage();
    return 0;
}

try
{
    var outcome = DeepStack.Run(() => ParseCliOptions(args)
        .Bind(static cli => cli.PreprocessOnly
            ? RunPreprocess(cli)
            : RunCompile(cli)));

    if (outcome.TryGetError(out var error))
    {
        ReportError(error);
        return 1;
    }

    return 0;
}
catch (Exception ex)
{
    // Every expected failure is a VfeError. Anything else is a defect in this program, so say
    // so and keep the stack trace for the report instead of aborting the process.
    Console.Error.WriteLine($"error: internal error, please report this: {ex.GetType().Name}: {ex.Message}");
    Console.Error.WriteLine(ex.StackTrace);
    return 70;
}

static Result<CliOptions, VfeError> ParseCliOptions(string[] args)
{
    List<string> files = [];
    List<string> includeDirs = [];
    List<string> libraryDirs = [];
    List<string> libraryFiles = [];
    List<string> libraryExtensions = [];
    List<string> libMapFiles = [];
    List<TimingDirective> timingDirectives = [];
    List<string?> fileLibraries = []; // One entry per source file. A file can be compiled into several libraries.
    string currentWorkLib = "work";
    List<string> predefines = [];
    List<string> undefines = [];
    Dictionary<string, long> paramOverrides = new(StringComparer.Ordinal);
    Dictionary<string, (LanguageVersion Lang, KeywordVersion Keywords)> langExtMap = new(StringComparer.Ordinal);
    string? cstJsonOut = null;
    string? uhdmOut = null;
    string? metacommentsOut = null;
    bool unroundedTimes = false;
    (int Unit, int Precision)? defaultTimeScale = null, timeScaleOverride = null;
    var formatArguments = new HashSet<(string, string)>();
    string topModule = string.Empty;
    bool uhdmDump = false;
    bool protectIds = false;
    bool singleUnit = false;
    bool skipIdentical = true;
    int? arrayLimit = null;
    int? replicationLimit = null;
    bool noTiming = false;
    List<CaseDirective> caseDirectives = [];
    bool shortrealAsReal = false;
    bool lint = false;
    var cstJsonMode = CstJsonMode.Full;
    bool preprocessOnly = false;
    bool roundtrip = false;
    var langVer = LanguageVersion.V1800_2017;
    bool languageChosen = false;
    KeywordVersion? explicitKeywords = null;

    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--parse-only":
                break;
            case "-E" or "--preprocess":
                preprocessOnly = true;
                break;
            case "--roundtrip":
                roundtrip = true;
                break;
            case "--skip-identical":
                skipIdentical = true;
                break;
            case "--timing":
                noTiming = false;
                break;
            case "--no-timing":
                noTiming = true;
                break;
            case "--shortreal-as-real":
                shortrealAsReal = true;
                break;
            case "--lint":
                lint = true;
                break;
            case "--constraint-array-limit":
                if (arrayLimit!=null || ++i>=args.Length || !int.TryParse(args[i],
                    System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out int limit))
                    return new VfeError.InvalidOption("--constraint-array-limit","","expected one nonnegative array limit");
                arrayLimit=limit;
                break;
            case "--replication-limit":
                if (replicationLimit!=null || ++i>=args.Length || !int.TryParse(args[i],
                    System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out int rlimit) || rlimit < 0)
                    return new VfeError.InvalidOption("--replication-limit","","expected one nonnegative replication limit");
                replicationLimit=rlimit;
                break;
            case var rls when rls.StartsWith("--replication-limit=", StringComparison.Ordinal):
                if (replicationLimit!=null || !int.TryParse(rls["--replication-limit=".Length..],
                    System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out int rlimitEq) || rlimitEq < 0)
                    return new VfeError.InvalidOption("--replication-limit","","expected one nonnegative replication limit");
                replicationLimit=rlimitEq;
                break;
            case "--protect-ids":
                if (protectIds) return new VfeError.InvalidOption("--protect-ids","","duplicate protection request");
                protectIds=true;
                break;
            case var protection when protection.StartsWith('-') && protection.TrimStart('-').StartsWith("protect-",StringComparison.Ordinal):
                return new VfeError.InvalidOption("--protect-ids","","use --protect-ids with VFE_PROTECT_KEY");
            case "-Wall" or "--Wall" or "-Wpedantic" or "--Wpedantic":
                break;
            case var wno when (wno.StartsWith("-Wno-", StringComparison.Ordinal) && wno.Length > 5) ||
                              (wno.StartsWith("--Wno-", StringComparison.Ordinal) && wno.Length > 6):
                if (wno is "-Wno-fatal" or "--Wno-fatal" or "-Wno-CONSTRAINTIGN" or "--Wno-CONSTRAINTIGN")
                    return new VfeError.InvalidOption(wno, "", $"unsupported warning flag '{wno}'");
                break;
            case var wwarn when (wwarn.StartsWith("-Wwarn-", StringComparison.Ordinal) && wwarn.Length > 7) ||
                                (wwarn.StartsWith("--Wwarn-", StringComparison.Ordinal) && wwarn.Length > 8):
                break;
            case "--no-skip-identical":
                skipIdentical = false;
                break;
            case "--single-unit":
                singleUnit = true;
                break;
            case "--uhdm-dump":
                uhdmDump = true;
                break;
            case "--uhdm":
                if (++i >= args.Length)
                    return new VfeError.InvalidOption("--uhdm", "", "--uhdm requires an argument");
                uhdmOut = args[i];
                break;
            case "--top" or "--top-module":
                if (++i >= args.Length)
                    return new VfeError.InvalidOption(args[i - 1], "", $"{args[i - 1]} requires an argument");
                topModule = args[i];
                break;
            case "--work" or "-work":
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]))
                    return new VfeError.InvalidOption(args[i - 1], "", $"{args[i - 1]} requires a library name");
                currentWorkLib = args[i];
                break;
            case "-libmap" or "--libmap":
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]))
                    return new VfeError.InvalidOption(args[i - 1], "", $"{args[i - 1]} requires a libmap path");
                libMapFiles.Add(args[i]);
                break;
            case "-G" or "--param":
                if (++i >= args.Length || !TryParseParamOverride(args[i], paramOverrides))
                    return new VfeError.InvalidOption(args[i - 1], i < args.Length ? args[i] : "", $"expected NAME=VAL after {args[i - 1]}");
                break;
            case "--cst-json":
                if (++i >= args.Length)
                    return new VfeError.InvalidOption("--cst-json", "", "--cst-json requires an argument");
                cstJsonOut = args[i];
                break;
            case "--cst-json-mode":
                if (++i >= args.Length)
                    return new VfeError.InvalidOption("--cst-json-mode", "", "--cst-json-mode requires an argument");
                if (CstJsonMode.Parse(args[i]) is not CstJsonMode parsedMode)
                    return new VfeError.InvalidOption("--cst-json-mode", args[i], $"unknown --cst-json-mode '{args[i]}'");
                cstJsonMode = parsedMode;
                break;
            case "-I":
                if (++i < args.Length) includeDirs.Add(args[i]);
                break;
            case "-y":
                if (++i < args.Length) libraryDirs.Add(args[i]);
                break;
            case "-v":
                if (++i < args.Length) libraryFiles.Add(args[i]);
                break;
            case "-D" or "--D":
                if (++i < args.Length) predefines.Add(args[i]);
                break;
            case "-U":
                if (++i < args.Length) undefines.Add(args[i]);
                break;
            case "--std":
                if (++i < args.Length)
                {
                    if (LexerFacts.ParseLanguageVersion(args[i]) is not LanguageVersion v)
                        return new VfeError.InvalidOption("--std", args[i], $"unsupported --std '{args[i]}'");
                    langVer = v;
                    languageChosen = true;
                    explicitKeywords = null;
                }
                break;
            case "--language" or "-language":
            {
                if (++i >= args.Length)
                    return new VfeError.InvalidOption(args[i - 1], "", $"{args[i - 1]} requires an argument");
                if (LexerFacts.ParseLanguageSpec(args[i]) is not { } spec)
                    return new VfeError.InvalidOption(args[i - 1], args[i], $"unsupported language '{args[i]}'");
                langVer = spec.Lang;
                languageChosen = true;
                explicitKeywords = spec.Keywords;
                break;
            }
            case var ls when ls.StartsWith("--language=", StringComparison.Ordinal) ||
                             ls.StartsWith("-language=", StringComparison.Ordinal):
            {
                int eqIdx = ls.IndexOf('=');
                string optName = ls[..eqIdx];
                string val = ls[(eqIdx + 1)..];
                if (LexerFacts.ParseLanguageSpec(val) is not { } spec)
                    return new VfeError.InvalidOption(optName, val, $"unsupported language '{val}'");
                langVer = spec.Lang;
                languageChosen = true;
                explicitKeywords = spec.Keywords;
                break;
            }
            case var s when TryParseLangExtOption(s, langExtMap):
                break;
            case var s when s.StartsWith("-I", StringComparison.Ordinal):
                includeDirs.Add(s[2..]);
                break;
            case var s when s.StartsWith("-y", StringComparison.Ordinal):
                libraryDirs.Add(s[2..]);
                break;
            case var s when s.StartsWith("-v", StringComparison.Ordinal):
                libraryFiles.Add(s[2..]);
                break;
            case var s when s.StartsWith("+libext+", StringComparison.Ordinal):
                foreach (var ext in s["+libext+".Length..].Split('+', StringSplitOptions.RemoveEmptyEntries))
                    libraryExtensions.Add(ext.StartsWith('.') ? ext : "." + ext);
                break;
            case var s when s.StartsWith("--D", StringComparison.Ordinal) && s.Length > 3:
                predefines.Add(s[3..]);
                break;
            case var s when s.StartsWith("-D", StringComparison.Ordinal):
                predefines.Add(s[2..]);
                break;
            case var s when s.StartsWith("-U", StringComparison.Ordinal):
                undefines.Add(s[2..]);
                break;
            case var s when s.StartsWith("-G", StringComparison.Ordinal):
                if (!TryParseParamOverride(s[2..], paramOverrides))
                    return new VfeError.InvalidOption("-G", s[2..], $"invalid -G override '{s[2..]}'");
                break;
            case var s when s.StartsWith("--param=", StringComparison.Ordinal):
            {
                var spec = s["--param=".Length..];
                if (!TryParseParamOverride(spec, paramOverrides))
                    return new VfeError.InvalidOption("--param", spec, $"invalid --param override '{spec}'");
                break;
            }
            case var s when s.StartsWith("--work=", StringComparison.Ordinal):
                currentWorkLib = s["--work=".Length..];
                break;
            case var s when s.StartsWith("-work=", StringComparison.Ordinal):
                currentWorkLib = s["-work=".Length..];
                break;
            case var s when s.StartsWith("--libmap=", StringComparison.Ordinal):
                libMapFiles.Add(s["--libmap=".Length..]);
                break;
            case var s when s.StartsWith("-libmap=", StringComparison.Ordinal):
                libMapFiles.Add(s["-libmap=".Length..]);
                break;
            case var s when s is "--timescale" or "--timescale-override" ||
                            s.StartsWith("--timescale=", StringComparison.Ordinal) || s.StartsWith("--timescale-override=", StringComparison.Ordinal):
            {
                int equals = s.IndexOf('=');
                string option = equals < 0 ? s : s[..equals];
                string spec = equals >= 0 ? s[(equals + 1)..] : ++i < args.Length ? args[i] : "";
                if (ParseTimeScale(spec) is not { } scale)
                    return new VfeError.InvalidOption(option, spec, $"{option} requires <unit>/<precision>, such as 1ns/1ps");
                if (option == "--timescale") defaultTimeScale = scale;
                else timeScaleOverride = scale;
                break;
            }
            case "--unrounded-time-literals":
                unroundedTimes = true;
                break;
            case "--format-argument":
                if (++i >= args.Length || args[i].Split('.') is not [{ Length: > 0 } subroutine, { Length: > 0 } formal])
                    return new VfeError.InvalidOption("--format-argument", i < args.Length ? args[i] : "",
                        "--format-argument requires <subroutine>.<formal>");
                formatArguments.Add((subroutine, formal));
                break;
            case "--metacomments":
                if (++i >= args.Length)
                    return new VfeError.InvalidOption("--metacomments", "", "--metacomments requires an argument");
                metacommentsOut = args[i];
                break;
            case var s when s.StartsWith("--uhdm=", StringComparison.Ordinal):
                uhdmOut = s["--uhdm=".Length..];
                break;
            case var s when s.StartsWith("--top=", StringComparison.Ordinal):
                topModule = s["--top=".Length..];
                break;
            case var s when s.StartsWith("--top-module=", StringComparison.Ordinal):
                topModule = s["--top-module=".Length..];
                break;
            case var s when s.StartsWith("--cst-json=", StringComparison.Ordinal):
                cstJsonOut = s["--cst-json=".Length..];
                break;
            case var s when s.StartsWith("--cst-json-mode=", StringComparison.Ordinal):
            {
                var mv = s["--cst-json-mode=".Length..];
                if (CstJsonMode.Parse(mv) is not CstJsonMode pm)
                    return new VfeError.InvalidOption("--cst-json-mode", mv, $"unknown --cst-json-mode '{mv}'");
                cstJsonMode = pm;
                break;
            }
            case var config when config.EndsWith(".vlt", StringComparison.Ordinal) && !config.StartsWith('-'):
            {
                string configText;
                try { configText = File.ReadAllText(config); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new VfeError.SourceRead(config, ex.Message, ex.GetType().Name);
                }
                if (VerilatorConfig.Parse(configText, caseDirectives, timingDirectives) is { } problem)
                    return new VfeError.InvalidOption(config, "", $"{config}: {problem}");
                break;
            }
            default:
                files.Add(args[i]);
                fileLibraries.Add(currentWorkLib == "work" ? null : currentWorkLib);
                break;
        }
    }

    if (arrayLimit!=null && (preprocessOnly || (uhdmOut==null && !uhdmDump)))
        return new VfeError.InvalidOption("--constraint-array-limit","","requires UHDM elaboration");
    if (protectIds && (uhdmOut==null || uhdmDump || cstJsonOut!=null || roundtrip || preprocessOnly ||
        arrayLimit!=null || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VFE_PROTECT_KEY"))))
        return new VfeError.InvalidOption("--protect-ids","","requires VFE_PROTECT_KEY and only packed --uhdm output");
    var baseOpts = ParseOptions.WithLanguageVersion(langVer);
    var parseOptions = new ParseOptions
    {
        LanguageVersion = langVer,
        ExtensionLanguages = langExtMap.Count > 0 ? langExtMap : null,
        Preprocessor = new PreprocessorOptions
        {
            LanguageVersion = langVer,
            InitialKeywordVersion = explicitKeywords,
            LexerOptions = new LexerOptions { LanguageVersion = langVer, AllowTripleQuotes = !languageChosen, ShortrealAsReal = shortrealAsReal },
            Predefines = predefines,
            Undefines = undefines,
            Metacomments = metacommentsOut is null ? null : new VerilatorMetacomments(),
        },
        Parser = baseOpts.Parser,
    };

    return new CliOptions(
        files, includeDirs, libraryDirs, libraryExtensions, paramOverrides, cstJsonOut, uhdmOut, topModule,
        uhdmDump, singleUnit, cstJsonMode, preprocessOnly, roundtrip, parseOptions, skipIdentical && !protectIds,
        arrayLimit, protectIds, libraryFiles,
        fileLibraries.Any(static library => library is not null) ? fileLibraries : null,
        libMapFiles.Count > 0 ? libMapFiles : null,
        replicationLimit, noTiming, lint, caseDirectives.Count > 0 ? caseDirectives : null,
        metacommentsOut, unroundedTimes, formatArguments,
        timingDirectives.Count > 0 ? timingDirectives : null, defaultTimeScale, timeScaleOverride);
}

// "10ns/1ps" as powers of ten of a second.
static (int Unit, int Precision)? ParseTimeScale(string spec)
{
    if (spec.Split('/') is not [var unitText, var precisionText]) return null;
    return Exponent(unitText) is int unit && Exponent(precisionText) is int precision && precision <= unit ? (unit, precision) : null;

    static int? Exponent(string text)
    {
        text = text.Trim();
        int digits = text.StartsWith("100", StringComparison.Ordinal) ? 3 : text.StartsWith("10", StringComparison.Ordinal) ? 2 :
            text.StartsWith('1') ? 1 : 0;
        if (digits == 0) return null;
        int? unit = text[digits..].Trim() switch { "s" => 0, "ms" => -3, "us" => -6, "ns" => -9, "ps" => -12, "fs" => -15, _ => null };
        return unit + digits - 1;
    }
}

static bool TryParseLangExtOption(string arg, Dictionary<string, (LanguageVersion Lang, KeywordVersion Keywords)> map)
{
    (string Prefix, LanguageVersion Lang, KeywordVersion Keywords)[] specs =
    [
        ("+1364-1995ext+", LanguageVersion.V1364_2005, KeywordVersion.V1364_1995),
        ("+verilog1995ext+", LanguageVersion.V1364_2005, KeywordVersion.V1364_1995),
        ("+1364-2001ext+", LanguageVersion.V1364_2005, KeywordVersion.V1364_2001),
        ("+verilog2001ext+", LanguageVersion.V1364_2005, KeywordVersion.V1364_2001),
        ("+1364-2005ext+", LanguageVersion.V1364_2005, KeywordVersion.V1364_2005),
        ("+1800-2005ext+", LanguageVersion.V1800_2017, KeywordVersion.V1800_2005),
        ("+1800-2009ext+", LanguageVersion.V1800_2017, KeywordVersion.V1800_2009),
        ("+1800-2012ext+", LanguageVersion.V1800_2017, KeywordVersion.V1800_2012),
        ("+1800-2017ext+", LanguageVersion.V1800_2017, KeywordVersion.V1800_2017),
        ("+systemverilogext+", LanguageVersion.V1800_2017, KeywordVersion.V1800_2017),
        ("+1800-2023ext+", LanguageVersion.V1800_2023, KeywordVersion.V1800_2023),
    ];
    foreach (var (prefix, lang, kw) in specs)
    {
        if (!arg.StartsWith(prefix, StringComparison.Ordinal)) continue;
        foreach (var rawExt in arg[prefix.Length..].Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            string ext = rawExt.StartsWith('.') ? rawExt : "." + rawExt;
            map[ext] = (lang, kw);
        }
        return true;
    }
    return false;
}

static string ResolveInputPath(string path, IReadOnlyList<string> includeDirs, IReadOnlyList<string> libraryExtensions)
{
    if (path == "-")
        return path;
    string? Probe(string candidate)
    {
        if (File.Exists(candidate))
            return candidate;
        if (!Path.HasExtension(candidate))
        {
            foreach (var rawExt in libraryExtensions)
            {
                if (string.IsNullOrEmpty(rawExt)) continue;
                string ext = rawExt.StartsWith('.') ? rawExt : "." + rawExt;
                if (File.Exists(candidate + ext))
                    return candidate + ext;
            }
            if (File.Exists(candidate + ".v"))
                return candidate + ".v";
            if (File.Exists(candidate + ".sv"))
                return candidate + ".sv";
        }
        return null;
    }
    if (Probe(path) is { } direct)
        return direct;
    if (!Path.IsPathRooted(path))
    {
        foreach (var dir in includeDirs)
        {
            if (string.IsNullOrEmpty(dir)) continue;
            if (Probe(Path.Combine(dir, path)) is { } found)
                return found;
        }
    }
    return path;
}

static Result<SourceBuffer, VfeError> ReadSourceOrStdin(SourceManager sm, string path, IReadOnlyList<string> includeDirs, IReadOnlyList<string> libraryExtensions) =>
    path == "-"
        ? Result.Try(
            () => sm.AssignTextWithName("<stdin>", Console.In.ReadToEnd()),
            static ex => (VfeError)new VfeError.SourceRead("<stdin>", ex.Message, ex.GetType().Name))
        : sm.TryReadSource(ResolveInputPath(path, includeDirs, libraryExtensions));

static Result<VfeError> RunPreprocess(CliOptions cli)
{
    if (cli.SingleUnit && cli.Files.Count > 1)
    {
        var sm = CreateSourceManager(cli.IncludeDirs);
        List<SourceBuffer> buffers = [with(capacity: cli.Files.Count)];
        foreach (var f in cli.Files)
        {
            if (!ReadSourceOrStdin(sm, f, cli.IncludeDirs, cli.LibraryExtensions).TryGetValue(out var buf, out var err)) return err;
            buffers.Add(buf);
        }
        var firstResolved = ResolveInputPath(cli.Files[0], cli.IncludeDirs, cli.LibraryExtensions);
        var unitOpts = cli.ParseOptions.ForFile(firstResolved);
        EmitPreprocessed(sm, buffers, unitOpts.Preprocessor);
        return Result.Ok<VfeError>();
    }

    foreach (var f in cli.Files)
    {
        var sm = CreateSourceManager(cli.IncludeDirs);
        var resolved = ResolveInputPath(f, cli.IncludeDirs, cli.LibraryExtensions);
        if (!ReadSourceOrStdin(sm, resolved, cli.IncludeDirs, cli.LibraryExtensions).TryGetValue(out var buf, out var err)) return err;
        EmitPreprocessed(sm, [buf], cli.ParseOptions.ForFile(resolved).Preprocessor);
    }
    return Result.Ok<VfeError>();
}

static void EmitPreprocessed(SourceManager sm, List<SourceBuffer> buffers, PreprocessorOptions ppOpts)
{
    var diags = new DiagnosticCollection();
    var pp = new Preprocessor(sm, diags, ppOpts);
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
}

static Result<VfeError> RunCompile(CliOptions cli)
{
    // A cached unrestricted graph cannot stand in for fresh diagnostics.
    bool hasLibConfig = cli.FileLibraries is not null || (cli.LibMapFiles?.Count ?? 0) > 0;
    UhdmCacheKey? cacheKey = !hasLibConfig && cli.ConstraintArrayLimit is null && cli.ReplicationLimit is null && !cli.NoTiming && !cli.Lint && cli.CaseDirectives is null && cli.TimingDirectives is null && !cli.ParseOptions.Preprocessor.LexerOptions.ShortrealAsReal && cli.SkipIdentical && cli.UhdmOut is not null && !cli.UhdmDump
        && cli.CstJsonOut is null && cli.MetacommentsOut is null && !cli.UnroundedTimes && cli.DefaultTimeScale is null && cli.TimeScaleOverride is null && cli.FormatArguments is not { Count: > 0 } && !cli.Roundtrip && !cli.Files.Any(static f => f == "-")
        ? new UhdmCacheKey(cli.TopModule, cli.ParseOptions.LanguageVersion, cli.SingleUnit, cli.Files, cli.IncludeDirs,
            cli.ParseOptions.Preprocessor.Predefines, cli.ParseOptions.Preprocessor.Undefines, cli.ParamOverrides,
            cli.ParseOptions.ExtensionLanguages)
        : null;
    if (cacheKey is not null && UhdmBuildCache.TryCheckHit(cli.UhdmOut!, cacheKey))
        return Result.Ok<VfeError>();

    if (!ParseAllTrees(cli).TryGetValue(out var parsed, out var parseErr)) return parseErr;

    var (trees, hadParseErrors) = parsed;
    if (cli.ProtectIds && hadParseErrors)
        return Result.Fail<VfeError>(new VfeError.ParseFailed(
            trees.SelectMany(static t => t.Diagnostics.Items).ToArray(),string.Empty));

    // Hash sources/includes on the thread pool while elaboration and serialization run.
    Task<UhdmCacheDep[]>? depHashTask = cacheKey is not null && !hadParseErrors
        ? UhdmBuildCache.BeginHashDependencies(trees.SelectMany(static t => t.SourceManager.LoadedFilePaths))
        : null;

    if (cli.CstJsonOut is not null)
    {
        var writeRes = WriteCstJson(trees, cli.CstJsonOut, cli.CstJsonMode);
        if (writeRes.IsError) return writeRes;
    }

    if (cli.UhdmOut is not null || cli.UhdmDump)
    {
        var elabRes = UhdmElaborator.ElaborateResult(trees, new ElaborationOptions
        {
            TopModule = cli.TopModule,
            DeclareAllParameters = cli.MetacommentsOut is not null,
            UnroundedTimeLiterals = cli.UnroundedTimes,
            DefaultTimeScale = cli.DefaultTimeScale,
            TimeScaleOverride = cli.TimeScaleOverride,
            FormatArguments = cli.FormatArguments ?? new HashSet<(string, string)>(),
            ConstraintArrayLimit = cli.ConstraintArrayLimit,
            NoTiming = cli.NoTiming,
            CaseDirectives = cli.CaseDirectives,
            TimingDirectives = cli.TimingDirectives,
            Lint = cli.Lint,
            ReplicationLimit = cli.ReplicationLimit ?? ElaborationOptions.DefaultReplicationLimit,
            FormatReductionLimit = FormatReductionLimit,
            ParamOverrides = cli.ParamOverrides.Count > 0 ? cli.ParamOverrides : null,
            LibraryDirs = cli.LibraryDirs.Count > 0 ? cli.LibraryDirs : null,
            LibraryFiles = cli.LibraryFiles?.Count > 0 ? cli.LibraryFiles : null,
            UnitLibraries = cli.FileLibraries,
            LibMapFiles = cli.LibMapFiles?.Count > 0 ? cli.LibMapFiles : null,
            LibraryExtensions = cli.LibraryExtensions.Count > 0 ? cli.LibraryExtensions : null,
            IncludeDirs = cli.IncludeDirs.Count > 0 ? cli.IncludeDirs : null,
            ParseOptions = cli.ParseOptions,
        })
        .Tap(db =>
        {
            foreach (int value in db.ConstantDisplays)
                Console.Error.WriteLine(FormattableString.Invariant($"-Info: \"{value,11}\""));
            foreach (string message in db.ElaborationMessages)
                Console.Error.WriteLine(message);
            if (cli.UhdmDump) Console.Write(db.DumpSummary());
        })
        .Bind(db => cli.UhdmOut is not null
            ? cli.ProtectIds
                ? db.TrySaveProtected(cli.UhdmOut,Environment.GetEnvironmentVariable("VFE_PROTECT_KEY")!)
                : db.TrySave(cli.UhdmOut)
            : Result.Ok<VfeError>());

        if (elabRes.IsError)
        {
            if (depHashTask is not null)
                _ = depHashTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return elabRes;
        }

        if (depHashTask is not null && !hadParseErrors)
            UhdmBuildCache.SaveManifest(cli.UhdmOut!, cacheKey!, depHashTask);
    }

    // Library files are parsed during elaboration, so their marks are only complete here.
    if (cli.MetacommentsOut is not null)
    {
        var markRes = Result.Try(
            () => File.WriteAllText(cli.MetacommentsOut, cli.ParseOptions.Preprocessor.Metacomments!.Serialize()),
            ex => (VfeError)new VfeError.IoWrite(cli.MetacommentsOut, ex.Message, ex.GetType().Name));
        if (markRes.IsError) return markRes;
    }

    return hadParseErrors
        ? Result.Fail<VfeError>(new VfeError.ParseFailed(
            trees.SelectMany(static t => t.Diagnostics.Items).ToArray(),
            string.Empty))
        : Result.Ok<VfeError>();
}

static Result<(List<SyntaxTree> Trees, bool HadErrors), VfeError> ParseAllTrees(CliOptions cli)
{
    List<SyntaxTree> trees = [with(capacity: cli.Files.Count)];
    bool hadErrors = false;

    bool separateForLibs = cli.FileLibraries is not null || (cli.LibMapFiles?.Count ?? 0) > 0;
    if (cli.SingleUnit && !separateForLibs && cli.Files.Count > 1)
    {
        var sm = CreateSourceManager(cli.IncludeDirs);
        List<SourceBuffer> buffers = [with(capacity: cli.Files.Count)];
        foreach (var f in cli.Files)
        {
            if (!ReadSourceOrStdin(sm, f, cli.IncludeDirs, cli.LibraryExtensions).TryGetValue(out var buf, out var err)) return err;
            buffers.Add(buf);
        }
        var firstResolved = ResolveInputPath(cli.Files[0], cli.IncludeDirs, cli.LibraryExtensions);
        var unitOpts = cli.ParseOptions.ForFile(firstResolved);
        var tree = SyntaxTree.FromBuffers(buffers, sm, unitOpts);
        EmitTreeOutput(tree, cli.Roundtrip, ref hadErrors);
        trees.Add(tree);
        return (trees, hadErrors);
    }

    foreach (var f in cli.Files)
    {
        var sm = CreateSourceManager(cli.IncludeDirs);
        var resolved = ResolveInputPath(f, cli.IncludeDirs, cli.LibraryExtensions);
        var fopts = cli.ParseOptions.ForFile(resolved);
        var treeRes = ReadSourceOrStdin(sm, resolved, cli.IncludeDirs, cli.LibraryExtensions)
            .Map((sm, fopts), static (buf, state) => SyntaxTree.FromBuffer(buf, state.sm, state.fopts));
        if (!treeRes.TryGetValue(out var tree, out var err)) return err;

        EmitTreeOutput(tree, cli.Roundtrip, ref hadErrors);
        trees.Add(tree);
    }

    return (trees, hadErrors);
}

static void EmitTreeOutput(SyntaxTree tree, bool roundtrip, ref bool hadErrors)
{
    if (tree.Diagnostics.Count > 0)
        Console.Error.Write(tree.FormatDiagnostics());
    if (tree.Diagnostics.HasErrors)
        hadErrors = true;
    if (roundtrip)
        Console.Write(tree.ToSourceString());
}

static Result<VfeError> WriteCstJson(List<SyntaxTree> trees, string cstJsonOut, CstJsonMode mode) =>
    Result.Try(
        () =>
        {
            using Stream rawStream = cstJsonOut == "-"
                ? Console.OpenStandardOutput()
                : File.Create(cstJsonOut);
            using (var writer = new FastJsonWriter(rawStream, pretty: true, bufferSize: 65536))
            {
                if (trees.Count == 1)
                {
                    new CstSerializer(writer, mode).SerializeTree(trees[0].Root, trees[0].SourceManager);
                }
                else
                {
                    writer.WriteStartArray();
                    foreach (var t in trees)
                        new CstSerializer(writer, mode).SerializeTree(t.Root, t.SourceManager);
                    writer.WriteEndArray();
                }
            }
            rawStream.WriteByte((byte)'\n');
            rawStream.Flush();
        },
        ex => (VfeError)new VfeError.IoWrite(cstJsonOut, ex.Message, ex.GetType().Name));

static SourceManager CreateSourceManager(List<string> includeDirs)
{
    var sm = new SourceManager();
    foreach (var inc in includeDirs) sm.AddUserDirectory(inc);
    return sm;
}

// Match the requested Verilator-compatible fatal-warning presentation.
// The producer supplies all numbers and source text from the actual tree.
static string FormatReductionLimit(ReductionLimitDiagnostic d)
{
    string number=d.Line.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(5);
    string marker=new(' ',Math.Max(0,d.Column-1));
    string tail=new('~',Math.Max(0,d.Method.Length-1));
    return $"%Warning-CONSTRAINTIGN: {d.File}:{d.Line}:{d.Column}: Constraint array reduction ignored "+
        $"(array size {d.Extent} exceeds --constraint-array-limit of {d.Limit}), treating as state\n"+
        $"{number} | {d.SourceLine}\n      | {marker}^{tail}";
}

static void ReportError(VfeError error)
{
    // Compiler-checked exhaustive C# 15 switch over the closed VfeError hierarchy.
    switch (error)
    {
        case VfeError.SourceRead e:
            Console.Error.WriteLine($"error: {e.Path}: {e.Message}");
            break;
        case VfeError.IncludeNotFound e:
            Console.Error.WriteLine($"error: include '{e.IncludePath}': {e.Message}");
            break;
        case VfeError.InvalidOption e:
            Console.Error.WriteLine($"error: {e.Message}");
            break;
        case VfeError.ParseFailed e:
            if (e.Formatted.Length > 0) Console.Error.Write(e.Formatted);
            break;
        case VfeError.Elaboration e:
            int warnings=0;
            foreach (var err in e.Errors)
            {
                if (!err.StartsWith("%Warning-CONSTRAINTIGN: ",StringComparison.Ordinal))
                {
                    if (err.StartsWith("%Warning-",StringComparison.Ordinal)) { Console.Error.WriteLine(err); continue; }
                    Console.Error.WriteLine($"elaboration error: {err}");
                    // Also give the text of a $fatal in the form Verilator users search for.
                    if (err.StartsWith("VFE_USER_FATAL ",StringComparison.Ordinal) && err.IndexOf('"') is > 0 and int text)
                        Console.Error.WriteLine("%Warning-USERFATAL: "+err[text..]);
                    continue;
                }
                // Compatibility diagnostics are LF-delimited even when the
                // frontend runs on Windows and the consumer is in WSL.
                Console.Error.Write(err+"\n");
                if (++warnings==1)
                {
                    Console.Error.Write("                        ... For warning description see https://verilator.org/warn/CONSTRAINTIGN?v=latest\n");
                    Console.Error.Write("                        ... Use \"/* verilator lint_off CONSTRAINTIGN */\" and lint_on around source to disable this message.\n");
                }
            }
            if (warnings>0) Console.Error.Write($"%Error: Exiting due to {warnings} warning(s)\n");
            break;
        case VfeError.CapnpFormat e:
            Console.Error.WriteLine($"capnp error: {e.Message}");
            break;
        case VfeError.UhdmFormat e:
            Console.Error.WriteLine($"uhdm error: {e.Message}");
            break;
        case VfeError.IoWrite e:
            Console.Error.WriteLine($"error writing {e.Path}: {e.Message}");
            break;
    }
}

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
        Usage: vfe-cs [options] <file.sv>...
        Options:
          --cst-json <path>        Write CST JSON to <path> ('-' for stdout)
          --cst-json-mode <mode>   full | no-whitespace | simple-trivia | no-trivia | simple-tokens
          --uhdm <path>            Elaborate and write Cap'n Proto .uhdm binary to <path>
          --metacomments <path>    Write Verilator public/forceable comments and `systemc_* blocks to <path>
          --top, --top-module <m>  Top module name for UHDM elaboration
          -G, --param <NAME>=<VAL> Override top-module integer parameter
          --single-unit            Compile all input files as a single compilation unit
          --uhdm-dump              Elaborate and print UHDM hierarchy summary
          --constraint-array-limit N  Reject larger fixed-array constraint projections (fatal CONSTRAINTIGN)
          --no-timing              Refuse waits, forks and other constructs that suspend a process
          --format-argument <subroutine>.<formal>  Take a format and its values in the last argument, like /*verilator sformat*/
          --timescale <unit/precision>  Time unit and precision, such as 1ns/1ps, for code that declares none
          --timescale-override <unit/precision>  Use this time unit and precision whatever the code declares
          --unrounded-time-literals  Keep all digits of 1.2345ns, as Verilator does, instead of rounding to the time precision
          --shortreal-as-real      Give shortreal the 64 bits of real, as Verilator does, instead of the standard's 32
          --lint                   Fail on suspicious code, with Verilator's codes: IMPLICITSTATIC, UNOPTFLAT, and
                                   STMTDLY and ASSIGNDLY with --no-timing
          --protect-ids            Keyed scalar class export via VFE_PROTECT_KEY to a fresh --uhdm path
          --skip-identical         (default) Reuse an existing --uhdm output when all inputs hash identically
          --no-skip-identical      Always re-elaborate and rewrite the --uhdm output
          -E, --preprocess         Print preprocessed output and exit
          -I <dir>                 Add include search directory
          -y <dir>                 Add library search directory
          -v <file>                Load library file definitions
          +libext+<ext>[+<ext>...] Add library file extensions
          -D <name>[=<val>]        Predefine macro
          -U <name>                Undefine macro
          --std <ver>              1364-2005 | 1800-2017 | 1800-2023
          --parse-only             Parse only (default)
          --roundtrip              Print reconstructed source from CST
          -h, --help               Show this help
        """);
}

internal sealed record CliOptions(
    List<string> Files,
    List<string> IncludeDirs,
    List<string> LibraryDirs,
    List<string> LibraryExtensions,
    Dictionary<string, long> ParamOverrides,
    string? CstJsonOut,
    string? UhdmOut,
    string TopModule,
    bool UhdmDump,
    bool SingleUnit,
    CstJsonMode CstJsonMode,
    bool PreprocessOnly,
    bool Roundtrip,
    ParseOptions ParseOptions,
    bool SkipIdentical = true,
    int? ConstraintArrayLimit = null,
    bool ProtectIds = false,
    List<string>? LibraryFiles = null,
    List<string?>? FileLibraries = null,
    List<string>? LibMapFiles = null,
    int? ReplicationLimit = null,
    bool NoTiming = false,
    bool Lint = false,
    List<CaseDirective>? CaseDirectives = null,
    string? MetacommentsOut = null,
    bool UnroundedTimes = false,
    IReadOnlySet<(string Subroutine, string Formal)>? FormatArguments = null,
    List<TimingDirective>? TimingDirectives = null,
    (int Unit, int Precision)? DefaultTimeScale = null,
    (int Unit, int Precision)? TimeScaleOverride = null);
