using RailwayForge;
using Vfe.Diagnostics;
using Vfe.Parsing;
using Vfe.Text;

namespace Vfe.Syntax;

/// <summary>Combined options for parsing a SystemVerilog <see cref="SyntaxTree"/>.</summary>
public sealed class ParseOptions
{
    public LanguageVersion LanguageVersion { get; init; } = LanguageVersion.V1800_2017;
    public KeywordVersion? InitialKeywordVersion { get; init; }
    public IReadOnlyDictionary<string, (LanguageVersion Lang, KeywordVersion Keywords)>? ExtensionLanguages { get; init; }
    public PreprocessorOptions Preprocessor { get; init; } = new();
    public ParserOptions Parser { get; init; } = new();

    public static ParseOptions WithLanguageVersion(LanguageVersion version) => new()
    {
        LanguageVersion = version,
        Preprocessor = new PreprocessorOptions
        {
            LanguageVersion = version,
            LexerOptions = new LexerOptions { LanguageVersion = version },
        },
        Parser = new ParserOptions { LanguageVersion = version },
    };

    public ParseOptions ForFile(string? path)
    {
        if (ExtensionLanguages is null || ExtensionLanguages.Count == 0 || string.IsNullOrEmpty(path))
            return this;
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext))
            return this;
        if (!ExtensionLanguages.TryGetValue(ext, out var mapped) &&
            !ExtensionLanguages.TryGetValue(ext.TrimStart('.'), out mapped))
            return this;
        return new ParseOptions
        {
            LanguageVersion = mapped.Lang,
            InitialKeywordVersion = mapped.Keywords,
            ExtensionLanguages = ExtensionLanguages,
            Preprocessor = new PreprocessorOptions
            {
                MaxIncludeDepth = Preprocessor.MaxIncludeDepth,
                Predefines = Preprocessor.Predefines,
                Undefines = Preprocessor.Undefines,
                LanguageVersion = mapped.Lang,
                InitialKeywordVersion = mapped.Keywords,
                Metacomments = Preprocessor.Metacomments,
                LexerOptions = new LexerOptions
                {
                    MaxErrors = Preprocessor.LexerOptions.MaxErrors,
                    LanguageVersion = mapped.Lang,
                    EnableLegacyProtect = Preprocessor.LexerOptions.EnableLegacyProtect,
                    AllowMacroTrailingSpace = Preprocessor.LexerOptions.AllowMacroTrailingSpace,
                    ShortrealAsReal = Preprocessor.LexerOptions.ShortrealAsReal,
                },
            },
            Parser = new ParserOptions
            {
                MaxRecursionDepth = Parser.MaxRecursionDepth,
                LanguageVersion = mapped.Lang,
            },
        };
    }
}

/// <summary>A parsed SystemVerilog Concrete Syntax Tree together with its source manager, diagnostics, and parser metadata.</summary>
public sealed class SyntaxTree
{
    public SyntaxNode Root { get; }
    public SourceManager SourceManager { get; }
    public DiagnosticCollection Diagnostics { get; }
    public ParserMetadata Metadata { get; }
    /// <summary>Name of the first source buffer, for in-memory text as well as files.</summary>
    public string SourceName { get; }

    private SyntaxTree(SyntaxNode root, SourceManager sourceManager, DiagnosticCollection diagnostics, ParserMetadata metadata, string sourceName)
    {
        Root = root;
        SourceManager = sourceManager;
        Diagnostics = diagnostics;
        Metadata = metadata;
        SourceName = sourceName;
    }

    public static SyntaxTree FromText(string text, string name = "<source>", ParseOptions? options = null)
    {
        var sm = new SourceManager();
        var buf = sm.AssignTextWithName(name, text);
        return FromBuffer(buf, sm, options);
    }

    /// <summary>Parses <paramref name="text"/> and returns <see cref="VfeError.ParseFailed"/> if any error diagnostics were emitted.</summary>
    public static Result<SyntaxTree, VfeError> ParseStrict(string text, string name = "<source>", ParseOptions? options = null) =>
        new Result<SyntaxTree, VfeError>(FromText(text, name, options))
            .Ensure(static t => !t.Diagnostics.HasErrors, static t => new VfeError.ParseFailed(t.Diagnostics.Items, t.FormatDiagnostics()));

    /// <summary>Reads and parses <paramref name="path"/> as a zero-boxing <see cref="Result{T, TError}"/> without throwing on I/O failure.</summary>
    public static Result<SyntaxTree, VfeError> TryFromFile(string path, SourceManager? sourceManager = null, ParseOptions? options = null)
    {
        var sm = sourceManager ?? new SourceManager();
        return sm.TryReadSource(path).Map((sm, options), static (buf, state) => FromBuffer(buf, state.sm, state.options));
    }

    public static SyntaxTree FromFile(string path, SourceManager? sourceManager = null, ParseOptions? options = null)
    {
        var sm = sourceManager ?? new SourceManager();
        var buf = sm.ReadSource(path);
        return FromBuffer(buf, sm, options);
    }

    public static SyntaxTree FromBuffer(SourceBuffer buffer, SourceManager sourceManager, ParseOptions? options = null) =>
        FromBuffers([buffer], sourceManager, options);

    public static SyntaxTree FromBuffers(IReadOnlyList<SourceBuffer> buffers, SourceManager sourceManager, ParseOptions? options = null)
    {
        var opts = options ?? new ParseOptions();
        var diags = new DiagnosticCollection();
        var pp = new Preprocessor(sourceManager, diags, opts.Preprocessor);
        for (int i = buffers.Count - 1; i >= 0; i--)
            pp.PushSource(buffers[i]);
        var parser = new Parser(pp, opts.Parser);
        var unit = DeepStack.Run(parser.ParseCompilationUnit);
        return new SyntaxTree(unit, sourceManager, diags, parser.Meta,
            buffers.Count > 0 ? sourceManager.GetRawFileName(buffers[0].Id) : "");
    }

    public static SyntaxTree ParseExpression(string text, ParseOptions? options = null)
    {
        var opts = options ?? new ParseOptions();
        var sm = new SourceManager();
        var buf = sm.AssignTextWithName("<expression>", text);
        var diags = new DiagnosticCollection();
        var pp = new Preprocessor(sm, diags, opts.Preprocessor);
        pp.PushSource(buf);
        var parser = new Parser(pp, opts.Parser);
        var expr = DeepStack.Run(parser.ParseExpression);
        return new SyntaxTree(expr, sm, diags, parser.Meta, "<expression>");
    }

    public static SyntaxTree ParseStatement(string text, ParseOptions? options = null)
    {
        var opts = options ?? new ParseOptions();
        var sm = new SourceManager();
        var buf = sm.AssignTextWithName("<statement>", text);
        var diags = new DiagnosticCollection();
        var pp = new Preprocessor(sm, diags, opts.Preprocessor);
        pp.PushSource(buf);
        var parser = new Parser(pp, opts.Parser);
        var stmt = DeepStack.Run(parser.ParseStatement);
        return new SyntaxTree(stmt, sm, diags, parser.Meta, "<statement>");
    }

    public string FormatDiagnostics() =>
        new DiagnosticEngine(SourceManager).ReportAll(Diagnostics);

    /// <summary>Reconstructs the lossless source text of the parsed CST.</summary>
    public string ToSourceString() =>
        DeepStack.Run(() => SyntaxPrinter.PrintNode(Root, SourceManager));

    /// <summary>Serializes the CST to JSON matching upstream <c>slang --cst-json</c>.</summary>
    public string ToCstJson(CstJsonMode mode = CstJsonMode.Full, bool pretty = false) =>
        DeepStack.Run(() => CstSerializer.SerializeTreeToString(Root, SourceManager, mode, pretty));
}
