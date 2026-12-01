using RailwayForge;
using Slang.Diagnostics;
using Slang.Parsing;
using Slang.Text;

namespace Slang.Syntax;

/// <summary>Combined options for parsing a SystemVerilog <see cref="SyntaxTree"/>.</summary>
public sealed class ParseOptions
{
    public LanguageVersion LanguageVersion { get; init; } = LanguageVersion.V1800_2017;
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
}

/// <summary>A parsed SystemVerilog Concrete Syntax Tree together with its source manager, diagnostics, and parser metadata.</summary>
public sealed class SyntaxTree
{
    public SyntaxNode Root { get; }
    public SourceManager SourceManager { get; }
    public DiagnosticCollection Diagnostics { get; }
    public ParserMetadata Metadata { get; }

    private SyntaxTree(SyntaxNode root, SourceManager sourceManager, DiagnosticCollection diagnostics, ParserMetadata metadata)
    {
        Root = root;
        SourceManager = sourceManager;
        Diagnostics = diagnostics;
        Metadata = metadata;
    }

    public static SyntaxTree FromText(string text, string name = "<source>", ParseOptions? options = null)
    {
        var sm = new SourceManager();
        var buf = sm.AssignTextWithName(name, text);
        return FromBuffer(buf, sm, options);
    }

    /// <summary>Parses <paramref name="text"/> and returns <see cref="SlangError.ParseFailed"/> if any error diagnostics were emitted.</summary>
    public static Result<SyntaxTree, SlangError> ParseStrict(string text, string name = "<source>", ParseOptions? options = null) =>
        new Result<SyntaxTree, SlangError>(FromText(text, name, options))
            .Ensure(static t => !t.Diagnostics.HasErrors, static t => new SlangError.ParseFailed(t.Diagnostics.Items, t.FormatDiagnostics()));

    /// <summary>Reads and parses <paramref name="path"/> as a zero-boxing <see cref="Result{T, TError}"/> without throwing on I/O failure.</summary>
    public static Result<SyntaxTree, SlangError> TryFromFile(string path, SourceManager? sourceManager = null, ParseOptions? options = null)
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
        var unit = parser.ParseCompilationUnit();
        return new SyntaxTree(unit, sourceManager, diags, parser.Meta);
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
        var expr = parser.ParseExpression();
        return new SyntaxTree(expr, sm, diags, parser.Meta);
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
        var stmt = parser.ParseStatement();
        return new SyntaxTree(stmt, sm, diags, parser.Meta);
    }

    public string FormatDiagnostics() =>
        new DiagnosticEngine(SourceManager).ReportAll(Diagnostics);

    /// <summary>Reconstructs the lossless source text of the parsed CST.</summary>
    public string ToSourceString() =>
        SyntaxPrinter.PrintNode(Root, SourceManager);

    /// <summary>Serializes the CST to JSON matching upstream <c>slang --cst-json</c>.</summary>
    public string ToCstJson(CstJsonMode mode = CstJsonMode.Full, bool pretty = false) =>
        CstSerializer.SerializeTreeToString(Root, SourceManager, mode, pretty);
}
